using System.Diagnostics;
using System.Text;
using MagickSharp.Coders.Metadata;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>The forgiving XML parser meets hostile text: in XMP profiles and in colour decision lists.</summary>
public class XmlTreeTests
{
    private const string Xmp = "<?xpacket?><x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF><rdf:Description a=\"1\"><tiff:Make>A &amp; B&#65;</tiff:Make>"
        + "<dc:title><rdf:Alt><rdf:li xml:lang='x'>T</rdf:li></rdf:Alt></dc:title><!-- c --><![CDATA[x]]></rdf:Description></rdf:RDF></x:xmpmeta>";

    private const string Cdl = "<ColorCorrectionCollection><ColorCorrection id=\"a\"><SOPNode><Slope>0.9 1.2 0.5</Slope><Offset>0.4 -0.5 0.6</Offset>"
        + "<Power>1.0 0.8 1.5</Power></SOPNode><SATNode><Saturation>0.85</Saturation></SATNode></ColorCorrection></ColorCorrectionCollection>";

    private static void Load(byte[] profile)
    {
        ImageAttributes a = new();
        a.Profiles["xmp"] = profile;
        XmpProfile.Load(a);
    }

    [Theory]
    [InlineData(Xmp)]
    [InlineData(Cdl)]
    public void MutatedAndCutTextIsReadOrRefused(string text)
    {
        byte[] good = Encoding.UTF8.GetBytes(text);
        for (int n = 0; n <= good.Length; n++) Load(good[..n]);
        Random random = new(5);
        for (int i = 0; i < 20_000; i++)
        {
            byte[] bad = [.. good];
            for (int k = random.Next(1, 5); k > 0; k--) bad[random.Next(bad.Length)] = i % 2 == 0 ? (byte)random.Next(256) : (byte)"<>/&;\"'=![]-?"[random.Next(13)];
            Load(bad);
        }
    }

    [Theory]
    [InlineData("<a>", "")]
    [InlineData("<a/>", "")]
    [InlineData("<a b='", "")]
    [InlineData("&lt;", "")]
    [InlineData("&", "")]
    [InlineData("<!--", "")]
    [InlineData("<![CDATA[", "")]
    [InlineData("<!DOCTYPE x [", "<!ENTITY a \"&a;&a;\">")]
    [InlineData("<?x", " ")]
    [InlineData("<a b=\"1\" c=\"&#1;\">", "x</a>")]
    public void RepeatedTextTakesLinearTime(string piece, string rest)
    {
        StringBuilder text = new("<rdf:RDF><rdf:Description>");
        for (int i = 0; text.Length < 2_000_000; i++) text.Append(piece).Append(rest);
        Stopwatch clock = Stopwatch.StartNew();
        Load(Encoding.UTF8.GetBytes(text.ToString()));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{clock.Elapsed}");
    }

    [Fact]
    public void WhatComesBeforeTheMistakeCounts()
    {
        ImageAttributes a = new();
        a.Profiles["xmp"] = Encoding.UTF8.GetBytes(Xmp[..Xmp.IndexOf("</rdf:Alt>", StringComparison.Ordinal)]);
        Assert.StartsWith("ParseError", XmpProfile.Load(a));
        Assert.Equal("A & BA", a.Properties["tiff:Make"]);
    }

    [Fact]
    public void EntitiesAreNotExpanded()
    {
        ImageAttributes a = new();
        a.Profiles["xmp"] = "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/hostname\">]><rdf:RDF><rdf:Description><tiff:Make>&e;</tiff:Make></rdf:Description></rdf:RDF>"u8.ToArray();
        XmpProfile.Load(a);
        Assert.Equal("&e;", a.Properties.GetValueOrDefault("tiff:Make"));
    }
}
