using System.Collections.Frozen;
using System.Globalization;

namespace MagickSharp;

/// <summary>Parses colour names, #hex (1 to 4 digits per channel) and rgb()/rgba()/gray()/cmyk() functions.</summary>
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

    private static bool TryHex(ReadOnlySpan<char> h, out PixelColor color)
    {
        color = default;
        int channels = h.Length switch
        {
            1 or 2 => 1, 3 or 6 or 9 or 12 or 24 => 3, 4 or 8 or 16 or 32 => 4, _ => 0,
        };
        if (channels == 0) return false;
        int digits = h.Length / channels;
        if (digits > 8) return false;
        double max = Math.Pow(16, digits) - 1;
        Span<double> v = stackalloc double[4];
        v[3] = Quantum.Range;
        for (int i = 0; i < channels; i++)
        {
            if (!ulong.TryParse(h.Slice(i * digits, digits), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out ulong x)) return false;
            v[i] = x * (Quantum.Range / max);
        }
        color = channels == 1 ? new(v[0], v[0], v[0]) : new(v[0], v[1], v[2], v[3], HasAlpha: channels == 4);
        return true;
    }

    private static bool TryFunction(ReadOnlySpan<char> s, int open, out PixelColor color)
    {
        color = default;
        string name = s[..open].Trim().ToString().ToLowerInvariant();
        int close = s.LastIndexOf(')');
        if (close < open) return false;
        string[] parts = s[(open + 1)..close].ToString()
            .Split([',', ' ', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Span<double> v = stackalloc double[5];
        if (parts.Length is 0 or > 5) return false;
        int colors = name switch
        {
            "gray" or "graya" => 1, "rgb" or "rgba" or "srgb" or "srgba" => 3, "cmyk" or "cmyka" => 4, _ => 0,
        };
        if (colors == 0 || parts.Length < colors) return false;
        for (int i = 0; i < parts.Length; i++)
        {
            int p = 0;
            double x = Geometry.ReadDouble(parts[i], ref p);
            if (p == 0) return false;
            bool percent = parts[i].EndsWith('%');
            v[i] = percent ? x * Quantum.Range / 100.0 : i < colors ? x * 257.0 : x * Quantum.Range;
        }
        bool hasAlpha = parts.Length > colors;
        double a = hasAlpha ? v[colors] : Quantum.Range;
        color = colors switch
        {
            1 => new(v[0], v[0], v[0], a, HasAlpha: hasAlpha),
            3 => new(v[0], v[1], v[2], a, HasAlpha: hasAlpha),
            _ => new(v[0], v[1], v[2], a, v[3], Colorspace.CMYK, hasAlpha),
        };
        return true;
    }
}
