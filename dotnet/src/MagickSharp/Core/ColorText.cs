using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>Colours as text: GetColorTuple(), ConcatenateColorComponent() and QueryColorname() of MagickCore/color.c.</summary>
internal static class ColorText
{
    /// <summary>
    /// The original moves a name that was looked up to the front of its list, so "xc:aqua" is reported as aqua and
    /// "xc:cyan" as cyan. Only tracked for a command line, on its thread.
    /// </summary>
    [ThreadStatic] private static List<string>? s_recent;

    public static void TrackNames() => s_recent = [];

    internal static void Used(string name)
    {
        if (s_recent is not { } recent) return;
        recent.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, name);
    }

    public static PixelColor Pixel(Image image, ReadOnlySpan<float> p)
    {
        int n = image.ColorChannels;
        return new(p[0], n == 1 ? p[0] : p[1], n == 1 ? p[0] : p[2], image.HasAlpha ? p[n] : Quantum.Range,
            n == 4 ? p[3] : 0, image.Colorspace, image.HasAlpha);
    }

    private static bool IsRgb(Colorspace c) => c is Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Transparent
        or Colorspace.Gray or Colorspace.LinearGray or Colorspace.Adobe98 or Colorspace.ProPhoto or Colorspace.DisplayP3;

    private static bool IsHue(Colorspace c) => c is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB or Colorspace.HSI or Colorspace.HSL or Colorspace.HSV;

    private static bool IsLab(Colorspace c) => c is Colorspace.Lab or Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv or Colorspace.Oklab;

    /// <summary>Whether 8 bits hold the colour.</summary>
    private static bool FitsBytes(in PixelColor c)
    {
        return Fits(c.Red) && Fits(c.Green) && Fits(c.Blue) && (c.Colorspace != Colorspace.CMYK || Fits(c.Black));

        static bool Fits(double v) => !(Math.Abs(Quantum.ToByte((float)v) * 257.0 - v) >= 1e-6);
    }

    /// <param name="channel">0 to 4: red, green, blue, black, alpha.</param>
    /// <param name="standard">Written for SVG or X11 instead of in the image's own depth.</param>
    private static string Component(in PixelColor c, int channel, int depth, bool standard, int precision)
    {
        Colorspace space = c.Colorspace;
        double scale = standard || depth <= 8 ? 255.0 : Quantum.Range;
        if (standard && IsRgb(space) && !FitsBytes(c)) scale = 100.0;
        double v = channel switch { 0 => c.Red, 1 => c.Green, 2 => c.Blue, 3 => c.Black, _ => c.Alpha };
        if (channel < 3)
        {
            if (IsHue(space)) scale = channel == 0 ? 360.0 : 100.0;
            if (channel == 0 && standard && IsLab(space)) scale = 100.0;
            if (channel == 1 && standard && IsLab(space) || channel == 2 && space == Colorspace.Lab) v -= Quantum.Range / 2.0;
            if (channel == 2 && space is Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv) v *= 360.0 / 255.0;
            if (space == Colorspace.XYZ) v /= 2.55;
            if (space == Colorspace.Oklch) scale = 1.0;
        }
        else if (channel == 4 && standard) scale = 1.0;
        if (space == Colorspace.Oklch && channel == 2) return CFormat.G(360.0 * scale * Quantum.Scale * v, precision);
        return CFormat.G(scale * Quantum.Scale * v, precision) + (scale != 100.0 || IsLab(space) ? "" : "%");
    }

    /// <summary>"(R,G,B[,K][,A])"</summary>
    public static string Components(in PixelColor c, int depth, bool standard, int precision)
    {
        StringBuilder b = new("(");
        Append(b, c, depth, standard, precision);
        return b.Append(')').ToString();
    }

    private static void Append(StringBuilder b, in PixelColor c, int depth, bool standard, int precision)
    {
        b.Append(Component(c, 0, depth, standard, precision)).Append(',').Append(Component(c, 1, depth, standard, precision))
            .Append(',').Append(Component(c, 2, depth, standard, precision));
        AppendRest(b, c, depth, standard, precision);
    }

    private static void AppendRest(StringBuilder b, in PixelColor c, int depth, bool standard, int precision)
    {
        if (c.Colorspace == Colorspace.CMYK) b.Append(',').Append(Component(c, 3, depth, standard, precision));
        if (c.HasAlpha) b.Append(',').Append(Component(c, 4, depth, standard, precision));
    }

    /// <summary>"#RRGGBB[KK][AA]" with 2, 4, 8 or 16 digits per channel, by depth.</summary>
    public static string Hex(in PixelColor c, int depth)
    {
        StringBuilder b = new("#");
        Add(c.Red);
        Add(c.Green);
        Add(c.Blue);
        if (c.Colorspace == Colorspace.CMYK) Add(c.Black);
        if (c.HasAlpha) Add(c.Alpha);
        return b.ToString();

        void Add(double v)
        {
            float q = (float)v;
            if (depth <= 8) b.Append(CultureInfo.InvariantCulture, $"{Quantum.ToByte(q):X2}");
            else if (depth <= 16) b.Append(CultureInfo.InvariantCulture, $"{Quantum.ToUInt16(q):X4}");
            else
            {
                string text = ((uint)(65537.0 * Quantum.ClampPixel(q) + 0.5)).ToString("X8", CultureInfo.InvariantCulture);
                b.Append(text).Append(depth > 32 ? text : "");
            }
        }
    }

    /// <summary>"srgb(1,2,3)", "graya(50%,0.5)" ...</summary>
    public static string Tuple(in PixelColor c, int depth, int precision)
    {
        if (depth > 8 && FitsBytes(c)) depth = 8;
        StringBuilder b = new(ColorspaceTransform.Name(c.Colorspace));
        if (c.HasAlpha) b.Append('a');
        b.Append('(');
        if (c.Colorspace is Colorspace.Gray or Colorspace.LinearGray)
        {
            b.Append(Component(c, 0, depth, true, precision));
            AppendRest(b, c, depth, true, precision);
        }
        else Append(b, c, depth, true, precision);
        return b.Append(')').ToString().ToLowerInvariant();
    }

    /// <summary>A name of the standard that is exactly this colour, or else <see cref="Tuple"/> (SVG) or <see cref="Hex"/>.</summary>
    public static string Name(in PixelColor c, int depth, int precision, int compliance = ColorNames.Svg)
    {
        if (c.Colorspace == Colorspace.sRGB)
        {
            double alpha = c.HasAlpha ? c.Alpha : Quantum.Range;
            string? found = null;
            int rank = int.MaxValue;
            foreach (var (name, r, g, b, opaque, standards) in ColorNames.All)
            {
                if ((standards & compliance) == 0 || !Same(r * 257.0, c.Red) || !Same(g * 257.0, c.Green) || !Same(b * 257.0, c.Blue)
                    || !Same(opaque ? Quantum.Range : 0, alpha)) continue;
                int used = s_recent?.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? -1;
                if (used < 0) used = int.MaxValue - 1;
                if (used < rank) (found, rank) = (name, used);
            }
            if (found is not null) return found;
        }
        return compliance == ColorNames.Svg ? Tuple(c, depth, precision) : Hex(c with { HasAlpha = c.HasAlpha && compliance != ColorNames.Xpm }, depth);

        static bool Same(double a, double b) => Math.Abs(a - b) < Quantum.Epsilon;
    }
}
