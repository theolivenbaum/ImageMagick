using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Icc;

namespace MagickSharp.Coders.JpegXl;

internal sealed partial class JxlCoder
{
    private static bool IsFull(ImageAttributes a, Image image, int width, int height)
        => a.Page.X <= 0 && a.Page.Y <= 0 && (long)image.Width + a.Page.X >= width && (long)image.Height + a.Page.Y >= height;

    /// <summary>JXLGetCanvasSize().</summary>
    private static (int Width, int Height) Canvas(IReadOnlyList<Image> images)
    {
        Rect page = images[0].Attributes.Page;
        long width = page.Width, height = page.Height;
        if (width == 0 || height == 0)
        {
            (width, height) = (images[0].Width, images[0].Height);
            foreach (Image i in images)
            {
                Rect p = i.Attributes.Page;
                width = Math.Max(Math.Max(width, p.Width), (long)i.Width + p.X);
                height = Math.Max(Math.Max(height, p.Height), (long)i.Height + p.Y);
            }
        }
        if (width > 1 << 30 || height > 1 << 30) throw new MagickException("width or height exceeds limit");
        return ((int)width, (int)height);
    }

    /// <summary>Gives all frames the same depth, colourspace and channels.</summary>
    private static List<Image> Prepare(IReadOnlyList<Image> images, out int width, out int height)
    {
        List<Image> frames = [];
        foreach (Image i in images)
        {
            Image f = i.Clone();
            if (!f.Blends) f.RemoveAlphaChannel();
            frames.Add(f);
        }
        if (!ColorspaceTransform.IsRgbCompatible(frames[0].Colorspace) && frames[0].ColorChannels != 1) ColorspaceTransform.Convert(frames[0], Colorspace.sRGB);
        (width, height) = (frames[0].Width, frames[0].Height);
        if (frames.Count == 1) return frames;
        (width, height) = Canvas(frames);
        Colorspace space = frames[0].Colorspace;
        int depth = 0;
        // The canvas is transparent ahead of the first frame, and where a frame was disposed to the background.
        bool exposed = true, alpha = false;
        foreach (Image f in frames)
        {
            alpha |= f.HasAlpha;
            depth = Math.Max(depth, f.Attributes.Depth);
            if (f.Colorspace != space) space = Colorspace.sRGB;
            if (!IsFull(f.Attributes, f, width, height)) alpha |= exposed;
            else if (f.Attributes.Dispose != DisposeMethod.Previous) exposed = false;
            if (f.Attributes.Dispose == DisposeMethod.Background) exposed = true;
        }
        foreach (Image f in frames)
        {
            f.Attributes.Depth = depth;
            if (alpha) f.AddAlpha();
            if (f.Colorspace != space) ColorspaceTransform.Convert(f, space);
        }
        return frames;
    }

    /// <summary>JXLParseOption(): a number at the start of the text, within limits; otherwise a warning and null.</summary>
    private static double? Number(MagickSettings settings, string name, double max)
    {
        if (settings.Option("jxl:" + name) is not { } text) return null;
        int at = 0;
        double v = Geometry.ReadDouble(text.TrimStart(), ref at);
        if (at > 0 && v >= 0 && v <= max) return v;
        Invalid(settings, text);
        return null;
    }

    private static void Invalid(MagickSettings settings, string text) => settings.Session.Warn($"invalid setting `{text}'");

    /// <summary>A whole number, and a warning when the encoder does not know it.</summary>
    private static int? Level(MagickSettings settings, string name, int min, int max)
    {
        if (Number(settings, name, 100) is not { } v) return null;
        if ((int)v >= min && (int)v <= max) return (int)v;
        Invalid(settings, settings.Option("jxl:" + name)!);
        return null;
    }

    /// <summary>JXLGetDistance() for libjxl before version 0.9.</summary>
    private static float DistanceOf(float quality) => quality >= 100 ? 0 : quality >= 30 ? 0.1f + (100 - quality) * 0.09f
        : 53.0f / 3000.0f * quality * quality - 23.0f / 20.0f * quality + 25.0f;

    private static JxlEncoderSettings Settings(Image image, MagickSettings settings)
    {
        double? distance = settings.Option("jxl:distance") is not null ? Number(settings, "distance", 25)
            : Number(settings, "quality", 100) is { } q ? DistanceOf((float)q) : null;
        int quality = settings.Quality ?? 0;
        if (distance is null && quality != 0) distance = DistanceOf(quality);
        JxlEncoderSettings s = new((float)(distance ?? 1));
        // The encoder does not go below this without being lossless.
        if (s.Distance is > 0 and < 0.01f) s = s with { Distance = 0.01f };
        if (Level(settings, "effort", 1, 9) is { } effort) s = s with { Effort = effort };
        if (Level(settings, "decoding-speed", 0, 4) is { } speed) s = s with { DecodingSpeed = speed };
        return s;
    }

    private static bool Matches(byte[] icc, bool gray)
        => icc.Length >= 128 && icc.AsSpan(36).StartsWith("acsp"u8) && icc.AsSpan(16).StartsWith(gray ? "GRAY"u8 : "RGB "u8);

    /// <summary>JXLWriteMetadata(): the profile, or one of the spaces known by name. Returns the profile to convert from.</summary>
    private static IccProfile? SetColor(JxlMetadata m, Image image)
    {
        bool gray = image.ColorChannels == 1, linear = image.Colorspace is Colorspace.RGB or Colorspace.LinearGray;
        m.Color = JxlColorEncoding.Create(gray, linear);
        if (image.Attributes.Profiles.GetValueOrDefault("icc") is not { } icc || !Matches(icc, gray)) return null;
        IccProfile profile;
        try
        {
            profile = new(icc);
        }
        catch (MagickException)
        {
            // The original warns, and goes on without the profile.
            return null;
        }
        if (m.IsXyb && JxlIcc.Recognize(profile, icc) is { } known)
        {
            m.Color = known;
            // The conversion of the encoder itself is exact for these.
            return known.WhitePoint == JxlWhitePoint.D65 && (gray || known.Primaries == JxlPrimaries.Srgb) && known.Transfer is JxlTransfer.Srgb or JxlTransfer.Linear ? null : profile;
        }
        m.Color = new() { WantsIcc = true, Space = gray ? JxlColorSpace.Gray : JxlColorSpace.Rgb, Icc = icc };
        return profile;
    }

    private static bool IsFloat(Image image)
        => image.Attributes.Depth > 16 || image.Attributes.Depth > 8
            && string.Equals(image.Attributes.Properties.GetValueOrDefault("quantum:format"), "floating-point", StringComparison.OrdinalIgnoreCase);

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        List<Image> frames = Prepare(images, out int width, out int height);
        try
        {
            Write(frames, width, height, output, settings);
        }
        finally
        {
            foreach (Image f in frames) f.Dispose();
        }
    }

    private static void Write(List<Image> frames, int width, int height, IBufferWriter<byte> output, MagickSettings settings)
    {
        Image first = frames[0];
        ImageAttributes a = first.Attributes;
        JxlEncoderSettings encoder = Settings(first, settings);
        bool isFloat = IsFloat(first), animated = frames.Count > 1;
        JxlBitDepth depth = new() { IsFloat = isFloat, Bits = isFloat ? 32 : a.Depth > 8 ? 16 : 8, ExponentBits = isFloat ? 8 : 0 };
        JxlMetadata m = new()
        {
            Width = width, Height = height, Depth = depth, IsXyb = !encoder.IsLossless,
            Is16BitSufficient = depth.Bits <= 12 || !encoder.IsLossless && !first.HasAlpha,
            ExtraChannels = first.HasAlpha ? [new() { Type = JxlExtraChannelType.Alpha, Depth = depth }] : [],
            HasAnimation = animated, Loops = animated ? (int)a.Iterations : 0, TicksNumerator = animated && a.TicksPerSecond > 0 ? a.TicksPerSecond : 100,
            Orientation = a.Orientation switch
            {
                Orientation.TopRight => 2, Orientation.BottomRight => 3, Orientation.BottomLeft => 4, Orientation.LeftTop => 5,
                Orientation.RightTop => 6, Orientation.RightBottom => 7, Orientation.LeftBottom => 8, _ => 1,
            },
        };
        IccProfile? profile = SetColor(m, first);

        byte[]? exif = a.Profiles.GetValueOrDefault("exif"), xmp = a.Profiles.GetValueOrDefault("xmp");
        bool boxes = exif is not null || xmp is not null;
        // Level 10 of the codestream.
        bool large = !m.Is16BitSufficient || width > 1 << 18 || height > 1 << 18 || (long)width * height > 1 << 28 || m.Color.Icc.Length > 1 << 22;
        using JxlBitWriter w = new();
        JxlHeaderWriter.Write(w, m);
        if (!boxes && !large)
        {
            WriteFrames(frames, m, encoder, profile, _ =>
            {
            }, w);
            Emit(output, w.Written);
            return;
        }

        Emit(output, JxlContainer.Signature);
        WriteBox(output, "ftyp", 12);
        Emit(output, "jxl \0\0\0\0jxl "u8);
        if (large)
        {
            WriteBox(output, "jxll", 1);
            output.WriteByte(10);
        }
        uint part = 0;
        if (boxes)
        {
            WritePart(w, "jxlp", false);
            if (exif is { Length: > 6 })
            {
                WriteBox(output, "Exif", 4 + exif.Length);
                // The offset of the TIFF header.
                output.WriteU32BE(exif.AsSpan().StartsWith("Exif\0\0"u8) ? 6u : 0);
                Emit(output, exif);
            }
            if (xmp is not null)
            {
                WriteBox(output, "xml ", xmp.Length);
                Emit(output, xmp);
            }
        }
        WriteFrames(frames, m, encoder, profile, last => WritePart(w, last && part == 0 ? "jxlc" : "jxlp", last), w);

        void WritePart(JxlBitWriter w, string type, bool last)
        {
            WriteBox(output, type, w.Written.Length + (type == "jxlp" ? 4L : 0));
            if (type == "jxlp") output.WriteU32BE(part++ | (last ? 0x80000000 : 0));
            Emit(output, w.Written);
            w.Clear();
        }
    }

    private static void Emit(IBufferWriter<byte> output, ReadOnlySpan<byte> bytes) => output.Write(bytes);

    private static void WriteBox(IBufferWriter<byte> output, string type, long length)
    {
        bool isLong = length + 8 > uint.MaxValue;
        output.WriteU32BE(isLong ? 1 : (uint)length + 8);
        output.Write(type);
        if (!isLong) return;
        BinaryPrimitives.WriteUInt64BigEndian(output.GetSpan(8), (ulong)length + 16);
        output.Advance(8);
    }

    /// <summary>Encodes the frames; <paramref name="done"/> is called after each, and told whether it was the last.</summary>
    private static void WriteFrames(List<Image> frames, JxlMetadata m, JxlEncoderSettings encoder, IccProfile? profile, Action<bool> done, JxlBitWriter w)
    {
        // Reference 1 holds the canvas that the next frame is drawn on. Reference 0 is never saved, and so an empty one.
        int source = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            Image f = frames[i];
            ImageAttributes a = f.Attributes;
            bool last = i == frames.Count - 1;
            JxlFrameHeader h = new() { Width = f.Width, Height = f.Height, IsLast = last, ExtraBlending = new JxlBlending[m.ExtraChannels.Length] };
            if (m.HasAnimation) SetLayer(h, Duration(a, m, last), source == 0 ? JxlBlendMode.Replace : JxlBlendMode.Blend, source, a.Dispose == DisposeMethod.Previous ? 2 : 1);
            JxlFrameEncoder.Encode(w, m, h, encoder, f, profile);
            done(last);
            if (last) return;
            if (a.Dispose == DisposeMethod.Background)
            {
                source = 0;
                if (IsFull(a, f, m.Width, m.Height)) continue;
                // Clears the area of the frame with a layer that is not shown.
                using Image empty = new(f.Width, f.Height, f.Colorspace, f.HasAlpha);
                h = new() { Width = f.Width, Height = f.Height, IsLast = false, ExtraBlending = new JxlBlending[m.ExtraChannels.Length] };
                SetLayer(h, 0, JxlBlendMode.Replace, 1, 1);
                JxlFrameEncoder.Encode(w, m, h, encoder, empty, profile);
                done(false);
                source = 1;
            }
            else if (a.Dispose != DisposeMethod.Previous) source = 1;

            void SetLayer(JxlFrameHeader h, uint duration, JxlBlendMode mode, int from, int save)
            {
                h.Duration = duration;
                h.Blending = new() { Mode = mode, Source = from };
                h.ExtraBlending.AsSpan().Fill(h.Blending);
                h.SaveAsReference = save;
                h.HasCustomSize = f.Width != m.Width || f.Height != m.Height || a.Page.X != 0 || a.Page.Y != 0;
                (h.X0, h.Y0) = (a.Page.X, a.Page.Y);
            }
        }
    }

    /// <summary>JXLGetDuration(). A frame without duration would be a layer of the next one.</summary>
    private static uint Duration(ImageAttributes a, JxlMetadata m, bool last)
    {
        double d = Math.Max(a.Delay, 0);
        if (a.TicksPerSecond > 0 && a.TicksPerSecond != m.TicksNumerator) d = Math.Floor(d * m.TicksNumerator / a.TicksPerSecond + 0.5);
        if (d < 1 && !last) d = 1;
        return d >= uint.MaxValue ? uint.MaxValue : (uint)d;
    }
}
