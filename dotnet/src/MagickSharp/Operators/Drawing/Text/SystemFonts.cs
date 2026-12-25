using System.Buffers.Binary;
using System.Text;
using System.Xml;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// The installed fonts as fontconfig would list them: scanning, names, style, weight and width follow its fcfreetype.c. Of its
/// configuration, only the font folders and the file name filters are read.
/// </summary>
internal static class SystemFonts
{
    private const int MaxFiles = 50_000, MaxFaces = 256, MaxDepth = 16;

    /// <summary>One face, in the units of fontconfig.</summary>
    public sealed record Face(string File, int Index, string Family, string FullName, int Slant, int Width, int Weight, uint Hash);

    /// <summary>All faces, in the order of FcFontList().</summary>
    public static List<Face> List()
    {
        List<string> files = [];
        (List<string> folders, List<string> rejected) = ReadConfiguration();
        HashSet<string> seen = [];
        foreach (string folder in folders) Collect(folder, 0);
        List<Face>[] found = new List<Face>[files.Count];
        Parallel.For(0, files.Count, i => found[i] = Scan(files[i]));

        // The list comes out of a hash table with 67 buckets.
        List<Face> faces = [];
        for (int bucket = 0; bucket < 67; bucket++)
            foreach (List<Face> file in found)
                foreach (Face face in file)
                    if (face.Hash % 67 == bucket) faces.Add(face);
        return faces;

        void Collect(string folder, int depth)
        {
            if (depth > MaxDepth) return;
            string[] entries;
            try
            {
                if (!Directory.Exists(folder) || !seen.Add(Path.GetFullPath(folder))) return;
                entries = Directory.GetFileSystemEntries(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return;
            }
            Array.Sort(entries, StringComparer.Ordinal);
            List<string> below = [];
            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                if (name.StartsWith('.')) continue;
                if (Directory.Exists(entry)) below.Add(entry);
                else if (files.Count < MaxFiles && !rejected.Any(r => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(r, entry, ignoreCase: false))) files.Add(entry);
            }
            foreach (string entry in below) Collect(entry, depth + 1);
        }
    }

    private static (List<string> Folders, List<string> Rejected) ReadConfiguration()
    {
        List<string> folders = [], rejected = [];
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".local/share");
        if (OperatingSystem.IsWindows()) folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
        else if (OperatingSystem.IsMacOS()) folders.AddRange(["/System/Library/Fonts", "/Library/Fonts", Path.Combine(home, "Library/Fonts")]);
        else
        {
            Read(Environment.GetEnvironmentVariable("FONTCONFIG_FILE") is { Length: > 0 } f ? f : "/etc/fonts/fonts.conf", 0);
            if (folders.Count == 0) folders.AddRange(["/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(data, "fonts"), Path.Combine(home, ".fonts")]);
        }
        return (folders, rejected);

        void Read(string path, int depth)
        {
            if (depth > 8) return;
            if (Directory.Exists(path))
            {
                string[] parts = Directory.GetFiles(path, "*.conf");
                Array.Sort(parts, StringComparer.Ordinal);
                foreach (string part in parts)
                    if (char.IsAsciiDigit(Path.GetFileName(part)[0])) Read(part, depth + 1);
                return;
            }
            if (!File.Exists(path)) return;
            try
            {
                using XmlReader r = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 1 << 22 });
                bool reject = false;
                while (r.Read())
                {
                    if (r.Name == "rejectfont") reject = r.NodeType == XmlNodeType.Element && !r.IsEmptyElement;
                    if (r.NodeType != XmlNodeType.Element) continue;
                    if (r.Name == "glob" && reject) rejected.Add(r.ReadString().Trim());
                    if (r.Name is not ("dir" or "include")) continue;
                    bool folder = r.Name == "dir";
                    string? prefix = r.GetAttribute("prefix");
                    string value = r.ReadString().Trim();
                    if (value.StartsWith('~')) value = home + value[1..];
                    else if (!Path.IsPathRooted(value))
                        value = Path.Combine(prefix == "xdg" ? folder ? data : Path.Combine(home, ".config") : Path.GetDirectoryName(path)!, value);
                    if (!folder) Read(value, depth + 1);
                    else if (!folders.Contains(value)) folders.Add(value);
                }
            }
            catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
            {
                // fontconfig also goes on with what it could read.
            }
        }
    }

    private static List<Face> Scan(string file)
    {
        List<Face> faces = [];
        try
        {
            using FileStream s = new(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            Span<byte> start = stackalloc byte[32];
            if (s.ReadAtLeast(start, 32, throwOnEndOfStream: false) < 32) return faces;
            if (Type1Font.Matches(start))
            {
                if (s.Length <= 1 << 26) faces.Add(ScanType1(file, File.ReadAllBytes(file)));
                return faces;
            }
            if (!start.StartsWith("ttcf"u8))
            {
                if (ScanSfnt(s, file, 0, 0) is { } face) faces.Add(face);
                return faces;
            }
            int count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(start[8..]), MaxFaces);
            byte[] offsets = Bytes(s, 12, count * 4);
            for (int i = 0; i < count; i++)
                if (ScanSfnt(s, file, i, BinaryPrimitives.ReadUInt32BigEndian(offsets.AsSpan(i * 4))) is { } face) faces.Add(face);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MagickException or ArgumentException or IndexOutOfRangeException)
        {
            // Not a font, or a broken one.
        }
        return faces;
    }

    private static byte[] Bytes(FileStream s, long offset, long length)
    {
        if (offset < 0 || length < 0 || offset + length > s.Length || length > 1 << 24) throw new MagickException("font table out of bounds");
        byte[] b = new byte[length];
        s.Position = offset;
        s.ReadExactly(b);
        return b;
    }

    private static Face ScanType1(string file, byte[] data)
    {
        Type1Font font = Type1Font.Parse(data, programs: false);
        string family = font.FamilyName ?? font.FontName ?? Path.GetFileNameWithoutExtension(file);
        string style = Type1Style(font);
        int weight = font.Weight is { } w ? Constant(w, Weights, whole: true) : -1;
        return Make(file, 0, [(family, "en")], [(style, "en")], [($"{family.TrimEnd()} {style.TrimStart()}", "en")], weight, -1, font.ItalicAngle != 0,
            font.Weight is "Bold" or "Black");
    }

    /// <summary>What FreeType makes the style name: the part of the full name after the family.</summary>
    private static string Type1Style(Type1Font font)
    {
        if (font.FamilyName is { } family && font.FullName is { } full)
        {
            int f = 0, i = 0;
            while (i < full.Length)
            {
                if (f < family.Length && full[i] == family[f]) (f, i) = (f + 1, i + 1);
                else if (full[i] is ' ' or '-') i++;
                else if (f < family.Length && family[f] is ' ' or '-') f++;
                else if (f >= family.Length) return full[i..];
                else return font.Weight ?? "Regular";
            }
            return "Regular";
        }
        return font.Weight ?? "Regular";
    }

    private static Face? ScanSfnt(FileStream s, string file, int index, long directory)
    {
        byte[] top = Bytes(s, directory, 12);
        if (BinaryPrimitives.ReadUInt32BigEndian(top) is not (0x00010000 or 0x4F54544F or 0x74727565 or 0x00020000)) return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(top.AsSpan(4));
        byte[] records = Bytes(s, directory + 12, count * 16);
        byte[]? os2 = Table("OS/2"u8, 100), head = Table("head"u8, 54), names = Table("name"u8, 1 << 22);
        int weight = -1, width = -1;
        if (os2 is { Length: >= 68 } && BinaryPrimitives.ReadUInt16BigEndian(os2) != 0xFFFF)
        {
            weight = Weight(BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(4)));
            width = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(6)) is var w and >= 1 and <= 9 ? Widths[w - 1] : -1;
        }
        bool bold = false, italic = false;
        if (os2 is { Length: >= 68 })
        {
            int selection = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(62));
            (italic, bold) = ((selection & 0x201) != 0, (selection & 0x20) != 0);
        }
        else if (head is { Length: >= 46 })
        {
            int style = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(44));
            (bold, italic) = ((style & 1) != 0, (style & 2) != 0);
        }
        (List<(string, string?)> families, List<(string, string?)> styles, List<(string, string?)> full) = Names(names ?? []);
        if (families.Count == 0) families.Add((Path.GetFileNameWithoutExtension(file), "en"));
        if (styles.Count == 0) styles.Add((bold ? italic ? "Bold Italic" : "Bold" : italic ? "Italic" : "Regular", "en"));
        if (full.Count == 0) full.Add(($"{English(families).TrimEnd()} {English(styles).TrimStart()}", "en"));
        return Make(file, index, families, styles, full, weight, width, italic, bold);

        byte[]? Table(ReadOnlySpan<byte> tag, int limit)
        {
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> r = records.AsSpan(i * 16, 16);
                if (r[..4].SequenceEqual(tag))
                    return Bytes(s, BinaryPrimitives.ReadUInt32BigEndian(r[8..]), Math.Min(BinaryPrimitives.ReadUInt32BigEndian(r[12..]), limit));
            }
            return null;
        }
    }

    private static string English(List<(string Text, string? Language)> names)
    {
        foreach ((string text, string? language) in names) if (language == "en") return text;
        return names[0].Text;
    }

    private static Face Make(string file, int index, List<(string Text, string? Language)> families, List<(string Text, string? Language)> styles,
        List<(string Text, string? Language)> full, int weight, int width, bool italic, bool bold)
    {
        int slant = -1;
        foreach ((string style, _) in styles)
        {
            if (weight < 0) weight = Constant(style, Weights, whole: false);
            if (width < 0) width = Constant(style, WidthNames, whole: false);
            if (slant < 0) slant = Constant(style, Slants, whole: false);
        }
        if (slant < 0) slant = italic ? 100 : 0;
        if (weight < 0) weight = bold ? 200 : 100;
        if (width < 0) width = 100;
        uint hash = (uint)(slant ^ width ^ weight ^ index) ^ Hash(file);
        foreach (var list in (ReadOnlySpan<List<(string, string?)>>)[families, styles, full])
            foreach ((string text, _) in list) hash ^= Hash(text);
        return new(file, index, English(families), English(full), slant, width, weight, hash);
    }

    /// <summary>FcStrHashIgnoreCase().</summary>
    private static uint Hash(string s)
    {
        uint h = 0;
        foreach (byte c in Encoding.UTF8.GetBytes(s.ToLowerInvariant())) h = h << 3 ^ h >> 3 ^ c;
        return h;
    }

    /// <summary>Families, styles and full names with their language, the preferred ones first.</summary>
    private static (List<(string, string?)>, List<(string, string?)>, List<(string, string?)>) Names(ReadOnlySpan<byte> t)
    {
        List<(string, string?)> families = [], styles = [], full = [];
        if (t.Length < 6) return (families, styles, full);
        int count = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(t[2..]), (t.Length - 6) / 12), text = BinaryPrimitives.ReadUInt16BigEndian(t[4..]);
        List<(int Platform, int Name, int Encoding, int Language, int Index, int Offset, int Length)> records = [];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = t.Slice(6 + i * 12, 12);
            int offset = text + U16(r, 10), length = U16(r, 8);
            // FreeType drops empty names and names outside of the table.
            if (length > 0 && offset + length <= t.Length) records.Add((U16(r, 0), U16(r, 6), U16(r, 2), U16(r, 4), i, offset, length));
        }
        records.Sort(static (a, b) =>
        {
            int c = a.Platform.CompareTo(b.Platform);
            if (c == 0) c = a.Name.CompareTo(b.Name);
            if (c == 0) c = a.Encoding.CompareTo(b.Encoding);
            if (c == 0 && a.Language != b.Language) c = IsEnglish(a.Platform, a.Language) ? IsEnglish(b.Platform, b.Language) ? a.Language.CompareTo(b.Language) : -1
                : IsEnglish(b.Platform, b.Language) ? 1 : a.Language.CompareTo(b.Language);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        });
        foreach (int platform in (ReadOnlySpan<int>)[3, 0, 1, 2])
            foreach (int name in (ReadOnlySpan<int>)[21, 16, 1, 18, 4, 22, 17, 2])
                foreach (var r in records)
                {
                    if (r.Platform != platform || r.Name != name) continue;
                    ReadOnlySpan<byte> raw = t.Slice(r.Offset, r.Length);
                    if (Decode(raw, platform, r.Encoding, r.Language)?.Trim(' ') is not { Length: > 0 } value) continue;
                    List<(string, string?)> list = name is 21 or 16 or 1 ? families : name is 18 or 4 ? full : styles;
                    string plain = Plain(value);
                    if (list.Exists(x => Plain(x.Item1) == plain)) continue;
                    string? language = platform == 0 ? null : IsEnglish(platform, r.Language) && !(platform == 1 && LooksLikeShiftJis(raw)) ? "en" : platform == 2 ? null : "other";
                    list.Add((value, language));
                }
        return (families, styles, full);

        static int U16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt16BigEndian(s[at..]);
    }

    private static string Plain(string s) => s.Replace(" ", "").ToLowerInvariant();

    private static bool IsEnglish(int platform, int language) => platform switch { 1 => language == 0, 3 => (language & 0x3FF) == 9, _ => false };

    private static string? Decode(ReadOnlySpan<byte> s, int platform, int encoding, int language)
    {
        int page = (platform, encoding) switch
        {
            (0, _) or (3, 0 or 1 or 10) or (2, 1) => 1201,
            (1, 0) => language == 11 || language == 0 && LooksLikeShiftJis(s) ? 932 : language >= 0x100 ? -1 : 10000,
            (1, 1) or (3, 2) => 932,
            (3, 3) => 54936,
            (3, 4) => 950,
            (3, 5) => 949,
            (3, 6) => 1361,
            (2, 0 or 2) => 28591,
            _ => -1,
        };
        if (page < 0) return null;
        string text = (page switch
        {
            1201 => Encoding.BigEndianUnicode,
            28591 => Encoding.Latin1,
            _ => CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.Latin1,
        }).GetString(s);
        int end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    }

    /// <summary>FcLooksLikeSJIS(): Mac names marked Roman that are really Japanese have many bytes above 127.</summary>
    private static bool LooksLikeShiftJis(ReadOnlySpan<byte> s)
    {
        int high = 0;
        foreach (byte c in s) if (c >= 0x80) high++;
        return high * 2 > s.Length - high;
    }

    private static readonly int[] Widths = [50, 63, 75, 87, 100, 113, 125, 150, 200];

    private static readonly (string Name, int Value)[] Weights =
    [
        ("thin", 0), ("extralight", 40), ("ultralight", 40), ("demilight", 55), ("semilight", 55), ("light", 50), ("book", 75), ("regular", 80),
        ("normal", 80), ("medium", 100), ("demibold", 180), ("demi", 180), ("semibold", 180), ("extrabold", 205), ("superbold", 205), ("ultrabold", 205),
        ("bold", 200), ("ultrablack", 215), ("superblack", 215), ("extrablack", 215), ("<ultra", 205), ("black", 210), ("heavy", 210),
    ];

    private static readonly (string Name, int Value)[] WidthNames =
    [
        ("ultracondensed", 50), ("extracondensed", 63), ("semicondensed", 87), ("condensed", 75), ("normal", 100), ("semiexpanded", 113),
        ("extraexpanded", 150), ("ultraexpanded", 200), ("expanded", 125), ("extended", 125),
    ];

    private static readonly (string Name, int Value)[] Slants = [("italic", 100), ("kursiv", 100), ("oblique", 110)];

    /// <summary>The first name that is all of the text, or in it. "&lt;ultra" has to be a word of its own.</summary>
    private static int Constant(string text, (string Name, int Value)[] names, bool whole)
    {
        string plain = Plain(text);
        foreach ((string name, int value) in names)
        {
            if (whole ? plain == name : name[0] == '<' ? text.ToLowerInvariant().Split(' ', '-', '_', ',').Contains(name[1..]) : plain.Contains(name, StringComparison.Ordinal))
                return value;
        }
        return -1;
    }

    /// <summary>FcWeightFromOpenTypeDouble(), without the fraction that nobody uses.</summary>
    private static int Weight(int w)
    {
        ReadOnlySpan<(int Open, int Value)> map = [(0, 0), (100, 0), (200, 40), (300, 50), (350, 55), (380, 75), (400, 80), (500, 100), (600, 180), (700, 200), (800, 205), (900, 210), (1000, 215)];
        w = Math.Min(w, 1000);
        for (int i = 1; i < map.Length; i++)
            if (w <= map[i].Open)
                return w == map[i].Open ? map[i].Value
                    : (int)(map[i - 1].Value + (w - map[i - 1].Open) * (double)(map[i].Value - map[i - 1].Value) / (map[i].Open - map[i - 1].Open));
        return 215;
    }
}
