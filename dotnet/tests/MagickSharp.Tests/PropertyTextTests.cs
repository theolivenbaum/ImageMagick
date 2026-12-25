using Xunit;

namespace MagickSharp.Tests;

public class PropertyTextTests
{
    /// <summary>Any text either works or gives a MagickException, and does so soon.</summary>
    [Fact]
    public void RandomTextIsHarmless()
    {
        const string alphabet = "%%%%[[]]\\&<>;:*?{}@0189dox bcdefghiklmnpqrstuwxyzABCDGHMNOPQTUWXY#";
        Random random = new(5);
        using Image image = new(3, 2);
        image.Attributes.Properties["a"] = "1";
        Span<char> text = stackalloc char[24];
        for (int i = 0; i < 20000; i++)
        {
            foreach (ref char c in text) c = alphabet[random.Next(alphabet.Length)];
            string s = text[..random.Next(1, 24)].ToString();
            try { _ = PropertyText.Interpret(s, image); }
            catch (MagickException) { }
            _ = PropertyText.FileName(s, i, image);
            _ = PropertyText.Interpret(s.Replace("[", ""), null);
        }
    }

    [Theory]
    [InlineData("a-%03d.png", 7, "a-007.png")]
    [InlineData("a-%5d.png", 7, "a-    7.png")]
    [InlineData("a%%%x", 255, "a%ff")]
    [InlineData("a%999999999999d", 1, "a%999999999999d")]
    [InlineData("a%", 1, "a%")]
    public void FileNamesTakeSceneNumbers(string pattern, int scene, string expected) => Assert.Equal(expected, PropertyText.FileName(pattern, scene));

    [Fact]
    public void ReadingMissingFilesReportsMagickException()
    {
        Assert.Throws<MagickException>(() => Coders.ImageFile.ReadFile("/nowhere/a.png"));
        Assert.Throws<MagickException>(() => Coders.ImageFile.ReadFile("/nowhere/a%d.png[0-3]"));
        Assert.Throws<MagickException>(() => Coders.ImageFile.ReadFile("mpr:nothing"));
    }
}
