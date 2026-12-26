using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>The indices that images keep after quantisation must never outlive the pixels they describe.</summary>
public class IndexPlaneTests
{
    private static Image Quantized()
    {
        Image image = new(64, 48, Colorspace.sRGB, hasAlpha: false, clear: false);
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> row = image.MutableRow(y);
            for (int i = 0; i < row.Length; i++) row[i] = (i * 997 + y * 7919) % 65536;
        }
        return Assert.Single(CommandLine.Apply([image], ["-colors", "40"]));
    }

    private static void Check(Image image)
    {
        using IndexedImage indexed = Assert.IsType<IndexedImage>(IndexedImage.ForWriter(image));
        PixelColor[] map = image.Attributes.Colormap!;
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                PixelColor c = map[indexed.Indices[y * image.Width + x]], p = image.GetPixel(x, y);
                Assert.Equal(((float)c.Red, (float)c.Green, (float)c.Blue), ((float)p.Red, (float)p.Green, (float)p.Blue));
                if (image.HasAlpha) Assert.Equal((float)c.Alpha, (float)p.Alpha);
            }
    }

    [Fact]
    public void QuantizationKeepsTheIndices()
    {
        using Image image = Quantized();
        Assert.True(image.KnowsIndexes);
        Assert.False(image.IsShared);
        Check(image);
    }

    [Fact]
    public void WritingForgetsThemAndCopiesNothing()
    {
        using Image image = Quantized();
        ReadOnlySpan<float> before = image.Row(0);
        image.MutableRow(3)[5] = 12.5f;
        Assert.False(image.KnowsIndexes);
        Assert.True(before.Overlaps(image.Row(0)));
        Assert.Null(IndexedImage.ForWriter(image));
    }

    [Fact]
    public void ACloneKeepsThemWhenTheOtherIsWritten()
    {
        using Image image = Quantized();
        using Image clone = image.Clone();
        Assert.True(image.IsShared);
        image.MutablePixels.Fill(0);
        Assert.False(image.KnowsIndexes);
        Assert.True(clone.KnowsIndexes);
        Check(clone);
    }

    [Fact]
    public void IndicesInUseOutliveTheImage()
    {
        Image image = Quantized();
        PixelColor[] map = image.Attributes.Colormap!;
        float[] pixels = image.Pixels.ToArray();
        using IndexedImage indexed = IndexedImage.ForWriter(image)!;
        image.MutablePixels.Fill(0);
        image.Dispose();
        for (int i = 0; i < 64 * 48; i++) Assert.Equal(pixels[i * 3], (float)map[indexed.Indices[i]].Red);
    }

    [Fact]
    public void AnotherColormapHidesThem()
    {
        using Image image = Quantized();
        image.Attributes.Colormap = [.. image.Attributes.Colormap!.Reverse()];
        Assert.False(image.KnowsIndexes);
        Check(image);
    }

    [Theory]
    [InlineData("GIF", false)]
    [InlineData("GIF", true)]
    [InlineData("BMP", false)]
    [InlineData("PCX", false)]
    [InlineData("PNG8", false)]
    [InlineData("PNG8", true)]
    [InlineData("TIFF", false)]
    [InlineData("XWD", false)]
    [InlineData("SUN", false)]
    [InlineData("PSD", false)]
    [InlineData("MIFF", false)]
    [InlineData("VIFF", false)]
    [InlineData("TGA", false)]
    [InlineData("MAP", false)]
    public void ReadersKeepTheIndices(string format, bool interlaced)
    {
        using Image image = Quantized();
        image.Attributes.Depth = 8;
        MagickSettings settings = new() { Size = $"{image.Width}x{image.Height}+{image.Attributes.Colormap!.Length}", Depth = 8 };
        if (interlaced) settings.Interlace = Interlace.Line;
        using PooledBufferWriter file = new();
        ImageFile.Write([image], file, format, settings);
        // A PSD file has the picture and a layer.
        List<Image> all = ImageFile.Read(file.WrittenMemory, format == "PNG8" ? "PNG" : format, settings);
        using Image read = all[0];
        foreach (Image layer in all.Skip(1)) layer.Dispose();
        Assert.True(read.KnowsIndexes);
        Check(read);
        read.MutableRow(0)[0] = 0.5f;
        Assert.False(read.KnowsIndexes);
    }

    [Fact]
    public void IndicesThatTheColormapLacksCountAsZero()
    {
        // A BMP file with two colours and a pixel of index 200.
        byte[] file = new byte[14 + 40 + 8 + 4];
        "BM"u8.CopyTo(file);
        (file[2], file[10], file[14], file[18], file[22], file[26], file[28], file[46]) = ((byte)file.Length, 62, 40, 2, 1, 1, 8, 2);
        (file[54], file[58], file[62], file[63]) = (10, 20, 1, 200);
        using Image image = Assert.Single(ImageFile.Read(file, "BMP"));
        Assert.True(image.KnowsIndexes);
        Check(image);
        using IndexedImage indexed = IndexedImage.ForWriter(image)!;
        Assert.Equal([1, 0], indexed.Indices[..2]);
    }
}
