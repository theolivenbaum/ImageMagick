using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Palm pixmap (coders/palm.c): 1 to 8-bit indices or 5-6-5 colour, optionally compressed.</summary>
internal sealed class PalmCoder : IImageCoder
{
    private const int HeaderSize = 16;
    private const int Compressed = 0x8000, HasColormap = 0x4000, HasTransparency = 0x2000, IsDirectColor = 0x0400;
    private const int ScanLine = 0, Rle = 1, None = 0xff;

    public IReadOnlyList<string> Formats { get; } = ["PALM"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    /// <summary>The colours of 8-bit images without a colormap: a 6x6x6 cube without black, grays, and a few more.</summary>
    private static readonly PixelColor[] Palette = MakePalette();

    private static PixelColor[] MakePalette()
    {
        PixelColor[] map = new PixelColor[256];
        for (int i = 0; i < 215; i++)
        {
            int half = i / 108, k = i % 108;
            map[i] = Entry(255 - k / 18 * 51, 255 - k % 6 * 51, 255 - (k / 6 % 3 + 3 * half) * 51);
        }
        ReadOnlySpan<byte> grays = [17, 34, 68, 85, 119, 136, 170, 187, 221, 238, 192];
        for (int i = 0; i < grays.Length; i++) map[215 + i] = Entry(grays[i], grays[i], grays[i]);
        (map[226], map[227], map[228], map[229]) = (Entry(128, 0, 0), Entry(128, 0, 128), Entry(0, 128, 0), Entry(0, 128, 128));
        for (int i = 230; i < 256; i++) map[i] = Entry(0, 0, 0);
        return map;

        static PixelColor Entry(int r, int g, int b) => PixelColor.FromBytes((byte)r, (byte)g, (byte)b);
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        ByteReader r = new(data.Span);
        int next, start = 0;
        do
        {
            r.Position = start;
            int width = r.U16BE(), height = r.U16BE(), rowBytes = r.U16BE(), flags = r.U16BE(), bits = r.Byte(), version = r.Byte();
            next = r.U16BE();
            int transparent = r.Byte(), compression = r.Byte();
            r.Skip(2);
            bool compressed = (flags & Compressed) != 0;
            if (bits is not (1 or 2 or 4 or 8 or 16) || version > 2 || compression is not (ScanLine or Rle or None) || width == 0 || height == 0
                || compressed && compression == None || rowBytes * 8L < (long)width * bits) throw CoderSupport.Corrupt("improper image header");
            Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, false, r.Remaining, 1024));
            image.Attributes.Depth = bits < 16 ? 8 : 16;
            image.Attributes.Compression = !compressed ? "None" : compression == Rle ? "RLE" : "Fax";
            PaletteReader? palette = null;
            PixelColor key = default;
            if (bits == 16)
            {
                r.Skip(5);
                key = new(Quantum.Range * r.Byte() / 31, Quantum.Range * r.Byte() / 63, Quantum.Range * r.Byte() / 31);
            }
            else
            {
                // Values count down from the end of the colormap.
                PixelColor[] map = FormatSupport.GrayRamp(1 << bits);
                if (bits == 8 && (flags & HasColormap) != 0)
                {
                    int count = r.U16BE();
                    if (count > 256) throw CoderSupport.Corrupt("improper image header");
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> e = r.Take(4);
                        map[255 - i] = PixelColor.FromBytes(e[1], e[2], e[3]);
                    }
                }
                else if (bits == 8) for (int i = 0; i < 256; i++) map[255 - i] = Palette[i];
                palette = FormatSupport.SetColormap(image, map);
                key = map[map.Length - 1 & ~transparent];
            }
            if (compressed) r.Skip(2);
            ReadRows(ref r, image, rowBytes, bits, compressed ? compression : None, palette);
            palette?.Report(settings);
            if ((flags & HasTransparency) != 0) Painter.Transparent(image, key, 0, false);
            start += next * 4;
            if (next != 0 && start >= data.Length) throw CoderSupport.Truncated();
        } while (next != 0);
        return frames.Take();
    }

    private static void ReadRows(ref ByteReader r, Image image, int rowBytes, int bits, int compression, PaletteReader? palette)
    {
        byte[] row = Zlib.Pool.Rent(rowBytes), last = Zlib.Pool.Rent(rowBytes);
        try
        {
            Span<byte> s = row.AsSpan(0, rowBytes);
            last.AsSpan().Clear();
            for (int y = 0; y < image.Height; y++)
            {
                Cancellation.Check();
                if (compression == None) r.Take(rowBytes).CopyTo(s);
                else if (compression == Rle)
                {
                    for (Span<byte> t = s; t.Length > 0;)
                    {
                        int run = Math.Min(r.Byte(), t.Length);
                        t[..run].Fill(r.Byte());
                        t = t[run..];
                    }
                }
                else
                {
                    // A bit for each of the next eight bytes: whether it differs from the row above.
                    for (int i = 0; i < rowBytes; i += 8)
                    {
                        int changed = r.Byte();
                        if (y == 0) changed = 255;
                        for (int k = i; k < Math.Min(i + 8, rowBytes); k++, changed <<= 1) s[k] = (changed & 0x80) != 0 ? r.Byte() : last[k];
                    }
                    s.CopyTo(last);
                }
                if (palette is not null)
                {
                    foreach (ref byte b in s) b = (byte)~b;
                    palette.Expand(s, bits, image, y);
                    continue;
                }
                ReadOnlySpan<byte> p = s;
                for (Span<float> t = image.MutableRow(y); t.Length >= 3; t = t[3..], p = p[2..])
                {
                    int v = BinaryPrimitives.ReadUInt16BigEndian(p);
                    (t[0], t[1], t[2]) = (Quantum.Range * (v >> 11) / 31, Quantum.Range * (v >> 5 & 63) / 63, Quantum.Range * (v & 31) / 31);
                }
            }
        }
        finally
        {
            Zlib.Pool.Return(row);
            Zlib.Pool.Return(last);
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        int compression = settings.Compression?.ToUpperInvariant() switch { "RLE" or "RUNLENGTHENCODED" => Rle, "FAX" => ScanLine, _ => None };
        // As in the original, what one image sets for dithering holds for the next ones.
        QuantizeSettings quantize = BuiltinOperators.GetQuantizeSettings(settings);
        for (int i = 0; i < images.Count; i++)
        {
            using PooledBufferWriter w = new();
            WriteOne(images[i], w, compression, settings, ref quantize);
            if (i + 1 == images.Count)
            {
                output.Write(w.WrittenSpan);
                break;
            }
            while ((w.WrittenSpan.Length & 3) != 0) w.WriteByte(0);
            if (w.WrittenSpan.Length / 4 > 65535) throw new MagickException("next depth offset exceeds limit");
            byte[] file = w.WrittenSpan.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(10), (ushort)(file.Length / 4));
            output.Write(file);
        }
    }

    private static void WriteOne(Image source, IBufferWriter<byte> output, int compression, MagickSettings settings, ref QuantizeSettings quantize)
    {
        using Image image = CoderSupport.ToRgbCompatible(source);
        int colors = PropertyText.CountColors(image), bits = colors switch { <= 2 => 1, <= 4 => 2, <= 16 => 4, <= 256 => 8, _ => 16 };
        int width = image.Width, height = image.Height, rowBytes = (width + 16 / bits - 1) / (16 / bits) * 2;
        if (width > 65535 || height > 65535 || rowBytes > 65535) throw new MagickException("width or height exceeds limit");
        if (bits < 8)
        {
            if (image.Colorspace != Colorspace.Gray) ColorspaceTransform.Convert(image, Colorspace.Gray);
            ImageTypes.SetType(image, ImageType.Palette, settings);
        }
        IndexedImage? indexed = null;
        try
        {
            bool ownMap = false;
            byte[]? indices = null;
            if (bits < 8)
            {
                indexed = IndexedImage.ForWriter(image) ?? throw new MagickException("unable to write indices");
                indices = SortByIntensity(indexed.Indices, image);
            }
            else if (bits == 8 && (indexed = IndexedImage.ForWriter(image)) is not null)
            {
                ownMap = true;
                int count = indexed.Count;
                indexed.Dispose();
                indexed = null;
                quantize = quantize with { Colors = count, Dither = ImageTypes.HoldsPalette(image) ? DitherMethod.None : DitherMethod.Riemersma };
                Quantization.Quantize(image, quantize);
                indexed = IndexedImage.ForWriter(image) ?? throw new MagickException("unable to write indices");
                indices = indexed.Indices;
            }
            else if (bits == 8)
            {
                using Image map = new(256, 1, Colorspace.sRGB, false);
                Span<float> t = map.MutableRow(0);
                for (int i = 0; i < 256; i++) (t[3 * i], t[3 * i + 1], t[3 * i + 2]) = ((float)Palette[i].Red, (float)Palette[i].Green, (float)Palette[i].Blue);
                Quantization.Remap(image, map, quantize);
                indexed = IndexedImage.ForWriter(image) ?? throw new MagickException("unable to write indices");
                indices = indexed.Indices;
                byte[] place = new byte[256];
                for (int i = 0; i < indexed.Count; i++) place[i] = Find(indexed.Colors[i]);
                foreach (ref byte b in indices.AsSpan(0, width * height)) b = place[b];
            }

            int flags = (bits == 16 ? IsDirectColor : ownMap ? HasColormap : 0) | (compression != None ? Compressed : 0), key = 0;
            using PooledBufferWriter body = new();
            WriteRows(image, body, bits, rowBytes, compression, indices, bits < 8 ? indexed!.Count : 0, ref flags, ref key);

            foreach (int v in (ReadOnlySpan<int>)[width, height, rowBytes, flags]) output.WriteU16BE(v);
            output.WriteByte(bits);
            output.WriteByte(compression != None ? 2 : bits > 1 ? 1 : 0);
            output.WriteU16BE(0);
            output.WriteByte(0);
            output.WriteByte(compression);
            output.WriteU16BE(0);
            if (bits == 16) output.Write((ReadOnlySpan<byte>)[5, 6, 5, 0, 0, (byte)(key >> 11), (byte)(key >> 5 & 63), (byte)(key & 31)]);
            if (ownMap)
            {
                output.WriteU16BE(indexed!.Count);
                for (int i = 0; i < indexed.Count; i++)
                {
                    uint c = indexed.Colors[i];
                    output.Write((ReadOnlySpan<byte>)[(byte)i, (byte)c, (byte)(c >> 8), (byte)(c >> 16)]);
                }
            }
            if (compression != None) output.WriteU16BE((ushort)(body.WrittenSpan.Length + 2));
            output.Write(body.WrittenSpan);
        }
        finally { indexed?.Dispose(); }

        static byte Find(uint color)
        {
            for (int i = 0; i < 256; i++)
                if (color << 8 == ((uint)Quantum.ToByte((float)Palette[i].Red) << 8 | (uint)Quantum.ToByte((float)Palette[i].Green) << 16 | (uint)Quantum.ToByte((float)Palette[i].Blue) << 24)) return (byte)i;
            return 0;
        }
    }

    /// <summary>
    /// SortColormapByIntensity(): the indices for a colormap with the brightest entry first. Entries that only differ in alpha
    /// keep places of their own.
    /// </summary>
    private static byte[] SortByIntensity(byte[] indices, Image image)
    {
        PixelColor[] map = image.Attributes.Colormap!;
        int[] order = [.. Enumerable.Range(0, map.Length).OrderByDescending(i => map[i].Red)];
        byte[] place = new byte[256], sorted = new byte[image.Width * image.Height];
        for (int i = 0; i < order.Length; i++) place[order[i]] = (byte)i;
        for (int i = 0; i < sorted.Length; i++) sorted[i] = place[indices[i]];
        return sorted;
    }

    private static void WriteRows(Image image, PooledBufferWriter output, int bits, int rowBytes, int compression, byte[]? indices, int colors, ref int flags, ref int key)
    {
        int width = image.Width, n = image.Channels;
        byte[] row = new byte[rowBytes + 1], last = new byte[rowBytes];
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            row.AsSpan().Clear();
            if (indices is null)
            {
                ReadOnlySpan<float> p = image.Row(y);
                int g = image.ColorChannels > 1 ? 1 : 0, b = 2 * g;
                for (int x = 0; x < width; x++, p = p[n..])
                {
                    int v = (Level(p[0], 31) << 11 | Level(p[g], 63) << 5 | Level(p[b], 31)) & 0xffff;
                    if (image.HasAlpha && p[n - 1] == 0)
                    {
                        key = v;
                        flags |= HasTransparency;
                    }
                    BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(2 * x), (ushort)v);
                }
            }
            else
            {
                ReadOnlySpan<byte> p = indices.AsSpan(y * width, width);
                if (bits == 8) p.CopyTo(row);
                else
                {
                    int max = (1 << bits) - 1, divisor = Math.Max(colors - 1, 1);
                    for (int x = 0; x < width; x++) row[x * bits >> 3] |= (byte)(p[x] * max / divisor << (8 - bits - (x * bits & 7)));
                }
            }
            ReadOnlySpan<byte> s = row.AsSpan(0, rowBytes);
            if (compression == None) output.Write(s);
            else if (compression == Rle)
            {
                while (s.Length > 0)
                {
                    int run = s.IndexOfAnyExcept(s[0]);
                    run = Math.Min(run < 0 ? s.Length : run, 255);
                    output.WriteByte(run);
                    output.WriteByte(s[0]);
                    s = s[run..];
                }
            }
            else
            {
                for (int i = 0; i < rowBytes; i += 8)
                {
                    Span<byte> t = output.GetSpan(9);
                    int used = 1;
                    t[0] = 0;
                    for (int k = i; k < Math.Min(i + 8, rowBytes); k++)
                    {
                        if (y != 0 && row[k] == last[k]) continue;
                        t[0] |= (byte)(0x80 >> (k - i));
                        t[used++] = row[k];
                    }
                    output.Advance(used);
                }
                s.CopyTo(last);
            }
        }

        static int Level(float q, int max) => (int)Math.Max((double)max * q / Quantum.Range + 0.5, 0);
    }
}
