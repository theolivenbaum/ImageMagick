using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Damaged files may only ever raise a MagickException, quickly and without large allocations.</summary>
[Collection(typeof(MeasuresAllocations))]
public class CoderRobustnessTests
{
    private sealed record Seed(string Name, string Format, byte[] Data, MagickSettings Settings);

    private static readonly Lazy<Dictionary<string, Seed>> Seeds = new(() => Build().ToDictionary(s => s.Name));

    private static Seed Encode(string name, string format, string input, string arguments = "")
    {
        MagickSettings settings = new();
        List<Image> images = CommandLine.Apply(TestImages.Load(input), TestCase.Tokenize(arguments), settings);
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, format, settings);
        foreach (Image i in images) i.Dispose();
        return new(name, format, w.WrittenSpan.ToArray(), settings);
    }

    private static Seed FromFile(string path, string format) => new(path, format, File.ReadAllBytes(Path.Combine(Paths.Repository, path)), new());

    private static IEnumerable<Seed> Build()
    {
        const string Rgb = "photo:23x17:rgb", Rgba = "photo:23x17:rgba", Gray = "photo:23x17:gray", GrayA = "photo:23x17:graya",
            Bilevel = "photo:23x17:bilevel", Flat = "flat:23x17:rgb";
        yield return Encode("pbm", "PBM", Bilevel);
        yield return Encode("pgm", "PGM", Gray);
        yield return Encode("ppm", "PPM", Rgb, "-depth 8");
        yield return Encode("ppm-plain", "PPM", "photo:9x5:rgb", "-depth 8 -compress None");
        yield return Encode("pbm-plain", "PBM", Bilevel, "-compress None");
        yield return Encode("pam", "PAM", Rgba);
        yield return Encode("pfm", "PFM", Rgb);
        yield return Encode("png-rgb8", "PNG", Rgb, "-depth 8");
        yield return Encode("png-rgba16", "PNG", Rgba);
        yield return Encode("png-graya", "PNG", GrayA, "-depth 8");
        yield return Encode("png-bilevel", "PNG", Bilevel, "-depth 1");
        yield return Encode("png-palette", "PNG8", Flat);
        yield return Encode("png-interlace", "PNG", Rgb, "-depth 8 -interlace PNG");
        yield return Encode("png-interlace-gray", "PNG", Bilevel, "-depth 1 -interlace PNG");
        yield return Encode("jng", "JNG", Rgba);
        yield return Encode("jng-alpha-jpeg", "JNG", Rgba, "-compress JPEG");
        yield return Encode("mng", "MNG", "photo:23x17:rgb+photo:9x7:rgba");
        yield return Encode("mng-jng", "MNG", "photo:23x17:rgb+photo:9x7:rgba", "-compress JPEG");
        foreach (string name in (string[])["fram", "clip", "loop", "obj", "back", "gp", "m4r"]) yield return FromFile($"dotnet/tests/data/mng/s_{name}.mng", "MNG") with { Name = "mng-" + name };
        yield return Encode("bmp-rgb", "BMP", Rgb);
        yield return Encode("bmp-rgba", "BMP", Rgba);
        yield return Encode("bmp3-palette", "BMP3", Flat, "-type Palette");
        yield return Encode("bmp-rle", "BMP3", "flat:23x17:gray", "-type Palette -compress RLE");
        yield return Encode("bmp2", "BMP2", Rgb);
        yield return Encode("bmp-565", "BMP", Rgb, "-define bmp:subtype=RGB565");
        yield return Encode("dib", "DIB", Rgb);
        yield return Encode("ico", "ICO", Rgba);
        foreach (string name in (string[])["none", "rle", "zip", "piz", "pxr24", "b44a", "dwaa"]) yield return Encode("exr-" + name, "EXR", Rgba, "-compress " + name);
        yield return Encode("exr-luma", "EXR", "photo:24x18:rgba", "-compress dwab -define exr:color-type=YCA");
        yield return Encode("xwd", "XWD", Rgb);
        foreach (string name in (string[])["bits-01", "planes-10", "z12", "mapped"]) yield return FromFile($"dotnet/tests/data/xwd/{name}.xwd", "XWD") with { Name = "xwd-" + name };
        yield return FromFile("dotnet/tests/data/damaged/cut-cube.dds", "DDS") with { Name = "dds-cube" };
        yield return FromFile("dotnet/tests/data/exr/tiles-random.exr", "EXR") with { Name = "exr-tiles" };
        yield return FromFile("dotnet/tests/data/exr/odd-b44.exr", "EXR") with { Name = "exr-odd" };
        yield return Encode("ico-palette", "ICO", Flat, "-type Palette");
        yield return Encode("gif", "GIF", Flat);
        yield return Encode("gif-interlace", "GIF", Flat, "-interlace GIF");
        yield return Encode("gif-animation", "GIF", "flat:23x17:rgb+flat:9x7:rgba+flat:23x17:gray");
        yield return Encode("psd-rgba", "PSD", Rgba, "-depth 8 -compress RLE");
        yield return Encode("psd-zip", "PSD", "photo:23x17:rgba+flat:9x7:rgba", "-compress Zip");
        yield return Encode("psd-palette-alpha", "PSD", "flat:23x17:rgba", "-colors 8 -depth 8");
        yield return Encode("psb-cmyk", "PSB", "photo:23x17:cmyk", "-depth 16 -compress RLE");
        yield return Encode("psd-bilevel", "PSD", Bilevel, "-depth 1");
        yield return Encode("heic", "HEIC", Rgba, "-depth 8");
        yield return Encode("heic-lossless", "HEIC", Rgb, "-depth 8 -quality 100");
        yield return Encode("heic-gray", "HEIC", Gray, "-depth 10");
        foreach (string f in (string[])["grid-alpha", "overlay", "identity", "transform-1", "exif", "item-offset", "in-band-sets", "slices", "transform-skip", "scaling-lists-422", "color-identity"])
            yield return FromFile($"dotnet/tests/data/heif/{f}.heic", "HEIC") with { Name = "heic-" + f };
        yield return Encode("tiff-lzma", "TIFF", Rgb, "-compress LZMA");
        yield return Encode("tiff-lzma-flat", "TIFF", "flat:101x57:rgb", "-compress LZMA");
        yield return Encode("tiff-webp", "TIFF", Rgba, "-depth 8 -compress WebP");
        foreach (string f in (string[])["jif-scan", "strips-420-1", "tables-gray", "tiles-jif-420", "tiles-tables-411", "tiles-narrow-440", "planes-ycc-strips", "planes-rgb-tiles"]) yield return FromFile($"dotnet/tests/data/ojpeg/{f}.tif", "TIFF");
        foreach (string f in Directory.GetFiles(Path.Combine(Paths.Repository, "dotnet/tests/data/tiff"), "*.tif").Order(StringComparer.Ordinal))
            yield return FromFile($"dotnet/tests/data/tiff/{Path.GetFileName(f)}", "TIFF");
        foreach (string f in (string[])["exif-second", "no-index", "three"]) yield return FromFile($"dotnet/tests/data/jpeg/{f}.mpo", "MPO") with { Name = "mpo-" + f };
        yield return Encode("jpeg-colors", "JPEG", Rgb) with { Settings = new() { Options = { ["jpeg:colors"] = "16", ["jpeg:dct-method"] = "float" } } };
        foreach (string f in (string[])["MIFF", "PSD", "TXT"]) yield return Encode($"{f.ToLowerInvariant()}-meta", f, "photo:23x17:rgba/3");
        foreach (string s in (string[])["photo:23x17:rgb/2", "photo:23x17:rgba/3", "photo:23x17:graya/2", "flat:23x17:cmyk/2"])
        {
            string name = $"tiff-meta-{s[(s.LastIndexOf(':') + 1)..].Replace('/', '-')}";
            yield return Encode(name, "TIFF", s);
            if (s.Contains("rgba")) yield return Encode(name + "-planes", "TIFF", s, "-interlace plane -define tiff:alpha=associated");
        }
        yield return Encode("miff-meta-zip", "MIFF", "photo:23x17:rgb/20", "-compress Zip");
        yield return Encode("miff-meta-rle", "MIFF", "photo:23x17:gray/2", "-compress RLE");
        yield return FromFile("dotnet/tests/data/meta5.fl32", "FL32");
        yield return Encode("hdr", "HDR", Rgb);
        yield return Encode("hdr-narrow", "HDR", "photo:7x13:rgb");
        yield return Encode("dpx-10", "DPX", Rgb, "-depth 10");
        yield return Encode("dpx-gray", "DPX", Gray, "-depth 12");
        yield return Encode("cin", "CIN", Rgb, "-depth 10");
        yield return Encode("dds-dxt5", "DDS", Rgba);
        foreach (string f in (string[])["bc7", "ati2", "cube", "rgba4444"]) yield return FromFile($"dotnet/tests/data/dds/{f}.dds", "DDS");
        foreach (string f in (string[])["SUN", "AAI", "AVS", "MTV"])
        {
            yield return Encode(f.ToLowerInvariant(), f, Rgba);
            yield return Encode(f.ToLowerInvariant() + "-bilevel", f, Bilevel);
        }
        yield return Encode("sun-palette", "SUN", Flat, "-type Palette");
        yield return Encode("sun-rle", "SUN", Flat, "-compress RLE");
        yield return Encode("xbm", "XBM", Bilevel);
        yield return Encode("xpm", "XPM", Flat);
        yield return Encode("xpm-wide", "XPM", Rgba);
        yield return Encode("wbmp", "WBMP", Bilevel);
        yield return Encode("otb", "OTB", Bilevel);
        yield return Encode("art", "ART", Bilevel);
        yield return Encode("hrz", "HRZ", Rgb);
        yield return Encode("mono", "MONO", Bilevel, "-size 23x17");
        yield return Encode("map", "MAP", Flat, "-size 23x17+8 -depth 8 -colors 8");
        yield return Encode("uyvy", "UYVY", Rgb, "-size 24x17");
        yield return Encode("yuv", "YUV", "photo:24x18:rgb", "-size 24x18 -depth 8");
        yield return Encode("yuv-422", "YUV", "photo:24x18:rgb", "-size 24x18 -depth 16 -sampling-factor 2x1");
        foreach (string f in (string[])["bit.viff", "f64-rgb.viff", "i16-map.viff", "i16.fits", "f32-planes.fits", "real.vicar", "doub.vicar"])
            yield return FromFile("dotnet/tests/data/science/" + f, Path.GetExtension(f)[1..].ToUpperInvariant());
        foreach (string f in Directory.EnumerateFiles(Path.Combine(Paths.Repository, "dotnet/tests/data/readonly")).Order())
            if (new FileInfo(f).Length < 5000) yield return FromFile("dotnet/tests/data/readonly/" + Path.GetFileName(f), Path.GetExtension(f)[1..].ToUpperInvariant());
        yield return Encode("txt", "TXT", Flat, "-resize 12x8!");
        yield return FromFile("dotnet/tests/data/levels.pcd", "PCD") with { Settings = new() { FirstScene = 5 } };
        yield return Encode("sixel", "SIXEL", Rgba);
        yield return Encode("palm-fax", "PALM", Flat, "-compress Fax");
        yield return Encode("ipl", "IPL", Rgb);
        yield return Encode("fl32", "FL32", Rgba);
        yield return new("inline", "INLINE", "data:image/gif;base64,R0lGODlhAQABAIAAAAUEBAAAACwAAAAAAQABAAACAkQBADs="u8.ToArray(), new());
        yield return new("msl", "MSL", MslTests.Script, new());
        yield return Encode("viff", "VIFF", Rgba);
        yield return Encode("qoi", "QOI", Rgba);
        yield return Encode("farbfeld", "FARBFELD", Rgba);
        yield return Encode("tga", "TGA", Rgba);
        yield return Encode("tga-rle", "TGA", Flat, "-compress RLE");
        yield return Encode("tga-rle-palette", "TGA", Flat, "-compress RLE -type Palette");
        yield return Encode("tga-1555", "TGA", Rgba, "-depth 5");
        yield return Encode("pcx", "PCX", Rgb);
        yield return Encode("pcx-palette", "PCX", Flat, "-type Palette");
        yield return Encode("pcx-palette8", "PCX", "photo:9x7:rgb", "-type Palette");
        yield return Encode("dcx", "DCX", "photo:9x7:rgb");
        yield return Encode("sgi-rle", "SGI", Rgb, "-depth 8");
        yield return Encode("sgi-raw", "SGI", Rgba);
        yield return Encode("rgb", "RGB", Rgb, "-size 23x17 -depth 8");
        yield return Encode("graya-line", "GRAYA", GrayA, "-size 23x17 -depth 16 -interlace Line");
        yield return Encode("cmyk", "RGBA", Rgba, "-size 23x17 -depth 8") with { Name = "cmyk", Format = "CMYK" };
        yield return Encode("gray1", "GRAY", Bilevel, "-size 23x17 -depth 1");
        yield return Encode("miff", "MIFF", Rgb);
        yield return Encode("miff-rle", "MIFF", Flat, "-depth 8 -compress RLE");
        yield return Encode("miff-zip", "MIFF", Rgba, "-compress Zip");
        yield return Encode("miff-palette", "MIFF", Flat, "-depth 8 -type Palette");
        yield return Encode("miff-bzip", "MIFF", Rgba, "-depth 8 -compress BZip");
        yield return Encode("miff-bzip-flat", "MIFF", Flat, "-depth 8 -compress BZip");
        yield return Encode("miff-lzma", "MIFF", Rgba, "-depth 8 -compress LZMA");
        yield return Encode("webp-sequence", "WEBP", "photo:23x17:rgba+flat:23x17:rgba+photo:23x17:rgb", "-quality 60");
        yield return Encode("miff-sequence", "MIFF", "photo:9x7:rgb+flat:9x7:gray", "-depth 8");
        yield return FromFile("PerlMagick/t/input.miff", "MIFF");
        yield return FromFile("tests/input_256c.miff", "MIFF");
        yield return FromFile("PerlMagick/t/input.tga", "TGA");
        yield return FromFile("PerlMagick/t/input.pcx", "PCX");
        yield return FromFile("PerlMagick/t/input.sgi", "SGI");
        yield return Encode("jxl", "JXL", Rgba, "-quality 100");
        yield return Encode("jxl-lossy", "JXL", "photo:40x33:rgba", "-quality 80");
        yield return Encode("jxl-gray", "JXL", GrayA, "-quality 100 -define jxl:effort=3");
        yield return Encode("jxl-animation", "JXL", "photo:23x17:rgba+noise:23x17:rgba", "-delay 20 -quality 100");
        foreach (string f in Directory.EnumerateFiles(Path.Combine(Paths.Repository, "dotnet/tests/data/jxl")).Order())
            if (new FileInfo(f).Length < 9500) yield return FromFile("dotnet/tests/data/jxl/" + Path.GetFileName(f), "JXL");
    }

    public static TheoryData<string> Names() => [.. Seeds.Value.Keys];

    private static void Decode(Seed seed, ReadOnlyMemory<byte> data, string what)
    {
        long time = Stopwatch.GetTimestamp(), allocated = GC.GetTotalAllocatedBytes();
        try
        {
            // The coder itself: ImageFile must not be needed to translate exceptions.
            foreach (Image i in ImageFile.Find(seed.Format)!.Read(data, seed.Format, seed.Settings)) i.Dispose();
        }
        catch (MagickException) { }
        catch (Exception e) { Assert.Fail($"{seed.Name}, {what}: {e}"); }
        allocated = GC.GetTotalAllocatedBytes() - allocated;
        Assert.True(Stopwatch.GetElapsedTime(time).TotalSeconds < 10, $"{seed.Name}, {what}: took {Stopwatch.GetElapsedTime(time)}");
        // The checked pools never use an array again, so the total says nothing then.
        // In JBIG a stripe of blank lines takes two bytes: there, small files can well be large images.
        Assert.True(PoolCheck.Enabled || allocated < (seed.Format is "JBIG" or "JBG" or "BIE" ? 1024L : 256L) << 20, $"{seed.Name}, {what}: allocated {allocated >> 20} MB for {data.Length} bytes");
    }

    [Theory, MemberData(nameof(Names))]
    public void IntactFilesDecode(string name)
    {
        Seed s = Seeds.Value[name];
        List<Image> images = ImageFile.Find(s.Format)!.Read(s.Data, s.Format, s.Settings);
        Assert.NotEmpty(images);
        foreach (Image i in images) i.Dispose();
    }

    [Theory, MemberData(nameof(Names))]
    public void TruncatedFiles(string name)
    {
        Seed s = Seeds.Value[name];
        for (int n = 0; n < s.Data.Length; n += n < 1200 ? 1 : 1 + s.Data.Length / 300) Decode(s, s.Data.AsMemory(0, n), $"cut to {n}");
    }

    [Theory, MemberData(nameof(Names))]
    public void DamagedFiles(string name)
    {
        Seed s = Seeds.Value[name];
        Random random = new(20240607);
        byte[] data = new byte[s.Data.Length];
        for (int round = 0; round < 3000; round++)
        {
            s.Data.CopyTo(data, 0);
            // Headers matter most, so half of the damage goes there.
            int count = 1 + random.Next(3);
            List<string> what = [];
            for (int i = 0; i < count; i++)
            {
                int at = random.Next(random.Next(2) == 0 ? Math.Min(140, data.Length) : data.Length);
                data[at] = random.Next(4) switch
                {
                    0 => 0, 1 => 255, 2 => (byte)(data[at] ^ 1 << random.Next(8)), _ => (byte)random.Next(256),
                };
                what.Add($"[{at}]={data[at]}");
            }
            if (name.StartsWith("png") && round % 4 != 0) RepairChecksums(data);
            if (name.Contains("lerc0") && round % 4 != 0) RepairLercChecksums(data);
            Decode(s, data, string.Join(' ', what));
        }
    }

    /// <summary>Damaged sizes of old-style JPEG data, of which the first once took 256 MB: a few bytes too much, or not, by what the pool held.</summary>
    [Theory]
    [InlineData("jif-scan", 1258, 8, 105, 242, 51, 15)]
    [InlineData("tiles-narrow-411", 130, 255, 1550, 4)]
    [InlineData("jif-422", 1348, 4, 1234, 0)]
    [InlineData("tiles-jif-422", 1456, 2)]
    public void OldJpegSizesAreBounded(string name, params int[] damage)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(Paths.Repository, $"dotnet/tests/data/ojpeg/{name}.tif"));
        for (int i = 0; i < damage.Length; i += 2) data[damage[i]] = (byte)damage[i + 1];
        long allocated = GC.GetTotalAllocatedBytes();
        try { foreach (Image i in ImageFile.Find("TIFF")!.Read(data, "TIFF", new())) i.Dispose(); }
        catch (MagickException) { }
        allocated = GC.GetTotalAllocatedBytes() - allocated;
        Assert.True(PoolCheck.Enabled || allocated < 100 << 20, $"allocated {allocated >> 20} MB");
    }

    /// <summary>Recomputes the CRC of every chunk, so that damage gets past that check.</summary>
    /// <summary>Programs get the message of an index that the palette lacks; a caller of the library gets the image.</summary>
    [Theory]
    [InlineData("index.miff", "MIFF", true)]
    [InlineData("index.png", "PNG", true)]
    [InlineData("cut-cube.dds", "DDS", true)]
    [InlineData("cut.cin", "CIN", false)]
    [InlineData("long.ras", "RAS", false)]
    public void KnownDamage(string name, string format, bool isReadable)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(Paths.Repository, "dotnet/tests/data/damaged", name));
        if (isReadable) foreach (Image image in ImageFile.Read(data, format)) image.Dispose();
        else Assert.Throws<MagickException>(() => ImageFile.Read(data, format));
    }

    /// <summary>No case for the harness: the original cannot read floating-point files that it wrote.</summary>
    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void FloatingPointFitsFilesAreReadBack(int depth)
    {
        Seed file = Encode("fits", "FITS", "photo:13x9:rgb", $"-define quantum:format=floating-point -depth {depth}");
        using Image image = TestImages.Load("photo:13x9:rgb")[0];
        // One gray image for each plane.
        List<Image> back = ImageFile.Read(file.Data, "FITS");
        Assert.Equal(3, back.Count);
        for (int c = 0; c < 3; c++)
            using (back[c])
                for (int y = 0; y < image.Height; y++)
                    for (int x = 0; x < image.Width; x++) Assert.Equal(image.Row(y)[3 * x + c], back[c].Row(y)[x], 1.0);
    }

    private static void RepairChecksums(byte[] png)
    {
        for (long at = 8; at + 12 <= png.Length;)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan((int)at));
            if (at + 12 + length > png.Length) return;
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan((int)(at + 8 + length)), Crc32.HashToUInt32(png.AsSpan((int)at + 4, (int)length + 4)));
            at += 12 + length;
        }
    }

    private static void RepairLercChecksums(byte[] file)
    {
        for (int at = 0; file.AsSpan(at).IndexOf("Lerc2 "u8) is >= 0 and int next; at += 6)
        {
            at += next;
            if (file.Length < at + 38) return;
            // The size of the blob, checksum and what precedes it included.
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 34));
            if (size > 38 && size <= file.Length - at) BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at + 10), Coders.Lossy.Lerc.Checksum(file.AsSpan(at + 14, size - 14)));
        }
    }

    [Theory, MemberData(nameof(Names))]
    public void RandomData(string name)
    {
        Seed s = Seeds.Value[name];
        Random random = new(7);
        for (int round = 0; round < 300; round++)
        {
            byte[] data = new byte[random.Next(600)];
            random.NextBytes(data);
            // Keep the signature.
            s.Data.AsSpan(0, Math.Min(Math.Min(s.Data.Length, data.Length), round % 3 * 20)).CopyTo(data);
            Decode(s, data, $"random {round}");
        }
    }
}

/// <summary>The allocation count is that of the whole process, so nothing else may run meanwhile.</summary>
[CollectionDefinition(DisableParallelization = true)]
public class MeasuresAllocations;
