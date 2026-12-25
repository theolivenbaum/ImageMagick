using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Checks the numbers of <see cref="ImageComparison"/> against the original "magick compare".</summary>
public partial class ImageComparisonTests
{
    internal static readonly string Magick = Path.Combine(Path.GetDirectoryName(Paths.OracleExecutable)!, "install", "bin", "magick");

    public static TheoryData<Metric, string, string, string> Inputs()
    {
        TheoryData<Metric, string, string, string> data = [];
        foreach (Metric metric in Enum.GetValues<Metric>().Where(m => m != Metric.Undefined))
        {
            // Flat images have gray areas, whose hue after the blur of PHASH depends on the last bit of each sample.
            string other = metric == Metric.PHASH ? "near" : "flat";
            foreach (string kind in (string[])["rgb", "rgba", "gray", "graya", "cmyk"])
            {
                data.Add(metric, $"photo:61x43:{kind}", $"{other}:61x43:{kind}", "");
                data.Add(metric, $"photo:61x43:{kind}", $"near:61x43:{kind}", "");
                data.Add(metric, $"photo:61x43:{kind}", $"near:61x43:{kind}", "-fuzz 5%");
                data.Add(metric, $"photo:61x43:{kind}", $"photo:61x43:{kind}", "");
            }
            data.Add(metric, "photo:61x43:rgba", $"{other}:61x43:rgba", "-channel RA");
            data.Add(metric, "photo:61x43:rgb", $"{other}:61x43:rgb", "-channel GB -fuzz 10%");
            data.Add(metric, "photo:61x43:rgb", $"{other}:61x43:rgba", "");
            data.Add(metric, "photo:61x43:rgba", $"{other}:61x43:rgb", "");
            if (metric != Metric.PHASH) // The chroma of gray is constant, so that most of its moments are rounding noise.
            {
                data.Add(metric, "photo:61x43:rgb", $"{other}:61x43:gray", "");
                data.Add(metric, "photo:61x43:gray", $"{other}:61x43:rgb", "");
            }
            data.Add(metric, "photo:61x43:rgb", $"{other}:40x50:rgb", "");
            data.Add(metric, "photo:61x43:rgb", $"{other}:40x50:rgb", "-define compare:virtual-pixels=true");
            data.Add(metric, "photo:5x4:rgba", "noise:5x4:rgba", "");
        }
        data.Add(Metric.SSIM, "photo:61x43:rgb", "near:61x43:rgb", "-define compare:ssim-radius=2 -define compare:ssim-sigma=0.8 -define compare:ssim-k1=0.05");
        data.Add(Metric.SSIM, "photo:61x43:rgb", "near:61x43:rgb", "-define compare:ssim-radius=0 -define compare:ssim-k2=0");
        data.Add(Metric.PHASH, "photo:61x43:rgb", "near:61x43:rgb", "-define phash:normalize=true -define phash:colorspaces=sRGB,HCLp");
        return data;
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void DistortionMatches(Metric metric, string first, string second, string options)
    {
        using Image a = Load(first), b = Load(second);
        string[] tokens = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i += 2)
        {
            string value = tokens[i + 1];
            foreach (Image image in (Image[])[a, b])
            {
                if (tokens[i] == "-fuzz") image.Attributes.Fuzz = OptionParser.NumberOrPercent(value, Quantum.Range + 1.0);
                else if (tokens[i] == "-channel") image.Attributes.ChannelMask = OptionParser.Channels(value);
                else image.Attributes.Artifacts[value[..value.IndexOf('=')]] = value[(value.IndexOf('=') + 1)..];
            }
        }
        double actual;
        double[] channels;
        try
        {
            actual = ImageComparison.GetDistortion(a, b, metric);
            channels = ImageComparison.GetChannelDistortions(a, b, metric);
        }
        catch (NotSupportedException e)
        {
            Assert.Skip($"{metric} needs an operator that is not ported yet: {e.Message}");
            return;
        }
        // -channel only reaches both images when it follows them.
        string[] input = [.. Arguments(first, a), .. Arguments(second, b)];
        // The number in parentheses is the value itself; the one before is scaled for display.
        Match match = Parentheses().Match(Run(["compare", "-precision", "15", "-metric", metric.ToString(), .. input, .. tokens, "null:"]));
        AssertClose(Parse(match.Groups[1].Value), actual, metric);

        string report = Run(["compare", "-verbose", "-precision", "15", "-metric", metric.ToString(), .. input, .. tokens, "null:"]);
        string[] names = a.IsGray ? ["gray"] : a.ColorChannels == 4 ? ["cyan", "magenta", "yellow", "black"] : ["red", "green", "blue"];
        // The original stores distortions by sample offset but prints them by channel number. For alpha these agree in CMYK only;
        // elsewhere it is covered by the overall value.
        if (a.HasAlpha && a.ColorChannels == 4) names = [.. names, "alpha"];
        double scale = metric is Metric.AE or Metric.PDC
            ? options.Contains("virtual", StringComparison.Ordinal) ? Math.Max(a.Width, b.Width) * (double)Math.Max(a.Height, b.Height) : Math.Min(a.Width, b.Width) * (double)Math.Min(a.Height, b.Height) : 1.0;
        for (int c = 0; c < names.Length; c++)
        {
            Match line = Regex.Match(report, $@"^ +{names[c]}: (\S+)(?: \((\S+)\))?", RegexOptions.Multiline);
            if (!line.Success) continue; // MEPP and DPC print no channels.
            AssertClose(Parse(line.Groups[line.Groups[2].Success ? 2 : 1].Value) / scale, channels[c], metric);
        }
    }

    public static TheoryData<Metric, string, string, string> Searches()
    {
        TheoryData<Metric, string, string, string> data = [];
        foreach (Metric metric in Enum.GetValues<Metric>().Where(m => m != Metric.Undefined))
        {
            foreach (string kind in (string[])["rgb", "rgba", "gray", "graya", "cmyk"])
            {
                // The chroma of gray is constant, so that most of its moments are rounding noise; so small a crop with alpha shows it.
                if ((metric, kind) == (Metric.PHASH, "graya")) continue;
                data.Add(metric, $"photo:23x19:{kind}", $"near:12x11:{kind}", "");
            }
            data.Add(metric, "photo:23x19:rgb", "near:12x11:rgb", "-define compare:subimage-overlap=0");
        }
        foreach (Metric metric in (Metric[])[Metric.NCC, Metric.DPC, Metric.PSNR, Metric.RMSE])
        {
            data.Add(metric, "photo:61x43:rgb", "flat:9x20:rgb", "");
            data.Add(metric, "flat:61x43:rgba", "photo:9x20:rgba", "");
            data.Add(metric, "photo:61x43:gray", "photo:7x6:rgb", "");
            data.Add(metric, "photo:61x43:rgb", "photo:7x6:gray", "");
            data.Add(metric, "photo:30x20:rgb", "noise:1x1:rgb", "");
        }
        return data;
    }

    /// <summary>The whole map and the best place, against "magick compare -subimage-search".</summary>
    [Theory]
    [MemberData(nameof(Searches))]
    public void SearchMatches(Metric metric, string first, string second, string options)
    {
        using Image a = Load(first), b = Load(second);
        string[] tokens = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i += 2)
            foreach (Image image in (Image[])[a, b]) image.Attributes.Artifacts[tokens[i + 1].Split('=')[0]] = tokens[i + 1].Split('=')[1];
        using Image map = ImageComparison.Search(a, b, metric, out Rect offset, out double similarity)!;

        string output = Path.Combine(Paths.Artifacts, "compare", Path.GetRandomFileName() + ".miff");
        try
        {
            string report = Run(["compare", "-precision", "15", "-subimage-search", "-metric", metric.ToString(), .. tokens,
                .. Arguments(first, a), .. Arguments(second, b), "-define", "quantum:format=floating-point", "-depth", "64", output]);
            Match found = Regex.Match(report, @"@ (\S+),(\S+) \[(\S+)\]");
            Assert.True(found.Success, report);
            AssertClose(Parse(found.Groups[3].Value), similarity, metric);
            List<Image> images = ImageFile.Read(File.ReadAllBytes(output));
            Image expected = images[^1];
            Assert.Equal((expected.Width, expected.Height, true), (map.Width, map.Height, expected.IsGray));
            for (int y = 0; y < map.Height; y++)
                for (int x = 0; x < map.Width; x++)
                {
                    float e = expected.Row(y)[x], v = map.Row(y)[x];
                    // Hashes amplify the rounding of moments; see AssertClose.
                    float tolerance = metric == Metric.PHASH ? Math.Max(1f, 1e-4f * Math.Abs(e)) : 1f;
                    Assert.True(e == v || Math.Abs(e - v) <= tolerance, $"({x},{y}): expected {e}, got {v}");
                }
            Assert.Equal((Parse(found.Groups[1].Value), Parse(found.Groups[2].Value)), ((double)offset.X, (double)offset.Y));
            foreach (Image image in images) image.Dispose();
        }
        finally { File.Delete(output); }
    }

    /// <summary>The place where -similarity-threshold ends the search, against the original on one thread.</summary>
    [Theory]
    [InlineData(Metric.NCC, 0.2)]
    [InlineData(Metric.NCC, 0.6)]
    [InlineData(Metric.DPC, 0.95)]
    [InlineData(Metric.PSNR, 0.15)]
    [InlineData(Metric.SSIM, 0.3)]
    [InlineData(Metric.PHASE, 0.01)]
    [InlineData(Metric.RMSE, 0.25)]
    [InlineData(Metric.MSE, 0.05)]
    [InlineData(Metric.MAE, 0.2)]
    [InlineData(Metric.PAE, 0.6)]
    [InlineData(Metric.PDC, 0.99)]
    [InlineData(Metric.DSSIM, 0.3)]
    [InlineData(Metric.NCC, 2.0)]
    [InlineData(Metric.MAE, 0.0)]
    public void SearchStopsEarly(Metric metric, double threshold)
    {
        const string first = "photo:41x33:rgb", second = "near:14x12:rgb";
        using Image a = Load(first), b = Load(second);
        using Image map = ImageComparison.Search(a, b, metric, out Rect offset, out double similarity, threshold)!;
        string report = Run(["compare", "-precision", "15", "-subimage-search", "-similarity-threshold", threshold.ToString(CultureInfo.InvariantCulture),
            "-metric", metric.ToString(), .. Arguments(first, a), .. Arguments(second, b), "null:"]);
        Match found = Regex.Match(report, @"@ (\S+),(\S+) \[(\S+)\]");
        Assert.True(found.Success, report);
        AssertClose(Parse(found.Groups[3].Value), similarity, metric);
        Assert.Equal((Parse(found.Groups[1].Value), Parse(found.Groups[2].Value)), ((double)offset.X, (double)offset.Y));
    }

    private static void AssertClose(double expected, double actual, Metric metric)
    {
        // Single-precision edge images limit PHASE. The hashes of PHASH are logarithms of tiny differences of moments, which
        // amplify rounding in the blur and the conversions.
        double tolerance = metric switch { Metric.PHASH => 1e-4, Metric.PHASE => 1e-7, _ => 1e-9 };
        Assert.True(Math.Abs(expected - actual) <= tolerance * Math.Max(1.0, Math.Abs(expected)), $"expected {expected:R}, got {actual:R}");
    }

    [Fact]
    public void EqualityIgnoresFuzz()
    {
        using Image a = Load("photo:20x10:rgb"), b = Load("photo:20x10:rgb");
        Assert.True(ImageComparison.AreEqual(a, b));
        b.MutableRow(9)[^1] += 1;
        a.Attributes.Fuzz = b.Attributes.Fuzz = 1000;
        Assert.False(ImageComparison.AreEqual(a, b));
        Assert.Equal(0.0, ImageComparison.GetDistortion(a, b, Metric.PDC));
    }

    /// <summary>Loads a test image rounded to 16 bits, so that both sides see exactly the same samples.</summary>
    private static Image Load(string spec)
    {
        bool near = spec.StartsWith("near", StringComparison.Ordinal);
        Image image = TestImages.Generate(near ? "photo" + spec[4..] : spec);
        Span<float> samples = image.MutablePixels;
        for (int i = 0; i < samples.Length; i++)
        {
            if (near) samples[i] *= i % 7 == 0 ? 0.8f : 1.0f - i % 5 * 0.01f;
            samples[i] = MathF.Round(Math.Clamp(samples[i], 0f, Quantum.Range));
        }
        return image;
    }

    private static string[] Arguments(string spec, Image image)
    {
        string kind = spec.Split(':')[2];
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Paths.Artifacts, "compare")).FullName,
            spec.Replace(':', '_') + "." + kind);
        byte[] bytes = new byte[image.Pixels.Length * 2];
        for (int i = 0; i < image.Pixels.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * i), (ushort)image.Pixels[i]);
        string temporary = Path.GetRandomFileName();
        temporary = Path.Combine(Path.GetDirectoryName(path)!, temporary);
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
        return ["(", "-size", $"{image.Width}x{image.Height}", "-depth", "16", $"{kind}:{path}", ")"];
    }

    private static string Run(string[] arguments)
    {
        ProcessStartInfo info = new(Magick, arguments) { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["MAGICK_THREAD_LIMIT"] = "1";
        Paths.LimitDisk(info);
        using Process process = Process.Start(info)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return error.Result + output;
    }

    private static double Parse(string text) => text switch
    {
        "inf" => double.PositiveInfinity,
        "nan" or "-nan" => double.NaN,
        _ => double.Parse(text, CultureInfo.InvariantCulture),
    };

    [GeneratedRegex(@"\(([^,)]+)[,)]")]
    private static partial Regex Parentheses();
}
