using System.Runtime.CompilerServices;

namespace MagickSharp.Operators;

/// <summary>Per-pixel colour helpers shared by the composite, compare, layer and paint operators.</summary>
internal static class ColorMath
{
    /// <summary>MagickSafeSignificantError(): whether a squared error exceeds the squared fuzz (NaN always does).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSignificant(double error, double fuzz)
        => !(error <= (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon));

    /// <summary>GetPixelIntensity() for a pixel with more than one channel.</summary>
    public static double Intensity(PixelIntensity method, Colorspace colorspace, double r, double g, double b)
    {
        bool linear = colorspace is Colorspace.RGB or Colorspace.LinearGray;
        bool encoded = colorspace is Colorspace.sRGB or Colorspace.Gray;
        switch (method)
        {
            case PixelIntensity.Average: return (r + g + b) / 3.0;
            case PixelIntensity.Brightness: return Math.Max(Math.Max(r, g), b);
            case PixelIntensity.Lightness: return (Math.Min(Math.Min(r, g), b) + Math.Max(Math.Max(r, g), b)) / 2.0;
            case PixelIntensity.MS: return Weigh(r, g, b, r, g, b) / (3.0 * Quantum.Range);
            case PixelIntensity.RMS: return Math.Sqrt(Weigh(r, g, b, r, g, b)) / Math.Sqrt(3.0);
            case PixelIntensity.Rec601Luminance or PixelIntensity.Rec709Luminance:
                if (encoded) (r, g, b) = (PixelGamma.Decode(r), PixelGamma.Decode(g), PixelGamma.Decode(b));
                break;
            default:
                if (linear) (r, g, b) = (PixelGamma.Encode(r), PixelGamma.Encode(g), PixelGamma.Encode(b));
                break;
        }
        return method is PixelIntensity.Rec601Luma or PixelIntensity.Rec601Luminance
            ? Weigh(0.298839, 0.586811, 0.114350, r, g, b)
            : Weigh(0.212656, 0.715158, 0.072186, r, g, b);
    }

    /// <summary>
    /// x*r + y*g + z*b, fused the way gcc compiles the original. For gray pixels the weights sum to 1, so callers that
    /// truncate or compare depend on the last bit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Weigh(double x, double y, double z, double r, double g, double b)
        => Math.FusedMultiplyAdd(z, b, Math.FusedMultiplyAdd(x, r, y * g));

    /// <summary>ConvertRGBToHCL(). Hue, chroma and luma are normalised.</summary>
    public static (double Hue, double Chroma, double Luma) ToHcl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), c = max - Math.Min(r, Math.Min(g, b)), h = 0.0;
        if (Math.Abs(c) >= Quantum.Epsilon)
        {
            if (Math.Abs(r - max) < Quantum.Epsilon)
            {
                // fmod((g-b)/c+6, 6): the argument lies in [5, 7].
                h = (g - b) / c + 6.0;
                if (h >= 6.0) h -= 6.0;
            }
            else if (Math.Abs(g - max) < Quantum.Epsilon) h = (b - r) / c + 2.0;
            else if (Math.Abs(b - max) < Quantum.Epsilon) h = (r - g) / c + 4.0;
        }
        return (h / 6.0, Quantum.Scale * c, Quantum.Scale * Weigh(0.298839, 0.586811, 0.114350, r, g, b));
    }

    /// <summary>ConvertHCLToRGB(), in quantum units.</summary>
    public static (double R, double G, double B) FromHcl(double hue, double chroma, double luma)
    {
        double h = 6.0 * (hue - Math.Floor(hue)), c = chroma, half = h * 0.5;
        double x = c * (1.0 - Math.Abs(h - 2.0 * Math.Floor(half) - 1.0));
        (double r, double g, double b) = h switch
        {
            >= 0.0 and < 1.0 => (c, x, 0.0),
            >= 1.0 and < 2.0 => (x, c, 0.0),
            >= 2.0 and < 3.0 => (0.0, c, x),
            >= 3.0 and < 4.0 => (0.0, x, c),
            >= 4.0 and < 5.0 => (x, 0.0, c),
            >= 5.0 and < 6.0 => (c, 0.0, x),
            _ => (0.0, 0.0, 0.0),
        };
        double m = luma - Weigh(0.298839, 0.586811, 0.114350, r, g, b);
        return (Quantum.Range * (r + m), Quantum.Range * (g + m), Quantum.Range * (b + m));
    }
}
