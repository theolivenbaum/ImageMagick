// Ported from OpenJPEG 2.5.0 (t1.c, mqc.c, mqc_inl.h), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>What rate allocation knows about a coding pass.</summary>
internal struct BlockPass
{
    /// <summary>Bytes needed to decode up to and including this pass.</summary>
    public int Rate;
    /// <summary>Total decrease of the distortion up to and including this pass.</summary>
    public double Distortion;
}

/// <summary>
/// Codes code blocks (EBCOT tier 1), with the default style: one MQ codeword over all passes. An instance holds the state
/// for one block at a time and is reused.
/// </summary>
/// <remarks>
/// The flags are those of <see cref="T1Decoder"/>. A pass first writes its decisions to a buffer, as context and symbol,
/// and the arithmetic coder then runs over them, which keeps the state of each of the two loops in registers.
/// </remarks>
internal sealed class T1Encoder
{
    /// <summary>Fraction bits of the samples, for the distortion estimates.</summary>
    public const int FractionBits = 6;
    private const uint AllPi = 0x249u << 21;
    private const int ContextMag = 14, ContextAgg = 17, ContextUni = 18, MaxPasses = 3 * 32;

    private readonly uint[] _flags = new uint[3200];
    /// <summary>Magnitudes with the sign in the top bit, in stripe-column order with four samples in each column.</summary>
    private readonly uint[] _data = new uint[T1Decoder.MaxSamples];
    private readonly byte[] _symbols = new byte[3 * T1Decoder.MaxSamples];
    private readonly uint[] _contexts = new uint[32];
    private readonly BlockPass[] _passes = new BlockPass[MaxPasses];
    /// <summary>The codeword starts at index 1; the zero before it takes no carry.</summary>
    private readonly byte[] _bytes = new byte[T1Decoder.MaxSamples * 4 + 64];
    private int _width, _height, _length;
    private uint _a, _c;
    private int _ct, _position;

    public int BitPlanes { get; private set; }
    public ReadOnlySpan<BlockPass> Passes => _passes.AsSpan(0, BitPlanes == 0 ? 0 : 3 * BitPlanes - 2);
    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(1, _length);

    /// <summary>Takes the samples of a reversible transform.</summary>
    public void Load(ReadOnlySpan<int> source, int stride, int width, int height)
    {
        Load(source, stride, width, height, default(IntegerSamples));
    }

    /// <summary>Quantises the samples of an irreversible transform.</summary>
    public void Load(ReadOnlySpan<float> source, int stride, int width, int height, float step)
    {
        Load(source, stride, width, height, new RealSamples(step));
    }

    private interface ISamples<T>
    {
        Vector128<int> Convert(Vector128<T> v);
    }

    private readonly struct IntegerSamples : ISamples<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<int> Convert(Vector128<int> v) => v << FractionBits;
    }

    private readonly struct RealSamples(float step) : ISamples<float>
    {
        private readonly float _step = step;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<int> Convert(Vector128<float> v)
        {
            v = v / Vector128.Create(_step) * Vector128.Create((float)(1 << FractionBits));
            return Vector128.ConvertToInt32Native(Vector128.Round(v, MidpointRounding.ToEven));
        }
    }

    private void Load<T, TSamples>(ReadOnlySpan<T> source, int stride, int width, int height, TSamples samples)
        where T : unmanaged where TSamples : struct, ISamples<T>
    {
        (_width, _height) = (width, height);
        Span<uint> data = _data.AsSpan(0, width * (height + 3 & ~3));
        Span<T> last = stackalloc T[16];
        Vector128<int> all = default;
        for (int y = 0; y < height; y += 4)
        {
            int rows = Math.Min(4, height - y);
            for (int x = 0; x < width; x += 4)
            {
                Vector128<int> r0, r1, r2, r3;
                int columns = Math.Min(4, width - x);
                if (rows == 4 && columns == 4)
                {
                    ReadOnlySpan<T> s = source[(y * stride + x)..];
                    r0 = samples.Convert(Vector128.Create(s));
                    r1 = samples.Convert(Vector128.Create(s[stride..]));
                    r2 = samples.Convert(Vector128.Create(s[(2 * stride)..]));
                    r3 = samples.Convert(Vector128.Create(s[(3 * stride)..]));
                }
                else
                {
                    last.Clear();
                    for (int r = 0; r < rows; r++) source.Slice((y + r) * stride + x, columns).CopyTo(last[(4 * r)..]);
                    r0 = samples.Convert(Vector128.Create<T>(last));
                    r1 = samples.Convert(Vector128.Create<T>(last[4..]));
                    r2 = samples.Convert(Vector128.Create<T>(last[8..]));
                    r3 = samples.Convert(Vector128.Create<T>(last[12..]));
                }
                all |= Magnitude(ref r0) | Magnitude(ref r1) | Magnitude(ref r2) | Magnitude(ref r3);
                Vector128<ulong> a = ZipLow(r0, r1), b = ZipLow(r2, r3), c = ZipHigh(r0, r1), d = ZipHigh(r2, r3);
                Vector128.Create(a.GetLower(), b.GetLower()).AsUInt32().CopyTo(data);
                if (columns == 4)
                {
                    Vector128.Create(a.GetUpper(), b.GetUpper()).AsUInt32().CopyTo(data[4..]);
                    Vector128.Create(c.GetLower(), d.GetLower()).AsUInt32().CopyTo(data[8..]);
                    Vector128.Create(c.GetUpper(), d.GetUpper()).AsUInt32().CopyTo(data[12..]);
                }
                else
                {
                    if (columns > 1) Vector128.Create(a.GetUpper(), b.GetUpper()).AsUInt32().CopyTo(data[4..]);
                    if (columns > 2) Vector128.Create(c.GetLower(), d.GetLower()).AsUInt32().CopyTo(data[8..]);
                }
                data = data[(4 * columns)..];
            }
        }
        uint max = (uint)(all[0] | all[1] | all[2] | all[3]) & int.MaxValue;
        BitPlanes = Math.Max(BitOperations.Log2(max) + 1 - FractionBits, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ZipLow(Vector128<int> a, Vector128<int> b)
        => (Sse2.IsSupported ? Sse2.UnpackLow(a, b) : Vector128.Create(a[0], b[0], a[1], b[1])).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ZipHigh(Vector128<int> a, Vector128<int> b)
        => (Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : Vector128.Create(a[2], b[2], a[3], b[3])).AsUInt64();

    /// <summary>Two's complement to sign and magnitude; returns the magnitude.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Magnitude(ref Vector128<int> v)
    {
        Vector128<int> sign = v >> 31, m = (v ^ sign) - sign;
        v = m | sign << 31;
        return m;
    }

    /// <summary>opj_t1_encode_cblk(); <paramref name="weight"/> is that of one unit of the lowest bit plane. Returns the total distortion.</summary>
    public double Encode(int orientation, double weight)
    {
        _length = 0;
        if (BitPlanes == 0) return 0;
        _flags.AsSpan(0, (_width + 2) * ((_height + 3 >> 2) + 2)).Clear();
        Span<uint> contexts = _contexts;
        contexts.Fill(T1Tables.MqStates[0]);
        contexts[ContextUni] = T1Tables.MqStates[46 << 1];
        contexts[ContextAgg] = T1Tables.MqStates[3 << 1];
        contexts[0] = T1Tables.MqStates[4 << 1];
        (_a, _c, _ct, _position) = (0x8000, 0, 12, 0);
        _bytes[0] = 0;
        ReadOnlySpan<byte> zero = T1Tables.ZeroContexts.Slice(orientation << 9, 512);
        double total = 0;
        int count = 3 * BitPlanes - 2;
        for (int n = 0, plane = BitPlanes - 1, kind = 2; n < count; n++)
        {
            int error = 0;
            int symbols = kind switch
            {
                0 => Significance(zero, plane, ref error),
                1 => Refinement(plane, ref error),
                _ => Cleanup(zero, plane, ref error),
            };
            Code(_symbols.AsSpan(0, symbols));
            double w = weight * (1 << plane);
            total += w * (w * error / 8192.0);
            _passes[n] = new BlockPass { Rate = _position - 1 + 3, Distortion = total };
            if (++kind == 3) (kind, plane) = (0, plane - 1);
        }
        Flush();
        // The position is now one past the last byte.
        _length = _position - 1;
        int last = _length;
        for (int n = count; --n >= 0;)
        {
            ref BlockPass pass = ref _passes[n];
            if (n == count - 1 || pass.Rate > last) pass.Rate = last; else last = pass.Rate;
        }
        for (int n = 0; n < count; n++)
        {
            ref BlockPass pass = ref _passes[n];
            // No pass may end in FF.
            if (_bytes[pass.Rate] == 0xFF) pass.Rate--;
        }
        return total;
    }

    /// <summary>One bit for each sample of a column, at the place of its row in a flags word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Ones(ReadOnlySpan<uint> column, int shift)
        => Vector128.ShiftLeft(Vector128.Create(column), shift).ExtractMostSignificantBits();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Candidates(uint flags)
    {
        uint row = flags | flags >> 1 | flags >> 2;
        return (row | row >> 6 | flags >> 3 | flags >> 5) & ~(flags >> 4) & ~(flags >> 21);
    }

    private static uint RowMask(int rowsLeft) => rowsLeft >= 4 ? 0x249 : 0x249 & (1u << 3 * rowsLeft) - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Row(int b) => b * 11 >> 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SignIndex(uint flags, uint left, uint right, int b)
        => flags >> b & 0xAA | left >> 19 + b & 1 | right >> 17 + b & 4 | flags >> (b == 0 ? 14 : 12 + b) & 16 | flags >> 16 + b & 64;

    /// <summary>opj_t1_update_flags(): makes a sample significant for its neighbours; returns the word of its own column.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SetSignificant(Span<uint> flags, int p, uint own, int b, uint sign, int stride)
    {
        flags[p - 1] |= 0x20u << b;
        flags[p + 1] |= 8u << b;
        if (b == 0)
        {
            Span<uint> north = flags.Slice(p - stride - 1, 3);
            north[0] |= 1u << 17;
            north[1] |= sign << 31 | 1u << 16;
            north[2] |= 1u << 15;
        }
        else if (b == 9)
        {
            Span<uint> south = flags.Slice(p + stride - 1, 3);
            south[0] |= 4;
            south[1] |= sign << 18 | 2;
            south[2] |= 1;
        }
        return own | (sign << 19 | 0x10) << b;
    }

    private int Significance(ReadOnlySpan<byte> zero, int plane, ref int error)
    {
        int width = _width, stride = width + 2, count = 0, sum = 0, shift = 31 - plane - FractionBits;
        zero = zero[..512];
        ReadOnlySpan<short> errors = plane > 0 ? T1Tables.SignificanceError : T1Tables.SignificanceError0;
        errors = errors[..128];
        Span<uint> flags = _flags;
        ReadOnlySpan<uint> data = _data;
        Span<byte> symbols = _symbols;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = Candidates(own) & rows;
                if (todo == 0) continue;
                uint ones = Ones(data, shift);
                do
                {
                    int b = BitOperations.TrailingZeroCount(todo), row = Row(b);
                    todo &= todo - 1;
                    uint one = ones >> row & 1;
                    symbols[count++] = (byte)(zero[(int)(own >> b & 0x1FF)] | one << 7);
                    if (one != 0)
                    {
                        uint sample = data[row], sign = sample >> 31;
                        symbols[count++] = (byte)(T1Tables.SignContexts[(int)SignIndex(own, flags[p - 1], flags[p + 1], b)] ^ sign << 7);
                        sum += errors[(int)(sample >> plane & 127)];
                        own = SetSignificant(flags, p, own, b, sign, stride);
                        todo = Candidates(own) & rows & unchecked((uint)(-2 << b));
                    }
                    own |= 1u << 21 + b;
                } while (todo != 0);
                flags[p] = own;
            }
        }
        error = sum;
        return count;
    }

    private int Refinement(int plane, ref int error)
    {
        int width = _width, stride = width + 2, count = 0, sum = 0, bit = plane + FractionBits;
        ReadOnlySpan<short> errors = plane > 0 ? T1Tables.RefinementError : T1Tables.RefinementError0;
        errors = errors[..128];
        Span<uint> flags = _flags;
        ReadOnlySpan<uint> data = _data;
        Span<byte> symbols = _symbols;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = own >> 4 & ~(own >> 21) & rows;
                if (todo == 0) continue;
                flags[p] = own | todo << 20;
                do
                {
                    int b = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    uint f = own >> b, sample = data[Row(b)];
                    int context = (f & 1u << 20) != 0 ? ContextMag + 2 : (f & 0x1EF) != 0 ? ContextMag + 1 : ContextMag;
                    symbols[count++] = (byte)((uint)context | (sample >> bit & 1) << 7);
                    sum += errors[(int)(sample >> plane & 127)];
                } while (todo != 0);
            }
        }
        error = sum;
        return count;
    }

    private int Cleanup(ReadOnlySpan<byte> zero, int plane, ref int error)
    {
        int width = _width, stride = width + 2, count = 0, sum = 0, shift = 31 - plane - FractionBits;
        zero = zero[..512];
        ReadOnlySpan<short> errors = plane > 0 ? T1Tables.SignificanceError : T1Tables.SignificanceError0;
        errors = errors[..128];
        Span<uint> flags = _flags;
        ReadOnlySpan<uint> data = _data;
        Span<byte> symbols = _symbols;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = ~(own >> 4 | own >> 21) & rows;
                if (todo != 0)
                {
                    uint ones = Ones(data, shift);
                    bool known = false;
                    if (own == 0 && left >= 4)
                    {
                        // Nothing around the column yet: one decision for all four, then the row of the first one.
                        if (ones == 0)
                        {
                            symbols[count++] = ContextAgg;
                            continue;
                        }
                        int run = BitOperations.TrailingZeroCount(ones);
                        symbols[count++] = ContextAgg | 0x80;
                        symbols[count++] = (byte)(ContextUni | run >> 1 << 7);
                        symbols[count++] = (byte)(ContextUni | (run & 1) << 7);
                        todo = todo >> run * 3 << run * 3;
                        known = true;
                    }
                    do
                    {
                        int b = BitOperations.TrailingZeroCount(todo), row = Row(b);
                        todo &= todo - 1;
                        uint one = ones >> row & 1;
                        if (!known) symbols[count++] = (byte)(zero[(int)(own >> b & 0x1FF)] | one << 7);
                        known = false;
                        if (one == 0) continue;
                        uint sample = data[row], sign = sample >> 31;
                        symbols[count++] = (byte)(T1Tables.SignContexts[(int)SignIndex(own, flags[p - 1], flags[p + 1], b)] ^ sign << 7);
                        sum += errors[(int)(sample >> plane & 127)];
                        own = SetSignificant(flags, p, own, b, sign, stride);
                    } while (todo != 0);
                }
                flags[p] = own & ~AllPi;
            }
        }
        error = sum;
        return count;
    }

    /// <summary>Runs the arithmetic coder over decisions: context in the low bits, symbol in bit 7.</summary>
    private void Code(ReadOnlySpan<byte> symbols)
    {
        Span<uint> contexts = _contexts;
        contexts = contexts[..32];
        Span<byte> bytes = _bytes;
        ReadOnlySpan<uint> states = T1Tables.MqStates[..128];
        uint a = _a, c = _c;
        int ct = _ct, position = _position;
        foreach (byte symbol in symbols)
        {
            ref uint state = ref contexts[symbol & 31];
            uint s = state, qe = s >> 16;
            a -= qe;
            if (((uint)symbol >> 7 ^ s & 1) == 0)
            {
                if ((a & 0x8000) != 0)
                {
                    c += qe;
                    continue;
                }
                if (a < qe) a = qe; else c += qe;
                s >>= 1;
            }
            else
            {
                if (a < qe) c += qe; else a = qe;
                s >>= 8;
            }
            state = states[(int)(s & 127)];
            int n = BitOperations.LeadingZeroCount(a) - 16;
            a <<= n;
            while (n >= ct)
            {
                c <<= ct;
                n -= ct;
                ByteOut(bytes, ref c, ref ct, ref position);
            }
            c <<= n;
            ct -= n;
        }
        (_a, _c, _ct, _position) = (a, c, ct, position);
    }

    private static void ByteOut(Span<byte> bytes, ref uint c, ref int ct, ref int position)
    {
        // The arrays hold any block of up to 31 bit planes; a reversible overflow could still ask for more.
        if (position + 1 >= bytes.Length) throw new MagickException("UnableToEncodeImageFile: code block too large");
        if (bytes[position] != 0xFF)
        {
            if ((c & 0x8000000) != 0 && ++bytes[position] == 0xFF) c &= 0x7FFFFFF;
            else
            {
                bytes[++position] = (byte)(c >> 19);
                c &= 0x7FFFF;
                ct = 8;
                return;
            }
        }
        bytes[++position] = (byte)(c >> 20);
        c &= 0xFFFFF;
        ct = 7;
    }

    private void Flush()
    {
        Span<byte> bytes = _bytes;
        uint limit = _c + _a;
        _c |= 0xFFFF;
        if (_c >= limit) _c -= 0x8000;
        _c <<= _ct;
        ByteOut(bytes, ref _c, ref _ct, ref _position);
        _c <<= _ct;
        ByteOut(bytes, ref _c, ref _ct, ref _position);
        if (bytes[_position] != 0xFF) _position++;
    }
}
