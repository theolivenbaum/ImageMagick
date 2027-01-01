using System.Buffers.Binary;

namespace MagickSharp.Coders.Heif;

/// <summary>A property of an item: a box inside ipco.</summary>
internal readonly record struct HeifProperty(uint Type, ReadOnlyMemory<byte> Data);

internal sealed class HeifItem(uint id)
{
    public uint Id { get; } = id;
    /// <summary>Four characters, "" when the file does not say.</summary>
    public string Type { get; set; } = "";
    public string? ContentType { get; set; }
    public bool IsHidden { get; set; }
    /// <summary>In the order of their application.</summary>
    public List<HeifProperty> Properties { get; } = [];
    public int ConstructionMethod { get; set; }
    public ulong BaseOffset { get; set; }
    public List<(uint Index, ulong Offset, ulong Length)> Extents { get; } = [];
    /// <summary>References from this item, in file order.</summary>
    public List<(uint Type, uint[] To)> References { get; } = [];

    public ReadOnlyMemory<byte>? Property(ReadOnlySpan<byte> type)
    {
        uint t = HeifFile.Tag(type);
        foreach (HeifProperty p in Properties) if (p.Type == t) return p.Data;
        return null;
    }

    public uint[] ReferencesTo(ReadOnlySpan<byte> type)
    {
        uint t = HeifFile.Tag(type);
        foreach ((uint k, uint[] to) in References) if (k == t) return to;
        return [];
    }
}

/// <summary>The meta box of an ISO base media file (ISO/IEC 14496-12, 23008-12): items, properties and references.</summary>
internal sealed class HeifFile
{
    private static readonly string[] SupportedBrands = ["heic", "heix", "heim", "heis", "mif1", "avif"];

    private readonly ReadOnlyMemory<byte> _data;
    private ReadOnlyMemory<byte> _itemData;
    private readonly List<HeifProperty> _properties = [];
    private readonly List<string> _brands = [];

    public SortedDictionary<uint, HeifItem> Items { get; } = [];
    /// <summary>Bytes of the file.</summary>
    public int Length => _data.Length;
    public uint PrimaryId { get; private set; }
    public bool HasPrimary { get; private set; }

    public HeifFile(ReadOnlyMemory<byte> data)
    {
        _data = data;
        ReadBrands(data.Span, _brands);
        if (!_brands.Exists(static b => Array.IndexOf(SupportedBrands, b) >= 0))
            throw new MagickException("Unsupported file-type: File does not include any supported brands");
        bool found = false;
        foreach ((uint type, ReadOnlyMemory<byte> body) in Boxes(data))
        {
            if (type != Tag("meta"u8)) continue;
            if (body.Length < 4) throw CoderSupport.Truncated();
            ReadMeta(body[4..]);
            found = true;
            break;
        }
        if (!found) throw new MagickException("Invalid input: No 'meta' box");
        if (!HasPrimary) throw new MagickException("Invalid input: No 'pitm' box");
    }

    public static uint Tag(ReadOnlySpan<byte> type) => BinaryPrimitives.ReadUInt32BigEndian(type);
    private static string Name(uint tag) => string.Create(4, tag, static (s, t) => { for (int i = 0; i < 4; i++) s[i] = (char)(byte)(t >> 24 - 8 * i); });

    public bool HasBrand(string brand) => _brands.Contains(brand);

    /// <summary>Whether data starts with a file type box that names a brand we read.</summary>
    public static bool IsHeif(ReadOnlySpan<byte> data, string? brand = null)
    {
        if (data.Length < 12 || !data[4..].StartsWith("ftyp"u8)) return false;
        List<string> brands = [];
        try { ReadBrands(data, brands); }
        catch (MagickException) { return false; }
        return brand is null ? brands.Exists(static b => Array.IndexOf(SupportedBrands, b) >= 0) : brands.Contains(brand);
    }

    private static void ReadBrands(ReadOnlySpan<byte> data, List<string> brands)
    {
        if (data.Length < 12 || !data[4..].StartsWith("ftyp"u8)) throw new MagickException("Invalid input: No 'ftyp' box");
        long size = BinaryPrimitives.ReadUInt32BigEndian(data);
        // Sniffing sees only the start of the file.
        data = data[..(int)Math.Clamp(size, 12, Math.Min(data.Length, 4096))];
        brands.Add(Name(Tag(data[8..])));
        for (int i = 16; i + 4 <= data.Length; i += 4) brands.Add(Name(Tag(data[i..])));
    }

    /// <summary>Splits data into boxes. A box longer than its parent is an error; bytes that are too few for a box end the list.</summary>
    private static List<(uint Type, ReadOnlyMemory<byte> Body)> Boxes(ReadOnlyMemory<byte> data)
    {
        List<(uint, ReadOnlyMemory<byte>)> boxes = [];
        while (data.Length >= 8)
        {
            ReadOnlySpan<byte> s = data.Span;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(s);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
            int header = 8;
            if (size == 1)
            {
                if (data.Length < 16) throw CoderSupport.Truncated();
                size = BinaryPrimitives.ReadUInt64BigEndian(s[8..]);
                header = 16;
            }
            else if (size == 0) size = (ulong)data.Length;
            if (type == Tag("uuid"u8)) header += 16;
            if (size < (ulong)header) throw CoderSupport.Corrupt("box size");
            // The media data of a truncated file is still of use.
            if (size > (ulong)data.Length)
            {
                if (type != Tag("mdat"u8)) throw CoderSupport.Truncated();
                size = (ulong)data.Length;
                if (size < (ulong)header) break;
            }
            boxes.Add((type, data[header..(int)size]));
            data = data[(int)size..];
        }
        return boxes;
    }

    private HeifItem Item(uint id)
    {
        if (!Items.TryGetValue(id, out HeifItem? item)) Items.Add(id, item = new HeifItem(id));
        return item;
    }

    private void ReadMeta(ReadOnlyMemory<byte> meta)
    {
        foreach ((uint type, ReadOnlyMemory<byte> body) in Boxes(meta))
        {
            ByteReader r = new(body.Span);
            switch (Name(type))
            {
                case "pitm":
                    PrimaryId = Version(ref r, out _) == 0 ? r.U16BE() : r.U32BE();
                    HasPrimary = true;
                    break;
                case "idat": _itemData = body; break;
                case "iinf":
                {
                    int version = Version(ref r, out _);
                    r.Skip(version == 0 ? 2 : 4);
                    foreach ((uint t, ReadOnlyMemory<byte> entry) in Boxes(body[r.Position..])) if (t == Tag("infe"u8)) ReadItemInfo(entry.Span);
                    break;
                }
                case "iloc": ReadLocations(ref r); break;
                case "iref": ReadReferences(body); break;
                case "iprp": ReadProperties(body); break;
            }
        }
    }

    private static int Version(ref ByteReader r, out int flags)
    {
        uint v = r.U32BE();
        flags = (int)(v & 0xffffff);
        return (int)(v >> 24);
    }

    private void ReadItemInfo(ReadOnlySpan<byte> s)
    {
        ByteReader r = new(s);
        int version = Version(ref r, out int flags);
        if (version is not (2 or 3)) return;
        HeifItem item = Item(version == 2 ? r.U16BE() : r.U32BE());
        r.Skip(2);
        item.Type = Name(r.U32BE());
        item.IsHidden = (flags & 1) != 0;
        if (item.Type != "mime") return;
        Text(ref r);
        item.ContentType = Text(ref r);

        static string Text(ref ByteReader r)
        {
            int start = r.Position;
            while (!r.AtEnd && r.Byte() != 0) { }
            int end = r.Position;
            r.Position = start;
            ReadOnlySpan<byte> s = r.Take(end - start);
            return CoderSupport.Latin1(s.EndsWith((byte)0) ? s[..^1] : s);
        }
    }

    private void ReadLocations(ref ByteReader r)
    {
        int version = Version(ref r, out _);
        if (version > 2) return;
        int sizes = r.U16BE();
        int offsetSize = sizes >> 12, lengthSize = sizes >> 8 & 15, baseSize = sizes >> 4 & 15, indexSize = version > 0 ? sizes & 15 : 0;
        uint count = version < 2 ? r.U16BE() : r.U32BE();
        for (uint i = 0; i < count; i++)
        {
            HeifItem item = Item(version < 2 ? r.U16BE() : r.U32BE());
            item.ConstructionMethod = version > 0 ? r.U16BE() & 15 : 0;
            r.Skip(2);
            item.BaseOffset = Number(ref r, baseSize);
            int extents = r.U16BE();
            item.Extents.Clear();
            for (int k = 0; k < extents; k++)
                item.Extents.Add(((uint)Number(ref r, indexSize), Number(ref r, offsetSize), Number(ref r, lengthSize)));
            // Extents without any fields do not take space in the file.
            if (offsetSize + lengthSize + indexSize == 0 && item.Extents.Count > 1) throw CoderSupport.Corrupt("item location");
        }

        static ulong Number(ref ByteReader r, int size) => size switch
        {
            0 => 0,
            4 => r.U32BE(),
            8 => BinaryPrimitives.ReadUInt64BigEndian(r.Take(8)),
            _ => throw CoderSupport.Corrupt("item location"),
        };
    }

    private void ReadReferences(ReadOnlyMemory<byte> body)
    {
        ByteReader head = new(body.Span);
        bool wide = Version(ref head, out _) != 0;
        foreach ((uint type, ReadOnlyMemory<byte> entry) in Boxes(body[4..]))
        {
            ByteReader r = new(entry.Span);
            HeifItem from = Item(wide ? r.U32BE() : r.U16BE());
            uint[] to = new uint[r.U16BE()];
            for (int i = 0; i < to.Length; i++) to[i] = wide ? r.U32BE() : r.U16BE();
            // Not allowed by the standard either: a small file could order the same tile thousands of times.
            if (new HashSet<uint>(to).Count != to.Length) throw new MagickException("Invalid input: Unspecified: 'iref' has double references");
            from.References.Add((type, to));
        }
    }

    private void ReadProperties(ReadOnlyMemory<byte> body)
    {
        List<(uint Type, ReadOnlyMemory<byte> Body)> boxes = Boxes(body);
        foreach ((uint type, ReadOnlyMemory<byte> container) in boxes)
            if (type == Tag("ipco"u8)) foreach ((uint t, ReadOnlyMemory<byte> p) in Boxes(container)) _properties.Add(new(t, p));
        foreach ((uint type, ReadOnlyMemory<byte> association) in boxes)
        {
            if (type != Tag("ipma"u8)) continue;
            ByteReader r = new(association.Span);
            int version = Version(ref r, out int flags);
            uint count = r.U32BE();
            // The original makes do with the entries, and their properties, that are there when there are fewer than announced.
            for (uint i = 0; i < count && !r.AtEnd; i++)
            {
                HeifItem item = Item(version == 0 ? r.U16BE() : r.U32BE());
                int n = r.Byte();
                for (int k = 0; k < n && !r.AtEnd; k++)
                {
                    int index = (flags & 1) != 0 ? r.U16BE() & 0x7fff : r.Byte() & 0x7f;
                    if (index == 0) continue;
                    if (index > _properties.Count) throw new MagickException("Invalid input: 'ipma' box references a non-existing property");
                    item.Properties.Add(_properties[index - 1]);
                }
            }
        }
    }

    /// <summary>The bytes of an item.</summary>
    public ReadOnlyMemory<byte> Content(HeifItem item) => Content(item, 0);

    private ReadOnlyMemory<byte> Content(HeifItem item, int depth)
    {
        if (depth > 4) throw CoderSupport.Corrupt("item location");
        List<ReadOnlyMemory<byte>> parts = [];
        long total = 0;
        uint[] sources = item.ConstructionMethod == 2 ? item.ReferencesTo("iloc"u8) : [];
        for (int i = 0; i < item.Extents.Count; i++)
        {
            (uint index, ulong offset, ulong length) = item.Extents[i];
            ReadOnlyMemory<byte> source = item.ConstructionMethod switch
            {
                0 => _data,
                1 => _itemData,
                2 => Referenced(index == 0 ? 1 : index),
                _ => throw new MagickException("Unsupported feature: Item construction method not supported"),
            };
            ulong start = item.BaseOffset + offset;
            if (start < offset || start > (ulong)source.Length) throw CoderSupport.Truncated();
            source = source[(int)start..];
            if (length != 0)
            {
                if (length > (ulong)source.Length) throw CoderSupport.Truncated();
                source = source[..(int)length];
            }
            else if (item.ConstructionMethod == 1 && item.Extents.Count > 0) source = default;
            total += source.Length;
            // Extents that overlap could multiply a small file.
            if (total > _data.Length) throw CoderSupport.Corrupt("item location");
            parts.Add(source);
        }
        if (parts.Count == 0) return default;
        if (parts.Count == 1) return parts[0];
        byte[] whole = new byte[total];
        int at = 0;
        foreach (ReadOnlyMemory<byte> p in parts)
        {
            p.CopyTo(whole.AsMemory(at));
            at += p.Length;
        }
        return whole;

        ReadOnlyMemory<byte> Referenced(uint index)
        {
            if (index > sources.Length || !Items.TryGetValue(sources[index - 1], out HeifItem? other) || other == item) throw CoderSupport.Corrupt("item location");
            return Content(other, depth + 1);
        }
    }
}
