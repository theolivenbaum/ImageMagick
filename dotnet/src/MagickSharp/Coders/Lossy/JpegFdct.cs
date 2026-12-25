using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// libjpeg-turbo's forward DCTs with quantisation; the integer ones transform two blocks at a time, one per 128-bit lane.
/// Coefficients come out in zigzag order together with a bit mask of the non-zero ones.
/// </summary>
internal sealed class JpegFdct
{
    private const int ConstBits = 13, Pass1Bits = 2;
    private const short F0298 = 2446, F0390 = 3196, F0541 = 4433, F0765 = 6270, F0899 = 7373, F1175 = 9633,
        F1501 = 12299, F1847 = 15137, F1961 = 16069, F2053 = 16819, F2562 = 20995, F3072 = 25172;

    private readonly bool _fast, _scalar;
    private readonly Vector256<ushort>[] _reciprocal = new Vector256<ushort>[8], _correction = new Vector256<ushort>[8],
        _scale = new Vector256<ushort>[8];
    private readonly Vector256<float>[]? _float;
    private readonly int[] _divisors = new int[64];
    private static readonly Vector512<short>[] ZigzagOrder = BuildZigzag();

    /// <param name="natural">Quantisation steps in natural order.</param>
    internal JpegFdct(ReadOnlySpan<ushort> natural, JpegDctMethod method)
    {
        if (method == JpegDctMethod.Float) _float = JpegFloatFdct.BuildTable(natural);
        _fast = method == JpegDctMethod.Fast;
        Span<ushort> reciprocal = stackalloc ushort[64], correction = stackalloc ushort[64], scale = stackalloc ushort[64];
        for (int i = 0; i < 64; i++)
        {
            int d = natural[i] << 3;
            if (_fast) d = (natural[i] * JpegAanIdct.Factor(i) + (1 << 10)) >> 11;
            _divisors[i] = d;
            // compute_reciprocal(); divisor 1 cannot be expressed with a 16-bit scale.
            int b = 31 - int.LeadingZeroCount(d), r = 16 + b;
            uint fq = (uint)((1L << r) / d), fr = (uint)((1L << r) % d);
            int c = d / 2;
            if (fr == 0) { fq >>= 1; r--; }
            else if (fr <= d / 2) c++;
            else fq++;
            if (r <= 16) { _scalar = true; continue; }
            (reciprocal[i], correction[i], scale[i]) = ((ushort)fq, (ushort)c, (ushort)(1 << (32 - r)));
        }
        for (int i = 0; i < 8; i++)
        {
            _reciprocal[i] = Twice(reciprocal.Slice(i * 8, 8));
            _correction[i] = Twice(correction.Slice(i * 8, 8));
            _scale[i] = Twice(scale.Slice(i * 8, 8));
        }

        static Vector256<ushort> Twice(ReadOnlySpan<ushort> v) => Vector256.Create(Vector128.Create(v), Vector128.Create(v));
    }

    private static Vector512<short>[] BuildZigzag()
    {
        short[] order = new short[64];
        for (int i = 0; i < 64; i++) order[i] = JpegDecoder.Natural[i];
        return [Vector512.Create(order.AsSpan(0, 32)), Vector512.Create(order.AsSpan(32, 32))];
    }

    /// <summary>
    /// Transforms <paramref name="blocks"/> horizontally adjacent blocks. The samples must be readable, and the
    /// coefficients writable, up to the next even block count.
    /// </summary>
    internal void ForwardRow(ReadOnlySpan<byte> samples, int stride, int blocks, Span<short> coefficients, Span<ulong> masks)
    {
        if (_float is { } table)
        {
            Span<Vector128<short>> r = stackalloc Vector128<short>[8];
            for (int b = 0; b < blocks; b++)
            {
                JpegFloatFdct.Forward(samples[(b * 8)..], stride, table, r);
                masks[b] = Zigzag(coefficients.Slice(b * 64, 64), r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7]);
            }
            return;
        }
        for (int b = 0; b < blocks; b += 2)
            Forward(samples[(b * 8)..], stride, coefficients.Slice(b * 64, 128), masks.Slice(b, 2));
    }

    private void Forward(ReadOnlySpan<byte> s, int stride, Span<short> c, Span<ulong> masks)
    {
        Vector256<short> r0 = Load(s, 0), r1 = Load(s, stride), r2 = Load(s, stride * 2), r3 = Load(s, stride * 3);
        Vector256<short> r4 = Load(s, stride * 4), r5 = Load(s, stride * 5), r6 = Load(s, stride * 6), r7 = Load(s, stride * 7);
        JpegIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        if (_fast)
        {
            Fast(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            JpegIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Fast(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        }
        else
        {
            Slow(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, first: true);
            JpegIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Slow(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, first: false);
        }
        if (_scalar) (r0, r1, r2, r3, r4, r5, r6, r7) = (Divide(r0, 0), Divide(r1, 1), Divide(r2, 2), Divide(r3, 3),
            Divide(r4, 4), Divide(r5, 5), Divide(r6, 6), Divide(r7, 7));
        else
        {
            ReadOnlySpan<Vector256<ushort>> q = _reciprocal.AsSpan(0, 8), o = _correction.AsSpan(0, 8), f = _scale.AsSpan(0, 8);
            r0 = Quantize(r0, q[0], o[0], f[0]);
            r1 = Quantize(r1, q[1], o[1], f[1]);
            r2 = Quantize(r2, q[2], o[2], f[2]);
            r3 = Quantize(r3, q[3], o[3], f[3]);
            r4 = Quantize(r4, q[4], o[4], f[4]);
            r5 = Quantize(r5, q[5], o[5], f[5]);
            r6 = Quantize(r6, q[6], o[6], f[6]);
            r7 = Quantize(r7, q[7], o[7], f[7]);
        }
        masks[0] = Zigzag(c[..64], r0.GetLower(), r1.GetLower(), r2.GetLower(), r3.GetLower(), r4.GetLower(), r5.GetLower(),
            r6.GetLower(), r7.GetLower());
        masks[1] = Zigzag(c.Slice(64, 64), r0.GetUpper(), r1.GetUpper(), r2.GetUpper(), r3.GetUpper(), r4.GetUpper(),
            r5.GetUpper(), r6.GetUpper(), r7.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Zigzag(Span<short> c, Vector128<short> r0, Vector128<short> r1, Vector128<short> r2, Vector128<short> r3,
        Vector128<short> r4, Vector128<short> r5, Vector128<short> r6, Vector128<short> r7)
    {
        if (Avx512BW.IsSupported)
        {
            Vector512<short> a = Vector512.Create(Vector256.Create(r0, r1), Vector256.Create(r2, r3));
            Vector512<short> b = Vector512.Create(Vector256.Create(r4, r5), Vector256.Create(r6, r7));
            Vector512<short> lo = Avx512BW.PermuteVar32x16x2(a, ZigzagOrder[0], b), hi = Avx512BW.PermuteVar32x16x2(a, ZigzagOrder[1], b);
            lo.CopyTo(c);
            hi.CopyTo(c[32..]);
            uint zerosLo = (uint)Vector512.Equals(lo, Vector512<short>.Zero).ExtractMostSignificantBits();
            uint zerosHi = (uint)Vector512.Equals(hi, Vector512<short>.Zero).ExtractMostSignificantBits();
            return ~(zerosLo | (ulong)zerosHi << 32);
        }
        Span<short> n = stackalloc short[64];
        r0.CopyTo(n);
        r1.CopyTo(n[8..]);
        r2.CopyTo(n[16..]);
        r3.CopyTo(n[24..]);
        r4.CopyTo(n[32..]);
        r5.CopyTo(n[40..]);
        r6.CopyTo(n[48..]);
        r7.CopyTo(n[56..]);
        ReadOnlySpan<byte> order = JpegDecoder.Natural[..64];
        ulong mask = 0;
        for (int i = 0; i < 64; i++)
        {
            short v = n[order[i] & 63];
            c[i] = v;
            if (v != 0) mask |= 1UL << i;
        }
        return mask;
    }

    /// <summary>One sample row of two blocks, level shifted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(ReadOnlySpan<byte> s, int offset)
        => Vector256.WidenLower(Vector128.Create(s.Slice(offset, 16)).ToVector256()).AsInt16() - Vector256.Create((short)128);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Quantize(Vector256<short> v, Vector256<ushort> reciprocal, Vector256<ushort> correction, Vector256<ushort> scale)
    {
        Vector256<short> sign = v >> 15;
        Vector256<ushort> a = ((v ^ sign) - sign).AsUInt16() + correction;
        Vector256<short> r = CodecSimd.MultiplyHigh(CodecSimd.MultiplyHigh(a, reciprocal), scale).AsInt16();
        return (r ^ sign) - sign;
    }

    private Vector256<short> Divide(Vector256<short> v, int row)
    {
        for (int i = 0; i < 16; i++)
        {
            int d = _divisors[row * 8 + (i & 7)], x = v.GetElement(i), a = (Math.Abs(x) + d / 2) / d;
            v = v.WithElement(i, (short)(x < 0 ? -a : a));
        }
        return v;
    }

    // jfdctfst: products keep 8 fraction bits and are truncated.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fast(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> tmp0 = r0 + r7, tmp7 = r0 - r7, tmp1 = r1 + r6, tmp6 = r1 - r6;
        Vector256<short> tmp2 = r2 + r5, tmp5 = r2 - r5, tmp3 = r3 + r4, tmp4 = r3 - r4;
        Vector256<short> tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        r0 = tmp10 + tmp11;
        r4 = tmp10 - tmp11;
        Vector256<short> z1 = Scale(tmp12 + tmp13, 181);
        r2 = tmp13 + z1;
        r6 = tmp13 - z1;
        tmp10 = tmp4 + tmp5;
        tmp11 = tmp5 + tmp6;
        tmp12 = tmp6 + tmp7;
        Vector256<short> z5 = Scale(tmp10 - tmp12, 98), z2 = Scale(tmp10, 139) + z5, z4 = Scale(tmp12, 334) + z5;
        Vector256<short> z3 = Scale(tmp11, 181), z11 = tmp7 + z3, z13 = tmp7 - z3;
        r5 = z13 + z2;
        r3 = z13 - z2;
        r1 = z11 + z4;
        r7 = z11 - z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Scale(Vector256<short> v, int factor)
        => CodecSimd.MultiplyHigh(v << 2, Vector256.Create((short)(factor << 6)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(int a, int b) => Vector256.Create((a & 0xFFFF) | (b << 16)).AsInt16();

    // jfdctint.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Slow(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7, bool first)
    {
        Vector256<short> tmp0 = r0 + r7, tmp7 = r0 - r7, tmp1 = r1 + r6, tmp6 = r1 - r6;
        Vector256<short> tmp2 = r2 + r5, tmp5 = r2 - r5, tmp3 = r3 + r4, tmp4 = r3 - r4;
        Vector256<short> tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        int shift = first ? ConstBits - Pass1Bits : ConstBits + Pass1Bits;
        if (first)
        {
            r0 = (tmp10 + tmp11) << Pass1Bits;
            r4 = (tmp10 - tmp11) << Pass1Bits;
        }
        else
        {
            Vector256<short> half = Vector256.Create((short)(1 << (Pass1Bits - 1)));
            r0 = (tmp10 + tmp11 + half) >> Pass1Bits;
            r4 = (tmp10 - tmp11 + half) >> Pass1Bits;
        }
        Vector256<int> round = Vector256.Create(1 << (shift - 1));
        Vector256<short> l = CodecSimd.UnpackLow(tmp13, tmp12), h = CodecSimd.UnpackHigh(tmp13, tmp12);
        r2 = Rotate(l, h, Pair(F0541 + F0765, F0541), round, shift);
        r6 = Rotate(l, h, Pair(F0541, F0541 - F1847), round, shift);

        Vector256<short> z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
        l = CodecSimd.UnpackLow(z3, z4);
        h = CodecSimd.UnpackHigh(z3, z4);
        Vector256<int> z3L = CodecSimd.MultiplyAddPairs(l, Pair(F1175 - F1961, F1175)) + round;
        Vector256<int> z3H = CodecSimd.MultiplyAddPairs(h, Pair(F1175 - F1961, F1175)) + round;
        Vector256<int> z4L = CodecSimd.MultiplyAddPairs(l, Pair(F1175, F1175 - F0390)) + round;
        Vector256<int> z4H = CodecSimd.MultiplyAddPairs(h, Pair(F1175, F1175 - F0390)) + round;
        l = CodecSimd.UnpackLow(tmp4, tmp7);
        h = CodecSimd.UnpackHigh(tmp4, tmp7);
        r7 = Rotate(l, h, Pair(F0298 - F0899, -F0899), z3L, z3H, shift);
        r1 = Rotate(l, h, Pair(-F0899, F1501 - F0899), z4L, z4H, shift);
        l = CodecSimd.UnpackLow(tmp5, tmp6);
        h = CodecSimd.UnpackHigh(tmp5, tmp6);
        r5 = Rotate(l, h, Pair(F2053 - F2562, -F2562), z4L, z4H, shift);
        r3 = Rotate(l, h, Pair(-F2562, F3072 - F2562), z3L, z3H, shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rotate(Vector256<short> l, Vector256<short> h, Vector256<short> factors, Vector256<int> add, int shift)
        => Rotate(l, h, factors, add, add, shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rotate(Vector256<short> l, Vector256<short> h, Vector256<short> factors, Vector256<int> addL,
        Vector256<int> addH, int shift)
        => CodecSimd.PackSigned((CodecSimd.MultiplyAddPairs(l, factors) + addL) >> shift,
            (CodecSimd.MultiplyAddPairs(h, factors) + addH) >> shift);
}
