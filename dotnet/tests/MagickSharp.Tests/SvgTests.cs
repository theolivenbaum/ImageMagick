using System.Text;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Documents that must be refused, and what our own SVG files hold.</summary>
public class SvgTests
{
    private static List<Image> Read(string svg) => ImageFile.Read(Encoding.UTF8.GetBytes(svg), "SVG");

    [Theory]
    [InlineData("bad-entity.svg"), InlineData("bad-nesting.svg"), InlineData("bad-reference.svg"), InlineData("bad-size.svg")]
    public void BadFilesAreRefused(string name) =>
        Assert.Throws<MagickException>(() => ImageFile.ReadFile(Path.Combine(Paths.Repository, "dotnet/tests/data/svg", name)));

    [Theory]
    [InlineData("image over 0,0 0,0 \"/etc/hostname\"")]
    [InlineData("font \"/usr/share/fonts/a.ttf\" text 3,9 \"a\"")]
    [InlineData("font @a text 3,9 \"a\"")]
    [InlineData("image over 0,0 0,0 \"label:x\"")]
    public void MvgCannotNameFiles(string text) =>
        Assert.Throws<MagickException>(() => ImageFile.Read(Encoding.UTF8.GetBytes("viewbox 0 0 20 20\n" + text), "MVG"));

    [Theory]
    [InlineData("")]
    [InlineData("<")]
    [InlineData("<svg")]
    [InlineData("<svg>")]
    [InlineData("<svg/>")]
    [InlineData("<svg width='9' height='9'/><svg/>")]
    [InlineData("<svg width='9' width='9' height='9'/>")]
    [InlineData("<svg width='9' height='9'>&#0;</svg>")]
    [InlineData("<svg width='9' height='9'>&#xD800;</svg>")]
    [InlineData("<svg width='9' height='9'>&amp</svg>")]
    [InlineData("<svg width='9' height='9'><![CDATA[</svg>")]
    [InlineData("<svg width='9' height='9'><!-- a -- b --></svg>")]
    [InlineData("<svg width=9 height='9'/>")]
    [InlineData("<svg width='9' height='<'/>")]
    [InlineData("<!DOCTYPE svg [ <!ENTITY a 'b' > <svg width='9' height='9'/>")]
    [InlineData("<?xml version='1.0' encoding='no-such'?><svg width='9' height='9'/>")]
    [InlineData("<svg width='nan' height='inf'/>")]
    [InlineData("<svg width='1e300' height='1e300'/>")]
    [InlineData("<svg width='9' height='9'><image href='data:image/svg+xml;base64,PHN2Zy8+'/></svg>")]
    [InlineData("<svg width='9' height='9'><image href='data:image/label;base64,QUJD'/></svg>")]
    [InlineData("<svg width='9' height='9'><image href='http://127.0.0.1/a.png'/></svg>")]
    public void MalformedDocumentsAreRefused(string text) => Assert.Throws<MagickException>(() => Read(text));

    [Fact]
    public void NestingIsLimited() => Assert.Throws<MagickException>(() => Read("<svg width='9' height='9'>" + string.Concat(Enumerable.Repeat("<g>", 100000))));

    [Fact]
    public void RepeatedUseDoesNotMultiply()
    {
        StringBuilder b = new("<svg xmlns='http://www.w3.org/2000/svg' width='9' height='9'><defs><g id='a0'><rect width='1' height='1'/></g>");
        for (int i = 1; i < 30; i++) b.Append($"<g id='a{i}'>").Insert(b.Length, $"<use href='#a{i - 1}'/>", 10).Append("</g>");
        // A definition only sees the definitions within itself, so 10^30 rectangles are never drawn.
        Assert.Single(Read(b.Append("</defs><use href='#a29'/></svg>").ToString()));
    }

    [Fact]
    public void EntitiesAreNotExpanded()
    {
        Image image = Read("<!DOCTYPE svg [<!ENTITY a 'red'><!ENTITY b SYSTEM 'file:///etc/passwd'>]><svg width='9' height='9'><title>x&a;&b;y</title></svg>")[0];
        Assert.Equal("xy", image.Attributes.Properties["svg:title"]);
    }

    [Fact]
    public void TruncatedAndDamagedFilesFailCleanly()
    {
        Random random = new(5);
        foreach (string name in (string[])["shapes.svg", "paint.svg", "text.svg", "units.svg", "embedded.svg", "shapes.svgz"])
        {
            byte[] data = File.ReadAllBytes(Path.Combine(Paths.Repository, "dotnet/tests/data/svg", name));
            for (int i = 0; i < 150; i++)
            {
                byte[] copy = data[..(i % 3 == 0 ? random.Next(data.Length) : data.Length)];
                for (int k = i % 5; k > 0 && copy.Length > 0; k--) copy[random.Next(copy.Length)] = (byte)random.Next(32, 127);
                try { foreach (Image image in ImageFile.Read(copy, "SVG")) image.Dispose(); }
                catch (MagickException) { }
                catch (NotSupportedException) { }
            }
        }
    }

    [Fact]
    public void ImagesWithoutADrawingAreEmbedded()
    {
        Image image = TestImages.Load("photo:31x17:rgba")[0];
        System.Buffers.ArrayBufferWriter<byte> w = new();
        ImageFile.Write([image], w, "SVG");
        Image back = ImageFile.Read(w.WrittenMemory, "SVG")[0];
        Assert.Equal((31, 17), (back.Width, back.Height));
        Assert.Contains("data:image/png;base64,", Encoding.ASCII.GetString(w.WrittenSpan));
    }
}
