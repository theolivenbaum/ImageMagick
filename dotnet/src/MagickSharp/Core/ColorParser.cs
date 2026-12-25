using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;

namespace MagickSharp;

/// <summary>Parses colour names, #hex and functions such as rgb(), hsl() and cmyk().</summary>
public static class ColorParser
{
    private static readonly FrozenDictionary<string, PixelColor> Names = BuildNames();

    private static FrozenDictionary<string, PixelColor> BuildNames()
    {
        Dictionary<string, PixelColor> d = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, r, g, b, opaque) in ColorNames.All)
            d.TryAdd(name, PixelColor.FromBytes(r, g, b, opaque ? (byte)255 : (byte)0));
        return d.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public static PixelColor Parse(string text)
        => TryParse(text, out PixelColor c) ? c : throw new MagickException($"unrecognized color '{text}'");

    public static bool TryParse(string text, out PixelColor color)
    {
        color = default;
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        if (s.IsEmpty) return false;
        if (s[0] == '#') return TryHex(s[1..], out color);
        int open = s.IndexOf('(');
        if (open > 0) return TryFunction(s, open, out color);
        return Names.TryGetValue(s.ToString().Replace(" ", ""), out color);
    }

    /// <summary>1 to 16 digits per channel, three or four channels. Whatever follows the digits is ignored.</summary>
    private static bool TryHex(ReadOnlySpan<char> h, out PixelColor color)
    {
        color = default;
        int n = h.IndexOfAnyExcept(HexDigits);
        if (n < 0) n = h.Length;
        int channels = n switch { 3 or 6 or 9 or 12 or 24 or 48 => 3, 4 or 8 or 16 or 32 or 64 => 4, _ => 0 };
        if (channels == 0) return false;
        int digits = n / channels;
        double max = Math.Pow(16, digits) - 1;
        Span<double> v = stackalloc double[4];
        v[3] = Quantum.Range;
        for (int i = 0; i < channels; i++)
            v[i] = (float)(ulong.Parse(h.Slice(i * digits, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) * (Quantum.Range / max));
        color = new(v[0], v[1], v[2], v[3], HasAlpha: channels == 4);
        return true;
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>
    /// "space(a, b, c[, d][, alpha])" as QueryColorCompliance() reads it, with its uneven scaling of alpha. Hues
    /// become sRGB; other colours stay in their space until ConformPixelInfo().
    /// </summary>
    private static bool TryFunction(ReadOnlySpan<char> s, int open, out PixelColor color)
    {
        color = default;
        ReadOnlySpan<char> name = s[..open], values = s[(open + 1)..];
        double scale = 257.0;
        bool icc = false;
        if (name.StartsWith("device-", StringComparison.OrdinalIgnoreCase))
        {
            name = name[7..];
            if (!s.Contains('%')) scale = Quantum.Range;
            icc = true;
        }
        if (name.Equals("color", StringComparison.OrdinalIgnoreCase) || name.Equals("icc-color", StringComparison.OrdinalIgnoreCase))
        {
            int end = values.IndexOfAny(' ', ',');
            if (end < 0) end = values.Length;
            name = values[..end];
            values = values[Math.Min(end + 1, values.Length)..];
            scale = Quantum.Range;
            icc = true;
        }
        bool hasAlpha = name.Length > 1 && name[^1] is 'a' or 'A';
        if (hasAlpha) name = name[..^1];
        if (!OptionParser.TryEnum(name.ToString(), out Colorspace space)) return false;
        if (!icc && space == Colorspace.RGB) space = Colorspace.sRGB;

        Span<double> v = stackalloc double[5];
        v.Clear();
        int count = Components(values, v, out bool slash);
        if (count == 0)
        {
            // "rgb(red)"
            string inner = values.ToString().Replace("(", "").Replace(")", "");
            return inner.Length > 0 && TryParse(inner, out color);
        }
        double x = v[0], y = v[1], z = v[2], alpha = Quantum.Range, black = 0.0;
        double hue = ((v[Hue(space) ? 0 : 2] % 360.0) + 360.0) % 360.0 / 360.0;
        hasAlpha |= slash;
        switch (space)
        {
            case Colorspace.Oklch: (x, y, z) = (Clamp(Quantum.Range * x), Clamp(Quantum.Range * y), Clamp(Quantum.Range * hue)); break;
            case Colorspace.Lab or Colorspace.Oklab or Colorspace.LCH or Colorspace.LCHab or Colorspace.LCHuv:
                x = Clamp(Quantum.Range * x / 100.0);
                y = count > 1 ? Clamp(scale * y + (Quantum.Range + 1.0) / 2.0) : 0.0;
                if (count > 2) z = Clamp(space is Colorspace.Lab or Colorspace.Oklab ? scale * z + (Quantum.Range + 1.0) / 2.0 : Quantum.Range * hue);
                break;
            default:
                if (Hue(space)) (x, y, z) = (Quantum.Range * hue, Quantum.Range * (y * (1.0 / 255.0)), Quantum.Range * (z * (1.0 / 255.0)));
                else (x, y, z) = (Clamp(scale * x), Clamp(scale * y), Clamp(scale * z));
                break;
        }
        if (count > 3)
        {
            if (space == Colorspace.CMYK) black = Clamp(scale * v[3]);
            else if (hasAlpha) alpha = Clamp((slash ? scale : Quantum.Range) * v[3]);
        }
        if (count > 4 && hasAlpha) alpha = Clamp(Quantum.Range * v[4]);
        if (space is Colorspace.Gray or Colorspace.LinearGray)
        {
            y = z = x;
            if (count > 1 && hasAlpha) alpha = Clamp(Quantum.Range * v[1]);
        }
        color = new(x, y, z, alpha, black, space, hasAlpha);
        if (space == Colorspace.Gray) color = color with { Colorspace = Colorspace.sRGB };
        else if (Hue(space)) color = ColorspaceTransform.Convert(color, Colorspace.sRGB);
        return true;

        static bool Hue(Colorspace c) => c is Colorspace.HCL or Colorspace.HSB or Colorspace.HSL or Colorspace.HSV or Colorspace.HWB;
        static double Clamp(double v) => double.IsNaN(v) ? 0.0 : (float)v;
    }

    /// <summary>ParseCSSColor(): up to five numbers; a percentage is one of 255.</summary>
    private static int Components(ReadOnlySpan<char> s, Span<double> values, out bool slash)
    {
        slash = false;
        int i = 0, p = 0;
        for (; i < values.Length; i++)
        {
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            int start = p;
            double v = (float)Geometry.ReadDouble(s, ref p);
            if (p == start) break;
            if (p < s.Length && s[p] == '%')
            {
                v *= 0.01 * 255.0;
                p++;
            }
            if (i == 0 && s[p..].StartsWith("deg", StringComparison.OrdinalIgnoreCase)) p += 3;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (p < s.Length && s[p] == ',') p++;
            if (p < s.Length && s[p] == '/')
            {
                slash = true;
                p++;
            }
            values[i] = v;
        }
        return i;
    }
}
