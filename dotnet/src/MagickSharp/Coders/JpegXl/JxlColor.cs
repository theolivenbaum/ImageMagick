// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Colour arithmetic: matrices, transfer functions and the fast approximations of fast_math-inl.h.</summary>
internal static class JxlColor
{
    private static readonly float[] Bradford = [0.8951f, 0.2664f, -0.1614f, -0.7502f, 1.7135f, 0.0367f, 0.0389f, -0.0685f, 1.0296f];
    private static readonly float[] BradfordInverse = [0.9869929f, -0.1470543f, 0.1599627f, 0.4323053f, 0.5183603f, 0.0492912f, -0.0085287f, 0.0400428f, 0.9684867f];

    /// <summary>A product of a 3x3 matrix and one with <paramref name="columns"/> columns, rounded the way the original does.</summary>
    internal static float[] Multiply(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int columns = 3)
    {
        float[] c = new float[3 * columns];
        for (int x = 0; x < columns; x++)
            for (int y = 0; y < 3; y++)
            {
                double e = 0;
                for (int z = 0; z < 3; z++) e += a[y * 3 + z] * b[z * columns + x];
                c[y * columns + x] = (float)e;
            }
        return c;
    }

    internal static float[] Invert(ReadOnlySpan<float> m)
    {
        Span<double> t =
        [
            (double)m[4] * m[8] - (double)m[5] * m[7], (double)m[2] * m[7] - (double)m[1] * m[8], (double)m[1] * m[5] - (double)m[2] * m[4],
            (double)m[5] * m[6] - (double)m[3] * m[8], (double)m[0] * m[8] - (double)m[2] * m[6], (double)m[2] * m[3] - (double)m[0] * m[5],
            (double)m[3] * m[7] - (double)m[4] * m[6], (double)m[1] * m[6] - (double)m[0] * m[7], (double)m[0] * m[4] - (double)m[1] * m[3],
        ];
        double det = m[0] * t[0] + m[1] * t[3] + m[2] * t[6];
        if (!(Math.Abs(det) >= 1e-10)) throw CoderSupport.Corrupt("color matrix");
        double inverse = 1.0 / det;
        float[] r = new float[9];
        for (int i = 0; i < 9; i++) r[i] = (float)(t[i] * inverse);
        return r;
    }

    private static float[] WhiteXyz(float x, float y)
    {
        if (!(x >= 0 && x <= 1 && y > 0 && y <= 1)) throw CoderSupport.Corrupt("white point");
        float[] w = [x / y, 1f, (1f - x - y) / y];
        return float.IsFinite(w[0]) && float.IsFinite(w[2]) ? w : throw CoderSupport.Corrupt("white point");
    }

    internal static float[] AdaptToD50(float wx, float wy)
    {
        float[] lms = Multiply(Bradford, WhiteXyz(wx, wy), 1), lms50 = Multiply(Bradford, [0.96422f, 1f, 0.82521f], 1);
        float[] a = [lms50[0] / lms[0], 0, 0, 0, lms50[1] / lms[1], 0, 0, 0, lms50[2] / lms[2]];
        if (!float.IsFinite(a[0]) || !float.IsFinite(a[4]) || !float.IsFinite(a[8])) throw CoderSupport.Corrupt("white point");
        return Multiply(BradfordInverse, Multiply(a, Bradford));
    }

    internal static float[] PrimariesToXyz(double[] p, float wx, float wy)
    {
        float[] w = WhiteXyz(wx, wy);
        float rx = (float)p[0], ry = (float)p[1], gx = (float)p[2], gy = (float)p[3], bx = (float)p[4], by = (float)p[5];
        float[] m = [rx, gx, bx, ry, gy, by, 1f - rx - ry, 1f - gx - gy, 1f - bx - by];
        float[] s = Multiply(Invert(m), w, 1);
        return Multiply(m, [s[0], 0, 0, 0, s[1], 0, 0, 0, s[2]]);
    }

    internal static float[] PrimariesToXyzD50(double[] p, float wx, float wy) => Multiply(AdaptToD50(wx, wy), PrimariesToXyz(p, wx, wy));

    // ---- Transfer functions of ICC tables ----

    internal static double HlgToScene(double e)
    {
        const double A = 0.17883277, B = 1 - 4 * A, C = 0.5599107295;
        if (e == 0) return 0;
        double a = Math.Abs(e);
        double s = a <= 0.5 ? a * a * (1.0 / 3) : (Math.Exp((a - C) * (1.0 / A)) + B) * (1.0 / 12);
        return MathF.CopySign((float)s, (float)e);
    }

    internal static double PqToDisplay(double e)
    {
        if (e == 0) return 0;
        double xp = Math.Pow(Math.Abs(e), 1.0 / (2523.0 / 4096 * 128));
        double num = Math.Max(xp - 3424.0 / 4096, 0.0), den = 2413.0 / 4096 * 32 - 2392.0 / 4096 * 32 * xp;
        return MathF.CopySign((float)Math.Pow(num / den, 1.0 / (2610.0 / 16384)), (float)e);
    }

    // ---- Approximations ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> V(float v) => Vector512.Create(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Fma(Vector512<float> a, Vector512<float> b, Vector512<float> c) => Vector512.FusedMultiplyAdd(a, b, c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> Log2(Vector512<float> x)
    {
        Vector512<int> bits = x.AsInt32(), shifted = bits - Vector512.Create(0x3f2aaaab) >> 23;
        Vector512<float> m = (bits - (shifted << 23)).AsSingle() - Vector512<float>.One;
        Vector512<float> p = Fma(Fma(V(7.4245873327820566E-01f), m, V(1.4287160470083755E+00f)), m, V(-1.8503833400518310E-06f));
        Vector512<float> q = Fma(Fma(V(1.7409343003366853E-01f), m, V(1.0096718572241148E+00f)), m, V(9.9032814277590719E-01f));
        return p / q + Vector512.ConvertToSingle(shifted);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> Pow2(Vector512<float> x)
    {
        Vector512<float> floor = Vector512.Floor(x), f = x - floor;
        Vector512<float> exp = (Vector512.ConvertToInt32Native(floor) + Vector512.Create(127) << 23).AsSingle();
        Vector512<float> num = Fma(Fma(f + V(1.01749063e+01f), f, V(4.88687798e+01f)), f, V(9.85506591e+01f)) * exp;
        Vector512<float> den = Fma(Fma(Fma(f, V(2.10242958e-01f), V(-2.22328856e-02f)), f, V(-1.94414990e+01f)), f, V(9.85506633e+01f));
        return num / den;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> Pow(Vector512<float> x, float e) => Pow2(Log2(x) * V(e));
    internal static Vector512<float> Pow(Vector512<float> x, Vector512<float> e) => Pow2(Log2(x) * e);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Rational(Vector512<float> x, float p0, float p1, float p2, float p3, float p4, float q0, float q1, float q2, float q3, float q4)
    {
        Vector512<float> p = Fma(Fma(Fma(Fma(V(p4), x, V(p3)), x, V(p2)), x, V(p1)), x, V(p0));
        Vector512<float> q = Fma(Fma(Fma(Fma(V(q4), x, V(q3)), x, V(q2)), x, V(q1)), x, V(q0));
        return p / q;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> WithSign(Vector512<float> magnitude, Vector512<float> sign)
        => Vector512.ConditionalSelect(Vector512.Create(0x80000000u).AsSingle(), sign, magnitude);

    /// <summary>TF_SRGB().EncodedFromDisplay().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> LinearToSrgb(Vector512<float> v)
    {
        Vector512<float> x = Vector512.Abs(v);
        Vector512<float> poly = Rational(Vector512.Sqrt(x), -5.135152395e-04f, 5.287254571e-03f, 3.903842876e-01f, 1.474205315e+00f, 7.352629620e-01f,
            1.004519624e-02f, 3.036675394e-01f, 1.340816930e+00f, 9.258482155e-01f, 2.424867759e-02f);
        return WithSign(Vector512.ConditionalSelect(Vector512.GreaterThan(x, V(0.0031308f)), poly, x * V(12.92f)), v);
    }

    /// <summary>TF_SRGB().DisplayFromEncoded().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> SrgbToLinear(Vector512<float> v)
    {
        Vector512<float> x = Vector512.Abs(v);
        Vector512<float> poly = Rational(x, 2.200248328e-04f, 1.043637593e-02f, 1.624820318e-01f, 7.961564959e-01f, 8.210152774e-01f,
            2.631846970e-01f, 1.076976492e+00f, 4.987528350e-01f, -5.512498495e-02f, 6.521209011e-03f);
        return WithSign(Vector512.ConditionalSelect(Vector512.GreaterThan(x, V(0.04045f)), poly, x * V(1f / 12.92f)), v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> LinearToPq(Vector512<float> v)
    {
        Vector512<float> x = Vector512.Abs(v), r = Vector512.Sqrt(Vector512.Sqrt(x));
        Vector512<float> high = Rational(r, 1.351392e-02f, -1.095778e+00f, 5.522776e+01f, 1.492516e+02f, 4.838434e+01f,
            1.012416e+00f, 2.016708e+01f, 9.263710e+01f, 1.120607e+02f, 2.590418e+01f);
        Vector512<float> low = Rational(r, 9.863406e-06f, 3.881234e-01f, 1.352821e+02f, 6.889862e+04f, -2.864824e+05f,
            3.371868e+01f, 1.477719e+03f, 1.608477e+04f, -4.389884e+04f, -2.072546e+05f);
        return WithSign(Vector512.ConditionalSelect(Vector512.LessThan(x, V(1e-4f)), low, high), v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> LinearToHlg(Vector512<float> v)
    {
        const double A = 0.17883277, B = 1 - 4 * A, C = 0.5599107295;
        Vector512<float> x = Vector512.Abs(v), low = Vector512.Sqrt(V(3f) * x);
        Vector512<float> high = Fma(V((float)(A * 0.693147181f)), Log2(Fma(V(12), x, V((float)-B))), V((float)C));
        return WithSign(Vector512.ConditionalSelect(Vector512.LessThanOrEqual(x, V((float)(1.0 / 12))), low, high), v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> LinearTo709(Vector512<float> x)
        => Vector512.ConditionalSelect(Vector512.LessThanOrEqual(x, V(0.018f)), V(4.5f) * x, Fma(V(1.099f), Pow(x, 0.45f), V(-0.099f)));

    /// <summary>Rows of linear light to the transfer function of <paramref name="o"/>. The rows are padded to whole vectors.</summary>
    internal static void FromLinear(JxlOutputColor o, Span<float> r, Span<float> g, Span<float> b)
    {
        JxlTransfer transfer = o.Encoding.GammaUnits != 0 ? JxlTransfer.Unknown : o.Encoding.Transfer;
        switch (transfer)
        {
            case JxlTransfer.Linear: break;
            case JxlTransfer.Srgb:
                foreach (Span<float> row in new Rows(r, g, b))
                    for (Span<float> s = row; s.Length >= 16; s = s[16..]) LinearToSrgb(Vector512.Create<float>(s)).CopyTo(s);
                break;
            case JxlTransfer.Pq:
                foreach (Span<float> row in new Rows(r, g, b))
                    for (Span<float> s = row; s.Length >= 16; s = s[16..]) LinearToPq(Vector512.Create<float>(s)).CopyTo(s);
                break;
            case JxlTransfer.Hlg:
                if (o.HlgExponent != 0) SceneLight(o, r, g, b);
                foreach (Span<float> row in new Rows(r, g, b))
                    for (Span<float> s = row; s.Length >= 16; s = s[16..]) LinearToHlg(Vector512.Create<float>(s)).CopyTo(s);
                break;
            case JxlTransfer.Bt709:
                foreach (Span<float> row in new Rows(r, g, b))
                    for (Span<float> s = row; s.Length >= 16; s = s[16..]) LinearTo709(Vector512.Create<float>(s)).CopyTo(s);
                break;
            default:
                foreach (Span<float> row in new Rows(r, g, b))
                    for (Span<float> s = row; s.Length >= 16; s = s[16..])
                    {
                        Vector512<float> x = Vector512.Create<float>(s);
                        Vector512.AndNot(Pow(x, o.InverseGamma), Vector512.LessThanOrEqual(x, V(1e-5f))).CopyTo(s);
                    }
                break;
        }
    }

    private static void SceneLight(JxlOutputColor o, Span<float> r, Span<float> g, Span<float> b)
    {
        while (r.Length >= 16)
        {
            Vector512<float> x = Vector512.Create<float>(r), y = Vector512.Create<float>(g), z = Vector512.Create<float>(b);
            Vector512<float> luminance = Fma(V(o.Luminances[0]), x, Fma(V(o.Luminances[1]), y, V(o.Luminances[2]) * z));
            Vector512<float> ratio = Vector512.MinNative(Pow(luminance, o.HlgExponent), V(1e9f));
            (x * ratio).CopyTo(r);
            (y * ratio).CopyTo(g);
            (z * ratio).CopyTo(b);
            r = r[16..];
            g = g[16..];
            b = b[16..];
        }
    }

    /// <summary>XybToRgb(): XYB to linear light in the output primaries.</summary>
    internal static void XybToLinear(JxlOutputColor o, Span<float> r, Span<float> g, Span<float> b)
    {
        ReadOnlySpan<float> m = o.Matrix;
        Vector512<float> b0 = V(o.Biases[0]), b1 = V(o.Biases[1]), b2 = V(o.Biases[2]);
        Vector512<float> c0 = V(o.BiasRoots[0]), c1 = V(o.BiasRoots[1]), c2 = V(o.BiasRoots[2]);
        Vector512<float> m0 = V(m[0]), m1 = V(m[1]), m2 = V(m[2]), m3 = V(m[3]), m4 = V(m[4]), m5 = V(m[5]), m6 = V(m[6]), m7 = V(m[7]), m8 = V(m[8]);
        while (r.Length >= 16)
        {
            Vector512<float> x = Vector512.Create<float>(r), y = Vector512.Create<float>(g), z = Vector512.Create<float>(b);
            Vector512<float> l = y + x - c0, k = y - x - c1, s = z - c2;
            l = Fma(l * l, l, b0);
            k = Fma(k * k, k, b1);
            s = Fma(s * s, s, b2);
            Fma(m2, s, Fma(m1, k, m0 * l)).CopyTo(r);
            Fma(m5, s, Fma(m4, k, m3 * l)).CopyTo(g);
            Fma(m8, s, Fma(m7, k, m6 * l)).CopyTo(b);
            r = r[16..];
            g = g[16..];
            b = b[16..];
        }
    }

    internal static void YCbCrToRgb(Span<float> cb, Span<float> y, Span<float> cr)
    {
        while (cb.Length >= 16)
        {
            Vector512<float> u = Vector512.Create<float>(cb), l = Vector512.Create<float>(y) + V(128f / 255), v = Vector512.Create<float>(cr);
            Fma(V(1.402f), v, l).CopyTo(cb);
            Fma(V(-0.299f * 1.402f / 0.587f), v, Fma(V(-0.114f * 1.772f / 0.587f), u, l)).CopyTo(y);
            Fma(V(1.772f), u, l).CopyTo(cr);
            cb = cb[16..];
            y = y[16..];
            cr = cr[16..];
        }
    }

    /// <summary>Lets a foreach visit three spans.</summary>
    private ref struct Rows(Span<float> a, Span<float> b, Span<float> c)
    {
        private readonly Span<float> _a = a, _b = b, _c = c;
        private int _index = -1;
        public readonly Rows GetEnumerator() => this;
        public bool MoveNext() => ++_index < 3;
        public readonly Span<float> Current => _index == 0 ? _a : _index == 1 ? _b : _c;
    }
}

/// <summary>OutputEncodingInfo: the encoding decoded samples get, and the way there from XYB.</summary>
internal sealed class JxlOutputColor
{
    internal readonly JxlColorEncoding Encoding;
    internal readonly bool IsOriginal;
    internal readonly float[] Matrix = [], Biases, BiasRoots = new float[3], Luminances = [0.2126f, 0.7152f, 0.0722f];
    internal readonly float InverseGamma = 1, HlgExponent;

    /// <param name="preferred">The encoding the application asks for; ignored where the original ignores it.</param>
    internal JxlOutputColor(JxlMetadata m, JxlColorEncoding? preferred)
    {
        Encoding = m.IsXyb && !IsPossible(m.Color) ? JxlColorEncoding.Create(m.Color.IsGray, linear: true) : m.Color;
        if (preferred is not null && m.IsXyb && IsPossible(preferred)) Encoding = preferred;
        JxlColorEncoding e = Encoding;
        IsOriginal = m.Color.WantsIcc == e.WantsIcc && m.Color.IsSameSpace(e);
        Biases = m.OpsinBiases;
        for (int i = 0; i < 3; i++) BiasRoots[i] = MathF.Cbrt(Biases[i]);
        if (!m.IsXyb) return;

        float[] matrix = m.InverseMatrix;
        if (!e.IsGray && (e.Primaries != JxlPrimaries.Srgb || e.WhitePoint != JxlWhitePoint.D65))
        {
            JxlColorEncoding srgb = JxlColorEncoding.Create(gray: false, linear: false);
            float[] fromSrgb = JxlColor.PrimariesToXyzD50(srgb.PrimariesXy, (float)srgb.White.X, (float)srgb.White.Y);
            float wx = (float)e.White.X, wy = (float)e.White.Y;
            float[] toXyz = JxlColor.PrimariesToXyz(e.PrimariesXy, wx, wy);
            Luminances = toXyz[3..6];
            float[] fromD50 = JxlColor.Invert(JxlColor.Multiply(JxlColor.AdaptToD50(wx, wy), toXyz));
            matrix = JxlColor.Multiply(JxlColor.Multiply(fromD50, fromSrgb), matrix);
        }
        if (e.IsGray) matrix = JxlColor.Multiply([.. Luminances, .. Luminances, .. Luminances], matrix);
        float target = e.GammaUnits == 0 && e.Transfer == JxlTransfer.Pq ? 10000 : m.IntensityTarget;
        Matrix = new float[9];
        for (int i = 0; i < 9; i++) Matrix[i] = matrix[i] * (255f / target);
        InverseGamma = e.GammaUnits != 0 ? (float)e.Gamma : e.Transfer == JxlTransfer.Dci ? 1f / 2.6f : 1f;
        float exponent = 1 / 1.2f * MathF.Pow(1.111f, -MathF.Log2(m.IntensityTarget / 1000f)) - 1;
        HlgExponent = Math.Abs(exponent) > 0.01f ? exponent : 0;
    }

    /// <summary>CanOutputToColorEncoding().</summary>
    private static bool IsPossible(JxlColorEncoding c)
        => !c.WantsIcc && c.Space is JxlColorSpace.Rgb or JxlColorSpace.Gray && !(c.GammaUnits == 0 && c.Transfer == JxlTransfer.Unknown)
            && !(c.IsGray && c.WhitePoint != JxlWhitePoint.D65);
}

/// <summary>ColorCorrelationMap: how much of Y is in X and B.</summary>
internal sealed class JxlCorrelation
{
    internal const int DefaultFactor = 84;
    internal float Scale = 1f / DefaultFactor, BaseX, BaseB = 1;
    internal int DcX, DcB;

    internal float X(int factor) => BaseX + factor * Scale;
    internal float B(int factor) => BaseB + factor * Scale;

    internal static JxlCorrelation Read(ref JxlBitReader br)
    {
        JxlCorrelation c = new();
        if (br.Bool()) return c;
        c.Scale = 1f / br.U32(DefaultFactor, 0, 256, 0, 2, 8, 258, 16);
        c.BaseX = br.F16();
        c.BaseB = br.F16();
        if (Math.Abs(c.BaseX) > 4 || Math.Abs(c.BaseB) > 4) throw CoderSupport.Corrupt("color correlation");
        c.DcX = (int)br.Read(8) - 128;
        c.DcB = (int)br.Read(8) - 128;
        return c;
    }
}
