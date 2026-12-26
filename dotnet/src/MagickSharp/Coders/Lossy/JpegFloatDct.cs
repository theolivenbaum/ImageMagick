// Port of the AA&N transforms of libjpeg-turbo 2.1.5 (jidctflt.c, jidctfst.c, jfdctflt.c, jfdctfst.c). Copyright 1991-2020 Thomas G. Lane, Guido
// Vollbeding and the libjpeg-turbo project. See licenses/libjpeg-turbo.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>The transforms of the libjpeg API: accurate integer, fast integer and floating point.</summary>
internal enum JpegDctMethod { Slow, Fast, Float }

/// <summary>
/// libjpeg-turbo's other two inverse DCTs, both after Arai, Agui and Nakajima: jidctfst with 16-bit products (two blocks at
/// a time), and jidctflt. They follow the SIMD versions step by step, since every intermediate rounding shows in the output.
/// </summary>
internal static class JpegAanIdct
{
    internal static ReadOnlySpan<double> Factors => [1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379];

    /// <summary>The factors of a coefficient with 14 fraction bits (aanscales[]).</summary>
    internal static int Factor(int i) => (int)Math.Round(Factors[i >> 3] * Factors[i & 7] * 16384);

    /// <summary>Quantisation steps in natural order times the factors with 2 fraction bits, each row repeated for both lanes.</summary>
    internal static Vector256<short>[] BuildFastTable(ReadOnlySpan<ushort> natural)
    {
        Vector256<short>[] t = new Vector256<short>[8];
        Span<short> row = stackalloc short[16];
        for (int i = 0; i < 64; i++)
        {
            row[i & 7] = row[(i & 7) + 8] = (short)(((long)natural[i] * Factor(i) + (1 << 11)) >> 12);
            if ((i & 7) == 7) t[i >> 3] = Vector256.Create<short>(row);
        }
        return t;
    }

    internal static Vector256<float>[] BuildFloatTable(ReadOnlySpan<ushort> natural)
    {
        Vector256<float>[] t = new Vector256<float>[8];
        Span<float> row = stackalloc float[8];
        for (int i = 0; i < 64; i++)
        {
            row[i & 7] = (float)(natural[i] * Factors[i >> 3] * Factors[i & 7]);
            if ((i & 7) == 7) t[i >> 3] = Vector256.Create<float>(row);
        }
        return t;
    }

    /// <summary>jidctfst of <paramref name="pairs"/> pairs of adjacent blocks into 8 rows of samples.</summary>
    internal static void InverseRow(ReadOnlySpan<short> coefficients, int pairs, ReadOnlySpan<Vector256<short>> table, Span<byte> destination, int stride)
    {
        table = table[..8];
        Vector256<sbyte> center = Vector256.Create((sbyte)-128);
        for (int p = 0; p < pairs; p++)
        {
            ReadOnlySpan<short> c = coefficients.Slice(p * 128, 128);
            Vector256<short> r0 = JpegIdct.Load(c, 0) * table[0], r1 = JpegIdct.Load(c, 8) * table[1];
            Vector256<short> r2 = JpegIdct.Load(c, 16) * table[2], r3 = JpegIdct.Load(c, 24) * table[3];
            Vector256<short> r4 = JpegIdct.Load(c, 32) * table[4], r5 = JpegIdct.Load(c, 40) * table[5];
            Vector256<short> r6 = JpegIdct.Load(c, 48) * table[6], r7 = JpegIdct.Load(c, 56) * table[7];
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            JpegIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            JpegIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Span<byte> d = destination[(p * 16)..];
            JpegIdct.Store(CodecSimd.PackSigned(r0 >> 5, r1 >> 5) + center, d, 0, stride);
            JpegIdct.Store(CodecSimd.PackSigned(r2 >> 5, r3 >> 5) + center, d, 2 * stride, stride);
            JpegIdct.Store(CodecSimd.PackSigned(r4 >> 5, r5 >> 5) + center, d, 4 * stride, stride);
            JpegIdct.Store(CodecSimd.PackSigned(r6 >> 5, r7 >> 5) + center, d, 6 * stride, stride);
        }
    }

    /// <summary>pmulhw with a factor that has 8 fraction bits, on a value scaled by 4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Scale(Vector256<short> v, int factor) => CodecSimd.MultiplyHigh(v, Vector256.Create((short)(factor << 6)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> tmp10 = r0 + r4, tmp11 = r0 - r4, tmp13 = r2 + r6, tmp12 = Scale((r2 - r6) << 2, 362) - tmp13;
        Vector256<short> tmp0 = tmp10 + tmp13, tmp3 = tmp10 - tmp13, tmp1 = tmp11 + tmp12, tmp2 = tmp11 - tmp12;

        Vector256<short> z13 = r5 + r3, z10 = r5 - r3, z11 = r1 + r7, z12 = (r1 - r7) << 2, z10Scaled = z10 << 2;
        Vector256<short> tmp7 = z11 + z13, z5 = Scale(z10Scaled + z12, 473);
        // -2.613 z10 + z5 in steps that do not overflow.
        Vector256<short> tmp6 = Scale(z10Scaled, 256 - 669) - z10 + z5 - tmp7;
        Vector256<short> tmp5 = Scale((z11 - z13) << 2, 362) - tmp6, tmp4 = Scale(z12, 277) - z5 + tmp5;
        (r0, r7) = (tmp0 + tmp7, tmp0 - tmp7);
        (r1, r6) = (tmp1 + tmp6, tmp1 - tmp6);
        (r2, r5) = (tmp2 + tmp5, tmp2 - tmp5);
        (r4, r3) = (tmp3 + tmp4, tmp3 - tmp4);
    }

    /// <summary>jidctflt of adjacent blocks into 8 rows of samples.</summary>
    internal static void InverseRow(ReadOnlySpan<short> coefficients, int blocks, ReadOnlySpan<Vector256<float>> table, Span<byte> destination, int stride)
    {
        table = table[..8];
        for (int b = 0; b < blocks; b++)
        {
            ReadOnlySpan<short> c = coefficients.Slice(b * 64, 64);
            Vector256<float> r0 = Load(c, 0) * table[0], r1 = Load(c, 8) * table[1], r2 = Load(c, 16) * table[2], r3 = Load(c, 24) * table[3];
            Vector256<float> r4 = Load(c, 32) * table[4], r5 = Load(c, 40) * table[5], r6 = Load(c, 48) * table[6], r7 = Load(c, 56) * table[7];
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            Span<byte> d = destination[(b * 8)..];
            Store(r0, d);
            Store(r1, d[stride..]);
            Store(r2, d[(2 * stride)..]);
            Store(r3, d[(3 * stride)..]);
            Store(r4, d[(4 * stride)..]);
            Store(r5, d[(5 * stride)..]);
            Store(r6, d[(6 * stride)..]);
            Store(r7, d[(7 * stride)..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<short> c, int offset)
        => Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.Create(c.Slice(offset, 8)).ToVector256()));

    /// <summary>
    /// Adding 3*2^25 leaves the value divided by 8 and rounded half to even in the low 16 bits; anything larger wraps, as in
    /// the original.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<float> v, Span<byte> d)
    {
        Vector256<int> i = ((v + Vector256.Create(100663296f)).AsInt32() << 16) >> 16;
        Vector128<short> s = Vector128.Narrow(i.GetLower(), i.GetUpper());
        (Vector128.NarrowWithSaturation(s, s) + Vector128.Create((sbyte)-128)).AsByte().GetLower().CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        Vector256<float> root = Vector256.Create(1.414213562373095048801689f);
        Vector256<float> tmp10 = r0 + r4, tmp11 = r0 - r4, tmp13 = r2 + r6, tmp12 = (r2 - r6) * root - tmp13;
        Vector256<float> tmp0 = tmp10 + tmp13, tmp3 = tmp10 - tmp13, tmp1 = tmp11 + tmp12, tmp2 = tmp11 - tmp12;

        Vector256<float> z13 = r5 + r3, z10 = r5 - r3, z11 = r1 + r7, z12 = r1 - r7;
        Vector256<float> tmp7 = z11 + z13, z5 = (z10 + z12) * Vector256.Create(1.847759065022573512256366f);
        Vector256<float> tmp6 = z10 * Vector256.Create(-2.613125929752753055713286f) + z5 - tmp7;
        Vector256<float> tmp5 = (z11 - z13) * root - tmp6, tmp4 = z12 * Vector256.Create(1.082392200292393968799446f) - z5 + tmp5;
        (r0, r7) = (tmp0 + tmp7, tmp0 - tmp7);
        (r1, r6) = (tmp1 + tmp6, tmp1 - tmp6);
        (r2, r5) = (tmp2 + tmp5, tmp2 - tmp5);
        (r4, r3) = (tmp3 + tmp4, tmp3 - tmp4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        TransposeLanes(ref r0, ref r1, ref r2, ref r3);
        TransposeLanes(ref r4, ref r5, ref r6, ref r7);
        (r0, r4) = (Vector256.Create(r0.GetLower(), r4.GetLower()), Vector256.Create(r0.GetUpper(), r4.GetUpper()));
        (r1, r5) = (Vector256.Create(r1.GetLower(), r5.GetLower()), Vector256.Create(r1.GetUpper(), r5.GetUpper()));
        (r2, r6) = (Vector256.Create(r2.GetLower(), r6.GetLower()), Vector256.Create(r2.GetUpper(), r6.GetUpper()));
        (r3, r7) = (Vector256.Create(r3.GetLower(), r7.GetLower()), Vector256.Create(r3.GetUpper(), r7.GetUpper()));
    }

    /// <summary>Transposes the 4x4 matrix in each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeLanes(ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3)
    {
        Vector256<int> a = CodecSimd.UnpackLow(r0.AsInt32(), r1.AsInt32()), b = CodecSimd.UnpackHigh(r0.AsInt32(), r1.AsInt32());
        Vector256<int> c = CodecSimd.UnpackLow(r2.AsInt32(), r3.AsInt32()), d = CodecSimd.UnpackHigh(r2.AsInt32(), r3.AsInt32());
        r0 = CodecSimd.UnpackLow64(a, c).AsSingle();
        r1 = CodecSimd.UnpackHigh64(a, c).AsSingle();
        r2 = CodecSimd.UnpackLow64(b, d).AsSingle();
        r3 = CodecSimd.UnpackHigh64(b, d).AsSingle();
    }
}

/// <summary>jfdctflt with the floating-point quantiser of libjpeg-turbo.</summary>
internal static class JpegFloatFdct
{
    /// <summary>Reciprocals of quantisation steps in natural order, including the scale of the transform.</summary>
    internal static Vector256<float>[] BuildTable(ReadOnlySpan<ushort> natural)
    {
        Vector256<float>[] t = new Vector256<float>[8];
        Span<float> row = stackalloc float[8];
        for (int i = 0; i < 64; i++)
        {
            row[i & 7] = (float)(1.0 / (natural[i] * JpegAanIdct.Factors[i >> 3] * JpegAanIdct.Factors[i & 7] * 8.0));
            if ((i & 7) == 7) t[i >> 3] = Vector256.Create<float>(row);
        }
        return t;
    }

    /// <summary>Transforms and quantises one block; <paramref name="rows"/> receives the coefficients in natural order.</summary>
    internal static void Forward(ReadOnlySpan<byte> s, int stride, ReadOnlySpan<Vector256<float>> table, Span<Vector128<short>> rows)
    {
        table = table[..8];
        rows = rows[..8];
        Vector256<float> r0 = Load(s), r1 = Load(s[stride..]), r2 = Load(s[(2 * stride)..]), r3 = Load(s[(3 * stride)..]);
        Vector256<float> r4 = Load(s[(4 * stride)..]), r5 = Load(s[(5 * stride)..]), r6 = Load(s[(6 * stride)..]), r7 = Load(s[(7 * stride)..]);
        JpegAanIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        JpegAanIdct.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        rows[0] = Quantize(r0, table[0]);
        rows[1] = Quantize(r1, table[1]);
        rows[2] = Quantize(r2, table[2]);
        rows[3] = Quantize(r3, table[3]);
        rows[4] = Quantize(r4, table[4]);
        rows[5] = Quantize(r5, table[5]);
        rows[6] = Quantize(r6, table[6]);
        rows[7] = Quantize(r7, table[7]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<byte> s)
    {
        Vector128<ushort> w = Vector128.WidenLower(Vector128.Create(s[..16]));
        return Vector256.ConvertToSingle(Vector256.WidenLower(w.ToVector256()).AsInt32()) - Vector256.Create(128f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Quantize(Vector256<float> v, Vector256<float> reciprocal)
    {
        Vector256<int> i = Vector256.ConvertToInt32(Vector256.Round(v * reciprocal, MidpointRounding.ToEven));
        return Vector128.NarrowWithSaturation(i.GetLower(), i.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        Vector256<float> half = Vector256.Create(0.707106781186547524400844f);
        Vector256<float> tmp0 = r0 + r7, tmp7 = r0 - r7, tmp1 = r1 + r6, tmp6 = r1 - r6;
        Vector256<float> tmp2 = r2 + r5, tmp5 = r2 - r5, tmp3 = r3 + r4, tmp4 = r3 - r4;
        Vector256<float> tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        (r0, r4) = (tmp10 + tmp11, tmp10 - tmp11);
        Vector256<float> z1 = (tmp12 + tmp13) * half;
        (r2, r6) = (tmp13 + z1, tmp13 - z1);
        tmp10 = tmp4 + tmp5;
        tmp11 = tmp5 + tmp6;
        tmp12 = tmp6 + tmp7;
        Vector256<float> z5 = (tmp10 - tmp12) * Vector256.Create(0.382683432365089771728460f);
        Vector256<float> z2 = tmp10 * Vector256.Create(0.541196100146196984399723f) + z5;
        Vector256<float> z4 = tmp12 * Vector256.Create(1.306562964876376527856643f) + z5;
        Vector256<float> z3 = tmp11 * half, z11 = tmp7 + z3, z13 = tmp7 - z3;
        (r5, r3) = (z13 + z2, z13 - z2);
        (r1, r7) = (z11 + z4, z11 - z4);
    }
}
