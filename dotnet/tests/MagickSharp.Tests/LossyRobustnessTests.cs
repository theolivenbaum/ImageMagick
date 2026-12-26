using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Damaged JPEG, TIFF and WebP files: only MagickException may escape, and concealment follows the original.</summary>
public class LossyRobustnessTests
{
    private static byte[] Encode(Oracle oracle, string input, string format, params string[] options)
    {
        if (format == "TIFF")
        {
            // Our writer puts the directory first, so that a truncated file still has one.
            List<Image> images = TestImages.Load(input);
            MagickSettings settings = new();
            images = CommandLine.Apply(images, options, settings);
            using PooledBufferWriter w = new();
            ImageFile.Write(images, w, format, settings);
            Dispose(images);
            return w.WrittenSpan.ToArray();
        }
        string file = Path.Combine(Path.GetTempPath(), $"msharp-{Guid.NewGuid():N}.{format.ToLowerInvariant()}");
        try
        {
            oracle.Send(["write", TestImages.Materialize(input), $"{format}:{file}", .. options]);
            return File.ReadAllBytes(file);
        }
        finally { File.Delete(file); }
    }

    /// <summary>What the original makes of the data; null when it refuses.</summary>
    private static List<Image>? Reference(Oracle oracle, byte[] data, string format)
    {
        string file = Path.Combine(Path.GetTempPath(), $"msharp-{Guid.NewGuid():N}.{format.ToLowerInvariant()}");
        try
        {
            File.WriteAllBytes(file, data);
            oracle.Send("read", $"{format}:{file}", file + ".msf");
            return MsfFile.Read(file + ".msf");
        }
        catch (InvalidOperationException e) when (!e.Message.Contains("died")) { return null; }
        finally { File.Delete(file); File.Delete(file + ".msf"); }
    }

    private static List<Image>? Ours(byte[] data, string format)
    {
        long start = Stopwatch.GetTimestamp();
        List<Image>? images = null;
        try { images = ImageFile.Read(data, format); }
        catch (MagickException) { }
        Assert.True(Stopwatch.GetElapsedTime(start).TotalSeconds < 20, "decoder hangs");
        return images;
    }

    public static TheoryData<string, string, string> Variants() => new()
    {
        { "JPEG", "photo:123x77:rgb", "-quality 85 -sampling-factor 2x2" },
        { "JPEG", "photo:123x77:rgb", "-quality 85 -define jpeg:restart-interval=3" },
        { "JPEG", "photo:123x77:rgb", "-quality 85 -interlace JPEG" },
        { "JPEG", "photo:123x77:rgb", "-quality 85 -interlace JPEG -sampling-factor 2x2" },
        { "JPEG", "photo:75x91:cmyk", "-quality 60" },
        { "JPEG", "photo:75x91:gray", "-quality 60 -interlace JPEG" },
        { "JPEG", "photo:123x77:rgb", "-quality 85 -define jpeg:arithmetic-coding=true -define jpeg:restart-interval=5" },
        { "JPEG", "photo:123x77:rgb", "-quality 85 -define jpeg:arithmetic-coding=true -interlace JPEG" },
        { "TIFF", "photo:123x77:rgb", "-define tiff:rows-per-strip=8" },
        { "TIFF", "photo:123x77:rgba", "-define tiff:rows-per-strip=8 -compress LZW" },
        { "TIFF", "photo:123x77:rgb", "-define tiff:rows-per-strip=8 -compress Zip -interlace Plane" },
        { "TIFF", "photo:123x77:cmyk", "-define tiff:rows-per-strip=16 -compress RLE" },
        { "TIFF", "photo:123x77:rgb", "-define tiff:rows-per-strip=16 -compress JPEG" },
        { "TIFF", "photo:123x77:gray", "-compress ZSTD -define tiff:tile-geometry=32x32" },
        { "TIFF", "photo:123x77:bilevel", "-compress Group4" },
        { "TIFF", "photo:123x77:bilevel", "-compress Fax -define tiff:rows-per-strip=16" },
        { "WEBP", "photo:123x77:rgb", "-quality 60" },
        { "WEBP", "photo:123x77:rgb", "-quality 20 -define webp:partitions=2 -define webp:filter-type=0" },
        { "WEBP", "photo:123x77:rgba", "-quality 80" },
        { "WEBP", "photo:123x77:rgba", "-quality 100" },
        { "WEBP", "flat:123x77:rgb", "-quality 100" },
    };

    [Theory]
    [MemberData(nameof(Variants))]
    public void DamagedFilesThrowOnlyMagickException(string format, string input, string options)
    {
        using Oracle oracle = new(1);
        byte[] good = Encode(oracle, input, format, TestCase.Tokenize(options));
        Random random = new(12345);
        for (int i = 0; i < 40; i++) Dispose(Ours(good[..(good.Length * i / 40)], format));
        for (int i = 0; i < 300; i++)
        {
            byte[] bad = (byte[])good.Clone();
            int flips = 1 + i % 4;
            // Half of the damage goes to the headers.
            for (int k = 0; k < flips; k++) bad[random.Next(i % 2 == 0 ? Math.Min(700, bad.Length) : bad.Length)] = (byte)random.Next(256);
            Dispose(Ours(bad, format));
        }
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void TruncatedFilesDecodeLikeTheOriginal(string format, string input, string options)
    {
        using Oracle oracle = new(1);
        byte[] good = Encode(oracle, input, format, TestCase.Tokenize(options));
        List<string> failures = [];
        int decoded = 0;
        for (int i = 1; i < 24; i++)
        {
            byte[] bad = good[..(good.Length * i / 24)];
            List<Image>? expected = Reference(oracle, bad, format), actual = Ours(bad, format);
            if (expected is not null) decoded++;
            string? problem = Compare(actual, expected);
            if (problem is not null) failures.Add($"{bad.Length} of {good.Length} bytes: {problem}");
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
        // The original treats most truncated TIFF files and all truncated WebP files as an error.
        Assert.True(decoded > 0 || format != "JPEG", "the original decoded none of the truncated files");
    }

    /// <summary>Not a test of correctness: set MAGICKSHARP_MUTATIONS to list how decoders differ on damaged files.</summary>
    [Theory]
    [MemberData(nameof(Variants))]
    public void CompareDamagedFiles(string format, string input, string options)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MAGICKSHARP_MUTATIONS"), out int n)) return;
        Oracle oracle = new(1);
        byte[] good = Encode(oracle, input, format, TestCase.Tokenize(options));
        Random random = new(777);
        List<string> failures = [];
        for (int i = 0; i < n; i++)
        {
            byte[] bad = (byte[])good.Clone();
            int at = random.Next(i % 2 == 0 ? Math.Min(400, bad.Length) : bad.Length);
            bad[at] = (byte)random.Next(256);
            List<Image>? expected;
            try { expected = Reference(oracle, bad, format); }
            catch (InvalidOperationException) { oracle = new(1); continue; }
            if (Compare(Ours(bad, format), expected) is { } p) failures.Add($"byte {at}: {good[at]} -> {bad[at]}: {p}");
        }
        oracle.Dispose();
        Assert.True(failures.Count == 0, $"{failures.Count} of {n}\n" + string.Join('\n', failures.Take(25)));
    }

    private static string? Compare(List<Image>? actual, List<Image>? expected)
    {
        try
        {
            if (expected is null) return actual is null ? null : "decoded, but the original refuses";
            if (actual is null) return "refused, but the original decodes";
            Difference d = Comparison.Compare(actual, expected);
            return d.Mismatch is null && d.Max <= 1 ? null : d.ToString();
        }
        finally { Dispose(actual); Dispose(expected); }
    }

    private static void Dispose(List<Image>? images)
    {
        foreach (Image i in images ?? []) i.Dispose();
    }
}
