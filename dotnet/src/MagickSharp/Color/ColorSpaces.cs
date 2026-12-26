using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>Conversion parameters taken from image artifacts and properties.</summary>
internal readonly record struct ColorspaceParameters(double WhiteX, double WhiteY, double WhiteZ, double WhiteLuminance)
{
    /// <summary>D65, 10000 cd/m2.</summary>
    public static ColorspaceParameters Default => new(0.95047, 1.0, 1.08883, 10000.0);

    public static ColorspaceParameters For(Image image)
    {
        ColorspaceParameters p = Default;
        if (image.Attributes.Artifacts.TryGetValue("color:illuminant", out string? name))
        {
            (double X, double Z)? white = name.ToUpperInvariant() switch
            {
                "A" => (1.09850, 0.35585),
                "B" => (0.99072, 0.85223),
                "C" => (0.98074, 1.18232),
                "D50" => (0.96422, 0.82521),
                "D55" => (0.95682, 0.92149),
                "D65" => (0.95047, 1.08883),
                "D75" => (0.94972, 1.22638),
                "E" => (1.00000, 1.00000),
                "F2" => (0.99186, 0.67393),
                "F7" => (0.95041, 1.08747),
                "F11" => (1.00962, 0.64350),
                _ => null,
            };
            if (white is { } w) p = p with { WhiteX = w.X, WhiteZ = w.Z };
        }
        if (image.Attributes.Properties.TryGetValue("white-luminance", out string? text))
        {
            double luminance = OptionParser.Number(text);
            if (double.IsFinite(luminance) && luminance > 0.0) p = p with { WhiteLuminance = luminance };
        }
        return p;
    }
}

/// <summary>
/// A colorspace reached from sRGB by a formula (ConvertRGBToGeneric and ConvertGenericToRGB). RGB values are quanta, the
/// other side is normalised to 0..1, exactly as in colorspace-private.h.
/// </summary>
internal interface IColorspace
{
    static abstract void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z);
    static abstract void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z);
}

internal readonly struct FromRgbKernel<T>(ColorspaceParameters parameters) : IPixelKernel where T : struct, IColorspace
{
    public static bool UsesAlpha => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
    {
        T.FromRgb(parameters, ref r, ref g, ref b);
        r *= 65535.0;
        g *= 65535.0;
        b *= 65535.0;
    }
}

internal readonly struct ToRgbKernel<T>(ColorspaceParameters parameters) : IPixelKernel where T : struct, IColorspace
{
    public static bool UsesAlpha => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Invoke(ref V x, ref V y, ref V z, ref V k, ref V a)
    {
        x *= Quantum.Scale;
        y *= Quantum.Scale;
        z *= Quantum.Scale;
        T.ToRgb(parameters, ref x, ref y, ref z);
    }
}

/// <summary>Formulas shared by several colorspaces.</summary>
internal static class ColorFormulas
{
    public const double CieEpsilon = 216.0 / 24389.0;
    public const double CieK = 24389.0 / 27.0;

    public static V C(double v) => Vector512.Create(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Max3(V a, V b, V c) => Vector512.MaxNative(a, Vector512.MaxNative(b, c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Min3(V a, V b, V c) => Vector512.MinNative(a, Vector512.MinNative(b, c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V NearZero(V v) => Vector512.LessThan(Vector512.Abs(v), C(Quantum.Epsilon));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Luma601(V r, V g, V b) => Dot(r, g, b, 0.298839, 0.586811, 0.114350);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RgbToXyz(ref V r, ref V g, ref V b)
    {
        V x = Decode(r) * Quantum.Scale, y = Decode(g) * Quantum.Scale, z = Decode(b) * Quantum.Scale;
        r = Dot(x, y, z, 0.4123955889674142161, 0.3575834307637148171, 0.1804926473817015735);
        g = Dot(x, y, z, 0.2125862307855955516, 0.7151703037034108499, 0.07220049864333622685);
        b = Dot(x, y, z, 0.01929721549174694484, 0.1191838645808485318, 0.9504971251315797660);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void XyzToRgb(ref V x, ref V y, ref V z)
    {
        V r = Dot(x, y, z, 3.240969941904521, -1.537383177570093, -0.498610760293);
        V g = Dot(x, y, z, -0.96924363628087, 1.87596750150772, 0.041555057407175);
        V b = Dot(x, y, z, 0.055630079696993, -0.20397695888897, 1.056971514242878);
        x = Encode(r * 65535.0);
        y = Encode(g * 65535.0);
        z = Encode(b * 65535.0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DecodeUnit(ref V r, ref V g, ref V b)
    {
        r = Decode(r * 65535.0) * Quantum.Scale;
        g = Decode(g * 65535.0) * Quantum.Scale;
        b = Decode(b * 65535.0) * Quantum.Scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EncodeUnit(ref V r, ref V g, ref V b)
    {
        r = Encode(r * 65535.0) * Quantum.Scale;
        g = Encode(g * 65535.0) * Quantum.Scale;
        b = Encode(b * 65535.0) * Quantum.Scale;
    }

    /// <summary>
    /// Assigns major/second/minor components by hue sextant. Sextants outside 0..5 (NaN, or 6 after rounding) use the
    /// first, like the C switch default.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Sextant(V h, V c, V x, V zero, out V r, out V g, out V b)
    {
        V s1 = Vector512.Equals(h, C(1)), s2 = Vector512.Equals(h, C(2)), s3 = Vector512.Equals(h, C(3));
        V s4 = Vector512.Equals(h, C(4)), s5 = Vector512.Equals(h, C(5));
        r = Select(s2 | s3, zero, Select(s1 | s4, x, c));
        g = Select(s4 | s5, zero, Select(s1 | s2, c, x));
        b = Select(s3 | s4, c, Select(s2 | s5, x, zero));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Turn(V angle)
    {
        V h = angle * (0.5 / Math.PI);
        return Select(Vector512.LessThan(h, V.Zero), h + V.One, h);
    }

    /// <summary>ConvertRGBToHCL: also the first step of HCLp, which is identical.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RgbToHcl(ref V r, ref V g, ref V b)
    {
        V max = Max3(r, g, b), c = max - Min3(r, g, b), rc = V.One / c;
        V h0 = Fma(g - b, rc, C(6));
        h0 = Select(Vector512.GreaterThanOrEqual(h0, C(6)), h0 - C(6), h0);
        V h = Select(NearZero(b - max), Fma(r - g, rc, C(4)), V.Zero);
        h = Select(NearZero(g - max), Fma(b - r, rc, C(2)), h);
        h = Select(NearZero(r - max), h0, h);
        h = Select(NearZero(c), V.Zero, h);
        V luma = Luma601(r, g, b);
        r = h * (1.0 / 6.0);
        g = c * Quantum.Scale;
        b = luma * Quantum.Scale;
    }

    /// <summary>The hue sextant part of ConvertHCLToRGB and ConvertHCLpToRGB, before scaling.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HclToRgb(V hue, V c, V luma, out V r, out V g, out V b, out V m)
    {
        V h = (hue - Vector512.Floor(hue)) * 6.0;
        V x = c * (V.One - Vector512.Abs(h - Vector512.Floor(h * 0.5) * 2.0 - V.One));
        Sextant(Vector512.Floor(h), c, x, V.Zero, out r, out g, out b);
        // hue rounds up to a full turn (or is NaN): C leaves the components at zero.
        V valid = Vector512.LessThan(h, C(6));
        r &= valid;
        g &= valid;
        b &= valid;
        m = luma - Luma601(r, g, b);
    }

    /// <summary>Hue shared by HSL and HSV, from normalised components.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V HslHue(V r, V g, V b, V max, V c)
    {
        V rc = V.One / c;
        V h = Fma(r - g, rc, C(4));
        h = Select(NearZero(max - g), Fma(b - r, rc, C(2)), h);
        V red = Fma(g - b, rc, Select(Vector512.LessThan(g, b), C(6), V.Zero));
        h = Select(NearZero(max - r), red, h);
        return Select(Vector512.LessThanOrEqual(c, V.Zero), V.Zero, h * (60.0 / 360.0));
    }

    /// <summary>Common tail of ConvertHSLToRGB and ConvertHSVToRGB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HslToRgb(V hue, V c, V min, out V r, out V g, out V b)
    {
        V h = hue * 360.0;
        h -= Vector512.Floor(h / 360.0) * 360.0;
        h /= 60.0;
        V x = c * (V.One - Vector512.Abs(h - Vector512.Floor(h * 0.5) * 2.0 - V.One));
        Sextant(Vector512.Floor(h), min + c, min + x, min, out r, out g, out b);
        r *= 65535.0;
        g *= 65535.0;
        b *= 65535.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V LabCurve(V t)
        => Select(Vector512.GreaterThan(t, C(CieEpsilon)), Cbrt(t), Fma(t, CieK / 116.0, C(16.0 / 116.0)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V LabInverse(V t)
    {
        V cube = t * t * t;
        return Select(Vector512.GreaterThan(cube, C(CieEpsilon)), cube, Fma(t, 116.0 / CieK, C(-16.0 / CieK)));
    }

    /// <summary>ConvertLabToXYZ on L 0..100 and unscaled a, b.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LabToXyz(in ColorspaceParameters p, ref V l, ref V a, ref V b)
    {
        V y = (l + C(16)) / 116.0;
        V x = y + a / 500.0, z = y - b / 200.0;
        y = Select(Vector512.GreaterThan(l, C(CieK * CieEpsilon)), y * y * y, l / CieK);
        l = LabInverse(x) * p.WhiteX;
        a = y * p.WhiteY;
        b = LabInverse(z) * p.WhiteZ;
    }

    /// <summary>ConvertXYZToLuv up to unscaled L, u, v.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void XyzToLuv(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        V t = y / p.WhiteY;
        V l = Select(Vector512.GreaterThan(t, C(CieEpsilon)), Fma(Cbrt(t), 116.0, C(-16)), t * CieK);
        V alpha = SafeReciprocal(Dot(x, y, z, 1.0, 15.0, 3.0));
        double white = p.WhiteX + 15.0 * p.WhiteY + 3.0 * p.WhiteZ;
        V u = l * 13.0 * (alpha * x * 4.0 - C(4.0 * p.WhiteX / white));
        V v = l * 13.0 * (alpha * y * 9.0 - C(9.0 * p.WhiteY / white));
        (x, y, z) = (l, u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LuvToXyz(in ColorspaceParameters p, ref V l, ref V u, ref V v)
    {
        double white = p.WhiteX + 15.0 * p.WhiteY + 3.0 * p.WhiteZ;
        V t = (l + C(16)) / 116.0;
        V y = Select(Vector512.GreaterThan(l, C(CieK * CieEpsilon)), t * t * t, l / CieK);
        V a = (l * 52.0 * SafeReciprocal(Fma(l, 13.0 * (4.0 * p.WhiteX / white), u)) - V.One) / 3.0;
        V gamma = SafeReciprocal(a - C(-1.0 / 3.0));
        V d = y * (l * 39.0 * SafeReciprocal(Fma(l, 13.0 * (9.0 * p.WhiteY / white), v)) - C(5));
        V x = gamma * Fma(y, 5.0, d);
        l = x;
        u = y;
        v = x * a - y * 5.0;
    }
}

internal readonly struct Cmy : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        V range = Vector512.Create(65535.0);
        x = (range - x) * Quantum.Scale;
        y = (range - y) * Quantum.Scale;
        z = (range - z) * Quantum.Scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        x = (V.One - x) * 65535.0;
        y = (V.One - y) * 65535.0;
        z = (V.One - z) * 65535.0;
    }
}

internal readonly struct Hcl : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z) => ColorFormulas.RgbToHcl(ref x, ref y, ref z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.HclToRgb(x, y, z, out V r, out V g, out V b, out V m);
        x = (r + m) * 65535.0;
        y = (g + m) * 65535.0;
        z = (b + m) * 65535.0;
    }
}

internal readonly struct Hclp : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z) => ColorFormulas.RgbToHcl(ref x, ref y, ref z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        V c = y, luma = z;
        ColorFormulas.HclToRgb(x, c, luma, out V r, out V g, out V b, out V m);
        V under = Vector512.LessThan(m, V.Zero), over = Vector512.AndNot(Vector512.GreaterThan(m + c, V.One), under);
        V zOver = (V.One - luma) / (m + c - luma);
        V scale = Select(under, luma / (luma - m), Select(over, zOver, V.One));
        m = Select(under, V.Zero, Select(over, V.One - zOver * c, m));
        x = Fma(scale, r, m) * 65535.0;
        y = Fma(scale, g, m) * 65535.0;
        z = Fma(scale, b, m) * 65535.0;
    }
}

internal readonly struct Hsb : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        V max = ColorFormulas.Max3(r, g, b), delta = max - ColorFormulas.Min3(r, g, b), rd = V.One / delta;
        V h = Fma(r - g, rd, Vector512.Create(4.0));
        h = Select(ColorFormulas.NearZero(g - max), Fma(b - r, rd, Vector512.Create(2.0)), h);
        h = Select(ColorFormulas.NearZero(r - max), (g - b) * rd, h);
        h *= 1.0 / 6.0;
        h = Select(Vector512.LessThan(h, V.Zero), h + V.One, h);
        V black = ColorFormulas.NearZero(max);
        r = Vector512.AndNot(h, black | ColorFormulas.NearZero(delta));
        g = Vector512.AndNot(delta / max, black);
        b = Vector512.AndNot(max * Quantum.Scale, black);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters _, ref V hue, ref V saturation, ref V brightness)
    {
        V v = brightness * 65535.0;
        V h = (hue - Vector512.Floor(hue)) * 6.0, i = Vector512.Floor(h), f = h - i;
        V p = v * (V.One - saturation), q = v * (V.One - saturation * f), t = v * (V.One - saturation * (V.One - f));
        // Even sextants use t as the middle component, odd ones q.
        V odd = Vector512.Equals(i, V.One) | Vector512.Equals(i, Vector512.Create(3.0)) | Vector512.Equals(i, Vector512.Create(5.0));
        ColorFormulas.Sextant(i, v, Select(odd, q, t), p, out V r, out V g, out V b);
        V gray = ColorFormulas.NearZero(saturation);
        hue = Select(gray, v, r);
        saturation = Select(gray, v, g);
        brightness = Select(gray, v, b);
    }
}

internal readonly struct Hsi : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        // The hue of gray pixels is pure rounding residue in C: this follows the compiled code, which fuses one product.
        V alpha = (Fma(r, 2.0 * Quantum.Scale, g * -Quantum.Scale) - b * Quantum.Scale) * 0.5;
        r *= Quantum.Scale;
        g *= Quantum.Scale;
        b *= Quantum.Scale;
        V i = (r + g + b) / 3.0;
        V s = V.One - ColorFormulas.Min3(r, g, b) / i;
        V beta = (g - b) * 0.8660254037844385;
        V h = ColorFormulas.Turn(Atan2(beta, alpha));
        V dark = Vector512.LessThanOrEqual(i, V.Zero);
        r = Vector512.AndNot(h, dark);
        g = Vector512.AndNot(s, dark);
        b = i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V hue, ref V saturation, ref V intensity)
    {
        V i = intensity;
        V h = hue * 360.0;
        h -= Vector512.Floor(h / 360.0) * 360.0;
        V first = Vector512.LessThan(h, Vector512.Create(120.0)), second = Vector512.LessThan(h, Vector512.Create(240.0));
        h = Select(first, h, Select(second, h - Vector512.Create(120.0), h - Vector512.Create(240.0)));
        V low = i * (V.One - saturation);
        V ratio = Vector512.Cos(h * (Math.PI / 180.0)) / Vector512.Cos((Vector512.Create(60.0) - h) * (Math.PI / 180.0));
        V high = i * Fma(saturation, ratio, V.One);
        V rest = i * 3.0 - high - low;
        hue = Select(first, high, Select(second, low, rest)) * 65535.0;
        saturation = Select(first, rest, Select(second, high, low)) * 65535.0;
        intensity = Select(first, low, Select(second, rest, high)) * 65535.0;
    }
}

internal readonly struct Hsl : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        r *= Quantum.Scale;
        g *= Quantum.Scale;
        b *= Quantum.Scale;
        V max = ColorFormulas.Max3(r, g, b), min = ColorFormulas.Min3(r, g, b), c = max - min;
        V l = (max + min) * 0.5;
        V h = ColorFormulas.HslHue(r, g, b, max, c);
        V twice = l * 2.0;
        V s = c * SafeReciprocal(Select(Vector512.LessThanOrEqual(l, Vector512.Create(0.5)), twice, Vector512.Create(2.0) - twice));
        r = h;
        g = Vector512.AndNot(s, Vector512.LessThanOrEqual(c, V.Zero));
        b = l;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V h, ref V s, ref V l)
    {
        V twice = l * 2.0;
        V c = Select(Vector512.LessThanOrEqual(l, Vector512.Create(0.5)), twice, Vector512.Create(2.0) - twice) * s;
        ColorFormulas.HslToRgb(h, c, l - c * 0.5, out h, out s, out l);
    }
}

internal readonly struct Hsv : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        r *= Quantum.Scale;
        g *= Quantum.Scale;
        b *= Quantum.Scale;
        V max = ColorFormulas.Max3(r, g, b), c = max - ColorFormulas.Min3(r, g, b);
        r = ColorFormulas.HslHue(r, g, b, max, c);
        g = Vector512.AndNot(c * SafeReciprocal(max), Vector512.LessThanOrEqual(c, V.Zero));
        b = max;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V h, ref V s, ref V v)
    {
        V c = v * s;
        ColorFormulas.HslToRgb(h, c, v - c, out h, out s, out v);
    }
}

internal readonly struct Hwb : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters _, ref V r, ref V g, ref V b)
    {
        V w = ColorFormulas.Min3(r, g, b), v = ColorFormulas.Max3(r, g, b);
        V minRed = ColorFormulas.NearZero(r - w), minGreen = ColorFormulas.NearZero(g - w);
        V f = Select(minRed, g - b, Select(minGreen, b - r, r - g));
        V p = Select(minRed, Vector512.Create(3.0), Select(minGreen, Vector512.Create(5.0), V.One));
        V hue = (p - f / (v - w)) / 6.0;
        r = Select(ColorFormulas.NearZero(v - w), Vector512.Create(-1.0), hue);
        g = w * Quantum.Scale;
        b = V.One - v * Quantum.Scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V hue, ref V whiteness, ref V blackness)
    {
        V v = V.One - blackness, w = whiteness;
        V h = hue * 6.0, i = Vector512.Floor(h), f = h - i;
        V odd = Vector512.Equals(i - Vector512.Floor(i * 0.5) * 2.0, V.One);
        f = Select(odd, V.One - f, f);
        V n = Fma(f, v - w, w);
        ColorFormulas.Sextant(i, v, n, w, out V r, out V g, out V b);
        V gray = ColorFormulas.NearZero(hue + V.One);
        hue = Select(gray, v, r) * 65535.0;
        whiteness = Select(gray, v, g) * 65535.0;
        blackness = Select(gray, v, b) * 65535.0;
    }
}

internal readonly struct Xyz : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z) => ColorFormulas.RgbToXyz(ref x, ref y, ref z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z) => ColorFormulas.XyzToRgb(ref x, ref y, ref z);
}

internal readonly struct Xyy : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        V gamma = SafeReciprocal(x + y + z);
        (x, y, z) = (gamma * x, gamma * y, y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        V gamma = SafeReciprocal(y) * z;
        (x, y, z) = (gamma * x, z, gamma * (V.One - x - y));
        ColorFormulas.XyzToRgb(ref x, ref y, ref z);
    }
}

/// <summary>LMS and CAT02LMS: the C matrices are the same.</summary>
internal readonly struct Lms : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        V l = Dot(x, y, z, 0.7328, 0.4296, -0.1624), m = Dot(x, y, z, -0.7036, 1.6975, 0.0061), s = Dot(x, y, z, 0.0030, 0.0136, 0.9834);
        (x, y, z) = (l, m, s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V m, ref V s)
    {
        V x = Dot(l, m, s, 1.096123820835514, -0.278869000218287, 0.182745179382773);
        V y = Dot(l, m, s, 0.454369041975359, 0.473533154307412, 0.072097803717229);
        V z = Dot(l, m, s, -0.009627608738429, -0.005698031216113, 1.015325639954543);
        (l, m, s) = (x, y, z);
        ColorFormulas.XyzToRgb(ref l, ref m, ref s);
    }
}

internal readonly struct Lab : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FromXyz(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        V fx = ColorFormulas.LabCurve(x / p.WhiteX), fy = ColorFormulas.LabCurve(y / p.WhiteY), fz = ColorFormulas.LabCurve(z / p.WhiteZ);
        x = Fma(fy, 116.0, Vector512.Create(-16.0)) / 100.0;
        y = (fx - fy) * 500.0 / 255.0 + Vector512.Create(0.5);
        z = (fy - fz) * 200.0 / 255.0 + Vector512.Create(0.5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        FromXyz(p, ref x, ref y, ref z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V a, ref V b)
    {
        l *= 100.0;
        a = (a - Vector512.Create(0.5)) * 255.0;
        b = (b - Vector512.Create(0.5)) * 255.0;
        ColorFormulas.LabToXyz(p, ref l, ref a, ref b);
        ColorFormulas.XyzToRgb(ref l, ref a, ref b);
    }
}

/// <summary>LCHab, and LCH which is an alias of it.</summary>
internal readonly struct LchAb : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        Lab.FromXyz(p, ref x, ref y, ref z);
        V a = y - Vector512.Create(0.5), b = z - Vector512.Create(0.5);
        y = Vector512.Sqrt(Fma(a, a, b * b)) + Vector512.Create(0.5);
        z = ColorFormulas.Turn(Atan2(b, a));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V c, ref V h)
    {
        (V sin, V cos) = Vector512.SinCos(h * (2.0 * Math.PI));
        l *= 100.0;
        c = (c - Vector512.Create(0.5)) * 255.0;
        h = c * sin;
        c *= cos;
        ColorFormulas.LabToXyz(p, ref l, ref c, ref h);
        ColorFormulas.XyzToRgb(ref l, ref c, ref h);
    }
}

internal readonly struct Luv : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        ColorFormulas.XyzToLuv(p, ref x, ref y, ref z);
        x /= 100.0;
        y = (y + Vector512.Create(134.0)) / 354.0;
        z = (z + Vector512.Create(140.0)) / 262.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V u, ref V v)
    {
        l *= 100.0;
        u = Fma(u, 354.0, Vector512.Create(-134.0));
        v = Fma(v, 262.0, Vector512.Create(-140.0));
        ColorFormulas.LuvToXyz(p, ref l, ref u, ref v);
        ColorFormulas.XyzToRgb(ref l, ref u, ref v);
    }
}

internal readonly struct LchUv : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        Luv.FromRgb(p, ref x, ref y, ref z);
        // C goes through the packed u and v, whose rounding decides the hue of gray pixels.
        V u = Fma(y, 354.0, Vector512.Create(-134.0)), v = Fma(z, 262.0, Vector512.Create(-140.0));
        y = Vector512.Sqrt(Fma(u, u, v * v)) / 255.0 + Vector512.Create(0.5);
        z = ColorFormulas.Turn(Atan2(v, u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V c, ref V h)
    {
        (V sin, V cos) = Vector512.SinCos(h * (2.0 * Math.PI));
        l *= 100.0;
        c = (c - Vector512.Create(0.5)) * 255.0;
        h = c * sin;
        c *= cos;
        ColorFormulas.LuvToXyz(p, ref l, ref c, ref h);
        ColorFormulas.XyzToRgb(ref l, ref c, ref h);
    }
}

internal readonly struct Adobe98 : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        V r = Dot(x, y, z, 2.041587903810746500, -0.56500697427885960, -0.34473135077832956);
        V g = Dot(x, y, z, -0.969243636280879500, 1.87596750150772020, 0.04155505740717557);
        V b = Dot(x, y, z, 0.013444280632031142, -0.11836239223101838, 1.01517499439120540);
        (x, y, z) = (r, g, b);
        ColorFormulas.EncodeUnit(ref x, ref y, ref z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        ColorFormulas.DecodeUnit(ref r, ref g, ref b);
        V x = Dot(r, g, b, 0.57666904291013050, 0.18555823790654630, 0.18822864623499470);
        V y = Dot(r, g, b, 0.29734497525053605, 0.62736356625546610, 0.07529145849399788);
        V z = Dot(r, g, b, 0.02703136138641234, 0.07068885253582723, 0.99133753683763880);
        (r, g, b) = (x, y, z);
        ColorFormulas.XyzToRgb(ref r, ref g, ref b);
    }
}

internal readonly struct DisplayP3 : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        V r = Dot(x, y, z, 2.49349691194142500, -0.93138361791912390, -0.402710784450716840);
        V g = Dot(x, y, z, -0.82948896956157470, 1.76266406031834630, 0.023624685841943577);
        V b = Dot(x, y, z, 0.03584583024378447, -0.07617238926804182, 0.956884524007687200);
        (x, y, z) = (r, g, b);
        ColorFormulas.EncodeUnit(ref x, ref y, ref z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        ColorFormulas.DecodeUnit(ref r, ref g, ref b);
        V x = Dot(r, g, b, 0.4865709486482162, 0.26566769316909306, 0.1982172852343625);
        V y = Dot(r, g, b, 0.2289745640697488, 0.69173852183650640, 0.0792869140937450);
        V z = Dot(r, g, b, 0.0, 0.04511338185890264, 1.0439443689009760);
        (r, g, b) = (x, y, z);
        ColorFormulas.XyzToRgb(ref r, ref g, ref b);
    }
}

internal readonly struct ProPhoto : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        V r = Dot(x, y, z, 1.3457989731028281, -0.25558010007997534, -0.05110628506753401);
        V g = Dot(x, y, z, -0.5446224939028347, 1.50823274131327810, 0.02053603239147973);
        V b = z * 1.21196754563894540;
        (x, y, z) = (r, g, b);
        ColorFormulas.EncodeUnit(ref x, ref y, ref z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        ColorFormulas.DecodeUnit(ref r, ref g, ref b);
        V x = Dot(r, g, b, 0.7977604896723027, 0.13518583717574031, 0.03134934958152480000);
        V y = Dot(r, g, b, 0.2880711282292934, 0.71184321781010140, 0.00008565396060525902);
        V z = b * 0.82510460251046010000;
        (r, g, b) = (x, y, z);
        ColorFormulas.XyzToRgb(ref r, ref g, ref b);
    }
}

internal readonly struct Jzazbz : IColorspace
{
    private const double B = 1.15, G = 0.66, C1 = 3424.0 / 4096.0, C2 = 2413.0 / 128.0, C3 = 2392.0 / 128.0;
    private const double N = 2610.0 / 16384.0, P = 1.7 * 2523.0 / 32.0, D = -0.56, D0 = 1.6295499532821566e-11;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Compress(V v, double white)
    {
        V g = Pow(v * white, N);
        return Pow(Fma(g, C2, Vector512.Create(C1)) / Fma(g, C3, V.One), P);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Expand(V v, double white)
    {
        V g = Pow(v, 1.0 / P);
        return Pow((g - Vector512.Create(C1)) / Fma(g, -C3, Vector512.Create(C2)), 1.0 / N) * white;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V OrDefault(V v, double fallback) => Select(Vector512.Equals(v, v), v, Vector512.Create(fallback));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        ColorFormulas.RgbToXyz(ref x, ref y, ref z);
        double white = Quantum.SafeReciprocal(p.WhiteLuminance);
        V xp = Fma(x - z, B, z), yp = Fma(y - x, G, x);
        V l = Compress(Dot(z, xp, yp, 0.0146480, 0.41478972, 0.579999), white);
        V m = Compress(Dot(z, xp, yp, 0.0531008, -0.2015100, 1.120649), white);
        V s = Compress(Dot(z, xp, yp, 0.6684799, -0.0166008, 0.264800), white);
        V i = (l + m) * 0.5, d = i * D;
        x = OrDefault((d + i) / (d + V.One) - Vector512.Create(D0), 0.0);
        y = OrDefault(Dot(l, m, s, 3.52400, -4.066708, 0.542708) + Vector512.Create(0.5), 0.5);
        z = OrDefault(Dot(l, m, s, 0.199076, 1.096799, -1.295875) + Vector512.Create(0.5), 0.5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V j, ref V a, ref V b)
    {
        V g = j + Vector512.Create(D0);
        a -= Vector512.Create(0.5);
        b -= Vector512.Create(0.5);
        V c = Fma(b, 0.0580473161561189, a * 0.138605043271539);
        V s = g / Fma(V.One - g, D, V.One);
        V l = Expand(s + c, p.WhiteLuminance), m = Expand(s - c, p.WhiteLuminance);
        s = Expand(Fma(b, -0.811891896056039, Fma(a, -0.0960192420263189, s)), p.WhiteLuminance);
        V zp = OrDefault(Dot(l, m, s, -0.0909828109828476, -0.312728290523074, 1.52276656130526), 0.0);
        V xp = Dot(l, m, s, 1.92422643578761, -1.00479231259537, 0.037651404030618);
        V yp = Dot(l, m, s, 0.350316762094999, 0.726481193931655, -0.065384422948085);
        xp = OrDefault(zp + (xp - zp) / B, 0.0);
        yp = OrDefault(xp + (yp - xp) / G, 0.0);
        (j, a, b) = (xp, yp, zp);
        ColorFormulas.XyzToRgb(ref j, ref a, ref b);
    }
}

internal readonly struct Oklab : IColorspace
{
    /// <summary>sRGB quanta to L and unshifted a, b.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Forward(ref V r, ref V g, ref V b)
    {
        r = Decode(r) * Quantum.Scale;
        g = Decode(g) * Quantum.Scale;
        b = Decode(b) * Quantum.Scale;
        V l = Cbrt(Dot(r, g, b, 0.4122214708, 0.5363325363, 0.0514459929));
        V m = Cbrt(Dot(r, g, b, 0.2119034982, 0.6806995451, 0.1073969566));
        V s = Cbrt(Dot(r, g, b, 0.0883024619, 0.2817188376, 0.6299787005));
        r = Dot(l, m, s, 0.2104542553, 0.7936177850, -0.0040720468);
        g = Dot(l, m, s, 1.9779984951, -2.4285922050, 0.4505937099);
        b = Dot(l, m, s, 0.0259040371, 0.7827717662, -0.8086757660);
    }

    /// <summary>L and unshifted a, b to sRGB quanta.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Inverse(ref V x, ref V a, ref V b)
    {
        V l = Dot(x, a, b, 1.0, 0.3963377774, 0.2158037573);
        V m = Dot(x, a, b, 1.0, -0.1055613458, -0.0638541728);
        V s = Dot(x, a, b, 1.0, -0.0894841775, -1.2914855480);
        l *= l * l;
        m *= m * m;
        s *= s * s;
        x = Encode(Dot(l, m, s, 4.0767416621, -3.3077115913, 0.2309699292) * 65535.0);
        a = Encode(Dot(l, m, s, -1.2684380046, 2.6097574011, -0.3413193965) * 65535.0);
        b = Encode(Dot(l, m, s, -0.0041960863, -0.7034186147, 1.7076147010) * 65535.0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        Forward(ref x, ref y, ref z);
        y += Vector512.Create(0.5);
        z += Vector512.Create(0.5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        y -= Vector512.Create(0.5);
        z -= Vector512.Create(0.5);
        Inverse(ref x, ref y, ref z);
    }
}

internal readonly struct Oklch : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V x, ref V y, ref V z)
    {
        Oklab.Forward(ref x, ref y, ref z);
        V h = ColorFormulas.Turn(Atan2(z, y));
        y = Vector512.Sqrt(Fma(y, y, z * z));
        z = Vector512.AndNot(h, Vector512.GreaterThanOrEqual(h, V.One));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V l, ref V c, ref V h)
    {
        (V sin, V cos) = Vector512.SinCos((h - Vector512.Floor(h)) * (2.0 * Math.PI));
        h = c * sin;
        c *= cos;
        Oklab.Inverse(ref l, ref c, ref h);
    }
}

/// <summary>YPbPr and YCbCr.</summary>
internal readonly struct Ypbpr : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        V y = ColorFormulas.Luma601(r, g, b) * Quantum.Scale;
        V u = Fma(Dot(r, g, b, -0.1687367, -0.331264, 0.5), Quantum.Scale, Vector512.Create(0.5));
        V v = Fma(Dot(r, g, b, 0.5, -0.418688, -0.081312), Quantum.Scale, Vector512.Create(0.5));
        (r, g, b) = (y, u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V y, ref V u, ref V v)
    {
        u -= Vector512.Create(0.5);
        v -= Vector512.Create(0.5);
        V r = Dot(y, u, v, 0.99999999999914679361, -1.2188941887145875e-06, 1.4019995886561440468);
        V g = Dot(y, u, v, 0.99999975910502514331, -0.34413567816504303521, -0.71413649331646789076);
        V b = Dot(y, u, v, 1.00000124040004623180, 1.77200006607230409200, 2.1453384174593273e-06);
        (y, u, v) = (r * 65535.0, g * 65535.0, b * 65535.0);
    }
}

internal readonly struct Ydbdr : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        V y = ColorFormulas.Luma601(r, g, b) * Quantum.Scale;
        V u = Fma(Dot(r, g, b, -0.450, -0.883, 1.333), Quantum.Scale, Vector512.Create(0.5));
        V v = Fma(Dot(r, g, b, -1.333, 1.116, 0.217), Quantum.Scale, Vector512.Create(0.5));
        (r, g, b) = (y, u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V y, ref V u, ref V v)
    {
        u -= Vector512.Create(0.5);
        v -= Vector512.Create(0.5);
        V r = Dot(y, u, v, 1.0, 9.2303716147657e-05, -0.52591263066186533);
        V g = Dot(y, u, v, 1.0, -0.12913289889050927, 0.26789932820759876);
        V b = Dot(y, u, v, 1.0, 0.66467905997895482, -7.9202543533108e-05);
        (y, u, v) = (r * 65535.0, g * 65535.0, b * 65535.0);
    }
}

internal readonly struct Yiq : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        V y = ColorFormulas.Luma601(r, g, b) * Quantum.Scale;
        V u = Fma(Dot(r, g, b, 0.595716, -0.274453, -0.321263), Quantum.Scale, Vector512.Create(0.5));
        V v = Fma(Dot(r, g, b, 0.211456, -0.522591, 0.311135), Quantum.Scale, Vector512.Create(0.5));
        (r, g, b) = (y, u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V y, ref V u, ref V v)
    {
        u -= Vector512.Create(0.5);
        v -= Vector512.Create(0.5);
        V r = Dot(y, u, v, 1.0, 0.9562957197589482261, 0.6210244164652610754);
        V g = Dot(y, u, v, 1.0, -0.2721220993185104464, -0.6473805968256950427);
        V b = Dot(y, u, v, 1.0, -1.1069890167364901945, 1.7046149983646481374);
        (y, u, v) = (r * 65535.0, g * 65535.0, b * 65535.0);
    }
}

internal readonly struct Yuv : IColorspace
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FromRgb(in ColorspaceParameters p, ref V r, ref V g, ref V b)
    {
        V y = ColorFormulas.Luma601(r, g, b) * Quantum.Scale;
        V u = Fma(Dot(r, g, b, -0.147, -0.289, 0.436), Quantum.Scale, Vector512.Create(0.5));
        V v = Fma(Dot(r, g, b, 0.615, -0.515, -0.100), Quantum.Scale, Vector512.Create(0.5));
        (r, g, b) = (y, u, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(in ColorspaceParameters p, ref V y, ref V u, ref V v)
    {
        u -= Vector512.Create(0.5);
        v -= Vector512.Create(0.5);
        V r = Dot(y, u, v, 1.0, -3.945707070708279e-05, 1.1398279671717170825);
        V g = Dot(y, u, v, 1.0, -0.3946101641414141437, -0.5805003156565656797);
        V b = Dot(y, u, v, 1.0, 2.0319996843434342537, -4.813762626262513e-04);
        (y, u, v) = (r * 65535.0, g * 65535.0, b * 65535.0);
    }
}
