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
                Assert.Equal((float)map[indexed.Indices[y * image.Width + x]].Red, image.Row(y)[x * image.Channels]);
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
}
