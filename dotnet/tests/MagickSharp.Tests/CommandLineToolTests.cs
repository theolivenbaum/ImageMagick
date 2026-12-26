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
