using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterIcon(List<IImageCoder> coders) => coders.Add(new IconCoder());
}

/// <summary>Windows icons and cursors (coders/icon.c): bitmaps with a transparency mask, or embedded PNG files.</summary>
internal sealed class IconCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["ICO", "ICON", "CUR"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 22 && h[0] == 0 && h[1] == 0 && h[2] is 1 or 2 && h[3] == 0 && h[4] + h[5] > 0 && h[9] == 0;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int reserved = r.U16LE(), type = r.U16LE(), count = r.U16LE();
        if (reserved != 0 || type is not (1 or 2) || count is 0 or > 1024) throw CoderSupport.Corrupt("improper image header");
        List<Image> images = [];
        try
        {
            for (int i = 0; i < count; i++)
            {
                r.Position = 6 + 16 * i;
                int width = r.Byte(), height = r.Byte();
                r.Skip(6);
                uint size = r.U32LE(), offset = r.U32LE();
                if (size > data.Length || offset > data.Length) throw CoderSupport.Truncated();
                r.Position = (int)offset;
                if (r.Remaining >= 16 && data.Span[(int)offset..].StartsWith(PngCoder.Signature[..4]))
                {
                    if (size < 16 || size > r.Remaining) throw CoderSupport.Truncated();
                    images.Add(new PngDecoder(data.Slice((int)offset, (int)size), settings).Decode());
                }
                else images.Add(ReadBitmap(data, settings, ref r, width, height));
                images[i].Attributes.Scene = i;
            }
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadBitmap(ReadOnlyMemory<byte> data, MagickSettings settings, ref ByteReader r, int directoryWidth, int directoryHeight)
    {
        r.Skip(4);
        int width = r.I32LE(), height = r.I32LE() / 2;
        r.Skip(2);
        int bits = r.U16LE();
        r.Skip(16);
        uint colors = r.U32LE();
        r.Skip(4);
        if (bits is not (1 or 4 or 8 or 16 or 24 or 32) || colors > data.Length) throw CoderSupport.Corrupt("improper image header");
        (width, height) = (Dimension(directoryWidth, width), Dimension(directoryHeight, height));
        int row = WindowsBitmap.RowBytes(width, bits), mask = bits == 32 ? 0 : WindowsBitmap.RowBytes(width, 1);
        int entries = bits > 16 ? (int)colors : colors is 0 or > 256 ? 1 << bits : (int)colors;
        if (entries > 256 && bits <= 16) throw new MagickException("16-bit icons are not supported");
        ReadOnlySpan<byte> map = r.Take(CoderSupport.Size(entries * 4L));
        if (((long)row + mask) * height > r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, true, r.Remaining, 8);
        try
        {
            image.Attributes = new() { Depth = bits > 16 ? 8 : bits };
            ReadOnlyMemory<byte> pixels = data[r.Position..];
            if (bits <= 16)
            {
                PaletteReader palette = PaletteReader.Attach(image, map, 4, bgr: true);
                image.Attributes.StorageClass = StorageClass.Direct;
                if (bits <= 8) WindowsBitmap.UnpackIndices(image, pixels, row, bits, palette, settings, isIcon: true);
                else throw new MagickException("16-bit icons are not supported");
            }
            else CoderSupport.UnpackRows(image, pixels, row, bits == 24 ? SampleLayout.Bgr : SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
            if (mask == 0) return image;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> m = pixels.Span.Slice(row * height + (height - 1 - y) * mask, mask);
                Span<float> t = image.MutableRow(y);
                for (int x = 0; x < width; x++) t[4 * x + 3] = (m[x >> 3] & (0x80 >> (x & 7))) != 0 ? 0 : Quantum.Opaque;
            }
            return image;
        }
        catch { image.Dispose(); throw; }

        static int Dimension(int directory, int bitmap) => bitmap != 0 ? bitmap : directory != 0 ? directory : 256;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (settings.Option("icon:auto-resize") is { } sizes)
        {
            List<Image> resized = AutoResize(images[0], sizes, settings.OutputName);
            try { WriteAll(resized, output, settings); }
            finally { foreach (Image i in resized) i.Dispose(); }
        }
        else WriteAll(images, output, settings);
    }

    /// <summary>AutoResizeImage(): the first image as squares of the given sizes, or of the usual ones.</summary>
    private static List<Image> AutoResize(Image image, string text, string? output)
    {
        List<int> sizes = [];
        for (int p = 0; p < text.Length && sizes.Count < 16;)
        {
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            int start = p, size = 0;
            while (p < text.Length && char.IsAsciiDigit(text[p])) size = Math.Min(size * 10 + (text[p++] - '0'), 1000);
            if (p == start || size is < 16 or > 512) throw new MagickException($"InvalidDimensions `{output}'");
            sizes.Add(size);
            while (p < text.Length && (char.IsWhiteSpace(text[p]) || text[p] == ',')) p++;
        }
        if (sizes.Count == 0) sizes = [256, 192, 128, 96, 64, 48, 40, 32, 24, 16];
        return [.. sizes.Select(size =>
        {
            Image one = image.Clone();
            Resize.Apply(one, size, size, image.Attributes.Filter);
            return one;
        })];
    }

    private static void WriteAll(IReadOnlyList<Image> images, IBufferWriter<byte> output, MagickSettings settings)
    {
        foreach (Image i in images) if (i.Width > 512 || i.Height > 512) throw new MagickException("width or height exceeds limit");
        int threshold = settings.Option("icon:png-compression-size") is { } s ? OptionParser.Integer(s) : 0;
        using PooledBufferWriter body = new();
        int first = 6 + 16 * images.Count;
        output.WriteU16LE(0);
        output.WriteU16LE(1);
        output.WriteU16LE(images.Count);
        foreach (Image source in images)
        {
            int start = body.WrittenCount, bits = 32, colors = 0, width = source.Width, height = source.Height;
            bool png = threshold != 0 && width >= threshold && height >= threshold
                || width > 256 && height > 256 && (settings.Compression ?? source.Attributes.Compression)?.ToUpperInvariant() is null or "ZIP" or "UNDEFINED";
            if (png)
            {
                MagickSettings s2 = new();
                s2.Options["png:exclude-chunk"] = "all";
                PngEncoder.Write(source, body, "PNG32", s2);
            }
            else WriteBitmap(source, body, settings, out bits, out colors);
            output.WriteByte(width < 256 ? width : 0);
            output.WriteByte(height < 256 ? height : 0);
            output.WriteByte(colors);
            output.WriteByte(0);
            output.WriteU16LE(1);
            output.WriteU16LE(bits);
            output.WriteU32LE((uint)(body.WrittenCount - start));
            output.WriteU32LE((uint)(first + start));
        }
        output.Write(body.WrittenSpan);
    }

    private static void WriteBitmap(Image source, IBufferWriter<byte> output, MagickSettings settings, out int bits, out int colors)
    {
        using Image image = source.Clone();
        if (image.Colorspace is not (Colorspace.sRGB or Colorspace.Gray)) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        using IndexedImage? indexed = IndexedImage.ForWriter(image);
        int width = image.Width, height = image.Height;
        bits = indexed is null ? 32 : indexed.Count <= 2 ? 1 : indexed.Count <= 16 ? 4 : 8;
        colors = indexed is null ? 0 : 1 << bits;
        int row = WindowsBitmap.RowBytes(width, bits), mask = WindowsBitmap.RowBytes(width, 1);
        (uint x, uint y) = WindowsBitmap.PixelsPerMeter(source.Attributes);
        output.WriteU32LE(40);
        output.WriteU32LE((uint)width);
        output.WriteU32LE((uint)height * 2);
        output.WriteU16LE(1);
        output.WriteU16LE(bits);
        foreach (uint v in (ReadOnlySpan<uint>)[0, (uint)(row * height), x, y, (uint)colors, (uint)colors]) output.WriteU32LE(v);
        if (indexed is null) CoderSupport.PackRows(image, output, row, SampleLayout.Bgra, SampleFormat.UInt8, bottomUp: true);
        else
        {
            WindowsBitmap.WriteColormap(output, indexed, colors, 4);
            byte[] pixels = WindowsBitmap.PackIndices(indexed, width, height, bits, out int length);
            output.Write(pixels.AsSpan(0, length));
            Zlib.Pool.Return(pixels);
        }
        int channels = image.Channels;
        for (int line = height - 1; line >= 0; line--)
        {
            Span<byte> t = output.GetSpan(mask)[..mask];
            t.Clear();
            if (image.HasAlpha)
            {
                ReadOnlySpan<float> s = image.Row(line);
                for (int i = 0; i < width; i++) if (s[i * channels + channels - 1] == 0) t[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
            output.Advance(mask);
        }
    }
}
