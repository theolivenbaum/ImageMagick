// Inverse transforms of AV1, after dav1d's itx_1d.c and itx_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Av1;

/// <summary>Arithmetic of a transform on vectors of one width and element size.</summary>
internal interface IAv1Arithmetic<TSelf, T, V> where TSelf : struct, IAv1Arithmetic<TSelf, T, V> where T : struct where V : struct
{
    static abstract int Lanes { get; }
    static abstract V Load(ReadOnlySpan<T> s);
    /// <summary>Sum and difference, limited to the range of the pass.</summary>
    static abstract V Add(V a, V b);
    static abstract V Subtract(V a, V b);
    static abstract V Negate(V a);
    /// <summary>(a * c + b * d + 2048) >> 12.</summary>
    static abstract V Rotate(V a, int c, V b, int d);
    static abstract V Rotate(V a, int ca, V b, int cb, V c, int cc, V d, int cd);
    /// <summary>(a * c + 2048) >> 12.</summary>
    static abstract V Scale(V a, int c);
    /// <summary>Divides by a power of two with rounding and limits to the range.</summary>
    static abstract V Shift(V a, int shift);
    static abstract void Transpose(Span<V> s);
    /// <summary>Adds the residual, still times 16, to pixels: 4 of them or a whole vector.</summary>
    static abstract void AddTo(Span<ushort> d, V residual, int max, bool four);
}

/// <summary>Range of the values of a pass in bits.</summary>
internal interface IAv1Range
{
    static abstract int Bits { get; }
}

internal readonly struct Av1Range16 : IAv1Range { public static int Bits => 16; }
internal readonly struct Av1Range18 : IAv1Range { public static int Bits => 18; }
internal readonly struct Av1Range20 : IAv1Range { public static int Bits => 20; }

/// <summary>8 lanes of 16 bits; sums saturate, which is the range of 8-bit pictures.</summary>
internal readonly struct Av1Short8 : IAv1Arithmetic<Av1Short8, short, Vector128<short>>
{
    public static int Lanes => 8;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Load(ReadOnlySpan<short> s) => Vector128.Create(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => Vector128.AddSaturate(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Subtract(Vector128<short> a, Vector128<short> b) => Vector128.SubtractSaturate(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Negate(Vector128<short> a) => Vector128.SubtractSaturate(Vector128<short>.Zero, a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Rotate(Vector128<short> a, int c, Vector128<short> b, int d)
    {
        Vector128<short> k = Vector128.Create(d << 16 | (c & 0xFFFF)).AsInt16();
        Vector128<int> round = Vector128.Create(2048);
        Vector128<int> l = (Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipLow(a, b), k) + round) >> 12;
        Vector128<int> h = (Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipHigh(a, b), k) + round) >> 12;
        return Vector128.NarrowWithSaturation(l, h);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Rotate(Vector128<short> a, int ca, Vector128<short> b, int cb, Vector128<short> c, int cc,
        Vector128<short> d, int cd)
    {
        Vector128<short> k = Vector128.Create(cb << 16 | (ca & 0xFFFF)).AsInt16(), m = Vector128.Create(cd << 16 | (cc & 0xFFFF)).AsInt16();
        Vector128<int> round = Vector128.Create(2048);
        Vector128<int> l = Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipLow(a, b), k) + Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipLow(c, d), m);
        Vector128<int> h = Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipHigh(a, b), k) + Av1Vectors.MultiplyAddPairs(Av1Vectors.ZipHigh(c, d), m);
        return Vector128.NarrowWithSaturation((l + round) >> 12, (h + round) >> 12);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Scale(Vector128<short> a, int c) => Av1Vectors.MultiplyRound(a, Vector128.Create((short)(c * 8)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Shift(Vector128<short> a, int shift)
        => shift == 0 ? a : Av1Vectors.MultiplyRound(a, Vector128.Create((short)(1 << (15 - shift))));
    public static void Transpose(Span<Vector128<short>> s) => Av1Vectors.Transpose8(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTo(Span<ushort> d, Vector128<short> residual, int max, bool four)
    {
        residual = Av1Vectors.MultiplyRound(residual, Vector128.Create((short)2048));
        Vector128<short> v = four ? Vector64.Create<ushort>(d).ToVector128().AsInt16() : Vector128.Create<ushort>(d).AsInt16();
        v = Vector128.Min(Vector128.Max(v + residual, Vector128<short>.Zero), Vector128.Create((short)max));
        if (four) v.AsUInt16().GetLower().CopyTo(d);
        else v.AsUInt16().CopyTo(d);
    }
}

/// <summary>16 lanes of 16 bits.</summary>
internal readonly struct Av1Short16 : IAv1Arithmetic<Av1Short16, short, Vector256<short>>
{
    public static int Lanes => 16;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Load(ReadOnlySpan<short> s) => Vector256.Create(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Add(Vector256<short> a, Vector256<short> b) => Vector256.AddSaturate(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Subtract(Vector256<short> a, Vector256<short> b) => Vector256.SubtractSaturate(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Negate(Vector256<short> a) => Vector256.SubtractSaturate(Vector256<short>.Zero, a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Rotate(Vector256<short> a, int c, Vector256<short> b, int d)
    {
        Vector256<short> k = Vector256.Create(d << 16 | (c & 0xFFFF)).AsInt16();
        Vector256<int> round = Vector256.Create(2048);
        Vector256<int> l = (CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(a, b), k) + round) >> 12;
        Vector256<int> h = (CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(a, b), k) + round) >> 12;
        return CodecSimd.PackSigned(l, h);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Rotate(Vector256<short> a, int ca, Vector256<short> b, int cb, Vector256<short> c, int cc,
        Vector256<short> d, int cd)
    {
        Vector256<short> k = Vector256.Create(cb << 16 | (ca & 0xFFFF)).AsInt16(), m = Vector256.Create(cd << 16 | (cc & 0xFFFF)).AsInt16();
        Vector256<int> round = Vector256.Create(2048);
        Vector256<int> l = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(a, b), k) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(c, d), m);
        Vector256<int> h = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(a, b), k) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(c, d), m);
        return CodecSimd.PackSigned((l + round) >> 12, (h + round) >> 12);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Scale(Vector256<short> a, int c) => Av1Vectors.MultiplyRound(a, Vector256.Create((short)(c * 8)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Shift(Vector256<short> a, int shift)
        => shift == 0 ? a : Av1Vectors.MultiplyRound(a, Vector256.Create((short)(1 << (15 - shift))));
    public static void Transpose(Span<Vector256<short>> s) => Av1Vectors.Transpose16(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTo(Span<ushort> d, Vector256<short> residual, int max, bool four)
    {
        Vector256<short> v = Vector256.Create<ushort>(d).AsInt16() + Av1Vectors.MultiplyRound(residual, Vector256.Create((short)2048));
        Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)max)).AsUInt16().CopyTo(d);
    }
}

/// <summary>8 lanes of 32 bits, limited to a range.</summary>
internal readonly struct Av1Int8<TRange> : IAv1Arithmetic<Av1Int8<TRange>, int, Vector256<int>> where TRange : struct, IAv1Range
{
    public static int Lanes => 8;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Clip(Vector256<int> a)
        => Vector256.Min(Vector256.Max(a, Vector256.Create(-(1 << (TRange.Bits - 1)))), Vector256.Create((1 << (TRange.Bits - 1)) - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Load(ReadOnlySpan<int> s) => Vector256.Create(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Add(Vector256<int> a, Vector256<int> b) => Clip(a + b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Subtract(Vector256<int> a, Vector256<int> b) => Clip(a - b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Negate(Vector256<int> a) => -a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Rotate(Vector256<int> a, int c, Vector256<int> b, int d)
        => (a * Vector256.Create(c) + b * Vector256.Create(d) + Vector256.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Rotate(Vector256<int> a, int ca, Vector256<int> b, int cb, Vector256<int> c, int cc,
        Vector256<int> d, int cd)
        => (a * Vector256.Create(ca) + b * Vector256.Create(cb) + c * Vector256.Create(cc) + d * Vector256.Create(cd)
            + Vector256.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Scale(Vector256<int> a, int c) => (a * Vector256.Create(c) + Vector256.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Shift(Vector256<int> a, int shift) => Clip((a + Vector256.Create((1 << shift) >> 1)) >> shift);
    public static void Transpose(Span<Vector256<int>> s) => Av1Vectors.Transpose8(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTo(Span<ushort> d, Vector256<int> residual, int max, bool four)
    {
        residual = (residual + Vector256.Create(8)) >> 4;
        Vector128<short> r = Vector128.NarrowWithSaturation(residual.GetLower(), residual.GetUpper());
        Vector128<short> v = four ? Vector64.Create<ushort>(d).ToVector128().AsInt16() : Vector128.Create<ushort>(d).AsInt16();
        v = Vector128.Min(Vector128.Max(Vector128.AddSaturate(v, r), Vector128<short>.Zero), Vector128.Create((short)max));
        if (four) v.AsUInt16().GetLower().CopyTo(d);
        else v.AsUInt16().CopyTo(d);
    }
}

/// <summary>16 lanes of 32 bits, limited to a range; needs AVX-512.</summary>
internal readonly struct Av1Int16<TRange> : IAv1Arithmetic<Av1Int16<TRange>, int, Vector512<int>> where TRange : struct, IAv1Range
{
    public static int Lanes => 16;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> Clip(Vector512<int> a)
        => Vector512.Min(Vector512.Max(a, Vector512.Create(-(1 << (TRange.Bits - 1)))), Vector512.Create((1 << (TRange.Bits - 1)) - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Load(ReadOnlySpan<int> s) => Vector512.Create(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Add(Vector512<int> a, Vector512<int> b) => Clip(a + b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Subtract(Vector512<int> a, Vector512<int> b) => Clip(a - b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Negate(Vector512<int> a) => -a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Rotate(Vector512<int> a, int c, Vector512<int> b, int d)
        => (a * Vector512.Create(c) + b * Vector512.Create(d) + Vector512.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Rotate(Vector512<int> a, int ca, Vector512<int> b, int cb, Vector512<int> c, int cc,
        Vector512<int> d, int cd)
        => (a * Vector512.Create(ca) + b * Vector512.Create(cb) + c * Vector512.Create(cc) + d * Vector512.Create(cd)
            + Vector512.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Scale(Vector512<int> a, int c) => (a * Vector512.Create(c) + Vector512.Create(2048)) >> 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Shift(Vector512<int> a, int shift) => Clip((a + Vector512.Create((1 << shift) >> 1)) >> shift);
    public static void Transpose(Span<Vector512<int>> s) => Av1Vectors.Transpose16(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTo(Span<ushort> d, Vector512<int> residual, int max, bool four)
    {
        residual = (residual + Vector512.Create(8)) >> 4;
        Vector256<short> r = Avx512F.ConvertToVector256Int16WithSaturation(residual);
        Vector256<short> v = Vector256.AddSaturate(Vector256.Create<ushort>(d).AsInt16(), r);
        Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)max)).AsUInt16().CopyTo(d);
    }
}

/// <summary>The one-dimensional transforms, on as many lines at once as a vector has lanes.</summary>
internal static class Av1LineTransform<T, V, O> where T : struct where V : struct where O : struct, IAv1Arithmetic<O, T, V>
{
    private interface IPart
    {
        /// <summary>Whether only the lower half of the inputs can differ from zero.</summary>
        static abstract bool Half { get; }
    }

    private readonly struct Whole : IPart { public static bool Half => false; }
    private readonly struct Lower : IPart { public static bool Half => true; }

    /// <summary>
    /// Transforms <paramref name="s"/> in place; a DCT takes its inputs in the order of <see cref="Av1Transform.DctOrder"/>.
    /// A flipped ADST leaves its outputs in reverse order.
    /// </summary>
    internal static void Run(Span<V> s, int n, int kind, bool half)
    {
        if (kind == 0)
        {
            if (half) Dct<Lower>(s, n);
            else Dct<Whole>(s, n);
        }
        else if (kind == 3) Identity(s, n);
        else if (n == 4) Adst4(s);
        else if (n == 8) Adst8(s);
        else Adst16(s);
    }

    private static void Dct<TPart>(Span<V> s, int n) where TPart : struct, IPart
    {
        Dct4<TPart>(s);
        if (n == 4) return;
        Odd8<TPart>(s);
        if (n == 8) return;
        Odd16<TPart>(s);
        if (n == 16) return;
        Odd32<TPart>(s);
        if (n == 64) Odd64(s);
    }

    /// <summary>a * c - b * s and a * s + b * c, where b is an input of the upper half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (V, V) LowHigh<TPart>(V a, V b, int c, int s) where TPart : struct, IPart
        => TPart.Half ? (O.Scale(a, c), O.Scale(a, s)) : (O.Rotate(a, c, b, -s), O.Rotate(a, s, b, c));

    /// <summary>The same where a is an input of the upper half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (V, V) HighLow<TPart>(V a, V b, int c, int s) where TPart : struct, IPart
        => TPart.Half ? (O.Scale(b, -s), O.Scale(b, c)) : (O.Rotate(a, c, b, -s), O.Rotate(a, s, b, c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(Span<V> s, int i, int k, V b)
    {
        V a = s[i];
        s[i] = O.Add(a, b);
        s[k] = O.Subtract(a, b);
    }

    private static void Dct4<TPart>(Span<V> s) where TPart : struct, IPart
    {
        s = s[..4];
        V t0, t1;
        if (TPart.Half) t0 = t1 = O.Scale(s[0], 2896);
        else (t0, t1) = (O.Rotate(s[0], 2896, s[1], 2896), O.Rotate(s[0], 2896, s[1], -2896));
        (V t2, V t3) = LowHigh<TPart>(s[2], s[3], 1567, 3784);
        s[0] = O.Add(t0, t3);
        s[1] = O.Add(t1, t2);
        s[2] = O.Subtract(t1, t2);
        s[3] = O.Subtract(t0, t3);
    }

    /// <summary>Odd inputs of the 8-point DCT and the last butterflies.</summary>
    private static void Odd8<TPart>(Span<V> s) where TPart : struct, IPart
    {
        s = s[..8];
        (V t4a, V t7a) = LowHigh<TPart>(s[4], s[7], 799, 4017);
        (V t5a, V t6a) = HighLow<TPart>(s[6], s[5], 3406, 2276);
        V t4b = O.Add(t4a, t5a), t5b = O.Subtract(t4a, t5a);
        V t7b = O.Add(t7a, t6a), t6b = O.Subtract(t7a, t6a);
        V t5c = O.Rotate(t6b, 2896, t5b, -2896), t6c = O.Rotate(t6b, 2896, t5b, 2896);
        Butterfly(s, 0, 7, t7b);
        Butterfly(s, 1, 6, t6c);
        Butterfly(s, 2, 5, t5c);
        Butterfly(s, 3, 4, t4b);
    }

    /// <summary>The same for 16 points.</summary>
    private static void Odd16<TPart>(Span<V> s) where TPart : struct, IPart
    {
        s = s[..16];
        (V t8a, V t15a) = LowHigh<TPart>(s[8], s[15], 401, 4076);
        (V t9a, V t14a) = HighLow<TPart>(s[12], s[11], 3166, 2598);
        (V t10a, V t13a) = LowHigh<TPart>(s[10], s[13], 1931, 3612);
        (V t11a, V t12a) = HighLow<TPart>(s[14], s[9], 3920, 1189);
        V t8b = O.Add(t8a, t9a), t9b = O.Subtract(t8a, t9a);
        V t11b = O.Add(t11a, t10a), t10b = O.Subtract(t11a, t10a);
        V t12b = O.Add(t12a, t13a), t13b = O.Subtract(t12a, t13a);
        V t15b = O.Add(t15a, t14a), t14b = O.Subtract(t15a, t14a);
        V t9c = O.Rotate(t14b, 1567, t9b, -3784), t14c = O.Rotate(t14b, 3784, t9b, 1567);
        V t10c = O.Rotate(t13b, -3784, t10b, -1567), t13c = O.Rotate(t13b, 1567, t10b, -3784);
        V t8c = O.Add(t8b, t11b), t11c = O.Subtract(t8b, t11b);
        V t9d = O.Add(t9c, t10c), t10d = O.Subtract(t9c, t10c);
        V t15c = O.Add(t15b, t12b), t12c = O.Subtract(t15b, t12b);
        V t14d = O.Add(t14c, t13c), t13d = O.Subtract(t14c, t13c);
        V t10e = O.Rotate(t13d, 2896, t10d, -2896), t13e = O.Rotate(t13d, 2896, t10d, 2896);
        V t11d = O.Rotate(t12c, 2896, t11c, -2896), t12d = O.Rotate(t12c, 2896, t11c, 2896);
        Butterfly(s, 0, 15, t15c);
        Butterfly(s, 1, 14, t14d);
        Butterfly(s, 2, 13, t13e);
        Butterfly(s, 3, 12, t12d);
        Butterfly(s, 4, 11, t11d);
        Butterfly(s, 5, 10, t10e);
        Butterfly(s, 6, 9, t9d);
        Butterfly(s, 7, 8, t8c);
    }

    /// <summary>The same for 32 points.</summary>
    private static void Odd32<TPart>(Span<V> s) where TPart : struct, IPart
    {
        s = s[..32];
        (V t16a, V t31a) = LowHigh<TPart>(s[16], s[31], 201, 4091);
        (V t17a, V t30a) = HighLow<TPart>(s[24], s[23], 3035, 2751);
        (V t18a, V t29a) = LowHigh<TPart>(s[20], s[27], 1751, 3703);
        (V t19a, V t28a) = HighLow<TPart>(s[28], s[19], 3857, 1380);
        (V t20a, V t27a) = LowHigh<TPart>(s[18], s[29], 995, 3973);
        (V t21a, V t26a) = HighLow<TPart>(s[26], s[21], 3513, 2106);
        (V t22a, V t25a) = LowHigh<TPart>(s[22], s[25], 2440, 3290);
        (V t23a, V t24a) = HighLow<TPart>(s[30], s[17], 4052, 601);
        V t16b = O.Add(t16a, t17a), t17b = O.Subtract(t16a, t17a);
        V t19b = O.Add(t19a, t18a), t18b = O.Subtract(t19a, t18a);
        V t20b = O.Add(t20a, t21a), t21b = O.Subtract(t20a, t21a);
        V t23b = O.Add(t23a, t22a), t22b = O.Subtract(t23a, t22a);
        V t24b = O.Add(t24a, t25a), t25b = O.Subtract(t24a, t25a);
        V t27b = O.Add(t27a, t26a), t26b = O.Subtract(t27a, t26a);
        V t28b = O.Add(t28a, t29a), t29b = O.Subtract(t28a, t29a);
        V t31b = O.Add(t31a, t30a), t30b = O.Subtract(t31a, t30a);
        V t17c = O.Rotate(t30b, 799, t17b, -4017), t30c = O.Rotate(t30b, 4017, t17b, 799);
        V t18c = O.Rotate(t29b, -4017, t18b, -799), t29c = O.Rotate(t29b, 799, t18b, -4017);
        V t21c = O.Rotate(t26b, 3406, t21b, -2276), t26c = O.Rotate(t26b, 2276, t21b, 3406);
        V t22c = O.Rotate(t25b, -2276, t22b, -3406), t25c = O.Rotate(t25b, 3406, t22b, -2276);
        s[16] = t16b;
        s[17] = t17c;
        s[18] = t18c;
        s[19] = t19b;
        s[20] = t20b;
        s[21] = t21c;
        s[22] = t22c;
        s[23] = t23b;
        s[24] = t24b;
        s[25] = t25c;
        s[26] = t26c;
        s[27] = t27b;
        s[28] = t28b;
        s[29] = t29c;
        s[30] = t30c;
        s[31] = t31b;
        Odd322(s);
    }

    /// <summary>Continues Odd32.</summary>
    private static void Odd322(Span<V> s)
    {
        s = s[..32];
        V t16a = s[16], t17a = s[17], t18a = s[18], t19a = s[19];
        V t20a = s[20], t21a = s[21], t22a = s[22], t23a = s[23];
        V t24a = s[24], t25a = s[25], t26a = s[26], t27a = s[27];
        V t28a = s[28], t29a = s[29], t30a = s[30], t31a = s[31];
        V t16b = O.Add(t16a, t19a), t19b = O.Subtract(t16a, t19a);
        V t17b = O.Add(t17a, t18a), t18b = O.Subtract(t17a, t18a);
        V t23b = O.Add(t23a, t20a), t20b = O.Subtract(t23a, t20a);
        V t22b = O.Add(t22a, t21a), t21b = O.Subtract(t22a, t21a);
        V t24b = O.Add(t24a, t27a), t27b = O.Subtract(t24a, t27a);
        V t25b = O.Add(t25a, t26a), t26b = O.Subtract(t25a, t26a);
        V t31b = O.Add(t31a, t28a), t28b = O.Subtract(t31a, t28a);
        V t30b = O.Add(t30a, t29a), t29b = O.Subtract(t30a, t29a);
        V t18c = O.Rotate(t29b, 1567, t18b, -3784), t29c = O.Rotate(t29b, 3784, t18b, 1567);
        V t19c = O.Rotate(t28b, 1567, t19b, -3784), t28c = O.Rotate(t28b, 3784, t19b, 1567);
        V t20c = O.Rotate(t27b, -3784, t20b, -1567), t27c = O.Rotate(t27b, 1567, t20b, -3784);
        V t21c = O.Rotate(t26b, -3784, t21b, -1567), t26c = O.Rotate(t26b, 1567, t21b, -3784);
        V t16c = O.Add(t16b, t23b), t23c = O.Subtract(t16b, t23b);
        V t17c = O.Add(t17b, t22b), t22c = O.Subtract(t17b, t22b);
        V t18d = O.Add(t18c, t21c), t21d = O.Subtract(t18c, t21c);
        V t19d = O.Add(t19c, t20c), t20d = O.Subtract(t19c, t20c);
        V t31c = O.Add(t31b, t24b), t24c = O.Subtract(t31b, t24b);
        V t30c = O.Add(t30b, t25b), t25c = O.Subtract(t30b, t25b);
        V t29d = O.Add(t29c, t26c), t26d = O.Subtract(t29c, t26c);
        V t28d = O.Add(t28c, t27c), t27d = O.Subtract(t28c, t27c);
        V t20e = O.Rotate(t27d, 2896, t20d, -2896), t27e = O.Rotate(t27d, 2896, t20d, 2896);
        V t21e = O.Rotate(t26d, 2896, t21d, -2896), t26e = O.Rotate(t26d, 2896, t21d, 2896);
        V t22d = O.Rotate(t25c, 2896, t22c, -2896), t25d = O.Rotate(t25c, 2896, t22c, 2896);
        V t23d = O.Rotate(t24c, 2896, t23c, -2896), t24d = O.Rotate(t24c, 2896, t23c, 2896);
        Butterfly(s, 0, 31, t31c);
        Butterfly(s, 1, 30, t30c);
        Butterfly(s, 2, 29, t29d);
        Butterfly(s, 3, 28, t28d);
        Butterfly(s, 4, 27, t27e);
        Butterfly(s, 5, 26, t26e);
        Butterfly(s, 6, 25, t25d);
        Butterfly(s, 7, 24, t24d);
        Butterfly(s, 8, 23, t23d);
        Butterfly(s, 9, 22, t22d);
        Butterfly(s, 10, 21, t21e);
        Butterfly(s, 11, 20, t20e);
        Butterfly(s, 12, 19, t19d);
        Butterfly(s, 13, 18, t18d);
        Butterfly(s, 14, 17, t17c);
        Butterfly(s, 15, 16, t16c);
    }

    /// <summary>The same for 64 points; the inputs from 32 on are always zero.</summary>
    private static void Odd64(Span<V> s)
    {
        s = s[..64];
        V t32a = O.Scale(s[32], 101), t63a = O.Scale(s[32], 4095);
        V t33a = O.Scale(s[47], -2824), t62a = O.Scale(s[47], 2967);
        V t34a = O.Scale(s[40], 1660), t61a = O.Scale(s[40], 3745);
        V t35a = O.Scale(s[39], -1474), t60a = O.Scale(s[39], 3822);
        V t36a = O.Scale(s[36], 897), t59a = O.Scale(s[36], 3996);
        V t37a = O.Scale(s[43], -2191), t58a = O.Scale(s[43], 3461);
        V t38a = O.Scale(s[44], 2359), t57a = O.Scale(s[44], 3349);
        V t39a = O.Scale(s[35], -700), t56a = O.Scale(s[35], 4036);
        V t40a = O.Scale(s[34], 501), t55a = O.Scale(s[34], 4065);
        V t41a = O.Scale(s[45], -2520), t54a = O.Scale(s[45], 3229);
        V t42a = O.Scale(s[42], 2019), t53a = O.Scale(s[42], 3564);
        V t43a = O.Scale(s[37], -1092), t52a = O.Scale(s[37], 3948);
        V t44a = O.Scale(s[38], 1285), t51a = O.Scale(s[38], 3889);
        V t45a = O.Scale(s[41], -1842), t50a = O.Scale(s[41], 3659);
        V t46a = O.Scale(s[46], 2675), t49a = O.Scale(s[46], 3102);
        V t47a = O.Scale(s[33], -301), t48a = O.Scale(s[33], 4085);
        V t32b = O.Add(t32a, t33a), t33b = O.Subtract(t32a, t33a);
        V t35b = O.Add(t35a, t34a), t34b = O.Subtract(t35a, t34a);
        V t36b = O.Add(t36a, t37a), t37b = O.Subtract(t36a, t37a);
        V t39b = O.Add(t39a, t38a), t38b = O.Subtract(t39a, t38a);
        V t40b = O.Add(t40a, t41a), t41b = O.Subtract(t40a, t41a);
        V t43b = O.Add(t43a, t42a), t42b = O.Subtract(t43a, t42a);
        V t44b = O.Add(t44a, t45a), t45b = O.Subtract(t44a, t45a);
        V t47b = O.Add(t47a, t46a), t46b = O.Subtract(t47a, t46a);
        V t48b = O.Add(t48a, t49a), t49b = O.Subtract(t48a, t49a);
        V t51b = O.Add(t51a, t50a), t50b = O.Subtract(t51a, t50a);
        V t52b = O.Add(t52a, t53a), t53b = O.Subtract(t52a, t53a);
        V t55b = O.Add(t55a, t54a), t54b = O.Subtract(t55a, t54a);
        V t56b = O.Add(t56a, t57a), t57b = O.Subtract(t56a, t57a);
        V t59b = O.Add(t59a, t58a), t58b = O.Subtract(t59a, t58a);
        V t60b = O.Add(t60a, t61a), t61b = O.Subtract(t60a, t61a);
        V t63b = O.Add(t63a, t62a), t62b = O.Subtract(t63a, t62a);
        s[32] = t32b;
        s[33] = t33b;
        s[34] = t34b;
        s[35] = t35b;
        s[36] = t36b;
        s[37] = t37b;
        s[38] = t38b;
        s[39] = t39b;
        s[40] = t40b;
        s[41] = t41b;
        s[42] = t42b;
        s[43] = t43b;
        s[44] = t44b;
        s[45] = t45b;
        s[46] = t46b;
        s[47] = t47b;
        s[48] = t48b;
        s[49] = t49b;
        s[50] = t50b;
        s[51] = t51b;
        s[52] = t52b;
        s[53] = t53b;
        s[54] = t54b;
        s[55] = t55b;
        s[56] = t56b;
        s[57] = t57b;
        s[58] = t58b;
        s[59] = t59b;
        s[60] = t60b;
        s[61] = t61b;
        s[62] = t62b;
        s[63] = t63b;
        Odd642(s);
    }

    /// <summary>Continues Odd64.</summary>
    private static void Odd642(Span<V> s)
    {
        s = s[..64];
        V t32a = s[32], t33a = s[33], t34a = s[34], t35a = s[35];
        V t36a = s[36], t37a = s[37], t38a = s[38], t39a = s[39];
        V t40a = s[40], t41a = s[41], t42a = s[42], t43a = s[43];
        V t44a = s[44], t45a = s[45], t46a = s[46], t47a = s[47];
        V t48a = s[48], t49a = s[49], t50a = s[50], t51a = s[51];
        V t52a = s[52], t53a = s[53], t54a = s[54], t55a = s[55];
        V t56a = s[56], t57a = s[57], t58a = s[58], t59a = s[59];
        V t60a = s[60], t61a = s[61], t62a = s[62], t63a = s[63];
        V t33b = O.Rotate(t62a, 401, t33a, -4076), t62b = O.Rotate(t62a, 4076, t33a, 401);
        V t34b = O.Rotate(t61a, -4076, t34a, -401), t61b = O.Rotate(t61a, 401, t34a, -4076);
        V t37b = O.Rotate(t58a, 3166, t37a, -2598), t58b = O.Rotate(t58a, 2598, t37a, 3166);
        V t38b = O.Rotate(t57a, -2598, t38a, -3166), t57b = O.Rotate(t57a, 3166, t38a, -2598);
        V t41b = O.Rotate(t54a, 1931, t41a, -3612), t54b = O.Rotate(t54a, 3612, t41a, 1931);
        V t42b = O.Rotate(t53a, -3612, t42a, -1931), t53b = O.Rotate(t53a, 1931, t42a, -3612);
        V t45b = O.Rotate(t50a, 3920, t45a, -1189), t50b = O.Rotate(t50a, 1189, t45a, 3920);
        V t46b = O.Rotate(t49a, -1189, t46a, -3920), t49b = O.Rotate(t49a, 3920, t46a, -1189);
        V t32b = O.Add(t32a, t35a), t35b = O.Subtract(t32a, t35a);
        V t33c = O.Add(t33b, t34b), t34c = O.Subtract(t33b, t34b);
        V t39b = O.Add(t39a, t36a), t36b = O.Subtract(t39a, t36a);
        V t38c = O.Add(t38b, t37b), t37c = O.Subtract(t38b, t37b);
        V t40b = O.Add(t40a, t43a), t43b = O.Subtract(t40a, t43a);
        V t41c = O.Add(t41b, t42b), t42c = O.Subtract(t41b, t42b);
        V t47b = O.Add(t47a, t44a), t44b = O.Subtract(t47a, t44a);
        V t46c = O.Add(t46b, t45b), t45c = O.Subtract(t46b, t45b);
        V t48b = O.Add(t48a, t51a), t51b = O.Subtract(t48a, t51a);
        V t49c = O.Add(t49b, t50b), t50c = O.Subtract(t49b, t50b);
        V t55b = O.Add(t55a, t52a), t52b = O.Subtract(t55a, t52a);
        V t54c = O.Add(t54b, t53b), t53c = O.Subtract(t54b, t53b);
        V t56b = O.Add(t56a, t59a), t59b = O.Subtract(t56a, t59a);
        V t57c = O.Add(t57b, t58b), t58c = O.Subtract(t57b, t58b);
        V t63b = O.Add(t63a, t60a), t60b = O.Subtract(t63a, t60a);
        V t62c = O.Add(t62b, t61b), t61c = O.Subtract(t62b, t61b);
        s[32] = t32b;
        s[33] = t33c;
        s[34] = t34c;
        s[35] = t35b;
        s[36] = t36b;
        s[37] = t37c;
        s[38] = t38c;
        s[39] = t39b;
        s[40] = t40b;
        s[41] = t41c;
        s[42] = t42c;
        s[43] = t43b;
        s[44] = t44b;
        s[45] = t45c;
        s[46] = t46c;
        s[47] = t47b;
        s[48] = t48b;
        s[49] = t49c;
        s[50] = t50c;
        s[51] = t51b;
        s[52] = t52b;
        s[53] = t53c;
        s[54] = t54c;
        s[55] = t55b;
        s[56] = t56b;
        s[57] = t57c;
        s[58] = t58c;
        s[59] = t59b;
        s[60] = t60b;
        s[61] = t61c;
        s[62] = t62c;
        s[63] = t63b;
        Odd643(s);
    }

    /// <summary>Continues Odd64.</summary>
    private static void Odd643(Span<V> s)
    {
        s = s[..64];
        V t32a = s[32], t33a = s[33], t34a = s[34], t35a = s[35];
        V t36a = s[36], t37a = s[37], t38a = s[38], t39a = s[39];
        V t40a = s[40], t41a = s[41], t42a = s[42], t43a = s[43];
        V t44a = s[44], t45a = s[45], t46a = s[46], t47a = s[47];
        V t48a = s[48], t49a = s[49], t50a = s[50], t51a = s[51];
        V t52a = s[52], t53a = s[53], t54a = s[54], t55a = s[55];
        V t56a = s[56], t57a = s[57], t58a = s[58], t59a = s[59];
        V t60a = s[60], t61a = s[61], t62a = s[62], t63a = s[63];
        V t34b = O.Rotate(t61a, 799, t34a, -4017), t61b = O.Rotate(t61a, 4017, t34a, 799);
        V t35b = O.Rotate(t60a, 799, t35a, -4017), t60b = O.Rotate(t60a, 4017, t35a, 799);
        V t36b = O.Rotate(t59a, -4017, t36a, -799), t59b = O.Rotate(t59a, 799, t36a, -4017);
        V t37b = O.Rotate(t58a, -4017, t37a, -799), t58b = O.Rotate(t58a, 799, t37a, -4017);
        V t42b = O.Rotate(t53a, 3406, t42a, -2276), t53b = O.Rotate(t53a, 2276, t42a, 3406);
        V t43b = O.Rotate(t52a, 3406, t43a, -2276), t52b = O.Rotate(t52a, 2276, t43a, 3406);
        V t44b = O.Rotate(t51a, -2276, t44a, -3406), t51b = O.Rotate(t51a, 3406, t44a, -2276);
        V t45b = O.Rotate(t50a, -2276, t45a, -3406), t50b = O.Rotate(t50a, 3406, t45a, -2276);
        V t32b = O.Add(t32a, t39a), t39b = O.Subtract(t32a, t39a);
        V t33b = O.Add(t33a, t38a), t38b = O.Subtract(t33a, t38a);
        V t34c = O.Add(t34b, t37b), t37c = O.Subtract(t34b, t37b);
        V t35c = O.Add(t35b, t36b), t36c = O.Subtract(t35b, t36b);
        V t47b = O.Add(t47a, t40a), t40b = O.Subtract(t47a, t40a);
        V t46b = O.Add(t46a, t41a), t41b = O.Subtract(t46a, t41a);
        V t45c = O.Add(t45b, t42b), t42c = O.Subtract(t45b, t42b);
        V t44c = O.Add(t44b, t43b), t43c = O.Subtract(t44b, t43b);
        V t48b = O.Add(t48a, t55a), t55b = O.Subtract(t48a, t55a);
        V t49b = O.Add(t49a, t54a), t54b = O.Subtract(t49a, t54a);
        V t50c = O.Add(t50b, t53b), t53c = O.Subtract(t50b, t53b);
        V t51c = O.Add(t51b, t52b), t52c = O.Subtract(t51b, t52b);
        V t63b = O.Add(t63a, t56a), t56b = O.Subtract(t63a, t56a);
        V t62b = O.Add(t62a, t57a), t57b = O.Subtract(t62a, t57a);
        V t61c = O.Add(t61b, t58b), t58c = O.Subtract(t61b, t58b);
        V t60c = O.Add(t60b, t59b), t59c = O.Subtract(t60b, t59b);
        s[32] = t32b;
        s[33] = t33b;
        s[34] = t34c;
        s[35] = t35c;
        s[36] = t36c;
        s[37] = t37c;
        s[38] = t38b;
        s[39] = t39b;
        s[40] = t40b;
        s[41] = t41b;
        s[42] = t42c;
        s[43] = t43c;
        s[44] = t44c;
        s[45] = t45c;
        s[46] = t46b;
        s[47] = t47b;
        s[48] = t48b;
        s[49] = t49b;
        s[50] = t50c;
        s[51] = t51c;
        s[52] = t52c;
        s[53] = t53c;
        s[54] = t54b;
        s[55] = t55b;
        s[56] = t56b;
        s[57] = t57b;
        s[58] = t58c;
        s[59] = t59c;
        s[60] = t60c;
        s[61] = t61c;
        s[62] = t62b;
        s[63] = t63b;
        Odd644(s);
    }

    /// <summary>Continues Odd64.</summary>
    private static void Odd644(Span<V> s)
    {
        s = s[..64];
        V t32a = s[32], t33a = s[33], t34a = s[34], t35a = s[35];
        V t36a = s[36], t37a = s[37], t38a = s[38], t39a = s[39];
        V t40a = s[40], t41a = s[41], t42a = s[42], t43a = s[43];
        V t44a = s[44], t45a = s[45], t46a = s[46], t47a = s[47];
        V t48a = s[48], t49a = s[49], t50a = s[50], t51a = s[51];
        V t52a = s[52], t53a = s[53], t54a = s[54], t55a = s[55];
        V t56a = s[56], t57a = s[57], t58a = s[58], t59a = s[59];
        V t60a = s[60], t61a = s[61], t62a = s[62], t63a = s[63];
        V t36b = O.Rotate(t59a, 1567, t36a, -3784), t59b = O.Rotate(t59a, 3784, t36a, 1567);
        V t37b = O.Rotate(t58a, 1567, t37a, -3784), t58b = O.Rotate(t58a, 3784, t37a, 1567);
        V t38b = O.Rotate(t57a, 1567, t38a, -3784), t57b = O.Rotate(t57a, 3784, t38a, 1567);
        V t39b = O.Rotate(t56a, 1567, t39a, -3784), t56b = O.Rotate(t56a, 3784, t39a, 1567);
        V t40b = O.Rotate(t55a, -3784, t40a, -1567), t55b = O.Rotate(t55a, 1567, t40a, -3784);
        V t41b = O.Rotate(t54a, -3784, t41a, -1567), t54b = O.Rotate(t54a, 1567, t41a, -3784);
        V t42b = O.Rotate(t53a, -3784, t42a, -1567), t53b = O.Rotate(t53a, 1567, t42a, -3784);
        V t43b = O.Rotate(t52a, -3784, t43a, -1567), t52b = O.Rotate(t52a, 1567, t43a, -3784);
        V t32b = O.Add(t32a, t47a), t47b = O.Subtract(t32a, t47a);
        V t33b = O.Add(t33a, t46a), t46b = O.Subtract(t33a, t46a);
        V t34b = O.Add(t34a, t45a), t45b = O.Subtract(t34a, t45a);
        V t35b = O.Add(t35a, t44a), t44b = O.Subtract(t35a, t44a);
        V t36c = O.Add(t36b, t43b), t43c = O.Subtract(t36b, t43b);
        V t37c = O.Add(t37b, t42b), t42c = O.Subtract(t37b, t42b);
        V t38c = O.Add(t38b, t41b), t41c = O.Subtract(t38b, t41b);
        V t39c = O.Add(t39b, t40b), t40c = O.Subtract(t39b, t40b);
        V t63b = O.Add(t63a, t48a), t48b = O.Subtract(t63a, t48a);
        V t62b = O.Add(t62a, t49a), t49b = O.Subtract(t62a, t49a);
        V t61b = O.Add(t61a, t50a), t50b = O.Subtract(t61a, t50a);
        V t60b = O.Add(t60a, t51a), t51b = O.Subtract(t60a, t51a);
        V t59c = O.Add(t59b, t52b), t52c = O.Subtract(t59b, t52b);
        V t58c = O.Add(t58b, t53b), t53c = O.Subtract(t58b, t53b);
        V t57c = O.Add(t57b, t54b), t54c = O.Subtract(t57b, t54b);
        V t56c = O.Add(t56b, t55b), t55c = O.Subtract(t56b, t55b);
        V t40d = O.Rotate(t55c, 2896, t40c, -2896), t55d = O.Rotate(t55c, 2896, t40c, 2896);
        V t41d = O.Rotate(t54c, 2896, t41c, -2896), t54d = O.Rotate(t54c, 2896, t41c, 2896);
        V t42d = O.Rotate(t53c, 2896, t42c, -2896), t53d = O.Rotate(t53c, 2896, t42c, 2896);
        V t43d = O.Rotate(t52c, 2896, t43c, -2896), t52d = O.Rotate(t52c, 2896, t43c, 2896);
        V t44c = O.Rotate(t51b, 2896, t44b, -2896), t51c = O.Rotate(t51b, 2896, t44b, 2896);
        V t45c = O.Rotate(t50b, 2896, t45b, -2896), t50c = O.Rotate(t50b, 2896, t45b, 2896);
        V t46c = O.Rotate(t49b, 2896, t46b, -2896), t49c = O.Rotate(t49b, 2896, t46b, 2896);
        V t47c = O.Rotate(t48b, 2896, t47b, -2896), t48c = O.Rotate(t48b, 2896, t47b, 2896);
        Butterfly(s, 0, 63, t63b);
        Butterfly(s, 1, 62, t62b);
        Butterfly(s, 2, 61, t61b);
        Butterfly(s, 3, 60, t60b);
        Butterfly(s, 4, 59, t59c);
        Butterfly(s, 5, 58, t58c);
        Butterfly(s, 6, 57, t57c);
        Butterfly(s, 7, 56, t56c);
        Butterfly(s, 8, 55, t55d);
        Butterfly(s, 9, 54, t54d);
        Butterfly(s, 10, 53, t53d);
        Butterfly(s, 11, 52, t52d);
        Butterfly(s, 12, 51, t51c);
        Butterfly(s, 13, 50, t50c);
        Butterfly(s, 14, 49, t49c);
        Butterfly(s, 15, 48, t48c);
        Butterfly(s, 16, 47, t47c);
        Butterfly(s, 17, 46, t46c);
        Butterfly(s, 18, 45, t45c);
        Butterfly(s, 19, 44, t44c);
        Butterfly(s, 20, 43, t43d);
        Butterfly(s, 21, 42, t42d);
        Butterfly(s, 22, 41, t41d);
        Butterfly(s, 23, 40, t40d);
        Butterfly(s, 24, 39, t39c);
        Butterfly(s, 25, 38, t38c);
        Butterfly(s, 26, 37, t37c);
        Butterfly(s, 27, 36, t36c);
        Butterfly(s, 28, 35, t35b);
        Butterfly(s, 29, 34, t34b);
        Butterfly(s, 30, 33, t33b);
        Butterfly(s, 31, 32, t32b);
    }

    private static void Adst4(Span<V> s)
    {
        s = s[..4];
        V a = s[0], b = s[1], c = s[2], d = s[3];
        s[0] = O.Rotate(a, 1321, c, 3803, d, 2482, b, 3344);
        s[1] = O.Rotate(a, 2482, c, -1321, d, -3803, b, 3344);
        s[2] = O.Rotate(a, 3344, c, -3344, d, 3344, b, 0);
        s[3] = O.Rotate(a, 3803, c, 2482, d, -1321, b, -3344);
    }

    private static void Adst8(Span<V> s)
    {
        s = s[..8];
        V a0 = O.Rotate(s[7], 4076, s[0], 401), a1 = O.Rotate(s[7], 401, s[0], -4076);
        V a2 = O.Rotate(s[5], 3612, s[2], 1931), a3 = O.Rotate(s[5], 1931, s[2], -3612);
        V a4 = O.Rotate(s[3], 2598, s[4], 3166), a5 = O.Rotate(s[3], 3166, s[4], -2598);
        V a6 = O.Rotate(s[1], 1189, s[6], 3920), a7 = O.Rotate(s[1], 3920, s[6], -1189);
        V t0 = O.Add(a0, a4), t1 = O.Add(a1, a5), t2 = O.Add(a2, a6), t3 = O.Add(a3, a7);
        V t4 = O.Subtract(a0, a4), t5 = O.Subtract(a1, a5), t6 = O.Subtract(a2, a6), t7 = O.Subtract(a3, a7);
        a4 = O.Rotate(t4, 3784, t5, 1567);
        a5 = O.Rotate(t4, 1567, t5, -3784);
        a6 = O.Rotate(t7, 3784, t6, -1567);
        a7 = O.Rotate(t7, 1567, t6, 3784);
        s[0] = O.Add(t0, t2);
        s[7] = O.Negate(O.Add(t1, t3));
        t2 = O.Subtract(t0, t2);
        t3 = O.Subtract(t1, t3);
        s[1] = O.Negate(O.Add(a4, a6));
        s[6] = O.Add(a5, a7);
        t6 = O.Subtract(a4, a6);
        t7 = O.Subtract(a5, a7);
        s[3] = O.Negate(O.Rotate(t2, 2896, t3, 2896));
        s[4] = O.Rotate(t2, 2896, t3, -2896);
        s[2] = O.Rotate(t6, 2896, t7, 2896);
        s[5] = O.Negate(O.Rotate(t6, 2896, t7, -2896));
    }

    private static void Adst16(Span<V> s)
    {
        s = s[..16];
        V t0 = O.Rotate(s[15], 4091, s[0], 201), t1 = O.Rotate(s[15], 201, s[0], -4091);
        V t2 = O.Rotate(s[13], 3973, s[2], 995), t3 = O.Rotate(s[13], 995, s[2], -3973);
        V t4 = O.Rotate(s[11], 3703, s[4], 1751), t5 = O.Rotate(s[11], 1751, s[4], -3703);
        V t6 = O.Rotate(s[9], 3290, s[6], 2440), t7 = O.Rotate(s[9], 2440, s[6], -3290);
        V t8 = O.Rotate(s[7], 2751, s[8], 3035), t9 = O.Rotate(s[7], 3035, s[8], -2751);
        V t10 = O.Rotate(s[5], 2106, s[10], 3513), t11 = O.Rotate(s[5], 3513, s[10], -2106);
        V t12 = O.Rotate(s[3], 1380, s[12], 3857), t13 = O.Rotate(s[3], 3857, s[12], -1380);
        V t14 = O.Rotate(s[1], 601, s[14], 4052), t15 = O.Rotate(s[1], 4052, s[14], -601);
        V a0 = O.Add(t0, t8), a1 = O.Add(t1, t9), a2 = O.Add(t2, t10), a3 = O.Add(t3, t11);
        V a4 = O.Add(t4, t12), a5 = O.Add(t5, t13), a6 = O.Add(t6, t14), a7 = O.Add(t7, t15);
        V a8 = O.Subtract(t0, t8), a9 = O.Subtract(t1, t9), a10 = O.Subtract(t2, t10), a11 = O.Subtract(t3, t11);
        V a12 = O.Subtract(t4, t12), a13 = O.Subtract(t5, t13), a14 = O.Subtract(t6, t14), a15 = O.Subtract(t7, t15);

        t0 = O.Add(a0, a4);
        t1 = O.Add(a1, a5);
        t2 = O.Add(a2, a6);
        t3 = O.Add(a3, a7);
        t4 = O.Subtract(a0, a4);
        t5 = O.Subtract(a1, a5);
        t6 = O.Subtract(a2, a6);
        t7 = O.Subtract(a3, a7);
        s[0] = O.Add(t0, t2);
        s[15] = O.Negate(O.Add(t1, t3));
        t2 = O.Subtract(t0, t2);
        t3 = O.Subtract(t1, t3);
        s[7] = O.Negate(O.Rotate(t2, 2896, t3, 2896));
        s[8] = O.Rotate(t2, 2896, t3, -2896);
        a4 = O.Rotate(t4, 3784, t5, 1567);
        a5 = O.Rotate(t4, 1567, t5, -3784);
        a6 = O.Rotate(t7, 3784, t6, -1567);
        a7 = O.Rotate(t7, 1567, t6, 3784);
        s[3] = O.Negate(O.Add(a4, a6));
        s[12] = O.Add(a5, a7);
        t6 = O.Subtract(a4, a6);
        t7 = O.Subtract(a5, a7);
        s[4] = O.Rotate(t6, 2896, t7, 2896);
        s[11] = O.Negate(O.Rotate(t6, 2896, t7, -2896));
        Adst16Upper(s, a8, a9, a10, a11, a12, a13, a14, a15);
    }

    private static void Adst16Upper(Span<V> s, V a8, V a9, V a10, V a11, V a12, V a13, V a14, V a15)
    {
        s = s[..16];
        V t8 = O.Rotate(a8, 4017, a9, 799), t9 = O.Rotate(a8, 799, a9, -4017);
        V t10 = O.Rotate(a10, 2276, a11, 3406), t11 = O.Rotate(a10, 3406, a11, -2276);
        V t12 = O.Rotate(a13, 4017, a12, -799), t13 = O.Rotate(a13, 799, a12, 4017);
        V t14 = O.Rotate(a15, 2276, a14, -3406), t15 = O.Rotate(a15, 3406, a14, 2276);
        a8 = O.Add(t8, t12);
        a9 = O.Add(t9, t13);
        a10 = O.Add(t10, t14);
        a11 = O.Add(t11, t15);
        a12 = O.Subtract(t8, t12);
        a13 = O.Subtract(t9, t13);
        a14 = O.Subtract(t10, t14);
        a15 = O.Subtract(t11, t15);
        t12 = O.Rotate(a12, 3784, a13, 1567);
        t13 = O.Rotate(a12, 1567, a13, -3784);
        t14 = O.Rotate(a15, 3784, a14, -1567);
        t15 = O.Rotate(a15, 1567, a14, 3784);
        s[1] = O.Negate(O.Add(a8, a10));
        s[14] = O.Add(a9, a11);
        t10 = O.Subtract(a8, a10);
        t11 = O.Subtract(a9, a11);
        s[2] = O.Add(t12, t14);
        s[13] = O.Negate(O.Add(t13, t15));
        a14 = O.Subtract(t12, t14);
        a15 = O.Subtract(t13, t15);
        s[6] = O.Rotate(t10, 2896, t11, 2896);
        s[9] = O.Negate(O.Rotate(t10, 2896, t11, -2896));
        s[5] = O.Negate(O.Rotate(a14, 2896, a15, 2896));
        s[10] = O.Rotate(a14, 2896, a15, -2896);
    }

    private static void Identity(Span<V> s, int n)
    {
        s = s[..n];
        if (n == 4)
            foreach (ref V v in s) v = O.Add(v, O.Scale(v, 1697));
        else if (n == 8)
            foreach (ref V v in s) v = O.Add(v, v);
        else if (n == 16)
            foreach (ref V v in s) v = O.Add(O.Add(v, v), O.Scale(v, 3394));
        else
            foreach (ref V v in s)
            {
                V t = O.Add(v, v);
                v = O.Add(t, t);
            }
    }
}

/// <summary>Working memory of the two-dimensional transforms, one per thread.</summary>
internal sealed class Av1Transform
{
    // One line of coefficients more, because whole vectors are loaded.
    private readonly short[] _short = new short[1024 + 32];
    private readonly int[] _int = new int[1024 + 32];
    private Vector128<short>[]? _short8;
    private Vector256<short>[]? _short16;
    private Vector256<int>[]? _int8;
    private Vector512<int>[]? _int16;

    /// <summary>Order in which a DCT of 64 points takes its inputs; every 2nd, 4th, ... gives the shorter ones.</summary>
    internal static readonly byte[][] DctOrder = [BuildOrder(4), BuildOrder(8), BuildOrder(16), BuildOrder(32), BuildOrder(64)];
    /// <summary>The place of each input.</summary>
    private static readonly byte[][] s_places = Invert(DctOrder);
    private static readonly byte[] s_natural = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];

    private static byte[] BuildOrder(int n)
    {
        if (n == 4) return [0, 2, 1, 3];
        byte[] half = BuildOrder(n / 2);
        var order = new byte[n];
        for (int i = 0; i < n / 2; i++) (order[i], order[n / 2 + i]) = ((byte)(half[i] * 2), (byte)(2 * i + 1));
        return order;
    }

    private static byte[][] Invert(byte[][] orders)
    {
        var result = new byte[orders.Length][];
        for (int i = 0; i < orders.Length; i++)
        {
            result[i] = new byte[orders[i].Length];
            for (int k = 0; k < orders[i].Length; k++) result[i][orders[i][k]] = (byte)k;
        }
        return result;
    }

    // Per transform type, horizontal and vertical transform: 0 DCT, 1 ADST, 2 flipped ADST, 3 identity.
    private static ReadOnlySpan<byte> Horizontal => [0, 0, 1, 1, 0, 2, 2, 2, 1, 3, 3, 0, 3, 1, 3, 2];
    private static ReadOnlySpan<byte> Vertical => [0, 1, 0, 1, 2, 0, 2, 1, 2, 3, 0, 3, 1, 3, 2, 3];
    private static ReadOnlySpan<byte> Shifts => [0, 1, 2, 2, 2, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2];

    /// <summary>
    /// Adds the inverse transform of a block to the picture. <paramref name="coefficients"/> are as in <see cref="Av1BlockList"/>.
    /// </summary>
    internal void Add(Span<ushort> d, int stride, int tx, int type, ReadOnlySpan<uint> coefficients, int bitDepth)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 4);
        int max = (1 << bitDepth) - 1;
        if (type == TxType.WalshHadamard)
        {
            WalshHadamard(d, stride, coefficients, max);
            return;
        }
        int lw = t[2], lh = t[3], w = 4 << lw, h = 4 << lh;
        bool rectangle = Math.Abs(lw - lh) == 1;
        int shift = Shifts[tx];
        if (type == 0 && coefficients.Length == 1 && (coefficients[0] & 0x3FF) == 0)
        {
            int dc = (int)coefficients[0] >> 10;
            if (rectangle) dc = (dc * 181 + 128) >> 8;
            dc = (dc * 181 + 128) >> 8;
            dc = (dc + ((1 << shift) >> 1)) >> shift;
            dc = (dc * 181 + 128 + 2048) >> 12;
            AddConstant(d, stride, w, h, dc, max);
            return;
        }
        int horizontal = Horizontal[type], vertical = Vertical[type];
        if (bitDepth == 8 && Avx2.IsSupported)
        {
            if (w >= 16)
                Run<short, Vector256<short>, Av1Short16, Av1Short16>(_short, _short16 ??= new Vector256<short>[64 + 32 + 4 * 64], d, stride,
                    lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
            else
                Run<short, Vector128<short>, Av1Short8, Av1Short8>(_short, _short8 ??= new Vector128<short>[64 + 32 + 4 * 64], d, stride,
                    lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
        }
        else if (w >= 16 && Avx512F.IsSupported)
        {
            Vector512<int>[] work = _int16 ??= new Vector512<int>[64 + 32 + 4 * 64];
            if (bitDepth == 8) Run<int, Vector512<int>, Av1Int16<Av1Range16>, Av1Int16<Av1Range16>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
            else if (bitDepth == 10) Run<int, Vector512<int>, Av1Int16<Av1Range18>, Av1Int16<Av1Range16>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
            else Run<int, Vector512<int>, Av1Int16<Av1Range20>, Av1Int16<Av1Range18>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
        }
        else
        {
            Vector256<int>[] work = _int8 ??= new Vector256<int>[64 + 32 + 8 * 64];
            if (bitDepth == 8) Run<int, Vector256<int>, Av1Int8<Av1Range16>, Av1Int8<Av1Range16>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
            else if (bitDepth == 10) Run<int, Vector256<int>, Av1Int8<Av1Range18>, Av1Int8<Av1Range16>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
            else Run<int, Vector256<int>, Av1Int8<Av1Range20>, Av1Int8<Av1Range18>>(_int, work, d, stride, lw, lh, rectangle, shift, horizontal, vertical, coefficients, max);
        }
    }

    private static void Run<T, V, O1, O2>(T[] block, V[] work, Span<ushort> d, int stride, int lw, int lh, bool rectangle, int shift,
        int horizontal, int vertical, ReadOnlySpan<uint> coefficients, int max)
        where T : struct where V : struct where O1 : struct, IAv1Arithmetic<O1, T, V> where O2 : struct, IAv1Arithmetic<O2, T, V>
    {
        int w = 4 << lw, h = 4 << lh, logH = Math.Min(lh + 2, 5), lanes = O1.Lanes;
        int lastX = 0, lastY = 0;
        foreach (uint c in coefficients)
        {
            int at = (int)(c & 0x3FF), x = at >> logH;
            if (typeof(T) == typeof(short)) ((short[])(object)block)[at] = (short)((int)c >> 10);
            else ((int[])(object)block)[at] = (int)c >> 10;
            lastX = Math.Max(lastX, x);
            lastY = Math.Max(lastY, at - (x << logH));
        }
        Span<V> line = work.AsSpan(0, 64 + 32), middle = work.AsSpan(96);
        ReadOnlySpan<byte> order = horizontal == 0 ? DctOrder[lw] : s_natural, places = vertical == 0 ? s_places[lh] : s_natural;
        int groups = Math.Max(1, w / lanes);
        bool halfX = lastX < w / 2, halfY = lastY < h / 2;
        // What the second pass reads: half of the lines, or all.
        int needed = vertical == 0 && halfY ? h / 2 : h, transformed = Math.Min(needed, (lastY + lanes) & -lanes);
        for (int y = 0; y < transformed; y += lanes)
        {
            Span<V> s = line[..w];
            for (int i = 0; i < s.Length; i++)
            {
                int x = order[i];
                if (x > lastX) s[i] = default;
                else
                {
                    V v = O1.Load(block.AsSpan((x << logH) + y));
                    s[i] = rectangle ? O1.Scale(v, 2896) : v;
                }
            }
            Av1LineTransform<T, V, O1>.Run(line, w, horizontal, halfX);
            if (horizontal == 2) s.Reverse();
            int lines = Math.Min(lanes, needed - y);
            for (int g = 0; g < groups; g++)
            {
                Span<V> part = line.Slice(g * lanes, lanes);
                for (int i = 0; i < part.Length; i++) part[i] = O2.Shift(part[i], shift);
                O2.Transpose(part);
                Span<V> to = middle.Slice(g * 64, 64);
                for (int i = 0; i < lines; i++) to[places[y + i]] = part[i];
            }
        }
        block.AsSpan(0, (lastX + 1) << logH).Clear();
        for (int g = 0; g < groups; g++)
        {
            Span<V> s = middle.Slice(g * 64, h);
            for (int y = transformed; y < needed; y++) s[places[y]] = default;
            Av1LineTransform<T, V, O2>.Run(middle.Slice(g * 64, 64), h, vertical, halfY);
            if (vertical == 2) s.Reverse();
            for (int y = 0; y < s.Length; y++) O2.AddTo(d[(y * stride + g * lanes)..], s[y], max, w == 4);
        }
    }

    private static void AddConstant(Span<ushort> d, int stride, int w, int h, int dc, int max)
    {
        dc = Math.Clamp(dc, -max, max);
        if (w <= 8)
        {
            Vector128<short> v = Vector128.Create((short)dc), top = Vector128.Create((short)max);
            for (int y = 0; y < h; y++)
            {
                Span<ushort> r = d.Slice(y * stride, w);
                Vector128<short> p = w == 4 ? Vector64.Create<ushort>(r).ToVector128().AsInt16() : Vector128.Create<ushort>(r).AsInt16();
                p = Vector128.Min(Vector128.Max(p + v, Vector128<short>.Zero), top);
                if (w == 4) p.AsUInt16().GetLower().CopyTo(r);
                else p.AsUInt16().CopyTo(r);
            }
            return;
        }
        Vector256<short> wide = Vector256.Create((short)dc), limit = Vector256.Create((short)max);
        for (int y = 0; y < h; y++)
            for (Span<ushort> r = d.Slice(y * stride, w); r.Length >= 16; r = r[16..])
                Vector256.Min(Vector256.Max(Vector256.Create<ushort>(r).AsInt16() + wide, Vector256<short>.Zero), limit).AsUInt16().CopyTo(r);
    }

    private static void WalshHadamard(Span<ushort> d, int stride, ReadOnlySpan<uint> coefficients, int max)
    {
        Span<int> c = stackalloc int[16];
        // Kept as they come: columns one after the other.
        foreach (uint v in coefficients) c[(int)(v & 15)] = (int)v >> 12;
        for (int y = 0; y < 4; y++) Line(ref c[y], ref c[4 + y], ref c[8 + y], ref c[12 + y]);
        for (int x = 0; x < 4; x++)
        {
            Line(ref c[4 * x], ref c[4 * x + 1], ref c[4 * x + 2], ref c[4 * x + 3]);
            for (int y = 0; y < 4; y++)
            {
                ref ushort p = ref d[y * stride + x];
                p = (ushort)Math.Clamp(p + c[4 * x + y], 0, max);
            }
        }

        static void Line(ref int a, ref int b, ref int c, ref int d)
        {
            int t0 = a + b, t2 = c - d, t4 = (t0 - t2) >> 1, t3 = t4 - d, t1 = t4 - b;
            (a, b, c, d) = (t0 - t3, t3, t1, t2 + t1);
        }
    }
}
