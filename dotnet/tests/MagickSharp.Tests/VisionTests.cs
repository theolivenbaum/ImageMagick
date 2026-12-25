using System.Diagnostics;
using System.Globalization;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>What -connected-components, -segment and -features print, against the original's magick program.</summary>
public class VisionTests
{
    [Theory]
    [InlineData("photo:61x47:rgb", "-posterize 3 -define connected-components:verbose=true -connected-components 8")]
    [InlineData("photo:61x47:rgb", "-define connected-components:verbose=true -connected-components 4")]
    [InlineData("photo:61x47:gray", "-posterize 3 -define connected-components:verbose=true -define connected-components:area-threshold=20 -connected-components 8")]
    [InlineData("photo:61x47:rgba", "-posterize 2 -define connected-components:verbose=true -define connected-components:exclude-header=true -connected-components 4")]
    [InlineData("photo:61x47:cmyk", "-posterize 2 -define connected-components:verbose=true -define connected-components:sort=x -define connected-components:exclude-ids=true -connected-components 4")]
    [InlineData("photo:61x47:rgb", "-colorspace HSL -posterize 3 -define connected-components:verbose=true -define connected-components:sort=height -define connected-components:sort-order=decreasing -connected-components 4")]
    [InlineData("photo:61x47:rgb", "-colorspace Lab -posterize 3 -define connected-components:verbose=true -define connected-components:sort=area -connected-components 4")]
    [InlineData("photo:61x47:rgb", "-posterize 3 -precision 10 -define connected-components:verbose=true -define connected-components:perimeter-threshold=4 -define connected-components:circularity-threshold=0 -define connected-components:diameter-threshold=2 -define connected-components:major-axis-threshold=0 -define connected-components:minor-axis-threshold=0 -define connected-components:eccentricity-threshold=0 -define connected-components:angle-threshold=0 -connected-components 8")]
    public void ListingMatches(string input, string arguments)
    {
        string[] tokens = arguments.Split(' ');
        Compare(input, [.. tokens], static output => output, path =>
        {
            using Image own = CommandLine.Apply(ImageFile.ReadFile(path), tokens.AsSpan(0, tokens.Length - 2))[0];
            using StringWriter actual = new();
            ConnectedComponents.Apply(own, int.Parse(tokens[^1]), actual, arguments.Contains("-precision") ? 10 : 6);
            return actual.ToString();
        });
    }

    [Theory]
    [InlineData("photo:61x47:rgb", "-posterize 12", 1)]
    [InlineData("photo:61x47:rgba", "-posterize 6", 3)]
    [InlineData("photo:61x47:cmyk", "-posterize 9", 2)]
    [InlineData("noise:61x47:gray", "-posterize 20", 5)]
    [InlineData("photo:61x47:rgb", "-colorspace HSL -posterize 5", 1)]
    [InlineData("photo:61x47:graya", "-posterize 7 -channel G", 1)]
    [InlineData("flat:9x7:rgb", "-posterize 7", 2)]
    public void FeaturesMatch(string input, string arguments, int distance)
        => Compare(input, [.. arguments.Split(' '), "-verbose", "-define", $"identify:features={distance}", "-identify"], static output =>
        {
            int start = output.IndexOf("  Channel features", StringComparison.Ordinal);
            Assert.True(start >= 0, output);
            string[] lines = output[start..].Split('\n');
            return string.Concat(lines.Take(1 + lines.Skip(1).TakeWhile(static l => l.StartsWith("    ")).Count()).Select(static l => l + "\n"));
        }, path =>
        {
            using Image own = CommandLine.Apply(ImageFile.ReadFile(path), arguments.Split(' '))[0];
            return ImageFeatures.Describe(own, distance);
        });

    [Theory]
    [InlineData("photo:61x47:rgb", "1x1.5")]
    [InlineData("noise:61x47:gray", "0.5x1")]
    [InlineData("photo:61x47:rgba", "100x1")]
    public void SegmentReportMatches(string input, string geometry)
        => Compare(input, ["-verbose", "-segment", geometry, "+verbose"], static output => output, path =>
        {
            using Image own = ImageFile.ReadFile(path)[0];
            string[] parts = geometry.Split('x');
            using StringWriter actual = new();
            Segmentation.Apply(own, double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture), actual);
            return actual.ToString();
        });

    private static void Compare(string input, string[] arguments, Func<string, string> select, Func<string, string> run)
    {
        string directory = Directory.CreateTempSubdirectory("msharp-").FullName;
        try
        {
            string path = Path.Combine(directory, "a.miff");
            using (Image image = TestImages.Load(input)[0])
            {
                foreach (ref float v in image.MutablePixels) v = MathF.Round(Math.Clamp(v, 0f, Quantum.Range));
                image.Attributes.Depth = 16;
                ImageFile.WriteFile([image], path);
            }
            string home = Environment.GetEnvironmentVariable("IMREF_HOME") ?? "/opt/im-ref";
            ProcessStartInfo info = new(Path.Combine(home, "install/bin/magick"), [path, .. arguments, "null:"]) { RedirectStandardOutput = true };
            info.Environment["MAGICK_DISK_LIMIT"] = "2GiB";
            using Process p = Process.Start(info)!;
            string expected = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            Assert.NotEmpty(expected);

            Assert.Equal(select(expected), run(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void TooManyObjectsThrow()
        => Assert.Throws<MagickException>(() => CommandLine.Apply(TestImages.Load("noise:400x300:rgb"), ["-connected-components", "4"]));

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(100000.5, "100000")]
    [InlineData(1234567.0, "1.23457e+06")]
    [InlineData(0.00001234, "1.234e-05")]
    [InlineData(0.0001234, "0.0001234")]
    [InlineData(-999999.9, "-1e+06")]
    [InlineData(65535.0, "65535")]
    public void GeneralFormatMatchesC(double value, string expected) => Assert.Equal(expected, CFormat.G(value));

    [Theory]
    [InlineData(0.25, "0.2")]
    [InlineData(0.75, "0.8")]
    [InlineData(0.15, "0.1")]
    [InlineData(2.05, "2.0")]
    [InlineData(-3.25, "-3.2")]
    public void FixedFormatMatchesC(double value, string expected) => Assert.Equal(expected, CFormat.Fixed(value, 1));
}
