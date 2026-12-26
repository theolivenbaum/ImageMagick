using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

internal sealed partial class Vp8LDecoder
{
    private enum TransformKind { Predictor, CrossColor, SubtractGreen, ColorIndexing }

    /// <param name="Kind">What to undo.</param>
    /// <param name="Bits">Tile size, or for palettes how many pixels are bundled, as a power of two.</param>
    /// <param name="Width">Width of the result.</param>
    /// <param name="Data">Per-tile parameters or the palette.</param>
    private sealed record Transform(TransformKind Kind, int Bits, int Width, uint[]? Data);

    private void ReadTransform(ReadOnlySpan<byte> data, ref int width, ref int seen)
    {
        TransformKind kind = (TransformKind)Read(data, 2);
        if ((seen & 1 << (int)kind) != 0) throw Bad();
        seen |= 1 << (int)kind;
        switch (kind)
        {
            case TransformKind.Predictor or TransformKind.CrossColor:
                int bits = Read(data, 3) + 2;
                _transforms.Add(new(kind, bits, width, DecodeSubImage(data, SubSample(width, bits), SubSample(Height, bits))));
                break;
            case TransformKind.ColorIndexing:
                int colors = Read(data, 8) + 1;
                int bundle = colors > 16 ? 0 : colors > 4 ? 1 : colors > 2 ? 2 : 3;
                uint[] deltas = DecodeSubImage(data, colors, 1);
                // Indices past the end of the palette are transparent black.
                uint[] map = ArrayPool<uint>.Shared.Rent(256);
                map.AsSpan(0, 256).Clear();
                uint color = 0;
                for (int i = 0; i < colors; i++) map[i] = color = AddPixels(color, deltas[i]);
                ArrayPool<uint>.Shared.Return(deltas);
                _transforms.Add(new(kind, bundle, width, map));
                width = SubSample(width, bundle);
                break;
            default:
                _transforms.Add(new(kind, 0, width, null));
                break;
        }
    }

    /// <summary>Undoes the transforms of decoded rows and passes them on, on a second thread if that is worthwhile.</summary>
    private sealed class RowPipeline : IDisposable
    {
        private readonly Vp8LDecoder _decoder;
        private readonly uint[] _pixels;
        private readonly ArgbRowSink _sink;
        /// <summary>One row for the predictor, holding the last row of the previous batch, and then the batch.</summary>
        private readonly uint[] _batch;
        private readonly uint[] _packed;
        private readonly Task? _worker;
        private readonly object _gate = new();
        private volatile int _available;
        private volatile bool _cancelled;
        private int _done, _claimed;
        private bool _finished;

        public RowPipeline(Vp8LDecoder decoder, uint[] pixels, ArgbRowSink sink, bool parallel)
        {
            (_decoder, _pixels, _sink) = (decoder, pixels, sink);
            _batch = ArrayPool<uint>.Shared.Rent(decoder.Width * (BatchRows + 1));
            _packed = ArrayPool<uint>.Shared.Rent(decoder._codedWidth * BatchRows);
            if (parallel) _worker = Task.Run(Work);
        }

        /// <summary>Tells that rows before <paramref name="row"/> are decoded.</summary>
        public void Advance(int row)
        {
            row = Math.Min(row, _decoder.Height);
            if (row - _available < BatchRows && row < _decoder.Height) return;
            Cancellation.Check();
            if (_worker == null)
            {
                _available = row;
                Process(row);
                return;
            }
            lock (_gate)
            {
                _available = row;
                Monitor.Pulse(_gate);
            }
        }

        public void Complete()
        {
            Advance(_decoder.Height);
            if (_worker == null) return;
            _finished = Claim();
            if (_finished) Process(_decoder.Height);
            else _worker.GetAwaiter().GetResult();
            _finished = true;
        }

        /// <summary>Whether the rows are this caller's to process: a worker that has not started by the end is not waited for.</summary>
        private bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        private void Work()
        {
            if (!Claim()) return;
            while (_done < _decoder.Height)
            {
                lock (_gate)
                    while (_available == _done && !_cancelled) Monitor.Wait(_gate);
                if (_cancelled) return;
                Process(_available);
            }
        }

        private void Process(int end)
        {
            while (_done < end && !_cancelled)
            {
                Cancellation.Check();
                int rows = Math.Min(BatchRows, end - _done), width = _decoder.Width, coded = _decoder._codedWidth;
                Span<uint> batch = _batch.AsSpan(width, rows * width);
                ReadOnlySpan<uint> source = _pixels.AsSpan(_done * coded, rows * coded);
                if (_decoder._transforms.Count == 0)
                {
                    _sink(_done, rows, source);
                    _done += rows;
                    continue;
                }
                source.CopyTo(batch);
                for (int i = _decoder._transforms.Count - 1; i >= 0; i--)
                {
                    Transform t = _decoder._transforms[i];
                    switch (t.Kind)
                    {
                        case TransformKind.SubtractGreen: AddGreen(batch[..(rows * t.Width)]); break;
                        case TransformKind.CrossColor: InverseCrossColor(t, _done, rows, batch); break;
                        case TransformKind.Predictor: InversePredictor(t, _done, rows, _batch.AsSpan(width - t.Width)); break;
                        default:
                            int bundled = SubSample(t.Width, t.Bits);
                            batch[..(rows * bundled)].CopyTo(_packed);
                            ApplyPalette(t, rows, _packed, bundled, batch);
                            break;
                    }
                }
                _sink(_done, rows, batch);
                _done += rows;
            }
        }

        public void Dispose()
        {
            if (_worker != null && !_finished && !Claim())
            {
                lock (_gate)
                {
                    _cancelled = _done < _decoder.Height;
                    Monitor.Pulse(_gate);
                }
                // A failure of the worker was already reported by Complete, or another one is on its way.
                ((IAsyncResult)_worker).AsyncWaitHandle.WaitOne();
                _ = _worker.Exception;
            }
            ArrayPool<uint>.Shared.Return(_batch);
            ArrayPool<uint>.Shared.Return(_packed);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddPixels(uint a, uint b)
        => ((a & 0xFF00FF00) + (b & 0xFF00FF00) & 0xFF00FF00) | ((a & 0x00FF00FF) + (b & 0x00FF00FF) & 0x00FF00FF);

    /// <summary>Per byte (a + b) / 2, rounded down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average(uint a, uint b) => (((a ^ b) & 0xFEFEFEFE) >> 1) + (a & b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Average(Vector256<byte> a, Vector256<byte> b)
        => (a & b) + (((a ^ b).AsUInt16() >>> 1).AsByte() & Vector256.Create((byte)0x7F));

    private static void AddGreen(Span<uint> pixels)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<byte> spread = Vector256.Create(
                1, 255, 1, 255, 5, 255, 5, 255, 9, 255, 9, 255, 13, 255, 13, 255,
                17, 255, 17, 255, 21, 255, 21, 255, 25, 255, 25, 255, 29, 255, 29, 255);
            for (; i <= pixels.Length - 8; i += 8)
            {
                Span<uint> p = pixels.Slice(i, 8);
                Vector256<byte> v = Vector256.Create<uint>(p).AsByte();
                (v + Vector256.Shuffle(v, spread)).AsUInt32().CopyTo(p);
            }
        }
        for (; i < pixels.Length; i++)
        {
            uint green = pixels[i] >> 8 & 0xFF;
            pixels[i] = AddPixels(pixels[i], green << 16 | green);
        }
    }

    private static void InverseCrossColor(Transform t, int firstRow, int rows, Span<uint> pixels)
    {
        int width = t.Width, tiles = SubSample(width, t.Bits), size = 1 << t.Bits;
        for (int y = 0; y < rows; y++)
        {
            Span<uint> row = pixels.Slice(y * width, width);
            ReadOnlySpan<uint> codes = t.Data.AsSpan((firstRow + y >> t.Bits) * tiles, tiles);
            for (int tile = 0; tile < tiles; tile++)
            {
                Span<uint> p = row[(tile << t.Bits)..Math.Min((tile << t.Bits) + size, width)];
                int greenToRed = (sbyte)codes[tile], greenToBlue = (sbyte)(codes[tile] >> 8), redToBlue = (sbyte)(codes[tile] >> 16);
                int i = 0;
                if (Vector256.IsHardwareAccelerated && p.Length >= 8)
                {
                    // Multiplying (x << 8) by (m << 3) leaves x * m >> 5 in the high half.
                    Vector256<short> greens = Vector256.Create((greenToRed << 19) | (greenToBlue << 3 & 0xFFFF)).AsInt16();
                    Vector256<short> reds = Vector256.Create(redToBlue << 3 & 0xFFFF).AsInt16();
                    Vector256<uint> keep = Vector256.Create(0xFF00FF00), low = Vector256.Create(0x00FF00FFu);
                    for (; i <= p.Length - 8; i += 8)
                    {
                        Span<uint> s = p.Slice(i, 8);
                        Vector256<uint> v = Vector256.Create<uint>(s), green = v & Vector256.Create(0xFF00u);
                        Vector256<uint> w = (v.AsInt16() + CodecSimd.MultiplyHigh((green | green << 16).AsInt16(), greens)).AsUInt32();
                        // The new red, moved to the high byte of the blue half.
                        Vector256<short> red = (w >>> 8 & Vector256.Create(0xFF00u)).AsInt16();
                        w = (w.AsInt16() + CodecSimd.MultiplyHigh(red, reds)).AsUInt32();
                        (v & keep | w & low).CopyTo(s);
                    }
                }
                for (; i < p.Length; i++)
                {
                    uint argb = p[i];
                    int green = (sbyte)(argb >> 8);
                    int red = (int)(argb >> 16) + (greenToRed * green >> 5) & 0xFF;
                    int blue = (int)argb + (greenToBlue * green >> 5) + (redToBlue * (sbyte)red >> 5) & 0xFF;
                    p[i] = argb & 0xFF00FF00 | (uint)red << 16 | (uint)blue;
                }
            }
        }
    }

    private static void ApplyPalette(Transform t, int rows, ReadOnlySpan<uint> source, int bundled, Span<uint> target)
    {
        ReadOnlySpan<uint> map = t.Data.AsSpan(0, 256);
        int perByte = 1 << t.Bits, bits = 8 >> t.Bits, mask = (1 << bits) - 1;
        for (int y = 0; y < rows; y++)
        {
            ReadOnlySpan<uint> s = source.Slice(y * bundled, bundled);
            Span<uint> d = target.Slice(y * t.Width, t.Width);
            if (t.Bits == 0)
            {
                for (int x = 0; x < d.Length && x < s.Length; x++) d[x] = map[(byte)(s[x] >> 8)];
                continue;
            }
            for (int x = 0; x < d.Length; x += perByte)
            {
                int packed = (byte)(s[x >> t.Bits] >> 8);
                for (int i = x; i < Math.Min(x + perByte, d.Length); i++, packed >>= bits) d[i] = map[packed & mask];
            }
        }
    }

    /// <summary>
    /// <paramref name="rowsWithTop"/> starts with the row above the batch; afterwards that place holds the last row of
    /// the batch for the next call, because later transforms overwrite it.
    /// </summary>
    private static void InversePredictor(Transform t, int firstRow, int rows, Span<uint> rowsWithTop)
    {
        int width = t.Width, tiles = SubSample(width, t.Bits), size = 1 << t.Bits;
        for (int y = 0; y < rows; y++)
        {
            // The pixel right of the last one is the first of the next row, as in the original.
            ReadOnlySpan<uint> top = rowsWithTop.Slice(y * width, width + 1);
            Span<uint> row = rowsWithTop.Slice((y + 1) * width, width);
            if (firstRow + y == 0)
            {
                row[0] = AddPixels(row[0], 0xFF000000);
                AddLeft(row, 1, width);
                continue;
            }
            row[0] = AddPixels(row[0], top[0]);
            ReadOnlySpan<uint> modes = t.Data.AsSpan((firstRow + y >> t.Bits) * tiles, tiles);
            for (int x = 1; x < width;)
            {
                int end = Math.Min((x & -size) + size, width);
                AddPrediction((int)(modes[x >> t.Bits] >> 8) & 15, row, top, x, end);
                x = end;
            }
        }
        rowsWithTop.Slice(rows * width, width).CopyTo(rowsWithTop);
    }

    private static void AddLeft(Span<uint> row, int x, int end)
    {
        uint left = row[x - 1];
        if (Vector128.IsHardwareAccelerated)
            for (; x <= end - 4; x += 4)
            {
                Span<uint> p = row.Slice(x, 4);
                Vector128<uint> v = Vector128.Create<uint>(p);
                v = (v.AsByte() + Vector128.Shuffle(v, Vector128.Create(4u, 0, 1, 2)).AsByte()).AsUInt32();
                v = (v.AsByte() + Vector128.Shuffle(v, Vector128.Create(4u, 4, 0, 1)).AsByte()).AsUInt32();
                v = (v.AsByte() + Vector128.Create(left).AsByte()).AsUInt32();
                v.CopyTo(p);
                left = v.GetElement(3);
            }
        for (; x < end; x++) row[x] = left = AddPixels(row[x], left);
    }

    private static void AddPrediction(int mode, Span<uint> row, ReadOnlySpan<uint> top, int x, int end)
    {
        Span<uint> p = row[x..end];
        ReadOnlySpan<uint> above = top.Slice(x, p.Length), right = top.Slice(x + 1, p.Length), leftAbove = top.Slice(x - 1, p.Length);
        uint left = row[x - 1];
        int i = 0;
        switch (mode)
        {
            case 1: AddLeft(row, x, end); break;
            case 2: AddRow(p, above); break;
            case 3: AddRow(p, right); break;
            case 4: AddRow(p, leftAbove); break;
            case 5:
                for (; i < p.Length; i++) p[i] = left = AddPixels(p[i], Average(Average(left, right[i]), above[i]));
                break;
            case 6:
                for (; i < p.Length; i++) p[i] = left = AddPixels(p[i], Average(left, leftAbove[i]));
                break;
            case 7:
                for (; i < p.Length; i++) p[i] = left = AddPixels(p[i], Average(left, above[i]));
                break;
            case 8: AddAverage(p, leftAbove, above); break;
            case 9: AddAverage(p, above, right); break;
            case 10:
                for (; i < p.Length; i++)
                    p[i] = left = AddPixels(p[i], Average(Average(left, leftAbove[i]), Average(above[i], right[i])));
                break;
            case 11:
                for (; i < p.Length; i++) p[i] = left = AddPixels(p[i], Select(above[i], left, leftAbove[i]));
                break;
            case 12:
            {
                Vector128<ushort> bytes = Vector128.Create((ushort)255);
                Vector128<ushort> l = Widen(left);
                for (; i < p.Length; i++)
                {
                    Vector128<short> v = l.AsInt16() + Widen(above[i]).AsInt16() - Widen(leftAbove[i]).AsInt16();
                    v = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), bytes.AsInt16());
                    l = v.AsUInt16() + Widen(p[i]) & bytes;
                    p[i] = Vector128.Narrow(l, l).AsUInt32().ToScalar();
                }
                break;
            }
            case 13:
            {
                Vector128<ushort> bytes = Vector128.Create((ushort)255);
                Vector128<ushort> l = Widen(left);
                for (; i < p.Length; i++)
                {
                    Vector128<short> average = (l + Widen(above[i]) >>> 1).AsInt16();
                    Vector128<short> d = average - Widen(leftAbove[i]).AsInt16();
                    // Half of the difference, rounded towards zero.
                    Vector128<short> v = average + (d + (d.AsUInt16() >>> 15).AsInt16() >> 1);
                    v = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), bytes.AsInt16());
                    l = v.AsUInt16() + Widen(p[i]) & bytes;
                    p[i] = Vector128.Narrow(l, l).AsUInt32().ToScalar();
                }
                break;
            }
            default:
                for (; i < p.Length; i++) p[i] = AddPixels(p[i], 0xFF000000);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Widen(uint pixel) => Vector128.WidenLower(Vector128.CreateScalar(pixel).AsByte());

    /// <summary>The neighbour closer to left + above - leftAbove, by the sum over the channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Select(uint above, uint left, uint leftAbove)
        => Distance(left, leftAbove) <= Distance(above, leftAbove) ? above : left;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Distance(uint a, uint b)
    {
        if (Sse2.IsSupported)
            return Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(a).AsByte(), Vector128.CreateScalar(b).AsByte()).AsInt32().ToScalar();
        return Math.Abs((int)(a >> 24) - (int)(b >> 24)) + Math.Abs((int)(a >> 16 & 255) - (int)(b >> 16 & 255))
            + Math.Abs((int)(a >> 8 & 255) - (int)(b >> 8 & 255)) + Math.Abs((int)(a & 255) - (int)(b & 255));
    }

    private static void AddRow(Span<uint> p, ReadOnlySpan<uint> prediction)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= p.Length - 8; i += 8)
            {
                Span<uint> s = p.Slice(i, 8);
                (Vector256.Create<uint>(s).AsByte() + Vector256.Create(prediction.Slice(i, 8)).AsByte()).AsUInt32().CopyTo(s);
            }
        for (; i < p.Length; i++) p[i] = AddPixels(p[i], prediction[i]);
    }

    private static void AddAverage(Span<uint> p, ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= p.Length - 8; i += 8)
            {
                Span<uint> s = p.Slice(i, 8);
                Vector256<byte> prediction = Average(Vector256.Create(a.Slice(i, 8)).AsByte(), Vector256.Create(b.Slice(i, 8)).AsByte());
                (Vector256.Create<uint>(s).AsByte() + prediction).AsUInt32().CopyTo(s);
            }
        for (; i < p.Length; i++) p[i] = AddPixels(p[i], Average(a[i], b[i]));
    }
}
