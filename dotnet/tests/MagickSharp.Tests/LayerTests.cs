using ImageMagick;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Checks of layer methods and colour keying that case files cannot express yet.</summary>
public class LayerTests
{
    private const string Input = "photo:40x30:rgba+flat:20x15:rgba+photo:12x12:rgba+noise:9x20:rgba";
    private static readonly string[] Places = ["", "+5+6", "+30+20", "-3-4"];

    [Theory]
    [MemberData(nameof(Methods))]
    public void AnimationMatches(string method, string dispose)
    {
        DisposeMethod[] disposals = [.. dispose.Split(',').Select(Enum.Parse<DisposeMethod>)];
        List<Image> frames = TestImages.Load(Input);
        List<string> tokens = [];
        for (int i = 0; i < frames.Count; i++)
        {
            frames[i].Attributes.Dispose = disposals[i];
            frames[i].Attributes.Delay = i == 1 ? 0 : 10;
            tokens.AddRange(["(", "-clone", $"{i}", "-set", "dispose", $"{disposals[i]}", "-set", "delay", i == 1 ? "0" : "10"]);
            if (i > 0)
            {
                frames[i] = CommandLine.Apply([frames[i]], ["-repage", Places[i]]).Single();
                tokens.AddRange(["-repage", Places[i]]);
            }
            tokens.Add(")");
        }
        tokens.AddRange(["-delete", "0-3"]);
        if (method.StartsWith("optimize", StringComparison.Ordinal))
        {
            frames = ImageLayers.Coalesce(frames);
            tokens.AddRange(["-layers", "coalesce"]);
        }
        tokens.AddRange(["-layers", method]);
        IReadOnlyList<Image> actual = method switch
        {
            "coalesce" => ImageLayers.Coalesce(frames),
            "dispose" => ImageLayers.DisposeFrames(frames),
            "remove-zero" => ImageLayers.RemoveZeroDelay(frames),
            "remove-dups" => ImageLayers.RemoveDuplicates(frames),
            "optimize-frame" => ImageLayers.OptimizeFrames(frames, false),
            "optimize-plus" => ImageLayers.OptimizeFrames(frames, true),
            _ => throw new ArgumentException(method),
        };
        if (method is "coalesce" or "dispose") Assert.Equal([10, 0, 10, 10], actual.Select(i => i.Attributes.Delay));
        Difference difference = Comparison.Compare(actual, RunOriginal(Input, tokens));
        Assert.True(difference.Max <= 1, difference.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void LayerCompositeMatches(int destinations)
    {
        List<Image> images = TestImages.Load(Input);
        // The original separates the two lists by a "null:" image.
        List<string> tokens = ["null:", "(", "-clone", $"{destinations}-3", ")", "-delete", $"{destinations}-3", "-geometry", "+3-4", "-compose", "Over", "-layers", "composite"];
        List<Image> actual = ImageLayers.Composite(images[..destinations], ComposeOperator.Over, images[destinations..], 3, -4);
        Difference difference = Comparison.Compare(actual, RunOriginal(Input, tokens));
        Assert.True(difference.Max <= 1, difference.ToString());
    }

    public static TheoryData<string, string> Methods()
    {
        TheoryData<string, string> data = [];
        foreach (string method in (string[])["coalesce", "dispose", "remove-zero", "remove-dups", "optimize-frame", "optimize-plus"])
            foreach (string dispose in (string[])["None,None,None,None", "Background,Background,Background,Background",
                "Previous,Previous,Previous,Previous", "None,Background,Previous,None", "None,Previous,Background,Undefined",
                "Undefined,Previous,None,Background"])
                data.Add(method, dispose);
        return data;
    }

    private static List<Image> RunOriginal(string input, IEnumerable<string> tokens)
    {
        string file = Path.Combine(Paths.Artifacts, Path.GetRandomFileName() + ".msf");
        try
        {
            using Oracle oracle = new(1);
            oracle.Send(["run", TestImages.Materialize(input), file, .. tokens]);
            return MsfFile.Read(file);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransparentChromaAgreesWithMagickNet(bool invert)
    {
        using Image image = TestImages.Generate("photo:61x37:rgb");
        using MagickImage native = new();
        byte[] bytes = new byte[image.Pixels.Length * sizeof(float)];
        MsfFile.ToBytes(image.Pixels, bytes);
        native.ReadPixels(bytes, new PixelReadSettings(61, 37, StorageType.Quantum, PixelMapping.RGB));
        MagickColor low = new(10000, 20000, 5000), high = new(50000, 60000, 45000);
        if (invert) native.InverseTransparentChroma(low, high);
        else native.TransparentChroma(low, high);
        Painter.TransparentChroma(image, new(10000, 20000, 5000), new(50000, 60000, 45000), 0f, invert);
        using IPixelCollection<float> pixels = native.GetPixels();
        Assert.Equal(pixels.ToArray()!, image.Pixels.ToArray());
    }
}
