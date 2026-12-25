using System.Collections.Frozen;

namespace MagickSharp.Coders.Formats;

/// <summary>QueryColorname(XPMCompliance): the colour names that XPM files may use.</summary>
internal static class XpmColors
{
    /// <summary>Names of color.c with XPMCompliance, besides gray0 to gray100.</summary>
    private const string Names = 
        "black red magenta cyan blue yellow white AliceBlue AntiqueWhite aquamarine azure beige bisque BlanchedAlmond "
        + "BlueViolet brown burlywood CadetBlue chartreuse chocolate coral CornflowerBlue cornsilk DarkGoldenrod DarkGreen "
        + "DarkKhaki DarkOliveGreen DarkOrange DarkOrchid DarkSalmon DarkSeaGreen DarkSlateBlue DarkSlateGray DarkTurquoise "
        + "DarkViolet DeepPink DeepSkyBlue DimGray DodgerBlue firebrick FloralWhite ForestGreen gainsboro GhostWhite gold "
        + "goldenrod gray green GreenYellow honeydew HotPink IndianRed ivory khaki lavender LavenderBlush LawnGreen LemonChiffon "
        + "LightBlue LightCoral LightCyan LightGoldenrod LightGoldenrodYellow LightGray LightPink LightSalmon LightSeaGreen "
        + "LightSkyBlue LightSlateBlue LightSlateGray LightSteelBlue LightYellow LimeGreen linen maroon MediumAquamarine "
        + "MediumBlue MediumForestGreen MediumGoldenRod MediumOrchid MediumPurple MediumSeaGreen MediumSlateBlue "
        + "MediumSpringGreen MediumTurquoise MediumVioletRed MidnightBlue MintCream MistyRose moccasin NavajoWhite navy NavyBlue "
        + "OldLace OliveDrab orange OrangeRed orchid PaleGoldenrod PaleGreen PaleTurquoise PaleVioletRed PapayaWhip PeachPuff "
        + "peru pink plum PowderBlue purple RosyBrown RoyalBlue SaddleBrown salmon SandyBrown SeaGreen seashell sienna SkyBlue "
        + "SlateBlue SlateGray snow SpringGreen SteelBlue tan thistle tomato turquoise violet VioletRed wheat WhiteSmoke "
        + "YellowGreen";

    private static readonly FrozenDictionary<(byte, byte, byte), string> ByColor = Build();

    private static FrozenDictionary<(byte, byte, byte), string> Build()
    {
        HashSet<string> known = [.. Names.Split(' ')];
        Dictionary<(byte, byte, byte), string> map = [];
        foreach ((string name, byte r, byte g, byte b, bool opaque) in ColorNames.All)
            if (opaque && (known.Contains(name) || name.StartsWith("gray", StringComparison.Ordinal) && name.Length > 4 && char.IsAsciiDigit(name[4]))) map.TryAdd((r, g, b), name);
        return map.ToFrozenDictionary();
    }

    public static string NameOf(uint rgb)
    {
        (byte r, byte g, byte b) = ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        return ByColor.TryGetValue((r, g, b), out string? name) ? name : $"#{r:X2}{g:X2}{b:X2}";
    }
}
