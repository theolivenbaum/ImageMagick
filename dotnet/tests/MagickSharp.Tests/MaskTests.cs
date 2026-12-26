using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

public class MaskTests
{
    /// <summary>
    /// The original does not end here: its mark on a black pixel is undone by the mask, so it finds the pixel again for ever.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task CannyEndsWhereAMaskKeepsBlackPixels()
    {
        await Task.Run(() =>
        {
            using Image image = new(16, 16, Colorspace.sRGB, clear: true);
            for (int y = 0; y < 16; y++) image.MutableRow(y)[(8 * 3)..].Fill(Quantum.Range);
            Masking.SetRegion(image, "4x4+0+0");
            Canny.Apply(image, 0, 0.5, 0.1, 0.3);
            // What the mask covers is the blurred gray image.
            Assert.Equal(0f, image.Row(12)[1]);
            Assert.Equal(Quantum.Range, image.Row(12)[14]);
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void WritingKeepsProtectedPixels()
    {
        using Image image = new(4, 1, Colorspace.Gray, clear: true);
        image.MutablePixels.Fill(1000f);
        Masking.SetRegion(image, "2x1+1+0");
        ColorOperations.Negate(image, onlyGray: false);
        Assert.Equal([1000f, 64535f, 64535f, 1000f], image.Pixels.ToArray());
    }

    [Fact]
    public void ReadMaskDoesNotStopWriting()
    {
        using Image image = new(3, 1, Colorspace.Gray, clear: true);
        Masking.Set(image, read: true, new float[3]);
        ColorOperations.Negate(image, onlyGray: false);
        Assert.Equal([65535f, 65535f, 65535f], image.Pixels.ToArray());
    }
}
