using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterBmp(List<IImageCoder> coders)
    {
        coders.Add(new BmpCoder());
        coders.Add(new DibCoder());
    }
}

/// <summary>Code shared by BMP (coders/bmp.c), DIB (coders/dib.c) and icons.</summary>
internal static class WindowsBitmap
{
    public const int Rgb = 0, Rle8 = 1, Rle4 = 2, Bitfields = 3, Jpeg = 4, Png = 5, AlphaBitfields = 6;

    public static int RowBytes(int width, int bits) => CoderSupport.Size(((long)width * bits + 31) / 32 * 4);

    /// <summary>DecodeImage(): expands run lengths to one index per pixel, bottom row first. Returns the bytes used.</summary>
    public static int DecodeRunLength(ReadOnlySpan<byte> s, Span<byte> pixels, int width, int height, bool nibbles)
    {
        pixels.Clear();
        int i = 0, p = 0, x = 0, y = 0;
        bool end = false;
        while (y < height && p < pixels.Length && !end)
        {
            if (i >= s.Length) break;
            int count = s[i++];
            if (count > 0)
            {
                if (i >= s.Length) break;
                byte value = s[i++];
                Span<byte> run = pixels.Slice(p, Math.Min(count, pixels.Length - p));
                if (!nibbles) run.Fill(value);
                else for (int k = 0; k < run.Length; k++) run[k] = (byte)((k & 1) != 0 ? value & 15 : value >> 4);
                p += run.Length;
                x += count;
                continue;
            }
            if (i >= s.Length) break;
            count = s[i++];
            switch (count)
            {
                case 0: x = 0; y++; p = (int)Math.Min((long)y * width, pixels.Length); break;
                case 1: end = true; break;
                case 2:
                    if (i + 2 > s.Length) throw CoderSupport.Truncated();
                    x += s[i++];
                    y += s[i++];
                    p = (int)Math.Min((long)y * width + x, pixels.Length);
                    break;
                default:
                    int n = Math.Min(count, pixels.Length - p), bytes = nibbles ? (n + 1) / 2 : n;
                    if (i + bytes > s.Length) throw CoderSupport.Truncated();
                    if (!nibbles) s.Slice(i, n).CopyTo(pixels[p..]);
                    else for (int k = 0; k < n; k++) pixels[p + k] = (byte)((k & 1) != 0 ? s[i + k / 2] & 15 : s[i + k / 2] >> 4);
                    p += n;
                    x += n;
                    i += bytes;
                    if (nibbles ? (n & 3) is 1 or 2 : (n & 1) != 0) i++;
                    break;
            }
        }
        if (!end) i += 2;
        if (p < pixels.Length) throw new MagickException("unable to runlength decode image");
        return Math.Min(i, s.Length);
    }

    /// <summary>EncodeImage(): RLE8 with runs only, no literals.</summary>
    /// <param name="rows">Padded rows, bottom row first.</param>
    public static int EncodeRunLength(ReadOnlySpan<byte> rows, int width, int height, int rowBytes, Span<byte> target)
    {
        int o = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> s = rows.Slice(y * rowBytes, width);
            while (!s.IsEmpty)
            {
                int n = s[..Math.Min(s.Length, 255)].IndexOfAnyExcept(s[0]);
                if (n < 0) n = Math.Min(s.Length, 255);
                target[o++] = (byte)n;
                target[o++] = s[0];
                s = s[n..];
            }
            target[o++] = 0;
            target[o++] = 0;
        }
        target[o++] = 0;
        target[o++] = 1;
        return o;
    }

    public static void UnpackIndices(Image image, ReadOnlyMemory<byte> data, int rowBytes, int bits, PaletteReader palette, MagickSettings settings, bool isIcon = false)
    {
        palette.KeepIndices(image);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
                palette.Expand(data.Span.Slice((image.Height - 1 - y) * rowBytes, rowBytes), bits, image, y);
        });
        palette.AttachIndices(image);
        palette.Report(settings, isIcon);
    }

    /// <summary>Lays out palette rows bottom up, padded to 32 bits.</summary>
    public static byte[] PackIndices(IndexedImage indexed, int width, int height, int bits, out int length)
    {
        int row = RowBytes(width, bits);
        length = CoderSupport.Size((long)row * height);
        byte[] pixels = Zlib.Pool.Rent(length);
        for (int y = 0; y < height; y++) indexed.PackRow(y, width, bits, pixels.AsSpan((height - 1 - y) * row, row));
        return pixels;
    }

    public static void WriteColormap(IBufferWriter<byte> output, IndexedImage indexed, int entries, int entrySize, bool alpha = false)
    {
        Span<byte> t = output.GetSpan(entries * entrySize)[..(entries * entrySize)];
        t.Clear();
        for (int i = 0; i < Math.Min(indexed.Count, entries); i++)
        {
            uint c = indexed.Colors[i];
            (t[i * entrySize], t[i * entrySize + 1], t[i * entrySize + 2]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
            if (alpha) t[i * entrySize + 3] = (byte)(c >> 24);
        }
        output.Advance(t.Length);
    }

    /// <summary>Reverses the row order (negative heights).</summary>
    public static void Flip(Image image)
    {
        float[] spare = ArrayPool<float>.Shared.Rent(image.Stride);
        for (int a = 0, b = image.Height - 1; a < b; a++, b--)
        {
            image.Row(a).CopyTo(spare);
            image.Row(b).CopyTo(image.MutableRow(a));
            spare.AsSpan(0, image.Stride).CopyTo(image.MutableRow(b));
        }
        ArrayPool<float>.Shared.Return(spare);
    }

    /// <summary>Resolution in pixels per metre, as both writers compute it.</summary>
    public static (uint X, uint Y) PixelsPerMeter(ImageAttributes a)
    {
        double scale = a.Units == ResolutionUnits.PixelsPerCentimeter ? 100.0 : 100.0 / 2.54;
        return (Cast(scale * a.ResolutionX + 0.5), Cast(scale * a.ResolutionY + 0.5));
        static uint Cast(double v) => double.IsNaN(v) || v < 0 ? 0 : v > uint.MaxValue ? uint.MaxValue : (uint)v;
    }
}

/// <summary>Windows and OS/2 bitmaps, 1 to 64 bits per pixel.</summary>
internal sealed class BmpCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["BMP", "BMP2", "BMP3"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 2 && ((h[0] == 'B' && h[1] is (byte)'M' or (byte)'A') || (h[0] == 'C' && h[1] == 'I'));

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        List<Image> images = [];
        try
        {
            ByteReader r = new(data.Span);
            ReadOnlySpan<byte> magic = r.Take(2);
            uint previousOffset = 0;
            do
            {
                Image image = ReadFrame(data, ref r, magic, ref previousOffset, settings, out uint next, out bool embedded);
                images.Add(image);
                if (embedded) break;
                if (next != 0)
                {
                    if (next < r.Position || next > data.Length) throw CoderSupport.Corrupt("improper image header");
                    r.Position = (int)next;
                }
                if (r.Remaining < 2) break;
                magic = r.Take(2);
            }
            while (Matches(magic));
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadFrame(ReadOnlyMemory<byte> data, ref ByteReader r, ReadOnlySpan<byte> magic, ref uint previousOffset,
        MagickSettings settings, out uint next, out bool embedded)
    {
        ReadOnlySpan<byte> file = data.Span;
        int start = r.Position - 2;
        next = 0;
        embedded = false;
        while (magic[0] == 'B' && magic[1] == 'A')
        {
            r.Skip(4);
            next = r.U32LE();
            r.Skip(4);
            magic = r.Take(2);
        }
        bool icon = magic[0] == 'C' && magic[1] == 'I';
        if (!icon && !(magic[0] == 'B' && magic[1] == 'M')) throw CoderSupport.Corrupt("improper image header");
        uint fileSize = r.U32LE();
        r.Skip(4);
        uint offset = r.U32LE(), size = r.U32LE();
        bool ignoreSize = settings.Option("bmp:ignore-filesize") is "true" or "on" or "yes" or "1";
        if (size is not (12 or 40 or 52 or 56 or (>= 64 and <= 124)) || icon && size is not (12 or 40 or 64)
            || !ignoreSize && fileSize > file.Length || offset < size) throw CoderSupport.Corrupt("improper image header");
        offset = Math.Max(14 + size, offset);
        int width, height, bits, compression = 0;
        uint colors = 0, red = 0, green = 0, blue = 0, alpha = 0;
        ImageAttributes a = new() { Units = ResolutionUnits.PixelsPerCentimeter };
        uint space = 0, profileOffset = 0, profileSize = 0;
        if (size == 12)
        {
            width = (short)r.U16LE();
            height = (short)r.U16LE();
            if (r.U16LE() != 1) throw CoderSupport.Corrupt("static planes value not equal to one");
            bits = r.U16LE();
        }
        else
        {
            width = r.I32LE();
            height = r.I32LE();
            int planes = r.U16LE();
            bits = r.U16LE();
            compression = (int)Math.Min(r.U32LE(), 99);
            r.Skip(4);
            a.ResolutionX = r.U32LE() / 100.0;
            a.ResolutionY = r.U32LE() / 100.0;
            colors = r.U32LE();
            r.Skip(4);
            bool masks = compression is WindowsBitmap.Bitfields or WindowsBitmap.AlphaBitfields;
            if (height < 0 && compression != WindowsBitmap.Rgb && !masks) throw new MagickException("compress not supported");
            if (size > 40 || masks)
            {
                red = r.U32LE();
                green = r.U32LE();
                blue = r.U32LE();
                if (compression == WindowsBitmap.AlphaBitfields && size == 40) alpha = r.U32LE();
                if ((size == 40 || compression == WindowsBitmap.AlphaBitfields) && bits is not (16 or 32)) throw CoderSupport.Corrupt("unsupported bits per pixel");
            }
            if (size >= 56) alpha = r.U32LE();
            if (size >= 108)
            {
                space = r.U32LE();
                Span<double> xyz = stackalloc double[9];
                foreach (ref double v in xyz) v = r.U32LE() / (double)0x40000000;
                double gamma = r.U32LE() / 65536.0 + r.U32LE() / 65536.0 + r.U32LE() / 65536.0;
                if (space == 0)
                {
                    a.Gamma = gamma / 3.0;
                    double redScale = Quantum.SafeReciprocal(xyz[0] + xyz[1] + xyz[2]), greenScale = Quantum.SafeReciprocal(xyz[3] + xyz[4] + xyz[5]),
                        blueScale = Quantum.SafeReciprocal(xyz[6] + xyz[7] + xyz[8]);
                    a.Chromaticity = a.Chromaticity with
                    {
                        RedX = xyz[0] * redScale, RedY = xyz[1] * redScale, GreenX = xyz[3] * greenScale, GreenY = xyz[4] * greenScale,
                        BlueX = xyz[6] * blueScale, BlueY = xyz[7] * blueScale,
                    };
                }
            }
            if (size >= 124)
            {
                a.RenderingIntent = r.U32LE() switch
                {
                    1 => RenderingIntent.Saturation, 2 => RenderingIntent.Relative, 4 => RenderingIntent.Perceptual, 8 => RenderingIntent.Absolute,
                    _ => a.RenderingIntent,
                };
                profileOffset = r.U32LE();
                profileSize = r.U32LE();
                r.Skip(4);
            }
            if (compression is WindowsBitmap.Jpeg or WindowsBitmap.Png)
            {
                if ((long)start + offset > file.Length) throw CoderSupport.Truncated();
                embedded = true;
                string name = compression == WindowsBitmap.Png ? "PNG" : "JPEG";
                IImageCoder coder = ImageFile.Find(name) ?? throw new MagickException($"{name} compress not supported");
                return coder.Read(data[(start + (int)offset)..], name, settings)[0];
            }
            if (planes != 1) throw CoderSupport.Corrupt("static planes value not equal to one");
        }
        if (!ignoreSize && fileSize != 0 && start == 0 && next == 0 && fileSize != file.Length) throw CoderSupport.Corrupt("length and filesize do not match");
        if (width <= 0 || height is 0 or int.MinValue) throw CoderSupport.Corrupt("negative or zero image size");
        if (bits is not (1 or 4 or 8 or 16 or 24 or 32 or 64) || compression == WindowsBitmap.Rle8 && bits != 8
            || compression == WindowsBitmap.Rle4 && bits != 4 || compression == WindowsBitmap.Bitfields && bits < 16) throw CoderSupport.Corrupt("unsupported bits per pixel");
        if (compression > 3 && compression != WindowsBitmap.AlphaBitfields) throw CoderSupport.Corrupt("unrecognized image compression");
        if (bits < 16 && colors > 1u << bits) throw CoderSupport.Corrupt("unrecognized number of colors");
        if (offset == previousOffset) throw CoderSupport.Corrupt("improper image header");
        previousOffset = offset;
        a.Compression = compression switch { WindowsBitmap.Rgb => "None", WindowsBitmap.Rle8 or WindowsBitmap.Rle4 => "RLE", _ => null };
        a.Format = size switch { 12 => "BMP2", 40 => "BMP3", _ => "" };
        a.Depth = bits <= 8 ? bits : bits == 64 ? 16 : 8;
        int rows = Math.Abs(height);
        bool runs = compression is WindowsBitmap.Rle8 or WindowsBitmap.Rle4, fields = compression is WindowsBitmap.Bitfields or WindowsBitmap.AlphaBitfields;

        if ((long)start + offset > file.Length) throw CoderSupport.Truncated();
        ReadOnlyMemory<byte> pixels = data[(start + (int)offset)..];
        int rowBytes = WindowsBitmap.RowBytes(width, bits);
        long length = (long)rowBytes * rows;
        if (runs ? length * (compression == WindowsBitmap.Rle4 ? 2 : 1) / 256 > file.Length : length > pixels.Length) throw CoderSupport.Truncated();
        bool matte = fields && alpha != 0;
        if (compression == WindowsBitmap.Rgb && size == 40 && bits == 32) matte = HasAlphaByte(pixels.Span[..(int)length]);
        Image image = CoderSupport.NewImage(width, rows, Colorspace.sRGB, matte, long.MaxValue, 1);
        try
        {
            image.Attributes = a;
            int used = (int)length;
            if (bits <= 8)
            {
                int count = colors == 0 ? 1 << bits : (int)colors, entry = size is 12 or 64 ? 3 : 4;
                r.Position = start + 14 + (int)size;
                PaletteReader palette = PaletteReader.Attach(image, r.Take(count * entry), entry, bgr: true);
                if (!runs) WindowsBitmap.UnpackIndices(image, pixels, rowBytes, bits, palette, settings);
                else
                {
                    int total = CoderSupport.Size((long)width * rows);
                    byte[] indices = Zlib.Pool.Rent(total);
                    try
                    {
                        used = WindowsBitmap.DecodeRunLength(pixels.Span, indices.AsSpan(0, total), width, rows, compression == WindowsBitmap.Rle4);
                        WindowsBitmap.UnpackIndices(image, indices, width, 8, palette, settings);
                    }
                    finally { Zlib.Pool.Return(indices); }
                }
            }
            else if (bits == 24) CoderSupport.UnpackRows(image, pixels, rowBytes, SampleLayout.Bgr, SampleFormat.UInt8, bottomUp: true);
            else if (bits == 64) CoderSupport.UnpackRows(image, pixels, rowBytes, SampleLayout.Bgra, SampleFormat.UInt16LittleEndian, bottomUp: true);
            else
            {
                if (!fields || (red | green | blue) == 0) (red, green, blue) = bits == 16 ? (0x7c00u, 0x3e0u, 0x1fu) : (0xff0000u, 0xff00u, 0xffu);
                if (!fields) alpha = matte ? 0xff000000 : 0;
                if (bits == 32 && (red, green, blue) == (0xff0000u, 0xff00u, 0xffu) && (!matte || alpha == 0xff000000))
                    CoderSupport.UnpackRows(image, pixels, rowBytes, SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
                else UnpackFields(image, pixels, rowBytes, bits, red, green, blue, alpha);
            }
            r.Position = start + (int)offset + used;
            if (height < 0) WindowsBitmap.Flip(image);
            if (space == 0x4D424544 && profileOffset > 0 && profileSize >= 4) ReadProfile(a, file, ref r, start + 14L + profileOffset, profileSize);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static bool HasAlphaByte(ReadOnlySpan<byte> s)
    {
        for (; s.Length >= Vector<byte>.Count; s = s[Vector<byte>.Count..])
            if ((Vector.AsVectorUInt32(new Vector<byte>(s)) & new Vector<uint>(0xff000000)) != Vector<uint>.Zero) return true;
        for (int i = 3; i < s.Length; i += 4) if (s[i] != 0) return true;
        return false;
    }

    private static void ReadProfile(ImageAttributes a, ReadOnlySpan<byte> file, ref ByteReader r, long offset, uint size)
    {
        if (offset < r.Position || offset + size > file.Length) return;
        ReadOnlySpan<byte> p = file.Slice((int)offset, (int)size);
        uint actual = BinaryPrimitives.ReadUInt32BigEndian(p);
        if (actual > 0 && actual < size) p = p[..(int)actual];
        Metadata.ProfileReader.Set(a, "icc", p.ToArray());
        r.Position = (int)(offset + size);
    }

    /// <summary>Moves a masked field to the top of 16 bits and replicates it downwards (ExpandBitfield).</summary>
    private readonly struct Field
    {
        private readonly uint _mask;
        private readonly int _shift, _bits;

        public Field(uint mask)
        {
            _mask = mask;
            _shift = mask == 0 ? 0 : BitOperations.LeadingZeroCount(mask);
            _bits = BitOperations.LeadingZeroCount(~(mask << _shift));
        }

        public float Extract(uint pixel)
        {
            uint v = ((pixel & _mask) << _shift) >> 16, r = v;
            if (_bits is 0 or >= 16) return v;
            for (int s = _bits; s < 16; s += _bits) r |= v >> s;
            return r;
        }
    }

    private static void UnpackFields(Image image, ReadOnlyMemory<byte> data, int rowBytes, int bits, uint red, uint green, uint blue, uint alpha)
    {
        Field fr = new(red), fg = new(green), fb = new(blue), fa = new(alpha);
        int channels = image.Channels;
        RowParallel.ForRange(image.Height, image.Stride * 4L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = data.Span.Slice((image.Height - 1 - y) * rowBytes, rowBytes);
                Span<float> t = image.MutableRow(y);
                uint previous = 0;
                (float r, float g, float b, float a) = (fr.Extract(0), fg.Extract(0), fb.Extract(0), fa.Extract(0));
                for (; t.Length >= channels; t = t[channels..])
                {
                    uint v;
                    if (bits == 16) { v = BinaryPrimitives.ReadUInt16LittleEndian(s); s = s[2..]; }
                    else { v = BinaryPrimitives.ReadUInt32LittleEndian(s); s = s[4..]; }
                    if (v != previous) { (r, g, b, a) = (fr.Extract(v), fg.Extract(v), fb.Extract(v), fa.Extract(v)); previous = v; }
                    if (channels == 4) t[3] = a;
                    t[2] = b;
                    t[1] = g;
                    t[0] = r;
                }
            }
        });
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        ImageAttributes a = images[0].Attributes;
        int width = image.Width, height = image.Height;
        int type = (settings.Option("bmp:format") ?? format).ToLowerInvariant() switch { "bmp2" => 2, "bmp3" => 3, "bmp4" => 4, _ => format switch { "BMP2" => 2, "BMP3" => 3, _ => 4 } };
        if (type == 2 && (width > 32767 || height > 32767)) throw new MagickException("width or height exceeds limit");
        bool runs = string.Equals(settings.Compression, "RLE", StringComparison.OrdinalIgnoreCase);
        using IndexedImage? indexed = image.HasAlpha ? null : IndexedImage.ForWriter(image);
        int bits, compression = WindowsBitmap.Rgb, colors = 0, entry = type > 2 ? 4 : 3;
        (uint R, uint G, uint B, uint A) masks = (0xff0000, 0xff00, 0xff, 0xff000000);
        string subtype = "";
        if (indexed is not null)
        {
            bits = runs ? 8 : indexed.Count <= 2 ? 1 : indexed.Count <= 16 ? 4 : 8;
            colors = 1 << bits;
        }
        else
        {
            if (type > 2) subtype = settings.Option("bmp:subtype")?.ToUpperInvariant() ?? "";
            (subtype, masks) = (image.HasAlpha, subtype) switch
            {
                (true, "ARGB4444") => (subtype, (0xf00u, 0xf0u, 0xfu, 0xf000u)),
                (true, "ARGB1555") => (subtype, (0x7c00u, 0x3e0u, 0x1fu, 0x8000u)),
                (false, "RGB555") => (subtype, (0x7c00u, 0x3e0u, 0x1fu, 0u)),
                (false, "RGB565") => (subtype, (0xf800u, 0x7e0u, 0x1fu, 0u)),
                _ => ("", masks),
            };
            if (subtype != "") (type, bits, compression) = (4, 16, WindowsBitmap.Bitfields);
            else
            {
                bool matte = type > 3 && image.HasAlpha;
                bits = matte || type == 3 && image.HasAlpha && settings.Option("bmp3:alpha") is "true" or "on" or "yes" or "1" ? 32 : 24;
                if (matte) compression = WindowsBitmap.Bitfields;
            }
        }
        byte[]? profile = type > 3 ? a.Profiles.GetValueOrDefault("icc") : null;
        int size = type switch { 2 => 12, 3 => 40, 
            _ => a.RenderingIntent != RenderingIntent.Undefined || profile is not null ? 124
                : !image.HasAlpha && a.Gamma == 0 && subtype == "" ? 40 : 108 };
        int rowBytes = WindowsBitmap.RowBytes(width, bits), offset = 14 + size + colors * entry;
        long imageSize = (long)rowBytes * height;
        if (imageSize > int.MaxValue - 65536) throw new MagickException("width or height exceeds limit");

        byte[]? pixels = null;
        try
        {
            if (indexed is not null)
            {
                pixels = WindowsBitmap.PackIndices(indexed, width, height, bits, out int length);
                if (type > 2 && bits == 8 && !string.Equals(settings.Compression, "None", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] encoded = Zlib.Pool.Rent(CoderSupport.Size(2L * (rowBytes + 2) * (height + 2)));
                    length = WindowsBitmap.EncodeRunLength(pixels, width, height, rowBytes, encoded);
                    Zlib.Pool.Return(pixels);
                    pixels = encoded;
                    compression = WindowsBitmap.Rle8;
                }
                imageSize = length;
            }
            int pad = profile is null ? 0 : (4 - profile.Length % 4) % 4;
            output.Write("BM"u8);
            output.WriteU32LE((uint)(offset + imageSize + (profile?.Length ?? 0) + pad));
            output.WriteU32LE(0);
            output.WriteU32LE((uint)offset);
            output.WriteU32LE((uint)size);
            if (type == 2)
            {
                output.WriteU16LE(width);
                output.WriteU16LE(height);
                output.WriteU16LE(1);
                output.WriteU16LE(bits);
            }
            else
            {
                (uint x, uint y) = WindowsBitmap.PixelsPerMeter(a);
                output.WriteU32LE((uint)width);
                output.WriteU32LE((uint)height);
                output.WriteU16LE(1);
                output.WriteU16LE(bits);
                foreach (uint v in (ReadOnlySpan<uint>)[(uint)compression, (uint)imageSize, x, y, (uint)colors, (uint)colors]) output.WriteU32LE(v);
            }
            if (size > 40)
            {
                foreach (uint v in (ReadOnlySpan<uint>)[masks.R, masks.G, masks.B, masks.A, profile is null ? 0x73524742u : 0x4D424544u]) output.WriteU32LE(v);
                Chromaticity c = a.Chromaticity;
                foreach ((double px, double py) in (ReadOnlySpan<(double, double)>)[(c.RedX, c.RedY), (c.GreenX, c.GreenY), (c.BlueX, c.BlueY)])
                {
                    double cx = Math.Clamp(px, 0, 1), cy = Math.Clamp(py, 0, 1), cz = Math.Max(0, 1.0 - (cx + cy));
                    foreach (double v in (ReadOnlySpan<double>)[cx, cy, cz]) output.WriteU32LE((uint)(v * 0x40000000));
                }
                // The original writes no gamma.
                for (int i = 0; i < 3; i++) output.WriteU32LE(0);
                if (size == 124)
                    foreach (uint v in (ReadOnlySpan<uint>)[Intent(a.RenderingIntent), profile is null ? 0 : (uint)(offset + imageSize - 14), (uint)((profile?.Length ?? 0) + pad), 0]) output.WriteU32LE(v);
            }
            if (indexed is not null)
            {
                WindowsBitmap.WriteColormap(output, indexed, colors, entry);
                output.Write(pixels.AsSpan(0, (int)imageSize));
            }
            else if (bits == 16) PackFields(image, output, rowBytes, subtype);
            else CoderSupport.PackRows(image, output, rowBytes, bits == 24 ? SampleLayout.Bgr : SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
            if (profile is not null)
            {
                output.Write(profile);
                for (int i = 0; i < pad; i++) output.WriteByte(0);
            }
        }
        finally { if (pixels is not null) Zlib.Pool.Return(pixels); }
    }

    private static uint Intent(RenderingIntent intent) => intent switch
    {
        RenderingIntent.Saturation => 1, RenderingIntent.Relative => 2, RenderingIntent.Perceptual => 4, RenderingIntent.Absolute => 8, _ => 0,
    };

    private static void PackFields(Image image, IBufferWriter<byte> output, int rowBytes, string subtype)
    {
        (int alphaBits, int redBits, int greenBits) = subtype switch { "ARGB4444" => (4, 4, 4), "ARGB1555" => (1, 5, 5), "RGB565" => (0, 5, 6), _ => (0, 5, 5) };
        int total = CoderSupport.Size((long)rowBytes * image.Height), channels = image.Channels, colors = image.ColorChannels;
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride * 4L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<byte> t = target.Span.Slice((image.Height - 1 - y) * rowBytes, rowBytes);
                for (ReadOnlySpan<float> s = image.Row(y); s.Length >= channels; s = s[channels..], t = t[2..])
                {
                    int g = colors == 3 ? 1 : 0, b = colors == 3 ? 2 : 0;
                    int v = alphaBits > 0 ? SampleConversion.ToLevel(s[channels - 1], (1 << alphaBits) - 1) : 0;
                    v = v << redBits | SampleConversion.ToLevel(s[0], (1 << redBits) - 1);
                    v = v << greenBits | SampleConversion.ToLevel(s[g], (1 << greenBits) - 1);
                    v = v << redBits | SampleConversion.ToLevel(s[b], (1 << redBits) - 1);
                    BinaryPrimitives.WriteUInt16LittleEndian(t, (ushort)v);
                }
                t.Clear();
            }
        });
        output.Advance(total);
    }
}

/// <summary>A bare BITMAPINFOHEADER image without the file header.</summary>
internal sealed class DibCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["DIB", "ICODIB"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 40 && h.StartsWith(new byte[] { 40, 0, 0, 0 }) && h[12] == 1 && h[13] == 0;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        if (r.U32LE() != 40) throw CoderSupport.Corrupt("improper image header");
        int width = r.I32LE(), height = r.I32LE(), planes = r.U16LE(), bits = r.U16LE();
        uint compression = r.U32LE(), imageSize = r.U32LE(), x = r.U32LE(), y = r.U32LE(), colors = r.U32LE(), important = r.U32LE();
        uint red = 0x7c00, green = 0x3e0, blue = 0x1f;
        if (compression == WindowsBitmap.Bitfields && bits is 16 or 32)
        {
            (uint mr, uint mg, uint mb) = (r.U32LE(), r.U32LE(), r.U32LE());
            if (compression == WindowsBitmap.Bitfields && mr != 0 && mg != 0 && mb != 0) (red, green, blue) = (mr, mg, mb);
        }
        if (width <= 0 || height is 0 or int.MinValue) throw CoderSupport.Corrupt("negative or zero image size");
        if (planes != 1 || bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression > 3 || compression == WindowsBitmap.Rle8 && bits != 8
            || compression == WindowsBitmap.Rle4 && bits != 4 || compression == WindowsBitmap.Bitfields && bits < 16
            || bits < 16 && colors > 1u << bits || bits >= 16 && colors != 0 || important > 256 || imageSize > data.Length)
            throw CoderSupport.Corrupt("improper image header");
        int rows = Math.Abs(height), rowBytes = WindowsBitmap.RowBytes(width, bits), start = r.Position + (bits > 8 ? 0 : 4 * (colors == 0 ? 1 << bits : (int)colors));
        long length = (long)rowBytes * rows;
        bool runs = compression is WindowsBitmap.Rle8 or WindowsBitmap.Rle4;
        if (start > data.Length || (runs ? length / 128 > data.Length : length > data.Length - start)) throw CoderSupport.Truncated();
        ReadOnlyMemory<byte> pixels = data[start..];
        Image image = CoderSupport.NewImage(width, rows, Colorspace.sRGB, bits == 32, long.MaxValue, 1);
        try
        {
            image.Attributes = new() { Units = ResolutionUnits.PixelsPerCentimeter, ResolutionX = x / 100.0, ResolutionY = y / 100.0, Depth = 8 };
            if (bits <= 8)
            {
                PaletteReader palette = PaletteReader.Attach(image, r.Take(start - r.Position), 4, bgr: true);
                if (!runs) WindowsBitmap.UnpackIndices(image, pixels, rowBytes, bits, palette, settings);
                else
                {
                    int total = CoderSupport.Size((long)width * rows);
                    byte[] indices = Zlib.Pool.Rent(total);
                    try
                    {
                        WindowsBitmap.DecodeRunLength(pixels.Span, indices.AsSpan(0, total), width, rows, compression == WindowsBitmap.Rle4);
                        WindowsBitmap.UnpackIndices(image, indices, width, 8, palette, settings);
                    }
                    finally { Zlib.Pool.Return(indices); }
                }
            }
            else if (bits == 16)
            {
                for (int row = 0; row < rows; row++)
                {
                    ReadOnlySpan<byte> s = pixels.Span.Slice((rows - 1 - row) * rowBytes, rowBytes);
                    for (Span<float> t = image.MutableRow(row); t.Length >= 3; t = t[3..], s = s[2..])
                    {
                        uint word = BinaryPrimitives.ReadUInt16LittleEndian(s);
                        (t[0], t[1], t[2]) = (Scale(word, red), Scale(word, green), Scale(word, blue));
                    }
                }
            }
            else CoderSupport.UnpackRows(image, pixels, rowBytes, bits == 24 ? SampleLayout.Bgr : SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
            if (height < 0) WindowsBitmap.Flip(image);
            return [image];
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>ScaleMaskedValue(): a field rounded to 8 bits.</summary>
    private static float Scale(uint word, uint mask)
    {
        int shift = BitOperations.TrailingZeroCount(mask), bits = 32 - BitOperations.LeadingZeroCount(mask >> shift);
        uint value = (word & mask) >> shift, maximum = (1u << bits) - 1;
        return 257f * (byte)(bits >= 8 ? value >> bits - 8 : (value * 255 + maximum / 2) / maximum);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        using IndexedImage? indexed = image.HasAlpha ? null : IndexedImage.ForWriter(image);
        int width = image.Width, height = image.Height;
        int bits = indexed is not null ? CoderSupport.IdentifyGray(image) == GrayKind.Bilevel ? 1 : 8 : image.HasAlpha ? 32 : 24;
        int colors = indexed is null ? 0 : 1 << bits, rowBytes = WindowsBitmap.RowBytes(width, bits), length = CoderSupport.Size((long)rowBytes * height);
        (uint x, uint y) = WindowsBitmap.PixelsPerMeter(images[0].Attributes);
        byte[]? pixels = null;
        try
        {
            bool runs = bits == 8 && string.Equals(settings.Compression, "RLE", StringComparison.OrdinalIgnoreCase);
            if (indexed is not null)
            {
                pixels = WindowsBitmap.PackIndices(indexed, width, height, bits, out _);
                if (runs)
                {
                    byte[] encoded = Zlib.Pool.Rent(CoderSupport.Size(2L * (rowBytes + 2) * (height + 2)));
                    length = WindowsBitmap.EncodeRunLength(pixels, width, height, rowBytes, encoded);
                    Zlib.Pool.Return(pixels);
                    pixels = encoded;
                }
            }
            output.WriteU32LE(40);
            output.WriteU32LE((uint)width);
            output.WriteU32LE((uint)height);
            output.WriteU16LE(1);
            output.WriteU16LE(bits);
            foreach (uint v in (ReadOnlySpan<uint>)[runs ? 1u : 0u, (uint)length, x, y, (uint)colors, (uint)colors]) output.WriteU32LE(v);
            if (indexed is null) CoderSupport.PackRows(image, output, rowBytes, bits == 24 ? SampleLayout.Bgr : SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
            else
            {
                WindowsBitmap.WriteColormap(output, indexed, colors, 4);
                output.Write(pixels.AsSpan(0, length));
            }
        }
        finally { if (pixels is not null) Zlib.Pool.Return(pixels); }
    }
}
