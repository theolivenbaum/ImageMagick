using System.Globalization;

namespace MagickSharp;

/// <summary>Parses command-line option values the way MagickCore's option.c does (case, '-' and '_' insensitive).</summary>
public static class OptionParser
{
    public static T Enum<T>(string text) where T : struct, System.Enum
        => TryEnum(text, out T v) ? v : throw new MagickException($"unrecognized {typeof(T).Name} '{text}'");

    public static bool TryEnum<T>(string text, out T value) where T : struct, System.Enum
    {
        string name = Canonical<T>(text.Replace("-", "").Replace("_", ""));
        return System.Enum.TryParse(name, ignoreCase: true, out value) && name.Length > 0 && !char.IsAsciiDigit(name[0]);
    }

    /// <summary>Second names that option.c accepts for some values.</summary>
    private static string Canonical<T>(string name) => (default(T), name.ToLowerInvariant()) switch
    {
        (Gravity, "none") or (Gravity, "forget") => nameof(Gravity.Undefined),
        (PixelIntensity, "mean") => nameof(PixelIntensity.Average),
        (VirtualPixelMethod, "none") => nameof(VirtualPixelMethod.Transparent),
        (VirtualPixelMethod, "constant") => nameof(VirtualPixelMethod.Background),
        (InterpolateMethod, "average4") => nameof(InterpolateMethod.Average),
        (InterpolateMethod, "nearestneighbor") => nameof(InterpolateMethod.Nearest),
        (FilterType, "hanning") => nameof(FilterType.Hann),
        (Colorspace, "cielab") => nameof(Colorspace.Lab),
        (ResolutionUnits, "1") or (DisposeMethod, "0") => "Undefined",
        (ResolutionUnits, "2") => nameof(ResolutionUnits.PixelsPerInch),
        (ResolutionUnits, "3") => nameof(ResolutionUnits.PixelsPerCentimeter),
        (DisposeMethod, "1") => nameof(DisposeMethod.None),
        (DisposeMethod, "2") => nameof(DisposeMethod.Background),
        (DisposeMethod, "3") => nameof(DisposeMethod.Previous),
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

    /// <summary>StringToArrayOfDoubles(): numbers with blanks or a comma between them.</summary>
    public static double[] Numbers(string text)
        => TryNumbers(text, out double[] values) ? values : throw new MagickException($"invalid list of numbers '{text}'");

    internal static bool TryNumbers(string text, out double[] values)
    {
        List<double> list = [];
        ReadOnlySpan<char> t = text;
        for (int p = 0; p < t.Length;)
        {
            while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
            int start = p;
            list.Add(Geometry.ReadDouble(t, ref p));
            if (p == start)
            {
                values = [];
                return false;
            }
            while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
            if (p < t.Length && t[p] == ',') p++;
            while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
        }
        // An empty text is a list, but the original fails to allocate it.
        values = [.. list];
        return values.Length > 0;
    }

    /// <summary>
    /// ParseChannelOption(): named channels ("RGB" shorthand, "Red,Green", "All" ...). As in the original, shorthand
    /// letters may be followed by a comma and names. "All" selects colour and alpha, without meta channels and the sync flag.
    /// </summary>
    public static ChannelMask Channels(string text)
    {
        if (TryNamedChannels(text, out ChannelMask mask)) return mask;
        mask = ChannelMask.None;
        if (text.Length == 0) throw new MagickException("unrecognized channel type ''");
        for (int i = 0; i < text.Length; i++)
        {
            switch (char.ToLowerInvariant(text[i]))
            {
                case 'r' or 'c': mask |= ChannelMask.Red; break;
                case 'g' or 'm': mask |= ChannelMask.Green; break;
                case 'b' or 'y': mask |= ChannelMask.Blue; break;
                case 'k': mask |= ChannelMask.Black; break;
                case 'a' or 'o': mask |= ChannelMask.Alpha; break;
                case ',' when TryNamedChannels(text.AsSpan(i + 1), out ChannelMask more): return mask | more;
                default: throw new MagickException($"unrecognized channel type '{text}'");
            }
        }
        return mask;
    }

    /// <summary>ParseCommandOption() for lists of channel names with commas or bars between; "!" takes a channel out again.</summary>
    private static bool TryNamedChannels(ReadOnlySpan<char> text, out ChannelMask mask)
    {
        mask = ChannelMask.None;
        if (text.IsEmpty) return false;
        char separator = text.Contains('|') ? '|' : ',';
        for (int p = 0; p >= 0;)
        {
            while (p < text.Length && (char.IsWhiteSpace(text[p]) || text[p] == separator)) p++;
            bool remove = p < text.Length && text[p] == '!';
            if (remove) p++;
            int start = p;
            while (p < text.Length && !char.IsWhiteSpace(text[p]) && text[p] != separator) p++;
            string name = text[start..p].ToString();
            if (!TryChannel(name, out ChannelMask channel) && !(name.Length > 1 && TryChannel(name[0] + name[1..].Replace("-", "").Replace("_", ""), out channel)))
                return false;
            mask = remove ? mask & ~channel : mask | channel;
            // What follows a blank is ignored up to the next separator.
            int next = text[p..].IndexOf(separator);
            p = next < 0 ? -1 : p + next;
        }
        return true;
    }

    private static bool TryChannel(string name, out ChannelMask channel)
    {
        channel = name.ToLowerInvariant() switch
        {
            "undefined" => ChannelMask.None,
            "all" => ChannelMask.CMYKA,
            "default" => ChannelMask.Default,
            "sync" => ChannelMask.Sync,
            "alpha" or "a" or "matte" => ChannelMask.Alpha,
            "red" or "r" or "cyan" or "c" or "gray" or "hue" or "h" => ChannelMask.Red,
            "green" or "g" or "magenta" or "m" or "saturation" or "s" or "chroma" => ChannelMask.Green,
            "blue" or "b" or "yellow" or "y" or "lightness" or "luminance" or "luminosity" or "l" => ChannelMask.Blue,
            "black" or "k" => ChannelMask.Black,
            "readmask" => (ChannelMask)0x40,
            "writemask" => (ChannelMask)0x80,
            // Neither a channel nor an error.
            "meta" => (ChannelMask)0x100,
            ['m', 'e', 't', 'a', .. var number] when IsNumber(number, 22, out int n) => (ChannelMask)((int)ChannelMask.Meta0 << n),
            // The number of a channel is the place of its bit.
            var number when IsNumber(number, 32, out int n) => (ChannelMask)(1 << n),
            _ => (ChannelMask)(-1),
        };
        return channel != (ChannelMask)(-1);

        static bool IsNumber(string text, int limit, out int n)
            => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n < limit && (text[0] != '0' || text.Length == 1);
    }
}
