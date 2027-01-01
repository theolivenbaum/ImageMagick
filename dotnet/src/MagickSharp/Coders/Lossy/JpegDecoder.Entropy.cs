using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

// Entropy decoding: jdhuff.c and jdphuff.c on a 64-bit, left-aligned bit buffer. The hot loops keep the buffer in
// locals; the out-of-line paths take and return it by value so that the locals stay in registers.
internal sealed partial class JpegDecoder
{
    /// <summary>One block of an MCU: which tables it uses and where its coefficients go.</summary>
    private struct BlockPlan
    {
        internal int[] Dc, Ac;
        internal JpegHuffmanTable? DcTable, AcTable;
        internal JpegComponent Component;
        /// <summary>Block position inside the MCU.</summary>
        internal int X, Y;
    }

    private readonly BlockPlan[] _plan = new BlockPlan[10];
    private int _blocksInMcu, _mcusPerRow, _restartsToGo, _eobRun;
    private ulong _bitBuffer;
    private int _bitCount;
    // Zero bits supplied after the end of the segment. Once fewer bits than this are left, the data has run out.
    private int _fakeBits;
    private bool _insufficient;
    // While a marker is pending, the loops see the end of the data as their position; this is where input resumes.
    private int _afterMarker;

    private void StartScan()
    {
        if (_scan.Count == 1)
        {
            _mcusPerRow = _scan[0].BlocksWide;
            _blocksInMcu = 1;
        }
        else
        {
            _mcusPerRow = DivideUp(ImageWidth, _maxH * 8);
            _blocksInMcu = 0;
            foreach (JpegComponent c in _scan) _blocksInMcu += c.H * c.V;
            if (_blocksInMcu > 10) throw new MagickException("Sampling factors too large for interleaved scan");
        }
        foreach (JpegComponent c in _scan)
        {
            if (c.Quant is not null) continue;
            if (c.QuantIndex > 3 || _quant[c.QuantIndex] is not { } q)
                throw new MagickException($"Quantization table 0x{c.QuantIndex:x2} was not defined");
            c.Quant = q;
            c.Dequant = DctMethod == JpegDctMethod.Fast ? JpegAanIdct.BuildFastTable(q) : JpegIdct.BuildTable(q);
            if (DctMethod == JpegDctMethod.Float) c.FloatDequant = JpegAanIdct.BuildFloatTable(q);
        }
        if (_progressive) StartProgressiveScan();
        else if (_ss != 0 || _se != 63 || _ah != 0 || _al != 0) Warn("Invalid SOS parameters for sequential JPEG");
        if (_arithmetic) StartArithmetic();
        bool needDc = !_arithmetic && (!_progressive || _ss == 0 && _ah == 0), needAc = !_arithmetic && (!_progressive || _ss != 0);
        int n = 0;
        foreach (JpegComponent c in _scan)
        {
            JpegHuffmanTable? dc = needDc ? Table(_dcTables, c.DcIndex) : null, ac = needAc ? Table(_acTables, c.AcIndex) : null;
            for (int y = 0; y < (_scan.Count == 1 ? 1 : c.V); y++)
                for (int x = 0; x < (_scan.Count == 1 ? 1 : c.H); x++)
                    _plan[n++] = new() { Component = c, X = x, Y = y, DcTable = dc, AcTable = ac, Dc = dc?.DcTable ?? [], Ac = ac?.AcTable ?? [] };
            if (!_arithmetic) c.LastDc = 0;
        }
        _bitCount = _fakeBits = _eobRun = 0;
        _bitBuffer = 0;
        _insufficient = false;
        _restartsToGo = _restartInterval;
        _lastGoodRow = 0;

        static JpegHuffmanTable Table(JpegHuffmanTable?[] t, int i)
            => i < 4 && t[i] is { } h ? h : throw new MagickException($"Huffman table 0x{i:x2} was not defined");
    }

    private void StartProgressiveScan()
    {
        bool bad = _ss == 0 ? _se != 0 : _ss > _se || _se > 63 || _scan.Count != 1;
        if (bad || _ah != 0 && _al != _ah - 1 || _al > 13)
            throw new MagickException($"Invalid progressive parameters Ss={_ss} Se={_se} Ah={_ah} Al={_al}");
        foreach (JpegComponent component in _scan)
        {
            int c = component.Index;
            if (_ss != 0 && _coefficientBits![c, 0] < 0) Warn($"Inconsistent progression sequence for component {c} coefficient 0");
            for (int k = Math.Min(_ss, 1); k <= Math.Max(_se, 9); k++) _previousBits![c, k] = _scanNumber > 1 ? _coefficientBits![c, k] : 0;
            for (int k = _ss; k <= _se; k++)
            {
                if (_ah != Math.Max(_coefficientBits![c, k], 0)) Warn($"Inconsistent progression sequence for component {c} coefficient {k}");
                _coefficientBits[c, k] = _al;
            }
        }
    }

    private void DecodeScan()
    {
        StartScan();
        for (int row = 0; row < _imcuRows; row++)
        {
            Cancellation.Check();
            DecodeImcuRow(row, row);
        }
    }

    /// <summary>Decodes one interleaved MCU row, or as many block rows of a single component.</summary>
    private void DecodeImcuRow(int row, int storedRow)
    {
        if (_scan.Count == 1)
        {
            JpegComponent c = _scan[0];
            for (int v = 0; v < c.V && row * c.V + v < c.BlocksHigh; v++) DecodeMcuRow(row, storedRow * c.V + v);
        }
        else DecodeMcuRow(row, storedRow);
    }

    private void DecodeMcuRow(int imcuRow, int mcuRow)
    {
        if (!_progressive)
        {
            foreach (JpegComponent c in _scan)
            {
                int rows = _scan.Count == 1 ? 1 : c.V;
                c.Coefficients.AsSpan(mcuRow * rows * c.BlockStride * 64, rows * c.BlockStride * 64).Clear();
            }
        }
        for (int mcu = 0; mcu < _mcusPerRow;)
        {
            int run = _mcusPerRow - mcu;
            if (_restartInterval != 0)
            {
                if (_restartsToGo == 0) Restart();
                run = Math.Min(run, _restartsToGo);
                _restartsToGo -= run;
            }
            if (!_insufficient) _lastGoodRow = imcuRow;
            if (!_insufficient || _progressive && _ah != 0 && _ss == 0)
            {
                if (_arithmetic) DecodeArithmetic(mcuRow, mcu, mcu + run);
                else if (!_progressive) DecodeBaseline(mcuRow, mcu, mcu + run);
                else if (_ss == 0) DecodeDc(mcuRow, mcu, mcu + run);
                else if (_ah == 0) DecodeAcFirst(mcuRow, mcu, mcu + run);
                else DecodeAcRefine(mcuRow, mcu, mcu + run);
            }
            mcu += run;
        }
    }

    // ---- Bit input -----------------------------------------------------------------------------------------------

    /// <summary>Tops the buffer up to at least 56 bits. Eight bytes without 0xFF need no inspection.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill(ReadOnlySpan<byte> data, ref ulong buffer, ref int count, ref int position)
    {
        if ((uint)position < (uint)data.Length && data.Length - position >= 8)
        {
            ulong w = BinaryPrimitives.ReadUInt64BigEndian(data[position..]);
            if (((w & (~w - 0x0101010101010101UL)) & 0x8080808080808080UL) == 0)
            {
                buffer |= w >> count;
                position += (63 - count) >> 3;
                count |= 56;
                return;
            }
        }
        (buffer, count, position) = RefillSlow(data, buffer, count, position);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (ulong Buffer, int Count, int Position) RefillSlow(ReadOnlySpan<byte> data, ulong buffer, int count, int position)
    {
        // Drop look-ahead bits beyond the count: with stuffed bytes they may not repeat.
        buffer = count == 0 ? 0 : buffer & (ulong.MaxValue << (64 - count));
        while (count <= 56)
        {
            int c = 0;
            if (_marker != 0) _fakeBits += 8;
            else if (position >= data.Length)
            {
                if ((position - data.Length & 1) != 0) { c = 0xD9; position++; }
                else
                {
                    WarnEnd();
                    _marker = 0xD9;
                    _afterMarker = position;
                    _fakeBits += 8;
                }
            }
            else if ((c = data[position++]) == 0xFF)
            {
                int next = 0xFF;
                while (position < data.Length && (next = data[position++]) == 0xFF) { }
                if (next != 0)
                {
                    if (next == 0xFF) WarnEnd();
                    _marker = next == 0xFF ? 0xD9 : next;
                    _afterMarker = position;
                    position = data.Length;
                    _fakeBits += 8;
                    c = 0;
                }
            }
            buffer |= (ulong)c << (56 - count);
            count += 8;
        }
        return (buffer, count, position);
    }

    /// <summary>process_restart() with libjpeg's resynchronisation strategy.</summary>
    private void Restart()
    {
        // Whole bytes in the buffer count as discarded.
        _discarded += Math.Max(_bitCount - _fakeBits, 0) / 8;
        _bitCount = _fakeBits = _eobRun = 0;
        _bitBuffer = 0;
        if (_marker == 0) NextMarker();
        int desired = _nextRestart;
        if (_marker == 0xD0 + desired) _marker = 0;
        else
        {
            if (StrictRestarts) throw new MagickException("Unexpected error. `LibJpeg'");
            Warn($"Corrupt JPEG data: found marker 0x{_marker:x2} instead of RST{desired}");
            while (true)
            {
                int d = (_marker - 0xD0 - desired) & 7;
                bool restart = _marker is >= 0xD0 and <= 0xD7;
                if (_marker < 0xC0 || restart && d is 6 or 7) { NextMarker(); continue; }
                if (restart && d is not (1 or 2)) _marker = 0;
                break;
            }
        }
        _nextRestart = (desired + 1) & 7;
        // A marker that stays pending was found here, not where the last one in the data was.
        _afterMarker = _position;
        if (_arithmetic) StartArithmetic();
        else foreach (JpegComponent c in _scan) c.LastDc = 0;
        _restartsToGo = _restartInterval;
        if (_marker == 0) _insufficient = false;
    }

    /// <summary>A code that is longer than the lookup. An invalid one counts as symbol 0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int LongCode(JpegHuffmanTable table, int next16)
    {
        int e = table.LongCode(next16);
        if (e == 17) Warn("Corrupt JPEG data: bad Huffman code");
        return e;
    }

    /// <summary>Called at MCU ends: true when bits beyond the segment were used.</summary>
    private void CheckExhausted(int count)
    {
        if (_fakeBits == 0 || count >= _fakeBits) return;
        Warn("Corrupt JPEG data: premature end of data segment");
        _insufficient = true;
    }

    // ---- Sequential ----------------------------------------------------------------------------------------------

    private void DecodeBaseline(int mcuRow, int from, int to)
    {
        ReadOnlySpan<byte> data = _data.Span, natural = Natural;
        ReadOnlySpan<BlockPlan> plan = _plan.AsSpan(0, _blocksInMcu);
        ulong buffer = _bitBuffer;
        int count = _bitCount, position = _marker != 0 ? _data.Length : _position;
        int rows = _scan.Count == 1 ? 1 : 0;
        for (int mcu = from; mcu < to; mcu++)
        {
            foreach (ref readonly BlockPlan p in plan)
            {
                JpegComponent c = p.Component;
                int y = rows == 1 ? mcuRow : mcuRow * c.V + p.Y, x = rows == 1 ? mcu : mcu * c.H + p.X;
                Span<short> block = c.Coefficients.AsSpan((y * c.BlockStride + x) * 64, 64);

                if (count < 32) Refill(data, ref buffer, ref count, ref position);
                int[] table = p.Dc;
                int e = table[(int)(buffer >> (64 - JpegHuffmanTable.LookBits))];
                if (e == 0) e = LongCode(p.DcTable!, (int)(buffer >> 48));
                int n = e & 0xFF, s = e >> 8;
                buffer <<= n;
                count -= n;
                if (s != 0)
                {
                    int v = (int)(buffer >> (64 - s));
                    buffer <<= s;
                    count -= s;
                    c.LastDc += JpegHuffmanTable.Extend(v, s);
                }
                block[0] = (short)c.LastDc;

                table = p.Ac;
                int k = 1;
                do
                {
                    if (count < 32) Refill(data, ref buffer, ref count, ref position);
                    e = table[(int)(buffer >> (64 - JpegHuffmanTable.LookBits))];
                    int value = e >> 16;
                    if (value != 0)
                    {
                        n = e & 0xFF;
                        buffer <<= n;
                        count -= n;
                        k += (e >> 8) & 0xFF;
                        block[natural[k]] = (short)value;
                        k++;
                        continue;
                    }
                    if (e == 0) e = LongCode(p.AcTable!, (int)(buffer >> 48));
                    n = e & 0xFF;
                    buffer <<= n;
                    count -= n;
                    s = (e >> 8) & 15;
                    int r = e >> 12;
                    if (s == 0)
                    {
                        if (r != 15) break;
                        k += 16;
                        continue;
                    }
                    k += r;
                    value = (int)(buffer >> (64 - s));
                    buffer <<= s;
                    count -= s;
                    block[natural[k]] = (short)JpegHuffmanTable.Extend(value, s);
                    k++;
                }
                while (k < 64);
            }
            if (_fakeBits != 0)
            {
                CheckExhausted(count);
                if (_insufficient) break;
            }
        }
        (_bitBuffer, _bitCount, _position) = (buffer, count, _marker != 0 ? _afterMarker : position);
    }

    // ---- Progressive ---------------------------------------------------------------------------------------------

    private void DecodeDc(int mcuRow, int from, int to)
    {
        ReadOnlySpan<byte> data = _data.Span;
        ulong buffer = _bitBuffer;
        int count = _bitCount, position = _marker != 0 ? _data.Length : _position;
        bool single = _scan.Count == 1;
        for (int mcu = from; mcu < to; mcu++)
        {
            foreach (ref readonly BlockPlan p in _plan.AsSpan(0, _blocksInMcu))
            {
                JpegComponent c = p.Component;
                int y = single ? mcuRow : mcuRow * c.V + p.Y, x = single ? mcu : mcu * c.H + p.X;
                ref short target = ref c.Coefficients[(y * c.BlockStride + x) * 64];
                if (count < 32) Refill(data, ref buffer, ref count, ref position);
                if (_ah != 0)
                {
                    if ((long)buffer < 0) target |= (short)(1 << _al);
                    buffer <<= 1;
                    count--;
                    continue;
                }
                int e = p.Dc[(int)(buffer >> (64 - JpegHuffmanTable.LookBits))];
                if (e == 0) e = LongCode(p.DcTable!, (int)(buffer >> 48));
                int n = e & 0xFF, s = e >> 8;
                buffer <<= n;
                count -= n;
                if (s != 0)
                {
                    c.LastDc += JpegHuffmanTable.Extend((int)(buffer >> (64 - s)), s);
                    buffer <<= s;
                    count -= s;
                }
                target = (short)(c.LastDc << _al);
            }
            if (_fakeBits != 0)
            {
                CheckExhausted(count);
                if (_insufficient && _ah == 0) break;
            }
        }
        (_bitBuffer, _bitCount, _position) = (buffer, count, _marker != 0 ? _afterMarker : position);
    }

    private void DecodeAcFirst(int blockRow, int from, int to)
    {
        ReadOnlySpan<byte> data = _data.Span, natural = Natural;
        ulong buffer = _bitBuffer;
        int count = _bitCount, position = _marker != 0 ? _data.Length : _position, eobRun = _eobRun, end = _se, start = _ss, al = _al;
        JpegComponent c = _scan[0];
        int[] table = _plan[0].Ac;
        Span<short> row = c.Coefficients.AsSpan(blockRow * c.BlockStride * 64, c.BlockStride * 64);
        for (int x = from; x < to; x++)
        {
            if (eobRun > 0)
            {
                int skip = Math.Min(eobRun, to - x);
                eobRun -= skip;
                x += skip - 1;
                continue;
            }
            Span<short> block = row.Slice(x * 64, 64);
            for (int k = start; k <= end; k++)
            {
                if (count < 32) Refill(data, ref buffer, ref count, ref position);
                int e = table[(int)(buffer >> (64 - JpegHuffmanTable.LookBits))], value = e >> 16, n = e & 0xFF;
                if (value != 0)
                {
                    buffer <<= n;
                    count -= n;
                    k += (e >> 8) & 0xFF;
                    block[natural[k]] = (short)(value << al);
                    continue;
                }
                if (e == 0) { e = LongCode(_plan[0].AcTable!, (int)(buffer >> 48)); n = e & 0xFF; }
                buffer <<= n;
                count -= n;
                int s = (e >> 8) & 15, r = e >> 12;
                if (s != 0)
                {
                    k += r;
                    value = JpegHuffmanTable.Extend((int)(buffer >> (64 - s)), s);
                    buffer <<= s;
                    count -= s;
                    block[natural[k]] = (short)(value << al);
                }
                else if (r == 15) k += 15;
                else
                {
                    eobRun = (1 << r) - 1;
                    if (r != 0)
                    {
                        eobRun += (int)(buffer >> (64 - r));
                        buffer <<= r;
                        count -= r;
                    }
                    break;
                }
            }
            if (_fakeBits != 0)
            {
                CheckExhausted(count);
                if (_insufficient) break;
            }
        }
        (_bitBuffer, _bitCount, _position, _eobRun) = (buffer, count, _marker != 0 ? _afterMarker : position, eobRun);
    }

    private void DecodeAcRefine(int blockRow, int from, int to)
    {
        ReadOnlySpan<byte> data = _data.Span, natural = Natural;
        ulong buffer = _bitBuffer;
        int count = _bitCount, position = _marker != 0 ? _data.Length : _position, eobRun = _eobRun, end = _se;
        short plus = (short)(1 << _al), minus = (short)(-1 << _al);
        JpegComponent c = _scan[0];
        int[] table = _plan[0].Ac;
        Span<short> row = c.Coefficients.AsSpan(blockRow * c.BlockStride * 64, c.BlockStride * 64);
        for (int x = from; x < to; x++)
        {
            Span<short> block = row.Slice(x * 64, 64);
            int k = _ss;
            if (eobRun == 0)
            {
                for (; k <= end; k++)
                {
                    if (count < 32) Refill(data, ref buffer, ref count, ref position);
                    int e = table[(int)(buffer >> (64 - JpegHuffmanTable.LookBits))], s, r, n = e & 0xFF;
                    if (e >> 16 != 0)
                    {
                        // The table merged one value bit: undo that, refinement needs its raw form.
                        r = (e >> 8) & 0xFF;
                        s = MergedSize(e >> 16);
                        n -= s;
                    }
                    else
                    {
                        if (e == 0) { e = LongCode(_plan[0].AcTable!, (int)(buffer >> 48)); n = e & 0xFF; }
                        s = (e >> 8) & 15;
                        r = e >> 12;
                    }
                    buffer <<= n;
                    count -= n;
                    if (s != 0)
                    {
                        if (s != 1) Warn("Corrupt JPEG data: bad Huffman code");
                        s = (long)buffer < 0 ? plus : minus;
                        buffer <<= 1;
                        count--;
                    }
                    else if (r != 15)
                    {
                        eobRun = 1 << r;
                        if (r != 0)
                        {
                            eobRun += (int)(buffer >> (64 - r));
                            buffer <<= r;
                            count -= r;
                        }
                        break;
                    }
                    do
                    {
                        ref short v = ref block[natural[k]];
                        if (v != 0)
                        {
                            if (count < 1) Refill(data, ref buffer, ref count, ref position);
                            if ((long)buffer < 0 && (v & plus) == 0) v += v >= 0 ? plus : minus;
                            buffer <<= 1;
                            count--;
                        }
                        else if (--r < 0) break;
                        k++;
                    }
                    while (k <= end);
                    if (s != 0) block[natural[k]] = (short)s;
                }
            }
            if (eobRun > 0)
            {
                for (; k <= end; k++)
                {
                    ref short v = ref block[natural[k]];
                    if (v == 0) continue;
                    if (count < 1) Refill(data, ref buffer, ref count, ref position);
                    if ((long)buffer < 0 && (v & plus) == 0) v += v >= 0 ? plus : minus;
                    buffer <<= 1;
                    count--;
                }
                eobRun--;
            }
            if (_fakeBits != 0)
            {
                CheckExhausted(count);
                if (_insufficient) break;
            }
        }
        (_bitBuffer, _bitCount, _position, _eobRun) = (buffer, count, _marker != 0 ? _afterMarker : position, eobRun);
    }

    private static int MergedSize(int value) => 32 - int.LeadingZeroCount(Math.Abs(value));

    // ---- Block smoothing (jdcoefct.c) ----------------------------------------------------------------------------

    private bool SmoothingUseful()
    {
        if (!_progressive) return false;
        bool useful = false;
        foreach (JpegComponent c in _components)
        {
            if (c.Quant is not { } q || _coefficientBits![c.Index, 0] < 0) return false;
            for (int k = 0; k < 10; k++) if (q[Natural[k]] == 0) return false;
            for (int k = 1; k < 10; k++)
            {
                if (_scanNumber <= 1) _previousBits![c.Index, k] = -1;
                useful |= _coefficientBits[c.Index, k] != 0;
            }
        }
        return useful;
    }

    /// <summary>Predicts coefficients that have not arrived from the DC values of the 5x5 neighbourhood.</summary>
    private void SmoothRow(JpegComponent c, int row, Span<byte> target)
    {
        int stride = c.BlockStride * 64, imcu = row / c.V, blocks = c.BlocksWide;
        int[,] state = imcu > _lastGoodRow ? _previousBits! : _coefficientBits!;
        Span<int> bits = stackalloc int[10];
        bool changeDc = true;
        for (int k = 0; k < 10; k++)
        {
            bits[k] = state[c.Index, k];
            if (k > 0) changeDc &= bits[k] == -1;
        }
        ReadOnlySpan<ushort> q = c.Quant;
        ReadOnlySpan<short> all = c.Coefficients;
        Span<short> work = stackalloc short[128];
        Span<int> dc = stackalloc int[25];
        // The window is clipped exactly as decompress_smooth_data() does, including its quirks near the edges.
        int inRow = row - imcu * c.V, lastImcu = _imcuRows - 1;
        int rowsHere = imcu < lastImcu ? c.V : c.BlocksHigh - imcu * c.V;
        int up1 = row > 0 ? row - 1 : row, up2 = inRow > 1 || imcu > 1 ? row - 2 : up1;
        int down1 = inRow < rowsHere - 1 || imcu < lastImcu ? row + 1 : row;
        int down2 = inRow < rowsHere - 2 || imcu + 1 < lastImcu ? row + 2 : down1;
        Span<int> rows = [up2 * stride, up1 * stride, row * stride, down1 * stride, down2 * stride];
        for (int x = 0; x < blocks; x += 2)
        {
            work.Clear();
            for (int i = 0; i < 2 && x + i < blocks; i++)
            {
                int bx = x + i;
                Span<short> w = work.Slice(i * 64, 64);
                all.Slice(row * stride + bx * 64, 64).CopyTo(w);
                for (int v = 0; v < 5; v++)
                    for (int h = 0; h < 5; h++)
                    {
                        int from = bx + h - 2;
                        from = from >= blocks ? (blocks == 2 ? 0 : blocks - 1) : Math.Max(from, 0);
                        dc[v * 5 + h] = all[rows[v] + from * 64];
                    }
                Predict(w, dc, q, bits, changeDc);
            }
            if (c.Scaled is { } scaled) scaled.InverseRow(work, 2, target[(x * c.Size)..], c.Stride);
            else InverseRow(c, work, 1, target[(x * 8)..]);
        }
    }

    private static void Predict(Span<short> w, ReadOnlySpan<int> d, ReadOnlySpan<ushort> q, ReadOnlySpan<int> bits, bool changeDc)
    {
        // Kernels over the 5x5 DC window, in the order of libjpeg's DC01..DC25.
        Apply(w, 1, 1, changeDc ? [-1, -1, 0, 1, 1, -3, 13, 0, -13, 3, -3, 38, 0, -38, 3, -3, 13, 0, -13, 3, -1, -1, 0, 1, 1]
            : [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -7, 50, 0, -50, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], d, q, bits);
        Apply(w, 2, 8, changeDc ? [-1, -3, -3, -3, -1, -1, 13, 38, 13, -1, 0, 0, 0, 0, 0, 1, -13, -38, -13, 1, 1, 3, 3, 3, 1]
            : [0, 0, -7, 0, 0, 0, 0, 50, 0, 0, 0, 0, 0, 0, 0, 0, 0, -50, 0, 0, 0, 0, 7, 0, 0], d, q, bits);
        Apply(w, 3, 16, changeDc ? [0, 0, 1, 0, 0, 0, 2, 7, 2, 0, 0, -5, -14, -5, 0, 0, 2, 7, 2, 0, 0, 0, 1, 0, 0]
            : [0, 0, -1, 0, 0, 0, 0, 13, 0, 0, 0, 0, -24, 0, 0, 0, 0, 13, 0, 0, 0, 0, -1, 0, 0], d, q, bits);
        Apply(w, 4, 9, changeDc ? [-1, 0, 0, 0, 1, 0, 9, 0, -9, 0, 0, 0, 0, 0, 0, 0, -9, 0, 9, 0, 1, 0, 0, 0, -1]
            : [0, -1, 0, 1, 0, -1, 10, 0, -10, 1, 0, 0, 0, 0, 0, 1, -10, 0, 10, -1, 0, 1, 0, -1, 0], d, q, bits);
        Apply(w, 5, 2, changeDc ? [0, 0, 0, 0, 0, 0, 2, -5, 2, 0, 1, 7, -14, 7, 1, 0, 2, -5, 2, 0, 0, 0, 0, 0, 0]
            : [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1, 13, -24, 13, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], d, q, bits);
        if (!changeDc) return;
        Apply(w, 6, 3, [0, 0, 0, 0, 0, 0, 1, 0, -1, 0, 0, 2, 0, -2, 0, 0, 1, 0, -1, 0, 0, 0, 0, 0, 0], d, q, bits);
        Apply(w, 7, 10, [0, 0, 0, 0, 0, 0, 1, -3, 1, 0, 0, 0, 0, 0, 0, 0, -1, 3, -1, 0, 0, 0, 0, 0, 0], d, q, bits);
        Apply(w, 8, 17, [0, 0, 0, 0, 0, 0, 1, 0, -1, 0, 0, -3, 0, 3, 0, 0, 1, 0, -1, 0, 0, 0, 0, 0, 0], d, q, bits);
        Apply(w, 9, 24, [0, 0, 0, 0, 0, 0, 1, 2, 1, 0, 0, 0, 0, 0, 0, 0, -1, -2, -1, 0, 0, 0, 0, 0, 0], d, q, bits);
        w[0] = 0;
        Apply(w, 0, 0, [-2, -6, -8, -6, -2, -6, 6, 42, 6, -6, -8, 42, 152, 42, -8, -6, 6, 42, 6, -6, -2, -6, -8, -6, -2], d, q, bits);
    }

    private static void Apply(Span<short> w, int index, int natural, ReadOnlySpan<short> kernel, ReadOnlySpan<int> d,
        ReadOnlySpan<ushort> q, ReadOnlySpan<int> bits)
    {
        int al = bits[index];
        if (index > 0 && (al == 0 || w[natural] != 0)) return;
        long sum = 0, step = q[natural];
        for (int i = 0; i < 25; i++) sum += (long)kernel[i] * d[i];
        sum *= q[0];
        int prediction = (int)(((step << 7) + Math.Abs(sum)) / (step << 8));
        if (index > 0 && al > 0 && prediction >= 1 << al) prediction = (1 << al) - 1;
        w[natural] = (short)(sum < 0 ? -prediction : prediction);
    }
}
