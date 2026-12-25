using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Documents that the original writes in a way nobody can read: layers of different types and depths.</summary>
public class PsdWriterTests
{
    [Theory]
    [InlineData("photo:23x17:rgb", "flat:23x17:gray", 8, 8)]
    [InlineData("flat:23x17:gray", "photo:23x17:rgba", 8, 16)]
    [InlineData("photo:23x17:gray", "flat:9x7:bilevel", 16, 1)]
    [InlineData("photo:23x17:bilevel", "photo:9x7:bilevel", 1, 1)]
    [InlineData("photo:23x17:rgb", "photo:9x7:cmyk", 8, 8)]
    public void MixedLayersCanBeReadBack(string first, string second, int depth, int layerDepth)
    {
        MagickSettings settings = new();
        Image a = CommandLine.Apply(TestImages.Load(first), ["-depth", $"{depth}"], new())[0], b = CommandLine.Apply(TestImages.Load(second), ["-depth", $"{layerDepth}"], new())[0];
        using PooledBufferWriter w = new();
        ImageFile.Write([a, b], w, "PSD", settings);
        List<Image> read = ImageFile.Find("PSD")!.Read(w.WrittenMemory.ToArray(), "PSD", settings);
        Assert.Equal(2, read.Count);
        Assert.Equal((b.Width, b.Height), (read[1].Width, read[1].Height));
        Colorspace space = read[1].Colorspace;
        using Image expected = b.Clone();
        ColorspaceTransform.Convert(expected, space);
        float tolerance = depth == 1 ? 0 : Math.Max(depth, layerDepth) == 8 ? 129 : 1;
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++)
            {
                PixelColor p = expected.GetPixel(x, y), q = read[1].GetPixel(x, y);
                Assert.InRange(Math.Abs(p.Red - q.Red), 0, tolerance);
                Assert.InRange(Math.Abs(p.Blue - q.Blue), 0, tolerance);
            }
    }

    /// <summary>The original writes every meta channel with the samples of all channels in it.</summary>
    [Theory]
    [InlineData("photo:23x17:rgba/2", "-compress None")]
    [InlineData("photo:23x17:rgba/2", "-compress RLE")]
    [InlineData("photo:23x17:graya/3", "-compress Zip")]
    [InlineData("photo:23x17:cmyka/1", "-compress RLE")]
    public void MetaChannelsCanBeReadBack(string input, string arguments)
    {
        MagickSettings settings = new();
        Image image = CommandLine.Apply(TestImages.Load(input), TestCase.Tokenize(arguments), settings)[0];
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "PSD", settings);
        // The first image is the merged one, whose samples reading corrects for the white behind them.
        List<Image> all = ImageFile.Find("PSD")!.Read(w.WrittenMemory.ToArray(), "PSD", settings);
        Assert.Equal(2, all.Count);
        Image read = all[1];
        Assert.Equal(image.MetaChannels, read.MetaChannels);
        for (int m = 0; m < image.MetaChannels; m++)
            for (int i = 0; i < image.MetaPixels(m).Length; i++)
                Assert.InRange(Math.Abs(Quantum.ToUInt16(image.MetaPixels(m)[i]) - Quantum.ToUInt16(read.MetaPixels(m)[i])), 0, 1);
    }
}
