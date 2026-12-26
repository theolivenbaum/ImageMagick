using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>ZX Spectrum screen dump (coders/scr.c): 6144 bytes of pixels, 768 of attributes. Read only.</summary>
internal sealed class ScrCoder : IImageCoder
{
    private const int Width = 256, Height = 192, PixelBytes = Width * Height / 8;

    public IReadOnlyList<string> Formats { get; } = ["SCR"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        if (data.Length < PixelBytes + 768) throw CoderSupport.Truncated();
        ReadOnlySpan<byte> s = data.Span;
        Image image = new(Width, Height, Colorspace.sRGB, false);
        image.Attributes.Depth = 8;
        for (int y = 0; y < Height; y++)
        {
            // Three zones; in each, the eight lines of a character row are 256 bytes apart.
            ReadOnlySpan<byte> line = s.Slice((y & 0xc0) << 5 | (y & 7) << 8 | (y & 0x38) << 2, 32), attributes = s.Slice(PixelBytes + (y >> 3) * 32, 32);
            Span<float> t = image.MutableRow(y);
            for (int x = 0; x < Width; x++, t = t[3..])
            {
                int a = attributes[x >> 3], color = (line[x >> 3] << (x & 7) & 0x80) != 0 ? a : a >> 3;
                float level = 257f * ((a & 0x40) != 0 ? 255 : 192);
                (t[0], t[1], t[2]) = ((color & 2) != 0 ? level : 0, (color & 4) != 0 ? level : 0, (color & 1) != 0 ? level : 0);
            }
        }
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
