namespace MagickSharp.Operators;

/// <summary>The two "same colour within -fuzz" tests of MagickCore/pixel.c.</summary>
internal static class FuzzyColor
{
    /// <summary>IsFuzzyEquivalencePixelInfo(). <paramref name="fuzz"/> is the sum of both squared fuzz values.</summary>
    public static bool Matches(in PixelColor p, in PixelColor q, double fuzz)
    {
        double scale = 1.0, distance = 0.0, d;
        if (p.HasAlpha || q.HasAlpha)
        {
            d = (p.HasAlpha ? p.Alpha : Quantum.Range) - (q.HasAlpha ? q.Alpha : Quantum.Range);
            distance = d * d;
            if (ColorMath.IsSignificant(distance, fuzz)) return false;
            if (p.HasAlpha) scale = Quantum.Scale * p.Alpha;
            if (q.HasAlpha) scale *= Quantum.Scale * q.Alpha;
            if (scale <= Quantum.Epsilon) return true;
        }
        if (p.Colorspace == Colorspace.CMYK)
        {
            d = p.Black - q.Black;
            distance += d * d * scale;
            if (ColorMath.IsSignificant(distance, fuzz)) return false;
            scale *= Quantum.Scale * (Quantum.Range - p.Black);
            scale *= Quantum.Scale * (Quantum.Range - q.Black);
        }
        distance *= 3.0;
        fuzz *= 3.0;
        d = p.Red - q.Red;
        if (HasHue(p.Colorspace))
        {
            if (Math.Abs(d) > Quantum.Range / 2.0) d -= Quantum.Range;
            d *= 2.0;
        }
        distance += d * d * scale;
        if (ColorMath.IsSignificant(distance, fuzz)) return false;
        d = p.Green - q.Green;
        distance += d * d * scale;
        if (ColorMath.IsSignificant(distance, fuzz)) return false;
        d = p.Blue - q.Blue;
        distance += d * d * scale;
        return !ColorMath.IsSignificant(distance, fuzz);
    }

    /// <summary>IsHueCompatibleColorspace().</summary>
    private static bool HasHue(Colorspace c) => c is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB
        or Colorspace.HSI or Colorspace.HSL or Colorspace.HSV;

    /// <summary>Squared fuzz of two images together (GetFuzzyColorDistance).</summary>
    public static double Distance(Image a, Image b)
        => a.Attributes.Fuzz * a.Attributes.Fuzz + b.Attributes.Fuzz * b.Attributes.Fuzz;
}
