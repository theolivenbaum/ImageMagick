using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterGif(List<IImageCoder> coders) => coders.Add(new GifCoder());
}

/// <summary>GIF87a and GIF89a including animations (coders/gif.c).</summary>
internal sealed class GifCoder : IImageCoder
{
    private const int MaxFrames = 100_000;

    public IReadOnlyList<string> Formats { get; } = ["GIF", "GIF87"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("GIF8"u8);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        ReadOnlySpan<byte> magic = r.Take(6);
        if (!magic.StartsWith("GIF87"u8) && !magic.StartsWith("GIF89"u8)) throw CoderSupport.Corrupt("improper image header");
        int canvasWidth = r.U16LE(), canvasHeight = r.U16LE(), flags = r.Byte(), background = r.Byte();
        r.Skip(1);
        int globalColors = 2 << (flags & 7);
        ReadOnlySpan<byte> global = (flags & 0x80) != 0 ? r.Take(3 * globalColors) : default;
        List<Image> images = [];
        // Extensions apply to the next frame only, except for the loop count.
        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, byte[]> profiles = new(StringComparer.OrdinalIgnoreCase);
        int iterations = 1, opacity = -1, delay = 0;
        DisposeMethod dispose = DisposeMethod.Undefined;
        double gamma = 1 / 2.2;
        try
        {
            for (int c = r.TryByte(); c >= 0 && c != ';'; c = r.TryByte())
            {
                if (c == '!')
                {
                    ReadExtension(ref r);
                    continue;
                }
                if (c != ',') continue;
                if (images.Count >= MaxFrames) throw new MagickException("too many GIF frames");
                int x = r.U16LE(), y = r.U16LE(), width = r.U16LE(), height = r.U16LE(), local = r.Byte();
                int colors = (local & 0x80) == 0 ? globalColors : 2 << (local & 7);
                ReadOnlySpan<byte> map = (local & 0x80) == 0 ? global : r.Take(3 * colors);
                if (opacity == colors) colors++;
                else if (opacity > colors) opacity = -1;
                PixelColor[] colormap = new PixelColor[colors];
                for (int i = 0; i < colors; i++)
                    colormap[i] = 3 * i + 3 <= map.Length ? PixelColor.FromBytes(map[3 * i], map[3 * i + 1], map[3 * i + 2], i == opacity ? (byte)0 : (byte)255)
                        : PixelColor.FromBytes(0, 0, 0, i == opacity ? (byte)0 : (byte)255);
                ImageAttributes a = new()
                {
                    StorageClass = StorageClass.Pseudo, Colormap = colormap, Depth = 8, Compression = "LZW", Interlace = (local & 0x40) != 0 ? Interlace.GIF : Interlace.None,
                    Page = new(x, y, canvasWidth, canvasHeight), Delay = delay, Dispose = dispose, Iterations = iterations, Scene = images.Count, Gamma = gamma,
                };
                if ((local & 0x80) == 0)
                {
                    // The entries of a colormap have an alpha value even in an opaque image.
                    PixelColor b = colormap[Math.Min(background, colors - 1)];
                    a.Background = b with { HasAlpha = true, Alpha = b.HasAlpha ? b.Alpha : Quantum.Opaque, Depth = 8 };
                    if (opacity >= 0) a.TransparentColor = colormap[opacity] with { Depth = 8 };
                }
                foreach ((string key, string value) in properties) a.Properties[key] = value;
                foreach ((string key, byte[] value) in profiles) Metadata.ProfileReader.Set(a, key, value);
                properties.Clear();
                profiles.Clear();
                Colorspace space = gamma != 1.0 ? Colorspace.sRGB : Array.TrueForAll(colormap, k => k.Red == k.Green && k.Green == k.Blue) ? Colorspace.Gray : Colorspace.RGB;
                images.Add(ReadFrame(data, settings, ref r, width, height, a, space, opacity >= 0, (local & 0x40) != 0));
                opacity = -1;
            }
            if (images.Count == 0) throw CoderSupport.Corrupt("negative or zero image size");
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }

        void ReadExtension(ref ByteReader r)
        {
            int label = r.Byte();
            switch (label)
            {
                case 0xf9:
                    for (ReadOnlySpan<byte> b = Block(ref r); !b.IsEmpty; b = Block(ref r))
                    {
                        if (b.Length < 4) continue;
                        dispose = (DisposeMethod)(b[0] >> 2 & 7);
                        delay = BinaryPrimitives.ReadUInt16LittleEndian(b[1..]);
                        if ((b[0] & 1) != 0) opacity = b[3];
                    }
                    break;
                case 0xfe:
                    StringBuilder text = new();
                    for (ReadOnlySpan<byte> b = Block(ref r); !b.IsEmpty; b = Block(ref r)) text.Append(Encoding.Latin1.GetString(b));
                    properties["comment"] = CoderSupport.Text(text.ToString());
                    break;
                case 0xff:
                    ReadOnlySpan<byte> id = Block(ref r);
                    if (id.IsEmpty) break;
                    if (id.StartsWith("NETSCAPE2.0"u8))
                    {
                        for (ReadOnlySpan<byte> b = Block(ref r); !b.IsEmpty; b = Block(ref r))
                        {
                            iterations = b.Length >= 3 ? BinaryPrimitives.ReadUInt16LittleEndian(b[1..]) : 0;
                            if (iterations != 0) iterations++;
                        }
                        break;
                    }
                    using (PooledBufferWriter w = new())
                    {
                        string name = CoderSupport.Latin1(id[..Math.Min(11, id.Length)]);
                        for (ReadOnlySpan<byte> b = Block(ref r); !b.IsEmpty; b = Block(ref r)) w.Write(b);
                        if (w.WrittenCount == 0) break;
                        if (name == "ImageMagick")
                        {
                            if (w.WrittenCount > 6 && double.TryParse(w.WrittenSpan[6..], CultureInfo.InvariantCulture, out double g)) gamma = g;
                        }
                        else profiles[name switch { "ICCRGBG1012" => "icc", "MGK8BIM0000" => "8bim", "MGKIPTC0000" => "iptc", _ => "gif:" + name }] = w.WrittenSpan.ToArray();
                    }
                    break;
                default:
                    while (!Block(ref r).IsEmpty) { }
                    break;
            }
        }
    }

    /// <summary>The next data sub-block; empty at the terminator and at the end of the file.</summary>
    private static ReadOnlySpan<byte> Block(ref ByteReader r)
    {
        int n = r.TryByte();
        if (n <= 0) return default;
        if (n > r.Remaining) { r.Skip(r.Remaining); return default; }
        return r.Take(n);
    }

    private static Image ReadFrame(ReadOnlyMemory<byte> data, MagickSettings settings, ref ByteReader r, int width, int height, ImageAttributes attributes, Colorspace space, bool alpha, bool interlaced)
    {
        int bits = r.Byte();
        if (bits > 11) throw CoderSupport.Corrupt("bad LZW code size");
        // Join the sub-blocks first: it keeps the bit reader simple.
        int start = r.Position, length = 0;
        for (ReadOnlySpan<byte> b = Block(ref r); !b.IsEmpty; b = Block(ref r)) length += b.Length;
        int end = r.Position;
        Image image = CoderSupport.NewImage(width, height, space, alpha, length, 4096);
        int total = width * height;
        byte[] codes = Zlib.Pool.Rent(length);
        byte[]? indices = Zlib.Pool.Rent(total);
        try
        {
            image.Attributes = attributes;
            r.Position = start;
            for (int o = 0; o < length;)
            {
                ReadOnlySpan<byte> b = Block(ref r);
                b.CopyTo(codes.AsSpan(o));
                o += b.Length;
            }
            r.Position = end;
            if (DecodeLzw(codes.AsSpan(0, length), bits, indices.AsSpan(0, total)) < total) throw CoderSupport.Truncated();
            byte[]? inOrder = interlaced ? IndexPlane.Rent(total) : null;
            PaletteReader palette = new(attributes.Colormap);
            RowParallel.ForRange(height, image.Stride, (from, to) =>
            {
                float[]? wide = image.ColorChannels == 1 ? ArrayPool<float>.Shared.Rent(width * 4) : null;
                for (int i = from; i < to; i++)
                {
                    Span<byte> s = indices.AsSpan(i * width, width);
                    int y = interlaced ? InterlacedRow(i, height) : i;
                    Span<float> row = image.MutableRow(y);
                    palette.Constrain(s);
                    if (inOrder is not null) s.CopyTo(inOrder.AsSpan(y * width));
                    if (wide is null) { palette.Expand(s, row, alpha); continue; }
                    palette.Expand(s, wide.AsSpan(0, width * 4), alpha: true);
                    for (int x = 0, o = 0; x < width; x++) { row[o++] = wide[4 * x]; if (alpha) row[o++] = wide[4 * x + 3]; }
                }
                if (wide is not null) ArrayPool<float>.Shared.Return(wide);
            });
            PaletteReader.AttachIndices(image, inOrder ?? indices);
            palette.Report(settings);
            if (inOrder is null) indices = null;
            return image;
        }
        catch { image.Dispose(); throw; }
        finally
        {
            Zlib.Pool.Return(codes);
            if (indices is not null) Zlib.Pool.Return(indices);
        }
    }

    /// <summary>Image row of the i-th stored row: every 8th, every 8th from 4, every 4th from 2, every 2nd from 1.</summary>
    internal static int InterlacedRow(int i, int height)
    {
        int n = (height + 7) / 8;
        if (i < n) return i * 8;
        i -= n;
        n = (height + 3) / 8;
        if (i < n) return i * 8 + 4;
        i -= n;
        n = (height + 1) / 4;
        return i < n ? i * 4 + 2 : (i - n) * 2 + 1;
    }

    /// <summary>
    /// Expands LZW codes. A table entry is the place in the output where its string was first seen, so strings are copied
    /// in one go instead of being walked backwards.
    /// </summary>
    /// <returns>Indices written.</returns>
    private static int DecodeLzw(ReadOnlySpan<byte> s, int dataBits, Span<byte> target)
    {
        Span<int> position = stackalloc int[4096];
        Span<ushort> lengths = stackalloc ushort[4096];
        int clear = 1 << dataBits, end = clear + 1, slot = clear + 2, bits = dataBits + 1, maximum = 1 << bits;
        int o = 0, i = 0, held = 0, previous = -1, previousLength = 0;
        ulong buffer = 0;
        while (o < target.Length)
        {
            if (held < bits)
            {
                if (s.Length - i >= 8)
                {
                    // Tops the buffer up to at least 56 bits.
                    buffer |= BinaryPrimitives.ReadUInt64LittleEndian(s[i..]) << held;
                    int n = (63 - held) >> 3;
                    i += n;
                    held += n * 8;
                    if (held < 64) buffer &= (1ul << held) - 1;
                }
                else while (held <= 56 && i < s.Length) { buffer |= (ulong)s[i++] << held; held += 8; }
                if (held < bits) break;
            }
            int code = (int)buffer & (maximum - 1 & 4095);
            buffer >>= bits;
            held -= bits;
            if (code == clear)
            {
                (slot, bits, maximum, previous) = (clear + 2, dataBits + 1, 2 << dataBits, -1);
                continue;
            }
            if (code == end) break;
            int start = o, length;
            if (code < clear)
            {
                target[o++] = code > 255 ? (byte)0 : (byte)code;
                length = 1;
            }
            else
            {
                if (previous < 0) throw CoderSupport.Corrupt("bad LZW code");
                if (code < slot)
                {
                    length = lengths[code];
                    int from = position[code];
                    if (o + length <= target.Length) CopyString(target, from, o, length);
                    else target.Slice(from, target.Length - o).CopyTo(target[o..]);
                    o += length;
                }
                else
                {
                    // The code being defined: the previous string plus its own first index.
                    length = previousLength + 1;
                    for (int k = 0; k < length && o < target.Length; k++) target[o++] = target[previous + k];
                }
            }
            if (previous >= 0 && slot < 4096)
            {
                position[slot] = previous;
                lengths[slot++] = (ushort)(previousLength + 1);
                if (slot >= maximum && bits < 12) maximum = 1 << ++bits;
            }
            previous = start;
            previousLength = length;
        }
        return Math.Min(o, target.Length);
    }

    private static void CopyString(Span<byte> target, int from, int to, int length)
    {
        // Most strings are short: one 8-byte move covers them when there is room behind.
        if (length <= 8 && to + 8 <= target.Length && from + 8 <= to)
            BinaryPrimitives.WriteUInt64LittleEndian(target[to..], BinaryPrimitives.ReadUInt64LittleEndian(target[from..]));
        else target.Slice(from, length).CopyTo(target[to..]);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        bool version87 = format == "GIF87", interlaced = settings.Interlace is not (null or Interlace.None or Interlace.Undefined);
        ImageAttributes first = images[0].Attributes;
        output.Write(version87 ? "GIF87a"u8 : "GIF89a"u8);
        output.WriteU16LE(Math.Max(images[0].Width, first.Page.Width));
        output.WriteU16LE(Math.Max(images[0].Height, first.Page.Height));
        byte[] global = new byte[768], local = new byte[768];
        int globalBits = 0, count = version87 ? 1 : images.Count;
        for (int frame = 0; frame < count; frame++)
        {
            if (images[frame].Width > 65535 || images[frame].Height > 65535) throw new MagickException("width or height exceeds limit");
            using Image image = CoderSupport.ToRgbCompatible(images[frame]);
            ImageAttributes a = image.Attributes;
            using IndexedImage indexed = ReduceColors(image, settings, out int opacity);
            int bits = 1;
            if (opacity >= 0)
            {
                PixelColor t = a.TransparentColor;
                indexed.Colors[opacity] = Quantum.ToByte((float)t.Red) | (uint)Quantum.ToByte((float)t.Green) << 8 | (uint)Quantum.ToByte((float)t.Blue) << 16;
            }
            while (bits < 8 && 1 << bits < indexed.Count) bits++;
            Array.Clear(local);
            for (int i = 0; i < indexed.Count; i++)
            {
                uint c = indexed.Colors[i];
                (local[3 * i], local[3 * i + 1], local[3 * i + 2]) = ((byte)c, (byte)(c >> 8), (byte)(c >> 16));
            }
            if (frame == 0)
            {
                output.WriteByte(0xf0 | bits - 1);
                PixelColor b = a.Background;
                int back = Array.FindIndex(a.Colormap!, p => p.Red == b.Red && p.Green == b.Green && p.Blue == b.Blue && (!image.HasAlpha || p.Alpha == b.Alpha));
                output.WriteByte(Math.Max(back, 0));
                output.WriteByte(0);
                output.Write(local.AsSpan(0, 3 << bits));
                local.CopyTo(global, 0);
                globalBits = bits;
            }
            if (!version87) WriteExtensions(output, a, frame == 0 && count > 1 && a.Iterations != 1, opacity);
            output.WriteByte(',');
            output.WriteU16LE(Math.Clamp(a.Page.X, 0, 65535));
            output.WriteU16LE(Math.Clamp(a.Page.Y, 0, 65535));
            output.WriteU16LE(image.Width);
            output.WriteU16LE(image.Height);
            int flags = interlaced ? 0x40 : 0;
            if (bits <= globalBits && local.AsSpan(0, 3 * indexed.Count).SequenceEqual(global.AsSpan(0, 3 * indexed.Count))) output.WriteByte(flags);
            else
            {
                output.WriteByte(flags | 0x80 | bits - 1);
                output.Write(local.AsSpan(0, 3 << bits));
            }
            int codeBits = Math.Max(bits, 2);
            output.WriteByte(codeBits);
            EncodeLzw(output, indexed.Indices, image.Width, image.Height, codeBits, interlaced);
            output.WriteByte(0);
        }
        output.WriteByte(';');
    }

    /// <summary>
    /// Gives the image a colormap of at most 256 colours. <paramref name="opacity"/> is the index of the transparent colour,
    /// the most transparent entry, or -1 for an opaque image.
    /// </summary>
    private static IndexedImage ReduceColors(Image image, MagickSettings settings, out int opacity)
    {
        bool opaque = CoderSupport.IsOpaque(image);
        ImageType type = opaque ? ImageType.Palette : ImageType.PaletteBilevelAlpha;
        IndexedImage? indexed = IndexedImage.ForWriter(image);
        if (indexed is null) ImageTypes.SetType(image, type, settings);
        opacity = opaque ? -1 : MostTransparent(image.Attributes.Colormap!);
        if (opacity < 0 && !opaque)
        {
            indexed?.Dispose();
            indexed = null;
            ImageTypes.SetType(image, type, settings);
            opacity = MostTransparent(image.Attributes.Colormap!);
        }
        return indexed ?? IndexedImage.ForWriter(image) ?? throw new MagickException("cannot reduce the image to 256 colors");

        static int MostTransparent(PixelColor[] map)
        {
            int best = -1;
            for (int i = 0; i < map.Length; i++)
                if (map[i].Alpha != Quantum.Opaque && (best < 0 || Math.Abs(map[i].Alpha) < Math.Abs(map[best].Alpha))) best = i;
            return best;
        }
    }

    private static void WriteExtensions(IBufferWriter<byte> output, ImageAttributes a, bool loop, int opacity)
    {
        if (loop)
        {
            output.Write((ReadOnlySpan<byte>)[(byte)'!', 0xff, 11]);
            output.Write("NETSCAPE2.0\u0003\u0001"u8);
            output.WriteU16LE(a.Iterations > 0 ? a.Iterations - 1 : 0);
            output.WriteByte(0);
        }
        output.Write((ReadOnlySpan<byte>)[(byte)'!', 0xf9, 4]);
        output.WriteByte((int)a.Dispose << 2 | (opacity >= 0 ? 1 : 0));
        output.WriteU16LE((int)Math.Min(100L * Math.Max(a.Delay, 0) / Math.Max(a.TicksPerSecond, 1), 65535));
        output.WriteByte(Math.Max(opacity, 0));
        output.WriteByte(0);
        if (Math.Abs(a.Gamma - 1 / 2.2) > 1e-12)
        {
            output.Write((ReadOnlySpan<byte>)[(byte)'!', 0xff, 11]);
            output.Write("ImageMagick"u8);
            WriteBlocks(output, Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"gamma={a.Gamma:G6}")));
        }
        if (a.Properties.TryGetValue("comment", out string? comment))
        {
            output.Write((ReadOnlySpan<byte>)[(byte)'!', 0xfe]);
            WriteBlocks(output, Encoding.UTF8.GetBytes(comment));
        }
        foreach ((string name, byte[] profile) in a.Profiles)
        {
            string? id = name.ToLowerInvariant() switch
            {
                "icc" or "icm" => "ICCRGBG1012", "iptc" => "MGKIPTC0000", "8bim" => "MGK8BIM0000",
                { } n when n.StartsWith("gif:", StringComparison.Ordinal) => name[4..].PadRight(11, '\0')[..11],
                _ => null,
            };
            if (id is null) continue;
            output.Write((ReadOnlySpan<byte>)[(byte)'!', 0xff, 11]);
            output.Write(Encoding.Latin1.GetBytes(id));
            WriteBlocks(output, profile);
        }
    }

    private static void WriteBlocks(IBufferWriter<byte> output, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int n = Math.Min(data.Length, 255);
            output.WriteByte(n);
            output.Write(data[..n]);
            data = data[n..];
        }
        output.WriteByte(0);
    }

    /// <summary>The greedy LZW of EncodeImage(); produces the same codes with a cheaper hash.</summary>
    private static void EncodeLzw(IBufferWriter<byte> output, ReadOnlySpan<byte> indices, int width, int height, int dataBits, bool interlaced)
    {
        const int HashBits = 13, HashSize = 1 << HashBits;
        // Entry: key (prefix code << 8 | index) << 12 | code. Zero is free, since codes start above the clear code.
        Span<uint> table = stackalloc uint[HashSize];
        table.Clear();
        int clear = 1 << dataBits, free = clear + 2, bits = dataBits + 1, maximum = (1 << bits) - 1, held = 0;
        ulong buffer = 0;
        Span<byte> packet = stackalloc byte[256 + 8];
        int used = 1, waiting = -1;
        Put(output, packet, clear);
        for (int y = 0; y < height; y++)
        {
            Cancellation.Check();
            foreach (byte index in indices.Slice((interlaced ? InterlacedRow(y, height) : y) * width, width))
            {
                if (waiting < 0) { waiting = index; continue; }
                uint key = (uint)waiting << 8 | index;
                int h = (int)((key * 0x9E3779B1u) >> 32 - HashBits);
                uint e;
                while ((e = table[h]) != 0 && e >> 12 != key) h = (h + 1) & (HashSize - 1);
                if (e != 0) { waiting = (int)(e & 4095); continue; }
                Put(output, packet, waiting);
                if (free < 4096) table[h] = key << 12 | (uint)free++;
                else
                {
                    table.Clear();
                    free = clear + 2;
                    Put(output, packet, clear);
                    bits = dataBits + 1;
                    maximum = (1 << bits) - 1;
                }
                waiting = index;
            }
        }
        Put(output, packet, waiting);
        Put(output, packet, clear + 1);
        while (held > 0) { packet[used++] = (byte)buffer; buffer >>= 8; held -= 8; if (used == 256) Flush(output, packet); }
        if (used > 1) Flush(output, packet);

        void Put(IBufferWriter<byte> output, Span<byte> packet, int code)
        {
            buffer |= (ulong)code << held;
            held += bits;
            while (held >= 8)
            {
                packet[used++] = (byte)buffer;
                buffer >>= 8;
                held -= 8;
                if (used == 256) Flush(output, packet);
            }
            if (free > maximum)
            {
                bits++;
                maximum = bits == 12 ? 4096 : (1 << bits) - 1;
            }
        }

        void Flush(IBufferWriter<byte> output, Span<byte> packet)
        {
            packet[0] = (byte)(used - 1);
            output.Write(packet[..used]);
            used = 1;
        }
    }
}
