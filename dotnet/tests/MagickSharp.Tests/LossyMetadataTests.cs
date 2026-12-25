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

    /// <summary>Attributes that agree with the profile, because writing brings it up to date.</summary>
    private static void AddExif(Image image)
    {
        ImageAttributes a = image.Attributes;
        a.Profiles["exif"] = Exif();
        (a.Orientation, a.ResolutionX, a.ResolutionY, a.Units) = (Orientation.RightTop, 144, 72, ResolutionUnits.PixelsPerInch);
    }

    private static readonly byte[] Xmp = Encoding.UTF8.GetBytes("<?xpacket begin=''?><x:xmpmeta xmlns:x='adobe:ns:meta/'/><?xpacket end=\"w\"?>");

    [Theory]
    [InlineData("JPEG")]
    public void WrittenMetadataIsReadByTheOriginal(string format)
    {
        using Image image = new(16, 16);
        image.Attributes.Properties["comment"] = "a comment";
        AddExif(image);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TiffMetadataIsReadByTheOriginal(bool bigEndian)
    {
        using Image image = new(16, 16);
        ImageAttributes a = image.Attributes;
        a.Properties["comment"] = "a comment";
        a.Properties["label"] = "a label";
        byte[] icc = Blob(150_001, 1), iptc = [0x1c, 2, 5, 0, 3, .. "abc"u8];
        (a.Profiles["icc"], a.Profiles["iptc"], a.Profiles["xmp"]) = (icc, iptc, Xmp);
        (a.ResolutionX, a.ResolutionY, a.Units, a.Orientation) = (118.11, 300, ResolutionUnits.PixelsPerCentimeter, Orientation.LeftBottom);
        MagickSettings settings = new();
        settings.Options["tiff:endian"] = bigEndian ? "msb" : "lsb";
        settings.Options["tiff:artist"] = "someone";
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "TIFF", settings);

        using MagickImage check = new(w.WrittenSpan);
        Assert.Equal("a comment", check.Comment);
        Assert.Equal("a label", check.Label);
        Assert.Equal("someone", check.GetAttribute("tiff:artist"));
        Assert.Equal(icc, check.GetProfile("icc")!.ToByteArray());
        Assert.Equal(Xmp, check.GetProfile("xmp")!.ToByteArray());
        using Image back = ImageFile.Read(w.WrittenMemory)[0];
        a = back.Attributes;
        foreach (string name in check.ProfileNames) Assert.Equal(check.GetProfile(name)!.ToByteArray(), a.Profiles[name]);
        Assert.Equal(check.ProfileNames.Order(), a.Profiles.Keys.Order());
        Assert.Equal((int)check.Orientation, (int)a.Orientation);
        Assert.Equal((check.Density.X, check.Density.Y), (a.ResolutionX, a.ResolutionY));
        Assert.Equal((int)check.Density.Units, (int)a.Units);
        foreach (string name in check.AttributeNames.Where(n => n.StartsWith("tiff:") && n != "tiff:strip-offsets"))
            Assert.Equal((name, check.GetAttribute(name)), (name, a.Properties.GetValueOrDefault(name)));
    }

    [Theory]
    [InlineData(75)]
    [InlineData(100)]
    public void WebPProfilesOfTheOriginalAreRead(uint quality)
    {
        using MagickImage source = new(MagickColors.Teal, 33, 21) { Quality = quality };
        source.SetProfile(ColorProfiles.SRGB);
        source.SetProfile(new ImageProfile("exif", Exif()));
        source.SetProfile(new ImageProfile("xmp", Xmp));
        byte[] file = source.ToByteArray(MagickFormat.WebP);
        using MagickImage check = new(file);
        using Image image = ImageFile.Read(file)[0];
        ImageAttributes a = image.Attributes;
        Assert.Equal(check.ProfileNames.Order(), a.Profiles.Keys.Order());
        foreach (string name in check.ProfileNames) Assert.Equal(check.GetProfile(name)!.ToByteArray(), a.Profiles[name]);
        Assert.Equal((int)check.Orientation, (int)a.Orientation);
        Assert.Equal((check.Density.X, check.Density.Y), (a.ResolutionX, a.ResolutionY));
        Assert.Equal((int)check.Quality, a.Quality);
    }

    [Theory]
    [InlineData(75)]
    [InlineData(100)]
    public void WebPAnimationsOfTheOriginalAreRead(uint quality)
    {
        using MagickImageCollection source = [];
        for (int i = 0; i < 5; i++)
        {
            MagickImage frame = new(new MagickColor(0, 40, 200, 90), 64, 48) { Quality = quality, AnimationDelay = (uint)(5 + i), AnimationIterations = 3 };
            using MagickImage spot = new(MagickColors.Red, 11, 9);
            frame.Composite(spot, 7 * i + 3, 5 * i + 2, CompositeOperator.Over);
            source.Add(frame);
        }
        byte[] file = source.ToByteArray(MagickFormat.WebP);
        using MagickImageCollection check = new(file);
        List<Image> images = ImageFile.Read(file);
        Assert.Equal(check.Count, images.Count);
        for (int i = 0; i < images.Count; i++)
        {
            ImageAttributes a = images[i].Attributes;
            Assert.Equal((check[i].Width, check[i].Height), ((uint)images[i].Width, (uint)images[i].Height));
            Assert.Equal((check[i].Page.X, check[i].Page.Y, (int)check[i].Page.Width, (int)check[i].Page.Height), (a.Page.X, a.Page.Y, a.Page.Width, a.Page.Height));
            Assert.Equal((int)check[i].AnimationDelay, (int)a.Delay);
            Assert.Equal(check[i].HasAlpha, images[i].HasAlpha);
            float[] expected = check[i].GetPixels().GetValues()!;
            for (int y = 0, at = 0; y < images[i].Height; y++)
                foreach (float v in images[i].Row(y)) Assert.Equal(expected[at++], v);
            images[i].Dispose();
        }
        Assert.Equal((int)check[0].AnimationIterations, (int)images[0].Attributes.Iterations);
    }

    [Theory]
    [InlineData(75, false)]
    [InlineData(75, true)]
    [InlineData(100, false)]
    [InlineData(100, true)]
    public void WebPProfilesAreReadByTheOriginal(int quality, bool alpha)
    {
        using Image image = new(33, 21, Colorspace.sRGB, alpha);
        byte[] icc = Blob(1501, 1);
        ImageAttributes a = image.Attributes;
        (a.Quality, a.Profiles["icc"], a.Profiles["xmp"]) = (quality, icc, Xmp);
        AddExif(image);
        using PooledBufferWriter w = new();
        ImageFile.Write([image], w, "WEBP");
        using MagickImage check = new(w.WrittenSpan);
        Assert.Equal((33u, 21u, alpha), (check.Width, check.Height, check.HasAlpha));
        Assert.Equal(icc, check.GetProfile("icc")!.ToByteArray());
        Assert.Equal(Exif(), check.GetProfile("exif")!.ToByteArray());
        Assert.Equal(Xmp, check.GetProfile("xmp")!.ToByteArray());
        Assert.Equal(6, (int)check.Orientation);
    }

    [Theory]
    [InlineData(75, false)]
    [InlineData(75, true)]
    [InlineData(100, false)]
    [InlineData(100, true)]
    public void WebPAnimationsAreReadByTheOriginal(int quality, bool alpha)
    {
        const int Width = 64, Height = 48;
        List<Image> images = [];
        for (int i = 0; i < 5; i++)
        {
            Image image = new(Width, Height, Colorspace.sRGB, alpha);
            for (int y = 0; y < Height; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int x = 0; x < Width; x++)
                {
                    bool spot = x >= 7 * i + 3 && x < 7 * i + 14 && y >= 5 * i + 2 && y < 5 * i + 11;
                    Span<float> p = row[(x * image.Channels)..];
                    (p[0], p[1], p[2]) = spot ? (65535f, 0f, 0f) : (0, 40 * 257f, 200 * 257f);
                    if (alpha) p[3] = spot ? 65535 : x < 32 ? 90 * 257 : 65535;
                }
            }
            (image.Attributes.Quality, image.Attributes.Delay, image.Attributes.Iterations) = (quality, 5 + i, 3);
            images.Add(image);
        }
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "WEBP");
        using MagickImageCollection check = new(w.WrittenSpan);
        Assert.Equal(5, check.Count);
        Assert.Equal(3, (int)check[0].AnimationIterations);
        check.Coalesce();
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal((10 * (5 + i), 1000), ((int)check[i].AnimationDelay, check[i].AnimationTicksPerSecond));
            using IPixelCollection<float> pixels = check[i].GetPixels();
            double error = 0;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    IMagickColor<float> c = pixels.GetPixel(x, y).ToColor()!;
                    ReadOnlySpan<float> p = images[i].Row(y).Slice(x * images[i].Channels, images[i].Channels);
                    foreach (float d in (ReadOnlySpan<float>)[c.R - p[0], c.G - p[1], c.B - p[2], alpha ? c.A - p[3] : 0]) error += (double)d * d;
                }
            error = Math.Sqrt(error / (Width * Height * 4));
            Assert.True(error <= (quality == 100 ? 0 : 3000), $"frame {i}: rmse {error}");
            images[i].Dispose();
        }
    }
}
