using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Coders.Lossy;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>JNG: JPEG colours with separate transparency, in PNG chunks (coders/png.c).</summary>
internal sealed class JngCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["JNG"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith(JngDecoder.Signature);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        if (!Matches(data.Span) || data.Length < 147) throw MngDecoder.Error("improper image header");
        ByteReader r = new(data.Span) { Position = 8 };
        return [JngDecoder.Decode(ref r)];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        output.Write(JngDecoder.Signature);
        Write(images[0], output, settings, isEmbedded: false, primaries: true, resolution: true);
    }

    /// <summary>WriteOneJNGImage()</summary>
    internal static void Write(Image image, IBufferWriter<byte> output, MagickSettings settings, bool isEmbedded, bool primaries, bool resolution)
    {
        ImageAttributes a = image.Attributes;
        if (image.Width > 65500 || image.Height > 65500) throw new MagickException("width or height exceeds limit");
        ImageType type = settings.ImageType;
        bool transparent = image.HasAlpha || type is ImageType.GrayscaleAlpha or ImageType.TrueColorAlpha;
        int wanted = settings.Quality is > 0 and { } q ? q : 75, quality = wanted % 1000, alphaQuality = wanted >= 1000 ? wanted / 1000 : wanted;
        bool alphaAsJpeg = transparent && (IsJpeg(a.Compression) || !isEmbedded && IsJpeg(settings.Compression));
        bool gray = type is not (ImageType.TrueColor or ImageType.TrueColorAlpha) && CoderSupport.IdentifyGray(image) != GrayKind.Color;

        using PooledBufferWriter alpha = new();
        if (transparent)
        {
            using Image opacity = Opacity(image);
            opacity.Attributes.Quality = alphaQuality;
            MagickSettings own = settings.Clone();
            own.Interlace = Interlace.None;
            own.Type = "Grayscale";
            if (alphaAsJpeg) new JpegCoder().Write([opacity], alpha, "JPEG", own);
            else
            {
                opacity.Attributes.Artifacts["png:exclude-chunks"] = "all";
                PngEncoder.Write(opacity, alpha, "PNG", own);
            }
        }

        bool interlaced = settings.Interlace is not (null or Interlace.None);
        Span<byte> t = stackalloc byte[16];
        BinaryPrimitives.WriteInt32BigEndian(t, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(t[4..], image.Height);
        t[8] = (byte)((transparent ? 14 : 10) - (gray ? 2 : 0));
        t[9] = t[10] = 8;
        t[11] = interlaced ? (byte)8 : (byte)0;
        t[12] = !transparent ? (byte)0 : alphaAsJpeg ? (byte)8 : alpha.WrittenSpan[24];
        t[13] = alphaAsJpeg ? (byte)8 : (byte)0;
        t[14] = t[15] = 0;
        PngEncoder.Chunk(output, "JHDR"u8, t);
        if (transparent)
        {
            PixelColor b = a.Background;
            ReadOnlySpan<byte> color = [0, Quantum.ToByte((float)b.Red), 0, Quantum.ToByte((float)b.Green), 0, Quantum.ToByte((float)b.Blue)];
            PngEncoder.Chunk(output, "bKGD"u8, gray ? color[..2] : color);
        }
        if (MngCoder.IsStandard(image)) MngCoder.WriteIntent(output, a);
        else
        {
            if (a.Gamma != 0) MngCoder.WriteGamma(output, a);
            if (primaries && a.Chromaticity.RedX != 0) MngCoder.WritePrimaries(output, a);
        }
        if (resolution && a.ResolutionX != 0 && a.ResolutionY != 0) MngCoder.WriteResolution(output, a);
        if (!isEmbedded && (a.Page.X != 0 || a.Page.Y != 0))
        {
            BinaryPrimitives.WriteInt32BigEndian(t, a.Page.X);
            BinaryPrimitives.WriteInt32BigEndian(t[4..], a.Page.Y);
            t[8] = 0;
            PngEncoder.Chunk(output, "oFFs"u8, t[..9]);
        }
        if (alphaAsJpeg) PngEncoder.Chunk(output, "JDAA"u8, alpha.WrittenSpan);
        else if (transparent)
            for (ReadOnlySpan<byte> s = alpha.WrittenSpan[8..]; s.Length >= 12;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(s) + 12;
                if (s.Slice(4, 4).SequenceEqual("IDAT"u8)) output.Write(s[..length]);
                s = s[length..];
            }
        using (Image colors = image.Clone())
        using (PooledBufferWriter jpeg = new())
        {
            MagickSettings own = settings.Clone();
            if (gray) own.Type = "Grayscale";
            if (isEmbedded) own.Compression = null;
            colors.Attributes.Quality = quality;
            new JpegCoder().Write([colors], jpeg, "JPEG", own);
            PngEncoder.Chunk(output, "JDAT"u8, jpeg.WrittenSpan);
        }
        PngEncoder.Chunk(output, "IEND"u8, default);
    }

    internal static bool IsJpeg(string? compression) => "JPEG".Equals(compression, StringComparison.OrdinalIgnoreCase);

    private static Image Opacity(Image image)
    {
        Image result = new(image.Width, image.Height, Colorspace.Gray, clear: false);
        result.Attributes.Depth = image.Attributes.Depth;
        int n = image.Channels;
        bool opaque = !image.HasAlpha;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> t = result.MutableRow(y);
            if (opaque) t.Fill(Quantum.Opaque);
            else for (int x = 0, i = n - 1; x < t.Length; x++, i += n) t[x] = s[i];
        }
        return result;
    }
}

/// <summary>MNG: animations of PNG or, with -compress JPEG, JNG images (WriteMNGImage() in coders/png.c).</summary>
internal sealed class MngCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MNG"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith(MngDecoder.Signature);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using MngDecoder decoder = new(data, settings);
        return decoder.Decode();
    }

    private static readonly string[] Shared = ["bKGD", "caNv", "cHRM", "date", "eXIf", "gAMA", "iCCP", "oFFs", "sRGB", "tEXt", "tRNS", "zCCP", "zTXt"];
    private static readonly string[] SharedWithResolution = [.. Shared, "pHYs"];

    internal static bool IsStandard(Image image) => image.Colorspace == Colorspace.sRGB || image.Attributes.RenderingIntent != RenderingIntent.Undefined;

    internal static void WriteIntent(IBufferWriter<byte> output, ImageAttributes a)
        => PngEncoder.Chunk(output, "sRGB"u8, [a.RenderingIntent switch { RenderingIntent.Relative => 1, RenderingIntent.Saturation => 2, RenderingIntent.Absolute => 3, _ => 0 }]);

    internal static void WriteGamma(IBufferWriter<byte> output, ImageAttributes a)
    {
        Span<byte> t = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)Math.Clamp(100000 * a.Gamma + 0.5, 0, uint.MaxValue));
        PngEncoder.Chunk(output, "gAMA"u8, t);
    }

    internal static void WritePrimaries(IBufferWriter<byte> output, ImageAttributes a)
    {
        Chromaticity c = a.Chromaticity;
        Span<byte> t = stackalloc byte[32];
        ReadOnlySpan<double> p = [c.WhiteX, c.WhiteY, c.RedX, c.RedY, c.GreenX, c.GreenY, c.BlueX, c.BlueY];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(t[(4 * i)..], (uint)Math.Clamp(100000 * p[i] + 0.5, 0, uint.MaxValue));
        PngEncoder.Chunk(output, "cHRM"u8, t);
    }

    internal static void WriteResolution(IBufferWriter<byte> output, ImageAttributes a)
    {
        double scale = a.Units switch { ResolutionUnits.PixelsPerInch => 100 / 2.54, ResolutionUnits.PixelsPerCentimeter => 100, _ => 1 };
        Span<byte> t = stackalloc byte[9];
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)Math.Clamp(a.ResolutionX * scale + 0.5, 0, uint.MaxValue));
        BinaryPrimitives.WriteUInt32BigEndian(t[4..], (uint)Math.Clamp(a.ResolutionY * scale + 0.5, 0, uint.MaxValue));
        t[8] = scale == 1 ? (byte)0 : (byte)1;
        PngEncoder.Chunk(output, "pHYs"u8, t);
    }

    private static bool Same<T>(IReadOnlyList<Image> images, Func<ImageAttributes, T> value)
    {
        if (images.Count < 2) return false;
        for (int i = 1; i < images.Count; i++)
            if (!EqualityComparer<T>.Default.Equals(value(images[i - 1].Attributes), value(images[i].Attributes))) return false;
        return true;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image first = images[0];
        ImageAttributes f = first.Attributes;
        bool jpeg = JngCoder.IsJpeg(settings.Compression), matte = false, offsets = false, needsFrames = false, repeats = false, adjoin = images.Count > 1;
        long initialDelay = f.Delay, delay = 0, ticksPerSecond = f.TicksPerSecond;
        Rect page = f.Page;
        bool measure = page.Width == 0 && page.Height == 0;
        foreach (Image image in images)
        {
            ImageAttributes a = image.Attributes;
            if (measure)
            {
                page.Width = (int)Math.Max(page.Width, (long)image.Width + a.Page.X);
                page.Height = (int)Math.Max(page.Height, (long)image.Height + a.Page.Y);
            }
            offsets |= a.Page.X != 0 || a.Page.Y != 0;
            matte |= image.HasAlpha;
            if (a.Dispose >= DisposeMethod.Background
                && (image.HasAlpha || a.Page.X != 0 || a.Page.Y != 0 || image.Width < page.Width && image.Height < page.Height)) needsFrames = true;
            repeats |= a.Iterations != 0;
            delay = a.Delay;
            if (delay != initialDelay || delay > a.TicksPerSecond) needsFrames = true;
        }
        bool sameBackground = Same(images, a => (a.Background.Red, a.Background.Green, a.Background.Blue)), sameGamma = Same(images, a => a.Gamma);
        bool sameIntent = Same(images, a => a.RenderingIntent), sameResolution = Same(images, a => (a.Units, a.ResolutionX, a.ResolutionY));
        bool samePrimaries = f.Chromaticity.RedX != 0 && Same(images, a => a.Chromaticity);
        repeats &= adjoin;
        long ticks = 0;
        if (!needsFrames)
        {
            if (delay == 0 && repeats)
            {
                delay = 10;
                settings.Session.Warn("input has zero delay between all frames; assuming  10 cs `'");
            }
            if (delay != 0) ticks = ticksPerSecond / delay;
            if (delay > 50) ticks = 2;
            if (delay > 75) ticks = 1;
            if (delay > 125) needsFrames = true;
            if (offsets && delay > 2 && delay is not (4 or 5 or 10 or 20 or 25 or 50) && delay != ticksPerSecond) needsFrames = true;
        }
        if (needsFrames) ticks = ticksPerSecond;

        output.Write(MngDecoder.Signature);
        Span<byte> t = stackalloc byte[28];
        t.Clear();
        BinaryPrimitives.WriteInt32BigEndian(t, page.Width);
        BinaryPrimitives.WriteInt32BigEndian(t[4..], page.Height);
        BinaryPrimitives.WriteUInt32BigEndian(t[8..], (uint)ticks);
        t[27] = (byte)((jpeg ? 17 : 1) + (matte ? 8 : 0) + (offsets || needsFrames ? 2 : 0));
        PngEncoder.Chunk(output, "MHDR"u8, t);
        if (settings.Option("mng:need-cacheoff") is not null) PngEncoder.Chunk(output, "nEED"u8, "CACHEOFF"u8);
        if (adjoin && f.Iterations != 1)
        {
            t[0] = 3;
            t[1] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(t[2..], (uint)(ticks * delay / Math.Max(ticksPerSecond, 1)));
            BinaryPrimitives.WriteInt32BigEndian(t[6..], f.Iterations == 0 ? int.MaxValue : f.Iterations);
            PngEncoder.Chunk(output, "TERM"u8, t[..10]);
        }
        if (IsStandard(first) && sameIntent) WriteIntent(output, f);
        else
        {
            if (f.Gamma != 0 && sameGamma) WriteGamma(output, f);
            if (samePrimaries) WritePrimaries(output, f);
        }
        if (f.ResolutionX != 0 && f.ResolutionY != 0 && sameResolution) WriteResolution(output, f);
        if (first.HasAlpha || f.Page.X > 0 || f.Page.Y > 0 || f.Page.Width != 0 && f.Page.Width + f.Page.X < page.Width
            || f.Page.Height != 0 && f.Page.Height + f.Page.Y < page.Height)
        {
            BinaryPrimitives.WriteUInt16BigEndian(t, Quantum.ToUInt16((float)f.Background.Red));
            BinaryPrimitives.WriteUInt16BigEndian(t[2..], Quantum.ToUInt16((float)f.Background.Green));
            BinaryPrimitives.WriteUInt16BigEndian(t[4..], Quantum.ToUInt16((float)f.Background.Blue));
            PngEncoder.Chunk(output, "BACK"u8, t[..6]);
            if (sameBackground) PngEncoder.Chunk(output, "bKGD"u8, t[..6]);
        }

        PngEncoder.Embedding embedding = new(sameResolution ? SharedWithResolution : Shared);
        int framing = 1, oldFraming = 1;
        long oldDelay = 0;
        for (int i = 0; i < images.Count; i++)
        {
            Image image = images[i];
            ImageAttributes a = image.Attributes;
            if (offsets && adjoin)
            {
                (int X, int Y) before = i == 0 ? (0, 0) : (page.X, page.Y);
                page = a.Page;
                if ((page.X, page.Y) != before)
                {
                    t[..4].Clear();
                    BinaryPrimitives.WriteInt32BigEndian(t[4..], page.X);
                    BinaryPrimitives.WriteInt32BigEndian(t[8..], page.Y);
                    PngEncoder.Chunk(output, "DEFI"u8, t[..12]);
                }
            }
            if (a.Dispose >= DisposeMethod.Background) framing = 3;
            if (needsFrames && adjoin && (a.Delay != oldDelay || framing != oldFraming))
            {
                t[..10].Clear();
                t[0] = (byte)framing;
                t[2] = 2;
                BinaryPrimitives.WriteUInt32BigEndian(t[6..], (uint)(ticks * a.Delay / Math.Max(a.TicksPerSecond, 1)));
                PngEncoder.Chunk(output, "FRAM"u8, a.Delay == oldDelay ? t[..1] : t[..10]);
                (oldDelay, oldFraming) = (a.Delay, framing);
            }
            if (jpeg)
            {
                JngCoder.Write(image, output, settings, isEmbedded: true, primaries: !samePrimaries, resolution: !sameResolution);
                continue;
            }
            PngEncoder.Write(image, output, "PNG", settings, embedding);
            if (needsFrames && a.Dispose == DisposeMethod.Background)
            {
                if (offsets || page is { X: 0, Y: 0 } && image.Width == page.Width && image.Height == page.Height) { framing = 3; continue; }
                Span<byte> clip = t[..27];
                clip.Clear();
                (clip[0], clip[2], clip[4]) = (4, 1, 1);
                BinaryPrimitives.WriteInt32BigEndian(clip[11..], page.X);
                BinaryPrimitives.WriteInt32BigEndian(clip[15..], page.X + image.Width);
                BinaryPrimitives.WriteInt32BigEndian(clip[19..], page.Y);
                BinaryPrimitives.WriteInt32BigEndian(clip[23..], page.Y + image.Height);
                PngEncoder.Chunk(output, "FRAM"u8, clip);
                (oldFraming, framing) = (4, 1);
            }
            else if (!needsFrames && a.Dispose == DisposeMethod.Previous) throw new MagickException("Cannot convert GIF with disposal method 3 to MNG-LC");
        }
        PngEncoder.Chunk(output, "MEND"u8, default);
    }
}
