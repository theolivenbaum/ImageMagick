using System.Collections.Frozen;
using System.Globalization;

namespace MagickSharp;

/// <summary>QueryColorCompliance(): colour names, #hex and functions such as rgb(), graya(), cmyk() and hsl().</summary>
public static class ColorParser
{
    private static readonly FrozenDictionary<string, PixelColor> Names = BuildNames();

    private static FrozenDictionary<string, PixelColor> BuildNames()
    {
        Dictionary<string, PixelColor> d = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, r, g, b, opaque, _) in ColorNames.All)
        {
            PixelColor color = PixelColor.FromBytes(r, g, b, opaque ? (byte)255 : (byte)0) with { Depth = 8 };
            // The first of a name counts, and grays by name live in the gray colorspace.
            if (name.StartsWith("gray", StringComparison.OrdinalIgnoreCase) || name.StartsWith("grey", StringComparison.OrdinalIgnoreCase))
                color = color with { Colorspace = Colorspace.Gray };
            d.TryAdd(name, color);
        }
        return d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public static PixelColor Parse(string text)
        => TryParse(text, out PixelColor c, out string rejected) ? c : throw new MagickException($"unrecognized color `{rejected}'");

    public static bool TryParse(string text, out PixelColor color) => TryParse(text, out color, out _);

    /// <param name="rejected">When it fails, the part of the text that the original complains about.</param>
    internal static bool TryParse(string text, out PixelColor color, out string rejected)
    {
        rejected = text;
        color = default;
        // No name at all stands for BackgroundColor.
        ReadOnlySpan<char> s = text.Length == 0 ? "#ffffff" : text.AsSpan().Trim();
        if (s.IsEmpty) return false;
        if (s[0] == '#')
        {
            if (TryHex(s[1..], out color)) return true;
            rejected = s[1..].ToString();
            return false;
        }
        int open = s.IndexOf('(');
        if (open >= 0) return TryFunction(s.ToString(), open, out color, ref rejected);
        string name = s.ToString().Replace(" ", "");
        if (!Names.TryGetValue(name, out color)) return false;
        ColorText.Used(name);
        return true;
    }

    private static bool TryHex(ReadOnlySpan<char> h, out PixelColor color)
    {
        color = default;
        int n = h.IndexOfAnyExcept(HexDigits);
        if (n < 0) n = h.Length;
        int channels = n is 3 or 6 or 9 or 12 or 24 or 48 ? 3 : n is 4 or 8 or 16 or 32 or 64 ? 4 : 0;
        if (channels == 0) return false;
        int digits = n / channels;
        double max = digits == 16 ? ulong.MaxValue : (1UL << (4 * digits)) - 1;
        Span<double> v = stackalloc double[4];
        v[3] = Quantum.Range;
        for (int i = 0; i < channels; i++)
        {
            ulong x = ulong.Parse(h.Slice(i * digits, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            v[i] = (float)(Quantum.Range * (x * Quantum.SafeReciprocal(max)));
        }
        color = new(v[0], v[1], v[2], v[3], HasAlpha: channels == 4) { Depth = 4 * digits };
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    [Flags]
    private enum Given { None, First = 1, Second = 2, Third = 4, Fourth = 8, Fifth = 16, Slash = 32 }

    /// <summary>ParseCSSColor(): up to five numbers in single precision; "%" means a share of 255.</summary>
    private static Given ReadComponents(ReadOnlySpan<char> s, Span<double> v)
    {
        Given given = Given.None;
        int p = s.Length > 0 && s[0] == '(' ? 1 : 0;
        for (int i = 0; i < 5 && p < s.Length && s[p] != ')'; i++)
        {
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            int start = p;
            double value = (float)Geometry.ReadDouble(s, ref p);
            if (p == start) break;
            if (p < s.Length && s[p] == '%')
            {
                value *= 0.01 * 255.0;
                p++;
            }
            v[i] = value;
            given |= (Given)(1 << i);
            if (i == 0 && s[p..].StartsWith("deg", StringComparison.OrdinalIgnoreCase)) p += 3;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (p < s.Length && s[p] == ',') p++;
            if (p < s.Length && s[p] == '/')
            {
                given |= Given.Slash;
                p++;
            }
        }
        return given;
    }

    /// <summary>"rgb(1,2,3)", "hsla(...)", "device-cmyk(...)", "color(NAME ...)": any colorspace, with "a" for alpha.</summary>
    private static bool TryFunction(string s, int open, out PixelColor color, ref string rejected)
    {
        color = default;
        string name = s[..open].ToLowerInvariant();
        int rest = open;
        double scale = 257.0;
        bool icc = false;
        if (name.StartsWith("device-", StringComparison.Ordinal))
        {
            name = name[7..];
            if (!s.Contains('%')) scale = Quantum.Range;
            icc = true;
        }
        if (name is "color" or "icc-color")
        {
            int end = s.AsSpan(open + 1).IndexOfAny(' ', ',');
            if (end < 0) end = s.Length - open - 1;
            name = s.Substring(open + 1, end).ToLowerInvariant();
            rest = Math.Min(open + end + 2, s.Length);
            scale = Quantum.Range;
            icc = true;
        }
        bool alpha = name.Length > 1 && name[^1] == 'a';
        if (alpha) name = name[..^1];
        if (!OptionParser.TryEnum(name, out Colorspace space)) return false;
        int depth = 16;
        if (!icc && space == Colorspace.RGB) (space, depth) = (Colorspace.sRGB, 8);
        Span<double> v = stackalloc double[5];
        v.Clear();
        Given given = ReadComponents(s.AsSpan(rest), v);
        if (given == Given.None)
        {
            string inner = s[rest..].Replace("(", "").Replace(")", "");
            if (inner.Length == 0 || !TryParse(inner, out color, out rejected)) return false;
            color = color with { Colorspace = space };
            return true;
        }
        // "hsl (...)" and "gray (...)" are found as names, but not recognised where these get their meaning.
        bool exact = !name.AsSpan().ContainsAny(' ', '-', '_');
        bool Has(Given g) => (given & g) != 0;
        // Of the numbers left out, all but the fourth are 0.
        double red = 0, green = 0, blue = 0, black = 0, opacity = Quantum.Range;
        double hue = Turn(v[2]);
        if (space == Colorspace.Oklch)
        {
            red = Clamp(Quantum.Range * v[0]);
            if (Has(Given.Second)) green = Clamp(Quantum.Range * v[1]);
            if (Has(Given.Third)) blue = Clamp(Quantum.Range * hue);
        }
        else if (space is Colorspace.Lab or Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv or Colorspace.Oklab)
        {
            red = Clamp(Quantum.Range * v[0] / 100.0);
            if (Has(Given.Second)) green = Clamp(scale * v[1] + (Quantum.Range + 1) / 2.0);
            if (Has(Given.Third))
                blue = Clamp(space is Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv ? Quantum.Range * hue : scale * v[2] + (Quantum.Range + 1) / 2.0);
        }
        else (red, green, blue) = (Clamp(scale * v[0]), Clamp(scale * v[1]), Clamp(scale * v[2]));
        alpha |= Has(Given.Slash);
        if (Has(Given.Fourth))
        {
            if (space == Colorspace.CMYK) black = Clamp(scale * v[3]);
            else if (alpha) opacity = Clamp((Has(Given.Slash) ? scale : Quantum.Range) * v[3]);
        }
        if (Has(Given.Fifth) && alpha) opacity = Clamp(Quantum.Range * v[4]);
        if (exact && space is (Colorspace.Gray or Colorspace.LinearGray))
        {
            green = blue = red;
            if (Has(Given.Second) && alpha) opacity = Clamp(Quantum.Range * v[1]);
        }
        if (exact && space is (Colorspace.HCL or Colorspace.HSB or Colorspace.HSL or Colorspace.HSV or Colorspace.HWB))
        {
            (red, green, blue) = FromHue(space, Turn(v[0]), v[1] * (1.0 / 255.0), v[2] * (1.0 / 255.0));
            space = Colorspace.sRGB;
        }
        color = new(red, green, blue, opacity, black, space, alpha) { Depth = depth };
        return true;

        static double Clamp(double x) => Quantum.FromDouble(x);

        static double Turn(double degrees) => ((degrees % 360.0) + 360.0) % 360.0 / 360.0;
    }

    private static (double Red, double Green, double Blue) FromHue(Colorspace space, double hue, double s, double v)
    {
        double h = 6.0 * (hue - Math.Floor(hue)), min, c;
        switch (space)
        {
            case Colorspace.HCL:
            {
                (double r, double g, double b) = Sextant(h, s, s * (1.0 - Math.Abs(h % 2.0 - 1.0)));
                double m = v - (0.298839 * r + 0.586811 * g + 0.114350 * b);
                return (Quantum.Range * (r + m), Quantum.Range * (g + m), Quantum.Range * (b + m));
            }
            case Colorspace.HWB:
            {
                double value = 1.0 - v;
                int i = (int)Math.Floor(6.0 * hue);
                double f = 6.0 * hue - i;
                if ((i & 1) != 0) f = 1.0 - f;
                double n = s + f * (value - s);
                (double r, double g, double b) = i switch
                {
                    1 => (n, value, s), 2 => (s, value, n), 3 => (s, n, value), 4 => (n, s, value), 5 => (value, s, n), _ => (value, n, s),
                };
                return (Quantum.Range * r, Quantum.Range * g, Quantum.Range * b);
            }
            case Colorspace.HSB:
            {
                if (Math.Abs(s) < Quantum.Epsilon) return (Quantum.Range * v, Quantum.Range * v, Quantum.Range * v);
                double f = h - Math.Floor(h), p = v * (1.0 - s), q = v * (1.0 - s * f), t = v * (1.0 - s * (1.0 - f));
                (double r, double g, double b) = (int)h switch
                {
                    1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), 5 => (v, p, q), _ => (v, t, p),
                };
                return (Quantum.Range * r, Quantum.Range * g, Quantum.Range * b);
            }
            case Colorspace.HSL:
                c = v <= 0.5 ? 2.0 * v * s : (2.0 - 2.0 * v) * s;
                min = v - 0.5 * c;
                break;
            default:
                c = v * s;
                min = v - c;
                break;
        }
        h = hue * 360.0;
        h -= 360.0 * Math.Floor(h / 360.0);
        h /= 60.0;
        (double x, double y, double z) = Sextant(h, c, c * (1.0 - Math.Abs(h - 2.0 * Math.Floor(h / 2.0) - 1.0)));
        return (Quantum.Range * (min + x), Quantum.Range * (min + y), Quantum.Range * (min + z));

        static (double, double, double) Sextant(double h, double c, double x) => (int)Math.Floor(h) switch
        {
            0 => (c, x, 0), 1 => (x, c, 0), 2 => (0, c, x), 3 => (0, x, c), 4 => (x, 0, c), 5 => (c, 0, x), _ => (0, 0, 0),
        };
    }
}
