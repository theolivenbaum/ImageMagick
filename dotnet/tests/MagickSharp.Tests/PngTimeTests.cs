using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>PNG files get the time of writing exactly when the original adds it, which depends on whether the pixels have changed.</summary>
public class PngTimeTests
{
    [Theory]
    [InlineData("photo:33x21:rgb", "")]
    [InlineData("photo:33x21:rgb", "-negate")]
    [InlineData("photo:33x21:rgb", "-negate -strip")]
    [InlineData("photo:33x21:rgb", "-negate +set date:modify")]
    [InlineData("photo:33x21:rgb", "-negate -set date:modify nonsense")]
    [InlineData("photo:33x21:rgb", "-define png:tIME=2020-01-01T01:01:01Z")]
    [InlineData("photo:33x21:rgb", "-define png:tIME=2020-01-01")]
    [InlineData("photo:33x21:rgb", "-set png:tIME 2020-01-01T01:01:01Z")]
    [InlineData("photo:33x21:rgb", "-crop 10x10+0+0 +repage")]
    [InlineData("photo:33x21:rgb", "-set colorspace gray")]
    [InlineData("photo:33x21:rgb", "-set comment x")]
    [InlineData("photo:33x21:rgb", "-colors 5")]
    [InlineData("photo:33x21:rgba", "-alpha off")]
    [InlineData("photo:33x21:cmyk", "")]
    [InlineData("flat:33x21:rgb", "")]
    [InlineData("photo:33x21:gray", "")]
    [InlineData("noise:77x55:rgb", "-type truecolor")]
    [InlineData("photo:33x21:rgb", "-delete 0 xc:red")]
    [InlineData("photo:33x21:rgb", "-delete 0 rose:")]
    public void IsWrittenLikeTheOriginals(string input, string options)
    {
        string folder = Directory.CreateTempSubdirectory("msharp-").FullName;
        try
        {
            string source = Path.Combine(folder, "in.miff"), theirs = Path.Combine(folder, "theirs.png"), ours = Path.Combine(folder, "ours.png");
            using (FileStream f = File.Create(source))
            {
                using PooledBufferWriter w = new();
                ImageFile.Write(TestImages.Load(input), w, "MIFF", new());
                f.Write(w.WrittenSpan);
            }
            string[] arguments = [source, .. TestCase.Tokenize(options)];
            using (Process p = Process.Start(new ProcessStartInfo(Paths.MagickExecutable, [.. arguments, theirs]) { UseShellExecute = false })!) p.WaitForExit();
            CommandLine.Main([.. arguments, ours], Stream.Null, TextWriter.Null);
            Assert.Equal(HasTime(theirs), HasTime(ours));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static bool HasTime(string file) => File.ReadAllBytes(file).AsSpan().IndexOf("tIME"u8) >= 0;
}
