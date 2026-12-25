// The files in this folder are a port of the parts of Little CMS 2.14 that ImageMagick uses for -profile.
//
// Little CMS, Copyright (c) 1998-2020 Marti Maria Saguer
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to
// whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
// Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System.Runtime.Intrinsics;

namespace MagickSharp.Icc;

internal readonly record struct Xyz(double X, double Y, double Z)
{
    public static readonly Xyz D50 = new(0.9642, 1.0, 0.8249);

    /// <summary>cmsPERCEPTUAL_BLACK: the black of the version 4 perceptual intents.</summary>
    public static readonly Xyz PerceptualBlack = new(0.00336, 0.0034731, 0.00287);

    /// <summary>cmsLab2XYZ() for D50.</summary>
    public static Xyz FromLab(double l, double a, double b)
    {
        double y = (l + 16.0) / 116.0, x = y + 0.002 * a, z = y - 0.005 * b;
        return new(Cube(x) * D50.X, Cube(y) * D50.Y, Cube(z) * D50.Z);

        static double Cube(double t) => t <= 24.0 / 116.0 ? 108.0 / 841.0 * (t - 16.0 / 116.0) : t * t * t;
    }

    /// <summary>L* of cmsXYZ2Lab() for D50.</summary>
    public (double L, double A, double B) ToLab()
    {
        double x = Root(X / D50.X), y = Root(Y / D50.Y), z = Root(Z / D50.Z);
        return (116.0 * y - 16.0, 500.0 * (x - y), 200.0 * (y - z));

        static double Root(double t) => t <= 24.0 / 116.0 * (24.0 / 116.0) * (24.0 / 116.0) ? 841.0 / 108.0 * t + 16.0 / 116.0 : Math.Cbrt(t);
    }
}

/// <summary>A 3x3 matrix by rows.</summary>
internal readonly record struct Matrix3(double M00, double M01, double M02, double M10, double M11, double M12, double M20, double M21, double M22)
{
    private const double SmallestDeterminant = 0.0001;
    public static readonly Matrix3 Identity = Diagonal(1, 1, 1);
    private static readonly Matrix3 Bradford = new(0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296);

    public static Matrix3 Diagonal(double x, double y, double z) => new(x, 0, 0, 0, y, 0, 0, 0, z);

    public double[] ToArray() => [M00, M01, M02, M10, M11, M12, M20, M21, M22];

    public static Matrix3 FromArray(ReadOnlySpan<double> m) => new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);

    public Matrix3 Scale(double k) => new(M00 * k, M01 * k, M02 * k, M10 * k, M11 * k, M12 * k, M20 * k, M21 * k, M22 * k);

    /// <summary>_cmsMAT3per()</summary>
    public static Matrix3 operator *(in Matrix3 a, in Matrix3 b) => new(
        a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20, a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21, a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
        a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20, a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21, a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
        a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20, a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21, a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22);

    public static Xyz operator *(in Matrix3 a, in Xyz v) => new(
        a.M00 * v.X + a.M01 * v.Y + a.M02 * v.Z, a.M10 * v.X + a.M11 * v.Y + a.M12 * v.Z, a.M20 * v.X + a.M21 * v.Y + a.M22 * v.Z);

    /// <summary>_cmsMAT3inverse(); null when singular.</summary>
    public Matrix3? Invert()
    {
        double c0 = M11 * M22 - M12 * M21, c1 = -M10 * M22 + M12 * M20, c2 = M10 * M21 - M11 * M20;
        double det = M00 * c0 + M01 * c1 + M02 * c2;
        if (!(Math.Abs(det) >= SmallestDeterminant)) return null;
        return new(c0 / det, (M02 * M21 - M01 * M22) / det, (M01 * M12 - M02 * M11) / det,
            c1 / det, (M00 * M22 - M02 * M20) / det, (M02 * M10 - M00 * M12) / det,
            c2 / det, (M01 * M20 - M00 * M21) / det, (M00 * M11 - M01 * M10) / det);
    }

    public bool IsIdentity(double tolerance)
    {
        double[] a = ToArray(), i = Identity.ToArray();
        for (int k = 0; k < 9; k++) if (!(Math.Abs(i[k] - a[k]) < tolerance)) return false;
        return true;
    }

    /// <summary>_cmsAdaptationMatrix(): Bradford adaptation from one white to another.</summary>
    public static Matrix3? Adaptation(in Xyz from, in Xyz to)
    {
        if (Bradford.Invert() is not { } inverse) return null;
        Xyz s = Bradford * from, d = Bradford * to;
        return inverse * (Diagonal(d.X / s.X, d.Y / s.Y, d.Z / s.Z) * Bradford);
    }
}

/// <summary>The fixed-point conversions of lcms2_internal.h.</summary>
internal static class IccFixed
{
    /// <summary>2^36 * 1.5: adding it leaves a double's low bits as 16.16 fixed point.</summary>
    private const double FloorMagic = 68719476736.0 * 1.5;

    /// <summary>_cmsQuickSaturateWord(): rounds to 16 bits. Its floor sees 16 fraction bits only.</summary>
    public static ushort Saturate(double d)
    {
        d += 0.5;
        if (!(d > 0)) return 0;
        if (d >= 65535.0) return 0xffff;
        return (ushort)(((int)BitConverter.DoubleToInt64Bits(d - 32767.0 + FloorMagic) >> 16) + 32767);
    }

    /// <summary>Converts samples from 0..1 to 16 bits, as <see cref="Saturate"/> does. Both lengths are multiples of 16.</summary>
    public static void ToWords(ReadOnlySpan<float> s, Span<int> d)
    {
        Vector512<double> scale = Vector512.Create(65535.0), half = Vector512.Create(0.5);
        Vector512<double> bias = Vector512.Create(32767.0), magic = Vector512.Create(FloorMagic);
        for (; s.Length >= 16 && d.Length >= 16; s = s[16..], d = d[16..])
        {
            (Vector512<double> a, Vector512<double> b) = Vector512.Widen(Vector512.Create(s));
            Vector512<int> v = Vector512.Narrow(Bits(a), Bits(b));
            // The mask turns the overflow at 65535 into the right value.
            ((Vector512.ShiftRightArithmetic(v, 16) + Vector512.Create(32767)) & Vector512.Create(0xffff)).CopyTo(d);
        }

        Vector512<long> Bits(Vector512<double> v)
        {
            v = v * scale + half;
            // NaN compares false and becomes 0.
            v = Vector512.ConditionalSelect(Vector512.GreaterThan(v, Vector512<double>.Zero), v, Vector512<double>.Zero);
            v = Vector512.Min(v, scale);
            return (v - bias + magic).AsInt64();
        }
    }

    /// <summary>_cmsToFixedDomain(): from units of 1/65535 to units of 1/65536.</summary>
    public static int ToFixedDomain(int a) => a + (a + 0x7fff) / 0xffff;
}
