using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Colormap and indices without a header (coders/map.c). -size is WIDTHxHEIGHT+COLORS.</summary>
internal sealed class MapCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MAP"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        (int width, int height, int colors) = FormatSupport.RawSize(settings);
        if (colors == 0) colors = 256;
        bool wide = (settings.Depth ?? 16) > 8;
        if (colors > 65536 || !wide && colors > 256) throw CoderSupport.Corrupt("improper image header");
        int bytes = colors > 256 ? 2 : 1, entry = wide ? 6 : 3;
        ByteReader r = new(data.Span);
        ReadOnlySpan<byte> s = r.Take(entry * colors);
        PixelColor[] map = new PixelColor[colors];
        for (int i = 0; i < colors; i++, s = s[entry..])
        {
            map[i] = !wide ? PixelColor.FromBytes(s[0], s[1], s[2])
                : new(BinaryPrimitives.ReadUInt16BigEndian(s), BinaryPrimitives.ReadUInt16BigEndian(s[2..]), BinaryPrimitives.ReadUInt16BigEndian(s[4..]));
        }
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 1, clear: true);
        image.Attributes.Depth = wide ? 16 : 8;
        PaletteReader palette = FormatSupport.SetColormap(image, map);
        bool isWhole = bytes == 1 && r.Remaining >= (long)width * height;
        if (isWhole) palette.KeepIndices(image);
        // Rows missing at the end stay black.
        for (int y = 0; y < height && r.Remaining >= bytes * (long)width; y++)
        {
            ReadOnlySpan<byte> row = r.Take(bytes * width);
            if (bytes == 1) palette.Expand(row, 8, image, y);
            else
            {
                Span<float> t = image.MutableRow(y);
                for (; row.Length > 0; row = row[2..], t = t[3..])
                {
                    int index = BinaryPrimitives.ReadUInt16BigEndian(row);
                    PixelColor c = map[index < colors ? index : 0];
                    (t[0], t[1], t[2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
                }
            }
        }
        if (isWhole) palette.AttachIndices(image);
        palette.Report(settings);
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image image = CoderSupport.ToRgbCompatible(images[0]);
        if (ReferenceEquals(image, images[0])) image = image.Clone();
        try
        {
            ImageTypes.SetType(image, ImageType.Palette, settings);
            using IndexedImage indexed = IndexedImage.ForWriter(image) ?? throw new MagickException("image type not supported");
            foreach (uint c in indexed.Colors)
            {
                output.WriteByte((byte)c);
                output.WriteByte((byte)(c >> 8));
                output.WriteByte((byte)(c >> 16));
            }
            output.Write(indexed.Indices.AsSpan(0, image.Width * image.Height));
        }
        finally { image.Dispose(); }
    }
}
