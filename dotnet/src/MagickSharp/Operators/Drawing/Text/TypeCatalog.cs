using System.Globalization;
using System.Text;
using System.Xml;

namespace MagickSharp.Operators.Drawing;

internal enum FontStyle { Undefined, Normal, Italic, Oblique, Any }

internal enum FontStretch
{
    Undefined, Normal, UltraCondensed, ExtraCondensed, Condensed, SemiCondensed, SemiExpanded, Expanded, ExtraExpanded, UltraExpanded, Any,
}

/// <summary>A named font (MagickCore's TypeInfo).</summary>
internal sealed record FontType(string Name, string? Family, FontStyle Style, FontStretch Stretch, int Weight, string? File, int Index, string Source, bool Hidden = false);

/// <summary>Port of MagickCore/type.c: fonts by name, and the nearest font of a family.</summary>
internal static class TypeCatalog
{
    private static readonly Lazy<SortedDictionary<string, FontType>> Types = new(Load);

    /// <summary>The first type with a file, by name.</summary>
    public static FontType? Default => Types.Value.Values.FirstOrDefault(static t => t.File is not null) ?? Types.Value.Values.FirstOrDefault();

    public static FontType? Find(string name) => Types.Value.GetValueOrDefault(name);

    private static SortedDictionary<string, FontType> Load()
    {
        SortedDictionary<string, FontType> types = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? folder in (ReadOnlySpan<string?>)[Environment.GetEnvironmentVariable("MAGICK_CONFIGURE_PATH"), Environment.GetEnvironmentVariable("MAGICK_FONT_PATH")])
            if (!string.IsNullOrEmpty(folder)) ReadMap(Path.Combine(folder, "type.xml"), 0);
        if (types.Count == 0)
            foreach (string name in (ReadOnlySpan<string>)["fixed", "helvetica"])
                types[name] = new(name, "helvetica", FontStyle.Undefined, FontStretch.Undefined, 0, null, 0, "built-in", Hidden: true);
        foreach (SystemFonts.Face f in SystemFonts.List())
        {
            string name = f.FullName.Replace(' ', '-');
            types[name] = new(name, f.Family, f.Slant switch { 100 => FontStyle.Italic, 110 => FontStyle.Oblique, _ => FontStyle.Normal },
                f.Width switch
                {
                    >= 200 => FontStretch.UltraExpanded, >= 150 => FontStretch.ExtraExpanded, >= 125 => FontStretch.Expanded, >= 113 => FontStretch.SemiExpanded,
                    >= 100 => FontStretch.Normal, >= 87 => FontStretch.SemiCondensed, >= 75 => FontStretch.Condensed, >= 63 => FontStretch.ExtraCondensed,
                    >= 50 => FontStretch.UltraCondensed, _ => FontStretch.Normal,
                },
                f.Weight switch { >= 210 => 900, >= 205 => 800, >= 200 => 700, >= 180 => 600, >= 100 => 500, >= 80 => 400, >= 50 => 300, >= 40 => 200, _ => 100 },
                f.File, f.Index, "System Fonts");
        }
        return types;

        void ReadMap(string path, int depth)
        {
            if (depth > 16 || !File.Exists(path)) return;
            try
            {
                using XmlReader r = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 1 << 24 });
                string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
                while (r.Read())
                {
                    if (r.NodeType != XmlNodeType.Element) continue;
                    if (r.Name == "include" && r.GetAttribute("file") is { } file) ReadMap(Path.Combine(folder, file), depth + 1);
                    if (r.Name != "type" || r.GetAttribute("name") is not { } name) continue;
                    string? glyphs = r.GetAttribute("glyphs");
                    if (glyphs is not null && !File.Exists(glyphs) && !File.Exists(glyphs = folder + "/" + glyphs)) continue;
                    types[name] = new(name, r.GetAttribute("family"), Enum<FontStyle>(r.GetAttribute("style")), Enum<FontStretch>(r.GetAttribute("stretch")),
                        r.GetAttribute("weight") is { } w ? Weight(w) : 0, glyphs, int.TryParse(r.GetAttribute("face"), out int face) ? face : 0, path,
                        r.GetAttribute("stealth") is { } s && s.Equals("true", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
            {
                // The original warns and goes on with the types it has.
            }
        }

        static T Enum<T>(string? text) where T : struct, System.Enum => text is not null && OptionParser.TryEnum(text, out T v) ? v : default;
    }

    /// <summary>A weight by name or number.</summary>
    public static int Weight(string text) => text.Replace("-", "").ToLowerInvariant() switch
    {
        "undefined" => 0, "thin" => 100, "extralight" or "ultralight" => 200, "light" => 300, "normal" or "regular" => 400, "medium" => 500,
        "demibold" or "semibold" => 600, "bold" => 700, "extrabold" or "ultrabold" => 800, "heavy" or "black" => 900,
        _ => int.TryParse(text.AsSpan(0, text.AsSpan().IndexOfAnyExceptInRange('0', '9') is var n and >= 0 ? n : text.Length), out int v) ? v : 0,
    };

    /// <summary>GetTypeInfoByFamily(): an exact match, else the closest type of the family, else a substitute. A null family means Arial or Helvetica.</summary>
    public static FontType? FindFamily(string? family, FontStyle style, FontStretch stretch, int weight)
    {
        int wanted = weight == 0 ? 400 : weight;
        FontType[] members = [.. Types.Value.Values.Where(t => t.Family is { } f && (family is null ? Same(f, "arial") || Same(f, "helvetica") : Same(f, family)))];
        foreach (FontType t in members)
            if ((style is FontStyle.Undefined or FontStyle.Any || t.Style == style) && (stretch is FontStretch.Undefined or FontStretch.Any || t.Stretch == stretch) && t.Weight == wanted)
                return t;
        FontType? best = null;
        long high = 0;
        foreach (FontType t in members)
        {
            long score = 0;
            if (style is FontStyle.Undefined or FontStyle.Any || t.Style == style) score += 32;
            else if (style is FontStyle.Italic or FontStyle.Oblique && t.Style is FontStyle.Italic or FontStyle.Oblique) score += 25;
            score += 16 * (800 - Math.Abs(Math.Min(wanted, 900) - t.Weight)) / 800;
            const int range = FontStretch.UltraExpanded - FontStretch.Normal;
            score += stretch is FontStretch.Undefined or FontStretch.Any ? 8 : 8 * (range - Math.Abs(stretch - t.Stretch)) / range;
            if (score > high) (high, best) = (score, t);
        }
        if (best is not null || family is null) return best;
        string? substitute = family.ToLowerInvariant() switch
        {
            "fixed" or "modern" or "monotype corsiva" or "system" or "terminal" => "courier",
            "news gothic" => "helvetica",
            "wingdings" => "symbol",
            _ => null,
        };
        return (substitute is null ? null : FindFamily(substitute, style, stretch, weight)) ?? FindFamily(null, style, stretch, weight);
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>RenderType(): the file and face that text with these settings is drawn with.</summary>
    public static (string File, int Index) Select(DrawInfo info)
    {
        FontType? type = null;
        if (info.Font is { Length: > 0 } font)
        {
            if (font[0] == '@' || File.Exists(font)) return FontSource.SplitIndex(font.TrimStart('@'), font[0] == '@');
            if (font[0] is '-' or '^') throw new NotSupportedException($"X11 and PostScript server fonts are not supported `{font}'");
            type = Find(font);
        }
        if (type is null && info.Family is { } family) type = SelectFamily(family, info);
        type ??= FindFamily(null, info.Style, info.Stretch, info.Weight) ?? Default;
        // The built-in types have no glyphs.
        if (type is { File: null } && !(info.Font is { } name && Same(name, type.Name))) type = Default;
        return type?.File is { } file ? (file, type.Index) : throw new MagickException($"unable to read font `{info.Font ?? info.Family}'");
    }

    private static FontType? SelectFamily(string family, DrawInfo info)
    {
        if (family.AsSpan().IndexOfAny(",'\"") < 0) return FindFamily(family, info.Style, info.Stretch, info.Weight);
        for (int i = 0; ;)
        {
            while (i < family.Length && (char.IsWhiteSpace(family[i]) || family[i] == ',')) i++;
            if (i >= family.Length) break;
            string name;
            if (family[i] is '\'' or '"')
            {
                int end = family.IndexOf(family[i], i + 1);
                if (end < 0) end = family.Length;
                name = family[(i + 1)..end];
                i = Math.Min(end + 1, family.Length);
            }
            else
            {
                int end = family.IndexOf(',', i);
                if (end < 0) end = family.Length;
                name = family[i..end].TrimEnd();
                i = end;
            }
            if (FindFamily(name, info.Style, info.Stretch, info.Weight) is { Family: { } found } t && Same(found, name)) return t;
        }
        // Then word by word, and the last word counts even when it only finds a substitute.
        FontType? last = null;
        foreach (string word in SplitWords(family))
        {
            string name = word.Replace(",", "");
            last = FindFamily(name, info.Style, info.Stretch, info.Weight);
            if (last?.Family is { } found && Same(found, name)) break;
        }
        return last;
    }

    /// <summary>StringToArgv(): words, with quotes around those that contain blanks.</summary>
    private static List<string> SplitWords(string text)
    {
        List<string> words = [];
        for (int i = 0; ;)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) return words;
            int start = i;
            if (text[i] is '"' or '\'')
            {
                char quote = text[i++];
                while (i < text.Length && text[i] != quote) i++;
                words.Add(text[(start + 1)..i]);
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                words.Add(text[start..i]);
            }
        }
    }

    /// <summary>ListTypeInfo(): the text of "-list font".</summary>
    public static string List()
    {
        StringBuilder b = new();
        string? source = null;
        foreach (FontType t in Types.Value.Values.Where(static t => !t.Hidden).OrderBy(static t => t.Source, StringComparer.OrdinalIgnoreCase).ThenBy(static t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (source is null || !Same(source, t.Source)) b.Append(CultureInfo.InvariantCulture, $"\nPath: {t.Source}\n");
            source = t.Source;
            b.Append(CultureInfo.InvariantCulture, $"  Font: {t.Name}\n    family: {t.Family ?? "not defined"}\n    style: {t.Style}\n    stretch: {t.Stretch}\n");
            b.Append(CultureInfo.InvariantCulture, $"    weight: {t.Weight}\n    metrics: not defined\n    glyphs: {t.File ?? "not defined"}\n    index: {t.Index}\n");
        }
        return b.ToString();
    }
}
