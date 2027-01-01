using System.Buffers;
using System.Runtime.Intrinsics;
using MagickSharp.Operators;
using S = System.Runtime.Intrinsics.Vector128<float>;

namespace MagickSharp.Coders;

/// <summary>Expands colormap indices to pixels. Indices beyond the colormap select entry 0, as ConstrainColormapIndex() does.</summary>
internal sealed class PaletteReader
{
    private readonly Vector128<float>[] _colors = new Vector128<float>[256];

    /// <summary>Entries of the colormap, and whether an index was beyond them.</summary>
    private readonly int _count;
    private int _isWrong;

    public bool HasWrongIndex => Volatile.Read(ref _isWrong) != 0;

    public PaletteReader(ReadOnlySpan<PixelColor> map)
    {
        _count = map.Length;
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

    /// <summary>The indices for <see cref="AttachIndices(Image)"/>, row by row, if they are kept.</summary>
    private byte[]? _indices;

    /// <summary>
    /// Makes the image remember the indices that are read: <see cref="Expand(ReadOnlySpan{byte}, int, Image, int)"/> stores them,
    /// other readers use <see cref="IndicesOf"/> and <see cref="Constrain"/>. Call <see cref="AttachIndices(Image)"/> once every row has been read.
    /// </summary>
    public void KeepIndices(Image image)
    {
        if (image.Attributes.Colormap is { Length: > 0 and <= 256 }) _indices = IndexPlane.Rent(CoderSupport.Size((long)image.Width * image.Height));
    }

    /// <summary>Where the indices of a row are kept; empty when they are not.</summary>
    public Span<byte> IndicesOf(Image image, int y) => _indices is null ? default : _indices.AsSpan(y * image.Width, image.Width);

    /// <summary>Ends <see cref="KeepIndices"/> without a result.</summary>
    public void DropIndices()
    {
        if (_indices is { } indices) Zlib.Pool.Return(indices);
        _indices = null;
    }

    public void AttachIndices(Image image)
    {
        if (_indices is not { } indices) return;
        _indices = null;
        AttachIndices(image, indices);
    }

    /// <summary>Gives the image indices, one byte per pixel from the pool, which it then owns. All must be in the colormap.</summary>
    public static void AttachIndices(Image image, byte[] indices) => image.AttachIndexes(indices, image.Attributes.Colormap!);

    /// <summary>Replaces indices that the colormap lacks by 0. Done row by row, while these are in the cache.</summary>
    public void Constrain(Span<byte> indices)
    {
        int first = FindWrong(indices);
        if (first >= 0) foreach (ref byte index in indices[first..]) if (index >= _count) index = 0;
    }

    private int FindWrong(ReadOnlySpan<byte> indices)
    {
        int first = _count is >= 256 or 0 ? -1 : indices.IndexOfAnyExceptInRange((byte)0, (byte)(_count - 1));
        if (first >= 0) Volatile.Write(ref _isWrong, 1);
        return first;
    }

    /// <summary>
    /// Tells the command line of indices that the colormap lacks, as an error that comes with an image. Nothing happens in
    /// other programs, which get the image.
    /// </summary>
    /// <param name="settings">What knows the program.</param>
    /// <param name="isWarning">Whether the C coder sets indices and calls SyncImage(), instead of ConstrainColormapIndex() for each.</param>
    public void Report(MagickSettings settings, bool isWarning = false)
    {
        if (!HasWrongIndex) return;
        if (isWarning) settings.Session.Warn("InvalidColormapIndex `'");
        else ReportIndex(settings);
    }

    public static void ReportIndex(MagickSettings settings)
    {
        if (settings.Session.CollectsErrors) settings.Session.Error("invalid colormap index `'");
    }

    /// <summary>Writes an RGB or RGBA row, one index per byte.</summary>
    public void Expand(ReadOnlySpan<byte> indices, Span<float> row, bool alpha)
    {
        int step = alpha ? 4 : 3;
        Vector128<float>[] colors = _colors;
        FindWrong(indices);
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
        Span<byte> kept = IndicesOf(image, y);
        if (!kept.IsEmpty)
        {
            if (bits == 8) packed[..image.Width].CopyTo(kept);
            else Unpack(packed, kept, bits);
            Constrain(kept);
            Expand(kept, row, image.HasAlpha);
            return;
        }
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
        if (bits == 4)
            for (; source.Length >= 16 && target.Length - x >= 32; source = source[16..], x += 32)
            {
                // The first index of a byte is in its high bits, and belongs in the low byte of a little-endian word.
                (Vector128<ushort> a, Vector128<ushort> b) = Vector128.Widen(Vector128.Create(source));
                (a >> 4 | (a & Vector128.Create((ushort)15)) << 8).AsByte().CopyTo(target[x..]);
                (b >> 4 | (b & Vector128.Create((ushort)15)) << 8).AsByte().CopyTo(target[(x + 16)..]);
            }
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

    /// <summary>The pixels that the indices belong to, when these need not be looked up.</summary>
    private readonly PixelBuffer? _owner;

    private IndexedImage(Image image, PixelColor[] map)
    {
        Indices = image.FindIndexes(out _owner) ?? Zlib.Pool.Rent(CoderSupport.Size((long)image.Width * image.Height));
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
        if (result._owner is not null || result.Fill(image)) return result;
        result.Dispose();
        // An operator changed the pixels; the original would have made the image direct then.
        ImageTypes.SetDirect(image);
        return null;
    }

    /// <summary>Whether all pixels are entries of the colormap. If so, the image remembers which.</summary>
    public static bool Recognize(Image image, PixelColor[] map)
    {
        if (image.KnowsIndexes) return true;
        IndexedImage result = new(image, map);
        if (result._owner is null && result.Fill(image))
        {
            image.AttachIndexes(result.Indices, map);
            return true;
        }
        result.Dispose();
        return result._owner is not null;
    }

    private bool Fill(Image image)
    {
        int width = image.Width, failed = 0;
        byte[] table = Zlib.Pool.Rent(TableSize);
        Vector128<int> factors = FindFactors(table);
        S[] keys = _keys;
        RowParallel.ForRange(image.Height, image.Stride * 2L, (from, to) =>
        {
            S[] rented = ArrayPool<S>.Shared.Rent(width);
            ReadOnlySpan<S> pixels = rented.AsSpan(0, width);
            bool rgba = image.ColorChannels == 3 && image.HasAlpha && image.Channels == 4, alpha = !image.Attributes.ColormapAlphaIsStale;
            ReadOnlySpan<byte> numbers = table.AsSpan(0, TableSize);
            for (int y = from; y < to && Volatile.Read(ref failed) == 0; y++)
            {
                Span<byte> t = Indices.AsSpan(y * width, width);
                if (image.Channels == 3)
                {
                    ReadOnlySpan<float> row = image.Row(y)[..(width * 3)];
                    for (int x = 0, next; x < width; x = next)
                    {
                        S pixel = (x < width - 1 ? Vector128.Create(row.Slice(x * 3, 4)).WithElement(3, Quantum.Opaque)
                            : Vector128.Create(row[x * 3], row[x * 3 + 1], row[x * 3 + 2], Quantum.Opaque)) + S.Zero;
                        int index = numbers[Hash(pixel, factors)];
                        if (keys[index] != pixel && (index = Find(pixel, out _)) < 0) { Volatile.Write(ref failed, 1); break; }
                        t[x] = (byte)index;
                        next = x + 1;
                        // Runs of one colour.
                        for (; next < width - 7 && Vector512.EqualsAll(Vector512.Create(row.Slice(next * 3 - 3, 16)), Vector512.Create(row.Slice(next * 3, 16))); next += 5)
                            Vector64.Create((byte)index).CopyTo(t[next..]);
                    }
                    continue;
                }
                if (rgba)
                {
                    if (!Fill(image.Row(y), t, alpha)) Volatile.Write(ref failed, 1);
                    continue;
                }
                Quantization.LoadKeys(image, y, rented);
                for (int x = 0; x < pixels.Length && x < t.Length; x++)
                {
                    S pixel = pixels[x] + S.Zero;
                    int index = numbers[Hash(pixel, factors)];
                    if (keys[index] != pixel && (index = Find(pixel, out _)) < 0) { Volatile.Write(ref failed, 1); break; }
                    t[x] = (byte)index;
                }
            }
            ArrayPool<S>.Shared.Return(rented);
        });
        Zlib.Pool.Return(table);
        return failed == 0;
    }

    private const int TableBits = 14, TableSize = 1 << TableBits;

    private static int Hash(S key, Vector128<int> factors) => (int)((uint)Vector128.Sum(key.AsInt32() * factors) >> 32 - TableBits);

    /// <summary>Looks for a hash without collisions, so that nearly every pixel needs one look into the table.</summary>
    private Vector128<int> FindFactors(Span<byte> table)
    {
        table = table[..TableSize];
        uint random = 1;
        for (int attempt = 0; ; attempt++)
        {
            Vector128<int> factors = Vector128.Create(Next(), Next(), Next(), Next());
            table.Clear();
            bool collision = false;
            for (int i = _keys.Length - 1; i >= 0; i--)
            {
                // Entry 0 is also what an empty slot says.
                ref byte slot = ref table[Hash(_keys[i] + S.Zero, factors)];
                collision |= slot != 0 && _keys[slot] != _keys[i];
                slot = (byte)i;
            }
            if (!collision || attempt == 32) return factors;
        }

        int Next() => (int)((random = random * 1664525 + 1013904223) | 1);
    }

    /// <summary>One row of RGBA pixels.</summary>
    private bool Fill(ReadOnlySpan<float> row, Span<byte> target, bool alpha)
    {
        short[] slots = _slots;
        S[] keys = _keys;
        S keep = alpha ? S.AllBitsSet : Vector128.Create(-1, -1, -1, 0).AsSingle(), opaque = alpha ? S.Zero : Vector128.Create(0, 0, 0, Quantum.Opaque);
        int x = 0;
        for (; x < target.Length && row.Length >= 4; x++, row = row[4..])
        {
            S key = (Vector128.Create(row) + S.Zero) & keep | opaque;
            Vector128<ulong> v = key.AsUInt64();
            int slot = (int)((v.ToScalar() * 0x9E3779B97F4A7C15 ^ v.GetElement(1) * 0xC2B2AE3D27D4EB4F) >> 52), entry = slots[slot] - 1;
            // Mostly the first slot is right.
            if ((uint)entry >= (uint)keys.Length || keys[entry] != key)
            {
                entry = Find(key, out _);
                if (entry < 0) return false;
            }
            target[x] = (byte)entry;
        }
        return true;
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

    public void Dispose()
    {
        if (_owner is null) Zlib.Pool.Return(Indices);
        else _owner.Release();
    }
}
