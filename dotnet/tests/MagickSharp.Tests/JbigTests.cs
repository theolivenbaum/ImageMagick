using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>
/// JBIG1 data that jbigkit writes but the original does not read, compared with the same picture in a form that it does
/// (those are in jbig.txt). The files are from tests/data/make-jbig.py.
/// </summary>
public class JbigTests
{
    [Theory]
    [InlineData("order-spd", "order-pds", 61)]
    [InlineData("order-sdp", "order-pds", 61)]
    [InlineData("order-psd", "order-dps", 61)]
    [InlineData("reset-sequential", "order-dps", 61)]
    [InlineData("trailing", "comment", 61)]
    [InlineData("shorter", "order-dps", 57)]
    [InlineData("length", "order-dps", 57)]
    [InlineData("announced", "order-dps", 61)]
    public void SamePicture(string name, string reference, int height)
    {
        using Image a = Read(name), b = Read(reference);
        Assert.Equal((93, height), (a.Width, a.Height));
        for (int y = 0; y < height; y++) Assert.True(a.Row(y).SequenceEqual(b.Row(y)), $"line {y}");
    }

    private static Image Read(string name)
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !Directory.Exists(Path.Combine(folder, "tests", "data"))) folder = Path.GetDirectoryName(folder);
        return ImageFile.Read(File.ReadAllBytes(Path.Combine(folder!, "tests", "data", "readonly", $"jbig-{name}.jbg")), "JBIG")[0];
    }
}
