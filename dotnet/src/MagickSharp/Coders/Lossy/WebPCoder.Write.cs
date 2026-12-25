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

        internal void Write(IBufferWriter<byte> output)
        {
            if (alpha != null) WriteChunk(output, "ALPH", alpha);
            WriteChunk(output, lossless ? "VP8L" : "VP8 ", data);
        }
    }

    private readonly record struct AnimationFrame(Encoded Image, int X, int Y, int Width, int Height, int Duration, bool Blend);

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
        if (animated) frames = EncodeAnimation(images, config, out width, out height);
        else
        {
            uint[] argb = ToArgb(first);
            frames.Add(new AnimationFrame(Encode(argb, width, height, config), 0, 0, width, height, 0, false));
            ArrayPool<uint>.Shared.Return(argb);
        }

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
            output.WriteU16LE((int)Math.Clamp((long)a.Iterations, 0, 65535));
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
                output.WriteByte(f.Blend ? 0 : 2);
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

    // ---- Animation ----

    private static List<AnimationFrame> EncodeAnimation(IReadOnlyList<Image> images, WebPConfig config, out int width, out int height)
    {
        List<uint[]> canvases = Coalesce(images, out width, out height);
        if (width > MaxSize || height > MaxSize) throw new MagickException("width or height exceeds limit");
        int stride = width;
        List<AnimationFrame> frames = [];
        for (int i = 0; i < canvases.Count; i++)
        {
            uint[] current = canvases[i];
            Rect area = i == 0 ? new Rect(0, 0, width, height) : Changed(canvases[i - 1], current, width, height);
            int duration = Duration(images, i);
            if (area.Width == 0)
            {
                frames[^1] = frames[^1] with { Duration = Math.Min(frames[^1].Duration + duration, 0xFFFFFF) };
                continue;
            }
            uint[] part = ArrayPool<uint>.Shared.Rent(area.Width * area.Height);
            Crop(current, null);
            Encoded encoded = Encode(part, area.Width, area.Height, config);
            bool blend = false;
            if (i > 0 && config.Lossless && !encoded.HasAlpha)
            {
                // Unchanged pixels can be transparent, which often codes better.
                Crop(current, canvases[i - 1]);
                Encoded other = Encode(part, area.Width, area.Height, config);
                if (other.Size < encoded.Size) (encoded, blend) = (other, true);
            }
            ArrayPool<uint>.Shared.Return(part);
            frames.Add(new AnimationFrame(encoded, area.X, area.Y, area.Width, area.Height, duration, blend));

            void Crop(uint[] canvas, uint[]? before)
            {
                for (int y = 0; y < area.Height; y++)
                {
                    int at = (area.Y + y) * stride + area.X;
                    Span<uint> row = part.AsSpan(y * area.Width, area.Width);
                    canvas.AsSpan(at, area.Width).CopyTo(row);
                    if (before == null) continue;
                    for (int x = 0; x < row.Length; x++) if (row[x] == before[at + x]) row[x] = 0;
                }
            }
        }
        foreach (uint[] c in canvases) ArrayPool<uint>.Shared.Return(c);
        return frames;
    }

    private static int Duration(IReadOnlyList<Image> images, int i)
    {
        long duration = Milliseconds(images[i]);
        if (duration < 10)
        {
            duration = 100;
            if (images[i].Attributes.Delay == 0 && i > 0 && Milliseconds(images[i - 1]) is >= 10 and var before) duration = before;
        }
        return (int)Math.Min(duration, 0xFFFFFF);

        static long Milliseconds(Image image) => image.Attributes.TicksPerSecond == 0 ? 0
            : (long)((double)image.Attributes.Delay * 1000 / image.Attributes.TicksPerSecond);
    }

    /// <summary>The area that differs, at an even position; empty when nothing does.</summary>
    private static Rect Changed(uint[] before, uint[] after, int width, int height)
    {
        int left = width, right = -1, top = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<uint> a = before.AsSpan(y * width, width), b = after.AsSpan(y * width, width);
            int start = a.CommonPrefixLength(b);
            if (start == width) continue;
            int end = width - 1;
            while (a[end] == b[end]) end--;
            if (top < 0) top = y;
            bottom = y;
            left = Math.Min(left, start);
            right = Math.Max(right, end);
        }
        if (top < 0) return new Rect(0, 0, 0, 0);
        left &= ~1;
        top &= ~1;
        return new Rect(left, top, right + 1 - left, bottom + 1 - top);
    }

    /// <summary>CoalesceImages(), when the frames are not whole pictures already.</summary>
    private static List<uint[]> Coalesce(IReadOnlyList<Image> images, out int width, out int height)
    {
        Image first = images[0];
        List<uint[]> frames = [];
        width = first.Width;
        height = first.Height;
        foreach (Image image in images) frames.Add(ToArgb(image));
        bool whole = true;
        for (int i = 1; i < images.Count && whole; i++)
        {
            Rect p = images[i].Attributes.Page, q = first.Attributes.Page;
            whole = images[i].Width == width && images[i].Height == height && p.X == q.X && p.Y == q.Y
                && !IsOverlay(images[i - 1], images[i], frames[i - 1], frames[i]);
        }
        if (whole) return frames;

        if (first.Attributes.Page.Width > 0 && first.Attributes.Page.Height > 0) (width, height) = (first.Attributes.Page.Width, first.Attributes.Page.Height);
        int size = CoderSupport.Size((long)width * height * 4) / 4;
        uint[] canvas = ArrayPool<uint>.Shared.Rent(size);
        canvas.AsSpan(0, size).Clear();
        for (int i = 0; i < images.Count; i++)
        {
            Image image = images[i];
            Rect page = image.Attributes.Page;
            uint[] shown = ArrayPool<uint>.Shared.Rent(size), pixels = frames[i];
            canvas.AsSpan(0, size).CopyTo(shown);
            int left = Math.Max(page.X, 0), right = (int)Math.Clamp((long)page.X + image.Width, left, Math.Max(width, left));
            int top = Math.Max(page.Y, 0), bottom = (int)Math.Clamp((long)page.Y + image.Height, top, Math.Max(height, top));
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    ref uint target = ref shown[y * width + x];
                    target = Over(pixels[(y - page.Y) * image.Width + x - page.X], target);
                }
            if (image.Attributes.Dispose != DisposeMethod.Previous) shown.AsSpan(0, size).CopyTo(canvas);
            if (image.Attributes.Dispose == DisposeMethod.Background)
                for (int y = top; y < bottom; y++) canvas.AsSpan(y * width + left, right - left).Clear();
            ArrayPool<uint>.Shared.Return(pixels);
            frames[i] = shown;
        }
        ArrayPool<uint>.Shared.Return(canvas);
        return frames;
    }

    private static bool IsOverlay(Image previous, Image image, uint[] before, uint[] after)
    {
        if (previous.Attributes.Dispose == DisposeMethod.Previous) return true;
        if (previous.Attributes.Dispose != DisposeMethod.None && (previous.Attributes.Dispose != DisposeMethod.Undefined || image.Attributes.Format != "GIF")) return false;
        if (!image.HasAlpha) return false;
        for (int i = image.Width * image.Height - 1; i >= 0; i--) if (before[i] >> 24 >= 128 && after[i] >> 24 == 0) return true;
        return false;
    }

    private static uint Over(uint source, uint target)
    {
        uint alpha = source >> 24, below = target >> 24;
        if (alpha == 255 || below == 0) return source;
        if (alpha == 0) return target;
        float a = alpha / 255f, b = below / 255f * (1 - a), sum = a + b;
        uint result = (uint)(sum * 255 + 0.5f) << 24;
        for (int k = 0; k < 24; k += 8) result |= (uint)(((source >> k & 255) * a + (target >> k & 255) * b) / sum + 0.5f) << k;
        return result;
    }
}
