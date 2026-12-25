using System.Diagnostics;
using System.Globalization;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

public class FxTests
{
    /// <summary>
    /// GCC 13 -O3 miscompiles for() and do() in the reference (it follows the source at -O2), so they cannot be compared with
    /// it. Their meaning is that of a while loop, which is validated in tests/cases/fx.txt.
    /// </summary>
    [Theory]
    [InlineData("aa=0; for(kk=0,kk<5,aa+=p[kk-2,0];kk++); aa/5", "aa=0; kk=0; while(kk<5,aa+=p[kk-2,0];kk++); aa/5")]
    [InlineData("aa=0; kk=0; do(kk<3,aa+=u*0.2;kk++); aa", "aa=u*0.2; kk=1; while(kk<3,aa+=u*0.2;kk++); aa")]
    [InlineData("aa=0; kk=9; do(kk<3,aa+=u*0.2;kk++); aa", "aa=u*0.2; aa")]
    [InlineData("aa=0; for(kk=9,kk<3,aa+=u;kk++); aa+g", "g")]
    public void LoopsMatchWhile(string loop, string equivalent)
    {
        using Image image = TestImages.Load("photo:41x23:rgb")[0];
        using Image a = new FxExpression([image], 0, loop).Apply(), b = new FxExpression([image], 0, equivalent).Apply();
        Assert.True(a.Pixels.SequenceEqual(b.Pixels));
    }

    /// <summary>%[fx:...] of the original against <see cref="FxExpression.Evaluate(IReadOnlyList{Image}, int, string, MagickSettings, FxPropertyLookup)"/>.</summary>
    [Fact]
    public void EscapesMatch()
    {
        string[] expressions =
        [
            "w", "h", "w/h", "n+t", "mean", "mean.r", "mean.b", "standard_deviation", "maxima.g-minima.g", "kurtosis", "skewness.r",
            "median", "u", "u.g", "p{3,4}", "p{3,4}.b", "p{3.5,4.25}.g", "intensity", "hue", "luma", "v.mean", "v.p{1,2}.g", "u[-1].mean.g",
            "pi*2", "1/3", "2^10", "7%4", "10&6", "atan2(1,2)", "hypot(3,4)", "w>h?1:2", "aa=3;aa*aa", "0x1F", "3k", "QuantumRange",
            "page.width", "depth", "erf(0.3)", "j0(2.5)", "j1(2.5)", "airy(1.5)", "gcd(12,18)", "s.w", "z",
        ];
        using Image a = TestImages.Load("photo:41x23:rgb")[0], b = TestImages.Load("noise:20x10:rgb")[0];
        foreach (Image i in (Image[])[a, b])
        {
            foreach (ref float v in i.MutablePixels) v = MathF.Round(Math.Clamp(v, 0f, Quantum.Range));
            i.Attributes.Depth = 16;
            i.Attributes.Page = new(0, 0, i.Width, i.Height);
        }
        string directory = Directory.CreateTempSubdirectory("msharp-").FullName;
        try
        {
            string pa = Path.Combine(directory, "a.miff"), pb = Path.Combine(directory, "b.miff");
            ImageFile.WriteFile([a], pa);
            ImageFile.WriteFile([b], pb);
            using Image ra = ImageFile.ReadFile(pa)[0], rb = ImageFile.ReadFile(pb)[0];
            string home = Environment.GetEnvironmentVariable("IMREF_HOME") ?? "/opt/im-ref";
            ProcessStartInfo info = new(Path.Combine(home, "install/bin/magick")) { RedirectStandardOutput = true };
            info.Environment["MAGICK_DISK_LIMIT"] = "2GiB";
            foreach (string s in (string[])[pa, pb, "-precision", "12", "-format", string.Concat(expressions.Select(e => $"%[fx:{e}]\n")), "info:"])
                info.ArgumentList.Add(s);
            using Process p = Process.Start(info)!;
            string[] output = p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            Assert.Equal(2 * expressions.Length, output.Length);
            for (int k = 0; k < output.Length; k++)
            {
                string e = expressions[k % expressions.Length];
                double expected = double.Parse(output[k], CultureInfo.InvariantCulture);
                double actual = FxExpression.Evaluate([ra, rb], k / expressions.Length, e);
                // Relative 1e-9: the original accumulates in 80 bits and prints 12 digits.
                Assert.True(Math.Abs(actual - expected) <= 1e-9 * Math.Max(1.0, Math.Abs(expected)), $"image {k / expressions.Length} {e}: {actual}, expected {expected}");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("u/0")]
    [InlineData("u+")]
    [InlineData("(u")]
    [InlineData("nosuchname")]
    [InlineData("sin(")]
    [InlineData("u[5]")]
    [InlineData("5%0")]
    [InlineData("1<<200")]
    [InlineData("u.nosuch")]
    [InlineData("if(1,2)")]
    public void BadExpressionsThrow(string text)
    {
        using Image image = new(3, 2);
        Assert.Throws<MagickException>(() => new FxExpression([image], 0, text).Apply().Dispose());
    }

    [Fact]
    public void DeepNestingThrows()
    {
        using Image image = new(3, 2);
        Assert.Throws<MagickException>(() => new FxExpression([image], 0, new string('(', 100000) + "u").Apply());
    }
}
