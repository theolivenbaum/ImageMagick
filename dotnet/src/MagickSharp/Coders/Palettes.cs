using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders;

/// <summary>Expands colormap indices to pixels. Indices beyond the colormap select entry 0, as ConstrainColormapIndex() does.</summary>
internal sealed class PaletteReader
{
    private readonly Vector128<float>[] _colors = new Vector128<float>[256];

    public PaletteReader(ReadOnlySpan<PixelColor> map)
    {
        for (int i = 0; i < 256; i++)
        {
            PixelColor c = map[i < map.Length ? i : 0];
            _colors[i] = Vector128.Create((float)c.Red, (float)c.Green, (float)c.Blue, (float)c.Alpha);
        }
    }

    /// <summary>Builds the colormap from packed B, G, R(, x) or R, G, B(, x) entries and attaches it to the image.</summary>
    public static PaletteReader Attach(Image image, ReadOnlySpan<byte> entries, int entrySize, bool bgr)
    {
        PixelColor[] map = new PixelColor[entries.Length / entrySize];
        for (int i = 0; i < map.Length; i++)
        {
            ReadOnlySpan<byte> e = entries.Slice(i * entrySize, 3);
            map[i] = bgr ? PixelColor.FromBytes(e[2], e[1], e[0]) : PixelColor.FromBytes(e[0], e[1], e[2]);
        }
        image.Attributes.Colormap = map;
        image.Attributes.StorageClass = StorageClass.Pseudo;
        return new(map);
    }

    /// <summary>Writes an RGB or RGBA row, one index per byte.</summary>
    public void Expand(ReadOnlySpan<byte> indices, Span<float> row, bool alpha)
    {
        int step = alpha ? 4 : 3;
        Vector128<float>[] colors = _colors;
        foreach (byte index in indices)
        {
            if (row.Length >= 4) { colors[index].CopyTo(row); row = row[step..]; continue; }
            for (int c = 0; c < row.Length; c++) row[c] = colors[index].GetElement(c);
            break;
        }
    }

    /// <summary>Expands packed 1, 2, 4 or 8-bit indices, most significant bits first.</summary>
    public void Expand(ReadOnlySpan<byte> packed, int bits, Image image, int y)
    {
        Span<float> row = image.MutableRow(y);
        if (bits == 8) { Expand(packed[..image.Width], row, image.HasAlpha); return; }
        byte[] indices = Zlib.Pool.Rent(image.Width);
        Unpack(packed, indices.AsSpan(0, image.Width), bits);
        Expand(indices.AsSpan(0, image.Width), row, image.HasAlpha);
        Zlib.Pool.Return(indices);
    }

    /// <summary>Unpacks 1, 2 or 4-bit samples to bytes.</summary>
    public static void Unpack(ReadOnlySpan<byte> source, Span<byte> target, int bits)
    {
        int per = 8 / bits, mask = (1 << bits) - 1, x = 0;
        foreach (byte b in source)
        {
            int n = Math.Min(per, target.Length - x);
            for (int i = 0, shift = 8 - bits; i < n; i++, shift -= bits) target[x++] = (byte)((b >> shift) & mask);
        }
    }
}

/// <summary>An image reduced to at most 256 exact 8-bit colours, for writers that need a palette.</summary>
internal sealed class IndexedImage : IDisposable
{
    private const int Size = 2048;
    private readonly short[] _slots = new short[Size];

    private IndexedImage(int pixels) => Indices = Zlib.Pool.Rent(pixels);

    /// <summary>Colours as R | G &lt;&lt; 8 | B &lt;&lt; 16 | A &lt;&lt; 24.</summary>
    public uint[] Colors { get; } = new uint[256];
    public int Count { get; private set; }
    /// <summary>One index per pixel, row by row. Pooled: longer than the image.</summary>
    public byte[] Indices { get; }

    /// <summary>
    /// Finds the exact palette of an image. Null when there are more than <paramref name="limit"/> colours. An existing
    /// colormap is used as it is as long as it covers the image; otherwise colours are listed in order of appearance.
    /// </summary>
    /// <param name="opaqueOnly">Ignore alpha.</param>
    /// <param name="hidden">Replaces every pixel whose alpha is below half; null keeps alpha as it is.</param>
    public static IndexedImage? TryCreate(Image image, int limit = 256, bool opaqueOnly = false, uint? hidden = null)
    {
        int width = image.Width, height = image.Height;
        IndexedImage result = new(CoderSupport.Size((long)width * height));
        byte[] row = Zlib.Pool.Rent(CoderSupport.Size(width * 4L));
        try
        {
            if (image.Attributes is { StorageClass: StorageClass.Pseudo, Colormap: { Length: <= 256 and > 0 } map } && map.Length <= limit)
                foreach (PixelColor p in map)
                {
                    uint c = Quantum.ToByte((float)p.Red) | (uint)Quantum.ToByte((float)p.Green) << 8 | (uint)Quantum.ToByte((float)p.Blue) << 16
                        | (opaqueOnly ? 0xff000000 : (uint)Quantum.ToByte((float)p.Alpha) << 24);
                    if (!opaqueOnly && hidden is { } h) c = c >> 24 < 128 ? h : c | 0xff000000;
                    result.Add(c, 256, unique: false);
                }
            uint previous = 0;
            int index = -1;
            for (int y = 0; y < height; y++)
            {
                SampleConversion.PackRow(image, y, row, SampleLayout.Rgba, SampleFormat.UInt8);
                ReadOnlySpan<byte> s = row.AsSpan(0, width * 4);
                Span<byte> t = result.Indices.AsSpan(y * width, width);
                for (int x = 0; x < t.Length; x++)
                {
                    uint c = BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * x)..]);
                    if (opaqueOnly) c |= 0xff000000;
                    else if (hidden is { } h) c = c >> 24 < 128 ? h : c | 0xff000000;
                    if (c != previous || index < 0)
                    {
                        index = result.Add(c, limit, unique: true);
                        previous = c;
                        if (index >= 0) { t[x] = (byte)index; continue; }
                        result.Dispose();
                        if (image.Attributes.Colormap is null || image.Attributes.StorageClass != StorageClass.Pseudo) return null;
                        // The stale colormap may have used up the room: start over without it.
                        using Image direct = image.Clone();
                        direct.Attributes = image.Attributes.Clone();
                        direct.Attributes.StorageClass = StorageClass.Direct;
                        return TryCreate(direct, limit, opaqueOnly, hidden);
                    }
                    t[x] = (byte)index;
                }
            }
            return result;
        }
        finally { Zlib.Pool.Return(row); }
    }

    /// <summary>
    /// The palette when the image is to be stored with a colormap: because it came with one, or by -type palette. Null
    /// means direct colour.
    /// </summary>
    public static IndexedImage? ForWriter(Image image, MagickSettings settings)
    {
        bool requested = settings.Type?.ToUpperInvariant() == "PALETTE";
        if (image.HasAlpha || !requested && image.Attributes.StorageClass != StorageClass.Pseudo) return null;
        IndexedImage? indexed = TryCreate(image, opaqueOnly: true);
        if (indexed is null && requested) throw TooManyColors();
        return indexed;
    }

    public static MagickException TooManyColors()
        => new("the image has more than 256 colors: reduce them first, writers cannot quantise yet");

    /// <summary>Index of a colour or -1.</summary>
    public int Find(uint color)
    {
        for (int h = Hash(color); _slots[h] != 0; h = (h + 1) & (Size - 1)) if (Colors[_slots[h] - 1] == color) return _slots[h] - 1;
        return -1;
    }

    private static int Hash(uint c) => (int)((c * 0x9E3779B1u) >> 21);

    private int Add(uint color, int limit, bool unique)
    {
        int h = Hash(color);
        for (; _slots[h] != 0; h = (h + 1) & (Size - 1))
            if (Colors[_slots[h] - 1] == color)
            {
                if (unique) return _slots[h] - 1;
                // A repeated colormap entry keeps its place but is never referenced.
                Colors[Count++] = color;
                return Count - 1;
            }
        if (Count >= limit) return -1;
        Colors[Count++] = color;
        _slots[h] = (short)Count;
        return Count - 1;
    }

    /// <summary>Packs one row of indices at 1, 2, 4 or 8 bits, most significant bits first. The rest of the target is cleared.</summary>
    public void PackRow(int y, int width, int bits, Span<byte> target)
    {
        ReadOnlySpan<byte> s = Indices.AsSpan(y * width, width);
        if (bits == 8) { s.CopyTo(target); target[width..].Clear(); return; }
        int per = 8 / bits, o = 0;
        for (int x = 0; x < width; o++)
        {
            int b = 0;
            for (int k = 0; k < per; k++, x++) b = b << bits | (x < width ? s[x] : 0);
            target[o] = (byte)b;
        }
        target[o..].Clear();
    }

    public void Dispose() => Zlib.Pool.Return(Indices);
}
