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

    /// <summary>A name is for exactly this colour, not for one that rounds to it.</summary>
    public static string NameOf(in PixelColor color)
    {
        (byte r, byte g, byte b) = (Quantum.ToByte((float)color.Red), Quantum.ToByte((float)color.Green), Quantum.ToByte((float)color.Blue));
        bool isExact = Math.Abs(r * 257.0 - color.Red) < 1e-12 && Math.Abs(g * 257.0 - color.Green) < 1e-12 && Math.Abs(b * 257.0 - color.Blue) < 1e-12;
        return isExact && ByColor.TryGetValue((r, g, b), out string? name) ? name : $"#{r:X2}{g:X2}{b:X2}";
    }
}
