using System.Globalization;

namespace MagickSharp.Operators.Drawing;

/// <summary>Unicode values of PostScript glyph names, as FreeType's psnames module derives them.</summary>
internal static class GlyphNames
{
    private static readonly Lazy<Dictionary<string, int>> Adobe = new(Load);

    /// <summary>Names that get a second code point unless a glyph has it already.</summary>
    private static readonly (string Name, int Code)[] Extra =
    [
        ("Delta", 0x0394), ("Omega", 0x03A9), ("fraction", 0x2215), ("hyphen", 0x00AD), ("macron", 0x02C9), ("mu", 0x03BC),
        ("periodcentered", 0x2219), ("space", 0x00A0), ("Tcommaaccent", 0x021A), ("tcommaaccent", 0x021B),
    ];

    /// <summary>A character map for glyphs with these names, in order of character.</summary>
    public static SortedDictionary<int, int> Map(IReadOnlyList<string> names)
    {
        SortedDictionary<int, int> map = [];
        Dictionary<int, int> variants = [];
        for (int i = 0; i < names.Count; i++)
        {
            int code = Unicode(names[i], out bool variant);
            if (code != 0) (variant ? (IDictionary<int, int>)variants : map).TryAdd(code, i);
        }
        foreach ((string name, int code) in Extra)
        {
            int i = 0;
            while (i < names.Count && names[i] != name) i++;
            if (i < names.Count) map.TryAdd(code, i);
        }
        foreach ((int code, int glyph) in variants) map.TryAdd(code, glyph);
        return map;
    }

    /// <summary>ps_unicode_value(): 0 when unknown. "a.alt" is a variant of a.</summary>
    private static int Unicode(string name, out bool variant)
    {
        int dot = name.IndexOf('.', Math.Min(1, name.Length));
        variant = dot > 0;
        ReadOnlySpan<char> stem = variant ? name.AsSpan(0, dot) : name;
        if (stem.Length == 7 && stem.StartsWith("uni") && Hex(stem[3..], out int code)) return code;
        if (stem.Length is >= 5 and <= 7 && stem[0] == 'u' && Hex(stem[1..], out code)) return code;
        return Adobe.Value.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(stem, out code) ? code : 0;

        static bool Hex(ReadOnlySpan<char> s, out int value)
        {
            value = 0;
            return !s.ContainsAnyExcept("0123456789ABCDEF") && int.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }
    }

    private static Dictionary<string, int> Load()
    {
        Dictionary<string, int> names = new(4600);
        using Stream stream = typeof(GlyphNames).Assembly.GetManifestResourceStream("GlyphNames.txt")!;
        using StreamReader reader = new(stream);
        while (reader.ReadLine() is { } line)
        {
            int semicolon = line.IndexOf(';');
            if (line[0] != '#') names[line[..semicolon]] = int.Parse(line.AsSpan(semicolon + 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }
        return names;
    }
}
