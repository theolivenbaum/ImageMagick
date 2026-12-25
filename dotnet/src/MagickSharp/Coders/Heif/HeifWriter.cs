using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Heif;

/// <summary>Collects items and writes a HEIF file.</summary>
internal sealed class HeifWriter
{
    private sealed record Item(string Type, byte[] Data, int[] Properties, string? ContentType);

    private readonly List<byte[]> _properties = [];
    private readonly List<Item> _items = [];
    private readonly List<(string Type, int From, int To)> _references = [];

    /// <summary>Adds an item with its property boxes and returns its number.</summary>
    public int Add(string type, byte[] data, IEnumerable<byte[]> properties, string? contentType = null)
    {
        _items.Add(new(type, data, [.. properties.Select(Share)], contentType));
        if (_items.Count > ushort.MaxValue) throw new MagickException("too many images for one file");
        return _items.Count;

        int Share(byte[] box)
        {
            int at = _properties.FindIndex(p => p.AsSpan().SequenceEqual(box));
            if (at < 0) { _properties.Add(box); at = _properties.Count - 1; }
            return at + 1;
        }
    }

    public void Refer(string type, int from, int to) => _references.Add((type, from, to));

    /// <summary>A box around content.</summary>
    public static byte[] Box(string type, params ReadOnlySpan<byte> content)
    {
        byte[] box = new byte[8 + content.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        for (int i = 0; i < 4; i++) box[4 + i] = (byte)type[i];
        content.CopyTo(box.AsSpan(8));
        return box;
    }

    public static byte[] Size(int width, int height)
    {
        Span<byte> s = stackalloc byte[12];
        s.Clear();
        BinaryPrimitives.WriteInt32BigEndian(s[4..], width);
        BinaryPrimitives.WriteInt32BigEndian(s[8..], height);
        return Box("ispe", s);
    }

    public static byte[] PixelInformation(int channels, int depth)
    {
        Span<byte> s = stackalloc byte[5 + channels];
        s.Fill((byte)depth);
        s[..4].Clear();
        s[4] = (byte)channels;
        return Box("pixi", s);
    }

    /// <summary>A clean aperture that keeps the top left corner of the coded picture.</summary>
    public static byte[] Aperture(int width, int height, int codedWidth, int codedHeight)
    {
        Span<byte> s = stackalloc byte[32];
        ReadOnlySpan<int> v = [width, 1, height, 1, width - codedWidth, 2, height - codedHeight, 2];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteInt32BigEndian(s[(4 * i)..], v[i]);
        return Box("clap", s);
    }

    public static byte[] Color(NclxColor c)
    {
        Span<byte> s = stackalloc byte[11];
        "nclx"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt16BigEndian(s[4..], (ushort)c.Primaries);
        BinaryPrimitives.WriteUInt16BigEndian(s[6..], (ushort)c.Transfer);
        BinaryPrimitives.WriteUInt16BigEndian(s[8..], (ushort)c.Matrix);
        s[10] = (byte)(c.FullRange ? 0x80 : 0);
        return Box("colr", s);
    }

    public static byte[] Profile(byte[] icc) => Box("colr", [.. "prof"u8, .. icc]);

    public static byte[] Auxiliary(string urn)
    {
        byte[] s = new byte[4 + urn.Length + 1];
        System.Text.Encoding.ASCII.GetBytes(urn, s.AsSpan(4));
        return Box("auxC", s);
    }

    private static bool IsEssential(ReadOnlySpan<byte> box)
        => box[4..].StartsWith("hvcC"u8) || box[4..].StartsWith("av1C"u8) || box[4..].StartsWith("clap"u8) || box[4..].StartsWith("irot"u8) || box[4..].StartsWith("imir"u8);

    public void Write(IBufferWriter<byte> output, string brand)
    {
        byte[] type = Box("ftyp", System.Text.Encoding.ASCII.GetBytes(brand == "avif" ? "avif\0\0\0\0avifmif1miaf" : $"{brand}\0\0\0\0mif1{brand}miaf"));
        // The size of the box does not depend on the offsets in it.
        int start = type.Length + Meta(0).Length + 8;
        byte[] meta = Meta(start);
        output.Write(type);
        output.Write(meta);
        long size = 8;
        foreach (Item i in _items) size += i.Data.Length;
        output.WriteU32BE((uint)CoderSupport.Size(size));
        output.Write("mdat");
        foreach (Item i in _items) output.Write(i.Data);
    }

    private byte[] Meta(int start)
    {
        ArrayBufferWriter<byte> m = new();
        m.WriteU32BE(0);
        m.Write(Box("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, .. "pict"u8, .. new byte[13]]));
        m.Write(Box("pitm", 0, 0, 0, 0, 0, 1));

        ArrayBufferWriter<byte> b = new();
        b.WriteU32BE(0);
        b.WriteU16BE(0x4440);
        b.WriteU16BE(_items.Count);
        long at = start;
        for (int i = 0; i < _items.Count; i++)
        {
            b.WriteU16BE(i + 1);
            b.WriteU16BE(0);
            b.WriteU32BE((uint)CoderSupport.Size(at));
            b.WriteU16BE(1);
            b.WriteU32BE(0);
            b.WriteU32BE((uint)_items[i].Data.Length);
            at += _items[i].Data.Length;
        }
        m.Write(Box("iloc", b.WrittenSpan));

        b.ResetWrittenCount();
        b.WriteU32BE(0);
        b.WriteU16BE(_items.Count);
        for (int i = 0; i < _items.Count; i++)
        {
            Item item = _items[i];
            ArrayBufferWriter<byte> e = new();
            e.WriteU32BE(2 << 24);
            e.WriteU16BE(i + 1);
            e.WriteU16BE(0);
            e.Write(item.Type);
            e.WriteByte(0);
            if (item.ContentType is { } content) e.Write(content + "\0\0");
            b.Write(Box("infe", e.WrittenSpan));
        }
        m.Write(Box("iinf", b.WrittenSpan));

        ArrayBufferWriter<byte> container = new();
        foreach (byte[] p in _properties) container.Write(p);
        b.ResetWrittenCount();
        // More than 127 properties need two bytes per number.
        bool wide = _properties.Count > 127;
        b.WriteU32BE(wide ? 1u : 0);
        b.WriteU32BE((uint)_items.Count(static i => i.Properties.Length > 0));
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].Properties.Length == 0) continue;
            b.WriteU16BE(i + 1);
            b.WriteByte(_items[i].Properties.Length);
            foreach (int p in _items[i].Properties)
            {
                bool essential = IsEssential(_properties[p - 1]);
                if (wide) b.WriteU16BE(p | (essential ? 0x8000 : 0));
                else b.WriteByte(p | (essential ? 0x80 : 0));
            }
        }
        m.Write(Box("iprp", [.. Box("ipco", container.WrittenSpan), .. Box("ipma", b.WrittenSpan)]));

        if (_references.Count > 0)
        {
            b.ResetWrittenCount();
            b.WriteU32BE(0);
            foreach ((string type, int from, int to) in _references)
                b.Write(Box(type, (byte)(from >> 8), (byte)from, 0, 1, (byte)(to >> 8), (byte)to));
            m.Write(Box("iref", b.WrittenSpan));
        }
        return Box("meta", m.WrittenSpan);
    }
}
