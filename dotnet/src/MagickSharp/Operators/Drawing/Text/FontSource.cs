using System.Buffers.Binary;
using HarfBuzz;

namespace MagickSharp.Operators.Drawing;

/// <summary>A font file: glyph lookup, the vertical metrics FreeType would report, and legacy kerning.</summary>
internal sealed class FontSource
{
    private const int MaxCachedFonts = 8, MaxCachedSizes = 4;

    private static readonly Lock CacheLock = new();
    private static readonly List<(string Path, int Index, DateTime Time, long Length, FontSource Font)> Cache = [];

    private readonly Lock _lock = new();
    private readonly List<FontSize> _sizes = [];
    private readonly Dictionary<uint, int>? _kerning;

    public readonly FontFace Face;
    public readonly int UnitsPerEm, Ascender, Descender, Height, MaxAdvance, UnderlinePosition, UnderlineThickness;

    /// <summary>Glyphs that are drawn as two others. Only Type 1 fonts have them here.</summary>
    public readonly Dictionary<int, (int Letter, int Accent)>? Composites;

    /// <summary>Point flags of TrueType outlines; null for other formats.</summary>
    public readonly GlyphFlags? Flags;

    /// <summary>Unhinted TrueType outlines; null for other formats.</summary>
    public readonly GlyphPoints? Points;

    /// <summary>False for a font of bitmaps only.</summary>
    public readonly bool Scalable = true;
    public readonly EmbeddedBitmaps? Bitmaps;

    public bool HasKerning => _kerning is not null;

    private FontSource(byte[] data, int index)
    {
        if (Type1Font.Matches(data))
        {
            Type1Font type1 = Type1Font.Parse(data);
            if (!FontFace.TryLoad(Type1Converter.ToOpenType(type1, out MaxAdvance, out Composites), 0, out FontFace? converted)) throw new MagickException("unable to read font");
            Face = converted;
            (UnitsPerEm, Ascender, Descender) = (type1.UnitsPerEm, type1.Top, type1.Bottom);
            Height = Math.Max(UnitsPerEm * 12 / 10, Ascender - Descender);
            (UnderlinePosition, UnderlineThickness) = (type1.UnderlinePosition, type1.UnderlineThickness);
            return;
        }
        // Light mode uses the automatic hinter even when a TrueType font has instructions. The hinting library prefers
        // instructions, so those are hidden from it.
        HideInstructions(data, index);
        if (!FontFace.TryLoad(data, index, out FontFace? face)) throw new MagickException("unable to read font");
        Face = face;
        ReadOnlySpan<byte> head = Table(data, index, "head"u8), hhea = Table(data, index, "hhea"u8);
        ReadOnlySpan<byte> os2 = Table(data, index, "OS/2"u8), post = Table(data, index, "post"u8);
        if (head.Length < 54 || hhea.Length < 36) throw new MagickException("font has no usable metrics");
        UnitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head[18..]);
        if (UnitsPerEm == 0) throw new MagickException("font has no units per em");
        MaxAdvance = Short(hhea, 10);
        bool hasOs2 = os2.Length >= 78;
        bool typographic = hasOs2 && (os2[63] & 0x80) != 0;
        (Ascender, Descender, Height) = (Short(hhea, 4), Short(hhea, 6), Short(hhea, 4) - Short(hhea, 6) + Short(hhea, 8));
        if (typographic || (hasOs2 && Ascender == 0 && Descender == 0 && (Short(os2, 68) != 0 || Short(os2, 70) != 0)))
            (Ascender, Descender, Height) = (Short(os2, 68), Short(os2, 70), Short(os2, 68) - Short(os2, 70) + Short(os2, 72));
        else if (hasOs2 && Ascender == 0 && Descender == 0)
            (Ascender, Descender, Height) = (Short(os2, 74), -Short(os2, 76), Short(os2, 74) + Short(os2, 76));
        if (post.Length >= 12)
        {
            UnderlineThickness = Short(post, 10);
            UnderlinePosition = (short)(Short(post, 8) - UnderlineThickness / 2);
        }
        if (Range(data, index, "glyf"u8) is { } glyf && Range(data, index, "loca"u8) is { } loca)
        {
            Flags = new GlyphFlags(data.AsMemory(glyf), data.AsMemory(loca), Short(head, 50) != 0);
            if (Range(data, index, "hmtx"u8) is { } hmtx)
                Points = new GlyphPoints(data.AsMemory(glyf), data.AsMemory(loca), data.AsMemory(hmtx), (ushort)Short(hhea, 34), Short(head, 50) != 0);
        }
        Scalable = Range(data, index, "glyf"u8) is not null || Range(data, index, "CFF "u8) is not null || Range(data, index, "CFF2"u8) is not null;
        (Range? list, Range? images) = (Range(data, index, "CBLC"u8), Range(data, index, "CBDT"u8));
        if (list is null) (list, images) = (Range(data, index, "EBLC"u8), Range(data, index, "EBDT"u8));
        bool sbix = list is null;
        if (sbix) list = images = Range(data, index, "sbix"u8);
        if (list is { } where && images is { } bits)
            Bitmaps = new EmbeddedBitmaps(data.AsMemory(where), data.AsMemory(bits), sbix, UnitsPerEm, Short(hhea, 4), Short(hhea, 6),
                Short(hhea, 4) - Short(hhea, 6) + Short(hhea, 8), g => g < 0 ? MaxAdvance : (int)Face.GetAdvanceWidth(new((ushort)g)), g => Points?.Origin(g));
        if (Bitmaps is { Strikes.Count: 0 }) Bitmaps = null;
        if (!Scalable && Bitmaps is null) throw new MagickException("font has no glyphs");
        _kerning = ReadKerning(Table(data, index, "kern"u8));
    }

    /// <summary>Splits "file[n]", which selects a face of a collection. Without <paramref name="always"/> a file of the full name wins.</summary>
    public static (string Path, int Index) SplitIndex(string path, bool always)
    {
        int bracket = path.LastIndexOf('[');
        return (always || !File.Exists(path)) && bracket > 0 && path.EndsWith(']') && int.TryParse(path.AsSpan(bracket + 1, path.Length - bracket - 2), out int face)
            ? (path[..bracket], face) : (path, 0);
    }

    /// <summary>Opens a font file, or one used recently.</summary>
    public static FontSource Open(string path, int index)
    {
        FileInfo info = new(path);
        if (!info.Exists) throw new MagickException($"unable to read font `{path}'");
        lock (CacheLock)
        {
            for (int i = 0; i < Cache.Count; i++)
            {
                var c = Cache[i];
                if (c.Path != path || c.Index != index || c.Time != info.LastWriteTimeUtc || c.Length != info.Length) continue;
                Cache.RemoveAt(i);
                Cache.Add(c);
                return c.Font;
            }
        }
        FontSource font;
        try
        {
            font = new FontSource(File.ReadAllBytes(path), index);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            throw new MagickException($"unable to read font `{path}': {e.Message}");
        }
        lock (CacheLock)
        {
            if (Cache.Count == MaxCachedFonts) Cache.RemoveAt(0);
            Cache.Add((path, index, info.LastWriteTimeUtc, info.Length, font));
        }
        return font;
    }

    /// <summary>The font at a size in 26.6 pixels per em.</summary>
    public FontSize Size(int width, int height, bool hinted)
    {
        Strike? strike = Bitmaps?.Match(width, height);
        if (strike is { } found) (width, height) = (found.XPixelsPerEm * 64, found.YPixelsPerEm * 64);
        else if (!Scalable) throw new MagickException("unable to read font: it has bitmaps, but not of this size");
        lock (_lock)
        {
            foreach (FontSize s in _sizes)
                if (s.Width == width && s.HeightPerEm == height && s.Hinted == hinted) return s;
            if (_sizes.Count == MaxCachedSizes) _sizes.RemoveAt(0);
            FontSize size = new(this, width, height, hinted, strike);
            _sizes.Add(size);
            return size;
        }
    }

    /// <summary>Kerning of a pair in font units.</summary>
    public int Kerning(int left, int right) => _kerning is null ? 0 : _kerning.GetValueOrDefault((uint)left << 16 | (ushort)right);

    private static int Short(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt16BigEndian(s[at..]);

    private static int Directory(ReadOnlySpan<byte> data, int index)
    {
        if (data.Length < 16 || !data.StartsWith("ttcf"u8)) return 0;
        int count = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
        if ((uint)index >= (uint)count || 16 + index * 4L > data.Length) return -1;
        return BinaryPrimitives.ReadInt32BigEndian(data[(12 + index * 4)..]);
    }

    /// <summary>Directory record of a table, or -1.</summary>
    private static int Record(ReadOnlySpan<byte> data, int index, ReadOnlySpan<byte> tag)
    {
        int at = Directory(data, index);
        if (at < 0 || at > data.Length - 12) return -1;
        int count = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 4)..]);
        for (int i = 0; i < count; i++)
        {
            int record = at + 12 + i * 16;
            if (record + 16 > data.Length) return -1;
            if (data.Slice(record, 4).SequenceEqual(tag)) return record;
        }
        return -1;
    }

    private static ReadOnlySpan<byte> Table(ReadOnlySpan<byte> data, int index, ReadOnlySpan<byte> tag) =>
        Range(data, index, tag) is { } range ? data[range] : default;

    private static Range? Range(ReadOnlySpan<byte> data, int index, ReadOnlySpan<byte> tag)
    {
        int record = Record(data, index, tag);
        if (record < 0) return null;
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(data[(record + 8)..]);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(data[(record + 12)..]);
        if (offset > data.Length) return null;
        return (int)offset..(int)Math.Min(offset + (long)length, data.Length);
    }

    private static void HideInstructions(Span<byte> data, int index)
    {
        ReadOnlySpan<byte> maxp = Table(data, index, "maxp"u8);
        if (maxp.Length >= 28)
        {
            int at = BinaryPrimitives.ReadInt32BigEndian(data[(Record(data, index, "maxp"u8) + 8)..]);
            data.Slice(at + 26, 2).Clear();
        }
        // An empty table reads as a missing one.
        int fpgm = Record(data, index, "fpgm"u8), prep = Record(data, index, "prep"u8);
        if (fpgm >= 0) data.Slice(fpgm + 12, 4).Clear();
        if (prep >= 0) data.Slice(prep + 12, 4).Clear();
    }

    /// <summary>Horizontal format 0 subtables of the kern table, as tt_face_get_kerning() combines them.</summary>
    private static Dictionary<uint, int>? ReadKerning(ReadOnlySpan<byte> t)
    {
        if (t.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(t) != 0) return null;
        int tables = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(t[2..]), 32);
        Dictionary<uint, int>? pairs = null;
        t = t[4..];
        for (; tables > 0 && t.Length >= 14; tables--)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(t[2..]), coverage = BinaryPrimitives.ReadUInt16BigEndian(t[4..]);
            if (length <= 14) break;
            // Some fonts overflow the 16-bit length; the last subtable extends to the end anyway.
            ReadOnlySpan<byte> s = tables == 1 ? t : t[..Math.Min(length, t.Length)];
            if ((coverage & ~8) == 1)
            {
                pairs ??= [];
                int count = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(s[6..]), (s.Length - 14) / 6);
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> p = s.Slice(14 + i * 6, 6);
                    uint key = BinaryPrimitives.ReadUInt32BigEndian(p);
                    int value = BinaryPrimitives.ReadInt16BigEndian(p[4..]);
                    pairs[key] = (coverage & 8) != 0 ? value : pairs.GetValueOrDefault(key) + value;
                }
            }
            t = t[Math.Min(length, t.Length)..];
        }
        return pairs;
    }
}
