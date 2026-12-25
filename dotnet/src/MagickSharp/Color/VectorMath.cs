using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>Double-precision vector functions the colour kernels need, accurate to a few ulps.</summary>
internal static class VectorMath
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Select(V mask, V yes, V no) => Vector512.ConditionalSelect(mask, yes, no);

    /// <summary>a*b + c.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Fma(V a, V b, V c) => Vector512.FusedMultiplyAdd(a, b, c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Fma(V a, double b, V c) => Vector512.FusedMultiplyAdd(a, Vector512.Create(b), c);

    /// <summary>x*a + y*b + z*c.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Dot(V x, V y, V z, double a, double b, double c) => Fma(z, c, Fma(y, b, x * a));

    /// <summary>MagickSafeReciprocal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V SafeReciprocal(V x)
    {
        V limit = Select(Vector512.LessThan(x, V.Zero), Vector512.Create(-1.0 / Quantum.Epsilon), Vector512.Create(1.0 / Quantum.Epsilon));
        return Select(Vector512.GreaterThanOrEqual(Vector512.Abs(x), Vector512.Create(Quantum.Epsilon)), V.One / x, limit);
    }

    /// <summary>pow(x, y): NaN for negative x, as C gives for the fractional exponents used here.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Pow(V x, double y) => Vector512.Exp(Vector512.Log(x) * y);

    /// <summary>tanh(x).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Tanh(V x) => V.One - Vector512.Create(2.0) / (Vector512.Exp(x + x) + V.One);

    /// <summary>atanh(x).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Atanh(V x) => Vector512.Log((V.One + x) / (V.One - x)) * 0.5;

    /// <summary>asin(x).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Asin(V x) => Atan2(x, Vector512.Sqrt((V.One - x) * (V.One + x)));

    /// <summary>ClampPixel on doubles; NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V ClampPixel(V x)
        => Vector512.MinNative(Vector512.ConditionalSelect(Vector512.GreaterThan(x, V.Zero), x, V.Zero), Vector512.Create(65535.0));

    /// <summary>cbrt(x) with the sign of x.</summary>
    public static V Cbrt(V x)
    {
        V a = Vector512.Abs(x);
        V y = Vector512.Exp(Vector512.Log(a) * (1.0 / 3.0));
        // One Newton step removes the rounding of the 1/3 exponent.
        V y2 = y * y;
        y -= Fma(y2, y, -a) / (y2 * 3.0);
        y = Vector512.ConditionalSelect(Vector512.GreaterThan(a, V.Zero), y, a);
        return Vector512.CopySign(y, x);
    }

    /// <summary>atan2(y, x) (Cephes atan on the smaller ratio).</summary>
    public static V Atan2(V y, V x)
    {
        V ax = Vector512.Abs(x), ay = Vector512.Abs(y);
        V swap = Vector512.GreaterThan(ay, ax);
        V big = Select(swap, ay, ax), small = Select(swap, ax, ay);
        V t = Select(Vector512.Equals(big, V.Zero), V.Zero, small / big);
        V reduce = Vector512.GreaterThan(t, Vector512.Create(0.66));
        t = Select(reduce, (t - V.One) / (t + V.One), t);
        V z = t * t;
        V p = Fma(Fma(Fma(Fma(Vector512.Create(-8.750608600031904122785E-1), z, Vector512.Create(-1.615753718733365076637E1)),
            z, Vector512.Create(-7.500855792314704667340E1)), z, Vector512.Create(-1.228866684490136173410E2)),
            z, Vector512.Create(-6.485021904942025371773E1));
        V q = Fma(Fma(Fma(Fma(z + Vector512.Create(2.485846490142306297962E1), z, Vector512.Create(1.650270098316988542046E2)),
            z, Vector512.Create(4.328810604912902668951E2)), z, Vector512.Create(4.853903996359136964868E2)),
            z, Vector512.Create(1.945506571482613964425E2));
        V r = Fma(t, z * p / q, t) + Select(reduce, Vector512.Create(Math.PI / 4), V.Zero);
        r = Select(swap, Vector512.Create(Math.PI / 2) - r, r);
        r = Select(Vector512.IsNegative(x), Vector512.Create(Math.PI) - r, r);
        return Vector512.CopySign(r, y);
    }

    /// <summary>DecodePixelGamma: sRGB to linear in quantum units.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Decode(V pixel)
    {
        V x = Fma(pixel, Quantum.Scale / 1.055, Vector512.Create(0.055 / 1.055));
        V p = SplitExponent(x, out V e);
        p = Polynomial(p, 1.7641185339145438, 0.8232553245523438, 0.05488368139148116, -0.0036590284335213646,
            0.000487905017844988, -8.415137637169515e-05, 1.6774979206916156e-05, -4.232954883429742e-06, 1.0153375065117114e-06);
        V q = Vector512.Floor(e / 5.0);
        Vector512<long> r = Vector512.ConvertToInt64Native(e - q * 5.0);
        V power = Vector512.Shuffle(Vector512.Create(1.0, 2.6390158215457883983, 6.9644045063689921093,
            1.8379173679952558018e+01, 4.8502930128332728543e+01, 0, 0, 0), r & Vector512.Create(7L));
        V high = x * 65535.0 * p * power * PowerOfTwo(q * 7.0);
        return Select(Vector512.LessThanOrEqual(pixel, Vector512.Create(0.0404482362771076 * 65535.0)), pixel * (1.0 / 12.92), high);
    }

    /// <summary>EncodePixelGamma: linear to sRGB in quantum units.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Encode(V pixel)
    {
        V p = SplitExponent(pixel * Quantum.Scale, out V e);
        p = Polynomial(p, 1.1840535867831192, 0.16445185435297144, -0.015988350284094677, 0.002813201599470727,
            -0.000605739764869621, 0.00014313391765048851, -3.6256571740647474e-05, 1.173339023464664e-05, -3.3124603854526542e-06);
        V q = Vector512.Floor(e / 12.0);
        V power = Lookup12(Vector512.ConvertToInt64Native(e - q * 12.0));
        V high = Fma(p * power * PowerOfTwo(q * 5.0), 1.055 * 65535.0, Vector512.Create(-0.055 * 65535.0));
        return Select(Vector512.LessThanOrEqual(pixel, Vector512.Create(0.0031306684425005883 * 65535.0)), pixel * 12.92, high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Lookup12(Vector512<long> r)
    {
        V low = Vector512.Create(1.0, 1.3348398541700343678, 1.7817974362806785482, 2.3784142300054420538,
            3.1748021039363991669, 4.2378523774371812394, 5.6568542494923805819, 7.5509945014535482244);
        V high = Vector512.Create(1.0079368399158985525e1, 1.3454342644059433809e1, 1.7959392772949968275e1,
            2.3972913230026907883e1, 0, 0, 0, 0);
        if (Avx512F.IsSupported) return Avx512F.PermuteVar8x64x2(low, r, high);
        Vector512<long> index = r & Vector512.Create(7L);
        return Select(Vector512.GreaterThan(r, Vector512.Create(7L)).AsDouble(), Vector512.Shuffle(high, index), Vector512.Shuffle(low, index));
    }

    /// <summary>frexp for positive normal x, returning t = 4m-3 in [-1,1) and the exponent minus one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V SplitExponent(V x, out V exponent)
    {
        Vector512<long> bits = x.AsInt64();
        exponent = Vector512.ConvertToDouble(Vector512.ShiftRightLogical(bits, 52) & Vector512.Create(0x7FFL)) - Vector512.Create(1023.0);
        V m = ((bits & Vector512.Create(0x000FFFFFFFFFFFFFL)) | Vector512.Create(0x3FE0000000000000L)).AsDouble();
        return Fma(m, 4.0, Vector512.Create(-3.0));
    }

    /// <summary>2^e for integral e in the normal range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V PowerOfTwo(V e)
        => Vector512.ShiftLeft(Vector512.ConvertToInt64Native(e + Vector512.Create(1023.0)), 52).AsDouble();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Polynomial(V t, double c0, double c1, double c2, double c3, double c4, double c5, double c6, double c7, double c8)
    {
        V t2 = t * t, t4 = t2 * t2;
        V a = Fma(t, c1, Vector512.Create(c0)), b = Fma(t, c3, Vector512.Create(c2));
        V c = Fma(t, c5, Vector512.Create(c4)), d = Fma(t, c7, Vector512.Create(c6));
        V high = Fma(t4, c8, Fma(d, t2, c));
        return Fma(high, t4, Fma(b, t2, a));
    }

    /// <summary>ClampToQuantum for HDRI: NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> NaNToZero(Vector512<float> v) => Vector512.ConditionalSelect(Vector512.Equals(v, v), v, Vector512<float>.Zero);
}
