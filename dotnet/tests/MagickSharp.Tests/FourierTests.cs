using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>
/// -fft and -ift. The reference build has no FFTW, so these cannot be compared with it; they are checked against the
/// definition of the transform, with the quadrant swap, scale and phase that MagickCore/fourier.c applies.
/// </summary>
public class FourierTests
{
    /// <summary>Two quantum units: a double precision DFT rounded to float samples of up to 65535.</summary>
    private const double Tolerance = 2.0;

    [Theory]
    [InlineData("photo:24x18:rgb")]
    [InlineData("noise:15x9:rgba")] // Odd sizes are padded with zeros to even ones.
    [InlineData("noise:34x22:cmyk")] // 17: Bluestein.
    [InlineData("noise:58x4:gray")] // 29
    [InlineData("noise:26x14:graya")] // 13 and 7
    [InlineData("noise:1x1:rgb")]
    [InlineData("noise:50x1:rgb")]
    [InlineData("noise:1x64:rgb")]
    public void ForwardMatchesDefinition(string spec)
    {
        using Image image = TestImages.Load(spec)[0];
        List<Image> cartesian = CommandLine.Apply([image.Clone()], ["+fft"]), polar = CommandLine.Apply([image.Clone()], ["-fft"]);
        int width = image.Width + 1 & -2, height = image.Height + 1 & -2, n = image.Channels;
        Assert.Equal((width, height, width, height), (polar[0].Width, polar[0].Height, polar[1].Width, polar[1].Height));
        for (int c = 0; c < n; c++)
            for (int v = 0; v < height; v++)
                for (int u = 0; u < width; u++)
                {
                    double re = 0, im = 0;
                    for (int y = 0; y < image.Height; y++)
                        for (int x = 0; x < image.Width; x++)
                        {
                            double angle = -2.0 * Math.PI * ((double)u * x / width + (double)v * y / height), s = image.Row(y)[x * n + c];
                            re += s * Math.Cos(angle);
                            im += s * Math.Sin(angle);
                        }
                    re /= width * height;
                    im /= width * height;
                    // Frequency zero is in the middle.
                    int i = (u + width / 2) % width * n + c, row = (v + height / 2) % height;
                    Near(re, cartesian[0].Row(row)[i]);
                    Near(im, cartesian[1].Row(row)[i]);
                    double magnitude = polar[0].Row(row)[i], phase = (polar[1].Row(row)[i] / Quantum.Range - 0.5) * 2.0 * Math.PI;
                    Near(Math.Sqrt(re * re + im * im), magnitude);
                    Near(re, magnitude * Math.Cos(phase));
                    Near(im, magnitude * Math.Sin(phase));
                }
    }

    [Theory]
    [InlineData("photo:124x78:rgb", "-fft", "-ift")]
    [InlineData("photo:124x78:rgba", "+fft", "+ift")]
    [InlineData("noise:98x202:cmyk", "+fft", "+ift")]
    [InlineData("noise:64x256:gray", "-fft", "-ift")]
    [InlineData("noise:17x31:rgb", "+fft", "+ift")]
    public void RoundTripRestoresImage(string spec, string forward, string inverse)
    {
        foreach (string normalize in (string[])["forward", "inverse"])
        {
            using Image image = TestImages.Load(spec)[0];
            Image result = CommandLine.Apply([image.Clone()], ["-define", $"fourier:normalize={normalize}", forward, inverse])[0];
            Assert.Equal((image.Width + 1 & -2, image.Height + 1 & -2), (result.Width, result.Height));
            for (int y = 0; y < image.Height; y++)
                for (int i = 0; i < image.Row(y).Length; i++) Near(image.Row(y)[i], result.Row(y)[i]);
        }
    }

    [Fact]
    public void InverseNeedsImagesOfOneSize()
    {
        Assert.Throws<MagickException>(() => CommandLine.Apply(TestImages.Load("photo:8x8:rgb"), ["-ift"]));
        Assert.Throws<MagickException>(() => CommandLine.Apply(TestImages.Load("photo:8x8:rgb+photo:8x9:rgb"), ["-ift"]));
    }

    private static void Near(double expected, double actual) => Assert.InRange(actual, expected - Tolerance, expected + Tolerance);
}
