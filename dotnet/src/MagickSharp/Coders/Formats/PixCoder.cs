using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>Alias/Wavefront PIX (coders/pix.c): runs of gray or B, G, R. Read only.</summary>
internal sealed class PixCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["PIX"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        ByteReader r = new(data.Span);
        while (r.Remaining >= 10)
        {
            int width = r.U16BE(), height = r.U16BE();
            r.Skip(4);
            int bits = r.U16BE();
            if (width == 0 || height == 0 || bits is not (8 or 24))
            {
                if (frames.Count > 0) break;
                throw CoderSupport.Corrupt("improper image header");
            }
            Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 255, clear: true));
            if (bits == 8) FormatSupport.SetColormap(image, FormatSupport.GrayRamp(256));
            Span<float> t = image.MutablePixels;
            int size = bits / 8;
            while (t.Length > 0)
            {
                int run = r.Byte();
                if (run == 0 || r.Remaining < size) break;
                ReadOnlySpan<byte> c = r.Take(size);
                Span<float> pixels = t[..Math.Min(3 * run, t.Length)];
                FormatSupport.Fill(pixels, Quantum.FromByte(c[^1]), Quantum.FromByte(c[size / 2]), Quantum.FromByte(c[0]));
                t = t[pixels.Length..];
            }
            // Runs may not cross images; one that would is cut off. A damaged image is the last one.
            if (t.Length > 0) break;
        }
        return frames.Take();
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
