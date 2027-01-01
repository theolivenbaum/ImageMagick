using System.Diagnostics;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Runs magick-sharp as it is delivered, without the HEVC codec, and with the codec's library put next to it.</summary>
public sealed class CommandLineToolTests : IDisposable
{
    private const string Codec = "MagickSharp.Hevc.dll";
    private readonly string _directory = Directory.CreateTempSubdirectory("magick-sharp-").FullName;

    public CommandLineToolTests()
    {
        // tests/MagickSharp.Tests/bin/CONFIGURATION/net11.0
        string[] parts = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
        string built = Path.Combine(Paths.Root, "src/MagickSharp.Cli/bin", parts[^2], parts[^1]);
        foreach (string file in Directory.EnumerateFiles(built)) File.Copy(file, Path.Combine(_directory, Path.GetFileName(file)));
        // Built with IncludeHevc=true, perhaps; the default is what is tested.
        File.Delete(Path.Combine(_directory, Codec));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void AddCodec() => File.Copy(Path.Combine(AppContext.BaseDirectory, Codec), Path.Combine(_directory, Codec));

    private (int Exit, string Errors) Run(params string[] arguments)
    {
        (int exit, _, string errors) = RunWithOutput(arguments);
        return (exit, errors);
    }

    private (int Exit, string Output, string Errors) RunWithOutput(params string[] arguments)
    {
        ProcessStartInfo start = new("dotnet", [Path.Combine(_directory, "magick-sharp.dll"), .. arguments])
        {
            WorkingDirectory = _directory, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        string errors = process.StandardError.ReadToEnd();
        string text = output.GetAwaiter().GetResult();
        process.WaitForExit();
        return (process.ExitCode, text, errors);
    }

    [Theory]
    [InlineData("-extent", "200000x200000")]
    [InlineData("-sample", "100000x100000!")]
    [InlineData("-scale", "60000x60000!")]
    [InlineData("-splice", "200000x200000")]
    [InlineData("-frame", "100000x100000")]
    [InlineData("-border", "1e30")]
    [InlineData("-border", "3e9x1")]
    [InlineData("-adaptive-resize", "90000x90000!")]
    [InlineData("-resize", "2000000000x2000000000!")]
    [InlineData("-distort", "Resize", "90000x90000!")]
    [InlineData("-page", "900000x900000", "-coalesce")]
    public void SizesBeyondMemoryAreAnError(params string[] arguments)
    {
        foreach (string[] program in (string[][])[[], ["convert"]])
        {
            (int exit, string errors) = Run([.. program, "xc:red", .. arguments, "out.miff"]);
            Assert.Equal(1, exit);
            Assert.DoesNotContain("   at ", errors);
            Assert.NotEqual("", errors);
        }
    }

    /// <summary>Interrupts the program after a moment. Returns how it ended, as a shell sees it, and how long that took.</summary>
    private (int Exit, TimeSpan Took) Interrupt(string signal, string arguments)
    {
        // Job control, because a script starts programs in the background with Ctrl+C ignored.
        // The shell reports 128 + the signal only if the signal ended the program.
        string script = $"set -m; dotnet magick-sharp.dll {arguments} < <(sleep 20) & sleep 1.5; kill -{signal} $!; date +%s%N; wait $!; e=$?; date +%s%N; echo $e";
        ProcessStartInfo start = new("bash", ["-c", script]) { WorkingDirectory = _directory, RedirectStandardOutput = true };
        using Process process = Process.Start(start)!;
        string[] lines = [.. Enumerable.Range(0, 3).Select(_ => process.StandardOutput.ReadLine()!)];
        process.Kill(entireProcessTree: true);
        return (int.Parse(lines[2]), TimeSpan.FromMicroseconds((long.Parse(lines[1]) - long.Parse(lines[0])) / 1000));
    }

    [Theory]
    [InlineData("INT", "-size 4000x4000 plasma: -blur 0x90 -morphology dilate disk:40 out.png", 130)]
    [InlineData("TERM", "-size 4000x4000 plasma: -blur 0x90 -morphology dilate disk:40 out.png", 143)]
    [InlineData("INT", "- out.png", 130)]
    public void SignalsEndItWithoutAFile(string signal, string arguments, int exit)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "no signals");
        (int code, TimeSpan took) = Interrupt(signal, arguments);
        Assert.Equal(exit, code);
        Assert.True(took < TimeSpan.FromSeconds(1.9), $"took {took}");
        Assert.False(File.Exists(Path.Combine(_directory, "out.png")));
    }

    [Fact]
    public void HeicNeedsTheOption()
    {
        AddCodec();
        (int exit, string errors) = Run("-size", "16x16", "xc:red", "a.heic");
        Assert.Equal(1, exit);
        Assert.Contains("--enable-hevc", errors);

        Assert.Equal((0, ""), Run("--enable-hevc", "-size", "16x16", "xc:red", "a.heic"));
        Assert.Equal((0, ""), Run("--enable-hevc", "a.heic", "b.png"));
        Assert.True(new FileInfo(Path.Combine(_directory, "b.png")).Length > 0);
        // In front of the older programs, too.
        Assert.Equal((0, ""), Run("--enable-hevc", "identify", "a.heic"));

        (exit, errors) = Run("a.heic", "c.png");
        Assert.Equal(1, exit);
        Assert.Contains("--enable-hevc", errors);
        Assert.False(File.Exists(Path.Combine(_directory, "c.png")));
    }

    [Fact]
    public void TheOptionNeedsTheLibrary()
    {
        (int exit, string errors) = Run("--enable-hevc", "-size", "16x16", "xc:red", "a.png");
        Assert.Equal(1, exit);
        Assert.Contains(Codec, errors);
        Assert.False(File.Exists(Path.Combine(_directory, "a.png")));
    }

    [Fact]
    public void TheListOfFormatsSaysWhatWorks()
    {
        AddCodec();
        string without = RunWithOutput("-list", "format").Output, with = RunWithOutput("--enable-hevc", "-list", "format").Output;
        Assert.Contains("HEIC* ---", without);
        Assert.Contains("HEIF* r--", without);
        Assert.Contains("AVIF* rw+", without);
        Assert.Contains("HEIC* rw+", with);
        Assert.Contains("HEIF* rw+", with);
    }

    [Fact]
    public void AvifNeedsNeither() => Assert.Equal((0, ""), Run("-size", "16x16", "xc:red", "a.avif"));
}
