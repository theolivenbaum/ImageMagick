using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace MagickSharp.Coders.Lossy;

/// <summary>CCITT Group 3 and Group 4 (T.4, T.6) run-length coding with the error recovery of libtiff's tif_fax3.c.</summary>
internal static class TiffFax
{
    internal enum Mode { Rle, RleWord, Group3, Group3TwoDimensional, Group4 }

    private const int Pass = 1, Horizontal = 2, V0 = 3, VR = 4, VL = 5, Extension = 6, TermW1 = 7, TermB1 = 8, MakeUpW1 = 9, MakeUpB1 = 10,
        MakeUpAny = 11, Eol = 12;

    // White make-up codes: bit-reversed code, run length << 4 | code length.
    private static ReadOnlySpan<ushort> MakeUpW =>
    [
        0x1b, 1029, 0x9, 2053, 0x3a, 3078, 0x76, 4103, 0x6c, 5128, 0xec, 6152, 0x26, 7176, 0xa6, 8200, 0x16, 9224,
        0xe6, 10248, 0x66, 11273, 0x166, 12297, 0x96, 13321, 0x196, 14345, 0x56, 15369, 0x156, 16393, 0xd6, 17417,
        0x1d6, 18441, 0x36, 19465, 0x136, 20489, 0xb6, 21513, 0x1b6, 22537, 0x32, 23561, 0x132, 24585, 0xb2, 25609,
        0x6, 26630, 0x1b2, 27657,
    ];

    // Black make-up codes: bit-reversed code, run length << 4 | code length.
    private static ReadOnlySpan<ushort> MakeUpB =>
    [
        0x3c0, 1034, 0x130, 2060, 0x930, 3084, 0xda0, 4108, 0xcc0, 5132, 0x2c0, 6156, 0xac0, 7180, 0x6c0, 8205,
        0x16c0, 9229, 0xa40, 10253, 0x1a40, 11277, 0x640, 12301, 0x1640, 13325, 0x9c0, 14349, 0x19c0, 15373,
        0x5c0, 16397, 0x15c0, 17421, 0xdc0, 18445, 0x1dc0, 19469, 0x940, 20493, 0x1940, 21517, 0x540, 22541,
        0x1540, 23565, 0xb40, 24589, 0x1b40, 25613, 0x4c0, 26637, 0x14c0, 27661,
    ];

    // Extended make-up codes: bit-reversed code, run length << 4 | code length.
    private static ReadOnlySpan<ushort> MakeUp =>
    [
        0x80, 28683, 0x180, 29707, 0x580, 30731, 0x480, 31756, 0xc80, 32780, 0x280, 33804, 0xa80, 34828, 0x680, 35852,
        0xe80, 36876, 0x380, 37900, 0xb80, 38924, 0x780, 39948, 0xf80, 40972,
    ];

    // White terminating codes: bit-reversed code, run length << 4 | code length.
    private static ReadOnlySpan<ushort> TermW =>
    [
        0xac, 8, 0x38, 22, 0xe, 36, 0x1, 52, 0xd, 68, 0x3, 84, 0x7, 100, 0xf, 116, 0x19, 133, 0x5, 149, 0x1c, 165,
        0x2, 181, 0x4, 198, 0x30, 214, 0xb, 230, 0x2b, 246, 0x15, 262, 0x35, 278, 0x72, 295, 0x18, 311, 0x8, 327,
        0x74, 343, 0x60, 359, 0x10, 375, 0xa, 391, 0x6a, 407, 0x64, 423, 0x12, 439, 0xc, 455, 0x40, 472, 0xc0, 488,
        0x58, 504, 0xd8, 520, 0x48, 536, 0xc8, 552, 0x28, 568, 0xa8, 584, 0x68, 600, 0xe8, 616, 0x14, 632, 0x94, 648,
        0x54, 664, 0xd4, 680, 0x34, 696, 0xb4, 712, 0x20, 728, 0xa0, 744, 0x50, 760, 0xd0, 776, 0x4a, 792, 0xca, 808,
        0x2a, 824, 0xaa, 840, 0x24, 856, 0xa4, 872, 0x1a, 888, 0x9a, 904, 0x5a, 920, 0xda, 936, 0x52, 952, 0xd2, 968,
        0x4c, 984, 0xcc, 1000, 0x2c, 1016,
    ];

    // Black terminating codes: bit-reversed code, run length << 4 | code length.
    private static ReadOnlySpan<ushort> TermB =>
    [
        0x3b0, 10, 0x2, 19, 0x3, 34, 0x1, 50, 0x6, 67, 0xc, 84, 0x4, 100, 0x18, 117, 0x28, 134, 0x8, 150, 0x10, 167,
        0x50, 183, 0x70, 199, 0x20, 216, 0xe0, 232, 0x30, 249, 0x3a0, 266, 0x60, 282, 0x40, 298, 0x730, 315, 0xb0, 331,
        0x1b0, 347, 0x760, 363, 0xa0, 379, 0x740, 395, 0xc0, 411, 0x530, 428, 0xd30, 444, 0x330, 460, 0xb30, 476,
        0x160, 492, 0x960, 508, 0x560, 524, 0xd60, 540, 0x4b0, 556, 0xcb0, 572, 0x2b0, 588, 0xab0, 604, 0x6b0, 620,
        0xeb0, 636, 0x360, 652, 0xb60, 668, 0x5b0, 684, 0xdb0, 700, 0x2a0, 716, 0xaa0, 732, 0x6a0, 748, 0xea0, 764,
        0x260, 780, 0xa60, 796, 0x4a0, 812, 0xca0, 828, 0x240, 844, 0xec0, 860, 0x1c0, 876, 0xe40, 892, 0x140, 908,
        0x1a0, 924, 0x9a0, 940, 0xd40, 956, 0x340, 972, 0x5a0, 988, 0x660, 1004, 0xe60, 1020,
    ];

    // Table entry: state | code length << 8 | run or offset << 16. Indexed by the next bits, first bit lowest.
    private static readonly uint[] Main = BuildMain(), White = Build(12, MakeUpW, MakeUpW1, TermW, TermW1),
        Black = Build(13, MakeUpB, MakeUpB1, TermB, TermB1);
    // Encoder: code << 8 | length for runs 0..63, then for multiples of 64 up to 2560.
    private static readonly uint[] WhiteCodes = BuildCodes(TermW, MakeUpW), BlackCodes = BuildCodes(TermB, MakeUpB);

    private static void Fill(uint[] table, int code, int width, int state, int param)
    {
        for (; code < table.Length; code += 1 << width) table[code] = (uint)(state | width << 8 | param << 16);
    }

    private static uint[] BuildMain()
    {
        uint[] t = new uint[128];
        Fill(t, 0x8, 4, Pass, 0);
        Fill(t, 0x4, 3, Horizontal, 0);
        Fill(t, 0x1, 1, V0, 0);
        Fill(t, 0x6, 3, VR, 1);
        Fill(t, 0x30, 6, VR, 2);
        Fill(t, 0x60, 7, VR, 3);
        Fill(t, 0x2, 3, VL, 1);
        Fill(t, 0x10, 6, VL, 2);
        Fill(t, 0x20, 7, VL, 3);
        Fill(t, 0x40, 7, Extension, 0);
        Fill(t, 0, 7, Eol, 0);
        return t;
    }

    private static uint[] Build(int bits, ReadOnlySpan<ushort> makeUp, int makeUpState, ReadOnlySpan<ushort> term, int termState)
    {
        uint[] t = new uint[1 << bits];
        for (int i = 0; i < makeUp.Length; i += 2) Fill(t, makeUp[i], makeUp[i + 1] & 15, makeUpState, makeUp[i + 1] >> 4);
        for (int i = 0; i < MakeUp.Length; i += 2) Fill(t, MakeUp[i], MakeUp[i + 1] & 15, MakeUpAny, MakeUp[i + 1] >> 4);
        for (int i = 0; i < term.Length; i += 2) Fill(t, term[i], term[i + 1] & 15, termState, term[i + 1] >> 4);
        Fill(t, 0, 11, Eol, 0);
        return t;
    }

    private static uint[] BuildCodes(ReadOnlySpan<ushort> term, ReadOnlySpan<ushort> makeUp)
    {
        uint[] t = new uint[64 + 41];
        for (int i = 0; i < 64; i++) t[i] = (uint)(term[2 * i] << 8 | term[2 * i + 1] & 15);
        for (int i = 0; i < 27; i++) t[65 + i] = (uint)(makeUp[2 * i] << 8 | makeUp[2 * i + 1] & 15);
        for (int i = 0; i < 13; i++) t[92 + i] = (uint)(MakeUp[2 * i] << 8 | MakeUp[2 * i + 1] & 15);
        return t;
    }

    internal static byte Reverse(byte b) => (byte)((b * 0x0202020202UL & 0x010884422010UL) % 1023);

    /// <summary>
    /// Decodes rows into <paramref name="target"/> (one bit per pixel, 1 is a black run, initially zero). Returns false
    /// when the data ends early; the rows decoded so far stay in place.
    /// </summary>
    /// <param name="lsbFirst">The first code bit is the lowest bit of each byte (FillOrder 2).</param>
    internal static bool Decode(ReadOnlySpan<byte> source, Span<byte> target, int width, int rowBytes, Mode mode, bool lsbFirst, Action<string>? warn = null, string chunk = "strip 0")
    {
        int runs = (width + 1 + 31 & ~31) * (mode is Mode.Group4 or Mode.Group3TwoDimensional ? 2 : 1);
        int[] first = ArrayPool<int>.Shared.Rent(runs + 4), second = ArrayPool<int>.Shared.Rent(runs + 4);
        try
        {
            Reader r = new(source, lsbFirst, width, first.AsSpan(0, runs), second.AsSpan(0, runs), warn, chunk);
            return r.Decode(target, rowBytes, mode);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(first);
            ArrayPool<int>.Shared.Return(second);
        }
    }

    private enum Status { Done, End, Overflow }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _source;
        private readonly bool _lsbFirst;
        private readonly int _width;
        private Span<int> _runs, _reference;
        private int _position, _available, _count, _a0, _run, _b1, _next;
        private ulong _bits;
        private bool _eol;
        private int _line;
        private readonly Action<string>? _warn;
        private readonly string _chunk;
        /// <summary>Whether more bits than needed may be read; not where libtiff aligns by the bits it has read.</summary>
        private bool _ahead = true;

        internal Reader(ReadOnlySpan<byte> source, bool lsbFirst, int width, Span<int> runs, Span<int> reference, Action<string>? warn, string chunk)
        {
            _warn = warn;
            _chunk = chunk;
            _source = source;
            _lsbFirst = lsbFirst;
            _width = width;
            _runs = runs;
            _reference = reference;
            runs.Clear();
            reference.Clear();
            // An all-white imaginary line.
            reference[0] = width;
        }

        internal bool Decode(Span<byte> target, int rowBytes, Mode mode)
        {
            bool any = false;
            _ahead = mode != Mode.RleWord;
            for (; target.Length >= rowBytes && target.Length > 0; target = target[rowBytes..], _line++)
            {
                _a0 = _run = _count = 0;
                Span<byte> row = target[..rowBytes];
                Status s;
                if (mode is Mode.Group3 or Mode.Group3TwoDimensional)
                {
                    if (!Synchronise())
                    {
                        CleanUp();
                        Paint(row);
                        return false;
                    }
                    if (mode == Mode.Group3) s = Expand1D();
                    else
                    {
                        if (!Need(1)) { CleanUp(); Paint(row); return false; }
                        bool oneDimensional = (_bits & 1) != 0;
                        Drop(1);
                        _b1 = _reference[0];
                        _next = 1;
                        s = oneDimensional ? Expand1D() : Expand2D();
                    }
                }
                else if (mode == Mode.Group4)
                {
                    _b1 = _reference[0];
                    _next = 1;
                    s = Expand2D();
                    if (s == Status.Done && _eol) s = Status.End;
                }
                else s = Expand1D();
                if (s == Status.Overflow) throw Bad();
                Paint(row);
                if (s == Status.End) return mode == Mode.Group4 && any;
                any = true;
                switch (mode)
                {
                    case Mode.Rle: Drop(_available & 7); break;
                    case Mode.RleWord:
                        // As libtiff has it: relative to the bits read ahead, which can skip a word too many.
                        Drop(_available & 15);
                        if (_available == 0 && (_position & 1) != 0) _position++;
                        break;
                    case Mode.Group4 or Mode.Group3TwoDimensional:
                        // An imaginary change, for reference.
                        if (_count < _runs.Length) Set(0);
                        else if (mode == Mode.Group4) return false;
                        Span<int> swap = _runs;
                        _runs = _reference;
                        _reference = swap;
                        break;
                }
            }
            return true;
        }

        private bool Need(int n)
        {
            if (_available >= n) return true;
            while (_available < (_ahead ? 57 : n) && _position < _source.Length)
            {
                byte b = _source[_position++];
                _bits |= (ulong)(_lsbFirst ? b : Reverse(b)) << _available;
                _available += 8;
            }
            if (_available >= n) return true;
            if (_available == 0) return false;
            _available = n; // pad with zeros
            return true;
        }

        private void Drop(int n)
        {
            _bits >>= n;
            _available -= n;
        }

        private bool Synchronise()
        {
            if (!_eol)
            {
                while (true)
                {
                    if (!Need(11)) return false;
                    if ((_bits & 0x7FF) == 0) break;
                    Drop(1);
                }
            }
            while (true)
            {
                if (!Need(8)) return false;
                if ((_bits & 0xFF) != 0) break;
                Drop(8);
            }
            Drop(BitOperations.TrailingZeroCount(_bits) + 1);
            _eol = false;
            return true;
        }

        /// <summary>Appends a run; false when the row has more changes than it can.</summary>
        private bool Set(int x)
        {
            if (_count >= _runs.Length) return false;
            _runs[_count++] = _run + x;
            _a0 += x;
            _run = 0;
            return true;
        }

        /// <summary>Makes the runs add up to the row width.</summary>
        private bool CleanUp()
        {
            if (_run != 0 && !Set(0)) return false;
            if (_a0 == _width) return true;
            _warn?.Invoke($"{(_a0 < _width ? "Premature EOL" : "Line length mismatch")} at line {_line} of {_chunk} (got {_a0}, expected {_width})");
            while (_a0 > _width && _count > 0) _a0 -= _runs[--_count];
            if (_a0 < _width)
            {
                if (_a0 < 0) _a0 = 0;
                if ((_count & 1) != 0 && !Set(0)) return false;
                return Set(_width - _a0);
            }
            return _a0 <= _width || Set(_width) && Set(0);
        }

        /// <summary>What libtiff reports as an error, and not only as a warning, makes the original refuse the image.</summary>
        private readonly MagickException Bad() => new($"Bad code word at line {_line} of {_chunk} (x {_a0})");

        private readonly Status PrematureEnd()
        {
            _warn?.Invoke($"Premature EOF at line {_line} of {_chunk} (x {_a0})");
            return Status.End;
        }

        private Status Finish(Status s) => CleanUp() ? s : Status.Overflow;

        /// <summary>One run of the given colour. Done: complete; End: out of data; Overflow: a code that is no run.</summary>
        private Status Run(uint[] table, int bits, int term, out bool overflow, bool twoDimensional = false)
        {
            overflow = false;
            while (true)
            {
                if (!Need(bits)) return PrematureEnd();
                uint e = table[(int)(_bits & ((1u << bits) - 1))];
                Drop((int)(e >> 8 & 0xFF));
                int state = (int)(e & 0xFF), x = (int)(e >> 16);
                if (state == term)
                {
                    overflow = !Set(x);
                    return Status.Done;
                }
                if (state == MakeUpAny || state == term + 2)
                {
                    // Endless make-up codes only happen in damaged data.
                    _a0 = Math.Min(_a0 + x, int.MaxValue / 2);
                    _run = Math.Min(_run + x, int.MaxValue / 2);
                    continue;
                }
                if (state != Eol || twoDimensional) throw Bad();
                _eol = true;
                return Status.Overflow;
            }
        }

        /// <summary>Decodes pairs of runs with terminating codes only, as long as nothing special happens.</summary>
        private void ExpandShortRuns()
        {
            ReadOnlySpan<uint> white = White.AsSpan(0, 1 << 12), black = Black.AsSpan(0, 1 << 13);
            ReadOnlySpan<byte> source = _source;
            Span<int> runs = _runs;
            ulong bits = _bits;
            int position = _position, available = _available, count = _count, a0 = _a0, width = _width;
            while (count + 2 <= runs.Length)
            {
                if (available < 25)
                {
                    if (position > source.Length - 8) break;
                    ulong next = _lsbFirst ? BinaryPrimitives.ReadUInt64LittleEndian(source[position..]) : ReverseBits(BinaryPrimitives.ReadUInt64BigEndian(source[position..]));
                    int bytes = (63 - available) >> 3;
                    bits |= (next & ((1UL << (bytes * 8)) - 1)) << available;
                    available += bytes * 8;
                    position += bytes;
                }
                uint w = white[(int)(bits & 0xFFF)];
                int length = (int)(w >> 8 & 0xFF), x = (int)(w >> 16);
                uint b = black[(int)(bits >> length & 0x1FFF)];
                if ((w & 0xFF) != TermW1 || (b & 0xFF) != TermB1 || a0 + x >= width) break;
                length += (int)(b >> 8 & 0xFF);
                int y = (int)(b >> 16);
                bits >>= length;
                available -= length;
                runs[count] = x;
                runs[count + 1] = y;
                a0 += x + y;
                if (a0 >= width)
                {
                    count += 2;
                    break;
                }
                if ((x | y) != 0) count += 2;
            }
            (_bits, _position, _available, _count, _a0) = (bits, position, available, count, a0);
        }

        private static ulong ReverseBits(ulong v)
        {
            v = v >> 1 & 0x5555555555555555 | (v & 0x5555555555555555) << 1;
            v = v >> 2 & 0x3333333333333333 | (v & 0x3333333333333333) << 2;
            v = v >> 4 & 0x0F0F0F0F0F0F0F0F | (v & 0x0F0F0F0F0F0F0F0F) << 4;
            return BinaryPrimitives.ReverseEndianness(v);
        }

        private Status Expand1D()
        {
            while (true)
            {
                if (_run == 0 && _ahead)
                {
                    ExpandShortRuns();
                    if (_a0 >= _width) break;
                }
                Status s = Run(White, 12, TermW1, out bool overflow);
                if (overflow) return Status.Overflow;
                if (s != Status.Done) return Finish(s == Status.End ? Status.End : Status.Done);
                if (_a0 >= _width) break;
                s = Run(Black, 13, TermB1, out overflow);
                if (overflow) return Status.Overflow;
                if (s != Status.Done) return Finish(s == Status.End ? Status.End : Status.Done);
                if (_a0 >= _width) break;
                if (_runs[_count - 1] == 0 && _runs[_count - 2] == 0) _count -= 2;
            }
            return Finish(Status.Done);
        }

        /// <summary>Moves b1 to the first change right of a0 with the opposite colour.</summary>
        private bool Check()
        {
            if (_count == 0) return true;
            while (_b1 <= _a0 && _b1 < _width)
            {
                if (_next + 1 >= _reference.Length) return false;
                _b1 += _reference[_next] + _reference[_next + 1];
                _next += 2;
            }
            return true;
        }

        private Status Expand2D()
        {
            while (_a0 < _width)
            {
                if (_count >= _runs.Length) return Status.Overflow;
                if (!Need(7)) return Finish(PrematureEnd());
                uint e = Main[(int)(_bits & 127)];
                Drop((int)(e >> 8 & 0xFF));
                int x = (int)(e >> 16);
                switch ((int)(e & 0xFF))
                {
                    case Pass:
                        if (!Check() || _next + 1 >= _reference.Length) return Status.Overflow;
                        _b1 += _reference[_next++];
                        _run += _b1 - _a0;
                        _a0 = _b1;
                        _b1 += _reference[_next++];
                        break;
                    case Horizontal:
                    {
                        bool black = (_count & 1) != 0;
                        for (int i = 0; i < 2; i++, black = !black)
                        {
                            Status s = black ? Run(Black, 13, TermB1, out bool overflow, true) : Run(White, 12, TermW1, out overflow, true);
                            if (overflow) return Status.Overflow;
                            if (s != Status.Done) return Finish(s == Status.End ? Status.End : Status.Done);
                        }
                        if (!Check()) return Status.Overflow;
                        break;
                    }
                    case V0 or VR:
                        if (!Check() || !Set(_b1 - _a0 + x) || _next >= _reference.Length) return Status.Overflow;
                        _b1 += _reference[_next++];
                        break;
                    case VL:
                        if (!Check()) return Status.Overflow;
                        if (_b1 < _a0 + x) throw Bad();
                        if (!Set(_b1 - _a0 - x)) return Status.Overflow;
                        if (_next == 0) return Status.Overflow;
                        _b1 -= _reference[--_next];
                        break;
                    case Extension: throw new MagickException("uncompressed fax data is not supported");
                    case Eol:
                        _runs[_count++] = _width - _a0;
                        if (!Need(4)) return Finish(PrematureEnd());
                        if ((_bits & 15) != 0) throw Bad();
                        Drop(4);
                        _eol = true;
                        return Finish(Status.Done);
                    default: throw Bad();
                }
            }
            if (_run != 0)
            {
                if (_run + _a0 < _width)
                {
                    // Expect a final V0.
                    if (!Need(1)) return Finish(PrematureEnd());
                    if ((_bits & 1) == 0) throw Bad();
                    Drop(1);
                }
                if (!Set(0)) return Status.Overflow;
            }
            return Finish(Status.Done);
        }

        private readonly void Paint(Span<byte> row)
        {
            // Changes are collected in words; short runs are common in dithered pictures.
            Span<int> runs = _runs[.._count];
            int x = 0, word = 0, words = row.Length >> 3 << 6;
            ulong pending = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                int run = runs[i];
                if ((uint)run > (uint)(_width - x)) runs[i] = run = _width - x;
                if ((i & 1) != 0 && run > 0)
                {
                    int end = x + run;
                    if (x >> 6 != word)
                    {
                        if (pending != 0) BinaryPrimitives.WriteUInt64BigEndian(row[(word * 8)..], pending);
                        pending = 0;
                        word = x >> 6;
                    }
                    if (end <= words && end - 1 >> 6 == word) pending |= ulong.MaxValue >> (64 - run) << (63 - (end - 1 & 63));
                    else
                    {
                        if (pending != 0) BinaryPrimitives.WriteUInt64BigEndian(row[(word * 8)..], pending);
                        pending = 0;
                        SetBits(row, x, end);
                        // Go on with what is there already.
                        word = end >> 6;
                        if (end < words) pending = BinaryPrimitives.ReadUInt64BigEndian(row[(word * 8)..]);
                    }
                }
                x += run;
            }
            if (pending != 0) BinaryPrimitives.WriteUInt64BigEndian(row[(word * 8)..], pending);
        }
    }

    private static void SetBits(Span<byte> row, int from, int to)
    {
        int a = from >> 3, b = to >> 3;
        byte head = (byte)(0xFF >> (from & 7)), tail = (byte)~(0xFF >> (to & 7));
        if (a == b) { row[a] |= (byte)(head & tail); return; }
        row[a] |= head;
        if (b > a + 1) row[(a + 1)..b].Fill(0xFF);
        if (tail != 0) row[b] |= tail;
    }

    // ---- Encoder -------------------------------------------------------------------------------------------------

    private ref struct Writer(Span<byte> target)
    {
        private readonly Span<byte> _target = target;
        private ulong _bits;
        private int _count;
        internal int Position;

        internal void Put(uint code, int length)
        {
            _bits |= (ulong)code << _count;
            _count += length;
            while (_count >= 8) Emit();
        }

        private void Emit()
        {
            _target[Position++] = Reverse((byte)_bits);
            _bits >>= 8;
            _count -= 8;
        }

        internal readonly int Pending => _count;

        internal void Span(int run, uint[] codes)
        {
            for (; run >= 2624; run -= 2560) Put(codes[104] >> 8, (int)(codes[104] & 0xFF));
            if (run >= 64)
            {
                uint c = codes[64 + (run >> 6)];
                Put(c >> 8, (int)(c & 0xFF));
                run &= 63;
            }
            Put(codes[run] >> 8, (int)(codes[run] & 0xFF));
        }

        internal void Flush() { if (_count > 0) { _count = 8; Emit(); } }
    }

    /// <summary>Upper bound of the encoded size.</summary>
    internal static int MaxBytes(int width, int rows) => CoderSupport.Size(((long)width * 10 / 8 + 16) * rows + 32);

    /// <summary>Positions where the colour changes, starting from white, followed by the width three times.</summary>
    private static void FindChanges(ReadOnlySpan<byte> row, int width, Span<int> changes)
    {
        int n = 0;
        ulong previous = 0;
        for (int x = 0; x < width; x += 64)
        {
            ulong v;
            if (row.Length >= 8) { v = BinaryPrimitives.ReadUInt64BigEndian(row); row = row[8..]; }
            else
            {
                v = 0;
                for (int i = 0; i < row.Length; i++) v |= (ulong)row[i] << (56 - 8 * i);
                row = default;
            }
            ulong d = v ^ (v >> 1 | previous << 63);
            previous = v & 1;
            while (d != 0)
            {
                int z = BitOperations.LeadingZeroCount(d);
                if (x + z >= width) break;
                changes[n++] = x + z;
                d &= ~(1UL << 63 - z);
            }
        }
        changes.Slice(n, 4).Fill(width);
    }

    /// <summary>Encodes packed rows (1 is black). Group 3 writes one-dimensional rows with byte-aligned EOLs.</summary>
    /// <param name="last">Group 3: the last strip ends with the return-to-control sequence.</param>
    internal static int Encode(ReadOnlySpan<byte> source, int width, int rowBytes, int rows, bool group4, bool last, Span<byte> target)
    {
        Writer w = new(target);
        int[] a = ArrayPool<int>.Shared.Rent(width + 5), b = ArrayPool<int>.Shared.Rent(width + 5);
        try
        {
            Span<int> current = a.AsSpan(0, width + 5), reference = b.AsSpan(0, width + 5);
            reference.Fill(width);
            for (int y = 0; y < rows; y++)
            {
                FindChanges(source.Slice(y * rowBytes, rowBytes), width, current);
                if (group4)
                {
                    Row2D(ref w, current, reference, width);
                    Span<int> swap = current;
                    current = reference;
                    reference = swap;
                }
                else
                {
                    EndOfLine(ref w);
                    int x = 0;
                    for (int i = 0; ; i++)
                    {
                        w.Span(current[i] - x, (i & 1) == 0 ? WhiteCodes : BlackCodes);
                        x = current[i];
                        if (x >= width) break;
                    }
                }
            }
            if (group4) { w.Put(0x800, 12); w.Put(0x800, 12); }
            else if (last) for (int i = 0; i < 6; i++) w.Put(0x800, 12);
            w.Flush();
            return w.Position;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(a);
            ArrayPool<int>.Shared.Return(b);
        }
    }

    private static void EndOfLine(ref Writer w)
    {
        // Fill so that the code ends on a byte boundary.
        w.Put(0, (12 - w.Pending) & 7);
        w.Put(0x800, 12);
    }

    private static void Row2D(ref Writer w, ReadOnlySpan<int> current, ReadOnlySpan<int> reference, int width)
    {
        // Codes for a1 - b1 = 3 .. -3, first bit lowest: VR3 .. V0 .. VL3.
        ReadOnlySpan<byte> code = [0x60, 0x30, 0x6, 0x1, 0x2, 0x10, 0x20], length = [7, 6, 3, 1, 3, 6, 7];
        int a0 = 0, ci = 0, ri = 0;
        // ci is the index of a1: its parity is the colour of the current run (even: white, looking for black).
        while (true)
        {
            // b1: first change right of a0 (or at the start) into the opposite colour of the current run.
            int parity = ci & 1;
            if ((ri & 1) != parity) ri = ri > 0 ? ri - 1 : ri + 1;
            while (ri >= 2 && reference[ri - 2] > a0) ri -= 2;
            while (reference[ri] <= a0 && reference[ri] < width && !(a0 == 0 && reference[ri] == 0 && ci == 0)) ri += 2;
            int a1 = current[ci], b1 = reference[ri], b2 = b1 < width ? reference[ri + 1] : width;
            if (b2 < a1)
            {
                w.Put(0x8, 4);
                a0 = b2;
                continue;
            }
            int d = b1 - a1;
            if (d is >= -3 and <= 3)
            {
                w.Put(code[d + 3], length[d + 3]);
                a0 = a1;
                ci++;
            }
            else
            {
                int a2 = a1 < width ? current[ci + 1] : width;
                w.Put(0x4, 3);
                w.Span(a1 - a0, parity == 0 ? WhiteCodes : BlackCodes);
                w.Span(a2 - a1, parity == 0 ? BlackCodes : WhiteCodes);
                a0 = a2;
                ci += 2;
            }
            if (a0 >= width) break;
        }
    }
}
