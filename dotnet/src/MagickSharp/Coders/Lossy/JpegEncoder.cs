using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Baseline and progressive JPEG encoder producing the same bytes as libjpeg-turbo. MCU rows are transformed and turned
/// into Huffman tokens in parallel; the bit stream is then written in order.
/// </summary>
internal sealed class JpegEncoder(int width, int height, JpegColorSpace input, int step)
{
    internal sealed class Component
    {
        internal byte Id;
        internal int H = 1, V = 1, Table, Index, BlocksWide, BlocksHigh, BlockStride;
        /// <summary>Quantisation table when it is not the one numbered like the Huffman tables.</summary>
        internal int? QuantIndex;
        internal int Quant => QuantIndex ?? Table;
        internal short[] Coefficients = [];
    }

    // Token: symbol | class << 8 | extra bit count << 11 | extra bits << 16. Classes: DC 0/1, AC 2/3, none 4.
    private const uint RawClass = 4u << 8, RestartToken = 5u << 8;
    private const int Classes = 6;

    internal delegate void RowSource(int y, Span<byte> interleaved);

    internal Component[] Components { get; } = Build(input, step);
    internal ushort[]?[] QuantTables { get; } = new ushort[4][];
    /// <summary>TIFF keeps the tables, see <see cref="WriteTables"/>, apart from its strips.</summary>
    internal bool OmitQuantTables { get; set; }
    internal bool OmitHuffmanTables { get; set; }
    internal bool Progressive { get; set; }
    internal bool Optimize { get; set; } = true;
    internal bool Arithmetic { get; set; }
    internal JpegDctMethod DctMethod { get; set; }
    internal int RestartInterval { get; set; }
    internal bool WriteJfif { get; set; } = input is not (JpegColorSpace.Cmyk or JpegColorSpace.Unknown);
    internal int DensityUnit { get; set; }
    internal int DensityX { get; set; } = 1;
    internal int DensityY { get; set; } = 1;

    private readonly bool _adobe = input == JpegColorSpace.Cmyk;
    private readonly JpegFdct?[] _transforms = new JpegFdct?[4];
    private int _maxH, _maxV, _mcusWide, _mcusHigh;

    private static Component[] Build(JpegColorSpace space, int samples) => space switch
    {
        // Any samples, stored as they are.
        JpegColorSpace.Unknown => [.. Enumerable.Range(0, samples).Select(i => new Component { Id = (byte)i, Index = i })],
        JpegColorSpace.Grayscale => [new() { Id = 1 }],
        JpegColorSpace.Cmyk =>
        [
            new() { Id = 1, H = 2, V = 2 }, new() { Id = 2, Table = 1, Index = 1 }, new() { Id = 3, Table = 1, Index = 2 },
            new() { Id = 4, H = 2, V = 2, Index = 3 },
        ],
        _ => [new() { Id = 1, H = 2, V = 2 }, new() { Id = 2, Table = 1, Index = 1 }, new() { Id = 3, Table = 1, Index = 2 }],
    };

    private static ReadOnlySpan<byte> Luminance =>
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    private static ReadOnlySpan<byte> Chrominance =>
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    /// <param name="limit">The largest value: 255 keeps the file baseline.</param>
    internal void SetQuality(int luminance, int chrominance, int limit = 255)
    {
        QuantTables[0] = Scale(Luminance, luminance, limit);
        QuantTables[1] = Scale(Chrominance, chrominance, limit);

        static ushort[] Scale(ReadOnlySpan<byte> table, int quality, int limit)
        {
            quality = Math.Clamp(quality, 1, 100);
            int percent = quality < 50 ? 5000 / quality : 200 - quality * 2;
            ushort[] t = new ushort[64];
            for (int i = 0; i < 64; i++) t[i] = (ushort)Math.Clamp((table[i] * percent + 50) / 100, 1, limit);
            return t;
        }
    }

    /// <summary>Scales a table for luma quality 50 like the standard ones, but without the limit of 255.</summary>
    internal void SetTable(int index, ReadOnlySpan<uint> levels, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        long percent = quality < 50 ? 5000 / quality : 200 - quality * 2;
        ushort[] t = QuantTables[index] = new ushort[64];
        for (int i = 0; i < 64; i++) t[i] = (ushort)Math.Clamp((levels[i] * percent + 50) / 100, 1, 32767);
        foreach (Component c in Components.AsSpan(Math.Min(index, Components.Length))) c.QuantIndex = index;
    }

    // ---- File structure ------------------------------------------------------------------------------------------

    /// <param name="writeMarkers">Adds comment and application markers after the file header.</param>
    internal void Encode(RowSource source, IBufferWriter<byte> output, Action<IBufferWriter<byte>>? writeMarkers = null)
    {
        if (width > 65500 || height > 65500) throw new MagickException("Maximum supported image dimension is 65500 pixels");
        Layout();
        output.Write<byte>([0xFF, 0xD8]);
        if (WriteJfif)
        {
            Span<byte> jfif = [0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, (byte)DensityUnit, 0, 0, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(jfif[12..], (ushort)DensityX);
            BinaryPrimitives.WriteUInt16BigEndian(jfif[14..], (ushort)DensityY);
            output.Write(jfif);
        }
        if (_adobe) output.Write<byte>([0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 2]);
        writeMarkers?.Invoke(output);
        WriteFrameHeader(output);
        if (Progressive || Arithmetic) EncodeProgressive(source, output);
        else EncodeSequential(source, output);
        output.Write<byte>([0xFF, 0xD9]);
    }

    internal void Layout()
    {
        int blocks = 0;
        foreach (Component c in Components)
        {
            if (c.H is < 1 or > 4 || c.V is < 1 or > 4) throw new MagickException("bogus sampling factors");
            _maxH = Math.Max(_maxH, c.H);
            _maxV = Math.Max(_maxV, c.V);
            blocks += c.H * c.V;
        }
        if (Components.Length > 1 && blocks > 10) throw new MagickException("sampling factors too large for interleaved scan");
        foreach (Component c in Components)
        {
            if (_maxH % c.H != 0 || _maxV % c.V != 0) throw new MagickException("fractional sampling not implemented yet");
            c.BlocksWide = (width * c.H + _maxH * 8 - 1) / (_maxH * 8);
            c.BlocksHigh = (height * c.V + _maxV * 8 - 1) / (_maxV * 8);
            // Two blocks are transformed at a time.
            c.BlockStride = c.BlocksWide + 1 & ~1;
            _transforms[c.Quant] ??= new(QuantTables[c.Quant]!, DctMethod);
        }
        _mcusWide = (width + _maxH * 8 - 1) / (_maxH * 8);
        _mcusHigh = (height + _maxV * 8 - 1) / (_maxV * 8);
    }

    /// <summary>A stream with nothing but the tables that abbreviated images refer to.</summary>
    internal void WriteTables(IBufferWriter<byte> output, bool quantization, bool huffman)
    {
        output.Write<byte>([0xFF, 0xD8]);
        if (quantization) WriteQuantTables(output);
        for (int t = 0; t < 2 && huffman; t++)
        {
            if (!Array.Exists(Components, c => c.Table == t)) continue;
            WriteTable(output, t, HuffmanCode.Standard(t, ac: false));
            WriteTable(output, t | 0x10, HuffmanCode.Standard(t, ac: true));
        }
        output.Write<byte>([0xFF, 0xD9]);
    }

    private void WriteQuantTables(IBufferWriter<byte> output)
    {
        Span<byte> dqt = stackalloc byte[133];
        for (int t = 0; t < 4; t++)
        {
            if (!Array.Exists(Components, c => c.Quant == t)) continue;
            ushort[] q = QuantTables[t]!;
            bool wide = IsWide(q);
            dqt[0] = 0xFF;
            dqt[1] = 0xDB;
            dqt[3] = wide ? (byte)131 : (byte)67;
            dqt[4] = (byte)(wide ? t | 0x10 : t);
            if (wide) for (int i = 0; i < 64; i++) BinaryPrimitives.WriteUInt16BigEndian(dqt[(5 + 2 * i)..], q[JpegDecoder.Natural[i]]);
            else for (int i = 0; i < 64; i++) dqt[5 + i] = (byte)q[JpegDecoder.Natural[i]];
            output.Write(dqt[..(dqt[3] + 2)]);
        }
    }

    /// <summary>Whether a table that is used has values that baseline JPEG does not allow.</summary>
    internal bool HasWideTables => Array.Exists(Components, c => IsWide(QuantTables[c.Quant]));

    private static bool IsWide(ushort[]? table) => table.AsSpan().ContainsAnyExceptInRange((ushort)0, (ushort)255);

    private void WriteFrameHeader(IBufferWriter<byte> output)
    {
        if (!OmitQuantTables) WriteQuantTables(output);
        int n = Components.Length;
        Span<byte> sof = stackalloc byte[10 + 3 * n];
        sof[0] = 0xFF;
        sof[1] = (Arithmetic, Progressive) switch { (true, false) => 0xC9, (true, true) => 0xCA, (_, true) => 0xC2,
            _ => HasWideTables ? (byte)0xC1 : (byte)0xC0 };
        BinaryPrimitives.WriteUInt16BigEndian(sof[2..], (ushort)(8 + 3 * n));
        sof[4] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(sof[5..], (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(sof[7..], (ushort)width);
        sof[9] = (byte)n;
        for (int i = 0; i < n; i++)
        {
            Component c = Components[i];
            (sof[10 + i * 3], sof[11 + i * 3], sof[12 + i * 3]) = (c.Id, (byte)(c.H << 4 | c.V), (byte)c.Quant);
        }
        output.Write(sof);
    }

    private static void WriteTable(IBufferWriter<byte> output, int id, HuffmanCode table)
    {
        Span<byte> head = stackalloc byte[21];
        head[0] = 0xFF;
        head[1] = 0xC4;
        BinaryPrimitives.WriteUInt16BigEndian(head[2..], (ushort)(19 + table.Count));
        head[4] = (byte)id;
        table.Bits.AsSpan(1, 16).CopyTo(head[5..]);
        output.Write(head);
        output.Write(table.Values.AsSpan(0, table.Count));
    }

    private void WriteRestartInterval(IBufferWriter<byte> output)
    {
        if (RestartInterval != 0)
            output.Write<byte>([0xFF, 0xDD, 0, 4, (byte)(RestartInterval >> 8), (byte)RestartInterval]);
    }

    private static void WriteScanHeader(IBufferWriter<byte> output, ReadOnlySpan<Component> scan, int ss, int se, int ah, int al)
    {
        int n = scan.Length;
        Span<byte> sos = stackalloc byte[8 + 2 * n];
        sos[0] = 0xFF;
        sos[1] = 0xDA;
        sos[3] = (byte)(6 + 2 * n);
        sos[4] = (byte)n;
        for (int i = 0; i < n; i++)
        {
            sos[5 + i * 2] = scan[i].Id;
            sos[6 + i * 2] = (byte)((ss == 0 && ah == 0 ? scan[i].Table << 4 : 0) | (se != 0 ? scan[i].Table : 0));
        }
        (sos[5 + n * 2], sos[6 + n * 2], sos[7 + n * 2]) = ((byte)ss, (byte)se, (byte)(ah << 4 | al));
        output.Write(sos);
    }

    // ---- Samples to coefficients ---------------------------------------------------------------------------------

    /// <summary>Working storage of one thread: the converted and the downsampled samples of one iMCU row.</summary>
    private sealed class Planes : IDisposable
    {
        internal readonly int Stride, Size;
        internal readonly byte[] Row, Full, Down;

        internal Planes(JpegEncoder e, int width, int step)
        {
            // Slack for whole vectors behind the padded width.
            Stride = e._mcusWide * e._maxH * 8 + 64;
            Size = Stride * e._maxV * 8;
            Row = ArrayPool<byte>.Shared.Rent(width * step);
            Full = ArrayPool<byte>.Shared.Rent(Size * e.Components.Length);
            Down = ArrayPool<byte>.Shared.Rent(Size);
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(Row);
            ArrayPool<byte>.Shared.Return(Full);
            ArrayPool<byte>.Shared.Return(Down);
        }
    }

    private void Convert(RowSource source, int mcuRow, Planes p)
    {
        int first = mcuRow * _maxV * 8, rows = Math.Min(_maxV * 8, height - first), size = p.Size, n = Components.Length;
        Span<byte> row = p.Row.AsSpan(0, width * step);
        for (int y = 0; y < rows; y++)
        {
            source(first + y, row);
            Span<byte> a = p.Full.AsSpan(y * p.Stride, p.Stride);
            if (n == 1)
            {
                if (step == 1) row.CopyTo(a);
                else JpegDownsampler.Split1(row, step, a, width);
                continue;
            }
            if (input == JpegColorSpace.Unknown && n != 3)
            {
                for (int i = 0; i < n; i++) JpegDownsampler.Split1(row[i..], step, p.Full.AsSpan(i * size + y * p.Stride, p.Stride), width);
                continue;
            }
            Span<byte> b = p.Full.AsSpan(size + y * p.Stride, p.Stride), c = p.Full.AsSpan(2 * size + y * p.Stride, p.Stride);
            JpegDownsampler.Split3(row, step, a, b, c, width);
            if (input is not (JpegColorSpace.YCbCr or JpegColorSpace.Unknown))
            {
                // CMYK arrives inverted: YCCK carries the YCbCr of 255-C etc.
                if (n == 4)
                {
                    CodecSimd.Invert(a[..width]);
                    CodecSimd.Invert(b[..width]);
                    CodecSimd.Invert(c[..width]);
                    JpegDownsampler.Split1(row[3..], step, p.Full.AsSpan(3 * size + y * p.Stride, p.Stride), width);
                }
                JpegDownsampler.RgbToYcc(a, b, c, width);
            }
        }
        // Complete the last row group before downsampling; whole groups are repeated after it.
        int padded = Math.Min((rows + _maxV - 1) / _maxV * _maxV, _maxV * 8);
        for (int i = 0; i < n; i++)
        {
            Span<byte> plane = p.Full.AsSpan(i * size, size);
            for (int y = 0; y < rows; y++)
            {
                Span<byte> r = plane.Slice(y * p.Stride, p.Stride);
                r[width..].Fill(r[width - 1]);
            }
            for (int y = rows; y < padded; y++) plane.Slice((rows - 1) * p.Stride, p.Stride).CopyTo(plane[(y * p.Stride)..]);
        }
    }

    /// <summary>Transforms the block rows of a component inside one iMCU row.</summary>
    private void Transform(Component c, int mcuRow, Planes p, Span<short> coefficients, Span<ulong> masks)
    {
        Span<byte> samples = p.Full.AsSpan(c.Index * p.Size, p.Size);
        int first = mcuRow * _maxV * 8, groups = Math.Min((height - first + _maxV - 1) / _maxV, 8), have = groups * c.V;
        int n = c.BlocksWide * 8, h = _maxH / c.H, v = _maxV / c.V;
        if (h != 1 || v != 1)
        {
            Span<byte> down = p.Down.AsSpan(0, p.Size);
            for (int y = 0; y < have; y++)
            {
                ReadOnlySpan<byte> s = samples[(y * v * p.Stride)..];
                Span<byte> d = down[(y * p.Stride)..];
                if (h == 2 && v == 1) JpegDownsampler.H2V1(s, d, n);
                else if (h == 2 && v == 2) JpegDownsampler.H2V2(s, s[p.Stride..], d, n);
                else JpegDownsampler.Box(s, p.Stride, d, n, h, v);
            }
            samples = down;
        }
        for (int y = have; y < c.V * 8; y++) samples.Slice((have - 1) * p.Stride, p.Stride).CopyTo(samples[(y * p.Stride)..]);
        JpegFdct transform = _transforms[c.Quant]!;
        int blockRows = Math.Min(c.V, c.BlocksHigh - mcuRow * c.V);
        for (int y = 0; y < blockRows; y++)
            transform.ForwardRow(samples[(y * 8 * p.Stride)..], p.Stride, c.BlocksWide, coefficients[(y * c.BlockStride * 64)..],
                masks[(y * c.BlockStride)..]);
    }

    // ---- Tokens --------------------------------------------------------------------------------------------------

    /// <summary>A growable run of tokens with the histogram needed for optimal Huffman tables.</summary>
    private sealed class TokenList : IDisposable
    {
        internal uint[] Data = ArrayPool<uint>.Shared.Rent(1 << 16);
        internal int Count;
        internal readonly int[] Histogram = new int[Classes << 8];
        internal int FirstRow;
        // Baseline ranges: position and raw value of each component's first DC, and the last DC value.
        internal readonly int[] FirstToken = [-1, -1, -1, -1], FirstDc = new int[4], LastDc = new int[4];

        internal void Reserve(int n)
        {
            if (Data.Length - Count >= n) return;
            uint[] bigger = ArrayPool<uint>.Shared.Rent(checked(Math.Max(Data.Length * 2, Count + n)));
            Data.AsSpan(0, Count).CopyTo(bigger);
            ArrayPool<uint>.Shared.Return(Data);
            Data = bigger;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(uint token)
        {
            Data[Count++] = token;
            Histogram[token & 0x7FF]++;
        }

        public void Dispose() => ArrayPool<uint>.Shared.Return(Data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DcToken(int difference, int table)
    {
        int s = difference >> 31, n = 32 - BitOperations.LeadingZeroCount((uint)((difference ^ s) - s));
        return (uint)n | (uint)table << 8 | (uint)n << 11 | (uint)((difference + s) & ((1 << n) - 1)) << 16;
    }

    /// <summary>Tokens of the AC coefficients of one block.</summary>
    private static void AddAc(TokenList list, ReadOnlySpan<short> block, ulong mask, uint table)
    {
        block = block[..64];
        Span<uint> tokens = list.Data.AsSpan(list.Count, 68);
        Span<int> counts = list.Histogram.AsSpan(0, Classes << 8);
        int n = 0, previous = 0;
        table = (table + 2) << 8;
        for (mask &= ~1UL; mask != 0; mask &= mask - 1)
        {
            int k = BitOperations.TrailingZeroCount(mask), run = k - previous - 1;
            previous = k;
            while (run > 15)
            {
                tokens[n++] = table | 0xF0;
                counts[(int)(table | 0xF0)]++;
                run -= 16;
            }
            int v = block[k], s = v >> 31, size = 32 - BitOperations.LeadingZeroCount((uint)((v ^ s) - s));
            uint symbol = table | (uint)(run << 4 | size);
            tokens[n++] = symbol | (uint)size << 11 | (uint)((v + s) & ((1 << size) - 1)) << 16;
            counts[(int)symbol]++;
        }
        if (previous != 63)
        {
            tokens[n++] = table;
            counts[(int)table]++;
        }
        list.Count += n;
    }

    // ---- Sequential ----------------------------------------------------------------------------------------------

    private void EncodeSequential(RowSource source, IBufferWriter<byte> output)
    {
        ConcurrentBag<TokenList> ranges = [];
        List<TokenList> ordered = [];
        try
        {
            RowParallel.ForRange(_mcusHigh, (long)width * Components.Length * _maxV * 8 * 2, (from, to) =>
            {
                TokenList list = new() { FirstRow = from };
                ranges.Add(list);
                using Planes planes = new(this, width, step);
                short[][] coefficients = new short[Components.Length][];
                ulong[][] masks = new ulong[Components.Length][];
                foreach (Component c in Components)
                {
                    coefficients[c.Index] = ArrayPool<short>.Shared.Rent(c.V * c.BlockStride * 64);
                    masks[c.Index] = ArrayPool<ulong>.Shared.Rent(c.V * c.BlockStride);
                }
                try
                {
                    for (int row = from; row < to; row++)
                    {
                        Convert(source, row, planes);
                        foreach (Component c in Components) Transform(c, row, planes, coefficients[c.Index], masks[c.Index]);
                        if (Components.Length == 1) TokenizeSingle(list, row, coefficients[0], masks[0]);
                        else TokenizeInterleaved(list, row, coefficients, masks);
                    }
                }
                finally
                {
                    foreach (short[] a in coefficients) if (a is not null) ArrayPool<short>.Shared.Return(a);
                    foreach (ulong[] a in masks) if (a is not null) ArrayPool<ulong>.Shared.Return(a);
                }
            });
            ordered.AddRange(ranges.OrderBy(r => r.FirstRow));

            // Every range started with unknown DC predictions: fill in the first differences.
            int[] histogram = new int[Classes << 8], last = new int[4];
            foreach (TokenList r in ordered)
            {
                foreach (Component c in Components)
                {
                    if (r.FirstToken[c.Index] >= 0)
                    {
                        uint t = DcToken(r.FirstDc[c.Index] - last[c.Index], c.Table);
                        r.Data[r.FirstToken[c.Index]] = t;
                        r.Histogram[t & 0x7FF]++;
                    }
                    last[c.Index] = r.LastDc[c.Index];
                }
                System.Numerics.Tensors.TensorPrimitives.Add<int>(histogram, r.Histogram, histogram);
            }

            uint[] codes = new uint[Classes << 8];
            for (int t = 0; t < 2; t++)
            {
                if (!Array.Exists(Components, c => c.Table == t)) continue;
                HuffmanCode dc = Optimize ? HuffmanCode.Optimal(histogram.AsSpan(t << 8, 256)) : HuffmanCode.Standard(t, ac: false);
                HuffmanCode ac = Optimize ? HuffmanCode.Optimal(histogram.AsSpan((t + 2) << 8, 256)) : HuffmanCode.Standard(t, ac: true);
                if (!OmitHuffmanTables)
                {
                    WriteTable(output, t, dc);
                    WriteTable(output, t | 0x10, ac);
                }
                dc.Assign(codes.AsSpan(t << 8, 256));
                ac.Assign(codes.AsSpan((t + 2) << 8, 256));
            }
            WriteRestartInterval(output);
            WriteScanHeader(output, Components, 0, 63, 0, 0);
            BitWriter bits = new(output);
            foreach (TokenList r in ordered) bits.Write(r.Data.AsSpan(0, r.Count), codes);
            bits.Flush();
        }
        finally
        {
            foreach (TokenList r in ranges) r.Dispose();
        }
    }

    /// <summary>Starts an MCU: emits a restart marker when due and reports whether predictions were reset.</summary>
    private void Restart(TokenList list, long mcu)
    {
        if (RestartInterval == 0 || mcu % RestartInterval != 0) return;
        if (mcu != 0) list.Add(RestartToken);
        // From here on the prediction is known: nothing to fill in later.
        list.LastDc.AsSpan().Clear();
        for (int i = 0; i < 4; i++) if (list.FirstToken[i] == -1) list.FirstToken[i] = -2;
    }

    private static void AddDc(TokenList list, Component c, int dc)
    {
        if (list.FirstToken[c.Index] == -1)
        {
            list.FirstToken[c.Index] = list.Count++;
            list.FirstDc[c.Index] = dc;
        }
        else list.Add(DcToken(dc - list.LastDc[c.Index], c.Table));
        list.LastDc[c.Index] = dc;
    }

    private void TokenizeSingle(TokenList list, int row, ReadOnlySpan<short> coefficients, ReadOnlySpan<ulong> masks)
    {
        Component c = Components[0];
        int rows = Math.Min(c.V, c.BlocksHigh - row * c.V);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < c.BlocksWide; x++)
            {
                list.Reserve(72);
                Restart(list, (long)(row * c.V + y) * c.BlocksWide + x);
                int b = y * c.BlockStride + x;
                ReadOnlySpan<short> block = coefficients.Slice(b * 64, 64);
                AddDc(list, c, block[0]);
                AddAc(list, block, masks[b], (uint)c.Table);
            }
        }
    }

    private void TokenizeInterleaved(TokenList list, int row, short[][] coefficients, ulong[][] masks)
    {
        for (int mcu = 0; mcu < _mcusWide; mcu++)
        {
            list.Reserve(720);
            Restart(list, (long)row * _mcusWide + mcu);
            foreach (Component c in Components)
            {
                ReadOnlySpan<short> all = coefficients[c.Index];
                ReadOnlySpan<ulong> flags = masks[c.Index];
                for (int y = 0; y < c.V; y++)
                {
                    bool real = row * c.V + y < c.BlocksHigh;
                    for (int h = 0; h < c.H; h++)
                    {
                        int x = mcu * c.H + h, b = y * c.BlockStride + x;
                        if (real && x < c.BlocksWide)
                        {
                            ReadOnlySpan<short> block = all.Slice(b * 64, 64);
                            AddDc(list, c, block[0]);
                            AddAc(list, block, flags[b], (uint)c.Table);
                        }
                        else
                        {
                            // Padding block: the previous DC again and no AC.
                            list.Add((uint)c.Table << 8);
                            list.Add((uint)(c.Table + 2) << 8);
                        }
                    }
                }
            }
        }
    }

    // ---- Progressive (jcphuff.c) ---------------------------------------------------------------------------------

    private readonly record struct Scan(int Component, int Ss, int Se, int Ah, int Al);

    /// <summary>jpeg_simple_progression(); component -1 stands for all of them, interleaved.</summary>
    private List<Scan> Script()
    {
        if (Components.Length == 3)
            return
            [
                new(-1, 0, 0, 0, 1), new(0, 1, 5, 0, 2), new(2, 1, 63, 0, 1), new(1, 1, 63, 0, 1), new(0, 6, 63, 0, 2),
                new(0, 1, 63, 2, 1), new(-1, 0, 0, 1, 0), new(2, 1, 63, 1, 0), new(1, 1, 63, 1, 0), new(0, 1, 63, 1, 0),
            ];
        List<Scan> l = [new(-1, 0, 0, 0, 1)];
        void Each(int ss, int se, int ah, int al) { for (int i = 0; i < Components.Length; i++) l.Add(new(i, ss, se, ah, al)); }
        Each(1, 5, 0, 2);
        Each(6, 63, 0, 2);
        Each(1, 63, 2, 1);
        l.Add(new(-1, 0, 0, 1, 0));
        Each(1, 63, 1, 0);
        return l;
    }

    private void EncodeProgressive(RowSource source, IBufferWriter<byte> output)
    {
        List<Scan> script = Progressive ? Script() : [new(-1, 0, 63, 0, 0)];
        PooledBufferWriter[] results = new PooledBufferWriter[script.Count];
        try
        {
            foreach (Component c in Components)
                c.Coefficients = ArrayPool<short>.Shared.Rent(checked(c.BlockStride * c.BlocksHigh * 64));
            RowParallel.ForRange(_mcusHigh, (long)width * Components.Length * _maxV * 8, (from, to) =>
            {
                using Planes planes = new(this, width, step);
                ulong[] masks = ArrayPool<ulong>.Shared.Rent(4 * (_mcusWide * _maxH + 2));
                try
                {
                    for (int row = from; row < to; row++)
                    {
                        Convert(source, row, planes);
                        foreach (Component c in Components)
                            Transform(c, row, planes, c.Coefficients.AsSpan(row * c.V * c.BlockStride * 64), masks);
                    }
                }
                finally { ArrayPool<ulong>.Shared.Return(masks); }
            });
            // Scans are independent of each other. Start the long ones first: they are at the end of the script.
            int threads = RowParallel.ThreadCount(script.Count, (long)width * height / 4);
            RowParallel.Run(script.Count, threads, i =>
            {
                int k = script.Count - 1 - i;
                results[k] = new();
                EncodeScan(script[k], results[k]);
            });
            for (int i = 0; i < results.Length; i++) output.Write(results[i].WrittenSpan);
        }
        finally
        {
            foreach (PooledBufferWriter? r in results) r?.Dispose();
            foreach (Component c in Components)
            {
                if (c.Coefficients.Length > 0) ArrayPool<short>.Shared.Return(c.Coefficients);
                c.Coefficients = [];
            }
        }
    }

    private void EncodeScan(Scan scan, PooledBufferWriter output)
    {
        Component[] components = scan.Component < 0 ? Components : [Components[scan.Component]];
        if (Arithmetic)
        {
            EncodeArithmetic(scan, components, output);
            return;
        }
        using TokenList list = new();
        if (scan.Ss == 0) TokenizeDc(list, components, scan);
        else if (scan.Ah == 0) TokenizeAcFirst(list, components[0], scan);
        else new Refinement(list, components[0], RestartInterval).Tokenize(scan);

        uint[] codes = new uint[Classes << 8];
        if (scan.Ss != 0 || scan.Ah == 0)
        {
            foreach (int t in components.Select(c => c.Table).Distinct())
            {
                int c = scan.Ss == 0 ? t : t + 2;
                HuffmanCode table = HuffmanCode.Optimal(list.Histogram.AsSpan(c << 8, 256));
                WriteTable(output, scan.Ss == 0 ? t : t | 0x10, table);
                table.Assign(codes.AsSpan(c << 8, 256));
            }
        }
        // The interval is announced once, before the first scan.
        if (scan is { Ss: 0, Ah: 0 }) WriteRestartInterval(output);
        WriteScanHeader(output, components, scan.Ss, scan.Se, scan.Ah, scan.Al);
        BitWriter bits = new(output);
        bits.Write(list.Data.AsSpan(0, list.Count), codes);
        bits.Flush();
    }

    private void EncodeArithmetic(Scan scan, Component[] components, PooledBufferWriter output)
    {
        Span<byte> conditioning = stackalloc byte[12];
        int n = 4;
        for (int t = 0; t < 2; t++)
        {
            if (!Array.Exists(components, c => c.Table == t)) continue;
            if (scan is { Ss: 0, Ah: 0 }) (conditioning[n], conditioning[n + 1], n) = ((byte)t, 0x10, n + 2);
            if (scan.Se != 0) (conditioning[n], conditioning[n + 1], n) = ((byte)(t + 16), JpegArithmetic.DefaultK, n + 2);
        }
        (conditioning[0], conditioning[1], conditioning[2], conditioning[3]) = (0xFF, 0xCC, 0, (byte)(n - 2));
        if (n > 4) output.Write(conditioning[..n]);
        if (scan is { Ss: 0, Ah: 0 }) WriteRestartInterval(output);
        WriteScanHeader(output, components, scan.Ss, scan.Se, scan.Ah, scan.Al);

        JpegArithmeticWriter w = new(output, RestartInterval);
        bool single = components.Length == 1;
        int wide = single ? components[0].BlocksWide : _mcusWide, high = single ? components[0].BlocksHigh : _mcusHigh;
        Span<int> raw = stackalloc int[4];
        ReadOnlySpan<short> empty = stackalloc short[64];
        for (int row = 0; row < high; row++)
            for (int mcu = 0; mcu < wide; mcu++)
            {
                if (mcu == 0) Cancellation.Check();
                w.Restart();
                foreach (Component c in components)
                    for (int b = 0, blocks = single ? 1 : c.H * c.V; b < blocks; b++)
                    {
                        int x = single ? mcu : mcu * c.H + b % c.H, y = single ? row : row * c.V + b / c.H;
                        bool real = x < c.BlocksWide && y < c.BlocksHigh;
                        // Blocks that fill up the last MCUs repeat the DC value.
                        ReadOnlySpan<short> block = real ? c.Coefficients.AsSpan((y * c.BlockStride + x) * 64, 64) : empty;
                        if (real) raw[c.Index] = block[0];
                        if (scan.Ss == 0)
                        {
                            int dc = raw[c.Index] >> scan.Al;
                            if (scan.Ah == 0) w.Dc(c.Index, c.Table, dc);
                            else w.Raw((dc & 1) != 0);
                        }
                        if (scan.Se == 0) continue;
                        if (scan.Ah == 0) w.Ac(c.Table, block, Math.Max(scan.Ss, 1), scan.Se, scan.Al);
                        else w.RefineAc(c.Table, block, scan.Ss, scan.Se, scan.Ah, scan.Al);
                    }
            }
        w.Finish();
    }

    private void TokenizeDc(TokenList list, Component[] components, Scan scan)
    {
        bool single = components.Length == 1;
        int wide = single ? components[0].BlocksWide : _mcusWide, high = single ? components[0].BlocksHigh : _mcusHigh;
        list.FirstToken.AsSpan().Fill(-2);
        Span<int> raw = stackalloc int[4];
        for (int row = 0; row < high; row++)
        {
            Cancellation.Check();
            for (int mcu = 0; mcu < wide; mcu++)
            {
                list.Reserve(16);
                Restart(list, (long)row * wide + mcu);
                foreach (Component c in components)
                {
                    int ch = single ? 1 : c.H, cv = single ? 1 : c.V;
                    for (int y = 0; y < cv; y++)
                    {
                        for (int h = 0; h < ch; h++)
                        {
                            int x = mcu * ch + h, by = row * cv + y;
                            if (x < c.BlocksWide && by < c.BlocksHigh) raw[c.Index] = c.Coefficients[(by * c.BlockStride + x) * 64];
                            int v = raw[c.Index] >> scan.Al;
                            if (scan.Ah == 0) AddDc(list, c, v);
                            else list.Add(RawClass | 1u << 11 | (uint)(v & 1) << 16);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Which zigzag positions stay non-zero after the point transform |v| &gt;&gt; al.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Significant(ReadOnlySpan<short> block, int al)
    {
        ulong mask = 0;
        Vector256<short> limit = Vector256.Create((short)((1 << al) - 1));
        for (int i = 48; i >= 0; i -= 16)
        {
            var v = Vector256.Abs(Vector256.Create(block.Slice(i, 16)));
            mask = mask << 16 | Vector256.ExtractMostSignificantBits(
                Vector256.GreaterThan(v, limit));
        }
        return mask;
    }

    private void TokenizeAcFirst(TokenList list, Component c, Scan scan)
    {
        ulong band = ulong.MaxValue >> (63 - scan.Se) & ulong.MaxValue << scan.Ss;
        uint table = (uint)(c.Table + 2) << 8;
        int endOfBand = 0;
        for (int by = 0; by < c.BlocksHigh; by++)
        {
            ReadOnlySpan<short> row = c.Coefficients.AsSpan(by * c.BlockStride * 64, c.BlockStride * 64);
            for (int x = 0; x < c.BlocksWide; x++)
            {
                list.Reserve(72);
                if (RestartInterval != 0 && ((long)by * c.BlocksWide + x) % RestartInterval == 0 && (by | x) != 0)
                {
                    AddEndOfBand(list, table, ref endOfBand);
                    list.Add(RestartToken);
                }
                ReadOnlySpan<short> block = row.Slice(x * 64, 64);
                ulong mask = Significant(block, scan.Al) & band;
                int previous = scan.Ss - 1;
                if (mask != 0) AddEndOfBand(list, table, ref endOfBand);
                for (; mask != 0; mask &= mask - 1)
                {
                    int k = BitOperations.TrailingZeroCount(mask), run = k - previous - 1;
                    previous = k;
                    for (; run > 15; run -= 16) list.Add(table | 0xF0);
                    int v = block[k], s = v >> 31, a = ((v ^ s) - s) >> scan.Al, size = 32 - BitOperations.LeadingZeroCount((uint)a);
                    list.Add(table | (uint)(run << 4 | size) | (uint)size << 11 | (uint)((a ^ s) & ((1 << size) - 1)) << 16);
                }
                if (previous != scan.Se && ++endOfBand == 0x7FFF) AddEndOfBand(list, table, ref endOfBand);
            }
        }
        list.Reserve(2);
        AddEndOfBand(list, table, ref endOfBand);
    }

    private static void AddEndOfBand(TokenList list, uint table, ref int run)
    {
        if (run == 0) return;
        int n = 31 - BitOperations.LeadingZeroCount((uint)run);
        list.Add(table | (uint)n << 4 | (uint)n << 11 | (uint)(run & ((1 << n) - 1)) << 16);
        run = 0;
    }

    /// <summary>encode_mcu_AC_refine().</summary>
    private sealed class Refinement(TokenList list, Component c, int restartInterval)
    {
        private const int MaxCorrectionBits = 1000;
        // Correction bits of finished blocks waiting for their end-of-band run, then those of the current block.
        private readonly byte[] _bits = new byte[MaxCorrectionBits + 64];
        private readonly uint _table = (uint)(c.Table + 2) << 8;
        private int _pending, _endOfBand;

        internal void Tokenize(Scan scan)
        {
            ulong band = ulong.MaxValue >> (63 - scan.Se) & ulong.MaxValue << scan.Ss;
            for (int by = 0; by < c.BlocksHigh; by++)
            {
                ReadOnlySpan<short> row = c.Coefficients.AsSpan(by * c.BlockStride * 64, c.BlockStride * 64);
                for (int x = 0; x < c.BlocksWide; x++)
                {
                    list.Reserve(256);
                    if (restartInterval != 0 && ((long)by * c.BlocksWide + x) % restartInterval == 0 && (by | x) != 0)
                    {
                        FlushEndOfBand();
                        list.Add(RestartToken);
                    }
                    Block(row.Slice(x * 64, 64), band, scan);
                }
            }
            list.Reserve(256);
            FlushEndOfBand();
        }

        private void Block(ReadOnlySpan<short> block, ulong band, Scan scan)
        {
            ulong mask = Significant(block, scan.Al) & band;
            // Positions whose magnitude became 1 in this scan; zero runs may not be folded into the end before the last.
            ulong fresh = mask & ~Significant(block, scan.Al + 1);
            int end = fresh == 0 ? scan.Ss : 63 - BitOperations.LeadingZeroCount(fresh);
            int previous = scan.Ss - 1, run = 0, start = _pending, count = 0;
            for (; mask != 0; mask &= mask - 1)
            {
                int k = BitOperations.TrailingZeroCount(mask);
                run += k - previous - 1;
                previous = k;
                while (run > 15 && k <= end)
                {
                    FlushEndOfBand();
                    list.Add(_table | 0xF0);
                    run -= 16;
                    AddBits(_bits.AsSpan(start, count));
                    (start, count) = (0, 0);
                }
                int v = block[k];
                if ((fresh >> k & 1) == 0)
                {
                    _bits[start + count++] = (byte)(Math.Abs((int)v) >> scan.Al & 1);
                    continue;
                }
                FlushEndOfBand();
                list.Add(_table | (uint)(run << 4 | 1) | 1u << 11 | (v < 0 ? 0u : 1u << 16));
                AddBits(_bits.AsSpan(start, count));
                (start, count, run) = (0, 0, 0);
            }
            if (run > 0 || previous != scan.Se || count > 0)
            {
                _endOfBand++;
                _pending += count;
                if (_endOfBand == 0x7FFF || _pending > MaxCorrectionBits - 63)
                {
                    list.Reserve(256);
                    FlushEndOfBand();
                }
            }
        }

        private void FlushEndOfBand()
        {
            if (_endOfBand == 0) return;
            AddEndOfBand(list, _table, ref _endOfBand);
            AddBits(_bits.AsSpan(0, _pending));
            _pending = 0;
        }

        private void AddBits(ReadOnlySpan<byte> bits)
        {
            while (!bits.IsEmpty)
            {
                int n = Math.Min(bits.Length, 15);
                uint v = 0;
                foreach (byte b in bits[..n]) v = v << 1 | b;
                list.Add(RawClass | (uint)n << 11 | v << 16);
                bits = bits[n..];
            }
        }
    }

    // ---- Huffman codes and bits ----------------------------------------------------------------------------------

    private sealed class HuffmanCode
    {
        internal readonly byte[] Bits = new byte[33], Values = new byte[256];
        internal int Count;

        internal static HuffmanCode Standard(int table, bool ac)
        {
            HuffmanCode h = new();
            ReadOnlySpan<byte> values = !ac ? JpegHuffmanTable.DcValues
                : table == 0 ? JpegHuffmanTable.AcLuminanceValues : JpegHuffmanTable.AcChrominanceValues;
            (ac ? table == 0 ? JpegHuffmanTable.AcLuminanceBits : JpegHuffmanTable.AcChrominanceBits
                : table == 0 ? JpegHuffmanTable.DcLuminanceBits : JpegHuffmanTable.DcChrominanceBits).CopyTo(h.Bits.AsSpan(1));
            values.CopyTo(h.Values);
            h.Count = values.Length;
            return h;
        }

        /// <summary>jpeg_gen_optimal_table(), including its tie breaking and length limiting.</summary>
        internal static HuffmanCode Optimal(ReadOnlySpan<int> counts)
        {
            HuffmanCode h = new();
            Span<long> frequency = stackalloc long[257];
            Span<int> size = stackalloc int[257], others = stackalloc int[257];
            size.Clear();
            others.Fill(-1);
            for (int i = 0; i < 256; i++) frequency[i] = counts[i];
            // The pseudo symbol guarantees that no code is all ones.
            frequency[256] = 1;
            while (true)
            {
                int c1 = -1, c2 = -1;
                long v = 1000000000;
                for (int i = 0; i <= 256; i++) if (frequency[i] != 0 && frequency[i] <= v) { v = frequency[i]; c1 = i; }
                v = 1000000000;
                for (int i = 0; i <= 256; i++) if (frequency[i] != 0 && frequency[i] <= v && i != c1) { v = frequency[i]; c2 = i; }
                if (c2 < 0) break;
                frequency[c1] += frequency[c2];
                frequency[c2] = 0;
                size[c1]++;
                while (others[c1] >= 0) size[c1 = others[c1]]++;
                others[c1] = c2;
                size[c2]++;
                while (others[c2] >= 0) size[c2 = others[c2]]++;
            }
            byte[] bits = h.Bits;
            foreach (int s in size)
            {
                if (s == 0) continue;
                if (s > 32) throw new MagickException("Huffman code size table overflow");
                bits[s]++;
            }
            int l = 32;
            for (; l > 16; l--)
            {
                while (bits[l] > 0)
                {
                    int j = l - 2;
                    while (bits[j] == 0) j--;
                    bits[l] -= 2;
                    bits[l - 1]++;
                    bits[j + 1] += 2;
                    bits[j]--;
                }
            }
            while (bits[l] == 0) l--;
            bits[l]--;
            for (int i = 1; i <= 32; i++)
                for (int j = 0; j < 256; j++)
                    if (size[j] == i) h.Values[h.Count++] = (byte)j;
            return h;
        }

        /// <summary>Fills code &lt;&lt; 8 | length per symbol.</summary>
        internal void Assign(Span<uint> codes)
        {
            uint code = 0;
            for (int l = 1, p = 0; l <= 16; l++, code <<= 1)
                for (int i = 0; i < Bits[l]; i++) codes[Values[p++]] = code++ << 8 | (uint)l;
        }
    }

    private ref struct BitWriter(IBufferWriter<byte> output)
    {
        private ulong _buffer;
        private int _count, _restart;

        internal void Write(ReadOnlySpan<uint> tokens, uint[] table)
        {
            ReadOnlySpan<uint> codes = table.AsSpan(0, Classes << 8);
            while (!tokens.IsEmpty)
            {
                // A token yields at most 31 bits, so at most 8 bytes with stuffing.
                ReadOnlySpan<uint> part = tokens[..Math.Min(tokens.Length, 8192)];
                tokens = tokens[part.Length..];
                Span<byte> d = output.GetSpan(part.Length * 8 + 16);
                ulong buffer = _buffer;
                int count = _count, o = 0;
                foreach (uint t in part)
                {
                    if ((t & 0x700) == RestartToken)
                    {
                        (buffer, count, o) = Pad(buffer, count, d, o);
                        d[o++] = 0xFF;
                        d[o++] = (byte)(0xD0 + _restart++ % 8);
                        continue;
                    }
                    uint code = codes[(int)(t & 0x7FF) % codes.Length];
                    int extra = (int)(t >> 11) & 15;
                    buffer = (buffer << (int)(code & 0xFF) | code >> 8) << extra | t >> 16;
                    count += (int)(code & 0xFF) + extra;
                    if (count < 32) continue;
                    count -= 32;
                    uint w = (uint)(buffer >> count);
                    if ((w & 0x80808080 & ~(w + 0x01010101)) == 0)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(d.Slice(o, 4), w);
                        o += 4;
                    }
                    else o = Stuff(w, 32, d, o);
                }
                (_buffer, _count) = (buffer, count);
                output.Advance(o);
            }
        }

        private static int Stuff(uint w, int bits, Span<byte> d, int o)
        {
            for (int s = bits - 8; s >= 0; s -= 8)
            {
                byte b = (byte)(w >> s);
                d[o++] = b;
                if (b == 0xFF) d[o++] = 0;
            }
            return o;
        }

        private static (ulong, int, int) Pad(ulong buffer, int count, Span<byte> d, int o)
        {
            int fill = -count & 7;
            buffer = buffer << fill | (1u << fill) - 1;
            return (0, 0, Stuff((uint)buffer, count + fill, d, o));
        }

        internal void Flush()
        {
            Span<byte> d = output.GetSpan(16);
            (_buffer, _count, int o) = Pad(_buffer, _count, d, 0);
            output.Advance(o);
        }
    }
}
