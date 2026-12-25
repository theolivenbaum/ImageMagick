using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>-stereo and -stegano exist only in the original's composite utility, which the harness does not drive.</summary>
public class CompositeUtilityTests
{
    [Theory]
    [InlineData("photo:61x47:rgb", "noise:61x47:rgb", 0, 0)]
    [InlineData("photo:61x47:rgb", "noise:61x47:rgb", 7, 3)]
    [InlineData("photo:61x47:rgba", "noise:61x47:rgb", -5, 2)]
    [InlineData("photo:61x47:gray", "noise:61x47:rgb", 4, -9)]
    public void StereoMatches(string left, string right, int x, int y)
    {
        string offset = $"{(x < 0 ? "" : "+")}{x}{(y < 0 ? "" : "+")}{y}";
        Check(left, right, ["-stereo", offset], (a, b) => TwoImageEffects.Stereo(a, b, x, y));
    }

    [Theory]
    [InlineData("photo:61x47:rgb", "noise:20x10:gray", 1)]
    [InlineData("photo:61x47:rgb", "photo:31x33:rgb", 8)]
    [InlineData("photo:40x90:rgba", "photo:50x21:rgb", 100)]
    [InlineData("photo:61x47:gray", "photo:31x33:rgb", 3)]
    public void SteganoMatches(string image, string watermark, int offset)
        => Check(image, watermark, ["-stegano", offset.ToString()], (a, b) => TwoImageEffects.Stegano(a, b, offset));

    private static void Check(string first, string second, string[] options, Func<Image, Image, Image> run)
    {
        using Image a = Integers(first), b = Integers(second);
        string directory = Directory.CreateTempSubdirectory("msharp-").FullName;
        try
        {
            string pa = Path.Combine(directory, "a.miff"), pb = Path.Combine(directory, "b.miff"), result = Path.Combine(directory, "r.miff");
            ImageFile.WriteFile([a], pa);
            ImageFile.WriteFile([b], pb);
            string home = Environment.GetEnvironmentVariable("IMREF_HOME") ?? "/opt/im-ref";
            ProcessStartInfo info = new(Path.Combine(home, "install/bin/composite"), [.. options, pb, pa, "-depth", "16", result]);
            info.Environment["MAGICK_DISK_LIMIT"] = "2GiB";
            using Process p = Process.Start(info)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            using Image actual = run(a, b), expected = ImageFile.ReadFile(result)[0];
            if (options[0] == "-stereo" && actual.HasAlpha)
            {
                // The original leaves the alpha of a stereo image unset (uninitialised memory); we keep the left image's.
                actual.RemoveAlphaChannel();
                expected.RemoveAlphaChannel();
            }
            Difference d = Comparison.Compare([actual], [expected]);
            Assert.True(d.Mismatch is null && d.Max == 0, d.ToString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>A test image with whole samples, which 16-bit files store exactly.</summary>
    private static Image Integers(string spec)
    {
        Image image = TestImages.Load(spec)[0];
        foreach (ref float v in image.MutablePixels) v = MathF.Round(Math.Clamp(v, 0f, Quantum.Range));
        image.Attributes.Depth = 16;
        image.Attributes.Page = new(0, 0, image.Width, image.Height);
        return image;
    }
}
