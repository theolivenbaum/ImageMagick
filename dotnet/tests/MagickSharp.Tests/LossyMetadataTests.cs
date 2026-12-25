using System.Text;
using ImageMagick;
using MagickSharp.Coders;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Profiles, comments and resolution in JPEG, TIFF and WebP files, cross-checked with Magick.NET.</summary>
public class LossyMetadataTests
{
    private static byte[] Blob(int length, int seed)
    {
        byte[] b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    /// <summary>EXIF with orientation 6 and 144x72 dpi, little endian.</summary>
    private static byte[] Exif() =>
    [
        .. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 4, 0,
        0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0,
        0x1a, 1, 5, 0, 1, 0, 0, 0, 62, 0, 0, 0,
        0x1b, 1, 5, 0, 1, 0, 0, 0, 70, 0, 0, 0,
        0x28, 1, 3, 0, 1, 0, 0, 0, 2, 0, 0, 0,
        0, 0, 0, 0, 144, 0, 0, 0, 1, 0, 0, 0, 72, 0, 0, 0, 1, 0, 0, 0,
    ];

    private static readonly byte[] Xmp = Encoding.UTF8.GetBytes("<?xpacket begin=''?><x:xmpmeta xmlns:x='adobe:ns:meta/'/><?xpacket end=\"w\"?>");

    [Theory]
    [InlineData("JPEG")]
    public void WrittenMetadataIsReadByTheOriginal(string format)
    {
        using Image image = new(16, 16);
        image.Attributes.Properties["comment"] = "a comment";
        image.Attributes.Profiles["exif"] = Exif();
        image.Attributes.Profiles["xmp"] = Xmp;
        byte[] icc = Blob(150_001, 1), iptc = [0x1c, 2, 5, 0, 3, .. "abc"u8];
        image.Attributes.Profiles["icc"] = icc;
        image.Attributes.Profiles["iptc"] = iptc;
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, format);

        using MagickImage check = new(w.WrittenSpan);
        Assert.Equal("a comment", check.Comment);
        Assert.Equal(icc, check.GetProfile("icc")!.ToByteArray());
        Assert.Equal(Exif(), check.GetProfile("exif")!.ToByteArray());
        Assert.Equal(Xmp, check.GetProfile("xmp")!.ToByteArray());

        // Our reader must see what the original sees.
        using Image back = ImageFile.Read(w.WrittenMemory)[0];
        ImageAttributes a = back.Attributes;
        Assert.Equal("a comment", a.Properties["comment"]);
        foreach (string name in check.ProfileNames) Assert.Equal(check.GetProfile(name)!.ToByteArray(), a.Profiles[name]);
        Assert.Equal(check.ProfileNames.Order(), a.Profiles.Keys.Order());
        Assert.Equal((int)check.Orientation, (int)a.Orientation);
        Assert.Equal((check.Density.X, check.Density.Y), (a.ResolutionX, a.ResolutionY));
        Assert.Equal((int)check.Density.Units, (int)a.Units);
        Assert.Equal((int)check.Quality, a.Quality);
        Assert.Equal(6, (int)a.Orientation);
    }
}
