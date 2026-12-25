using System.Diagnostics;
using System.Text;
using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Scripts are hostile input: what they name is opened as in the original, but the XML around it opens nothing.</summary>
[Collection(typeof(MeasuresAllocations))]
public class MslTests
{
    /// <summary>A script that touches no files.</summary>
    internal static readonly byte[] Script = Encoding.UTF8.GetBytes("""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE msl [<!ENTITY a "text"><!ENTITY b "<flip/>&a;">]>
        <msl><!-- a --><group><image id="top" background="red"><read filename="rose:"/></image><image size="20x10" color="#abc">
        <blur sigma="1"/><border geometry="3x2" fill="blue"/>&b;<comment>&lt;%w&gt; <![CDATA[ & ]]></comment>
        <composite image="top" geometry="+3+4" compose="multiply"/><crop geometry="12x9+1+1"/><rotate degrees="90"/>
        <resize geometry="50%"/><quantize colors="4"/><modulate factor="90,120"/></image></group><?pi x?></msl>
        """);

    private static (List<Image> Images, string Output) Run(string script)
    {
        using MemoryStream output = new();
        MagickSettings settings = new() { StandardOutput = output };
        List<Image> images = ImageFile.Read(Encoding.UTF8.GetBytes(script), "MSL", settings);
        return (images, Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void ScriptOfSeedIsValid() => Assert.Single(ImageFile.Read(Script, "MSL", new()));

    [Theory]
    [InlineData("<!DOCTYPE msl [<!ENTITY a SYSTEM \"FILE\">]><msl>&a;<print output=\"z\"/></msl>", "z")]
    [InlineData("<!DOCTYPE msl SYSTEM \"FILE\"><msl><print output=\"z\"/></msl>", "z")]
    [InlineData("<!DOCTYPE msl [<!ENTITY % p SYSTEM \"FILE\"> %p; ]><msl><print output=\"z\"/></msl>", "z")]
    public void ExternalEntitiesAreNotLoaded(string script, string expected)
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "secret");
            (List<Image> images, string output) = Run(script.Replace("FILE", file));
            foreach (Image i in images) i.Dispose();
            Assert.Equal(expected, output);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void EntityBombIsRefused()
    {
        StringBuilder s = new("<!DOCTYPE msl [<!ENTITY e0 \"0123456789\">");
        for (int i = 1; i < 30; i++) s.Append($"<!ENTITY e{i} \"&e{i - 1};&e{i - 1};&e{i - 1};&e{i - 1};&e{i - 1};&e{i - 1};&e{i - 1};&e{i - 1};\">");
        s.Append("]>");
        foreach (string body in (string[])["<msl><comment>&e29;</comment></msl>", "<msl a=\"&e29;\"/>"])
        {
            Stopwatch w = Stopwatch.StartNew();
            Assert.ThrowsAny<MagickException>(() => Run(s + body));
            Assert.True(w.Elapsed.TotalSeconds < 10);
        }
    }

    [Theory]
    [InlineData("<image>")]
    [InlineData("<group>")]
    [InlineData("<flip>")]
    public void DeepNestingEnds(string element)
        => Assert.ThrowsAny<MagickException>(() => Run("<msl>" + string.Concat(Enumerable.Repeat(element, 200_000))));

    [Fact]
    public void ScriptThatReadsItselfEnds()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, $"<msl><image><read filename=\"msl:{file}\"/><read filename=\"msl:{file}\"/></image></msl>");
            Stopwatch w = Stopwatch.StartNew();
            try { foreach (Image i in ImageFile.ReadFile("msl:" + file)) i.Dispose(); }
            catch (MagickException) { }
            Assert.True(w.Elapsed.TotalSeconds < 10);
        }
        finally { File.Delete(file); }
    }
}
