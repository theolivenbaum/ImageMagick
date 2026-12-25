using System.Collections.Frozen;

namespace MagickSharp.Coders.Formats;

/// <summary>QueryColorname(XPMCompliance): the colour names that XPM files may use.</summary>
internal static class XpmColors
{
    private static readonly FrozenDictionary<(byte, byte, byte), string> ByColor = Build();

    private static FrozenDictionary<(byte, byte, byte), string> Build()
    {
        Dictionary<(byte, byte, byte), string> map = [];
        foreach ((string name, byte r, byte g, byte b, bool opaque, byte standards) in ColorNames.All)
            if (opaque && (standards & ColorNames.Xpm) != 0) map.TryAdd((r, g, b), name);
        return map.ToFrozenDictionary();
    }

    public static string NameOf(uint rgb)
    {
        (byte r, byte g, byte b) = ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        return ByColor.TryGetValue((r, g, b), out string? name) ? name : $"#{r:X2}{g:X2}{b:X2}";
    }
}
