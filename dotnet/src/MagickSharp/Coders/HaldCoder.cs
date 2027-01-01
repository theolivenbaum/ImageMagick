using System.Buffers;
using System.Globalization;

namespace MagickSharp.Coders;

/// <summary>hald:LEVEL, the colour lookup table for -hald-clut that changes nothing (coders/hald.c).</summary>
internal sealed class HaldCoder : IPseudoCoder
{
    private const int MaxColormap = 65536, MaxImages = 1 << 20;

    public IReadOnlyList<string> Formats { get; } = ["HALD"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        => throw new MagickException("'HALD' makes an image and cannot be read from data");

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException("no encode delegate for this image format 'HALD'");

    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        // A scene number is a level, too, and gives that many more images.
        long scene = settings.FirstScene is > 0 and { } first ? first : settings.Option("scene") is { } text ? Integer(text) : 0;
        long level = scene != 0 ? scene : Integer(specification);
        if (level is < 2 or > 256) level = 8;
        if (scene >= MaxImages) throw new MagickException("list length exceeds limit `HALD'");
        Image image = Create((int)level);
        settings.ApplyTo(image);
        image.Attributes.Format = "HALD";
        image.Attributes.FileName = specification;
        List<Image> images = [image];
        for (long i = 0; i < scene; i++)
        {
            Cancellation.Check();
            images.Add(image.Clone());
        }
        return images;
    }

    private static Image Create(int level)
    {
        // Red runs fastest; a square of the table has all reds and greens, and there is one for each blue.
        int cube = level * level;
        long size = (long)level * cube;
        Image image = CoderSupport.NewImage(size, size, Colorspace.sRGB, false, 0, double.PositiveInfinity);
        float[] scale = new float[cube];
        for (int i = 0; i < cube; i++) scale[i] = Quantum.FromDouble(Quantum.Range * i / (cube - 1.0));
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                float blue = scale[y / level];
                for (int green = y % level * level; row.Length > 0; green++)
                    for (int red = 0; red < cube; red++, row = row[3..]) (row[0], row[1], row[2]) = (scale[red], scale[green], blue);
            }
        });
        if (size * size > MaxColormap) return image;
        PixelColor[] map = new PixelColor[size * size];
        for (int i = 0; i < map.Length; i++) map[i] = new(scale[i % cube], scale[i / cube % cube], scale[i / cube / cube], Quantum.Range);
        image.Attributes.Colormap = map;
        image.Attributes.StorageClass = StorageClass.Pseudo;
        return image;
    }

    /// <summary>StringToUnsignedLong(): the digits at the start; negative numbers are huge ones.</summary>
    private static long Integer(string text)
    {
        ReadOnlySpan<char> s = text.AsSpan().TrimStart();
        if (s.StartsWith("+")) s = s[1..];
        int end = s.IndexOfAnyExceptInRange('0', '9');
        if (end >= 0) s = s[..end];
        return s.IsEmpty ? 0 : long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : long.MaxValue;
    }
}
