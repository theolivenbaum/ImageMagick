using System.Globalization;

namespace MagickSharp;

/// <summary>Parses command-line option values the way MagickCore's option.c does (case, '-' and '_' insensitive).</summary>
public static class OptionParser
{
    public static T Enum<T>(string text) where T : struct, System.Enum
        => TryEnum(text, out T v) ? v : throw new MagickException($"unrecognized {typeof(T).Name} '{text}'");

    public static bool TryEnum<T>(string text, out T value) where T : struct, System.Enum
        => System.Enum.TryParse(Canonical<T>(text.Replace("-", "").Replace("_", "")), ignoreCase: true, out value)
            && !char.IsAsciiDigit(text.Length > 0 ? text[0] : '0');

    /// <summary>Second names that option.c accepts for some values.</summary>
    private static string Canonical<T>(string name) => (default(T), name.ToLowerInvariant()) switch
    {
        (VirtualPixelMethod, "none") => nameof(VirtualPixelMethod.Transparent),
        (VirtualPixelMethod, "constant") => nameof(VirtualPixelMethod.Background),
        (InterpolateMethod, "average4") => nameof(InterpolateMethod.Average),
        (InterpolateMethod, "nearestneighbor") => nameof(InterpolateMethod.Nearest),
        (FilterType, "hanning") => nameof(FilterType.Hann),
        (FilterType, "welsh") => nameof(FilterType.Welch),
        _ => name,
    };

    /// <summary>StringToDouble(): leading number, trailing text ignored.</summary>
    public static double Number(string text)
    {
        int p = 0;
        return Geometry.ReadDouble(text.AsSpan().TrimStart(), ref p);
    }

    /// <summary>StringToDoubleInterval(): a trailing % scales by <paramref name="interval"/>/100.</summary>
    public static double NumberOrPercent(string text, double interval)
        => text.Contains('%') ? Number(text) * interval / 100.0 : Number(text);

    public static int Integer(string text) => (int)Number(text);

    /// <summary>Splits "1,2 3" style argument lists.</summary>
    public static double[] Numbers(string text)
    {
        string[] parts = text.Split([',', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return Array.ConvertAll(parts, x => double.Parse(x.TrimEnd('%'), CultureInfo.InvariantCulture));
    }

    /// <summary>Channel lists: "RGB", "RGBA", "Red,Green", "All", with optional ",Sync".</summary>
    public static ChannelMask Channels(string text)
    {
        ChannelMask mask = ChannelMask.None;
        foreach (string part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "all": mask |= ChannelMask.All & ~ChannelMask.Sync; continue;
                case "default": mask |= ChannelMask.Default; continue;
                case "sync": mask |= ChannelMask.Sync; continue;
                case "alpha" or "a" or "opacity" or "matte": mask |= ChannelMask.Alpha; continue;
                case "red" or "cyan" or "gray" or "hue" or "0": mask |= ChannelMask.Red; continue;
                case "green" or "magenta" or "saturation" or "1": mask |= ChannelMask.Green; continue;
                case "blue" or "yellow" or "lightness" or "luminance" or "2": mask |= ChannelMask.Blue; continue;
                case "black" or "3": mask |= ChannelMask.Black; continue;
                case "index": mask |= ChannelMask.Index; continue;
            }
            foreach (char c in part.ToLowerInvariant())
            {
                mask |= c switch
                {
                    'r' or 'c' or 'h' or 'l' => ChannelMask.Red,
                    'g' or 'm' or 's' => ChannelMask.Green,
                    'b' or 'y' => ChannelMask.Blue,
                    'k' => ChannelMask.Black,
                    'a' or 'o' => ChannelMask.Alpha,
                    _ => throw new MagickException($"unrecognized channel type '{text}'"),
                };
            }
        }
        return mask;
    }
}
