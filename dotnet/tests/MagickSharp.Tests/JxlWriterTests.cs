using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

public class JxlWriterTests
{
    private static List<Image> Read(byte[] data) => ImageFile.Read(data, "JXL");

    private static byte[] Write(Image image, MagickSettings settings)
    {
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "JXL", settings);
        return w.WrittenSpan.ToArray();
    }

    /// <summary>
    /// With few symbols the slow efforts choose prefix codes, whose alphabet once overlapped with the symbols of copies: then
    /// neither we nor others could read the file.
    /// </summary>
    [Theory]
    [InlineData("rgba", 8)]
    [InlineData("rgba", 9)]
    [InlineData("graya", 8)]
    [InlineData("graya", 9)]
    [InlineData("rgb", 9)]
    public void TinyImagesAtSlowEfforts(string type, int effort)
    {
        foreach (string content in (string[])["flat", "photo", "noise"])
            foreach ((int width, int height) in ((int, int)[])[(1, 1), (2, 3), (5, 1), (1, 7), (7, 7), (8, 1), (8, 7), (8, 8), (9, 8), (16, 8), (13, 15)])
                foreach (string quality in (string[])["98.5", "99", "99.5", "99.9"])
                {
                    using Image image = TestImages.Load($"{content}:{width}x{height}:{type}")[0];
                    image.Attributes.Depth = 8;
                    MagickSettings settings = new();
                    settings.Options["jxl:effort"] = $"{effort}";
                    settings.Options["jxl:quality"] = quality;
                    string what = $"{content} {width}x{height} {quality}";
                    try
                    {
                        using Image back = Read(Write(image, settings))[0];
                        Assert.Equal((width, height, image.Channels), (back.Width, back.Height, back.Channels));
                    }
                    catch (MagickException e) { Assert.Fail($"{what}: {e.Message}"); }
                }
    }

    /// <summary>The original leaves the primaries of a new image where it only names a colorspace.</summary>
    [Theory]
    [InlineData("rgb", Colorspace.RGB)]
    [InlineData("gray", Colorspace.Gray)]
    [InlineData("rgb", Colorspace.sRGB)]
    public void PrimariesStay(string type, Colorspace space)
    {
        using Image image = TestImages.Load($"photo:20x20:{type}")[0];
        ColorspaceTransform.Convert(image, space);
        using Image back = Read(Write(image, new() { Quality = 100 }))[0];
        Assert.Equal(space, back.Colorspace);
        Assert.Equal(Chromaticity.Srgb, back.Attributes.Chromaticity);
    }
}
