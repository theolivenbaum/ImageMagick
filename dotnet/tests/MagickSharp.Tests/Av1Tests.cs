using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Coders.Av1;
using MagickSharp.Coders.Heif;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>AV1 beyond what the cases compare: damaged data, all small sizes, thread independence.</summary>
public class Av1Tests
{
    private static byte[] Encode(Image image, MagickSettings settings)
    {
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "AVIF", settings);
        return w.WrittenSpan.ToArray();
    }

    private static void ReadDamaged(byte[] data, string what)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            foreach (Image i in ImageFile.Read(data, "AVIF")) i.Dispose();
        }
        catch (MagickException) { }
        Assert.True(Stopwatch.GetElapsedTime(start).TotalSeconds < 20, $"{what}: decoder hangs");
    }

    public static TheoryData<string> Files() => [.. Directory.GetFiles(Path.Combine(Paths.Repository, "dotnet/tests/data/avif"), "*.avif").Select(static f => Path.GetFileName(f)!)];

    [Theory]
    [MemberData(nameof(Files))]
    public void DamagedFilesAreRefusedCleanly(string name)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(Paths.Repository, "dotnet/tests/data/avif", name));
        var random = new Random(name.Length);
        for (int i = 0; i < 12; i++) ReadDamaged(data[..random.Next(data.Length)], $"{name} cut {i}");
        for (int i = 0; i < 60; i++)
        {
            byte[] copy = [.. data];
            // Half of the time in the headers, which are at the start of the coded data near the start of the file.
            int most = i % 2 == 0 ? Math.Min(copy.Length, 700) : copy.Length;
            for (int k = random.Next(1, 6); k > 0; k--) copy[random.Next(most)] = (byte)random.Next(256);
            ReadDamaged(copy, $"{name} change {i}");
        }
    }

    /// <summary>The bitstream alone, so that the damage reaches the decoder more often than through the container.</summary>
    [Fact]
    public void DamagedStreamsAreRefusedCleanly()
    {
        var codec = new Av1Codec();
        var random = new Random(7);
        foreach (ChromaFormat chroma in Enum.GetValues<ChromaFormat>())
        {
            using YuvPicture picture = Picture(150, 131, chroma, 10, random);
            EncodedPicture coded = codec.Encode(picture, new HeifEncodeOptions { Quality = 80 });
            for (int i = 0; i < 150; i++)
            {
                byte[] data = [.. coded.Data];
                int most = i % 3 == 0 ? 40 : data.Length;
                for (int k = random.Next(1, 4); k > 0; k--) data[random.Next(most)] ^= (byte)(1 << random.Next(8));
                if (i % 5 == 0) data = data[..random.Next(data.Length)];
                try { codec.Decode(coded.Config, data).Dispose(); }
                catch (MagickException) { }
            }
        }
    }

    private static YuvPicture Picture(int width, int height, ChromaFormat chroma, int depth, Random random)
    {
        var p = new YuvPicture(width, height, chroma, depth, depth);
        int max = (1 << depth) - 1, kind = random.Next(3);
        for (int c = 0; c < (chroma == ChromaFormat.Monochrome ? 1 : 3); c++)
        {
            double fx = random.NextDouble() * 0.2, fy = random.NextDouble() * 0.2;
            for (int y = 0; y < p.PlaneHeight(c); y++)
            {
                Span<ushort> row = p.Row(c, y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = kind switch
                    {
                        0 => (ushort)random.Next(max + 1),
                        1 => (ushort)(((x >> 2) * 7 + (y >> 3) * 3 & 3) * max / 3),
                        _ => (ushort)Math.Clamp(max * (0.5 + 0.4 * Math.Sin(x * fx + y * fy)) + random.Next(max / 32), 0, max),
                    };
            }
        }
        return p;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(12)]
    public void AllFormatsAndSizes(int depth)
    {
        var codec = new Av1Codec();
        var random = new Random(depth);
        foreach (ChromaFormat chroma in Enum.GetValues<ChromaFormat>())
            for (int i = 0; i < 24; i++)
            {
                int width = random.Next(1, i < 16 ? 40 : 200), height = random.Next(1, i < 16 ? 40 : 200);
                using YuvPicture picture = Picture(width, height, chroma, depth, random);
                bool lossless = i % 2 == 0;
                EncodedPicture coded = codec.Encode(picture, new HeifEncodeOptions { Lossless = lossless, Quality = lossless ? 100 : random.Next(1, 100), Speed = random.Next(10).ToString() });
                using YuvPicture back = codec.Decode(coded.Config, coded.Data);
                Assert.Equal((width, height, chroma, depth), (back.Width, back.Height, back.Chroma, back.LumaDepth));
                Assert.Equal(new CodecInfo(depth, depth, chroma), codec.Inspect(coded.Config));
                if (!lossless) continue;
                for (int c = 0; c < (chroma == ChromaFormat.Monochrome ? 1 : 3); c++)
                    for (int y = 0; y < picture.PlaneHeight(c); y++)
                        Assert.True(picture.Row(c, y).SequenceEqual(back.Row(c, y)), $"{chroma} {width}x{height} plane {c} row {y}");
            }
    }

    /// <summary>More than 4096 pixels in width need several tiles.</summary>
    [Fact]
    public void WidePictures()
    {
        var codec = new Av1Codec();
        using YuvPicture picture = Picture(8400, 70, ChromaFormat.Yuv420, 8, new Random(3));
        EncodedPicture coded = codec.Encode(picture, new HeifEncodeOptions { Lossless = true, Quality = 100 });
        using YuvPicture back = codec.Decode(coded.Config, coded.Data);
        for (int c = 0; c < 3; c++)
            for (int y = 0; y < picture.PlaneHeight(c); y++) Assert.True(picture.Row(c, y).SequenceEqual(back.Row(c, y)));
    }

    /// <summary>The same file whatever the threads do.</summary>
    [Fact]
    public void EncodingIsDeterministic()
    {
        using Image image = TestImages.Load("photo:901x803:rgba")[0];
        byte[] first = Encode(image, new());
        for (int i = 0; i < 4; i++) Assert.Equal(first, Encode(image, new()));
    }

    /// <summary>libheif 1.17 drops the orientation of AVIF files, so there is no case for it.</summary>
    [Fact]
    public void OrientationIsKept()
    {
        using Image image = TestImages.Load("photo:61x43:rgb")[0];
        image.Attributes.Orientation = Orientation.RightTop;
        using Image back = ImageFile.Read(Encode(image, new()), "AVIF")[0];
        Assert.Equal((43, 61), (back.Width, back.Height));
    }

    [Theory]
    [InlineData("10")]
    [InlineData("-1")]
    public void SpeedIsChecked(string speed)
    {
        MagickSettings settings = new();
        settings.Options["heic:speed"] = speed;
        using Image image = TestImages.Load("photo:20x20:rgb")[0];
        Assert.Throws<MagickException>(() => Encode(image, settings));
    }
}
