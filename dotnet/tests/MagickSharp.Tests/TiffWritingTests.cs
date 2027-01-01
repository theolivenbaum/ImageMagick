using System.Buffers.Binary;
using System.Diagnostics;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Compares the directories of written TIFF files with those of the original: everything but the places of the data.</summary>
public class TiffWritingTests
{
    private const int Offsets = 273, TileOffsets = 324, StripCounts = 279, TileCounts = 325;

    [Theory]
    // Types
    [InlineData("gray", "-type palette", true)]
    [InlineData("gray", "-depth 16 -type palette", true)]
    [InlineData("gray", "-colors 7 -type palette", true)]
    [InlineData("rgb", "-type palette", true)]
    [InlineData("rgb", "-type bilevel", true)]
    [InlineData("cmyk", "-type bilevel", true)]
    [InlineData("rgba", "-type bilevel", true)]
    // Strips
    [InlineData("gray", "-define tiff:rows-per-strip=100000", true)]
    [InlineData("gray", "-define tiff:rows-per-strip=0", true)]
    [InlineData("rgb", "-define tiff:rows-per-strip=-7", true)]
    [InlineData("rgb", "-compress JPEG -define tiff:rows-per-strip=100", true)]
    [InlineData("rgb", "-compress JPEG -define tiff:rows-per-strip=11", true)]
    [InlineData("gray", "-compress group4 -define tiff:tile-geometry=32x32", true)]
    // Fields
    [InlineData("rgb", "-depth 64 -define quantum:format=floating-point", true)]
    [InlineData("rgb", "-depth 32 -evaluate multiply 1.3", true)]
    [InlineData("rgb", "-compress fax", true)]
    [InlineData("gray", "-compress fax -define tiff:rows-per-strip=20", true)]
    [InlineData("gray", "-compress fax -define tiff:tile-geometry=32x32", true)]
    [InlineData("rgba", "-compress group4", true)]
    [InlineData("rgb", "-colorspace YCbCr", true)]
    [InlineData("rgb", "-colorspace YCbCr -compress jpeg -quality 15", true)]
    [InlineData("rgb", "-set comment 'a b' -set label l -define tiff:artist=me", false)]
    // Tables with values above 255
    [InlineData("rgb", "-compress JPEG -quality 10 -define tiff:jpeg-tables-mode=0", true)]
    [InlineData("rgb", "-compress JPEG -quality 10 -define tiff:jpeg-tables-mode=1", true)]
    [InlineData("gray", "-compress JPEG -quality 10 -define tiff:jpeg-tables-mode=2", true)]
    [InlineData("cmyk", "-compress JPEG -quality 2", true)]
    // Pages
    [InlineData("rgb", "-scene 7", true)]
    [InlineData("rgb", "( -clone 0 -flip ) -scene 5", true)]
    [InlineData("rgb", "( -clone 0 -flip ) -scene 5 -set tiff:subfiletype MASK", true)]
    [InlineData("rgb", "( -clone 0 -flip ) -define tiff:write-layers=true -compress fax", true)]
    [InlineData("rgba", "-define tiff:write-layers=true -compress fax", true)]
    public void DirectoriesAreThoseOfTheOriginal(string kind, string options, bool sizes)
    {
        string folder = Directory.CreateTempSubdirectory("magicksharp-tiff").FullName;
        try
        {
            string input = Path.Combine(folder, "in.png"), ours = Path.Combine(folder, "a.tif"), theirs = Path.Combine(folder, "b.tif");
            string[] make = kind switch { "gray" => ["-colorspace", "gray"], "cmyk" => ["-colorspace", "CMYK"], "rgba" => ["-channel", "A", "-fx", "u.r", "+channel"], _ => [] };
            if (kind == "cmyk") input = Path.ChangeExtension(input, "miff");
            Original(["-seed", "3", "-size", "97x61", "plasma:tomato-steelblue", "-alpha", kind == "rgba" ? "set" : "off", "-depth", "8", .. make, input]);
            string[] arguments = [input, .. options.Split(' ').Select(static o => o.Replace("'", ""))];
            if (options.Contains('\'')) arguments = [input, "-set", "comment", "a b", "-set", "label", "l", "-define", "tiff:artist=me"];
            Original([.. arguments, theirs]);
            StringWriter messages = new();
            Assert.True(CommandLine.Main([.. arguments, ours], Stream.Null, messages) == 0, messages.ToString());
            Assert.Equal(Describe(File.ReadAllBytes(theirs), sizes), Describe(File.ReadAllBytes(ours), sizes));
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>What libtiff refuses leaves a broken file behind in the original, so that the cases cannot compare it.</summary>
    [Theory]
    [InlineData("-define quantum:format=floating-point -compress JPEG")]
    [InlineData("-define quantum:format=floating-point -compress fax")]
    [InlineData("-colorspace gray -define quantum:format=floating-point -compress group4")]
    [InlineData("-define tiff:predictor=3 -compress lzw")]
    [InlineData("-define tiff:predictor=3 -define quantum:format=signed -compress zip")]
    [InlineData("-define tiff:predictor=7 -compress lzw")]
    [InlineData("-depth 12 -compress lzw -define tiff:predictor=2")]
    [InlineData("-monochrome -compress JBIG1")]
    [InlineData("-monochrome -compress JBIG1 -define tiff:rows-per-strip=10")]
    [InlineData("-monochrome -compress JBIG1 -define tiff:tile-geometry=32x32")]
    [InlineData("-depth 16 -compress webp")]
    [InlineData("-colorspace gray -compress webp")]
    [InlineData("-depth 12 -compress lerc")]
    public void RefusesWithTheMessageOfTheOriginal(string options)
    {
        string folder = Directory.CreateTempSubdirectory("magicksharp-tiff").FullName;
        try
        {
            string file = Path.Combine(folder, "a.tif");
            string[] arguments = ["-size", "31x17", "gradient:tomato-steelblue", .. options.Split(' '), file];
            string expected = First(Run(arguments, out int code));
            Assert.NotEqual(0, code);
            StringWriter messages = new();
            Assert.Equal(code, CommandLine.Main(arguments, Stream.Null, messages));
            Assert.Equal(expected, First(messages.ToString()));
        }
        finally { Directory.Delete(folder, true); }

        static string First(string text) => text.Split('\n')[0].Split(" @ ")[0].TrimEnd('.').Replace("magick-sharp", "magick");
    }

    private static void Original(string[] arguments)
    {
        string errors = Run(arguments, out int code);
        Assert.True(code == 0, errors);
    }

    private static string Run(string[] arguments, out int code)
    {
        ProcessStartInfo info = new(Paths.MagickExecutable) { RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in arguments) info.ArgumentList.Add(a);
        using Process p = Process.Start(info)!;
        string errors = p.StandardError.ReadToEnd();
        p.WaitForExit();
        code = p.ExitCode;
        return errors;
    }

    private static List<string> Describe(byte[] file, bool sizes)
    {
        List<string> lines = [];
        int at = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4));
        for (int page = 0; at != 0; page++)
        {
            int n = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at));
            for (int i = 0; i < n; i++)
            {
                ReadOnlySpan<byte> e = file.AsSpan(at + 2 + 12 * i, 12);
                int tag = BinaryPrimitives.ReadUInt16LittleEndian(e), type = BinaryPrimitives.ReadUInt16LittleEndian(e[2..]), count = BinaryPrimitives.ReadInt32LittleEndian(e[4..]);
                int width = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 => 4, _ => 8 };
                ReadOnlySpan<byte> data = count * width <= 4 ? e[8..] : file.AsSpan(BinaryPrimitives.ReadInt32LittleEndian(e[8..]));
                string[] values = new string[count];
                for (int k = 0; k < count; k++)
                {
                    ReadOnlySpan<byte> v = data[(k * width)..];
                    values[k] = type switch
                    {
                        3 => $"{BinaryPrimitives.ReadUInt16LittleEndian(v)}",
                        4 => $"{BinaryPrimitives.ReadUInt32LittleEndian(v)}",
                        // The fractions may differ, but not as far as a float shows it.
                        5 => $"{(float)((double)BinaryPrimitives.ReadUInt32LittleEndian(v) / BinaryPrimitives.ReadUInt32LittleEndian(v[4..])):g6}",
                        11 => $"{BinaryPrimitives.ReadSingleLittleEndian(v)}",
                        12 => $"{BinaryPrimitives.ReadDoubleLittleEndian(v)}",
                        _ => $"{v[0]}",
                    };
                }
                // libtiff stores small sizes as SHORT.
                bool integer = type is 3 or 4 && tag is 256 or 257 or 278 or 322 or 323 or Offsets or TileOffsets or StripCounts or TileCounts;
                string text = tag is Offsets or TileOffsets || !sizes && tag is StripCounts or TileCounts ? "" : string.Join(',', values);
                lines.Add($"{page}:{tag} {(integer ? "integer" : type)}[{count}] {text}");
            }
            at = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 2 + 12 * n));
        }
        return lines;
    }
}
