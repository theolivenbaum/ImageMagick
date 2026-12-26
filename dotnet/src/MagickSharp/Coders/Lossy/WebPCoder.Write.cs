using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>WebPConfig: what the encoders can be told.</summary>
internal sealed class WebPConfig
{
    internal float Quality = 75;
    internal float TargetPsnr;
    internal int TargetSize, Method = 4, Segments = 4, NoiseShaping = 50, FilterStrength = 60, FilterSharpness, FilterType = 1, Pass = 1;
    internal int Partitions, PartitionLimit, Preprocessing, AlphaCompression = 1, AlphaFiltering = 1, AlphaQuality = 100, NearLossless = 100;
    internal float QMin = 0, QMax = 100;
    internal bool Lossless, AutoFilter, Exact, SharpYuv, LowMemory, EmulateJpegSize;

    /// <summary>For frames that are blended, whose edges the loop filter would show.</summary>
    internal WebPConfig WithoutFilter()
    {
        WebPConfig c = (WebPConfig)MemberwiseClone();
        c.AutoFilter = false;
        c.FilterStrength = 0;
        return c;
    }

    internal static WebPConfig Create(Image image, MagickSettings settings)
    {
        WebPConfig c = new();
        int quality = image.Attributes.Quality;
        if (quality != 0) c.Quality = c.NearLossless = Math.Min(quality, 100);
        c.Lossless = Flag("lossless", quality >= 100);
        c.AutoFilter = Flag("auto-filter", false);
        c.Exact = Flag("exact", false);
        c.SharpYuv = Flag("use-sharp-yuv", false);
        c.LowMemory = Flag("low-memory", false);
        c.EmulateJpegSize = Flag("emulate-jpeg-size", false);
        if (settings.Option("webp:target-psnr") is { } psnr)
        {
            int p = 0;
            c.TargetPsnr = (float)Geometry.ReadDouble(psnr, ref p);
        }
        c.AlphaCompression = Number("alpha-compression", c.AlphaCompression);
        c.AlphaFiltering = Number("alpha-filtering", c.AlphaFiltering);
        c.AlphaQuality = Number("alpha-quality", c.AlphaQuality);
        c.FilterStrength = Number("filter-strength", c.FilterStrength);
        c.FilterSharpness = Number("filter-sharpness", c.FilterSharpness);
        c.FilterType = Number("filter-type", c.FilterType);
        c.Method = Number("method", c.Method);
        c.Partitions = Number("partitions", c.Partitions);
        c.PartitionLimit = Number("partition-limit", c.PartitionLimit);
        c.Pass = Number("pass", c.Pass);
        c.Preprocessing = Number("preprocessing", c.Preprocessing);
        c.Segments = Number("segments", c.Segments);
        c.NoiseShaping = Number("sns-strength", c.NoiseShaping);
        c.TargetSize = Number("target-size", c.TargetSize);
        if ((c.TargetSize > 0 || c.TargetPsnr > 0) && c.Pass == 1) c.Pass = 6;
        bool valid = c.Quality is >= 0 and <= 100 && c.TargetSize >= 0 && c.TargetPsnr >= 0 && c.Method is >= 0 and <= 6
            && c.Segments is >= 1 and <= 4 && c.NoiseShaping is >= 0 and <= 100 && c.FilterStrength is >= 0 and <= 100
            && c.FilterSharpness is >= 0 and <= 7 && c.FilterType is 0 or 1 && c.Pass is >= 1 and <= 10 && c.Preprocessing is >= 0 and <= 7
            && c.Partitions is >= 0 and <= 3 && c.PartitionLimit is >= 0 and <= 100 && c.AlphaCompression >= 0 && c.AlphaFiltering >= 0
            && c.AlphaQuality is >= 0 and <= 100;
        return valid ? c : throw new MagickException("unable to encode image file: invalid WebP options");

        int Number(string name, int value)
        {
            if (settings.Option("webp:" + name) is not { } text) return value;
            int p = 0;
            return (int)Geometry.ReadDouble(text, ref p);
        }

        bool Flag(string name, bool value) => settings.Option("webp:" + name) is { } text ? text.ToLowerInvariant() is "true" or "on" or "yes" or "1" : value;
    }
}

internal sealed partial class WebPCoder
{
    private const int MaxSize = 16383;

    /// <summary>An encoded image: the image chunk, and an ALPH chunk when lossy coding needs one.</summary>
    private sealed class Encoded(byte[] data, byte[]? alpha, bool lossless, bool hasAlpha)
    {
        internal readonly bool HasAlpha = hasAlpha;

        private static int Padded(byte[] d) => 8 + d.Length + (d.Length & 1);
        internal int Size => Padded(data) + (alpha == null ? 0 : Padded(alpha));
        /// <summary>Whether the VP8X header may be left out.</summary>
        internal bool Simple => alpha == null;
        /// <summary>Of a file with nothing else.</summary>
        internal int FileSize => 12 + Size + (Simple ? 0 : 18);

        internal void Write(IBufferWriter<byte> output)
        {
            if (alpha != null) WriteChunk(output, "ALPH", alpha);
            WriteChunk(output, lossless ? "VP8L" : "VP8 ", data);
        }
    }

    private record struct AnimationFrame(Encoded Image, int X, int Y, int Width, int Height, int Duration, bool Blend, bool Dispose);

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image first = images[0];
        if (first.Width > MaxSize || first.Height > MaxSize) throw new MagickException("width or height exceeds limit");
        WebPConfig config = WebPConfig.Create(first, settings);
        ImageAttributes a = first.Attributes;
        byte[]? icc = a.Profiles.GetValueOrDefault("icc"), exif = a.Profiles.GetValueOrDefault("exif"), xmp = a.Profiles.GetValueOrDefault("xmp");
        if (exif != null && exif.AsSpan().StartsWith("Exif\0\0"u8)) exif = exif[6..];
        bool animated = images.Count > 1;

        int width = first.Width, height = first.Height;
        List<AnimationFrame> frames = [];
        if (animated)
        {
            frames = EncodeAnimation(images, config, out width, out height, out bool still);
            animated = !still;
        }
        else
        {
            uint[] argb = ToArgb(first);
            frames.Add(new AnimationFrame(Encode(argb, width, height, config), 0, 0, width, height, 0, false, false));
            ArrayPool<uint>.Shared.Return(argb);
        }

        WriteFile(output, frames, animated, width, height, (int)Math.Clamp((long)a.Iterations, 0, 65535), icc, exif, xmp);
    }

    /// <summary>WebPMuxAssemble()</summary>
    private static void WriteFile(IBufferWriter<byte> output, List<AnimationFrame> frames, bool animated, int width, int height, int iterations, byte[]? icc, byte[]? exif, byte[]? xmp)
    {
        long size = 4;
        foreach (AnimationFrame f in frames) size += f.Image.Size + (animated ? 24 : 0);
        bool extended = animated || !frames[0].Image.Simple || icc != null || exif != null || xmp != null;
        if (extended) size += 18;
        if (animated) size += 14;
        foreach (byte[]? p in (byte[]?[])[icc, exif, xmp]) if (p != null) size += 8 + p.Length + (p.Length & 1);
        if (size > uint.MaxValue - 10) throw new MagickException("WebP file too large");
        output.Write("RIFF");
        output.WriteU32LE((uint)size);
        output.Write("WEBP");
        if (extended)
        {
            int flags = (animated ? WebPContainer.Animated : 0) | (icc != null ? WebPContainer.Icc : 0) | (exif != null ? WebPContainer.Exif : 0)
                | (xmp != null ? WebPContainer.Xmp : 0) | (frames.Exists(f => f.Image.HasAlpha) ? WebPContainer.AlphaFlag : 0);
            output.Write("VP8X");
            output.WriteU32LE(10);
            output.WriteU32LE((uint)flags);
            WriteU24(output, width - 1);
            WriteU24(output, height - 1);
        }
        if (icc != null) WriteChunk(output, "ICCP", icc);
        if (animated)
        {
            output.Write("ANIM");
            output.WriteU32LE(6);
            output.WriteU32LE(0xFFFFFFFF);
            output.WriteU16LE(iterations);
        }
        foreach (AnimationFrame f in frames)
        {
            if (animated)
            {
                output.Write("ANMF");
                output.WriteU32LE((uint)(16 + f.Image.Size));
                WriteU24(output, f.X / 2);
                WriteU24(output, f.Y / 2);
                WriteU24(output, f.Width - 1);
                WriteU24(output, f.Height - 1);
                WriteU24(output, f.Duration);
                output.WriteByte((f.Blend ? 0 : 2) | (f.Dispose ? 1 : 0));
            }
            f.Image.Write(output);
        }
        if (exif != null) WriteChunk(output, "EXIF", exif);
        if (xmp != null) WriteChunk(output, "XMP ", xmp);
    }

    private static void WriteU24(IBufferWriter<byte> output, int value)
    {
        output.WriteU16LE(value & 0xFFFF);
        output.WriteByte(value >> 16);
    }

    private static void WriteChunk(IBufferWriter<byte> output, string tag, byte[] data)
    {
        output.Write(tag);
        output.WriteU32LE((uint)data.Length);
        output.Write(data.AsSpan());
        if ((data.Length & 1) != 0) output.WriteByte(0);
    }

    /// <summary>A whole WebP file from interleaved RGB or RGBA bytes.</summary>
    internal static void EncodeBytes(ReadOnlySpan<byte> pixels, int width, int height, int channels, WebPConfig config, IBufferWriter<byte> output)
    {
        if (width > MaxSize || height > MaxSize) throw new MagickException("width or height exceeds limit");
        uint[] argb = ArrayPool<uint>.Shared.Rent(width * height);
        byte[] row = ArrayPool<byte>.Shared.Rent(width * channels + 16);
        try
        {
            for (int y = 0; y < height; y++)
            {
                pixels.Slice(y * width * channels, width * channels).CopyTo(row);
                Pack(row, channels, argb.AsSpan(y * width, width));
            }
            Encoded e = Encode(argb, width, height, config);
            output.Write("RIFF");
            output.WriteU32LE((uint)(4 + e.Size + (e.Simple ? 0 : 18)));
            output.Write("WEBP");
            if (!e.Simple)
            {
                output.Write("VP8X");
                output.WriteU32LE(10);
                output.WriteU32LE(WebPContainer.AlphaFlag);
                WriteU24(output, width - 1);
                WriteU24(output, height - 1);
            }
            e.Write(output);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
            ArrayPool<byte>.Shared.Return(row);
        }
    }

    /// <summary>The image as 0xAARRGGBB in a pooled array.</summary>
    private static uint[] ToArgb(Image source)
    {
        Image image = CoderSupport.ToRgbCompatible(source);
        try
        {
            int width = image.Width, channels = image.Channels;
            uint[] argb = ArrayPool<uint>.Shared.Rent(CoderSupport.Size((long)width * image.Height));
            RowParallel.ForRange(image.Height, width * 4L, (from, to) =>
            {
                byte[] bytes = ArrayPool<byte>.Shared.Rent(image.Stride + 16);
                for (int y = from; y < to; y++)
                {
                    CodecSimd.QuantaToBytes(image.Row(y), bytes.AsSpan(0, image.Stride));
                    Pack(bytes, channels, argb.AsSpan(y * width, width));
                }
                ArrayPool<byte>.Shared.Return(bytes);
            });
            return argb;
        }
        finally
        {
            if (!ReferenceEquals(image, source)) image.Dispose();
        }
    }

    /// <summary>Bytes of one row to pixels. The source has 16 spare bytes.</summary>
    private static void Pack(ReadOnlySpan<byte> bytes, int channels, Span<uint> argb)
    {
        Vector128<byte> order = channels switch
        {
            1 => Vector128.Create((byte)0, 0, 0, 255, 1, 1, 1, 255, 2, 2, 2, 255, 3, 3, 3, 255),
            2 => Vector128.Create((byte)0, 0, 0, 1, 2, 2, 2, 3, 4, 4, 4, 5, 6, 6, 6, 7),
            3 => Vector128.Create((byte)2, 1, 0, 255, 5, 4, 3, 255, 8, 7, 6, 255, 11, 10, 9, 255),
            _ => Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15),
        };
        Vector128<uint> opaque = Vector128.Create((channels & 1) != 0 ? 0xFF000000 : 0);
        int x = 0;
        for (; x <= argb.Length - 4; x += 4)
            (Vector128.Shuffle(Vector128.Create(bytes.Slice(x * channels, 16)), order).AsUInt32() | opaque).CopyTo(argb.Slice(x, 4));
        for (; x < argb.Length; x++)
        {
            ReadOnlySpan<byte> p = bytes.Slice(x * channels, channels);
            uint alpha = (channels & 1) != 0 ? 255u : p[^1];
            argb[x] = channels < 3 ? alpha << 24 | p[0] * 0x10101u : alpha << 24 | (uint)p[0] << 16 | (uint)p[1] << 8 | p[2];
        }
    }

    private static bool HasAlpha(ReadOnlySpan<uint> argb)
    {
        int x = 0;
        for (; x <= argb.Length - 16; x += 16) if (Vector512.LessThanAny(Vector512.Create(argb.Slice(x, 16)), Vector512.Create(0xFF000000u))) return true;
        for (; x < argb.Length; x++) if (argb[x] < 0xFF000000) return true;
        return false;
    }

    /// <summary>Codes one picture; the pixels are changed.</summary>
    private static Encoded Encode(uint[] argb, int width, int height, WebPConfig config)
    {
        int size = width * height;
        bool alpha = HasAlpha(argb.AsSpan(0, size));
        if (!config.Lossless) return EncodeLossy(argb, width, height, alpha, config);
        if (alpha && !config.Exact)
        {
            // Colours nobody sees are dropped.
            foreach (ref uint p in argb.AsSpan(0, size)) if (p < 0x1000000) p = 0;
        }
        using Vp8LBitWriter writer = new(size);
        Vp8LEncoder.EncodeImage(writer, argb.AsMemory(0, size), width, height, alpha, new Vp8LEncoder.Options((int)config.Quality, config.Method, config.NearLossless, config.Exact));
        return new Encoded(writer.Finish().ToArray(), null, true, alpha);
    }

    private static Encoded EncodeLossy(uint[] argb, int width, int height, bool alpha, WebPConfig config)
    {
        using Vp8Picture picture = new(argb, width, height, alpha, config);
        byte[]? alphaData = null;
        // The planes do not depend on each other, but the alpha plane has threads of its own.
        if (picture.Alpha != null) alphaData = WebPAlphaEncoder.Encode(picture.Alpha, width, height, config);
        return new Encoded(Vp8Encoder.Encode(picture, config), alphaData, false, alpha);
    }
}
