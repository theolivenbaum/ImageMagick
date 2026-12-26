// Ported from OpenJPEG 2.5.0 (ht_dec.c; originally OpenJPH by Aous Naman, Kakadu Software and UNSW), BSD-2-Clause:
// licenses/openjpeg.txt.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Decodes code blocks of high-throughput JPEG 2000 (ISO/IEC 15444-15).</summary>
/// <remarks>
/// Significance is kept as in the original: 32-bit words for 8 columns of a stripe of 4 rows, one nibble for a column. The
/// readers fetch byte by byte instead of 32 bits at a time, which gives the same bits.
/// </remarks>
internal sealed class HtDecoder
{
    private const int Words = 132;
    private readonly uint[] _sigmaA = new uint[Words], _sigmaB = new uint[Words], _memberA = new uint[Words], _memberB = new uint[Words];
    private readonly byte[] _line = new byte[528];

    /// <summary>Reads the MEL code: run lengths of quads without significant samples.</summary>
    private ref struct RunReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private ulong _buffer;
        private int _bits, _position, _left, _state;
        private bool _stuffed;

        public RunReader(ReadOnlySpan<byte> data, int start, int size)
        {
            _data = data;
            (_position, _left) = (start, size);
        }

        private void Fill()
        {
            while (_bits <= 56)
            {
                uint d = 0xFF;
                if (_left > 0)
                {
                    d = _data[_position++];
                    if (--_left == 0) d |= 0xF;
                }
                int n = _stuffed ? 7 : 8;
                _buffer |= (ulong)d << 64 - _bits - n;
                _bits += n;
                _stuffed = d == 0xFF;
            }
        }

        /// <summary>Twice the number of zero events, plus one if a one follows; less two for the original's counting.</summary>
        public int Next()
        {
            if (_bits < 6) Fill();
            int exponent = Exponents[_state], run;
            if ((long)_buffer < 0)
            {
                run = (1 << exponent) - 1 << 1;
                _state = Math.Min(_state + 1, 12);
                _buffer <<= 1;
                _bits--;
            }
            else
            {
                run = ((int)(_buffer >> 63 - exponent) & (1 << exponent) - 1) << 1 | 1;
                _state = Math.Max(_state - 1, 0);
                _buffer <<= exponent + 1;
                _bits -= exponent + 1;
            }
            return run;
        }

        private static ReadOnlySpan<byte> Exponents => [0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 4, 5];
    }

    /// <summary>Reads bits backwards through the bytes: the VLC code and the refinement bits.</summary>
    private ref struct BackwardReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private ulong _buffer;
        private int _bits, _position, _left;
        private bool _stuffed;

        /// <summary>opj rev_init(): the VLC code, which starts with the high half of a byte.</summary>
        public static BackwardReader ForQuads(ReadOnlySpan<byte> data, int end, int size)
        {
            uint d = data[end - 2];
            var r = new BackwardReader(data, end - 3, size - 2) { _buffer = d >> 4, _stuffed = (d | 0xF) > 0x8F };
            r._bits = 4 - ((r._buffer & 7) == 7 ? 1 : 0);
            return r;
        }

        /// <summary>opj rev_init_mrp().</summary>
        public static BackwardReader ForRefinement(ReadOnlySpan<byte> data, int end, int size)
            => new(data, end - 1, size) { _stuffed = true };

        private BackwardReader(ReadOnlySpan<byte> data, int position, int size)
        {
            _data = data;
            (_position, _left) = (position, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Peek()
        {
            if (_bits < 32) Fill();
            return (uint)_buffer;
        }

        private void Fill()
        {
            while (_bits <= 56)
            {
                uint d = _left > 0 ? _data[_position--] : 0u;
                _left--;
                _buffer |= (ulong)d << _bits;
                _bits += _stuffed && (d & 0x7F) == 0x7F ? 7 : 8;
                _stuffed = d > 0x8F;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Skip(uint n)
        {
            _buffer >>= (int)n;
            _bits -= (int)n;
            return (uint)_buffer;
        }
    }

    /// <summary>Reads bits forwards: magnitudes and signs, and the significance propagation pass.</summary>
    private ref struct ForwardReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly uint _fill;
        private ulong _buffer;
        private int _bits, _position;
        private bool _stuffed;

        public ForwardReader(ReadOnlySpan<byte> data, uint fill)
        {
            _data = data;
            _fill = fill;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Peek()
        {
            if (_bits < 32) Fill();
            return (uint)_buffer;
        }

        private void Fill()
        {
            while (_bits <= 56)
            {
                uint d = _position < _data.Length ? _data[_position++] : _fill;
                _buffer |= (ulong)d << _bits;
                _bits += _stuffed ? 7 : 8;
                _stuffed = d == 0xFF;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Skip(int n)
        {
            _buffer >>= n;
            _bits -= n;
        }
    }

    /// <summary>Prefix codes of the unsigned residuals: prefix length, suffix length and first value.</summary>
    private static ReadOnlySpan<byte> Prefixes =>
        [3 | 5 << 2 | 5 << 5, 1 | 1 << 5, 2 | 2 << 5, 1 | 1 << 5, 3 | 1 << 2 | 3 << 5, 1 | 1 << 5, 2 | 2 << 5, 1 | 1 << 5];

    /// <summary>The magnitude exponent bounds of two quads; returns the bits used.</summary>
    private static uint ReadResiduals(uint vlc, uint mode, bool firstRow, out uint u0, out uint u1)
    {
        (u0, u1) = (1, 1);
        if (mode == 0) return 0;
        uint d1 = Prefixes[(int)(vlc & 7)], used = d1 & 3, suffix;
        vlc >>= (int)(d1 & 3);
        if (mode <= 2)
        {
            suffix = d1 >> 2 & 7;
            uint u = (d1 >> 5) + (vlc & (1u << (int)suffix) - 1) + 1;
            if (mode == 1) u0 = u; else u1 = u;
            return used + suffix;
        }
        if (firstRow && mode == 3 && (d1 & 3) > 2)
        {
            u1 = (vlc & 1) + 2;
            vlc >>= 1;
            suffix = d1 >> 2 & 7;
            u0 = (d1 >> 5) + (vlc & (1u << (int)suffix) - 1) + 1;
            return used + 1 + suffix;
        }
        uint kappa = mode == 4 ? 3u : 1u, d2 = Prefixes[(int)(vlc & 7)];
        vlc >>= (int)(d2 & 3);
        used += d2 & 3;
        suffix = d1 >> 2 & 7;
        used += suffix;
        u0 = (d1 >> 5) + (vlc & (1u << (int)suffix) - 1) + kappa;
        vlc >>= (int)suffix;
        suffix = d2 >> 2 & 7;
        used += suffix;
        u1 = (d2 >> 5) + (vlc & (1u << (int)suffix) - 1) + kappa;
        return used;
    }

    /// <summary>Reads magnitude and sign of sample n of a quad; returns the magnitude with the centre of the bin.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadSample(ref ForwardReader magnitudes, uint info, uint u, int n, int p, out int sample)
    {
        uint bits = magnitudes.Peek();
        int m = (int)(u - (info >> 12 + n & 1));
        magnitudes.Skip(m);
        uint v = bits & (1u << m) - 1 | (info >> 8 + n & 1) << m | 1;
        sample = (int)(bits << 31 | v + 2 << p - 1);
        return v;
    }

    /// <summary>opj_t1_ht_decode_cblk(). Leaves the samples in the stripe-column order of <paramref name="target"/>.</summary>
    public void Decode(T1Decoder target, ReadOnlySpan<byte> coded, int width, int height, int zeroShift, int bitPlanes, int bandPlanes,
        int style, ReadOnlySpan<BlockSegment> segments)
    {
        Span<int> samples = target.Begin(width, height);
        if (bandPlanes == 0) return;
        bool causal = (style & J2k.BlockVsc) != 0;
        uint zeroPlanes = unchecked((uint)(bandPlanes + 1 - bitPlanes));
        int passes = segments.Length > 0 ? segments[0].RealPasses : 0;
        if (segments.Length > 1) passes += segments[1].RealPasses;
        int length1 = passes > 0 ? segments[0].Length : 0, length2 = passes > 1 && segments.Length > 1 ? segments[1].Length : 0;
        if (passes > 1 && length2 == 0) passes = 1;
        if (passes > 3) throw J2k.Error("more than 3 coding passes in an HT code block");
        if (bandPlanes is > 30 or < 0) throw J2k.Error("too many bit planes for an HT code block");
        if (zeroPlanes > (uint)bandPlanes) throw J2k.Error("malformed HT code block");
        if (zeroPlanes == bandPlanes) passes = Math.Min(passes, 1);
        if (length1 < 2 || length1 > coded.Length || (long)length1 + length2 > coded.Length) throw J2k.Error("invalid length of an HT code block");
        int suffixLength = (coded[length1 - 1] << 4) + (coded[length1 - 2] & 0xF);
        if (suffixLength < 2 || suffixLength > length1 || suffixLength > 4079) throw J2k.Error("malformed HT code block");

        int p = bitPlanes;
        uint limit = zeroPlanes + 1;
        var runs = new RunReader(coded, length1 - suffixLength, suffixLength - 1);
        var quads = BackwardReader.ForQuads(coded, length1, suffixLength);
        var magnitudes = new ForwardReader(coded[..(length1 - suffixLength)], 0xFF);
        var propagation = new ForwardReader(passes > 1 ? coded.Slice(length1, length2) : default, 0);
        var refinement = passes > 2 ? BackwardReader.ForRefinement(coded, length1 + length2, length2) : default;
        uint[] sigmaA = _sigmaA, sigmaB = _sigmaB, memberA = _memberA, memberB = _memberB;
        sigmaA.AsSpan().Clear();
        sigmaB.AsSpan().Clear();
        memberA.AsSpan().Clear();
        memberB.AsSpan().Clear();
        Span<byte> line = _line;
        line.Clear();

        int run = runs.Next();
        for (int y = 0; y < height;)
        {
            bool firstRow = y == 0;
            ReadOnlySpan<ushort> table = firstRow ? HtTables.FirstRow : HtTables.OtherRows;
            uint[] sigma = (y & 4) != 0 ? sigmaB : sigmaA;
            int nibble = y & 2, l = 0;
            // Samples of a column and its stripe are contiguous; this is the upper one of the quads.
            Span<int> row = samples[((y & ~3) * width + (y & 3))..];
            uint context = 0, above = line[0];
            line[0] = 0;
            for (int x = 0; x < width; x += 4)
            {
                if (!firstRow) context |= above >> 7 | (uint)line[l + 1] >> 5 & 4;
                uint vlc = quads.Peek(), q0 = table[(int)(context << 7 | vlc & 0x7F)], q1 = 0;
                if (context == 0)
                {
                    run -= 2;
                    if (run != -1) q0 = 0;
                    if (run < 0) run = runs.Next();
                }
                context = firstRow ? q0 >> 4 & 1 | q0 >> 5 & 7 : q0 >> 5 & 2 | q0 >> 6 & 2;
                vlc = quads.Skip(q0 & 7);
                if (x + 2 < width)
                {
                    if (!firstRow) context |= (uint)line[l + 1] >> 7 | (uint)line[l + 2] >> 5 & 4;
                    q1 = table[(int)(context << 7 | vlc & 0x7F)];
                    if (context == 0)
                    {
                        run -= 2;
                        if (run != -1) q1 = 0;
                        if (run < 0) run = runs.Next();
                    }
                    context = firstRow ? q1 >> 4 & 1 | q1 >> 5 & 7 : q1 >> 5 & 2 | q1 >> 6 & 2;
                    vlc = quads.Skip(q1 & 7);
                }
                uint significant = q0 >> 4 & 3 | q0 >> 2 & 0x30 | (q1 & 0x30 | (q1 & 0xC0) << 2) << 4;
                sigma[x >> 3] |= significant << (x << 2 & 0x10) + nibble;

                uint mode = q0 >> 3 & 1 | q1 >> 2 & 2;
                if (firstRow && mode == 3)
                {
                    run -= 2;
                    if (run == -1) mode = 4;
                    if (run < 0) run = runs.Next();
                }
                quads.Skip(ReadResiduals(vlc, mode, firstRow, out uint u0, out uint u1));
                if (!firstRow)
                {
                    uint next = line[l + 1] & 0x7Fu;
                    if ((q0 & 0xF0 & (q0 & 0xF0) - 1) != 0) u0 += Excess(Math.Max(above & 0x7F, next));
                    if ((q1 & 0xF0 & (q1 & 0xF0) - 1) != 0) u1 += Excess(Math.Max(next, line[l + 2] & 0x7Fu));
                    above = line[l + 2];
                    line[l + 1] = line[l + 2] = 0;
                }
                if (u0 > limit || u1 > limit) throw J2k.Error("malformed HT code block");
                uint inside = 0xFF;
                if (x + 4 > width) inside >>= x + 4 - width << 1;
                if (y + 2 > height) inside &= 0x55;
                if (((q0 >> 4 & 0xF | q1 & 0xF0) & ~inside) != 0) throw J2k.Error("significant samples outside of an HT code block");

                Quad(ref magnitudes, row, 4 * x, q0, u0, p, line, l);
                l++;
                if (q1 != 0) Quad(ref magnitudes, row, 4 * (x + 2), q1, u1, p, line, l);
                l++;
            }
            y += 2;
            if (passes > 1 && (y & 3) == 0)
            {
                if (passes > 2) Refine(ref refinement, (y & 4) != 0 ? sigmaA : sigmaB, samples[((y - 4) * width)..], width, p);
                Members((y & 4) != 0 ? sigmaA : sigmaB, (y & 4) != 0 ? memberA : memberB, width);
                if (y >= 8)
                {
                    bool second = (y & 4) != 0;
                    uint[] sig = second ? sigmaB : sigmaA, member = second ? memberB : memberA;
                    uint[] nextSig = second ? sigmaA : sigmaB, nextMember = second ? memberA : memberB;
                    FromBelow(sig, member, nextSig, width, causal);
                    Propagate(ref propagation, sig, member, nextSig, nextMember, samples[((y - 8) * width)..], width, p, uint.MaxValue);
                    sig.AsSpan(0, (width + 7 >> 3) + 1).Clear();
                }
            }
        }

        // The last stripes, whose neighbours below were not complete above.
        if (passes > 1)
        {
            bool second = (height & 4) != 0;
            if ((height & 3) is 1 or 2)
            {
                if (passes > 2) Refine(ref refinement, second ? sigmaB : sigmaA, samples[((height & ~3) * width)..], width, p);
                Members(second ? sigmaB : sigmaA, second ? memberB : memberA, width);
            }
            for (int y = height - (height > 6 ? (height + 1 & 3) + 3 : height); y < height; y += 4)
            {
                second = (y & 4) != 0;
                uint[] sig = second ? sigmaB : sigmaA, member = second ? memberB : memberA;
                uint[] nextSig = second ? sigmaA : sigmaB, nextMember = second ? memberA : memberB;
                if (height - y > 4) FromBelow(sig, member, nextSig, width, causal);
                uint pattern = (height - y) switch { 1 => 0x11111111, 2 => 0x33333333, 3 => 0x77777777, _ => uint.MaxValue };
                Propagate(ref propagation, sig, member, nextSig, nextMember, samples[(y * width)..], width, p, pattern);
            }
        }

        // From sign and magnitude to two's complement.
        foreach (ref int v in samples) v = v < 0 ? -(v & int.MaxValue) : v;

        static uint Excess(uint e) => e > 2 ? e - 2 : 0;
    }

    private static void Quad(ref ForwardReader magnitudes, Span<int> row, int at, uint info, uint u, int p, Span<byte> line, int l)
    {
        if ((info & 0xF0) == 0) return;
        Span<int> s = row[at..];
        if ((info & 0x10) != 0) ReadSample(ref magnitudes, info, u, 0, p, out s[0]);
        if ((info & 0x20) != 0)
        {
            uint v = 32 - (uint)BitOperations.LeadingZeroCount(ReadSample(ref magnitudes, info, u, 1, p, out s[1]));
            line[l] = (byte)(0x80 | Math.Max(line[l] & 0x7Fu, v));
        }
        if ((info & 0x40) != 0) ReadSample(ref magnitudes, info, u, 2, p, out s[4]);
        if ((info & 0x80) != 0)
            line[l + 1] = (byte)(0x80 | 32 - BitOperations.LeadingZeroCount(ReadSample(ref magnitudes, info, u, 3, p, out s[5])));
    }

    /// <summary>The magnitude refinement pass over a stripe.</summary>
    private static void Refine(ref BackwardReader bits, uint[] sigma, Span<int> stripe, int width, int p)
    {
        int half = 1 << p - 2;
        for (int x = 0; x < width; x += 8)
        {
            uint word = bits.Peek(), sig = sigma[x >> 3];
            for (uint todo = sig; todo != 0; todo &= todo - 1, word >>= 1)
            {
                // Bit n is column n / 4, row n % 4, which is also the order of the samples.
                ref int s = ref stripe[4 * x + BitOperations.TrailingZeroCount(todo)];
                s = s ^ (int)(1 - (word & 1)) << p - 1 | half;
            }
            bits.Skip((uint)BitOperations.PopCount(sig));
        }
    }

    /// <summary>Insignificant samples with a significant neighbour in the same stripe.</summary>
    private static void Members(uint[] sigma, uint[] member, int width)
    {
        uint previous = 0;
        for (int i = 0; i < width + 7 >> 3; i++)
        {
            uint s = sigma[i], t = s | previous >> 28 | s << 4 | s >> 4 | sigma[i + 1] << 28;
            previous = s;
            member[i] = (t | (t & 0x77777777) << 1 | (t & 0xEEEEEEEE) >> 1) & ~s;
        }
    }

    /// <summary>Adds the neighbours in the first row of the next stripe.</summary>
    private static void FromBelow(uint[] sigma, uint[] member, uint[] next, int width, bool causal)
    {
        uint previous = 0;
        for (int i = 0; i < width + 7 >> 3; i++)
        {
            uint s = next[i], t = s | previous >> 28 | s << 4 | s >> 4 | next[i + 1] << 28;
            previous = s;
            if (!causal) member[i] |= (t & 0x11111111) << 3;
            member[i] &= ~sigma[i];
        }
    }

    /// <summary>The significance propagation pass over a stripe.</summary>
    private static void Propagate(ref ForwardReader bits, uint[] sigma, uint[] member, uint[] nextSigma, uint[] nextMember,
        Span<int> stripe, int width, int p, uint pattern)
    {
        int value = 3 << p - 2, i = 0;
        for (int x = 0; x < width; x += 8, i++)
        {
            uint todo = member[i] & pattern, found = 0;
            if (todo != 0)
            {
                uint open = ~sigma[i] & pattern;
                for (int n = 0; n < 8; n += 4)
                {
                    uint word = bits.Peek();
                    int used = 0, end = Math.Min(n + 4, width - x);
                    for (int j = 4 * n; j < 4 * end; j++)
                    {
                        if ((todo >> j & 1) == 0) continue;
                        if ((word & 1) != 0)
                        {
                            found |= 1u << j;
                            uint around = (j & 3) switch { 0 => 0x32u, 1 => 0x74u, 2 => 0xE8u, _ => 0xC0u } << (j & ~3);
                            todo |= around & open;
                        }
                        word >>= 1;
                        used++;
                    }
                    for (uint f = end > n ? found & 0xFFFFu << 4 * n : 0; f != 0; f &= f - 1, word >>= 1, used++)
                        stripe[4 * x + BitOperations.TrailingZeroCount(f)] |= (int)(word << 31) | value;
                    bits.Skip(used);
                    if (n == 4)
                    {
                        uint t = found >> 28;
                        t |= (t & 0xE) >> 1 | (t & 7) << 1;
                        member[i + 1] |= t & ~sigma[i + 1];
                    }
                }
            }
            found |= sigma[i];
            uint up = (found & 0x88888888) >> 3;
            if (i > 0) nextMember[i - 1] |= up << 28 & ~nextSigma[i - 1];
            nextMember[i] |= (up | up << 4 | up >> 4) & ~nextSigma[i];
            nextMember[i + 1] |= up >> 28 & ~nextSigma[i + 1];
        }
    }
}
