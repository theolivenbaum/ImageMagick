using ImageMagick;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Independent cross-check of oracle and port against the packaged native library (Magick.NET).</summary>
public class MagickNetCrossCheckTests
{
    [Fact]
    public void FlipAgreesWithMagickNet()
    {
        using Image image = TestImages.Generate("photo:61x37:rgb");
        using MagickImage native = new();
        byte[] bytes = new byte[image.Pixels.Length * sizeof(float)];
        MsfFile.ToBytes(image.Pixels, bytes);
        native.ReadPixels(bytes,
            new PixelReadSettings(61, 37, StorageType.Quantum, PixelMapping.RGB));
        native.Flip();
        Image[] result = [.. CommandLine.Apply([image.Clone()], ["-flip"])];
        using IPixelCollection<float> pixels = native.GetPixels();
        Assert.Equal(pixels.ToArray()!, result[0].Pixels.ToArray());
    }
}
