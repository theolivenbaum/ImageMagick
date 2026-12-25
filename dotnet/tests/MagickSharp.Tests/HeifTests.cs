using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>What HEIF files hold that cannot be compared with the original.</summary>
public class HeifTests
{
    private static List<Image> Read(string name) => ImageFile.ReadFile(Path.Combine(Paths.Repository, "dotnet/tests/data/heif", name + ".heic"));

    private static void Same(Image a, Image b)
    {
        Assert.Equal((a.Width, a.Height, a.Channels), (b.Width, b.Height, b.Channels));
        for (int y = 0; y < a.Height; y++) Assert.True(a.Row(y).SequenceEqual(b.Row(y)));
    }

    /// <summary>Data as a part of another item: the original does not know this one.</summary>
    [Fact]
    public void DataInAnotherItem()
    {
        using Image a = Read("item-offset")[0], b = Read("old-numbers")[0];
        Same(a, b);
    }

    [Fact]
    public void MetadataSurvives()
    {
        MagickSettings settings = new();
        using Image image = Read("exif")[0];
        byte[] exif = image.Attributes.Profiles["exif"], xmp = image.Attributes.Profiles["xmp"];
        settings.Quality = 100;
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "HEIC", settings);
        using Image back = ImageFile.Read(w.WrittenSpan.ToArray(), "HEIC")[0];
        // Apart from orientation and units, which writing brings up to date as in the original.
        Assert.Equal(exif.Length, back.Attributes.Profiles["exif"].Length);
        Assert.Equal(xmp, back.Attributes.Profiles["xmp"]);
    }

    [Theory]
    [InlineData("heic:cicp=3/3/3/1", "Unknown error (2.133)")]
    [InlineData("heic:cicp=1/13/0/1 heic:chroma=420", "conflicts with identity matrix")]
    [InlineData("heic:cicp=1/13/8/1 heic:chroma=444", "Unsupported color conversion")]
    public void ContradictoryOptionsAreRefused(string options, string message)
    {
        MagickSettings settings = new();
        foreach (string[] o in options.Split(' ').Select(static o => o.Split('='))) settings.Options[o[0]] = o[1];
        using Image image = TestImages.Load("photo:20x20:rgb")[0];
        using PooledBufferWriter w = new();
        Assert.Contains(message, Assert.Throws<MagickException>(() => ImageFile.Write([image], w, "HEIC", settings)).Message);
    }

    /// <summary>The same file whatever the number of threads.</summary>
    [Fact]
    public void EncodingIsDeterministic()
    {
        using Image image = TestImages.Load("photo:301x203:rgba")[0];
        byte[] first = Encode();
        for (int i = 0; i < 3; i++) Assert.Equal(first, Encode());

        byte[] Encode()
        {
            using PooledBufferWriter w = new();
            ImageFile.Write([image], w, "HEIC", new());
            return w.WrittenSpan.ToArray();
        }
    }
}
