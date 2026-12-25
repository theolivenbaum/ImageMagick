using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// AAI Dune (coders/aai.c) and AVS X (coders/avs.c): size, then four bytes per pixel, any number of images. The original
/// intends to read the alpha of AAI files but looks for it in an image without an alpha channel, so that it never finds any.
/// </summary>
internal sealed class DuneCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["AAI", "AVS"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        bool aai = format == "AAI";
        using Frames frames = new();
        while (data.Length >= 8)
        {
            ReadOnlySpan<byte> h = data.Span;
            uint width = aai ? BinaryPrimitives.ReadUInt32LittleEndian(h) : BinaryPrimitives.ReadUInt32BigEndian(h);
            uint height = aai ? BinaryPrimitives.ReadUInt32LittleEndian(h[4..]) : BinaryPrimitives.ReadUInt32BigEndian(h[4..]);
            if (width == 0 || height == 0) break;
            data = data[8..];
            if (height > data.Length / 4 / width) throw CoderSupport.Truncated();
            int row = (int)width * 4, total = row * (int)height;
            byte[] pixels = Zlib.Pool.Rent(total);
            try
            {
                Span<byte> t = pixels.AsSpan(0, total);
                ReadOnlySpan<byte> s = data.Span[..total];
                if (aai) s.CopyTo(t);
                else for (int i = 0; i < s.Length; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(t[i..], uint.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(s[i..]), 8));
                Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, !aai, total, 1));
                image.Attributes.Depth = 8;
                FormatSupport.Unpack(image, pixels.AsMemory(0, total), aai ? SampleLayout.Bgra : SampleLayout.Rgba, row);
            }
            finally { Zlib.Pool.Return(pixels); }
            data = data[total..];
        }
        return frames.Take();
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            Image image = CoderSupport.ToRgbCompatible(source);
            if (format == "AVS")
            {
                output.WriteU32BE((uint)image.Width);
                output.WriteU32BE((uint)image.Height);
                SunCoder.AlphaFirst(image, output);
            }
            else
            {
                output.WriteU32LE((uint)image.Width);
                output.WriteU32LE((uint)image.Height);
                int row = image.Width * 4, total = CoderSupport.Size((long)row * image.Height);
                Memory<byte> target = output.GetMemory(total)[..total];
                RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
                {
                    for (int y = from; y < to; y++)
                    {
                        Span<byte> t = target.Span.Slice(y * row, row);
                        SampleConversion.PackRow(image, y, t, SampleLayout.Bgra, SampleFormat.UInt8);
                        for (int i = 3; i < t.Length; i += 4) if (t[i] == 255) t[i] = 254;
                    }
                });
                output.Advance(total);
            }
            if (!ReferenceEquals(image, source)) image.Dispose();
        }
    }
}

/// <summary>MTV ray tracer (coders/mtv.c).</summary>
internal sealed class MtvCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MTV"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        while (data.Length > 0)
        {
            int end = data.Span[..Math.Min(data.Length, 64)].IndexOf((byte)'\n');
            string[] p = end < 0 ? [] : CoderSupport.Latin1(data.Span[..end]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 2 || !int.TryParse(p[0], out int width) || !int.TryParse(p[1], out int height))
            {
                if (frames.Count > 0) break;
                throw CoderSupport.Corrupt("improper image header");
            }
            data = data[(end + 1)..];
            if (width <= 0 || height <= 0) throw CoderSupport.Corrupt("negative or zero image size");
            long total = 3L * width * height;
            if (total > data.Length) throw CoderSupport.Truncated();
            Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 1));
            image.Attributes.Depth = 8;
            FormatSupport.Unpack(image, data, SampleLayout.Rgb, 3 * width);
            data = data[(int)total..];
        }
        return frames.Take();
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            Image image = CoderSupport.ToRgbCompatible(source);
            output.Write($"{image.Width} {image.Height}\n");
            CoderSupport.PackRows(image, output, 3 * image.Width, SampleLayout.Rgb, SampleFormat.UInt8);
            if (!ReferenceEquals(image, source)) image.Dispose();
        }
    }
}

/// <summary>Slow-scan television: 256x240 pixels of six bits per sample, without a header (coders/hrz.c).</summary>
internal sealed class HrzCoder : IImageCoder
{
    private const int Width = 256, Height = 240;

    public IReadOnlyList<string> Formats { get; } = ["HRZ"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        if (data.Length < 3 * Width * Height) throw CoderSupport.Truncated();
        byte[] pixels = data.Span[..(3 * Width * Height)].ToArray();
        foreach (ref byte b in pixels.AsSpan()) b = (byte)(b << 2 | (b & 63) >> 4);
        Image image = new(Width, Height);
        image.Attributes.Depth = 8;
        FormatSupport.Unpack(image, pixels, SampleLayout.Rgb, 3 * Width);
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = FormatSupport.Resize(images[0], Width, Height, images[0].Attributes.Filter);
        ColorspaceTransform.Convert(image, Colorspace.sRGB);
        byte[] row = new byte[3 * Width];
        for (int y = 0; y < Height; y++)
        {
            SampleConversion.PackRow(image, y, row, SampleLayout.Rgb, SampleFormat.UInt8);
            foreach (ref byte b in row.AsSpan()) b >>= 2;
            output.Write(row);
        }
    }
}
