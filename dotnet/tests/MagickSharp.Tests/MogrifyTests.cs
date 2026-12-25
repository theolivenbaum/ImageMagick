using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>What the validation cases cannot show, as they do not change their input: files changed in place.</summary>
public sealed class MogrifyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mogrify").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Create(string name, int width, int height)
    {
        string path = Path.Combine(_folder, name);
        using Image image = new(width, height);
        ImageFile.WriteFile([image], path);
        return path;
    }

    private static (int Exit, string Errors) Run(params string[] arguments)
    {
        using StringWriter errors = new();
        return (CommandLine.Main(arguments, Stream.Null, errors), errors.ToString());
    }

    private static (int, int) Size(string path)
    {
        using Image image = ImageFile.ReadFile(path)[0];
        return (image.Width, image.Height);
    }

    [Fact]
    public void ChangesEachFileInPlace()
    {
        string a = Create("a.png", 20, 10), b = Create("b.miff", 8, 4);
        Assert.Equal((0, ""), Run("mogrify", "-rotate", "90", a, b));
        Assert.Equal((10, 20), Size(a));
        Assert.Equal((4, 8), Size(b));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void OptionsBetweenFilesAddUp()
    {
        string a = Create("a.png", 20, 10), b = Create("b.png", 20, 10);
        Assert.Equal(0, Run("mogrify", "-crop", "8x6+0+0", a, "-rotate", "90", b).Exit);
        Assert.Equal((8, 6), Size(a));
        Assert.Equal((6, 8), Size(b));
    }

    [Fact]
    public void FormatKeepsTheOriginal()
    {
        string a = Create("a.png", 20, 10);
        Assert.Equal(0, Run("mogrify", "-format", "gif", "-flop", a).Exit);
        Assert.Equal((20, 10), Size(Path.ChangeExtension(a, "gif")));
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void UnreadableFileIsLeftAloneAndTheRestIsChanged()
    {
        string a = Create("a.png", 20, 10), broken = Path.Combine(_folder, "broken.png");
        File.WriteAllText(broken, "not an image");
        (int exit, string errors) = Run("mogrify", "-rotate", "90", broken, a);
        Assert.Equal(1, exit);
        Assert.StartsWith("mogrify: ", errors);
        Assert.Equal("not an image", File.ReadAllText(broken));
        Assert.Equal((10, 20), Size(a));
    }

    [Fact]
    public void KeepsPermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        string a = Create("a.png", 20, 10);
        File.SetUnixFileMode(a, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(0, Run("mogrify", "-negate", a).Exit);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(a));
    }
}
