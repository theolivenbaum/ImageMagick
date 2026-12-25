using MagickSharp.Coders.JpegXl;
using Xunit;

namespace MagickSharp.Tests;

public class JxlTransformTests
{
    /// <summary>The transforms of the encoder undo those of the decoder.</summary>
    [Fact]
    public void ForwardUndoesInverse()
    {
        const int Side = 64;
        JxlDctScratch scratch = new();
        Random random = new(1);
        float[] pixels = new float[Side * Side], back = new float[Side * Side], coefficients = new float[Side * Side], dc = new float[64], low = new float[Side * Side];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = random.NextSingle();
        for (int s = 0; s <= JxlStrategy.Dct32X64; s++)
        {
            int width = JxlStrategy.BlocksX(s), height = JxlStrategy.BlocksY(s), size = 64 * width * height;
            JxlDct.FromPixels(s, pixels, Side, coefficients, scratch);
            // The averages hold all of the lowest frequencies.
            JxlDct.Averages(s, coefficients, dc, 8);
            low.AsSpan().Clear();
            JxlDct.LowFrequencies(height, width, dc, 8, low);
            for (int i = 0; i < size; i++)
                if (low[i] != 0)
                    Assert.Equal(coefficients[i], low[i], 1e-5f);
            JxlDct.ToPixels(s, coefficients.AsSpan(0, size), back, Side, scratch);
            for (int y = 0; y < height * 8; y++)
                for (int x = 0; x < width * 8; x++)
                    Assert.True(Math.Abs(pixels[y * Side + x] - back[y * Side + x]) < 1e-5f, $"transform {s} at {x}, {y}: {back[y * Side + x]}, expected {pixels[y * Side + x]}");
        }
    }
}
