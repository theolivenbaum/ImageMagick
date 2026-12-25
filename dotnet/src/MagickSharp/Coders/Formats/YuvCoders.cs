using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>Interleaved 4:2:2 bytes U, Y, V, Y (coders/uyvy.c).</summary>
internal sealed class UyvyCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["UYVY", "PAL"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        (int width, int height, int offset) = FormatSupport.RawSize(settings);
        if ((width & 1) != 0) width++;
        data = data[Math.Min(offset, data.Length)..];
        int row = CoderSupport.Size(2L * width);
        Image image = CoderSupport.NewImage(width, height, Colorspace.YCbCr, false, data.Length, 4, clear: true);
        image.Attributes.Depth = 8;
        // A row that ends early reads as 255, as the original's -1 at the end of a file does; later rows are black.
        int available = (int)Math.Min(height, (data.Length + (long)row) / row);
        RowParallel.ForRange(available, image.Stride, (from, to) =>
        {
            byte[] bytes = Zlib.Pool.Rent(row);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> rest = data.Span[(int)Math.Min((long)y * row, data.Length)..];
                Span<byte> s = bytes.AsSpan(0, row);
                rest = rest[..Math.Min(row, rest.Length)];
                rest.CopyTo(s);
                s[rest.Length..].Fill(255);
                Span<float> t = image.MutableRow(y);
                for (; s.Length >= 4; s = s[4..], t = t[6..])
                {
                    float u = 257f * s[0], v = 257f * s[2];
                    (t[0], t[1], t[2], t[3], t[4], t[5]) = (257f * s[1], u, v, 257f * s[3], u, v);
                }
            }
            Zlib.Pool.Return(bytes);
        });
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = images[0].Clone();
        ColorspaceTransform.Convert(image, Colorspace.YCbCr);
        int width = image.Width, n = image.Channels, row = 2 * ((width + 1) & ~1), total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<byte> t = target.Span.Slice(y * row, row);
                for (int x = 0; x < width; x += 2, t = t[4..])
                {
                    // The last pixel of an odd row is repeated.
                    ReadOnlySpan<float> p = s.Slice(x * n, 3), q = s.Slice(Math.Min(x + 1, width - 1) * n, 3);
                    t[0] = Quantum.ToByte((float)(((double)p[1] + q[1]) / 2));
                    t[1] = Quantum.ToByte(p[0]);
                    t[2] = Quantum.ToByte((float)(((double)p[2] + q[2]) / 2));
                    t[3] = Quantum.ToByte(q[0]);
                }
            }
        });
        output.Advance(total);
    }
}

/// <summary>Planar 4:2:0 or 4:2:2, or interleaved 4:2:2 (coders/yuv.c). 16-bit samples are big-endian.</summary>
internal sealed class YuvCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["YUV"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    /// <summary>-sampling-factor and -interlace: subsampling, and whether samples are interleaved.</summary>
    private static (int Horizontal, int Vertical, bool Interleaved) Layout(MagickSettings settings, Interlace interlace)
    {
        int h = 2, v = 2;
        if (settings.SamplingFactor is { } text)
        {
            GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
            if ((f & GeometryFlags.Rho) != 0) h = v = (int)g.Rho;
            if ((f & GeometryFlags.Sigma) != 0) v = (int)g.Sigma;
            if (h is not (1 or 2) || v is not (1 or 2)) throw new MagickException("unexpected sampling factor");
        }
        bool interleaved = interlace is Interlace.None or Interlace.Undefined && v != 2;
        if (interleaved && h != 2) throw new MagickException("unexpected sampling factor");
        return (h, v, interleaved);
    }

    private static void Samples(ReadOnlySpan<byte> s, Span<float> t, int bytes)
    {
        if (bytes == 1) SampleConversion.FromBytes(s, t);
        else SampleConversion.FromUInt16(s, t, bigEndian: true);
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        (int width, int height, int offset) = FormatSupport.RawSize(settings);
        if (settings.Interlace == Interlace.Partition) throw new MagickException("YUV planes in separate files are not supported");
        (int h, int v, bool interleaved) = Layout(settings, settings.Interlace ?? Interlace.None);
        int depth = settings.Depth ?? 16, bytes = depth <= 8 ? 1 : 2;
        int cw = (width + h - 1) / h, ch = (height + v - 1) / v;
        long luma = (long)width * height * bytes, frame = interleaved ? 2 * luma : luma + 2L * cw * ch * bytes;
        data = data[Math.Min(offset, data.Length)..];
        using Frames frames = new();
        do
        {
            if (frame > data.Length) throw CoderSupport.Truncated();
            Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 8, clear: true);
            using Image chroma = new(cw, ch);
            try
            {
                float[] row = ArrayPool<float>.Shared.Rent(2 * width + 2);
                ReadOnlySpan<byte> s = data.Span;
                if (interleaved)
                {
                    for (int y = 0; y < height; y++, s = s[(2 * width * bytes)..])
                    {
                        Span<float> p = row.AsSpan(0, 2 * width), t = image.MutableRow(y), c = chroma.MutableRow(y);
                        Samples(s[..(2 * width * bytes)], p, bytes);
                        for (; p.Length >= 4; p = p[4..], t = t[6..], c = c[3..]) (c[1], t[0], c[2], t[3]) = (p[0], p[1], p[2], p[3]);
                        if (p.Length == 2) (c[1], t[0], c[2]) = (p[0], p[1], 128 * 257f);
                    }
                }
                else
                {
                    s = Plane(s, image, 0);
                    s = Plane(s, chroma, 1);
                    Plane(s, chroma, 2);
                }
                ArrayPool<float>.Shared.Return(row);

                ReadOnlySpan<byte> Plane(ReadOnlySpan<byte> s, Image target, int channel)
                {
                    int size = target.Width * bytes;
                    for (int y = 0; y < target.Height; y++, s = s[size..])
                    {
                        Samples(s[..size], row.AsSpan(0, target.Width), bytes);
                        Planes.Insert(row.AsSpan(0, target.Width), target.MutableRow(y), channel, 3);
                    }
                    return s;
                }

                using Image full = FormatSupport.Resize(chroma, width, height);
                RowParallel.ForRange(height, image.Stride, (from, to) =>
                {
                    for (int y = from; y < to; y++)
                    {
                        ReadOnlySpan<float> c = full.Row(y);
                        for (Span<float> t = image.MutableRow(y); t.Length >= 3; t = t[3..], c = c[3..]) (t[1], t[2]) = (c[1], c[2]);
                    }
                });
                ColorspaceTransform.Assign(image, Colorspace.YCbCr);
                image.Attributes.Depth = depth;
            }
            catch
            {
                image.Dispose();
                throw;
            }
            frames.Add(image);
            data = data[(int)frame..];
        } while (data.Length >= (interleaved ? 2 : 1) * (long)width * bytes);
        return frames.Take();
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image first = images[0];
        int bytes = first.Attributes.Depth <= 8 ? 1 : 2;
        (int h, int v, bool interleaved) = Layout(settings, settings.Interlace ?? first.Attributes.Interlace);
        foreach (Image image in images)
        {
            int width = image.Width + (image.Width & (h - 1)), height = image.Height + (image.Height & (v - 1));
            using Image luma = FormatSupport.Resize(image, width, height), chroma = FormatSupport.Resize(image, width / h, height / v);
            ColorspaceTransform.Convert(luma, Colorspace.YCbCr);
            ColorspaceTransform.Convert(chroma, Colorspace.YCbCr);
            if (!interleaved)
            {
                Plane(luma, 0);
                Plane(chroma, 1);
                Plane(chroma, 2);
                continue;
            }
            float[] row = new float[2 * width];
            int nl = luma.Channels, nc = chroma.Channels;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<float> p = luma.Row(y), c = chroma.Row(y);
                for (Span<float> t = row; t.Length >= 4; t = t[4..], p = p[(2 * nl)..], c = c[nc..]) (t[0], t[1], t[2], t[3]) = (c[1], p[0], c[2], p[nl]);
                Pack(row);
            }
        }

        void Plane(Image image, int channel)
        {
            float[] row = new float[image.Width];
            for (int y = 0; y < image.Height; y++)
            {
                Planes.Extract(image.Row(y), row, channel, image.Channels);
                Pack(row);
            }
        }

        void Pack(float[] row)
        {
            Span<byte> t = output.GetSpan(row.Length * bytes)[..(row.Length * bytes)];
            if (bytes == 1) SampleConversion.ToBytes(row, t);
            else SampleConversion.ToUInt16(row, t, bigEndian: true);
            output.Advance(t.Length);
        }
    }
}
