using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>JPEG 2000: damaged files, and what cannot be compared with the original.</summary>
public class Jpeg2000Tests
{
    private static string Data => Path.Combine(Paths.Repository, "dotnet", "tests", "data", "jp2");

    public static TheoryData<string> Files() => new(Directory.GetFiles(Data, "*.j2k").Select(f => Path.GetFileName(f)!).Order());

    private static void Read(byte[] data)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            foreach (Image image in ImageFile.Read(data, "JP2")) image.Dispose();
        }
        catch (MagickException) { }
        Assert.True(Stopwatch.GetElapsedTime(start).TotalSeconds < 20, "decoder hangs");
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void DamagedFilesThrowOnlyMagickException(string name)
    {
        byte[] good = File.ReadAllBytes(Path.Combine(Data, name));
        Random random = new(4711);
        for (int i = 0; i < 30; i++) Read(good[..(good.Length * i / 30)]);
        for (int i = 0; i < 200; i++)
        {
            byte[] bad = (byte[])good.Clone();
            // Every other one leaves the headers alone, so that the damage reaches the packets.
            int from = (i & 1) == 0 ? 0 : Math.Min(200, bad.Length / 2);
            for (int n = random.Next(1, 6); n > 0; n--) bad[random.Next(from, bad.Length)] = (byte)random.Next(256);
            Read(bad);
        }
    }

    /// <summary>OpenJPEG 2.5.0 damages the last column of tiles for the first three sizes; here they stay lossless.</summary>
    [Theory]
    [InlineData("50x37")]
    [InlineData("33x200")]
    [InlineData("100x70")]
    [InlineData("64x64")]
    [InlineData("9x5")]
    public void TiledFilesAreLossless(string tile)
    {
        Image source = TestImages.Load("photo:201x143:rgb")[0];
        source.Attributes.Depth = 8;
        MagickSettings settings = new();
        using PooledBufferWriter exact = new(), file = new();
        // Through the untiled file, for its samples have eight bits.
        ImageFile.Write([source], exact, "JP2", settings);
        Image expected = ImageFile.Read(exact.WrittenSpan.ToArray(), "JP2")[0];
        settings.Options["extract"] = tile;
        ImageFile.Write([expected], file, "JP2", settings);
        Image actual = ImageFile.Read(file.WrittenSpan.ToArray(), "JP2")[0];
        Assert.Equal(expected.Pixels.ToArray(), actual.Pixels.ToArray());
    }

    [Fact]
    public void FilesDoNotDependOnTheThreadCount()
    {
        Image image = TestImages.Load("photo:301x203:rgb")[0];
        MagickSettings settings = new() { Quality = 35 };
        int before = RowParallel.MaxThreads;
        try
        {
            RowParallel.MaxThreads = 1;
            using PooledBufferWriter one = new(), many = new();
            ImageFile.Write([image], one, "JP2", settings);
            RowParallel.MaxThreads = 7;
            ImageFile.Write([image], many, "JP2", settings);
            Assert.True(one.WrittenSpan.SequenceEqual(many.WrittenSpan));
        }
        finally { RowParallel.MaxThreads = before; }
    }
}
