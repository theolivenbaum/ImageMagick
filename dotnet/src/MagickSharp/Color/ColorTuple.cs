using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>Text as printf() writes it; .NET differs in exponents and in rounding exact halves.</summary>
public static class CFormat
{
    /// <summary>"%.{precision}g".</summary>
    public static string General(double value, int precision = 6)
    {
        if (double.IsNaN(value)) return double.IsNegative(value) ? "-nan" : "nan";
        if (double.IsInfinity(value)) return value < 0 ? "-inf" : "inf";
        if (value == 0.0) return double.IsNegative(value) ? "-0" : "0";
        precision = Math.Clamp(precision, 1, 50);
        (string digits, int exponent) = Digits(Math.Abs(value), precision);
        digits = digits.TrimEnd('0');
        StringBuilder s = new(value < 0 ? "-" : "");
        if (exponent < -4 || exponent >= precision)
        {
            s.Append(digits[0]);
            if (digits.Length > 1) s.Append('.').Append(digits, 1, digits.Length - 1);
            return s.Append(CultureInfo.InvariantCulture, $"e{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent):00}").ToString();
        }
        if (exponent < 0) return s.Append("0.").Append('0', -exponent - 1).Append(digits).ToString();
        if (digits.Length <= exponent + 1) return s.Append(digits.PadRight(exponent + 1, '0')).ToString();
        return s.Append(digits, 0, exponent + 1).Append('.').Append(digits, exponent + 1, digits.Length - exponent - 1).ToString();
    }

    /// <summary>"%.{decimals}f".</summary>
    public static string Fixed(double value, int decimals)
    {
        if (!double.IsFinite(value)) return General(value);
        decimals = Math.Clamp(decimals, 0, 50);
        double a = Math.Abs(value);
        string text = a.ToString("F" + decimals, CultureInfo.InvariantCulture);
        // An exact half goes to the even digit in C and up in .NET.
        if (a < 1e15 && a * 2.0 * Math.Pow(10, decimals) is double t && Math.Floor(t) == t && t % 2.0 == 1.0
            && (decimal)a * 2m * Pow10(decimals) == (decimal)t)
            text = (Math.Round((decimal)a, Math.Min(decimals, 28), MidpointRounding.ToEven)).ToString("F" + decimals, CultureInfo.InvariantCulture);
        return double.IsNegative(value) ? "-" + text : text;
    }

    private static decimal Pow10(int n)
    {
        decimal d = 1m;
        for (int i = 0; i < Math.Min(n, 20); i++) d *= 10m;
        return d;
    }

    /// <summary>Significant digits, rounded half to even, and the decimal exponent of the first.</summary>
    private static (string Digits, int Exponent) Digits(double value, int precision)
    {
        string s = value.ToString("E100", CultureInfo.InvariantCulture);
        int e = s.IndexOf('E');
        int exponent = int.Parse(s.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        char[] all = (s[0] + s[2..e]).ToCharArray();
        ReadOnlySpan<char> rest = all.AsSpan(precision);
        bool up = rest[0] > '5' || rest[0] == '5' && (rest[1..].ContainsAnyExcept('0') || (all[precision - 1] - '0' & 1) != 0);
        if (up)
        {
            int i = precision - 1;
            for (; i >= 0 && all[i] == '9'; i--) all[i] = '0';
            if (i < 0) return ("1".PadRight(precision, '0'), exponent + 1);
            all[i]++;
        }
        return (new string(all, 0, precision), exponent);
    }
}

/// <summary>GetColorTuple() of MagickCore/color.c: a colour as "srgb(255,0,0)", "cmyk(…)" and so on.</summary>
public static class ColorTuple
{
    public static string Format(in PixelColor color, int precision = 6)
    {
        Colorspace space = color.Colorspace;
        bool gray = space is Colorspace.Gray or Colorspace.LinearGray;
        double green = gray ? color.Red : color.Green, blue = gray ? color.Red : color.Blue;
        bool exact = Is8Bit(color.Red) && Is8Bit(green) && Is8Bit(blue) && (space != Colorspace.CMYK || Is8Bit(color.Black));
        StringBuilder s = new(Name(space));
        if (color.HasAlpha) s.Append('a');
        s.Append('(');
        Append(s, 0, color.Red, space, exact, precision);
        if (!gray)
        {
            Append(s.Append(','), 1, green, space, exact, precision);
            Append(s.Append(','), 2, blue, space, exact, precision);
        }
        if (space == Colorspace.CMYK) Append(s.Append(','), 3, color.Black, space, exact, precision);
        if (color.HasAlpha) Append(s.Append(','), 4, color.Alpha, space, exact, precision);
        return s.Append(')').ToString();
    }

    /// <summary>The first name in the original's list of colorspaces.</summary>
    private static string Name(Colorspace space) => space == Colorspace.Lab ? "cielab" : space.ToString().ToLowerInvariant();

    /// <summary>IsSVGCompliant() for one component.</summary>
    private static bool Is8Bit(double v) => Math.Abs(Quantum.ToByte(Quantum.FromDouble(v)) * 257.0 - v) < 1.0e-6;

    /// <summary>ConcatenateColorComponent() with SVGCompliance.</summary>
    private static void Append(StringBuilder s, int channel, double color, Colorspace space, bool exact, int precision)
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
        s.Append(CFormat.General(v, precision));
        if (scale == 100.0 && !lab) s.Append('%');
    }
}
