using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

public class CoderTests
{
    /// <summary>Reference files need not use every filter for every pixel size, so each is checked against its inverse.</summary>
    [Theory, MemberData(nameof(FiltersAndSizes))]
    public void PngFiltersRoundTrip(int filter, int bpp)
    {
        Random random = new(filter * 10 + bpp);
        foreach (int width in (ReadOnlySpan<int>)[1, 2, 3, 5, 16, 17, 33, 100])
        {
            int n = width * bpp;
            byte[] prior = new byte[n + PngFilters.Padding], row = new byte[n + PngFilters.Padding], filtered = new byte[n + PngFilters.Padding],
                restored = new byte[n + PngFilters.Padding], expected = new byte[n];
            random.NextBytes(prior.AsSpan(0, n));
            random.NextBytes(row.AsSpan(0, n));
            PngFilters.Filter(filter, (byte[])[.. new byte[8], .. row.AsSpan(0, n)], (byte[])[.. new byte[8], .. prior.AsSpan(0, n)], filtered.AsSpan(0, n), bpp, long.MaxValue);
            for (int i = 0; i < n; i++)
            {
                int a = i >= bpp ? row[i - bpp] : 0, b = prior[i], c = i >= bpp ? prior[i - bpp] : 0;
                int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                int predicted = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => pa <= pb && pa <= pc ? a : pb <= pc ? b : c };
                expected[i] = (byte)(row[i] - predicted);
            }
            Assert.Equal(expected, filtered.AsSpan(0, n).ToArray());
            PngFilters.Unfilter(filter, filtered.AsSpan(0, n), prior, restored, bpp);
            Assert.Equal(row.AsSpan(0, n).ToArray(), restored.AsSpan(0, n).ToArray());
        }
    }

    public static TheoryData<int, int> FiltersAndSizes()
    {
        TheoryData<int, int> data = [];
        for (int filter = 0; filter < 5; filter++)
            foreach (int bpp in (int[])[1, 2, 3, 4, 6, 8]) data.Add(filter, bpp);
        return data;
    }

    [Theory, InlineData("GIF"), InlineData("MIFF")]
    public void AnimationsKeepTheirAttributes(string format)
    {
        List<Image> frames = TestImages.Load("flat:23x17:rgb+flat:9x7:rgba+flat:23x17:rgb");
        (int Delay, DisposeMethod Dispose, int X, int Y)[] expected = [(10, DisposeMethod.None, 0, 0), (25, DisposeMethod.Background, 5, 3), (7, DisposeMethod.Previous, 0, 0)];
        for (int i = 0; i < frames.Count; i++)
        {
            ImageAttributes a = frames[i].Attributes;
            (a.Delay, a.Dispose, a.Page, a.Iterations, a.Scene) = (expected[i].Delay, expected[i].Dispose, new(expected[i].X, expected[i].Y, 23, 17), 3, i);
            a.Properties["comment"] = "two words {and} braces";
        }
        using PooledBufferWriter w = new();
        ImageFile.Write(frames, w, format);
        List<Image> read = ImageFile.Read(w.WrittenMemory);
        Assert.Equal(frames.Count, read.Count);
        for (int i = 0; i < read.Count; i++)
        {
            ImageAttributes a = read[i].Attributes;
            Assert.Equal(expected[i], (a.Delay, a.Dispose, a.Page.X, a.Page.Y));
            Assert.Equal((23, 17, i), (a.Page.Width, a.Page.Height, a.Scene));
            Assert.Equal((frames[i].Width, frames[i].Height, frames[i].HasAlpha), (read[i].Width, read[i].Height, read[i].HasAlpha));
        }
        Assert.Equal(3, read[0].Attributes.Iterations);
        Assert.Equal("two words {and} braces", read[0].Attributes.Properties["comment"]);
        foreach (Image i in (Image[])[.. frames, .. read]) i.Dispose();
    }

    [Fact]
    public void GifQuantisesManyColors()
    {
        List<Image> images = TestImages.Load("photo:64x64:rgb");
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "GIF");
        List<Image> read = ImageFile.Read(w.WrittenSpan.ToArray());
        Assert.InRange(read[0].Attributes.Colormap!.Length, 2, 256);
        Assert.Equal(StorageClass.Direct, images[0].Attributes.StorageClass);
        images[0].Dispose();
        read[0].Dispose();
    }

    /// <summary>These formats take the quality of the command, never the one that the input file had. The others do the reverse.</summary>
    [Theory]
    [InlineData("JXL", false)]
    [InlineData("HEIC", false)]
    [InlineData("AVIF", false)]
    [InlineData("JP2", false)]
    [InlineData("PNG", false)]
    [InlineData("JPEG", true)]
    [InlineData("WEBP", true)]
    public void QualityOfTheInput(string format, bool counts)
    {
        using Image image = TestImages.Load("photo:60x40:rgb")[0];
        image.Attributes.Depth = 8;
        byte[] plain = Write();
        image.Attributes.Quality = 30;
        Assert.Equal(!counts, plain.AsSpan().SequenceEqual(Write()));

        byte[] Write()
        {
            using PooledBufferWriter w = new();
            ImageFile.Write([image], w, format, new());
            return w.WrittenSpan.ToArray();
        }
    }
}
