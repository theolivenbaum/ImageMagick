using System.Buffers;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Images decoded so far; disposed unless decoding finishes.</summary>
internal sealed class Frames : IDisposable
{
    private List<Image>? _images = [];

    public int Count => _images!.Count;
    public Image Last => _images![^1];
    public List<Image> Images => _images!;

    public Image Add(Image image)
    {
        _images!.Add(image);
        return image;
    }

    public List<Image> Take()
    {
        List<Image> result = _images!;
        _images = null;
        if (result.Count == 0) throw CoderSupport.Corrupt("improper image header");
        return result;
    }

    public void Dispose()
    {
        if (_images is not null) foreach (Image i in _images) i.Dispose();
    }
}

/// <summary>What many of the small formats have in common.</summary>
internal static class FormatSupport
{
    /// <summary>Decodes rows in parallel from consecutive packed 8-bit or 16-bit samples.</summary>
    public static void Unpack(Image image, ReadOnlyMemory<byte> data, SampleLayout layout, int rowBytes, SampleFormat format = SampleFormat.UInt8)
        => CoderSupport.UnpackRows(image, data, rowBytes, layout, format);

    /// <summary>The size and offset of raw image data come from -size.</summary>
    public static (int Width, int Height, int Offset) RawSize(MagickSettings settings)
    {
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        if (size.Width <= 0 || size.Height <= 0) throw new MagickException("must specify image size");
        return (size.Width, size.Height, Math.Max(size.X, 0));
    }

    public static bool IsBigEndian(MagickSettings settings, bool defaultValue = false)
        => settings.Option("endian") is { } e ? e.Equals("MSB", StringComparison.OrdinalIgnoreCase) : defaultValue;

    /// <summary>AcquireImageColormap(): a gray ramp.</summary>
    public static PixelColor[] GrayRamp(int colors)
    {
        PixelColor[] map = new PixelColor[colors];
        for (int i = 0; i < colors; i++)
        {
            float v = i * (Quantum.Range / Math.Max(colors - 1, 1));
            map[i] = new(v, v, v);
        }
        return map;
    }

    /// <summary>SetImageBackgroundColor()</summary>
    public static void Fill(Image image, PixelColor color)
    {
        using Image one = new(1, 1, Colorspace.sRGB, image.HasAlpha);
        Span<float> p = one.MutableRow(0);
        (p[0], p[1], p[2]) = ((float)color.Red, (float)color.Green, (float)color.Blue);
        if (image.HasAlpha) p[3] = (float)color.Alpha;
        ColorspaceTransform.Convert(one, image.Colorspace);
        ReadOnlySpan<float> pixel = one.Row(0);
        for (int y = 0; y < image.Height; y++)
            for (Span<float> t = image.MutableRow(y); t.Length > 0; t = t[pixel.Length..]) pixel.CopyTo(t);
    }

    /// <summary>Gives an image a colormap and returns the reader for its indices.</summary>
    public static PaletteReader SetColormap(Image image, PixelColor[] map)
    {
        image.Attributes.Colormap = map;
        image.Attributes.StorageClass = StorageClass.Pseudo;
        return new(map);
    }

    /// <summary>
    /// Reads one bit per pixel into an sRGB image with the colormap black, white (or the reverse), as the bilevel coders do.
    /// </summary>
    /// <param name="setBit">Colour of set bits.</param>
    /// <param name="lsbFirst">Whether the leftmost pixel is the lowest bit.</param>
    public static Image ReadBilevel(ReadOnlyMemory<byte> data, long width, long height, int rowBytes, float setBit, bool lsbFirst, bool whiteFirst = false)
    {
        if (width <= 0 || height <= 0) throw CoderSupport.Corrupt("negative or zero image size");
        if (rowBytes * height > data.Length) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 8);
        PixelColor[] map = GrayRamp(2);
        if (whiteFirst) Array.Reverse(map);
        SetColormap(image, map);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = data.Span.Slice(y * rowBytes, rowBytes);
                Span<float> t = image.MutableRow(y);
                for (int x = 0; t.Length >= 3; x++, t = t[3..])
                {
                    bool set = (s[x >> 3] >> (lsbFirst ? x & 7 : 7 - (x & 7)) & 1) != 0;
                    (t[0], t[1], t[2]) = set ? (setBit, setBit, setBit) : (Quantum.Range - setBit, Quantum.Range - setBit, Quantum.Range - setBit);
                }
            }
        });
        return image;
    }

    /// <summary>A copy converted with SetImageType(BilevelType).</summary>
    public static Image ToBilevel(Image source, MagickSettings settings)
    {
        Image image = CoderSupport.ToRgbCompatible(source);
        if (ReferenceEquals(image, source)) image = source.Clone();
        try
        {
            ImageTypes.SetType(image, ImageType.Bilevel, settings);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>Writes one bit per pixel. Bits that no pixel fills are zero.</summary>
    /// <param name="dark">Whether set bits mean dark pixels.</param>
    public static void WriteBilevel(Image image, IBufferWriter<byte> output, int rowBytes, bool dark, bool lsbFirst)
    {
        int total = CoderSupport.Size((long)rowBytes * image.Height), channels = image.Channels, width = image.Width;
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            float[] luma = ArrayPool<float>.Shared.Rent(width);
            for (int y = from; y < to; y++)
            {
                Span<byte> t = target.Span.Slice(y * rowBytes, rowBytes);
                PackBilevel(image, y, t, luma, dark, lsbFirst);
            }
            ArrayPool<float>.Shared.Return(luma);
        });
        output.Advance(total);
    }

    public static void PackBilevel(Image image, int y, Span<byte> target, float[] scratch, bool dark, bool lsbFirst)
    {
        Span<float> luma = scratch.AsSpan(0, image.Width);
        SampleConversion.SelectChannels(image, y, luma, SampleLayout.Gray);
        target.Clear();
        for (int x = 0; x < luma.Length; x++)
            if (luma[x] < Quantum.Range / 2 == dark) target[x >> 3] |= (byte)(lsbFirst ? 1 << (x & 7) : 0x80 >> (x & 7));
    }

    /// <summary>The base name of the file being written as a C identifier (SanitizeStringForIdentifier).</summary>
    public static string Identifier(string name)
    {
        if (name.Length == 0) return "_";
        StringBuilder b = new(name);
        for (int i = 0; i < b.Length; i++) if (!(char.IsAsciiLetter(b[i]) || b[i] == '_' || i > 0 && char.IsAsciiDigit(b[i]))) b[i] = '_';
        return b.ToString();
    }

    public static string BaseIdentifier(Image image) => Identifier(Path.GetFileNameWithoutExtension(image.Attributes.FileName));

    /// <summary>ResizeImage() with a given filter.</summary>
    public static Image Resize(Image image, int width, int height, FilterType filter = FilterType.Triangle)
    {
        Image resized = image.Clone();
        Operators.Resize.Apply(resized, width, height, filter);
        return resized;
    }

    /// <summary>strtol(): leading blanks, a sign, digits; 0 without digits.</summary>
    public static long Integer(ReadOnlySpan<char> s)
    {
        s = s.TrimStart();
        bool negative = s.StartsWith("-");
        if (s.Length > 0 && s[0] is '-' or '+') s = s[1..];
        long v = 0;
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c) || v > long.MaxValue / 10 - 9) break;
            v = v * 10 + (c - '0');
        }
        return negative ? -v : v;
    }

    /// <summary>strtod(): 0 without digits.</summary>
    public static double Real(string s)
    {
        s = s.TrimStart();
        int p = 0;
        return Geometry.ReadDouble(s, ref p);
    }

    /// <summary>Fills RGB pixels with one colour.</summary>
    public static void Fill(Span<float> pixels, float red, float green, float blue)
    {
        for (; pixels.Length >= 3; pixels = pixels[3..]) (pixels[0], pixels[1], pixels[2]) = (red, green, blue);
    }
}
