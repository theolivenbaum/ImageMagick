using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterSimple(List<IImageCoder> coders)
    {
        coders.Add(new QoiCoder());
        coders.Add(new FarbfeldCoder());
        coders.Add(new PcxCoder());
        coders.Add(new SgiCoder());
        coders.Add(new TgaCoder());
        coders.Add(new RawCoder());
        coders.Add(new Rgb565Coder());
    }
}

/// <summary>Quite OK image format (coders/qoi.c).</summary>
internal sealed class QoiCoder : IImageCoder
{
    private const long MaxPixels = 400_000_000;

    public IReadOnlyList<string> Formats { get; } = ["QOI"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("qoif"u8);

    // Pixels are held as the little-endian bytes R, G, B, A.
    private static int Hash(uint p) => (int)((p & 255) * 3 + (p >> 8 & 255) * 5 + (p >> 16 & 255) * 7 + (p >> 24) * 11) & 63;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        if (!Matches(r.Take(4))) throw CoderSupport.Corrupt("improper image header");
        uint width = r.U32BE(), height = r.U32BE();
        int channels = r.Byte(), space = r.Byte();
        if (width == 0 || height == 0 || channels is not (3 or 4) || space > 1) throw CoderSupport.Corrupt("improper image header");
        if ((double)width * height > MaxPixels) throw new MagickException("width or height exceeds limit");
        Image image = CoderSupport.NewImage(width, height, space == 0 ? Colorspace.sRGB : Colorspace.RGB, channels == 4, r.Remaining, 62);
        int total = CoderSupport.Size((long)width * height * 4);
        byte[] pixels = Zlib.Pool.Rent(total);
        try
        {
            image.Attributes.Depth = 8;
            if (space == 1) image.Attributes.Gamma = 1;
            Decode(data.Span[14..], pixels.AsSpan(0, total));
            CoderSupport.UnpackRows(image, pixels.AsMemory(0, total), (int)width * 4, SampleLayout.Rgba, SampleFormat.UInt8);
            return [image];
        }
        catch { image.Dispose(); throw; }
        finally { Zlib.Pool.Return(pixels); }
    }

    private static void Decode(ReadOnlySpan<byte> s, Span<byte> target)
    {
        Span<uint> seen = stackalloc uint[64];
        seen.Clear();
        uint p = 0xff000000;
        // The end marker is 8 bytes long, so whole operations can be read without checks until close to the end.
        while (!target.IsEmpty)
        {
            if (s.IsEmpty) throw CoderSupport.Truncated();
            int op = s[0], run = 1, used = 1;
            if (op == 0xfe)
            {
                if (s.Length < 4) throw CoderSupport.Truncated();
                p = p & 0xff000000 | s[1] | (uint)s[2] << 8 | (uint)s[3] << 16;
                used = 4;
            }
            else if (op == 0xff)
            {
                if (s.Length < 5) throw CoderSupport.Truncated();
                p = BinaryPrimitives.ReadUInt32LittleEndian(s[1..]);
                used = 5;
            }
            else switch (op >> 6)
            {
                case 0: p = seen[op]; break;
                case 1: p = Shift(p, (op >> 4 & 3) - 2, (op >> 2 & 3) - 2, (op & 3) - 2); break;
                case 2:
                    if (s.Length < 2) throw CoderSupport.Truncated();
                    int green = (op & 63) - 32;
                    p = Shift(p, green - 8 + (s[1] >> 4), green, green - 8 + (s[1] & 15));
                    used = 2;
                    break;
                default: run = Math.Min((op & 63) + 1, target.Length / 4); break;
            }
            s = s[used..];
            seen[Hash(p)] = p;
            for (int i = 0; i < run; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, p);
                target = target[4..];
            }
        }
    }

    private static uint Shift(uint p, int r, int g, int b)
        => p & 0xff000000 | (uint)(p + r) & 255 | (uint)((p >> 8) + g & 255) << 8 | (uint)((p >> 16) + b & 255) << 16;

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        if ((long)image.Width * image.Height > MaxPixels) throw new MagickException("width or height exceeds limit");
        output.Write("qoif"u8);
        output.WriteU32BE((uint)image.Width);
        output.WriteU32BE((uint)image.Height);
        output.WriteByte(image.HasAlpha ? 4 : 3);
        output.WriteByte(image.Colorspace is Colorspace.RGB or Colorspace.scRGB ? 1 : 0);
        byte[] row = Zlib.Pool.Rent(image.Width * 4);
        Span<uint> seen = stackalloc uint[64];
        seen.Clear();
        uint previous = 0xff000000;
        int run = 0;
        for (int y = 0; y < image.Height; y++)
        {
            SampleConversion.PackRow(image, y, row, SampleLayout.Rgba, SampleFormat.UInt8);
            Span<byte> t = output.GetSpan(image.Width * 5 + 1);
            int o = 0;
            for (ReadOnlySpan<byte> s = row.AsSpan(0, image.Width * 4); s.Length >= 4; s = s[4..])
            {
                uint p = BinaryPrimitives.ReadUInt32LittleEndian(s);
                if (p == previous)
                {
                    if (++run == 62) { t[o++] = 0xc0 | 61; run = 0; }
                    continue;
                }
                if (run > 0) { t[o++] = (byte)(0xc0 | run - 1); run = 0; }
                int h = Hash(p);
                if (seen[h] == p) t[o++] = (byte)h;
                else
                {
                    seen[h] = p;
                    if (p >> 24 != previous >> 24)
                    {
                        t[o] = 0xff;
                        BinaryPrimitives.WriteUInt32LittleEndian(t[(o + 1)..], p);
                        o += 5;
                    }
                    else
                    {
                        int r = (sbyte)(p - previous), g = (sbyte)((p >> 8) - (previous >> 8)), b = (sbyte)((p >> 16) - (previous >> 16));
                        int rg = (sbyte)(r - g), bg = (sbyte)(b - g);
                        if ((uint)(r + 2) < 4 && (uint)(g + 2) < 4 && (uint)(b + 2) < 4) t[o++] = (byte)(0x40 | r + 2 << 4 | g + 2 << 2 | b + 2);
                        else if ((uint)(g + 32) < 64 && (uint)(rg + 8) < 16 && (uint)(bg + 8) < 16)
                        {
                            t[o] = (byte)(0x80 | g + 32);
                            t[o + 1] = (byte)(rg + 8 << 4 | bg + 8);
                            o += 2;
                        }
                        else
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(t[o..], p << 8 | 0xfe);
                            o += 4;
                        }
                    }
                }
                previous = p;
            }
            if (y == image.Height - 1 && run > 0) t[o++] = (byte)(0xc0 | run - 1);
            output.Advance(o);
        }
        Zlib.Pool.Return(row);
        output.Write("\0\0\0\0\0\0\0\u0001"u8);
    }
}

/// <summary>Farbfeld: 16-bit big-endian RGBA (coders/farbfeld.c).</summary>
internal sealed class FarbfeldCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["FARBFELD", "FF"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("farbfeld"u8);
    public bool TrustsExtension(string format) => true;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        if (!Matches(r.Take(8))) throw CoderSupport.Corrupt("improper image header");
        uint width = r.U32BE(), height = r.U32BE();
        if ((double)width * height * 8 > r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, true, r.Remaining, 1 / 8.0);
        CoderSupport.UnpackRows(image, data[16..], (int)width * 8, SampleLayout.Rgba, SampleFormat.UInt16BigEndian);
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        output.Write("farbfeld"u8);
        output.WriteU32BE((uint)image.Width);
        output.WriteU32BE((uint)image.Height);
        CoderSupport.PackRows(image, output, CoderSupport.Size(image.Width * 8L), SampleLayout.Rgba, SampleFormat.UInt16BigEndian);
    }
}

/// <summary>Conversion between separate sample planes and interleaved rows.</summary>
internal static class Planes
{
    /// <summary>Copies one plane into every <paramref name="count"/>-th quantum of an interleaved row.</summary>
    public static void Insert(ReadOnlySpan<float> plane, Span<float> row, int channel, int count)
    {
        for (int x = 0, o = channel; x < plane.Length && o < row.Length; x++, o += count) row[o] = plane[x];
    }

    /// <summary>Three planes that follow each other become a row of RGB.</summary>
    public static void Interleave(ReadOnlySpan<float> planes, Span<float> row)
    {
        int n = row.Length / 3;
        ReadOnlySpan<float> r = planes[..n], g = planes.Slice(n, n), b = planes.Slice(2 * n, n);
        if (Avx512F.IsSupported)
        {
            // Every index picks from two registers: 0 to 15 the first, 16 to 31 the second.
            Vector512<int> rg0 = Vector512.Create(0, 16, 0, 1, 17, 0, 2, 18, 0, 3, 19, 0, 4, 20, 0, 5), b0 = Vector512.Create(0, 1, 16, 3, 4, 17, 6, 7, 18, 9, 10, 19, 12, 13, 20, 15),
                rg1 = Vector512.Create(21, 0, 6, 22, 0, 7, 23, 0, 8, 24, 0, 9, 25, 0, 10, 26), b1 = Vector512.Create(0, 21, 2, 3, 22, 5, 6, 23, 8, 9, 24, 11, 12, 25, 14, 15),
                rg2 = Vector512.Create(0, 11, 27, 0, 12, 28, 0, 13, 29, 0, 14, 30, 0, 15, 31, 0), b2 = Vector512.Create(26, 1, 2, 27, 4, 5, 28, 7, 8, 29, 10, 11, 30, 13, 14, 31);
            while (r.Length >= 16 && row.Length >= 48)
            {
                Vector512<float> x = Vector512.Create(r), y = Vector512.Create(g), z = Vector512.Create(b);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, rg0, y), b0, z).CopyTo(row);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, rg1, y), b1, z).CopyTo(row[16..]);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, rg2, y), b2, z).CopyTo(row[32..]);
                r = r[16..];
                g = g[16..];
                b = b[16..];
                row = row[48..];
            }
        }
        g = g[..r.Length];
        b = b[..r.Length];
        for (int x = 0; x < r.Length && row.Length >= 3; x++, row = row[3..]) (row[2], row[1], row[0]) = (b[x], g[x], r[x]);
    }

    /// <summary>Three planes that follow each other become the colours of a row of RGBA, whose alpha stays.</summary>
    public static void InterleaveColors(ReadOnlySpan<float> planes, Span<float> row)
    {
        int n = row.Length / 4;
        ReadOnlySpan<float> r = planes[..n], g = planes.Slice(n, n), b = planes.Slice(2 * n, n);
        for (int x = 0; x < r.Length && row.Length >= 4; x++, row = row[4..]) (row[2], row[1], row[0]) = (b[x], g[x], r[x]);
    }

    public static void Extract(ReadOnlySpan<float> row, Span<float> plane, int channel, int count)
    {
        for (int x = 0, o = channel; x < plane.Length && o < row.Length; x++, o += count) plane[x] = row[o];
    }

    /// <summary>Copies one plane into every <paramref name="count"/>-th sample of an interleaved row.</summary>
    public static void Insert(ReadOnlySpan<byte> plane, Span<byte> row, int channel, int count, int bytes)
    {
        if (bytes == 1)
        {
            for (int x = 0, o = channel; x < plane.Length && o < row.Length; x++, o += count) row[o] = plane[x];
            return;
        }
        for (int x = 0, o = channel * bytes; x + bytes <= plane.Length; x += bytes, o += count * bytes) plane.Slice(x, bytes).CopyTo(row[o..]);
    }

    public static void Extract(ReadOnlySpan<byte> row, Span<byte> plane, int channel, int count, int bytes)
    {
        if (bytes == 1)
        {
            for (int x = 0, o = channel; x < plane.Length && o < row.Length; x++, o += count) plane[x] = row[o];
            return;
        }
        for (int x = 0, o = channel * bytes; x + bytes <= plane.Length; x += bytes, o += count * bytes) row.Slice(o, bytes).CopyTo(plane[x..]);
    }
}

/// <summary>ZSoft Paintbrush, single (PCX) and multi-page (DCX) (coders/pcx.c).</summary>
internal sealed class PcxCoder : IImageCoder
{
    private const int MaxPages = 1024;
    private const uint DcxMagic = 0x3ADE68B1;

    public IReadOnlyList<string> Formats { get; } = ["PCX", "DCX"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h)
        => h.Length >= 4 && (h[0] == 10 && h[1] is 2 or 5 || BinaryPrimitives.ReadUInt32LittleEndian(h) == DcxMagic);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        List<int> pages = [];
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data.Span) == DcxMagic)
        {
            r.Skip(4);
            for (int i = 0; i < MaxPages; i++)
            {
                uint offset = r.U32LE();
                if (offset == 0) break;
                if (offset >= data.Length) throw CoderSupport.Corrupt("improper image header");
                pages.Add((int)offset);
            }
            if (pages.Count == 0) throw CoderSupport.Corrupt("improper image header");
        }
        else pages.Add(0);
        List<Image> images = [];
        try
        {
            foreach (int page in pages)
            {
                if (images.Count > 0 && data.Span[page] != 10) break;
                images.Add(ReadPage(data[page..]));
                images[^1].Attributes.Scene = images.Count - 1;
            }
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadPage(ReadOnlyMemory<byte> data)
    {
        ByteReader r = new(data.Span);
        if (r.Byte() != 10) throw CoderSupport.Corrupt("improper image header");
        int version = r.Byte(), encoding = r.Byte(), bits = r.Byte(), left = r.U16LE(), top = r.U16LE(), right = r.U16LE(), bottom = r.U16LE();
        int resolutionX = r.U16LE(), resolutionY = r.U16LE();
        if (right < left || bottom < top || bits is not (1 or 2 or 4 or 8)) throw CoderSupport.Corrupt("improper image header");
        int width = right - left + 1, height = bottom - top + 1;
        ReadOnlySpan<byte> map = r.Take(48);
        r.Skip(1);
        int planes = r.Byte(), rowBytes = r.U16LE();
        r.Skip(60);
        if (planes is 0 or > 6 || bits == 8 && planes is not (1 or 3 or 4) || rowBytes < (width * bits + 7) / 8) throw CoderSupport.Corrupt("improper image header");
        int colors = 16;
        if ((bits != 8 || planes == 1) && (version is 3 or 5 || bits * planes == 1)) colors = Math.Min(1 << bits * planes, 256);
        long size = (long)rowBytes * planes * height;
        if (size / 32 > data.Length) throw CoderSupport.Truncated();
        bool direct = bits == 8 && planes != 1;
        int total = CoderSupport.Size(size), stride = rowBytes * planes;
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, direct && planes == 4, data.Length, 512);
        byte[] raw = Zlib.Pool.Rent(total);
        try
        {
            image.Attributes = new()
            {
                Depth = bits, Page = new(left, top, 0, 0), HasOwnOffset = true, Units = ResolutionUnits.PixelsPerInch, ResolutionX = resolutionX, ResolutionY = resolutionY,
                Colors = colors,
            };
            Span<byte> t = raw.AsSpan(0, total);
            if (encoding == 0) r.Take(total).CopyTo(t);
            else Expand(ref r, t);
            if (direct)
            {
                RowParallel.ForRange(height, image.Stride * 2L, (from, to) =>
                {
                    byte[] row = Zlib.Pool.Rent(width * planes);
                    for (int y = from; y < to; y++)
                    {
                        for (int p = 0; p < planes; p++) Planes.Insert(raw.AsSpan(y * stride + p * rowBytes, width), row.AsSpan(0, width * planes), p, planes, 1);
                        SampleConversion.UnpackRow(row, planes == 3 ? SampleLayout.Rgb : SampleLayout.Rgba, SampleFormat.UInt8, image, y);
                    }
                    Zlib.Pool.Return(row);
                });
                return image;
            }
            PaletteReader palette;
            // One bit per pixel ignores the colormap: a set bit is black.
            if (bits * planes == 1) palette = PaletteReader.Attach(image, [0, 0, 0, 255, 255, 255], 3, bgr: false);
            else if (version == 5 && colors > 16)
            {
                r.Skip(1);
                palette = PaletteReader.Attach(image, r.Take(3 * colors), 3, bgr: false);
            }
            else
            {
                byte[] padded = new byte[3 * colors];
                map[..Math.Min(map.Length, padded.Length)].CopyTo(padded);
                palette = PaletteReader.Attach(image, padded, 3, bgr: false);
            }
            palette.KeepIndices(image);
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> s = raw.AsSpan(y * stride, stride);
                Span<byte> index = palette.IndicesOf(image, y);
                if (planes > 1) JoinPlanes(s, rowBytes, planes, index);
                else if (bits == 8) s[..width].CopyTo(index);
                else PaletteReader.Unpack(s, index, bits);
                if (bits * planes == 1) for (int x = 0; x < index.Length; x++) index[x] ^= 1;
                PaletteReader.Constrain(index, image.Attributes.Colormap!.Length);
                palette.Expand(index, image.MutableRow(y), alpha: false);
            }
            palette.AttachIndices(image);
            return image;
        }
        catch { image.Dispose(); throw; }
        finally { Zlib.Pool.Return(raw); }
    }

    private static void Expand(ref ByteReader r, Span<byte> t)
    {
        ReadOnlySpan<byte> s = r.Take(r.Remaining);
        int i = 0, o = 0, start = r.Position - s.Length;
        while (o < t.Length)
        {
            if (i >= s.Length) throw CoderSupport.Truncated();
            byte b = s[i++];
            if (b < 0xc0) { t[o++] = b; continue; }
            if (i >= s.Length) throw CoderSupport.Truncated();
            int n = Math.Min(b & 63, t.Length - o);
            b = s[i++];
            if (n == 1) t[o++] = b;
            else { t.Slice(o, n).Fill(b); o += n; }
        }
        r.Position = start + i;
    }

    private static void JoinPlanes(ReadOnlySpan<byte> s, int rowBytes, int planes, Span<byte> index)
    {
        for (int x = 0; x < index.Length; x++)
        {
            int v = 0;
            for (int p = 0; p < planes; p++) v |= (s[p * rowBytes + (x >> 3)] >> 7 - (x & 7) & 1) << p;
            index[x] = (byte)v;
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (format != "DCX") { WritePage(images[0], output, settings); return; }
        if (images.Count >= MaxPages) throw new MagickException("list length exceeds limit");
        using PooledBufferWriter body = new();
        output.WriteU32LE(DcxMagic);
        for (int i = 0; i < MaxPages; i++)
        {
            output.WriteU32LE(i < images.Count ? (uint)(4 + 4 * MaxPages + body.WrittenCount) : 0);
            if (i < images.Count) WritePage(images[i], body, settings);
        }
        output.Write(body.WrittenSpan);
    }

    private static void WritePage(Image source, IBufferWriter<byte> output, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(source);
        using IndexedImage? indexed = IndexedImage.ForWriter(image);
        ImageAttributes a = source.Attributes;
        int width = image.Width, height = image.Height;
        bool bilevel = indexed is not null && CoderSupport.IdentifyGray(image) == GrayKind.Bilevel;
        int bits = bilevel || indexed is { Count: <= 16 } ? 1 : 8, planes = bilevel || indexed is { Count: > 16 } ? 1 : indexed is not null ? 4 : image.HasAlpha ? 4 : 3;
        int rowBytes = (width * bits + 7) / 8;
        if (width > 65535 || height > 65535) throw new MagickException("width or height exceeds limit");
        bool runs = !string.Equals(settings.Compression, "None", StringComparison.OrdinalIgnoreCase);
        int left = a.Page.X > 0 && a.Page.X + width <= 65536 ? a.Page.X : 0, top = a.Page.Y > 0 && a.Page.Y + height <= 65536 ? a.Page.Y : 0;
        double scale = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2.54 : 1;
        output.WriteByte(10);
        output.WriteByte(5);
        output.WriteByte(runs ? 1 : 0);
        output.WriteByte(bits);
        foreach (int v in (ReadOnlySpan<int>)[left, top, left + width - 1, top + height - 1,
            (int)Math.Clamp(scale * a.ResolutionX + 0.5, 0, 65535), (int)Math.Clamp(scale * a.ResolutionY + 0.5, 0, 65535)]) output.WriteU16LE(v);
        Span<byte> map = stackalloc byte[768];
        map.Clear();
        for (int i = 0; i < (indexed?.Count ?? 0); i++)
            (map[3 * i], map[3 * i + 1], map[3 * i + 2]) = ((byte)indexed!.Colors[i], (byte)(indexed.Colors[i] >> 8), (byte)(indexed.Colors[i] >> 16));
        output.Write(map[..48]);
        output.WriteByte(0);
        output.WriteByte(planes);
        output.WriteU16LE(rowBytes);
        output.WriteU16LE(1);
        output.Write(stackalloc byte[58]);
        byte[] row = Zlib.Pool.Rent(width * 4), plane = Zlib.Pool.Rent(rowBytes);
        SampleLayout layout = planes == 4 ? SampleLayout.Rgba : SampleLayout.Rgb;
        for (int y = 0; y < height; y++)
        {
            if (indexed is null) SampleConversion.PackRow(image, y, row, layout, SampleFormat.UInt8);
            for (int p = 0; p < planes; p++)
            {
                Span<byte> t = plane.AsSpan(0, rowBytes);
                if (indexed is null) Planes.Extract(row, t, p, planes, 1);
                else if (bits == 8) indexed.PackRow(y, width, 8, t);
                else
                {
                    ReadOnlySpan<byte> s = indexed.Indices.AsSpan(y * width, width);
                    t.Clear();
                    for (int x = 0; x < width; x++)
                    {
                        int bit = bilevel ? (indexed.Colors[s[x]] & 255) < 128 ? 1 : 0 : s[x] >> p & 1;
                        t[x >> 3] |= (byte)(bit << 7 - (x & 7));
                    }
                }
                if (runs) WriteRuns(output, t);
                else output.Write(t);
            }
        }
        Zlib.Pool.Return(row);
        Zlib.Pool.Return(plane);
        if (indexed is null) return;
        output.WriteByte(12);
        output.Write(map);
    }

    private static void WriteRuns(IBufferWriter<byte> output, ReadOnlySpan<byte> s)
    {
        Span<byte> t = output.GetSpan(2 * s.Length);
        int o = 0;
        for (int i = 0; i < s.Length;)
        {
            byte v = s[i];
            int n = 1;
            while (n < 63 && i + n < s.Length && s[i + n] == v) n++;
            if (n > 1 || v >= 0xc0) t[o++] = (byte)(0xc0 | n);
            t[o++] = v;
            i += n;
        }
        output.Advance(o);
    }
}

/// <summary>Silicon Graphics images (coders/sgi.c).</summary>
internal sealed class SgiCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["SGI"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 2 && h[0] == 1 && h[1] == 0xda;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        List<Image> images = [];
        try
        {
            int magic = r.U16BE();
            do
            {
                if (magic != 0x1da) throw CoderSupport.Corrupt("improper image header");
                images.Add(ReadFrame(data, ref r));
                images[^1].Attributes.Scene = images.Count - 1;
                if (r.Remaining < 2) break;
                magic = r.U16BE();
            }
            while (magic == 0x1da);
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadFrame(ReadOnlyMemory<byte> data, ref ByteReader r)
    {
        int storage = r.Byte(), bytes = r.Byte(), dimension = r.U16BE(), width = r.U16BE(), height = r.U16BE(), planes = r.U16BE();
        r.Skip(12);
        ReadOnlySpan<byte> name = r.Take(80);
        if (storage > 1 || bytes is not (1 or 2) || dimension is 0 or > 3 || planes is 0 or > 4 || r.U32BE() != 0) throw CoderSupport.Corrupt("improper image header");
        r.Skip(404);
        int row = width * bytes, count = height * planes;
        if (storage == 0 && (long)row * count > r.Remaining || (long)width * height / 255 > data.Length) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, planes == 4, data.Length, 512);
        int start = r.Position;
        int[]? offsets = null, lengths = null;
        try
        {
            image.Attributes.Depth = 8 * bytes;
            image.Attributes.Compression = storage == 0 ? "None" : "RLE";
            int zero = name.IndexOf((byte)0);
            if (zero != 0) image.Attributes.Properties["label"] = CoderSupport.Latin1(zero < 0 ? name[..79] : name[..zero]);
            if (storage == 1)
            {
                if (count * 8L > r.Remaining) throw CoderSupport.Truncated();
                offsets = new int[count];
                lengths = new int[count];
                for (int i = 0; i < count; i++) offsets[i] = (int)Math.Min(r.U32BE(), int.MaxValue);
                for (int i = 0; i < count; i++) lengths[i] = (int)Math.Min(r.U32BE(), int.MaxValue);
                for (int i = 0; i < count; i++)
                    if ((long)offsets[i] + lengths[i] > data.Length || lengths[i] > 4 * width + 10) throw CoderSupport.Corrupt("improper image header");
            }
            // One and two planes are gray; the original ignores the second.
            int used = planes < 3 ? 1 : planes;
            RowParallel.ForRange(height, image.Stride * 2L, (from, to) =>
            {
                byte[] expanded = Zlib.Pool.Rent(row);
                float[] quanta = ArrayPool<float>.Shared.Rent(width);
                try
                {
                    Span<float> plane = quanta.AsSpan(0, width);
                    for (int y = from; y < to; y++)
                    {
                        Span<float> t = image.MutableRow(height - 1 - y);
                        for (int p = 0; p < used; p++)
                        {
                            int i = y + p * height;
                            ReadOnlySpan<byte> s = storage == 0 ? data.Span.Slice(start + i * row, row) : expanded.AsSpan(0, row);
                            if (storage == 1) Expand(data.Span.Slice(offsets![i], lengths![i]), expanded.AsSpan(0, row), bytes);
                            if (bytes == 1) SampleConversion.FromBytes(s, plane);
                            else SampleConversion.FromUInt16(s, plane, bigEndian: true);
                            Planes.Insert(plane, t, p, image.Channels);
                            if (used > 1) continue;
                            Planes.Insert(plane, t, 1, image.Channels);
                            Planes.Insert(plane, t, 2, image.Channels);
                        }
                    }
                }
                finally { Zlib.Pool.Return(expanded); ArrayPool<float>.Shared.Return(quanta); }
            });
            if (storage == 0) r.Skip(row * count);
            if (planes == 1)
            {
                // One plane is read as indices into a gray ramp.
                PixelColor[] ramp = new PixelColor[bytes == 1 ? 256 : 65536];
                double scale = bytes == 1 ? 257.0 : 1.0;
                for (int i = 0; i < ramp.Length; i++) ramp[i] = new(i * scale, i * scale, i * scale);
                (image.Attributes.StorageClass, image.Attributes.Colormap) = (StorageClass.Pseudo, ramp);
            }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>SGIDecode(). A zero count ends the row early; the rest is black.</summary>
    private static void Expand(ReadOnlySpan<byte> s, Span<byte> t, int bytes)
    {
        while (!t.IsEmpty)
        {
            if (s.Length < bytes) throw CoderSupport.Truncated();
            int op = s[bytes - 1], n = (op & 0x7f) * bytes;
            s = s[bytes..];
            if (n == 0) { t.Clear(); return; }
            int need = (op & 0x80) != 0 ? n : bytes;
            if (n > t.Length || need > s.Length) throw CoderSupport.Corrupt("damaged run length data");
            if ((op & 0x80) != 0) s[..n].CopyTo(t);
            else PixelRuns.Fill(t[..n], s[..bytes]);
            s = s[need..];
            t = t[n..];
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            if (source.Width > 65535 || source.Height > 65535) throw new MagickException("width or height exceeds limit");
            using Image image = CoderSupport.ToRgbCompatible(source);
            int width = image.Width, height = image.Height, bytes = source.Attributes.Depth > 8 ? 2 : 1;
            bool runs = bytes == 1 && !string.Equals(settings.Compression ?? image.Attributes.Compression, "None", StringComparison.OrdinalIgnoreCase);
            bool gray = !image.HasAlpha && settings.ImageType != ImageType.TrueColor && CoderSupport.IdentifyGray(image) != GrayKind.Color;
            int planes = image.HasAlpha ? 4 : gray ? 1 : 3, row = width * bytes;
            output.WriteU16BE(0x1da);
            output.WriteByte(runs ? 1 : 0);
            output.WriteByte(bytes);
            output.WriteU16BE(gray ? 2 : 3);
            output.WriteU16BE(width);
            output.WriteU16BE(height);
            output.WriteU16BE(planes);
            output.WriteU32BE(0);
            output.WriteU32BE(bytes == 1 ? 255u : 65535u);
            output.WriteU32BE(0);
            Span<byte> rest = output.GetSpan(488)[..488];
            rest.Clear();
            if (source.Attributes.Properties.TryGetValue("label", out string? label))
                for (int i = 0; i < Math.Min(79, label.Length); i++) rest[i] = (byte)label[i];
            output.Advance(488);
            int size = CoderSupport.Size((long)row * planes * height);
            byte[] pixels = Zlib.Pool.Rent(size);
            RowParallel.ForRange(height, image.Stride * 2L, (from, to) =>
            {
                float[] quanta = ArrayPool<float>.Shared.Rent(width);
                Span<float> plane = quanta.AsSpan(0, width);
                for (int y = from; y < to; y++)
                    for (int p = 0; p < planes; p++)
                    {
                        Planes.Extract(image.Row(height - 1 - y), plane, p == 3 ? image.AlphaIndex : image.IsGray ? 0 : p, image.Channels);
                        Span<byte> t = pixels.AsSpan((y + p * height) * row, row);
                        if (bytes == 1) SampleConversion.ToBytes(plane, t);
                        else SampleConversion.ToUInt16(plane, t, bigEndian: true);
                    }
                ArrayPool<float>.Shared.Return(quanta);
            });
            if (!runs) output.Write(pixels.AsSpan(0, size));
            else
            {
                using PooledBufferWriter body = new(size / 2);
                int count = height * planes, start = 512 + 8 * count;
                uint[] offsets = new uint[count], lengths = new uint[count];
                for (int y = 0; y < height; y++)
                    for (int p = 0; p < planes; p++)
                    {
                        int i = y + p * height, before = body.WrittenCount;
                        offsets[i] = (uint)(start + before);
                        Compress(pixels.AsSpan(i * row, row), body);
                        lengths[i] = (uint)(body.WrittenCount - before);
                    }
                foreach (uint v in offsets) output.WriteU32BE(v);
                foreach (uint v in lengths) output.WriteU32BE(v);
                output.Write(body.WrittenSpan);
            }
            Zlib.Pool.Return(pixels);
        }
    }

    /// <summary>SGIEncode(): literals until three equal samples follow each other, then a run.</summary>
    private static void Compress(ReadOnlySpan<byte> s, IBufferWriter<byte> output)
    {
        Span<byte> t = output.GetSpan(2 * s.Length + 10);
        int i = 0, o = 0;
        while (i < s.Length)
        {
            int p = i + 2;
            while (p < s.Length && (s[p - 2] != s[p - 1] || s[p - 1] != s[p])) p++;
            p -= 2;
            while (i < p)
            {
                int n = Math.Min(126, p - i);
                t[o++] = (byte)(0x80 | n);
                s.Slice(i, n).CopyTo(t[o..]);
                o += n;
                i += n;
            }
            int run = s[i..].IndexOfAnyExcept(s[i]);
            if (run < 0) run = s.Length - i;
            byte value = s[i];
            i += run;
            for (; run > 0; run -= Math.Min(126, run))
            {
                t[o++] = (byte)Math.Min(126, run);
                t[o++] = value;
            }
        }
        t[o++] = 0;
        output.Advance(o);
    }
}

/// <summary>Truevision Targa (coders/tga.c).</summary>
internal sealed class TgaCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["TGA", "ICB", "VDA", "VST"];
    public bool CanWrite => true;
    /// <summary>There is no signature: only the file name tells.</summary>
    public bool Matches(ReadOnlySpan<byte> header) => false;

    private const int ColorMapped = 1, TrueColor = 2, Monochrome = 3;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int idLength = r.Byte(), mapType = r.Byte(), type = r.Byte(), mapIndex = r.U16LE(), mapLength = r.U16LE(), mapSize = r.Byte();
        int x = r.U16LE(), y = r.U16LE(), width = r.U16LE(), height = r.U16LE(), bits = r.Byte(), flags = r.Byte();
        bool runs = type >= 9;
        if (runs) type -= 8;
        if (type is < 1 or > 3 || bits is < 1 or (>= 17 and not 24 and not 32) || width == 0 || height == 0 || type == ColorMapped && mapLength == 0)
            throw CoderSupport.Corrupt("improper image header");
        bool alpha = type != Monochrome && ((flags & 15) > 0 || bits == 32 || mapSize == 32);
        ImageAttributes a = new() { Page = new(x, y, 0, 0), HasOwnOffset = true, Orientation = Orientation.TopLeft, Compression = type >= 9 ? "RLE" : "None" };
        int depthSource = type == ColorMapped ? mapSize : bits;
        a.Depth = depthSource <= 8 ? 8 : depthSource <= 16 ? 5 : 8;
        if (idLength > 0)
        {
            ReadOnlySpan<byte> id = r.Take(idLength);
            int zero = id.IndexOf((byte)0);
            a.Properties["comment"] = CoderSupport.Latin1(zero < 0 ? id : id[..zero]);
        }
        bool flipX = (flags & 0x10) != 0, flipY = (flags & 0x20) == 0;
        if (settings.Option("tga:preserve-orientation") is "true" or "on" or "yes" or "1")
        {
            a.Orientation = (flipX, flipY) switch { (false, true) => Orientation.BottomLeft, (false, false) => Orientation.TopLeft, (true, true) => Orientation.BottomRight, _ => Orientation.TopRight };
            flipX = flipY = false;
        }
        PaletteReader? palette = null;
        PixelColor[]? map = null;
        if (type == ColorMapped)
        {
            if (bits > 8 || runs && bits == 1) throw new MagickException("unsupported TGA colormap layout");
            map = ReadMap(ref r, mapIndex, mapLength, mapSize);
            palette = new(map.AsSpan(0, Math.Min(map.Length, 256)));
        }
        else if (mapType != 0) r.Skip(mapLength * ((mapSize + 7) / 8));
        if (runs && bits == 1) throw new MagickException("unsupported TGA run length layout");
        int bytes = bits switch { 24 => 3, 32 => 4, 15 or 16 => 2, _ => 1 }, row = bits == 1 ? (width + 7) / 8 : width * bytes;
        long total = (long)row * height;
        if (runs ? total / bytes / 128 > r.Remaining : total > r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, type == Monochrome ? Colorspace.Gray : Colorspace.sRGB, alpha, r.Remaining, 128);
        byte[]? expanded = null;
        try
        {
            image.Attributes = a;
            if (type == Monochrome)
            {
                a.Describe(Colorspace.Gray);
                a.Type = ImageType.Grayscale;
            }
            if (map is not null) (a.StorageClass, a.Colormap) = (StorageClass.Pseudo, map);
            ReadOnlyMemory<byte> pixels = data[r.Position..];
            if (runs)
            {
                expanded = Zlib.Pool.Rent(CoderSupport.Size(total));
                Expand(pixels.Span, expanded.AsSpan(0, (int)total), bytes);
                pixels = expanded.AsMemory(0, (int)total);
            }
            // Mirrored bits are turned round as pixels.
            if (!(bits == 1 && flipX)) palette?.KeepIndices(image);
            int step = flags >> 6 == 2 ? 2 : 1, even = (height + step - 1) / step;
            RowParallel.ForRange(height, image.Stride, (from, to) =>
            {
                byte[]? mirrored = flipX ? Zlib.Pool.Rent(width * bytes) : null;
                for (int i = from; i < to; i++)
                {
                    ReadOnlySpan<byte> s = pixels.Span.Slice(i * row, row);
                    int line = step == 1 ? i : i < even ? 2 * i : 2 * (i - even) + 1;
                    if (flipY) line = height - 1 - line;
                    if (mirrored is not null && bits != 1)
                    {
                        for (int k = 0; k < width; k++) s.Slice(k * bytes, bytes).CopyTo(mirrored.AsSpan((width - 1 - k) * bytes));
                        s = mirrored;
                    }
                    ReadRow(s, image, line, bits, bytes, palette);
                    if (bits == 1 && flipX) Mirror(image.MutableRow(line), image.Channels);
                }
                if (mirrored is not null) Zlib.Pool.Return(mirrored);
            });
            palette?.AttachIndices(image);
            if (ReadFooter(data.Span, a) is int attribute and not 3 && image.HasAlpha) image.RemoveAlphaChannel();
            return [image];
        }
        catch { image.Dispose(); throw; }
        finally { if (expanded is not null) Zlib.Pool.Return(expanded); }
    }

    private static void Mirror(Span<float> row, int channels)
    {
        row.Reverse();
        for (; !row.IsEmpty; row = row[channels..]) row[..channels].Reverse();
    }

    private static PixelColor Color555(int v, byte alpha = 255)
        => new(SampleConversion.FromLevel((uint)v >> 10 & 31, 31), SampleConversion.FromLevel((uint)v >> 5 & 31, 31), SampleConversion.FromLevel((uint)v & 31, 31), alpha * 257.0);

    private static PixelColor[] ReadMap(ref ByteReader r, int first, int length, int size)
    {
        PixelColor[] map = new PixelColor[first + length];
        map.AsSpan(0, first).Fill(PixelColor.FromBytes(0, 0, 0));
        for (int i = first; i < map.Length; i++)
        {
            int b = r.Byte();
            map[i] = size switch
            {
                15 or 16 => Color555(b | r.Byte() << 8),
                24 or 32 => (r.Byte(), r.Byte()) is var (g, red) ? PixelColor.FromBytes(red, g, (byte)b, size == 32 ? r.Byte() : (byte)255) : default,
                _ => PixelColor.FromBytes((byte)b, (byte)b, (byte)b),
            };
        }
        return map;
    }

    private static void ReadRow(ReadOnlySpan<byte> s, Image image, int y, int bits, int bytes, PaletteReader? palette)
    {
        if (palette is not null) { palette.Expand(s, bits == 1 ? 1 : 8, image, y); return; }
        if (bytes >= 3) { SampleConversion.UnpackRow(s, bytes == 3 ? SampleLayout.Bgr : SampleLayout.Bgra, SampleFormat.UInt8, image, y); return; }
        if (bytes == 1 && bits != 1) { SampleConversion.UnpackRow(s, SampleLayout.Gray, SampleFormat.UInt8, image, y); return; }
        Span<float> t = image.MutableRow(y);
        int channels = image.Channels, colors = image.ColorChannels;
        for (int x = 0; x < image.Width; x++, t = t[channels..])
        {
            if (bits == 1)
            {
                t[..colors].Fill((s[x >> 3] & 0x80 >> (x & 7)) != 0 ? Quantum.Range : 0);
                if (channels > colors) t[colors] = Quantum.Opaque;
                continue;
            }
            uint v = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
            t[0] = SampleConversion.FromLevel(v >> 10 & 31, 31);
            if (colors == 3)
            {
                t[1] = SampleConversion.FromLevel(v >> 5 & 31, 31);
                t[2] = SampleConversion.FromLevel(v & 31, 31);
            }
            if (channels > colors) t[colors] = (v & 0x8000) == 0 ? 0 : Quantum.Opaque;
        }
    }

    private static void Expand(ReadOnlySpan<byte> s, Span<byte> t, int bytes)
    {
        while (!t.IsEmpty)
        {
            if (s.IsEmpty) throw CoderSupport.Truncated();
            int n = Math.Min(((s[0] & 127) + 1) * bytes, t.Length);
            bool run = s[0] >= 128;
            s = s[1..];
            int need = run ? bytes : n;
            if (need > s.Length) throw CoderSupport.Truncated();
            if (!run) s[..n].CopyTo(t);
            else PixelRuns.Fill(t[..n], s[..bytes]);
            s = s[need..];
            t = t[n..];
        }
    }

    /// <summary>TGA 2.0 extension area. Returns the attribute type, which says whether alpha is meaningful.</summary>
    private static int? ReadFooter(ReadOnlySpan<byte> s, ImageAttributes a)
    {
        if (s.Length < 26 || !s[^18..].StartsWith("TRUEVISION-XFILE."u8)) return null;
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(s[^26..]);
        if (offset <= 3 || offset + 495L > s.Length || BinaryPrimitives.ReadUInt16LittleEndian(s[(int)offset..]) != 495) return null;
        ReadOnlySpan<byte> e = s[(int)offset..];
        a.Properties["tga:author"] = Text(e.Slice(2, 41));
        a.Properties["tga:comment"] = Text(e.Slice(43, 324));
        a.Properties["tga:software"] = Text(e.Slice(426, 41));
        return e[494];

        static string Text(ReadOnlySpan<byte> t) => CoderSupport.Latin1(t.IndexOf((byte)0) is >= 0 and int n ? t[..n] : t);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        ImageAttributes a = images[0].Attributes;
        int width = image.Width, height = image.Height;
        if (width > 65535 || height > 65535) throw new MagickException("width or height exceeds limit");
        bool runs = string.Equals(settings.Compression ?? a.Compression, "RLE", StringComparison.OrdinalIgnoreCase), five = settings.Depth == 5;
        bool gray = settings.ImageType is not (ImageType.TrueColor or ImageType.TrueColorAlpha or ImageType.Palette) && !image.HasAlpha
            && CoderSupport.IdentifyGray(image) != GrayKind.Color;
        using IndexedImage? indexed = gray ? null : IndexedImage.ForWriter(image);
        int bits = gray || indexed is not null ? 8 : five ? 16 : image.HasAlpha ? 32 : 24;
        int flags = bits == 16 && image.HasAlpha ? 1 : bits == 32 ? 8 : 0;
        flags |= a.Orientation switch { Orientation.BottomRight => 0x10, Orientation.Undefined or Orientation.TopLeft => 0x20, Orientation.TopRight => 0x30, _ => 0 };
        string comment = a.Properties.GetValueOrDefault("comment") ?? "";
        if (comment.Length > 255) comment = comment[..255];
        output.WriteByte(comment.Length);
        output.WriteByte(indexed is null ? 0 : 1);
        output.WriteByte((gray ? Monochrome : indexed is null ? TrueColor : ColorMapped) + (runs ? 8 : 0));
        output.WriteU16LE(0);
        output.WriteU16LE(indexed?.Count ?? 0);
        output.WriteByte(indexed is null ? 0 : five ? 16 : image.HasAlpha ? 32 : 24);
        output.WriteU16LE(a.Page.X is > 0 and <= 65535 ? a.Page.X : 0);
        output.WriteU16LE(a.Page.Y is > 0 and <= 65535 ? a.Page.Y : 0);
        output.WriteU16LE(width);
        output.WriteU16LE(height);
        output.WriteByte(bits);
        output.WriteByte(flags);
        output.Write(comment);
        if (indexed is not null)
        {
            if (!five) WindowsBitmap.WriteColormap(output, indexed, indexed.Count, image.HasAlpha ? 4 : 3, image.HasAlpha);
            else for (int i = 0; i < indexed.Count; i++)
            {
                PixelColor map = image.Attributes.Colormap![i];
                output.WriteU16LE(Pack555((float)map.Red, (float)map.Green, (float)map.Blue, image.HasAlpha && map.Alpha > Quantum.Range / 2));
            }
        }
        SampleLayout layout = gray ? SampleLayout.Gray : bits == 32 ? SampleLayout.Bgra : SampleLayout.Bgr;
        int bytes = bits / 8, row = width * bytes;
        if (!runs && bits != 16 && indexed is null) CoderSupport.PackRows(image, output, row, layout, SampleFormat.UInt8);
        else
        {
            byte[] packed = Zlib.Pool.Rent(row);
            for (int y = 0; y < height; y++)
            {
                if (indexed is not null) indexed.PackRow(y, width, 8, packed.AsSpan(0, row));
                else if (bits != 16) SampleConversion.PackRow(image, y, packed, layout, SampleFormat.UInt8);
                else
                {
                    ReadOnlySpan<float> s = image.Row(y);
                    int n = image.Channels, second = image.ColorChannels == 3 ? 1 : 0;
                    for (int x = 0; x < width; x++, s = s[n..])
                        BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(2 * x), (ushort)Pack555(s[0], s[second], s[2 * second], image.HasAlpha && s[n - 1] > Quantum.Range / 2));
                }
                if (runs) WriteRuns(output, packed.AsSpan(0, row), indexed is not null ? default : image.Row(y), bytes, image.Channels);
                else output.Write(packed.AsSpan(0, row));
            }
            Zlib.Pool.Return(packed);
        }
        if (settings.Option("tga:write-footer") is "true" or "on" or "yes" or "1")
        {
            output.WriteU32LE(0);
            output.WriteU32LE(0);
            output.Write("TRUEVISION-XFILE.\0"u8);
        }
    }

    private static int Pack555(float r, float g, float b, bool opaque)
        => (opaque ? 0x8000 : 0) | SampleConversion.ToLevel(r, 31) << 10 | SampleConversion.ToLevel(g, 31) << 5 | SampleConversion.ToLevel(b, 31);

    /// <summary>
    /// The packets WriteTGAImage() makes: runs of three and more, everything else literal. It compares unrounded pixels,
    /// so <paramref name="pixels"/> decides unless the row is indexed.
    /// </summary>
    private static void WriteRuns(IBufferWriter<byte> output, ReadOnlySpan<byte> s, ReadOnlySpan<float> pixels, int bytes, int channels)
    {
        int width = s.Length / bytes, x = 0, count = 0, o = 0;
        Span<byte> t = output.GetSpan(s.Length + width + 1);
        while (x < width)
        {
            int n = 1;
            int limit = Math.Min(Math.Min(128, 128 - count), width - x);
            if (pixels.IsEmpty) while (n < limit && s[x + n] == s[x + n - 1]) n++;
            else n = PixelRuns.Length(pixels.Slice(x * channels, Math.Max(limit, 1) * channels), channels);
            if (n < 3) count += n;
            if (n >= 3 || count == 128 || x + n == width)
            {
                if (count > 0)
                {
                    t[o++] = (byte)(count - 1);
                    int from = (n < 3 ? x + n : x) - count;
                    s.Slice(from * bytes, count * bytes).CopyTo(t[o..]);
                    o += count * bytes;
                    count = 0;
                }
            }
            if (n >= 3)
            {
                t[o++] = (byte)(0x80 | n - 1);
                s.Slice(x * bytes, bytes).CopyTo(t[o..]);
                o += bytes;
            }
            x += n;
        }
        output.Advance(o);
    }
}

/// <summary>Headerless pixels of 16 bits, five, six and five for red, green and blue (coders/rgb.c). They can only be read.</summary>
internal sealed class Rgb565Coder : IImageCoder
{
    private readonly RawCoder _raw = new();
    public IReadOnlyList<string> Formats { get; } = ["RGB565"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;
    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => _raw.Read(data, "RGB565", settings);
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format `{format}'");
}

/// <summary>
/// Headerless samples (coders/gray.c, rgb.c, bgr.c, cmyk.c, ycbcr.c). Size and depth come from the settings; 16-bit samples are
/// little-endian unless -endian says otherwise.
/// </summary>
internal sealed class RawCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["RGB", "RGBA", "RGBO", "BGR", "BGRA", "BGRO", "GRAY", "GRAYA", "CMYK", "CMYKA", "YCBCR", "YCBCRA"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    private static SampleLayout LayoutOf(string format) => format switch
    {
        "RGB" or "YCBCR" => SampleLayout.Rgb, "RGBA" or "RGBO" or "YCBCRA" => SampleLayout.Rgba, "BGR" => SampleLayout.Bgr, "BGRA" or "BGRO" => SampleLayout.Bgra,
        "GRAY" or "RGB565" => SampleLayout.Gray, "GRAYA" => SampleLayout.GrayAlpha, "CMYK" => SampleLayout.Cmyk, _ => SampleLayout.Cmyka,
    };

    private static bool BigEndian(MagickSettings settings) => string.Equals(settings.Option("endian"), "MSB", StringComparison.OrdinalIgnoreCase);

    private static bool Floating(MagickSettings settings) => string.Equals(settings.Option("quantum:format"), "floating-point", StringComparison.OrdinalIgnoreCase);

    /// <summary>Bits per stored sample, or an error for the depths that need bit packing across samples.</summary>
    private static int CheckDepth(int depth, SampleLayout layout, bool floating)
    {
        if (floating) return depth <= 16 ? 16 : depth <= 32 ? 32 : throw new MagickException("64-bit raw samples are not supported");
        return depth is 8 or 16 or 32 || layout == SampleLayout.Gray && depth is 1 or 2 or 4 ? depth
            : throw new MagickException($"raw samples of {depth} bits are not supported");
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        int width = size.Width, height = size.Height;
        if (width <= 0 || height <= 0) throw new MagickException("must specify image size");
        if (size.X > 0) data = data[Math.Min(size.X, data.Length)..];
        SampleLayout layout = LayoutOf(format);
        bool packed = format == "RGB565", floating = !packed && Floating(settings), big = BigEndian(settings);
        int depth = packed ? 16 : CheckDepth(settings.Depth ?? 16, layout, floating), channels = SampleConversion.ChannelCount(layout);
        long row = ((long)width * channels * depth + 7) / 8, frame = row * height;
        if (frame > data.Length) throw Short();
        Interlace interlace = settings.Interlace ?? Interlace.None;
        List<Image> images = [];
        try
        {
            for (; data.Length >= frame && frame > 0; data = data[(int)frame..])
            {
                Image image = CoderSupport.NewImage(width, height, packed ? Colorspace.sRGB : layout is SampleLayout.Gray or SampleLayout.GrayAlpha ? Colorspace.Gray
                    : layout is SampleLayout.Cmyk or SampleLayout.Cmyka ? Colorspace.CMYK : format[0] == 'Y' ? Colorspace.YCbCr : Colorspace.sRGB,
                    layout is SampleLayout.GrayAlpha or SampleLayout.Rgba or SampleLayout.Bgra or SampleLayout.Cmyka, data.Length, 8);
                images.Add(image);
                image.Attributes.Depth = depth;
                image.Attributes.Scene = images.Count - 1;
                ReadOnlyMemory<byte> pixels = data;
                byte[]? interleaved = interlace is Interlace.Line or Interlace.Plane && depth >= 8 && channels > 1
                    ? Interleave(data.Span, width, height, layout, depth / 8, interlace == Interlace.Line) : null;
                if (interleaved is not null) pixels = interleaved;
                RowParallel.ForRange(height, image.Stride, (from, to) =>
                {
                    float[]? wide = depth == 32 || floating ? ArrayPool<float>.Shared.Rent(width * channels) : null;
                    for (int y = from; y < to; y++)
                    {
                        ReadOnlySpan<byte> s = pixels.Span.Slice((int)(y * row), (int)row);
                        Span<float> t = image.MutableRow(y);
                        if (packed) Unpack565(s, t, big);
                        else if (wide is not null)
                        {
                            Span<float> f = wide.AsSpan(0, width * channels);
                            if (!floating) SampleConversion.FromUInt32(s, f, big);
                            else if (depth == 16) SampleConversion.FromHalf(s, f, big);
                            else SampleConversion.FromSingle(s, f, big);
                            if (layout is SampleLayout.Bgr or SampleLayout.Bgra)
                                for (int i = 0; i < f.Length; i += channels) (f[i], f[i + 2]) = (f[i + 2], f[i]);
                            f.CopyTo(t);
                        }
                        else if (depth >= 8) SampleConversion.UnpackRow(s, layout, depth == 8 ? SampleFormat.UInt8 : big ? SampleFormat.UInt16BigEndian : SampleFormat.UInt16LittleEndian, image, y);
                        else
                        {
                            int max = (1 << depth) - 1;
                            for (int x = 0; x < width; x++)
                                t[x] = (s[x * depth >> 3] >> 8 - depth - (x * depth & 7) & max) * (Quantum.Range / max);
                        }
                        if (format[^1] == 'O') InvertAlpha(t);
                    }
                    if (wide is not null) ArrayPool<float>.Shared.Return(wide);
                });
                if (interleaved is not null) Zlib.Pool.Return(interleaved);
                if (images.Count >= 100_000) break;
            }
            // Less than a row is ignored; more is a broken frame.
            if (data.Length >= row) throw Short();
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }

        // With the reason that the system gave for some earlier failure, as the original has it.
        MagickException Short() => new($"unexpected end-of-file '{settings.Session.FileName}': Invalid argument");
    }

    /// <summary>ReadRGB565Image(): five, six and five bits for red, green and blue.</summary>
    private static void Unpack565(ReadOnlySpan<byte> s, Span<float> t, bool big)
    {
        for (; s.Length >= 2 && t.Length >= 3; s = s[2..], t = t[3..])
        {
            int v = big ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s);
            int r = v >> 11, g = v >> 5 & 63, b = v & 31;
            (t[0], t[1], t[2]) = (r << 11 | r << 6 | r << 1 | r >> 4, g << 10 | g << 4 | g >> 2, b << 11 | b << 6 | b << 1 | b >> 4);
        }
    }

    private static void InvertAlpha(Span<float> row)
    {
        for (int i = 3; i < row.Length; i += 4) row[i] = Quantum.Range - row[i];
    }

    /// <summary>
    /// Position in the interleaved pixel of the n-th stored plane. BGR files are B, G, R line by line but, in the
    /// original as well, R, G, B when whole planes follow each other.
    /// </summary>
    private static int PlaneChannel(SampleLayout layout, int plane, bool lines)
        => !lines && plane < 3 && (layout is SampleLayout.Bgr or SampleLayout.Bgra) ? 2 - plane : plane;

    private static byte[] Interleave(ReadOnlySpan<byte> s, int width, int height, SampleLayout layout, int bytes, bool lines)
    {
        int n = SampleConversion.ChannelCount(layout), row = width * bytes;
        byte[] t = Zlib.Pool.Rent(CoderSupport.Size((long)row * n * height));
        for (int y = 0; y < height; y++)
            for (int p = 0; p < n; p++)
                Planes.Insert(s.Slice(row * (lines ? y * n + p : p * height + y), row), t.AsSpan(y * row * n, row * n), PlaneChannel(layout, p, lines), n, bytes);
        return t;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        SampleLayout layout = LayoutOf(format);
        bool floating = Floating(settings), big = BigEndian(settings), cmyk = layout is SampleLayout.Cmyk or SampleLayout.Cmyka, ycc = format[0] == 'Y';
        int channels = SampleConversion.ChannelCount(layout);
        Interlace interlace = settings.Interlace ?? Interlace.None;
        foreach (Image source in images)
        {
            using Image image = cmyk || ycc ? source.Clone() : CoderSupport.ToRgbCompatible(source);
            if (cmyk && image.Colorspace != Colorspace.CMYK) ColorspaceTransform.Convert(image, Colorspace.CMYK);
            if (ycc && image.Colorspace != Colorspace.YCbCr) ColorspaceTransform.Convert(image, Colorspace.YCbCr);
            int depth = CheckDepth(source.Attributes.Depth, layout, floating), width = image.Width, height = image.Height;
            int row = CoderSupport.Size(((long)width * channels * depth + 7) / 8), total = CoderSupport.Size((long)row * height);
            Memory<byte> target = output.GetMemory(total)[..total];
            bool planar = interlace is Interlace.Line or Interlace.Plane && depth >= 8 && channels > 1;
            byte[]? scratch = planar ? Zlib.Pool.Rent(total) : null;
            Memory<byte> packed = scratch is null ? target : scratch.AsMemory(0, total);
            RowParallel.ForRange(height, image.Stride, (from, to) =>
            {
                float[] f = ArrayPool<float>.Shared.Rent(width * channels);
                for (int y = from; y < to; y++)
                {
                    Span<byte> t = packed.Span.Slice(y * row, row);
                    Span<float> wide = f.AsSpan(0, width * channels);
                    if (depth is 8 or 16 && !floating && format[^1] != 'O')
                    {
                        SampleConversion.PackRow(image, y, t, layout, depth == 8 ? SampleFormat.UInt8 : big ? SampleFormat.UInt16BigEndian : SampleFormat.UInt16LittleEndian);
                        continue;
                    }
                    SampleConversion.SelectChannels(image, y, wide, layout);
                    if (format[^1] == 'O') InvertAlpha(wide);
                    if (floating) { if (depth == 16) SampleConversion.ToHalf(wide, t, big); else SampleConversion.ToSingle(wide, t, big); }
                    else if (depth == 32) SampleConversion.ToUInt32(wide, t, big);
                    else if (depth == 16) SampleConversion.ToUInt16(wide, t, big);
                    else if (depth == 8) SampleConversion.ToBytes(wide, t);
                    else PackBits(wide, t, depth);
                }
                ArrayPool<float>.Shared.Return(f);
            });
            if (scratch is not null)
            {
                int bytes = depth / 8, plane = width * bytes;
                for (int y = 0; y < height; y++)
                    for (int p = 0; p < channels; p++)
                        Planes.Extract(packed.Span.Slice(y * row, row), target.Span.Slice(plane * (interlace == Interlace.Line ? y * channels + p : p * height + y), plane),
                            PlaneChannel(layout, p, interlace == Interlace.Line), channels, bytes);
                Zlib.Pool.Return(scratch);
            }
            output.Advance(total);
        }
    }

    private static void PackBits(ReadOnlySpan<float> s, Span<byte> t, int depth)
    {
        t.Clear();
        int max = (1 << depth) - 1;
        for (int x = 0; x < s.Length; x++)
        {
            int v = depth == 1 ? s[x] >= Quantum.Range / 2 ? 1 : 0 : SampleConversion.ToLevel(s[x], max);
            t[x * depth >> 3] |= (byte)(v << 8 - depth - (x * depth & 7));
        }
    }
}
