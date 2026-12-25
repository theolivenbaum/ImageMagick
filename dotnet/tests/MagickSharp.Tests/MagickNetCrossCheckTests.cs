using System.Runtime.InteropServices;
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
        native.ReadPixels(MemoryMarshal.AsBytes(image.Pixels),
            new PixelReadSettings(61, 37, StorageType.Quantum, PixelMapping.RGB));
        native.Flip();
        Image[] result = [.. CommandLine.Apply([image.Clone()], ["-flip"])];
        using IPixelCollection<float> pixels = native.GetPixels();
        Assert.Equal(pixels.ToArray()!, result[0].Pixels.ToArray());
    }
}
