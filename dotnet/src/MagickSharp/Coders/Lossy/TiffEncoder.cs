using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics.Tensors;

namespace MagickSharp.Coders.Lossy;

/// <summary>Everything that determines how the pixels of a page are stored.</summary>
internal sealed class TiffPlan
{
    internal int Width, Height, Bits = 8, Samples, Predictor, Level, ChunkWidth, ChunkHeight, RowsPerStrip;
    /// <summary>ExtraSamples value of the alpha channel, or -1.</summary>
    internal int Extra = -1;
    /// <summary>Meta channels, all of them stored as further extra samples.</summary>
    internal int Meta;
    /// <summary>What the JPEGTables field holds instead of the strips: 1 quantisation tables, 2 Huffman tables.</summary>
    internal int JpegTablesMode = 3;
    internal bool Real, Signed, Separate, Tiled, DropsChromaticity, BigEndian, LsbFirst;
    internal TiffCompression Compression;
    internal TiffPhotometric Photometric;
    internal ushort[]? Indexes;
    internal PixelColor[]? Colormap;

    internal int SamplesPerPlane => Separate ? 1 : Samples;
    internal long RowBytes => ((long)ChunkWidth * SamplesPerPlane * Bits + 7) / 8;
}

/// <summary>Packs and compresses the strips or tiles of a page, in parallel.</summary>
internal sealed class TiffEncoder(Image image, TiffPlan plan)
{
    private readonly List<byte[]> _rented = [];

    internal void Release()
    {
        foreach (byte[] b in _rented) ArrayPool<byte>.Shared.Return(b);
        _rented.Clear();
        if (plan.Indexes is not null) ArrayPool<ushort>.Shared.Return(plan.Indexes);
        plan.Indexes = null;
    }

    internal static bool IsHighDynamicRange(Image image)
    {
        ReadOnlySpan<float> p = image.Pixels;
        foreach (float v in p) if (!(v >= 0f && v <= Quantum.Range) || v != MathF.Floor(v)) return true;
        for (int m = 0; m < image.MetaChannels; m++) if (!SampleConversion.AreIntegers(image.MetaPixels(m))) return true;
        return false;
    }

    internal static (float Low, float High) Range(Image image)
    {
        (float low, float high) = (TensorPrimitives.Min(image.Pixels), TensorPrimitives.Max(image.Pixels));
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            (low, high) = (Math.Min(low, TensorPrimitives.Min(image.MetaPixels(m))), Math.Max(high, TensorPrimitives.Max(image.MetaPixels(m))));
        }
        return (low, high);
    }

    private static ushort[]? TryIndexGray(Image image, PixelColor[] map)
    {
        Dictionary<float, ushort> where = [];
        for (int i = 0; i < map.Length; i++) where.TryAdd((float)map[i].Red, (ushort)i);
        int width = image.Width, n = image.Channels;
        ushort[] result = ArrayPool<ushort>.Shared.Rent(CoderSupport.Size((long)width * image.Height));
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            ReadOnlySpan<float> row = image.Row(y);
            Span<ushort> target = result.AsSpan(y * width, width);
            (float last, ushort index) = (float.NaN, 0);
            for (int x = 0, i = 0; x < width; x++, i += n)
            {
                if (row[i] != last && !where.TryGetValue(last = row[i], out index))
                {
                    ArrayPool<ushort>.Shared.Return(result);
                    return null;
                }
                target[x] = index;
            }
        }
        return result;
    }

    /// <summary>The colormap index of every pixel, or null when the pixels do not come from the map any more.</summary>
    internal static ushort[]? TryIndex(Image image, PixelColor[] map)
    {
        if (image.ColorChannels == 1) return TryIndexGray(image, map);
        if (image.ColorChannels != 3) return null;
        if (image.FindIndexes(out PixelBuffer? owner) is { } known)
        {
            int count = image.Width * image.Height;
            ushort[] copy = ArrayPool<ushort>.Shared.Rent(count);
            System.Numerics.Tensors.TensorPrimitives.ConvertTruncating<byte, ushort>(known.AsSpan(0, count), copy);
            owner!.Release();
            return copy;
        }
        int size = 1;
        while (size < map.Length * 4) size <<= 1;
        int[] slots = new int[size];
        (float R, float G, float B)[] colors = new (float, float, float)[map.Length];
        for (int i = 0; i < map.Length; i++)
        {
            colors[i] = ((float)map[i].Red, (float)map[i].Green, (float)map[i].Blue);
            int h = Hash(colors[i]) & size - 1;
            while (slots[h] != 0 && colors[slots[h] - 1] != colors[i]) h = h + 1 & size - 1;
            if (slots[h] == 0) slots[h] = i + 1;
        }
        ushort[] indexes = ArrayPool<ushort>.Shared.Rent(checked(image.Width * image.Height));
        bool failed = false;
        RowParallel.ForRange(image.Height, image.Width * 4L, (from, to) =>
        {
            for (int y = from; y < to && !Volatile.Read(ref failed); y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                Span<ushort> target = indexes.AsSpan(y * image.Width, image.Width);
                int n = image.Channels, last = 0;
                for (int x = 0; x < target.Length; x++)
                {
                    ReadOnlySpan<float> p = row.Slice(x * n, 3);
                    (float, float, float) c = (p[0], p[1], p[2]);
                    if (colors[last] != c)
                    {
                        int h = Hash(c) & size - 1, s;
                        while ((s = slots[h]) != 0 && colors[s - 1] != c) h = h + 1 & size - 1;
                        if (s == 0) { Volatile.Write(ref failed, true); return; }
                        last = s - 1;
                    }
                    target[x] = (ushort)last;
                }
            }
        });
        if (!failed) return indexes;
        ArrayPool<ushort>.Shared.Return(indexes);
        return null;

        static int Hash((float R, float G, float B) c)
        {
            uint h = BitConverter.SingleToUInt32Bits(c.R) * 0x9E3779B1u ^ BitConverter.SingleToUInt32Bits(c.G) * 0x85EBCA77u ^ BitConverter.SingleToUInt32Bits(c.B) * 0xC2B2AE3Du;
            return (int)(h >> 15 ^ h);
        }
    }

    private JpegEncoder NewJpeg(int rows)
    {
        if (plan.SamplesPerPlane > 4) throw new MagickException("too many color components for JPEG");
        JpegEncoder e = new(plan.ChunkWidth, rows, JpegColorSpace.Unknown, plan.SamplesPerPlane) 
        {
            OmitQuantTables = (plan.JpegTablesMode & 1) != 0, OmitHuffmanTables = (plan.JpegTablesMode & 2) != 0,
            Optimize = (plan.JpegTablesMode & 2) == 0,
        };
        if (plan.Photometric == TiffPhotometric.YCbCr) for (int i = 1; i < e.Components.Length; i++) e.Components[i].Table = i < 3 ? 1 : 0;
        // Unlike ImageMagick's own JPEG files, libtiff's need not be baseline.
        e.SetQuality(plan.Level, plan.Level, short.MaxValue);
        return e;
    }

    internal bool HasWideTables
    {
        get
        {
            JpegEncoder e = NewJpeg(8);
            e.Layout();
            return e.HasWideTables;
        }
    }

    internal byte[] JpegTables()
    {
        ArrayBufferWriter<byte> w = new();
        NewJpeg(8).WriteTables(w, (plan.JpegTablesMode & 1) != 0, (plan.JpegTablesMode & 2) != 0);
        return w.WrittenSpan.ToArray();
    }

    /// <summary>Returns the encoded chunks in file order; they live until <see cref="Release"/>.</summary>
    internal ReadOnlyMemory<byte>[] Encode()
    {
        int across = (plan.Width + plan.ChunkWidth - 1) / plan.ChunkWidth, down = (plan.Height + plan.ChunkHeight - 1) / plan.ChunkHeight;
        int planes = plan.Separate ? plan.Samples : 1, perPlane = across * down;
        ReadOnlyMemory<byte>[] chunks = new ReadOnlyMemory<byte>[perPlane * planes];
        int size = CoderSupport.Size(plan.RowBytes * plan.ChunkHeight);
        if (plan.Compression == TiffCompression.None) { Pack(chunks, across, size); return chunks; }

        long cost = (long)plan.ChunkWidth * plan.ChunkHeight * plan.SamplesPerPlane * 8;
        RowParallel.ForRange(chunks.Length, cost, (from, to) =>
        {
            byte[] raw = ArrayPool<byte>.Shared.Rent(size);
            float[] samples = ArrayPool<float>.Shared.Rent(plan.ChunkWidth * (plan.SamplesPerPlane + 1));
            byte[] scratch = ArrayPool<byte>.Shared.Rent((int)plan.RowBytes * 2);
            try
            {
                for (int i = from; i < to; i++)
                {
                    int c = i % perPlane, y = c / across * plan.ChunkHeight, rows = plan.Tiled ? plan.ChunkHeight : Math.Min(plan.ChunkHeight, plan.Height - y);
                    Span<byte> data = raw.AsSpan(0, (int)plan.RowBytes * rows);
                    for (int r = 0; r < rows; r++)
                        Row(y + r, c % across * plan.ChunkWidth, i / perPlane, data.Slice(r * (int)plan.RowBytes, (int)plan.RowBytes), samples, scratch);
                    chunks[i] = Compress(raw.AsMemory(0, data.Length), rows);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
                ArrayPool<byte>.Shared.Return(scratch);
                ArrayPool<float>.Shared.Return(samples);
            }
        });
        return chunks;
    }

    private byte[] Rent(int size)
    {
        byte[] b = ArrayPool<byte>.Shared.Rent(size);
        lock (_rented) _rented.Add(b);
        return b;
    }

    /// <summary>Uncompressed chunks are packed side by side in one buffer.</summary>
    private void Pack(ReadOnlyMemory<byte>[] chunks, int across, int size)
    {
        int rowBytes = (int)plan.RowBytes, perPlane = across * ((plan.Height + plan.ChunkHeight - 1) / plan.ChunkHeight);
        long total = 0;
        long[] starts = new long[chunks.Length];
        for (int i = 0; i < chunks.Length; i++) { starts[i] = total; total += (long)rowBytes * Rows(i); }
        byte[] all = Rent(CoderSupport.Size(total));
        for (int i = 0; i < chunks.Length; i++) chunks[i] = all.AsMemory((int)starts[i], rowBytes * Rows(i));
        RowParallel.ForRange(plan.Height, (long)plan.Width * plan.Samples, (from, to) =>
        {
            float[] samples = ArrayPool<float>.Shared.Rent(plan.ChunkWidth * (plan.SamplesPerPlane + 1));
            byte[] scratch = ArrayPool<byte>.Shared.Rent(rowBytes * 2);
            for (int y = from; y < to; y++)
                for (int i = y / plan.ChunkHeight * across; i < chunks.Length; i += perPlane)
                    for (int k = 0; k < across; k++)
                        Row(y, k * plan.ChunkWidth, i / perPlane, all.AsSpan((int)starts[i + k] + y % plan.ChunkHeight * rowBytes, rowBytes), samples, scratch);
            ArrayPool<float>.Shared.Return(samples);
            ArrayPool<byte>.Shared.Return(scratch);
        });
        if (plan.Tiled && plan.Height % plan.ChunkHeight is var used and not 0)
            for (int i = 0; i < chunks.Length; i++)
                if (i % perPlane >= perPlane - across) all.AsSpan((int)starts[i] + used * rowBytes, (plan.ChunkHeight - used) * rowBytes).Clear();
        if (plan.LsbFirst) Reverse(all.AsSpan(0, (int)total));

        int Rows(int i) => plan.Tiled ? plan.ChunkHeight : Math.Min(plan.ChunkHeight, plan.Height - i % perPlane * plan.ChunkHeight);
    }

    private static void Reverse(Span<byte> d)
    {
        foreach (ref byte b in d) b = TiffFax.Reverse(b);
    }

    private ReadOnlyMemory<byte> Compress(ReadOnlyMemory<byte> raw, int rows)
    {
        byte[] target;
        int n;
        switch (plan.Compression)
        {
            case TiffCompression.Lzw:
                target = Rent(TiffLzw.MaxBytes(raw.Length));
                n = TiffLzw.Encode(raw.Span, target);
                break;
            case TiffCompression.PackBits:
                target = Rent(raw.Length + raw.Length / 128 + rows + 1);
                n = PackBits(raw.Span, (int)plan.RowBytes, target);
                break;
            case TiffCompression.Zstd:
                target = Rent(CoderSupport.Size(ZstandardEncoder.GetMaxCompressedLength(raw.Length)));
                if (!ZstandardEncoder.TryCompress(raw.Span, target, out n, plan.Level, 0)) throw new MagickException("unable to compress strip");
                break;
            case TiffCompression.Lzma:
                target = Rent(CoderSupport.Size(LzmaEncoder.MaxBytes(raw.Length)));
                // libtiff chooses the distance of the delta filter before it knows the size of the samples.
                n = LzmaEncoder.Encode(raw.Span, target, plan.Level, 1);
                break;
            case TiffCompression.Lerc:
                return EncodeLerc(raw.Span, rows);
            case TiffCompression.WebP:
            {
                using PooledBufferWriter w = new();
                WebPCoder.EncodeBytes(raw.Span, plan.ChunkWidth, rows, plan.SamplesPerPlane, new WebPConfig { Quality = plan.Level, Lossless = plan.Level >= 100, Exact = plan.Level >= 100 }, w);
                n = w.WrittenCount;
                target = Rent(n);
                w.WrittenSpan.CopyTo(target);
                break;
            }
            case TiffCompression.Group3 or TiffCompression.Group4:
                target = Rent(TiffFax.MaxBytes(plan.ChunkWidth, rows));
                if (plan.Photometric == TiffPhotometric.MinIsWhite || plan.Photometric == TiffPhotometric.MinIsBlack)
                    n = TiffFax.Encode(raw.Span, plan.ChunkWidth, (int)plan.RowBytes, rows, plan.Compression == TiffCompression.Group4, target);
                else throw new MagickException("fax compression needs bilevel images");
                break;
            case TiffCompression.Jpeg:
            {
                using PooledBufferWriter w = new();
                int stride = (int)plan.RowBytes;
                NewJpeg(rows).Encode((y, row) => raw.Span.Slice(y * stride, stride).CopyTo(row), w);
                target = Rent(w.WrittenCount);
                n = w.WrittenCount;
                w.WrittenSpan.CopyTo(target);
                return target.AsMemory(0, n);
            }
            default:
            {
                target = Rent(CoderSupport.Size(ZLibEncoder.GetMaxCompressedLength(raw.Length) + 64));
                using ZLibEncoder z = new(new ZLibCompressionOptions { CompressionLevel = plan.Level });
                if (z.Compress(raw.Span, target, out int read, out n, true) != OperationStatus.Done || read != raw.Length)
                    throw new MagickException("unable to compress strip");
                break;
            }
        }
        if (plan.LsbFirst) Reverse(target.AsSpan(0, n));
        return target.AsMemory(0, n);
    }

    private ReadOnlyMemory<byte> EncodeLerc(ReadOnlySpan<byte> raw, int rows)
    {
        int pixels = checked(plan.ChunkWidth * rows), samples = plan.SamplesPerPlane, size = plan.Bits / 8;
        Lerc.DataType type = (plan.Bits, plan.Real) switch
        {
            (8, false) => plan.Signed ? Lerc.DataType.Char : Lerc.DataType.Byte,
            (16, false) => plan.Signed ? Lerc.DataType.Short : Lerc.DataType.UShort,
            (32, false) => plan.Signed ? Lerc.DataType.Int : Lerc.DataType.UInt,
            (32, true) => Lerc.DataType.Float,
            _ => Lerc.DataType.Double,
        };
        // libtiff gives up when the result is larger than this.
        byte[] target = Rent(CoderSupport.Size(Math.Max(Lerc.MaxBytes((long)pixels * samples, size, samples, pixels), 100 + raw.Length + raw.Length / 3L)));
        byte[] mask = ArrayPool<byte>.Shared.Rent((pixels + 7) / 8);
        byte[]? colors = null;
        try
        {
            Span<byte> valid = mask.AsSpan(0, (pixels + 7) / 8);
            valid.Fill(255);
            bool masked = false;
            if (!plan.Separate && plan.Extra == 2 && plan.Meta == 0 && type == Lerc.DataType.Byte)
            {
                // Alpha that is on or off everywhere becomes the mask of the pixels that exist.
                masked = true;
                for (int i = 0, p = samples - 1; i < pixels; i++, p += samples)
                {
                    if (raw[p] == 0) valid[i >> 3] &= (byte)~(0x80 >> (i & 7));
                    else if (raw[p] != 255) { masked = false; break; }
                }
                if (masked)
                {
                    int kept = --samples;
                    colors = ArrayPool<byte>.Shared.Rent(pixels * kept);
                    for (int i = 0; i < pixels; i++) raw.Slice(i * (kept + 1), kept).CopyTo(colors.AsSpan(i * kept));
                    raw = colors.AsSpan(0, pixels * kept);
                }
            }
            else if (samples == 1 && plan.Real)
            {
                for (int i = 0; i < pixels; i++)
                {
                    bool nan = size == 4 ? float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(raw[(4 * i)..])) : double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(raw[(8 * i)..]));
                    if (!nan) continue;
                    masked = true;
                    valid[i >> 3] &= (byte)~(0x80 >> (i & 7));
                }
            }
            int n = Lerc.Encode(raw, target, type, samples, plan.ChunkWidth, rows, masked ? valid : default);
            if (plan.LsbFirst) Reverse(target.AsSpan(0, n));
            return target.AsMemory(0, n);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
            if (colors is not null) ArrayPool<byte>.Shared.Return(colors);
        }
    }

    private static int PackBits(ReadOnlySpan<byte> source, int rowBytes, Span<byte> d)
    {
        int o = 0;
        for (; source.Length >= rowBytes && rowBytes > 0; source = source[rowBytes..])
        {
            ReadOnlySpan<byte> s = source[..rowBytes];
            while (s.Length > 0)
            {
                int run = 1;
                while (run < s.Length && run < 128 && s[run] == s[0]) run++;
                if (run >= 2)
                {
                    d[o++] = (byte)(1 - run);
                    d[o++] = s[0];
                    s = s[run..];
                    continue;
                }
                // A literal ends before a run of three, or before the row does.
                int n = 1;
                while (n < s.Length && n < 128 && !(n + 2 < s.Length && s[n] == s[n + 1] && s[n] == s[n + 2])) n++;
                d[o++] = (byte)(n - 1);
                s[..n].CopyTo(d[o..]);
                o += n;
                s = s[n..];
            }
        }
        return o;
    }

    // ---- Rows ----------------------------------------------------------------------------------------------------

    /// <summary>Packs one row of a chunk; what lies right of the image is zero.</summary>
    private void Row(int y, int x, int plane, Span<byte> target, float[] scratch, byte[] spare)
    {
        if (y >= plan.Height) { target.Clear(); return; }
        int columns = Math.Min(plan.ChunkWidth, plan.Width - x), used = (int)(((long)columns * plan.SamplesPerPlane * plan.Bits + 7) / 8);
        target[used..].Clear();
        Span<byte> bytes = plan.Predictor > 1 ? spare.AsSpan(0, target.Length) : target;
        bool big = plan.BigEndian && plan.Predictor <= 1;
        if (plan.Predictor > 1) bytes[used..].Clear();
        if (plan.Meta > 0 && (!plan.Separate || plane >= plan.Samples - plan.Meta))
            TiffSamples.FromQuanta(SamplesWithMeta(y, x, plane, scratch, columns), bytes, plan.Bits, plan.Real, big);
        else if (plan.Indexes is { } indexes) PackIndexes(indexes.AsSpan(y * plan.Width + x, columns), bytes, big);
        else TiffSamples.FromQuanta(Samples(image.Row(y).Slice(x * image.Channels, columns * image.Channels), plane, scratch, columns), bytes, plan.Bits, plan.Real, big);
        int stride = plan.SamplesPerPlane;
        switch (plan.Predictor)
        {
            case 2 when plan.Bits == 8: TiffCodec.DifferenceBytes(bytes, target, stride); break;
            case 2 when plan.Bits == 16: TiffCodec.Difference16(bytes, target, stride, plan.BigEndian); break;
            case 2:
                for (int i = 0; i + 4 <= bytes.Length; i += 4)
                {
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]);
                    if (i >= 4 * stride) v -= BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i - 4 * stride)..]);
                    if (plan.BigEndian) BinaryPrimitives.WriteUInt32BigEndian(target[i..], v); else BinaryPrimitives.WriteUInt32LittleEndian(target[i..], v);
                }
                break;
            case 3:
            {
                int size = plan.Bits / 8, n = bytes.Length / size;
                Span<byte> planes = spare.AsSpan(bytes.Length, bytes.Length);
                for (int b = 0; b < size; b++)
                {
                    Span<byte> p = planes.Slice((size - 1 - b) * n, n);
                    for (int i = 0, o = b; i < p.Length; i++, o += size) p[i] = bytes[o];
                }
                TiffCodec.DifferenceBytes(planes, target, stride);
                break;
            }
        }
    }

    private void PackIndexes(ReadOnlySpan<ushort> s, Span<byte> d, bool big)
    {
        int bits = plan.Bits;
        if (bits == 8) { for (int i = 0; i < s.Length; i++) d[i] = (byte)s[i]; return; }
        if (bits == 16)
        {
            foreach (ushort v in s)
            {
                if (big) BinaryPrimitives.WriteUInt16BigEndian(d, v); else BinaryPrimitives.WriteUInt16LittleEndian(d, v);
                d = d[2..];
            }
            return;
        }
        d[..((s.Length * bits + 7) / 8)].Clear();
        int perByte = 8 / bits;
        for (int i = 0; i < s.Length; i++) d[i / perByte] |= (byte)(s[i] << (8 - bits - i % perByte * bits));
    }

    /// <summary>
    /// MultispectralQuantum: the channels as they are in memory, whatever the photometric interpretation says, as many as the
    /// channel mask covers. The file has room for what was announced, so what is missing stays zero.
    /// </summary>
    private ReadOnlySpan<float> SamplesWithMeta(int y, int x, int plane, float[] scratch, int columns)
    {
        bool associate = plan.Extra == 1 && image.HasAlpha;
        int own = image.Channels, selected = MiffCoder.CountSelected(image), whole = columns * plan.SamplesPerPlane;
        Span<float> s = scratch.AsSpan(0, whole);
        ReadOnlySpan<float> row = image.Row(y).Slice(x * own, columns * own);
        if (plan.Separate)
        {
            image.MetaRow(plane - plan.Samples + plan.Meta, y).Slice(x, columns).CopyTo(s);
            if (associate) for (int i = 0; i < columns; i++) s[i] = Quantum.FromDouble(Quantum.Scale * row[i * own + own - 1] * s[i]);
            return s;
        }
        s.Clear();
        // The indexes of a palette image are a channel between the others and the meta channels.
        int index = plan.Indexes is null ? int.MaxValue : own;
        for (int c = 0; c < selected; c++)
        {
            ReadOnlySpan<float> meta = c < own || c == index ? default : image.MetaRow(c > index ? c - own - 1 : c - own, y).Slice(x, columns);
            for (int i = 0, o = c; i < columns && o < whole; i++, o += selected)
            {
                s[o] = c == index ? plan.Indexes![y * plan.Width + x + i] : c < own ? row[i * own + c] : meta[i];
                if (associate && c != own - 1) s[o] = Quantum.FromDouble(Quantum.Scale * row[i * own + own - 1] * s[o]);
            }
        }
        if (plan.Photometric == TiffPhotometric.CieLab)
            for (int i = 0; i < whole; i += selected) for (int k = i + 1; k <= i + 2 && k < whole; k++) s[k] = EncodeLab(s[k]);
        return s;
    }

    /// <summary>EncodeLabImage(): a and b are signed in the file.</summary>
    private static float EncodeLab(float sample)
    {
        double v = Quantum.Scale * sample - 0.5;
        if (v < 0.0) v += 1.0;
        return (float)(65535.0 * v);
    }

    /// <summary>The samples of a row in file order.</summary>
    private ReadOnlySpan<float> Samples(ReadOnlySpan<float> row, int plane, float[] scratch, int columns)
    {
        int n = image.Channels, colors = image.ColorChannels, stored = plan.SamplesPerPlane;
        Span<float> s = scratch.AsSpan(0, columns * stored);
        if (plan.Separate)
        {
            int c = plane == 3 ? n - 1 : colors == 1 ? 0 : plane;
            for (int i = 0, p = c; i < s.Length; i++, p += n) s[i] = row[p];
            if (plan.Extra == 1 && image.HasAlpha && plane < 3)
                for (int i = 0, p = n - 1; i < s.Length; i++, p += n) s[i] = Quantum.FromDouble(Quantum.Scale * row[p] * s[i]);
            return s;
        }
        bool gray = plan.Photometric is TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite;
        if (gray)
        {
            Span<float> g = scratch.AsSpan(columns * stored, columns);
            if (colors == 1 && n == 1) row.CopyTo(g);
            else if (colors == 1) for (int i = 0; i < g.Length; i++) g[i] = row[i * n];
            else SampleConversion.ToLuma(row, g, n);
            if (plan.Bits == 1) for (int i = 0; i < g.Length; i++) g[i] = g[i] < 32767.5f ? 0f : Quantum.Range;
            if (plan.Photometric == TiffPhotometric.MinIsWhite) TensorPrimitives.Subtract(Quantum.Range, g, g);
            if (stored == 1) return g;
            for (int i = 0; i < g.Length; i++) (s[2 * i], s[2 * i + 1]) = (g[i], row[i * n + n - 1]);
        }
        else if (colors == 1)
        {
            for (int i = 0; i < columns; i++)
            {
                s[i * stored] = s[i * stored + 1] = s[i * stored + 2] = row[i * n];
                if (stored == 4) s[i * stored + 3] = row[i * n + n - 1];
            }
        }
        else if (plan.Photometric != TiffPhotometric.CieLab && plan.Extra != 1) return row;
        else row.CopyTo(s);
        if (plan.Photometric == TiffPhotometric.CieLab)
        {
            for (int i = 0; i < s.Length; i += stored)
                for (int k = 1; k <= 2; k++) s[i + k] = EncodeLab(s[i + k]);
        }
        if (plan.Extra == 1) TiffSamples.Associate(s, stored);
        return s;
    }
}
