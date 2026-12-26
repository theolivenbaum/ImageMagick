namespace MagickSharp;

/// <summary>GetColorTuple() of MagickCore/color.c: a colour as "srgb(255,0,0)", "cmyk(…)" and so on.</summary>
public static class ColorTuple
{
    /// <summary>Characters that <see cref="Format(in PixelColor, int, Span{char})"/> needs at most.</summary>
    internal const int MaxLength = 32 + 5 * (CFormat.MaxLength + 2);

    public static string Format(in PixelColor color, int precision = 6)
    {
        Span<char> text = stackalloc char[MaxLength];
        return new string(text[..Format(color, precision, text)]);
    }

    /// <summary>The same into a buffer of <see cref="MaxLength"/> characters. Returns the length.</summary>
    internal static int Format(in PixelColor color, int precision, Span<char> text)
    {
        Colorspace space = color.Colorspace;
        bool gray = space is Colorspace.Gray or Colorspace.LinearGray;
        double green = gray ? color.Red : color.Green, blue = gray ? color.Red : color.Blue;
        bool exact = Is8Bit(color.Red) && Is8Bit(green) && Is8Bit(blue) && (space != Colorspace.CMYK || Is8Bit(color.Black));
        string name = Name(space);
        name.CopyTo(text);
        int n = name.Length;
        if (color.HasAlpha) text[n++] = 'a';
        text[n++] = '(';
        Append(text, ref n, 0, color.Red, space, exact, precision);
        if (!gray)
        {
            Append(text, ref n, 1, green, space, exact, precision);
            Append(text, ref n, 2, blue, space, exact, precision);
        }
        if (space == Colorspace.CMYK) Append(text, ref n, 3, color.Black, space, exact, precision);
        if (color.HasAlpha) Append(text, ref n, 4, color.Alpha, space, exact, precision);
        text[n++] = ')';
        return n;
    }

    private static readonly string[] Names = [.. Enumerable.Range(0, (int)Enum.GetValues<Colorspace>().Max() + 1).Select(static i => ((Colorspace)i).ToString().ToLowerInvariant())];

    /// <summary>The first name in the original's list of colorspaces.</summary>
    internal static string Name(Colorspace space) => space == Colorspace.Lab ? "cielab" : Names[(int)space];

    /// <summary>IsSVGCompliant() for one component.</summary>
    private static bool Is8Bit(double v) => Math.Abs(Quantum.ToByte(Quantum.FromDouble(v)) * 257.0 - v) < 1.0e-6;

    /// <summary>ConcatenateColorComponent() with SVGCompliance.</summary>
    private static void Append(Span<char> text, ref int n, int channel, double color, Colorspace space, bool exact, int precision)
    {
        bool lab = space is Colorspace.Lab or Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv or Colorspace.Oklab;
        bool hue = space is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB or Colorspace.HSI or Colorspace.HSL or Colorspace.HSV;
        bool rgb = space is Colorspace.sRGB or Colorspace.RGB or Colorspace.Adobe98 or Colorspace.ProPhoto or Colorspace.DisplayP3
            or Colorspace.scRGB or Colorspace.Transparent or Colorspace.Gray or Colorspace.LinearGray;
        double scale = rgb && !exact ? 100.0 : 255.0;
        if (channel < 3)
        {
            if (hue) scale = channel == 0 ? 360.0 : 100.0;
            if (lab && channel == 0) scale = 100.0;
            if (lab && channel == 1 || space == Colorspace.Lab && channel == 2) color -= Quantum.Range / 2.0;
            if (channel == 2 && space is Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv) color *= 360.0 / 255.0;
            if (space == Colorspace.XYZ) color /= 2.55;
            if (space == Colorspace.Oklch) scale = 1.0;
        }
        else if (channel == 4) scale = 1.0;
        double v = scale * Quantum.Scale * color;
        if (space == Colorspace.Oklch && channel == 2) v *= 360.0;
        if (channel > 0) text[n++] = ',';
        n += CFormat.G(v, precision, text[n..]);
        if (scale == 100.0 && !lab) text[n++] = '%';
    }
}
