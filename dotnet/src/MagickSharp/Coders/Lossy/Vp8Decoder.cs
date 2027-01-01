using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Decoder for VP8 key frames; port of dec/vp8_dec.c, tree_dec.c, quant_dec.c and frame_dec.c.</summary>
internal sealed partial class Vp8Decoder : IDisposable
{
    private const int CoefficientsPerBlock = 384;

    private struct Quantizer
    {
        public int Y1Dc, Y1Ac, Y2Dc, Y2Ac, UvDc, UvAc;
    }

    private struct Block
    {
        /// <summary>Two bits per 4x4 block, first block on top: 0 none, 1 only DC, 2 few, 3 many coefficients.</summary>
        public uint NonZeroY, NonZeroUv;
        /// <summary>Sixteen 4x4 modes of four bits, or one 16x16 mode.</summary>
        public ulong Modes;
        public byte UvMode, Segment;
        public bool Split, Skip, FilterInner;
    }

    /// <summary>Parsed macroblocks of one row.</summary>
    private sealed class Row(int blocks) : IDisposable
    {
        public readonly Block[] Blocks = new Block[blocks];
        public readonly short[] Coefficients = ArrayPool<short>.Shared.Rent(blocks * CoefficientsPerBlock);
        public void Dispose() => ArrayPool<short>.Shared.Return(Coefficients);
    }

    private readonly ReadOnlyMemory<byte> _data;
    private readonly byte[] _segmentProbabilities = [255, 255, 255];
    private readonly Quantizer[] _quantizers = new Quantizer[4];
    private readonly Vp8LoopFilter.Strength[] _strengths = new Vp8LoopFilter.Strength[8];
    /// <summary>[type][position 0..16][context][11].</summary>
    private readonly byte[] _probabilities = new byte[Vp8Tables.Types * TypeSize];
    private const int PositionSize = Vp8Tables.Contexts * Vp8Tables.Probabilities, TypeSize = 17 * PositionSize;

    private Vp8BoolState _modes;
    private Vp8BoolState[] _tokens = [];
    private Range[] _partitions = [];
    private Range _firstPartition;
    private bool _useSegments, _updateMap, _useSkip;
    private int _skipProbability, _filterType;
    private byte[] _topModes = [], _topNonZero = [];
    private int _columns, _rows;
    private byte[] _y = [], _u = [], _v = [];
    private byte[] _topY = [], _topU = [], _topV = [];

    public int Width { get; private set; }
    public int Height { get; private set; }

    private static MagickException Bad(string what) => new($"corrupt image: {what}");

    public Vp8Decoder(ReadOnlyMemory<byte> data) => _data = data;

    /// <summary>VP8GetInfo(): whether this is a displayable key frame, and its size.</summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> d, long chunkSize, out int width, out int height)
    {
        (width, height) = (0, 0);
        if (d.Length < 10 || d[3] != 0x9D || d[4] != 0x01 || d[5] != 0x2A) return false;
        int bits = d[0] | d[1] << 8 | d[2] << 16;
        (width, height) = ((d[7] << 8 | d[6]) & 0x3FFF, (d[9] << 8 | d[8]) & 0x3FFF);
        return (bits & 1) == 0 && (bits >> 1 & 7) <= 3 && (bits >> 4 & 1) != 0 && bits >> 5 < chunkSize && width != 0 && height != 0;
    }

    public void ReadHeader()
    {
        ReadOnlySpan<byte> d = _data.Span;
        if (!TryReadInfo(d, long.MaxValue, out int width, out int height)) throw Bad("VP8 frame header");
        (Width, Height) = (width, height);
        (_columns, _rows) = (width + 15 >> 4, height + 15 >> 4);
        int length = (d[0] | d[1] << 8 | d[2] << 16) >> 5;
        if (length > d.Length - 10) throw Bad("VP8 partition length");
        _firstPartition = new Range(10, 10 + length);
        Vp8BoolReader r = new(d[_firstPartition]);
        r.Flag(); // colour space
        r.Flag(); // clamping
        Span<int> quantizer = stackalloc int[4], strength = stackalloc int[4];
        quantizer.Clear();
        strength.Clear();
        bool absolute = true;
        _useSegments = r.Flag();
        if (_useSegments)
        {
            _updateMap = r.Flag();
            if (r.Flag())
            {
                absolute = r.Flag();
                foreach (ref int q in quantizer) q = r.OptionalSigned(7);
                foreach (ref int s in strength) s = r.OptionalSigned(6);
            }
            if (_updateMap)
                foreach (ref byte p in _segmentProbabilities.AsSpan()) p = r.Flag() ? (byte)r.Unsigned(8) : (byte)255;
        }
        if (r.Ended) throw Bad("VP8 segment header");

        bool simple = r.Flag();
        int level = r.Unsigned(6), sharpness = r.Unsigned(3), referenceDelta = 0, modeDelta = 0;
        bool useDelta = r.Flag();
        if (useDelta && r.Flag())
        {
            for (int i = 0; i < 4; i++)
                if (r.Flag())
                {
                    int v = r.Signed(6);
                    if (i == 0) referenceDelta = v;
                }
            for (int i = 0; i < 4; i++)
                if (r.Flag())
                {
                    int v = r.Signed(6);
                    if (i == 0) modeDelta = v;
                }
        }
        if (r.Ended) throw Bad("VP8 filter header");
        _filterType = level == 0 ? 0 : simple ? 1 : 2;

        ReadPartitions(d, 1 << r.Unsigned(2));
        ReadQuantizers(ref r, quantizer, absolute);
        SetStrengths(strength, absolute, level, sharpness, useDelta, referenceDelta, modeDelta);
        r.Flag(); // whether to keep the probabilities, which is irrelevant for a single frame
        ReadProbabilities(ref r);
        _useSkip = r.Flag();
        if (_useSkip) _skipProbability = r.Unsigned(8);
        _modes = r.State;
        // Even skipped macroblocks take more than 3 bits for their modes.
        if ((long)_columns * _rows * 3 / 8 > length + 8L) throw CoderSupport.Truncated();
    }

    private void ReadPartitions(ReadOnlySpan<byte> d, int count)
    {
        int at = _firstPartition.End.Value;
        if (d.Length - at < 3 * (count - 1)) throw CoderSupport.Truncated();
        int start = at + 3 * (count - 1);
        _partitions = new Range[count];
        _tokens = new Vp8BoolState[count];
        for (int i = 0; i < count; i++)
        {
            int size = d.Length - start;
            if (i < count - 1) size = Math.Min(size, d[at + 3 * i] | d[at + 3 * i + 1] << 8 | d[at + 3 * i + 2] << 16);
            _partitions[i] = new Range(start, start + size);
            _tokens[i] = new Vp8BoolReader(d.Slice(start, size)).State;
            if (i == count - 1 && size == 0) throw CoderSupport.Truncated();
            start += size;
        }
    }

    private void ReadQuantizers(ref Vp8BoolReader r, scoped ReadOnlySpan<int> segments, bool absolute)
    {
        int q0 = r.Unsigned(7), y1Dc = r.OptionalSigned(4), y2Dc = r.OptionalSigned(4), y2Ac = r.OptionalSigned(4);
        int uvDc = r.OptionalSigned(4), uvAc = r.OptionalSigned(4);
        for (int i = 0; i < 4; i++)
        {
            int q = !_useSegments ? q0 : absolute ? segments[i] : segments[i] + q0;
            _quantizers[i] = new Quantizer
            {
                Y1Dc = Vp8Tables.DcSteps[Math.Clamp(q + y1Dc, 0, 127)],
                Y1Ac = Vp8Tables.AcSteps[Math.Clamp(q, 0, 127)],
                Y2Dc = Vp8Tables.DcSteps[Math.Clamp(q + y2Dc, 0, 127)] * 2,
                Y2Ac = Math.Max(Vp8Tables.AcSteps[Math.Clamp(q + y2Ac, 0, 127)] * 101581 >> 16, 8),
                UvDc = Vp8Tables.DcSteps[Math.Clamp(q + uvDc, 0, 117)],
                UvAc = Vp8Tables.AcSteps[Math.Clamp(q + uvAc, 0, 127)],
            };
        }
    }

    private void SetStrengths(ReadOnlySpan<int> segments, bool absolute, int level, int sharpness, bool useDelta,
        int referenceDelta, int modeDelta)
    {
        for (int i = 0; i < 8; i++)
        {
            int l = !_useSegments ? level : absolute ? segments[i >> 1] : segments[i >> 1] + level;
            if (useDelta) l += referenceDelta + ((i & 1) != 0 ? modeDelta : 0);
            l = Math.Clamp(l, 0, 63);
            if (l == 0) continue;
            int inner = l;
            if (sharpness > 0) inner = Math.Min(inner >> (sharpness > 4 ? 2 : 1), 9 - sharpness);
            inner = Math.Max(inner, 1);
            _strengths[i] = new((byte)(2 * l + inner), (byte)inner, (byte)(l >= 40 ? 2 : l >= 15 ? 1 : 0));
        }
    }

    private void ReadProbabilities(ref Vp8BoolReader r)
    {
        const int BandSize = PositionSize;
        Span<byte> bands = stackalloc byte[Vp8Tables.Bands * BandSize];
        ReadOnlySpan<byte> defaults = Vp8Tables.DefaultCoefficients, updates = Vp8Tables.UpdateCoefficients;
        for (int type = 0; type < Vp8Tables.Types; type++)
        {
            for (int i = 0; i < bands.Length; i++)
            {
                int at = type * bands.Length + i;
                bands[i] = r.Bit(updates[at]) != 0 ? (byte)r.Unsigned(8) : defaults[at];
            }
            for (int n = 0; n < 17; n++)
                bands.Slice(Vp8Tables.BandOf[n] * BandSize, BandSize).CopyTo(_probabilities.AsSpan(type * TypeSize + n * PositionSize));
        }
    }

    // ---- Parsing ----

    private void ParseModes(ref Vp8BoolReader r, Span<Block> blocks)
    {
        ReadOnlySpan<byte> table = Vp8Tables.SubModes;
        Span<byte> left = stackalloc byte[4];
        left.Clear();
        for (int x = 0; x < blocks.Length; x++)
        {
            Span<byte> top = _topModes.AsSpan(4 * x, 4);
            Block b = default;
            if (_updateMap)
                b.Segment = (byte)(r.Bit(_segmentProbabilities[0]) == 0 ? r.Bit(_segmentProbabilities[1]) : r.Bit(_segmentProbabilities[2]) + 2);
            if (_useSkip) b.Skip = r.Bit(_skipProbability) != 0;
            b.Split = r.Bit(145) == 0;
            if (!b.Split)
            {
                int mode = r.Bit(156) != 0 ? r.Bit(128) != 0 ? Vp8Predict.TM : Vp8Predict.H : r.Bit(163) != 0 ? Vp8Predict.V : Vp8Predict.DC;
                b.Modes = (ulong)mode;
                top.Fill((byte)mode);
                left.Fill((byte)mode);
            }
            else
            {
                for (int y = 0; y < 4; y++)
                {
                    int mode = left[y];
                    for (int i = 0; i < 4; i++)
                    {
                        ReadOnlySpan<byte> p = table.Slice((top[i] * 10 + mode) * 9, 9);
                        mode = r.Bit(p[0]) == 0 ? Vp8Predict.DC : r.Bit(p[1]) == 0 ? Vp8Predict.TM : r.Bit(p[2]) == 0 ? Vp8Predict.V
                            : r.Bit(p[3]) == 0
                                ? r.Bit(p[4]) == 0 ? Vp8Predict.H : r.Bit(p[5]) == 0 ? Vp8Predict.RD : Vp8Predict.VR
                                : r.Bit(p[6]) == 0 ? Vp8Predict.LD : r.Bit(p[7]) == 0 ? Vp8Predict.VL
                                    : r.Bit(p[8]) == 0 ? Vp8Predict.HD : Vp8Predict.HU;
                        top[i] = (byte)mode;
                        b.Modes |= (ulong)mode << (16 * y + 4 * i);
                    }
                    left[y] = (byte)mode;
                }
            }
            b.UvMode = (byte)(r.Bit(142) == 0 ? Vp8Predict.DC : r.Bit(114) == 0 ? Vp8Predict.V : r.Bit(183) != 0 ? Vp8Predict.TM : Vp8Predict.H);
            blocks[x] = b;
        }
    }

    /// <summary>Marks an exception: the modes stop too early, which the incremental decoder of libwebp does not wait for.</summary>
    internal const string ModesEnded = "ModesEnded";

    private void ParseRow(int y, Row row)
    {
        ReadOnlySpan<byte> d = _data.Span;
        Vp8BoolReader modes = new(d[_firstPartition], _modes);
        ParseModes(ref modes, row.Blocks);
        if (modes.Ended)
        {
            MagickException e = CoderSupport.Truncated();
            e.Data[ModesEnded] = true;
            throw e;
        }
        _modes = modes.State;
        int partition = y & (_partitions.Length - 1);
        Vp8BoolReader r = new(d[_partitions[partition]], _tokens[partition]);
        // Bits 0-3 luma, 4-5 U, 6-7 V; and separately whether the block of luma DCs had coefficients.
        int left = 0, leftDc = 0;
        Span<byte> tops = _topNonZero.AsSpan(0, _columns), topDcs = _topNonZero.AsSpan(_columns, _columns);
        for (int x = 0; x < row.Blocks.Length; x++)
        {
            ref Block b = ref row.Blocks[x];
            bool empty = b.Skip;
            if (!empty)
            {
                Span<short> c = row.Coefficients.AsSpan(x * CoefficientsPerBlock, CoefficientsPerBlock);
                c.Clear();
                int top = tops[x], topDc = topDcs[x];
                ParseResiduals(ref r, ref b, c, ref top, ref left, ref topDc, ref leftDc);
                (tops[x], topDcs[x]) = ((byte)top, (byte)topDc);
                empty = (b.NonZeroY | b.NonZeroUv) == 0;
            }
            else
            {
                left = tops[x] = 0;
                if (!b.Split) leftDc = topDcs[x] = 0;
            }
            b.FilterInner = b.Split || !empty;
            if (r.Ended) throw CoderSupport.Truncated();
        }
        _tokens[partition] = r.State;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Kind(int count, bool dc) => count > 3 ? 3u : count > 1 ? 2u : dc ? 1u : 0u;

    private void ParseResiduals(ref Vp8BoolReader r, ref Block b, Span<short> c, ref int top, ref int left, ref int topDc, ref int leftDc)
    {
        ref readonly Quantizer q = ref _quantizers[b.Segment];
        ReadOnlySpan<byte> all = _probabilities;
        ReadOnlySpan<byte> p = all.Slice(3 * TypeSize, TypeSize);
        int first = 0;
        if (!b.Split)
        {
            Span<short> dc = stackalloc short[16];
            dc.Clear();
            int n = ParseBlock(ref r, all.Slice(TypeSize, TypeSize), topDc + leftDc, q.Y2Dc, q.Y2Ac, 0, dc);
            topDc = leftDc = n > 0 ? 1 : 0;
            if (n > 1) Vp8Predict.InverseWht(dc, c);
            else
            {
                short v = (short)(dc[0] + 3 >> 3);
                for (int i = 0; i < 256; i += 16) c[i] = v;
            }
            first = 1;
            p = all[..TypeSize];
        }
        int tnz = top & 15, lnz = left & 15, at = 0;
        uint nonZero = 0;
        for (int y = 0; y < 4; y++)
        {
            int l = lnz & 1;
            for (int x = 0; x < 4; x++, at += 16)
            {
                Span<short> block = c.Slice(at, 16);
                int n = ParseBlock(ref r, p, l + (tnz & 1), q.Y1Dc, q.Y1Ac, first, block);
                l = n > first ? 1 : 0;
                tnz = tnz >> 1 | l << 7;
                nonZero = nonZero << 2 | Kind(n, block[0] != 0);
            }
            tnz >>= 4;
            lnz = lnz >> 1 | l << 7;
        }
        b.NonZeroY = nonZero;
        int newTop = tnz, newLeft = lnz >> 4;
        p = all.Slice(2 * TypeSize, TypeSize);
        uint nonZeroUv = 0;
        for (int channel = 0; channel < 4; channel += 2)
        {
            tnz = top >> 4 + channel;
            lnz = left >> 4 + channel;
            nonZero = 0;
            for (int y = 0; y < 2; y++)
            {
                int l = lnz & 1;
                for (int x = 0; x < 2; x++, at += 16)
                {
                    Span<short> block = c.Slice(at, 16);
                    int n = ParseBlock(ref r, p, l + (tnz & 1), q.UvDc, q.UvAc, 0, block);
                    l = n > 0 ? 1 : 0;
                    tnz = tnz >> 1 | l << 3;
                    nonZero = nonZero << 2 | Kind(n, block[0] != 0);
                }
                tnz >>= 2;
                lnz = lnz >> 1 | l << 5;
            }
            nonZeroUv |= nonZero << (4 * channel);
            newTop |= tnz << 4 << channel;
            newLeft |= (lnz & 0xF0) << channel;
        }
        b.NonZeroUv = nonZeroUv;
        (top, left) = (newTop & 0xFF, newLeft & 0xFF);
    }

    /// <summary>
    /// Decodes and dequantises the coefficients of a 4x4 block from position <paramref name="n"/> on. Returns the
    /// position after the last one.
    /// </summary>
    private static int ParseBlock(ref Vp8BoolReader r, ReadOnlySpan<byte> probabilities, int context, int dcStep, int acStep, int n, scoped Span<short> output)
    {
        ReadOnlySpan<byte> zigzag = Vp8Tables.Zigzag;
        // Local copies stay in registers.
        ulong value = r.Value;
        uint range = r.Range;
        int bits = r.Bits;
        ReadOnlySpan<byte> p = probabilities.Slice(n * PositionSize + context * Vp8Tables.Probabilities, Vp8Tables.Probabilities);
        int step = n > 0 ? acStep : dcStep;
        output = output[..16];
        for (; n < 16; n++, step = acStep)
        {
            if (Bit(ref r, ref value, ref range, ref bits, p[0]) == 0) goto done;
            while (Bit(ref r, ref value, ref range, ref bits, p[1]) == 0)
            {
                if (++n == 16) goto done;
                p = probabilities.Slice(n * PositionSize, Vp8Tables.Probabilities);
                step = acStep;
            }
            int v;
            if (Bit(ref r, ref value, ref range, ref bits, p[2]) == 0)
            {
                v = 1;
                p = probabilities.Slice((n + 1) * PositionSize + Vp8Tables.Probabilities, Vp8Tables.Probabilities);
            }
            else
            {
                if (Bit(ref r, ref value, ref range, ref bits, p[3]) == 0)
                    v = Bit(ref r, ref value, ref range, ref bits, p[4]) == 0 ? 2 : 3 + Bit(ref r, ref value, ref range, ref bits, p[5]);
                else
                {
                    (r.Value, r.Range, r.Bits) = (value, range, bits);
                    v = LargeValue(ref r, p);
                    (value, range, bits) = (r.Value, r.Range, r.Bits);
                }
                p = probabilities.Slice((n + 1) * PositionSize + 2 * Vp8Tables.Probabilities, Vp8Tables.Probabilities);
            }
            // The sign has even odds.
            if (bits < 0) Refill(ref r, ref value, ref bits);
            uint split = range >> 1;
            int sign = (int)(split - (uint)(value >> bits)) >> 31;
            value -= (ulong)(split + 1 & (uint)sign) << bits;
            range = range + (uint)sign | 1;
            bits--;
            output[zigzag[n]] = (short)(((v ^ sign) - sign) * step);
        }
    done:
        (r.Value, r.Range, r.Bits) = (value, range, bits);
        return n;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Bit(ref Vp8BoolReader r, ref ulong value, ref uint range, ref int bits, uint probability)
        {
            if (bits < 0) Refill(ref r, ref value, ref bits);
            return Vp8BoolReader.Step(ref value, ref range, ref bits, probability);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Refill(ref Vp8BoolReader r, ref ulong value, ref int bits)
        {
            (r.Value, r.Bits) = (value, bits);
            r.Load();
            (value, bits) = (r.Value, r.Bits);
        }
    }

    private static int LargeValue(ref Vp8BoolReader r, ReadOnlySpan<byte> p)
    {
        if (r.Bit(p[6]) == 0)
        {
            if (r.Bit(p[7]) == 0) return 5 + r.Bit(159);
            int w = 7 + 2 * r.Bit(165);
            return w + r.Bit(145);
        }
        int bit1 = r.Bit(p[8]), category = 2 * bit1 + r.Bit(p[9 + bit1]), v = 0;
        ReadOnlySpan<byte> table = category switch
        {
            0 => Vp8Tables.Category3, 1 => Vp8Tables.Category4, 2 => Vp8Tables.Category5, _ => Vp8Tables.Category6,
        };
        foreach (byte t in table) v += v + r.Bit(t);
        return v + 3 + (8 << category);
    }
}
