using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Our JPEG files must be the original's, byte for byte.</summary>
public class JpegWriterTests
{
    public static TheoryData<string, string> Variants()
    {
        TheoryData<string, string> data = [];
        string[] options =
        [
            "", "-quality 1", "-quality 10", "-quality 50", "-quality 89", "-quality 90", "-quality 91", "-quality 100",
            "-quality 85 -sampling-factor 4:2:0", "-quality 85 -sampling-factor 4:2:2", "-quality 95 -sampling-factor 1x2",
            "-quality 85 -sampling-factor 4x1", "-quality 85 -sampling-factor 1x1,2x2,1x1", "-quality 85 -sampling-factor 3x1",
            "-quality 85 -define jpeg:restart-interval=5", "-quality 85 -define jpeg:optimize-coding=false",
            "-quality 85 -define jpeg:dct-method=islow", "-quality 100 -define jpeg:dct-method=ifast",
            "-quality 40 -interlace JPEG", "-quality 100 -interlace JPEG", "-quality 85 -interlace JPEG -define jpeg:restart-interval=9",
            "-density 300x200 -units PixelsPerInch", "-density 40 -units PixelsPerCentimeter",
        ];
        foreach (string input in (string[])["photo:123x77:rgb", "noise:67x130:rgb", "photo:75x91:cmyk", "photo:131x40:gray", "photo:40x33:rgba"])
            foreach (string o in options) data.Add(input, o);
        data.Add("photo:1201x803:rgb", "-quality 85");
        data.Add("photo:1201x803:rgb", "-quality 85 -define jpeg:restart-interval=100");
        data.Add("noise:1201x803:rgb", "-quality 95 -interlace JPEG");
        return data;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void BytesEqualTheOriginal(string input, string options)
    {
        using Oracle oracle = new(1);
        string[] arguments = TestCase.Tokenize(options);
        string file = Path.Combine(Path.GetTempPath(), $"msharp-{Guid.NewGuid():N}.jpg");
        try
        {
            oracle.Send(["write", TestImages.Materialize(input), $"JPEG:{file}", .. arguments]);
            byte[] expected = File.ReadAllBytes(file);
            MagickSettings settings = new();
            List<Image> images = CommandLine.Apply(TestImages.Load(input), arguments, settings);
            using PooledBufferWriter w = new();
            ImageFile.Write(images, w, "JPEG", settings);
            foreach (Image i in images) i.Dispose();
            int same = w.WrittenSpan.CommonPrefixLength(expected);
            Assert.True(same == expected.Length && same == w.WrittenCount,
                $"first difference at {same}; {w.WrittenCount} bytes, expected {expected.Length}");
        }
        finally { File.Delete(file); }
    }
}
