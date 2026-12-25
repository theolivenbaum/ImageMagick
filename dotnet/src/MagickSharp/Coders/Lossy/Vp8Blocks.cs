using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>Quantiser of one coefficient type; port of VP8Matrix.</summary>
internal sealed class Vp8Quantizer
{
    internal const int Precision = 17;

    private static ReadOnlySpan<byte> Biases => [96, 110, 96, 108, 110, 115];
    private static ReadOnlySpan<byte> Sharpening => [0, 30, 60, 90, 30, 60, 90, 90, 60, 90, 90, 90, 90, 90, 90, 90];

    internal readonly ushort[] Step = new ushort[16], Inverse = new ushort[16], Sharpen = new ushort[16];
    internal readonly int DcThreshold, DcBias, Average;

    // Rows of four coefficients, repeated for four blocks side by side.
    internal readonly Vector256<ushort> Step0, StepN, Inverse0, InverseN, Sharpen0, Sharpen1, Sharpen2, Sharpen3;
    internal readonly Vector256<uint> Bias0, BiasN;

    internal Vp8Quantizer(int dc, int ac, int type)
    {
        Step.AsSpan().Fill((ushort)ac);
        Step[0] = (ushort)dc;
        for (int i = 0; i < 16; i++)
        {
            Inverse[i] = (ushort)((1 << Precision) / Step[i]);
            if (type == 0) Sharpen[i] = (ushort)((Sharpening[i] * Step[i]) >> 11);
            Average += Step[i];
        }
        Average = (Average + 8) >> 4;
        DcBias = Biases[type * 2] << (Precision - 8);
        uint acBias = (uint)Biases[type * 2 + 1] << (Precision - 8);
        DcThreshold = ((1 << Precision) - 1 - DcBias) / Inverse[0];
        (Step0, StepN) = (Row(Step, 0), Row(Step, 4));
        (Inverse0, InverseN) = (Row(Inverse, 0), Row(Inverse, 4));
        (Sharpen0, Sharpen1, Sharpen2, Sharpen3) = (Row(Sharpen, 0), Row(Sharpen, 4), Row(Sharpen, 8), Row(Sharpen, 12));
        BiasN = Vector256.Create(acBias);
        Bias0 = Vector256.Create(Vector128.Create((uint)DcBias, acBias, acBias, acBias));

        static Vector256<ushort> Row(ushort[] v, int at) => Vector256.Create(Vector128.Create(Vector64.Create(v.AsSpan(at, 4)), Vector64.Create(v.AsSpan(at, 4))),
            Vector128.Create(Vector64.Create(v.AsSpan(at, 4)), Vector64.Create(v.AsSpan(at, 4))));
    }
}

/// <summary>Four rows of 16 values: four 4x4 blocks side by side.</summary>
internal struct Vp8Rows
{
    internal Vector256<short> R0, R1, R2, R3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vp8Rows(Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3) => (R0, R1, R2, R3) = (r0, r1, r2, r3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vp8Rows Load(ReadOnlySpan<short> s)
    {
        s = s[..64];
        return new(Vector256.Create(s[..16]), Vector256.Create(s.Slice(16, 16)), Vector256.Create(s.Slice(32, 16)), Vector256.Create(s.Slice(48, 16)));
    }

    /// <summary>Pixels of a work area.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vp8Rows Load(ReadOnlySpan<byte> s, int at)
    {
        s = s.Slice(at, 3 * Vp8Predict.Stride + 16);
        return new(Widen(s[..16]), Widen(s.Slice(Vp8Predict.Stride, 16)), Widen(s.Slice(2 * Vp8Predict.Stride, 16)), Widen(s.Slice(3 * Vp8Predict.Stride, 16)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Widen(ReadOnlySpan<byte> s) => Avx2.IsSupported ? Avx2.ConvertToVector256Int16(Vector128.Create(s))
            : Vector256.WidenLower(Vector128.Create(s).ToVector256()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void Store(Span<short> s)
    {
        s = s[..64];
        R0.CopyTo(s);
        R1.CopyTo(s[16..]);
        R2.CopyTo(s[32..]);
        R3.CopyTo(s[48..]);
    }

    /// <summary>The blocks one after the other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly Vp8Rows ToBlocks()
    {
        Vector256<short> a = CodecSimd.UnpackLow64(R0.AsInt32(), R1.AsInt32()), b = CodecSimd.UnpackHigh64(R0.AsInt32(), R1.AsInt32());
        Vector256<short> c = CodecSimd.UnpackLow64(R2.AsInt32(), R3.AsInt32()), d = CodecSimd.UnpackHigh64(R2.AsInt32(), R3.AsInt32());
        return new(Vector256.Create(a.GetLower(), c.GetLower()), Vector256.Create(b.GetLower(), d.GetLower()),
            Vector256.Create(a.GetUpper(), c.GetUpper()), Vector256.Create(b.GetUpper(), d.GetUpper()));
    }

    /// <summary>Undoes <see cref="ToBlocks"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly Vp8Rows FromBlocks()
    {
        Vector256<int> a = Vector256.Create(R0.GetLower(), R2.GetLower()).AsInt32(), b = Vector256.Create(R1.GetLower(), R3.GetLower()).AsInt32();
        Vector256<int> c = Vector256.Create(R0.GetUpper(), R2.GetUpper()).AsInt32(), d = Vector256.Create(R1.GetUpper(), R3.GetUpper()).AsInt32();
        return new(CodecSimd.UnpackLow64(a, b), CodecSimd.UnpackHigh64(a, b), CodecSimd.UnpackLow64(c, d), CodecSimd.UnpackHigh64(c, d));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly Vp8Rows Transpose()
    {
        Vector256<int> a = CodecSimd.UnpackLow(R0, R1).AsInt32(), b = CodecSimd.UnpackLow(R2, R3).AsInt32();
        Vector256<int> c = CodecSimd.UnpackHigh(R0, R1).AsInt32(), d = CodecSimd.UnpackHigh(R2, R3).AsInt32();
        Vector256<int> e = CodecSimd.UnpackLow(a, b), f = CodecSimd.UnpackHigh(a, b), g = CodecSimd.UnpackLow(c, d), h = CodecSimd.UnpackHigh(c, d);
        return new(CodecSimd.UnpackLow64(e, g), CodecSimd.UnpackHigh64(e, g), CodecSimd.UnpackLow64(f, h), CodecSimd.UnpackHigh64(f, h));
    }
}

/// <summary>Transforms, quantisation and distortion measures of the VP8 encoder on four 4x4 blocks at once; same results as dsp/enc.c.</summary>
internal static class Vp8Blocks
{
    private const int Stride = Vp8Predict.Stride;

    /// <summary>FTransform of the differences.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vp8Rows Forward(in Vp8Rows source, in Vp8Rows prediction)
    {
        Vp8Rows t = new Vp8Rows(source.R0 - prediction.R0, source.R1 - prediction.R1, source.R2 - prediction.R2, source.R3 - prediction.R3).Transpose();
        Vector256<short> a0 = t.R0 + t.R3, a1 = t.R1 + t.R2, a2 = t.R1 - t.R2, a3 = t.R0 - t.R3;
        t = new Vp8Rows((a0 + a1) << 3, Rotate(a2, a3, 2217, 5352, 1812, 9), (a0 - a1) << 3, Rotate(a2, a3, -5352, 2217, 937, 9)).Transpose();
        a0 = t.R0 + t.R3;
        a1 = t.R1 + t.R2;
        a2 = t.R1 - t.R2;
        a3 = t.R0 - t.R3;
        Vector256<short> seven = Vector256.Create((short)7);
        // Adding one where a3 is not zero.
        Vector256<short> r1 = Rotate(a2, a3, 2217, 5352, 12000, 16) + Vector256<short>.One + Vector256.Equals(a3, Vector256<short>.Zero);
        return new((a0 + a1 + seven) >> 4, r1, (a0 - a1 + seven) >> 4, Rotate(a2, a3, -5352, 2217, 51000, 16));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Rotate(Vector256<short> a, Vector256<short> b, short x, short y, int rounding, int shift)
        {
            Vector256<short> k = Vector256.Create((ushort)x | y << 16).AsInt16();
            Vector256<int> r = Vector256.Create(rounding);
            return CodecSimd.PackSigned((CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(a, b), k) + r) >> shift,
                (CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(a, b), k) + r) >> shift);
        }
    }

    /// <summary>
    /// Quantises rows of coefficients. The levels come back block by block in zigzag order, the coefficients become what
    /// the decoder will see.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vp8Rows Quantize(ref Vp8Rows c, Vp8Quantizer q)
    {
        Vp8Rows levels = new(Row(ref c.R0, q.Inverse0, q.Step0, q.Bias0, q.Sharpen0), Row(ref c.R1, q.InverseN, q.StepN, q.BiasN, q.Sharpen1),
            Row(ref c.R2, q.InverseN, q.StepN, q.BiasN, q.Sharpen2), Row(ref c.R3, q.InverseN, q.StepN, q.BiasN, q.Sharpen3));
        levels = levels.ToBlocks();
        return new(Zigzag(levels.R0), Zigzag(levels.R1), Zigzag(levels.R2), Zigzag(levels.R3));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Row(ref Vector256<short> c, Vector256<ushort> inverse, Vector256<ushort> step, Vector256<uint> bias, Vector256<ushort> sharpen)
        {
            Vector256<short> sign = c >> 15;
            Vector256<ushort> v = ((c ^ sign) - sign).AsUInt16() + sharpen;
            Vector256<short> low = (v * inverse).AsInt16(), high = CodecSimd.MultiplyHigh(v, inverse).AsInt16();
            Vector256<int> a = ((CodecSimd.UnpackLow(low, high).AsUInt32() + bias) >>> Vp8Quantizer.Precision).AsInt32();
            Vector256<int> b = ((CodecSimd.UnpackHigh(low, high).AsUInt32() + bias) >>> Vp8Quantizer.Precision).AsInt32();
            Vector256<short> level = Vector256.Min(CodecSimd.PackSigned(a, b), Vector256.Create((short)Vp8Costs.MaxLevel));
            level = (level ^ sign) - sign;
            c = (level.AsUInt16() * step).AsInt16();
            return level;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> Zigzag(Vector256<short> v)
        => Vector256.Shuffle(v, Vector256.Create(0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15));

    /// <summary>Bit mask of the values that are not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Set(Vector256<short> v) => Vector256.Equals(v, Vector256<short>.Zero).ExtractMostSignificantBits() ^ 0xFFFF;

    /// <summary>Adds the inverse transform to the prediction, limited to 0..255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vp8Rows Inverse(in Vp8Rows c, in Vp8Rows prediction)
    {
        Vp8Rows t = Butterfly(c).Transpose();
        t.R0 += Vector256.Create((short)4);
        t = Butterfly(t);
        t = new Vp8Rows(t.R0 >> 3, t.R1 >> 3, t.R2 >> 3, t.R3 >> 3).Transpose();
        Vector256<short> zero = Vector256<short>.Zero, max = Vector256.Create((short)255);
        return new(Vector256.Min(Vector256.Max(t.R0 + prediction.R0, zero), max), Vector256.Min(Vector256.Max(t.R1 + prediction.R1, zero), max),
            Vector256.Min(Vector256.Max(t.R2 + prediction.R2, zero), max), Vector256.Min(Vector256.Max(t.R3 + prediction.R3, zero), max));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vp8Rows Butterfly(in Vp8Rows r)
        {
            Vector256<short> k1 = Vector256.Create((short)20091), k2 = Vector256.Create((short)-30068);
            Vector256<short> a = r.R0 + r.R2, b = r.R0 - r.R2;
            Vector256<short> c = r.R1 - r.R3 + (CodecSimd.MultiplyHigh(r.R1, k2) - CodecSimd.MultiplyHigh(r.R3, k1));
            Vector256<short> d = r.R1 + r.R3 + (CodecSimd.MultiplyHigh(r.R1, k1) + CodecSimd.MultiplyHigh(r.R3, k2));
            return new(a + d, b + c, b - c, a - d);
        }
    }

    /// <summary>Stores pixels in a work area.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WritePixels(in Vp8Rows pixels, Span<byte> work, int at)
    {
        work = work.Slice(at, 3 * Stride + 16);
        CodecSimd.ClampToBytes(pixels.R0).CopyTo(work);
        CodecSimd.ClampToBytes(pixels.R1).CopyTo(work[Stride..]);
        CodecSimd.ClampToBytes(pixels.R2).CopyTo(work[(2 * Stride)..]);
        CodecSimd.ClampToBytes(pixels.R3).CopyTo(work[(3 * Stride)..]);
    }

    /// <summary>Sum of squared differences of each block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> SquaredError(in Vp8Rows a, in Vp8Rows b)
        => PerBlock(Square(a.R0 - b.R0) + Square(a.R1 - b.R1) + Square(a.R2 - b.R2) + Square(a.R3 - b.R3));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Square(Vector256<short> v) => CodecSimd.MultiplyAddPairs(v, v);

    /// <summary>Adds up the pairs that belong to one block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> PerBlock(Vector256<int> v)
    {
        Vector256<long> pairs = v.AsInt64() + (v.AsUInt64() >>> 32).AsInt64();
        return Vector256.Narrow(pairs, pairs).GetLower();
    }

    /// <summary>TTransform: weighted sum of the Hadamard spectrum of each block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> Spectrum(in Vp8Rows pixels)
    {
        // The weights are symmetric, so the order of the two passes does not matter.
        Vp8Rows t = Butterfly(Butterfly(pixels).Transpose());
        return PerBlock(Weigh(t.R0, 38, 32, 20, 9) + Weigh(t.R1, 32, 28, 17, 7) + Weigh(t.R2, 20, 17, 10, 4) + Weigh(t.R3, 9, 7, 4, 2));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vp8Rows Butterfly(in Vp8Rows r)
        {
            Vector256<short> a0 = r.R0 + r.R2, a1 = r.R1 + r.R3, a2 = r.R1 - r.R3, a3 = r.R0 - r.R2;
            return new(a0 + a1, a3 + a2, a3 - a2, a0 - a1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Weigh(Vector256<short> v, int a, int b, int c, int d)
            => CodecSimd.MultiplyAddPairs(Vector256.Abs(v), Vector256.Create((long)a | (long)b << 16 | (long)c << 32 | (long)d << 48).AsInt16());
    }

    /// <summary>FTransformWHT: transform of the 16 DC coefficients.</summary>
    internal static void ForwardDc(ReadOnlySpan<short> dc, Span<short> result)
    {
        Span<int> t = stackalloc int[16];
        dc = dc[..16];
        for (int i = 0; i < 16; i += 4)
        {
            int a0 = dc[i] + dc[i + 2], a1 = dc[i + 1] + dc[i + 3], a2 = dc[i + 1] - dc[i + 3], a3 = dc[i] - dc[i + 2];
            (t[i], t[i + 1], t[i + 2], t[i + 3]) = (a0 + a1, a3 + a2, a3 - a2, a0 - a1);
        }
        for (int i = 0; i < 4; i++)
        {
            int a0 = t[i] + t[8 + i], a1 = t[4 + i] + t[12 + i], a2 = t[4 + i] - t[12 + i], a3 = t[i] - t[8 + i];
            result[i] = (short)(a0 + a1 >> 1);
            result[4 + i] = (short)(a3 + a2 >> 1);
            result[8 + i] = (short)(a3 - a2 >> 1);
            result[12 + i] = (short)(a0 - a1 >> 1);
        }
    }

    /// <summary>TransformWHT, as in the decoder but to consecutive values.</summary>
    internal static void InverseDc(ReadOnlySpan<short> c, Span<short> dc)
    {
        Span<int> t = stackalloc int[16];
        c = c[..16];
        for (int i = 0; i < 4; i++)
        {
            int a0 = c[i] + c[12 + i], a1 = c[4 + i] + c[8 + i], a2 = c[4 + i] - c[8 + i], a3 = c[i] - c[12 + i];
            (t[i], t[8 + i], t[4 + i], t[12 + i]) = (a0 + a1, a0 - a1, a3 + a2, a3 - a2);
        }
        for (int i = 0; i < 16; i += 4)
        {
            int start = t[i] + 3, a0 = start + t[3 + i], a1 = t[1 + i] + t[2 + i], a2 = t[1 + i] - t[2 + i], a3 = start - t[3 + i];
            dc[i] = (short)(a0 + a1 >> 3);
            dc[i + 1] = (short)(a3 + a2 >> 3);
            dc[i + 2] = (short)(a0 - a1 >> 3);
            dc[i + 3] = (short)(a3 - a2 >> 3);
        }
    }

    /// <summary>QuantizeBlock for 16 raster ordered coefficients, which become what the decoder sees; returns the mask of set levels.</summary>
    internal static uint QuantizeOne(Span<short> c, Span<short> levels, Vp8Quantizer q)
    {
        uint set = 0;
        for (int n = 0; n < 16; n++)
        {
            int j = Vp8Tables.Zigzag[n], v = Math.Abs((int)c[j]) + q.Sharpen[j];
            int level = Math.Min((v * q.Inverse[j] + (j == 0 ? q.DcBias : (int)q.BiasN.ToScalar())) >> Vp8Quantizer.Precision, Vp8Costs.MaxLevel);
            if (c[j] < 0) level = -level;
            c[j] = (short)(level * q.Step[j]);
            levels[n] = (short)level;
            if (level != 0) set |= 1u << n;
        }
        return set;
    }

    // ---- Predictions, all modes at once ----

    /// <summary>The four modes of a 16x16 block: DC and TM side by side, then V and H.</summary>
    /// <param name="work">Target.</param>
    /// <param name="left">The corner, then 16 pixels.</param>
    /// <param name="top">16 pixels.</param>
    /// <param name="hasLeft">False at the left border.</param>
    /// <param name="hasTop">False at the top border.</param>
    internal static void PredictLuma16(Span<byte> work, ReadOnlySpan<byte> left, ReadOnlySpan<byte> top, bool hasLeft, bool hasTop)
    {
        Vector128<byte> above = Vector128.Create(hasTop ? top[..16] : Constant127), beside = Vector128.Create(hasLeft ? left.Slice(1, 16) : Constant129);
        int dc = 0x80;
        if (hasTop || hasLeft)
        {
            int a = hasTop ? Sum(above) : 0, b = hasLeft ? Sum(beside) : 0;
            dc = ((hasTop ? hasLeft ? a + b : 2 * a : 2 * b) + 16) >> 5;
        }
        Vector256<short> wide = Vector256.WidenLower(above.ToVector256()).AsInt16() - Vector256.Create((short)left[0]);
        Vector128<byte> flat = Vector128.Create((byte)dc);
        work = work[..(32 * Stride)];
        for (int y = 0; y < 16; y++)
        {
            byte l = beside.GetElement(y);
            Span<byte> row = work.Slice(y * Stride, Stride), other = work.Slice((16 + y) * Stride, Stride);
            flat.CopyTo(row);
            // Without one of the borders TrueMotion copies the other one.
            (hasLeft && hasTop ? CodecSimd.ClampToBytes(wide + Vector256.Create((short)l)) : hasTop ? above : Vector128.Create(l)).CopyTo(row[16..]);
            above.CopyTo(other);
            Vector128.Create(l).CopyTo(other[16..]);
        }
    }

    private static ReadOnlySpan<byte> Constant127 => [127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127, 127];
    private static ReadOnlySpan<byte> Constant129 => [129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129, 129];

    private static int Sum(Vector128<byte> v) => Vector128.Sum(Vector128.WidenLower(v) + Vector128.WidenUpper(v));

    /// <summary>The four modes of the chroma blocks, arranged like those of luma but 8 rows high.</summary>
    /// <param name="work">Target.</param>
    /// <param name="left">Corner and 8 pixels of U, then the same of V.</param>
    /// <param name="top">8 pixels of U and 8 of V.</param>
    /// <param name="hasLeft">False at the left border.</param>
    /// <param name="hasTop">False at the top border.</param>
    internal static void PredictChroma(Span<byte> work, ReadOnlySpan<byte> left, ReadOnlySpan<byte> top, bool hasLeft, bool hasTop)
    {
        Vector128<byte> above = Vector128.Create(hasTop ? top[..16] : Constant127);
        int u = 0, v = 0;
        if (hasTop) for (int i = 0; i < 8; i++) (u, v) = (u + top[i], v + top[8 + i]);
        if (hasLeft) for (int i = 1; i <= 8; i++) (u, v) = (u + left[i], v + left[9 + i]);
        if (hasTop && hasLeft) (u, v) = ((u + 8) >> 4, (v + 8) >> 4);
        else if (hasTop || hasLeft) (u, v) = ((2 * u + 8) >> 4, (2 * v + 8) >> 4);
        else (u, v) = (0x80, 0x80);
        Vector128<byte> flat = Vector128.Create(Vector64.Create((byte)u), Vector64.Create((byte)v));
        Vector256<short> wide = Vector256.WidenLower(above.ToVector256()).AsInt16() - Vector256.Create(Vector128.Create((short)left[0]), Vector128.Create((short)left[9]));
        work = work[..(16 * Stride)];
        for (int y = 0; y < 8; y++)
        {
            Vector128<byte> beside = hasLeft ? Vector128.Create(Vector64.Create(left[1 + y]), Vector64.Create(left[10 + y])) : Vector128.Create((byte)129);
            Span<byte> row = work.Slice(y * Stride, Stride), other = work.Slice((8 + y) * Stride, Stride);
            flat.CopyTo(row);
            (hasLeft && hasTop ? CodecSimd.ClampToBytes(wide + Vector256.WidenLower(beside.ToVector256()).AsInt16()) : hasTop ? above : beside).CopyTo(row[16..]);
            above.CopyTo(other);
            beside.CopyTo(other[16..]);
        }
    }

    /// <summary>
    /// The ten modes of a 4x4 block side by side: DC, TM, V, H, RD, VR, LD, VL in the first four rows, HD and HU in the next ones.
    /// </summary>
    /// <param name="work">Target.</param>
    /// <param name="edge">Pixels from the lower left over the corner to the upper right: L K J I X A B C D E F G H; 16 readable.</param>
    internal static void PredictLuma4(Span<byte> work, ReadOnlySpan<byte> edge)
    {
        work = work[..(8 * Stride)];
        edge = edge[..16];
        byte l = edge[0];
        // The last pixel is repeated.
        Vector128<byte> e = Vector128.Create(edge).WithElement(13, edge[12]);
        Vector128<byte> next = Vector128.Shuffle(e, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 13, 13, 13));
        Vector128<byte> after = Vector128.Shuffle(e, Vector128.Create((byte)2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 13, 13, 13, 13));
        // avg2[i] is the average of pixels i and i + 1, avg3[i] the weighted one of i, i + 1 and i + 2.
        Vector128<byte> half = Vector128.Create((byte)0x7F);
        Vector128<byte> avg2 = (e | next) - (((e ^ next) >>> 1) & half);
        Vector128<byte> outer = (e & after) + (((e ^ after) >>> 1) & half);
        Vector128<byte> avg3 = (outer | next) - (((outer ^ next) >>> 1) & half);
        avg3 = avg3.WithElement(14, (byte)((edge[1] + 3 * l + 2) >> 2)).WithElement(15, l);

        int sum = 4;
        for (int i = 0; i < 4; i++) sum += edge[i] + edge[5 + i];
        Vector128<byte> dc = Vector128.Create((byte)(sum >> 3));
        Vector128<short> wide = Vector128.WidenLower(Vector128.Shuffle(e, Vector128.Create((byte)5, 6, 7, 8, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0))).AsInt16() - Vector128.Create((short)edge[4]);
        Vector128<short> left = Vector128.WidenLower(Vector128.Shuffle(e, Vector128.Create((byte)3, 3, 3, 3, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0))).AsInt16();
        Vector128<short> left2 = Vector128.WidenLower(Vector128.Shuffle(e, Vector128.Create((byte)1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))).AsInt16();
        Vector128<byte> tm = Vp8Predict.Pack(wide + left, wide + left2);
        Vector128<byte> v = Vector128.Shuffle(avg3, Vector128.Create((byte)4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7));
        Vector128<byte> h = Vector128.Shuffle(avg3, Vector128.Create((byte)2, 2, 2, 2, 1, 1, 1, 1, 0, 0, 0, 0, 14, 14, 14, 14));
        Vector128<byte> rd = Vector128.Shuffle(avg3, Vector128.Create((byte)3, 4, 5, 6, 2, 3, 4, 5, 1, 2, 3, 4, 0, 1, 2, 3));
        const byte No = 255;
        Vector128<byte> vr = Vector128.Shuffle(avg2, Vector128.Create((byte)4, 5, 6, 7, No, No, No, No, No, 4, 5, 6, No, No, No, No))
            | Vector128.Shuffle(avg3, Vector128.Create(No, No, No, No, 3, 4, 5, 6, 2, No, No, No, 1, 3, 4, 5));
        Vector128<byte> ld = Vector128.Shuffle(avg3, Vector128.Create((byte)5, 6, 7, 8, 6, 7, 8, 9, 7, 8, 9, 10, 8, 9, 10, 11));
        Vector128<byte> vl = Vector128.Shuffle(avg2, Vector128.Create((byte)5, 6, 7, 8, No, No, No, No, 6, 7, 8, No, No, No, No, No))
            | Vector128.Shuffle(avg3, Vector128.Create(No, No, No, No, 5, 6, 7, 8, No, No, No, 9, 6, 7, 8, 10));
        Vector128<byte> hd = Vector128.Shuffle(avg2, Vector128.Create((byte)3, No, No, No, 2, No, 3, No, 1, No, 2, No, 0, No, 1, No))
            | Vector128.Shuffle(avg3, Vector128.Create(No, 3, 4, 5, No, 2, No, 3, No, 1, No, 2, No, 0, No, 1));
        Vector128<byte> hu = Vector128.Shuffle(avg2, Vector128.Create((byte)2, No, 1, No, 1, No, 0, No, 0, No, No, No, No, No, No, No))
            | Vector128.Shuffle(avg3, Vector128.Create(No, 1, No, 0, No, 0, No, 14, No, 14, 15, 15, 15, 15, 15, 15));

        Tile(dc, tm, v, h, work);
        Tile(rd, vr, ld, vl, work[16..]);
        Tile(hd, hu, hd, hu, work[(4 * Stride)..]);

        // Four blocks of four rows each become four rows of 16 pixels.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Tile(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c, Vector128<byte> d, Span<byte> work)
        {
            work = work[..(3 * Stride + 16)];
            Vector128<int> ab = Vp8Predict.ZipLow(a.AsInt32(), b.AsInt32()), ab2 = Vp8Predict.ZipHigh(a.AsInt32(), b.AsInt32());
            Vector128<int> cd = Vp8Predict.ZipLow(c.AsInt32(), d.AsInt32()), cd2 = Vp8Predict.ZipHigh(c.AsInt32(), d.AsInt32());
            Vector128.Create(ab.GetLower(), cd.GetLower()).AsByte().CopyTo(work);
            Vector128.Create(ab.GetUpper(), cd.GetUpper()).AsByte().CopyTo(work[Stride..]);
            Vector128.Create(ab2.GetLower(), cd2.GetLower()).AsByte().CopyTo(work[(2 * Stride)..]);
            Vector128.Create(ab2.GetUpper(), cd2.GetUpper()).AsByte().CopyTo(work[(3 * Stride)..]);
        }
    }
}
