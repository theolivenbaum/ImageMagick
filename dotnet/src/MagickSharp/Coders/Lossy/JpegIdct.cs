using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// libjpeg-turbo's accurate integer inverse DCT (jidctint), two 8x8 blocks at a time, one per 128-bit lane. Follows the
/// SIMD version, whose 16-bit intermediates saturate, so corrupt files decode identically too.
/// </summary>
internal static class JpegIdct
{
    private const int ConstBits = 13, Pass1Bits = 2;
    private const short F0298 = 2446, F0390 = 3196, F0541 = 4433, F0765 = 6270, F0899 = 7373, F1175 = 9633,
        F1501 = 12299, F1847 = 15137, F1961 = 16069, F2053 = 16819, F2562 = 20995, F3072 = 25172;

    /// <summary>Quantisation steps in natural order, each row repeated for both lanes.</summary>
    internal static Vector256<short>[] BuildTable(ReadOnlySpan<ushort> natural)
    {
        Vector256<short>[] t = new Vector256<short>[8];
        for (int i = 0; i < 8; i++)
        {
            Vector128<short> row = Vector128.Create(natural.Slice(i * 8, 8)).AsInt16();
            t[i] = Vector256.Create(row, row);
        }
        return t;
    }

    /// <summary>
    /// Transforms <paramref name="pairs"/> pairs of horizontally adjacent blocks into 8 rows of samples.
    /// </summary>
    internal static void InverseRow(ReadOnlySpan<short> coefficients, int pairs, ReadOnlySpan<Vector256<short>> table,
        Span<byte> destination, int stride)
    {
        table = table[..8];
        Vector256<short> acMask = Vector256.Create(0, -1, -1, -1, -1, -1, -1, -1, 0, -1, -1, -1, -1, -1, -1, -1);
        for (int p = 0; p < pairs; p++)
        {
            ReadOnlySpan<short> c = coefficients.Slice(p * 128, 128);
            Vector256<short> r0 = Load(c, 0), r1 = Load(c, 8), r2 = Load(c, 16), r3 = Load(c, 24);
            Vector256<short> r4 = Load(c, 32), r5 = Load(c, 40), r6 = Load(c, 48), r7 = Load(c, 56);
            Span<byte> d = destination[(p * 16)..];

            Vector256<short> below = r1 | (r2 | r3) | (r4 | r5) | (r6 | r7);
            if (((r0 & acMask) | below) == Vector256<short>.Zero)
            {
                Vector128<byte> flat = Vector128.Create(
                    Vector64.Create(DcOnly((short)(r0.GetElement(0) * table[0].GetElement(0)))),
                    Vector64.Create(DcOnly((short)(r0.GetElement(8) * table[0].GetElement(0)))));
                for (int y = 0, o = 0; y < 8; y++, o += stride) flat.CopyTo(d.Slice(o, 16));
                continue;
            }
            r0 *= table[0]; r1 *= table[1]; r2 *= table[2]; r3 *= table[3];
            r4 *= table[4]; r5 *= table[5]; r6 *= table[6]; r7 *= table[7];
            Vector256<short> top = r0 << Pass1Bits;
            bool overflow = top >> Pass1Bits != r0;
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, ConstBits - Pass1Bits);
            // The SIMD version has a short cut for blocks whose only coefficients are in the first row, which wraps around.
            if (overflow) KeepTop(top, below, ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, ConstBits + Pass1Bits + 3);
            Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

            // Lane-wise packing puts row a of both blocks in the 64-bit elements 0 and 2, row b in 1 and 3.
            Vector256<sbyte> center = Vector256.Create((sbyte)-128);
            Store(CodecSimd.PackSigned(r0, r1) + center, d, 0, stride);
            Store(CodecSimd.PackSigned(r2, r3) + center, d, 2 * stride, stride);
            Store(CodecSimd.PackSigned(r4, r5) + center, d, 4 * stride, stride);
            Store(CodecSimd.PackSigned(r6, r7) + center, d, 6 * stride, stride);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void KeepTop(Vector256<short> top, Vector256<short> below, ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2,
        ref Vector256<short> r3, ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector128<short> first = below.GetLower() == Vector128<short>.Zero ? Vector128<short>.AllBitsSet : default,
            second = below.GetUpper() == Vector128<short>.Zero ? Vector128<short>.AllBitsSet : default;
        Vector256<short> keep = Vector256.Create(first, second);
        r0 = Vector256.ConditionalSelect(keep, top, r0);
        r1 = Vector256.ConditionalSelect(keep, top, r1);
        r2 = Vector256.ConditionalSelect(keep, top, r2);
        r3 = Vector256.ConditionalSelect(keep, top, r3);
        r4 = Vector256.ConditionalSelect(keep, top, r4);
        r5 = Vector256.ConditionalSelect(keep, top, r5);
        r6 = Vector256.ConditionalSelect(keep, top, r6);
        r7 = Vector256.ConditionalSelect(keep, top, r7);
    }

    /// <summary>One coefficient row of two consecutive blocks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> Load(ReadOnlySpan<short> c, int offset)
        => Vector256.Create(Vector128.Create(c.Slice(offset, 8)), Vector128.Create(c.Slice(offset + 64, 8)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store(Vector256<sbyte> v, Span<byte> d, int offset, int stride)
    {
        Vector256<long> o = Vector256.Shuffle(v.AsInt64(), Vector256.Create(0L, 2, 1, 3));
        o.GetLower().AsByte().CopyTo(d.Slice(offset, 16));
        o.GetUpper().AsByte().CopyTo(d.Slice(offset + stride, 16));
    }

    private static byte DcOnly(short dc)
    {
        int v = ((short)(dc << Pass1Bits) + (1 << (Pass1Bits + 2))) >> (Pass1Bits + 3);
        return (byte)(Math.Clamp(v, -128, 127) + 128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair(int a, int b) => Vector256.Create((a & 0xFFFF) | (b << 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7, int shift)
    {
        // Even part.
        Vector256<short> l = CodecSimd.UnpackLow(r2, r6), h = CodecSimd.UnpackHigh(r2, r6);
        Vector256<int> tmp3L = CodecSimd.MultiplyAddPairs(l, Pair(F0541 + F0765, F0541));
        Vector256<int> tmp3H = CodecSimd.MultiplyAddPairs(h, Pair(F0541 + F0765, F0541));
        Vector256<int> tmp2L = CodecSimd.MultiplyAddPairs(l, Pair(F0541, F0541 - F1847));
        Vector256<int> tmp2H = CodecSimd.MultiplyAddPairs(h, Pair(F0541, F0541 - F1847));
        Vector256<short> zero = Vector256<short>.Zero, sum = r0 + r4, difference = r0 - r4;
        Vector256<int> tmp0L = CodecSimd.UnpackLow(zero, sum).AsInt32() >> (16 - ConstBits);
        Vector256<int> tmp0H = CodecSimd.UnpackHigh(zero, sum).AsInt32() >> (16 - ConstBits);
        Vector256<int> tmp1L = CodecSimd.UnpackLow(zero, difference).AsInt32() >> (16 - ConstBits);
        Vector256<int> tmp1H = CodecSimd.UnpackHigh(zero, difference).AsInt32() >> (16 - ConstBits);
        Vector256<int> round = Vector256.Create(1 << (shift - 1));
        Vector256<int> tmp10L = tmp0L + tmp3L + round, tmp10H = tmp0H + tmp3H + round;
        Vector256<int> tmp13L = tmp0L - tmp3L + round, tmp13H = tmp0H - tmp3H + round;
        Vector256<int> tmp11L = tmp1L + tmp2L + round, tmp11H = tmp1H + tmp2H + round;
        Vector256<int> tmp12L = tmp1L - tmp2L + round, tmp12H = tmp1H - tmp2H + round;

        // Odd part.
        Vector256<short> z3 = r3 + r7, z4 = r1 + r5;
        l = CodecSimd.UnpackLow(z3, z4);
        h = CodecSimd.UnpackHigh(z3, z4);
        Vector256<int> z3L = CodecSimd.MultiplyAddPairs(l, Pair(F1175 - F1961, F1175));
        Vector256<int> z3H = CodecSimd.MultiplyAddPairs(h, Pair(F1175 - F1961, F1175));
        Vector256<int> z4L = CodecSimd.MultiplyAddPairs(l, Pair(F1175, F1175 - F0390));
        Vector256<int> z4H = CodecSimd.MultiplyAddPairs(h, Pair(F1175, F1175 - F0390));
        l = CodecSimd.UnpackLow(r7, r1);
        h = CodecSimd.UnpackHigh(r7, r1);
        Vector256<int> o0L = CodecSimd.MultiplyAddPairs(l, Pair(F0298 - F0899, -F0899)) + z3L;
        Vector256<int> o0H = CodecSimd.MultiplyAddPairs(h, Pair(F0298 - F0899, -F0899)) + z3H;
        Vector256<int> o3L = CodecSimd.MultiplyAddPairs(l, Pair(-F0899, F1501 - F0899)) + z4L;
        Vector256<int> o3H = CodecSimd.MultiplyAddPairs(h, Pair(-F0899, F1501 - F0899)) + z4H;
        l = CodecSimd.UnpackLow(r5, r3);
        h = CodecSimd.UnpackHigh(r5, r3);
        Vector256<int> o1L = CodecSimd.MultiplyAddPairs(l, Pair(F2053 - F2562, -F2562)) + z4L;
        Vector256<int> o1H = CodecSimd.MultiplyAddPairs(h, Pair(F2053 - F2562, -F2562)) + z4H;
        Vector256<int> o2L = CodecSimd.MultiplyAddPairs(l, Pair(-F2562, F3072 - F2562)) + z3L;
        Vector256<int> o2H = CodecSimd.MultiplyAddPairs(h, Pair(-F2562, F3072 - F2562)) + z3H;

        r0 = CodecSimd.PackSigned((tmp10L + o3L) >> shift, (tmp10H + o3H) >> shift);
        r7 = CodecSimd.PackSigned((tmp10L - o3L) >> shift, (tmp10H - o3H) >> shift);
        r1 = CodecSimd.PackSigned((tmp11L + o2L) >> shift, (tmp11H + o2H) >> shift);
        r6 = CodecSimd.PackSigned((tmp11L - o2L) >> shift, (tmp11H - o2H) >> shift);
        r2 = CodecSimd.PackSigned((tmp12L + o1L) >> shift, (tmp12H + o1H) >> shift);
        r5 = CodecSimd.PackSigned((tmp12L - o1L) >> shift, (tmp12H - o1H) >> shift);
        r3 = CodecSimd.PackSigned((tmp13L + o0L) >> shift, (tmp13H + o0H) >> shift);
        r4 = CodecSimd.PackSigned((tmp13L - o0L) >> shift, (tmp13H - o0H) >> shift);
    }

    /// <summary>Transposes the 8x8 matrix in each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<int> a0 = CodecSimd.UnpackLow(r0, r1).AsInt32(), a1 = CodecSimd.UnpackHigh(r0, r1).AsInt32();
        Vector256<int> a2 = CodecSimd.UnpackLow(r2, r3).AsInt32(), a3 = CodecSimd.UnpackHigh(r2, r3).AsInt32();
        Vector256<int> a4 = CodecSimd.UnpackLow(r4, r5).AsInt32(), a5 = CodecSimd.UnpackHigh(r4, r5).AsInt32();
        Vector256<int> a6 = CodecSimd.UnpackLow(r6, r7).AsInt32(), a7 = CodecSimd.UnpackHigh(r6, r7).AsInt32();
        Vector256<int> b0 = CodecSimd.UnpackLow(a0, a2), b1 = CodecSimd.UnpackHigh(a0, a2);
        Vector256<int> b2 = CodecSimd.UnpackLow(a1, a3), b3 = CodecSimd.UnpackHigh(a1, a3);
        Vector256<int> b4 = CodecSimd.UnpackLow(a4, a6), b5 = CodecSimd.UnpackHigh(a4, a6);
        Vector256<int> b6 = CodecSimd.UnpackLow(a5, a7), b7 = CodecSimd.UnpackHigh(a5, a7);
        r0 = CodecSimd.UnpackLow64(b0, b4);
        r1 = CodecSimd.UnpackHigh64(b0, b4);
        r2 = CodecSimd.UnpackLow64(b1, b5);
        r3 = CodecSimd.UnpackHigh64(b1, b5);
        r4 = CodecSimd.UnpackLow64(b2, b6);
        r5 = CodecSimd.UnpackHigh64(b2, b6);
        r6 = CodecSimd.UnpackLow64(b3, b7);
        r7 = CodecSimd.UnpackHigh64(b3, b7);
    }
}
