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
        (Colorspace, "cielab") => nameof(Colorspace.Lab),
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

    /// <summary>
    /// ParseChannelOption(): named channels ("RGB" shorthand, "Red,Green", "All" ...). As in the original, shorthand
    /// letters may be followed by a comma and names. "All" selects colour and alpha, without meta channels and the sync flag.
    /// </summary>
    public static ChannelMask Channels(string text)
    {
        if (TryNamedChannels(text, out ChannelMask mask)) return mask;
        mask = ChannelMask.None;
        for (int i = 0; i < text.Length; i++)
        {
            switch (char.ToLowerInvariant(text[i]))
            {
                case 'r' or 'c': mask |= ChannelMask.Red; break;
                case 'g' or 'm': mask |= ChannelMask.Green; break;
                case 'b' or 'y': mask |= ChannelMask.Blue; break;
                case 'k': mask |= ChannelMask.Black; break;
                case 'a' or 'o': mask |= ChannelMask.Alpha; break;
                case ',' when TryNamedChannels(text[(i + 1)..], out ChannelMask more): return mask | more;
                default: throw new MagickException($"unrecognized channel type '{text}'");
            }
        }
        return mask;
    }

    /// <summary>A comma-separated list made of channel names only.</summary>
    private static bool TryNamedChannels(string text, out ChannelMask mask)
    {
        mask = ChannelMask.None;
        foreach (string part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "all": mask |= ChannelMask.CMYKA; break;
                case "default": mask |= ChannelMask.Default; break;
                case "readmask": mask |= (ChannelMask)0x40; break;
                case "writemask": mask |= (ChannelMask)0x80; break;
                case "compositemask": mask |= (ChannelMask)0x200; break;
                case "sync": mask |= ChannelMask.Sync; break;
                case "alpha" or "a" or "opacity" or "matte" or "transparency": mask |= ChannelMask.Alpha; break;
                case "red" or "r" or "cyan" or "c" or "gray" or "hue" or "h" or "0": mask |= ChannelMask.Red; break;
                case "green" or "g" or "magenta" or "m" or "saturation" or "s" or "chroma" or "1": mask |= ChannelMask.Green; break;
                case "blue" or "b" or "yellow" or "y" or "lightness" or "luminance" or "luminosity" or "l" or "2":
                    mask |= ChannelMask.Blue;
                    break;
                case "black" or "k" or "3": mask |= ChannelMask.Black; break;
                case "index": mask |= ChannelMask.Index; break;
                // Neither a channel nor an error.
                case "meta": mask |= (ChannelMask)0x100; break;
                case ['m', 'e', 't', 'a', .. var number] when int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n < 22:
                    mask |= (ChannelMask)((int)ChannelMask.Meta0 << n);
                    break;
                // The number of a channel is the place of its bit.
                case var number when int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n < 32:
                    mask |= (ChannelMask)(1 << n);
                    break;
                default: return false;
            }
        }
        return mask != ChannelMask.None;
    }
}
