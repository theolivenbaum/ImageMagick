using System.Text;
using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>What calls share with each other, and what they must not: settings, messages, files being read, pixels.</summary>
public sealed class SessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("magick-sharp-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Image NewImage() => new(8, 6, Colorspace.sRGB, hasAlpha: false);

    [Theory]
    [InlineData("{", "-quality", "12", "-background", "red", "}", "-gravity", "east")]
    [InlineData("-respect-parentheses", "(", "-clone", "0", "-quality", "12", "-background", "red", ")", "-gravity", "east")]
    public void SettingsInBracketsEndThereAndLaterOnesStay(params string[] options)
    {
        MagickSettings settings = new() { Quality = 77, Background = PixelColor.FromBytes(1, 2, 3) };
        foreach (Image image in CommandLine.Apply([NewImage()], options, settings, TestContext.Current.CancellationToken)) image.Dispose();
        Assert.Equal(77, settings.Quality);
        Assert.Equal(PixelColor.FromBytes(1, 2, 3), settings.Background);
        Assert.Equal(Gravity.East, settings.Gravity);
    }

    [Fact]
    public void WarningsOfWorkerThreadsArrive()
    {
        Session session = new() { CollectsErrors = true };
        using (session.Enter())
            RowParallel.Run(64, 4, static i =>
            {
                Thread.Sleep(1);
                Session.Notify($"message {i}");
            });
        Assert.Equal(64, session.Drain().Select(static m => m.Text).Distinct().Count());
        Session.Notify("nobody listens");
        Assert.Empty(session.Drain());
    }

    [Fact]
    public void WrongGeometryIsAnExceptionAgainAfterAProgram()
    {
        using StringWriter errors = new();
        Assert.Equal(1, CommandLine.Main(["rose:", "-shave", "1,2", "null:"], Stream.Null, errors, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("invalid geometry", errors.ToString());
        using Image image = NewImage();
        Assert.Throws<MagickException>(() => CommandLine.Apply([image], ["-shave", "1,2"], cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadsWithTheSameSettingsDoNotMeet()
    {
        string script = Path.Combine(_directory, "a.msl"), picture = Path.Combine(_directory, "a.ppm");
        await File.WriteAllBytesAsync(picture, Encoding.ASCII.GetBytes("P3 1 1 255 1 2 3"), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(script, $"<image><read filename=\"{picture}\"/><resize geometry=\"300x300\"/></image>", TestContext.Current.CancellationToken);
        MagickSettings settings = new();
        // A script that is read twice at once does not read itself.
        await Parallel.ForAsync(0, 48, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = TestContext.Current.CancellationToken }, (i, token) =>
        {
            List<Image> images = ImageFile.ReadFile("msl:" + script, settings, token);
            ImageFile.WriteFile(images, $"mpr:{i}", settings, token);
            List<Image> again = ImageFile.ReadFile($"mpr:{i}", settings, token);
            Assert.Single(again);
            foreach (Image image in again) image.Dispose();
            return ValueTask.CompletedTask;
        });
        Assert.Null(settings.Session.FileName);
        Assert.Equal(48, settings.Session.Images.Count);
    }

    [Theory]
    [InlineData("CAL:x.out")]
    [InlineData("x.cal")]
    [InlineData("UIL:y")]
    public void AFormatThatCannotBeWrittenLeavesNoFile(string name)
    {
        string path = name.Contains(':') ? name.Replace(":", $":{_directory}/") : Path.Combine(_directory, name);
        using Image image = NewImage();
        Assert.Contains("no encode delegate", Assert.Throws<MagickException>(() => ImageFile.WriteFile([image], path)).Message);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void ADisposedImageSaysSo()
    {
        Image image = NewImage();
        image.Dispose();
        image.Dispose();
        Assert.Throws<ObjectDisposedException>(() => image.Pixels.Length);
        Assert.Throws<ObjectDisposedException>(() => image.Row(0).Length);
        Assert.Throws<ObjectDisposedException>(() => image.MutableRow(0).Length);
        Assert.Throws<ObjectDisposedException>(() => image.MutablePixels.Length);
        Assert.Throws<ObjectDisposedException>(() => image.Clone());
    }

    [Theory]
    [InlineData("p\t:")]
    [InlineData(" a b ")]
    [InlineData(":*")]
    [InlineData("a*?[b]")]
    [InlineData("%w\\n@-+")]
    public void PropertiesOfAlmostAnyNameAreSetAndRemoved(string name)
    {
        using Image image = NewImage();
        List<Image> result = new ImagePipeline().Property(name, "one %w \\n two").Apply([image], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("one %w \\n two", result[0].Attributes.Properties[name]);
        result = new ImagePipeline().Property(name, null).Apply(result, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result[0].Attributes.Properties.ContainsKey(name));
    }

    [Theory]
    [InlineData("p\t:*")]
    [InlineData("w")]
    public void NamesThatAreNoPropertiesAreRefused(string name) => Assert.Throws<ArgumentException>(() => new ImagePipeline().Property(name, "x"));

    /// <summary>The command line only warns and leaves the canvas as it is, as the original does; the library says so.</summary>
    [Fact]
    public void BlurWithoutSizesIsRefusedByTheLibrary()
    {
        List<Image> images = [new(5, 4), new(5, 4)];
        MagickException e = Assert.Throws<MagickException>(() => CommandLine.Apply(images, ["-compose", "Blur", "-composite"]));
        Assert.Contains("compose:args", e.Message);
    }
}
