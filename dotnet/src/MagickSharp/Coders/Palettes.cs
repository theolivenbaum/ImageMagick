using System.Buffers;
using System.Runtime.Intrinsics;
using MagickSharp.Operators;
using S = System.Runtime.Intrinsics.Vector128<float>;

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

/// <summary>An image with a colormap of at most 256 entries, for writers that store indices.</summary>
internal sealed class IndexedImage : IDisposable
{
    /// <summary>Many more slots than colours: few chains, hence few mispredicted branches.</summary>
    private const int Size = 4096;
    private readonly short[] _slots = new short[Size];
    private readonly S[] _keys;

    private IndexedImage(Image image, PixelColor[] map)
    {
        Indices = Zlib.Pool.Rent(CoderSupport.Size((long)image.Width * image.Height));
        Colors = new uint[map.Length];
        _keys = new S[map.Length];
        for (int i = 0; i < map.Length; i++)
        {
            PixelColor p = map[i];
            S key = Quantization.Key(image, p);
            _keys[i] = key;
            float alpha = image.HasAlpha ? (float)p.Alpha : Quantum.Opaque;
            Colors[i] = Quantum.ToByte(key[0]) | (uint)Quantum.ToByte(key[1]) << 8 | (uint)Quantum.ToByte(key[2]) << 16 | (uint)Quantum.ToByte(alpha) << 24;
            // A repeated entry keeps its place but is never referenced.
            if (Find(key, out int slot) < 0) _slots[slot] = (short)(i + 1);
        }
    }

    /// <summary>The colormap as R | G &lt;&lt; 8 | B &lt;&lt; 16 | A &lt;&lt; 24. Entry i is entry i of the image's colormap.</summary>
    public uint[] Colors { get; }
    public int Count => Colors.Length;
    /// <summary>One index per pixel, row by row. Pooled: longer than the image.</summary>
    public byte[] Indices { get; }

    /// <summary>
    /// The indices of an image that is still stored with a colormap: because it came with one or was quantised. Null means
    /// direct colour, or too many colours.
    /// </summary>
    public static IndexedImage? ForWriter(Image image)
    {
        if (image.Attributes is not { StorageClass: StorageClass.Pseudo, Colormap: { Length: > 0 and <= 256 } map }) return null;
        IndexedImage result = new(image, map);
        if (result.Fill(image)) return result;
        result.Dispose();
        // An operator changed the pixels; the original would have made the image direct then.
        ImageTypes.SetDirect(image);
        return null;
    }

    private bool Fill(Image image)
    {
        int width = image.Width, failed = 0;
        RowParallel.ForRange(image.Height, image.Stride * 3L, (from, to) =>
        {
            S[] rented = ArrayPool<S>.Shared.Rent(width);
            ReadOnlySpan<S> pixels = rented.AsSpan(0, width);
            for (int y = from; y < to && Volatile.Read(ref failed) == 0; y++)
            {
                Quantization.LoadKeys(image, y, rented);
                Span<byte> t = Indices.AsSpan(y * width, width);
                for (int x = 0; x < pixels.Length && x < t.Length; x++)
                {
                    int index = Find(pixels[x], out _);
                    if (index < 0) { Volatile.Write(ref failed, 1); break; }
                    t[x] = (byte)index;
                }
            }
            ArrayPool<S>.Shared.Return(rented);
        });
        return failed == 0;
    }

    /// <summary>Position of a colour in the colormap, or -1 and the slot where it belongs.</summary>
    private int Find(S key, out int slot)
    {
        Vector128<ulong> v = (key + S.Zero).AsUInt64();     // + 0 turns -0 into 0
        short[] slots = _slots;
        S[] keys = _keys;
        slot = (int)((v.ToScalar() * 0x9E3779B97F4A7C15 ^ v.GetElement(1) * 0xC2B2AE3D27D4EB4F) >> 52);
        for (int entry; (entry = slots[slot] - 1) >= 0; slot = (slot + 1) & (Size - 1)) if (keys[entry] == key) return entry;
        return -1;
    }

    /// <summary>Packs one row of indices at 1, 2, 4 or 8 bits, most significant bits first. The rest of the target is cleared.</summary>
    public void PackRow(int y, int width, int bits, Span<byte> target)
    {
        ReadOnlySpan<byte> s = Indices.AsSpan(y * width, width);
        if (bits == 8) { s.CopyTo(target); target[width..].Clear(); return; }
        int per = 8 / bits, o = 0, done = 0;
        if (bits == 4)
            for (; s.Length - done >= 32; done += 32, o += 16)
            {
                // Pairs of bytes read as little-endian words: the first index is the low byte.
                Vector256<ushort> pair = Vector256.Create(s.Slice(done, 32)).AsUInt16();
                Vector256<ushort> packed = (pair << 4 | pair >> 8) & Vector256.Create((ushort)0xff);
                Vector256.Narrow(packed, packed).GetLower().CopyTo(target[o..]);
            }
        for (int x = done; x < width; o++)
        {
            int b = 0;
            for (int k = 0; k < per; k++, x++) b = b << bits | (x < width ? s[x] : 0);
            target[o] = (byte)b;
        }
        target[o..].Clear();
    }

    public void Dispose() => Zlib.Pool.Return(Indices);
}
