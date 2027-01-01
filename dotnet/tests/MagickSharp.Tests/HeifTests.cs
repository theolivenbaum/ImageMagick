using System.Buffers;
using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Coders.Heif;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>What HEIF files hold that cannot be compared with the original.</summary>
public class HeifTests
{
    private static List<Image> Read(string name) => ImageFile.ReadFile(Path.Combine(Paths.Repository, "dotnet/tests/data/heif", name + ".heic"));

    private static void Same(Image a, Image b)
    {
        Assert.Equal((a.Width, a.Height, a.Channels), (b.Width, b.Height, b.Channels));
        for (int y = 0; y < a.Height; y++) Assert.True(a.Row(y).SequenceEqual(b.Row(y)));
    }

    /// <summary>Data as a part of another item: the original does not know this one.</summary>
    [Fact]
    public void DataInAnotherItem()
    {
        using Image a = Read("item-offset")[0], b = Read("old-numbers")[0];
        Same(a, b);
    }

    [Fact]
    public void MetadataSurvives()
    {
        MagickSettings settings = new();
        using Image image = Read("exif")[0];
        byte[] exif = image.Attributes.Profiles["exif"], xmp = image.Attributes.Profiles["xmp"];
        settings.Quality = 100;
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "HEIC", settings);
        using Image back = ImageFile.Read(w.WrittenSpan.ToArray(), "HEIC")[0];
        // Apart from orientation and units, which writing brings up to date as in the original.
        Assert.Equal(exif.Length, back.Attributes.Profiles["exif"].Length);
        Assert.Equal(xmp, back.Attributes.Profiles["xmp"]);
    }

    [Theory]
    [InlineData("heic:cicp=3/3/3/1", "Unknown error (2.133)")]
    [InlineData("heic:cicp=1/13/0/1 heic:chroma=420", "conflicts with identity matrix")]
    [InlineData("heic:cicp=1/13/8/1 heic:chroma=444", "Unsupported color conversion")]
    public void ContradictoryOptionsAreRefused(string options, string message)
    {
        MagickSettings settings = new();
        foreach (string[] o in options.Split(' ').Select(static o => o.Split('='))) settings.Options[o[0]] = o[1];
        using Image image = TestImages.Load("photo:20x20:rgb")[0];
        using PooledBufferWriter w = new();
        Assert.Contains(message, Assert.Throws<MagickException>(() => ImageFile.Write([image], w, "HEIC", settings)).Message);
    }

    /// <summary>The same file whatever the number of threads.</summary>
    [Fact]
    public void EncodingIsDeterministic()
    {
        using Image image = TestImages.Load("photo:301x203:rgba")[0];
        byte[] first = Encode();
        for (int i = 0; i < 3; i++) Assert.Equal(first, Encode());

        byte[] Encode()
        {
            using PooledBufferWriter w = new();
            ImageFile.Write([image], w, "HEIC", new());
            return w.WrittenSpan.ToArray();
        }
    }

    private static byte[] Data(string name) => File.ReadAllBytes(Path.Combine(Paths.Repository, "dotnet/tests/data/heif", name + ".heic"));

    /// <summary>A meta box without its version, and one that is cut off within it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void EmptyMetaBoxIsRefused(int length)
    {
        byte[] data = [.. HeifWriter.Box("ftyp", [.. "heic\0\0\0\0mif1heic"u8]), .. HeifWriter.Box("meta", new byte[length])];
        Assert.Throws<MagickException>(() => ImageFile.Read(data, "HEIC"));
    }

    /// <summary>The original uses the associations that are there when the box announces more of them.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(14)]
    public void TooManyAssociationsAnnounced(int position)
    {
        byte[] data = Data("color-bt2020");
        int at = data.AsSpan().IndexOf("ipma"u8);
        data[at + position] = 0x4b;
        using Image a = Read("color-bt2020")[0], b = ImageFile.Read(data, "HEIC")[0];
        Same(a, b);
    }

    private static void Number(ArrayBufferWriter<byte> w, int bytes, long value)
    {
        for (int i = bytes - 1; i >= 0; i--) w.Write([(byte)(value >> 8 * i)]);
    }

    /// <summary>A file whose first item is made of others. All coded items are hidden and share the data of one 64x64 picture.</summary>
    private static byte[] Derived(string type, byte[] description, int coded, int others, ReadOnlySpan<int> sources)
    {
        using Image flat = TestImages.Load("flat:64x64:rgb")[0];
        IHeifCodec codec = HeifCodecs.ForBrand("avif")!;
        using YuvPicture picture = RgbToYuv.FromRgb(flat, ChromaFormat.Yuv420, 8, NclxColor.Default, ChromaDownsampling.Default);
        EncodedPicture tile = codec.Encode(picture, new() { Quality = 50 });
        byte[] file = HeifWriter.Box("ftyp", [.. "avif\0\0\0\0mif1avif"u8]), mdat = HeifWriter.Box("mdat", [.. description, .. tile.Data]);
        int count = 1 + coded + others, start = file.Length + 8;
        ArrayBufferWriter<byte> places = new(), names = new(), properties = new(), references = new();
        Number(places, 8, 0x4400L << 16 | count);
        Number(names, 6, count);
        Number(properties, 8, coded);
        for (int i = 1; i <= count; i++)
        {
            bool first = i == 1, other = i > 1 + coded;
            Number(places, 2, i);
            Number(places, 4, 1);
            Number(places, 4, first ? start : start + description.Length);
            Number(places, 4, first ? description.Length : other ? 1 : tile.Data.Length);
            string name = first ? type : other ? "Exif" : codec.ItemTypes[0];
            byte[] entry = [2, 0, 0, (byte)(first ? 0 : 1), (byte)(i >> 8), (byte)i, 0, 0, .. System.Text.Encoding.ASCII.GetBytes(name), 0];
            names.Write(HeifWriter.Box("infe", entry));
            if (first || other) continue;
            Number(properties, 2, i);
            Number(properties, 2, 0x181);
        }
        Number(references, 8, 1L << 16 | (uint)sources.Length);
        foreach (int s in sources) Number(references, 2, s);
        byte[] meta = HeifWriter.Box("meta", [0, 0, 0, 0, .. HeifWriter.Box("pitm", 0, 0, 0, 0, 0, 1), .. HeifWriter.Box("iloc", places.WrittenSpan),
            .. HeifWriter.Box("iinf", names.WrittenSpan),
            .. HeifWriter.Box("iprp", [.. HeifWriter.Box("ipco", HeifWriter.Box(codec.ConfigType, tile.Config)), .. HeifWriter.Box("ipma", properties.WrittenSpan)]),
            .. HeifWriter.Box("iref", [0, 0, 0, 0, .. HeifWriter.Box("dimg", references.WrittenSpan[4..])])]);
        return [.. file, .. mdat, .. meta];
    }

    private static byte[] GridOf(int rows, int columns, int width, int height)
        => [0, 0, (byte)(rows - 1), (byte)(columns - 1), (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height];

    /// <summary>A tile that occurs twice is against the standard, and would let a small file order a lot of work.</summary>
    [Fact]
    public void RepeatedTilesAreRefused()
    {
        using Image image = ImageFile.Read(Derived("grid", GridOf(1, 2, 128, 64), 2, 0, [2, 3]), "AVIF")[0];
        Assert.Equal((128, 64), (image.Width, image.Height));
        Assert.Contains("double references", Assert.Throws<MagickException>(() => ImageFile.Read(Derived("grid", GridOf(1, 2, 128, 64), 2, 0, [2, 2]), "AVIF")).Message);
    }

    /// <summary>Looking for the alpha channel of each tile among all items took a minute.</summary>
    [Fact]
    public void ManyTilesAndItems()
    {
        int[] tiles = [.. Enumerable.Range(2, 100 * 100)];
        byte[] data = Derived("grid", GridOf(100, 100, 6400, 64), tiles.Length, 50000, tiles);
        long time = Stopwatch.GetTimestamp();
        using Image image = ImageFile.Read(data, "AVIF")[0];
        Assert.Equal((6400, 64), (image.Width, image.Height));
        Assert.True(Stopwatch.GetElapsedTime(time).TotalSeconds < 10, $"took {Stopwatch.GetElapsedTime(time)}");
    }

    /// <summary>The canvas of an overlay comes from a header alone.</summary>
    [Theory]
    [InlineData(300, 200, true)]
    [InlineData(20000, 16000, false)]
    public void OverlayCanvasNeedsData(int width, int height, bool valid)
    {
        byte[] data = Derived("iovl", [0, 0, 0, 0, 0, 0, 0, 0, 0xff, 0xff, (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height, 0, 0, 0, 0], 1, 0, [2]);
        if (!valid)
        {
            Assert.Throws<MagickException>(() => ImageFile.Read(data, "AVIF"));
            return;
        }
        using Image image = ImageFile.Read(data, "AVIF")[0];
        Assert.Equal((width, height), (image.Width, image.Height));
    }
}
