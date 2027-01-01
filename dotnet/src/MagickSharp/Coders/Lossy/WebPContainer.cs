using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>The RIFF container of WebP: port of dec/webp_dec.c, demux/demux.c and mux/muxread.c.</summary>
internal static class WebPContainer
{
    internal const int Animated = 0x02, Xmp = 0x04, Exif = 0x08, AlphaFlag = 0x10, Icc = 0x20;
    private const uint MaxPayload = uint.MaxValue - 9;

    /// <summary>One encoded image; short when the header announces more data than there is.</summary>
    internal readonly record struct Picture(ReadOnlyMemory<byte> Data, ReadOnlyMemory<byte> Alpha, bool Lossless, int Width, int Height, bool HasAlpha, bool Short);

    internal readonly record struct Frame(Picture Picture, int X, int Y, int Duration, bool DisposeToBackground, bool Blend, int Start, int Length);

    internal static uint Tag(ReadOnlySpan<byte> name) => BinaryPrimitives.ReadUInt32LittleEndian(name);
    private static uint U32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);
    private static int U24(ReadOnlySpan<byte> d, int at) => d[at] | d[at + 1] << 8 | d[at + 2] << 16;
    private static MagickException Bad(string what) => new($"corrupt image: {what}");

    /// <summary>Flags and canvas of the extended format.</summary>
    internal static bool TryReadExtended(ReadOnlySpan<byte> d, out int flags, out int width, out int height)
    {
        (flags, width, height) = (0, 0, 0);
        if (d.Length < 30 || U32(d, 12) != Tag("VP8X"u8)) return false;
        if (U32(d, 16) != 10) throw Bad("VP8X size");
        (flags, width, height) = (d[20], U24(d, 24) + 1, U24(d, 27) + 1);
        if ((long)width * height >= 1L << 32) throw Bad("canvas size");
        return true;
    }

    /// <summary>Finds the image in a file, or in the chunks of an animation frame when there is no RIFF header.</summary>
    /// <param name="partial">What the incremental decoder takes: the header may be missing, and announce more than there is.</param>
    internal static Picture ReadPicture(ReadOnlyMemory<byte> data, bool file, bool partial = false)
    {
        ReadOnlySpan<byte> d = data.Span;
        if (d.Length < 12) throw CoderSupport.Truncated();
        int at = 0, canvasWidth = 0, canvasHeight = 0, flags = 0;
        long riffSize = 0;
        bool extended = false;
        if (partial)
        {
            file = U32(d, 0) == Tag("RIFF"u8);
            if (file ? U32(d, 8) != Tag("WEBP"u8) : U32(d, 0) == Tag("VP8X"u8)) throw Bad("header");
        }
        if (file)
        {
            riffSize = U32(d, 4);
            if (riffSize < 12 || riffSize > MaxPayload) throw Bad("RIFF size");
            if (riffSize > d.Length - 8 && !partial) throw CoderSupport.Truncated();
            at = 12;
            extended = TryReadExtended(d, out flags, out canvasWidth, out canvasHeight);
            if (extended) at = 30;
        }
        ReadOnlyMemory<byte> alpha = default;
        bool foundAlpha = false;
        if (extended || (!file && U32(d, 0) == Tag("ALPH"u8)))
        {
            long total = 22;
            while (true)
            {
                if (d.Length - at < 8) throw CoderSupport.Truncated();
                uint tag = U32(d, at), size = U32(d, at + 4);
                if (size > MaxPayload) throw Bad("chunk size");
                long padded = 8L + size + 1 & ~1L;
                total += padded;
                if (riffSize > 0 && total > riffSize) throw Bad("chunk size");
                if (tag == Tag("VP8 "u8) || tag == Tag("VP8L"u8)) break;
                if (d.Length - at < padded) throw CoderSupport.Truncated();
                if (tag == Tag("ALPH"u8))
                {
                    alpha = data.Slice(at + 8, (int)size);
                    foundAlpha = true;
                }
                at += (int)padded;
            }
        }
        if (d.Length - at < 8) throw CoderSupport.Truncated();
        uint kind = U32(d, at);
        bool lossless;
        long compressed;
        if (kind == Tag("VP8 "u8) || kind == Tag("VP8L"u8))
        {
            compressed = U32(d, at + 4);
            if (riffSize >= 12 && compressed > riffSize - 12) throw Bad("chunk size");
            if (compressed > d.Length - at - 8 && !partial) throw CoderSupport.Truncated();
            at += 8;
            lossless = kind == Tag("VP8L"u8);
        }
        else
        {
            compressed = d.Length - at;
            lossless = Vp8LDecoder.TryReadInfo(d[at..], out _, out _, out _);
        }
        int width, height;
        bool hasAlpha = (flags & AlphaFlag) != 0;
        if (lossless)
        {
            if (!Vp8LDecoder.TryReadInfo(d[at..], out width, out height, out hasAlpha)) throw Bad("VP8L header");
        }
        else if (!Vp8Decoder.TryReadInfo(d[at..], compressed, out width, out height)) throw Bad("VP8 header");
        if (extended && (width != canvasWidth || height != canvasHeight)) throw Bad("canvas size");
        return new Picture(data[at..], alpha, lossless, width, height, hasAlpha || foundAlpha, compressed > d.Length - at);
    }

    /// <summary>Lists the frames of an animation.</summary>
    internal static List<Frame> ReadFrames(ReadOnlyMemory<byte> data, int canvasWidth, int canvasHeight)
    {
        ReadOnlySpan<byte> d = data.Span;
        if (U32(d, 4) < 8 || (d[20] & ~0x3E) != 0) throw Bad("animation header");
        List<Frame> frames = [];
        bool control = false;
        int at = 30, end = d.Length;
        while (at != end)
        {
            if (end - at < 8) throw CoderSupport.Truncated();
            uint tag = U32(d, at), size = U32(d, at + 4);
            long padded = (long)size + (size & 1);
            at += 8;
            if (padded > end - at) throw Bad("chunk size");
            if (tag == Tag("VP8X"u8) || tag == Tag("ALPH"u8) || tag == Tag("VP8 "u8) || tag == Tag("VP8L"u8)) throw Bad("chunk order");
            if (tag == Tag("ANMF"u8))
            {
                if (!control || padded < 16) throw Bad("animation frame");
                int bits = d[at + 15], x = 2 * U24(d, at), y = 2 * U24(d, at + 3), duration = U24(d, at + 12);
                if ((U24(d, at + 6) + 1L) * (U24(d, at + 9) + 1L) >= 1L << 32) throw Bad("animation frame");
                int start = at + 16;
                at = ReadFrame(data, start, start + (int)padded - 16, out Picture? found);
                // Without an image the frame is none, and what follows is read as chunks of the file.
                if (found is not { } picture) continue;
                if (x + (long)picture.Width > canvasWidth || y + (long)picture.Height > canvasHeight) throw Bad("animation frame");
                frames.Add(new Frame(picture, x, y, duration, (bits & 1) != 0, (bits & 2) == 0, start, at - start));
                continue;
            }
            if (tag == Tag("ANIM"u8))
            {
                if (padded < 6) throw Bad("animation header");
                control = true;
            }
            at += (int)padded;
        }
        return frames.Count > 0 ? frames : throw Bad("no animation frames");
    }

    /// <summary>Reads the alpha and image chunks of a frame; returns the position after them.</summary>
    private static int ReadFrame(ReadOnlyMemory<byte> data, int start, int end, out Picture? picture)
    {
        ReadOnlySpan<byte> d = data.Span;
        int at = start;
        bool alpha = false;
        Picture? found = null;
        while (at < d.Length)
        {
            if (d.Length - at < 8) throw CoderSupport.Truncated();
            uint tag = U32(d, at), size = U32(d, at + 4);
            long padded = 8L + size + (size & 1);
            if (padded > d.Length - at) throw Bad("chunk size");
            if (tag == Tag("ALPH"u8) && !alpha)
            {
                if (found != null) throw Bad("chunk order");
                alpha = true;
            }
            else if ((tag == Tag("VP8L"u8) || tag == Tag("VP8 "u8)) && (found == null || (tag == Tag("VP8L"u8) && alpha)))
            {
                if (tag == Tag("VP8L"u8) && alpha) throw Bad("alpha of a lossless frame");
                found = ReadPicture(data.Slice(start, at + (int)padded - start), false);
            }
            else break;
            at += (int)padded;
        }
        if (found == null && alpha || at > end) throw Bad("animation frame");
        picture = found;
        return at;
    }

    /// <summary>
    /// The chunks around the image. Empty when libwebpmux finds the file inconsistent: the original then silently goes
    /// without profiles and loop count.
    /// </summary>
    internal static Dictionary<uint, ReadOnlyMemory<byte>> ReadChunks(ReadOnlyMemory<byte> data, out int flags)
    {
        ReadOnlySpan<byte> d = data.Span;
        Dictionary<uint, ReadOnlyMemory<byte>> chunks = [], none = [];
        flags = 0;
        int images = 0, frames = 0;
        bool alphaOnly = false, partial = false, extended = U32(d, 12) == Tag("VP8X"u8);
        for (int at = 12; at < d.Length;)
        {
            if (d.Length - at < 8) return none;
            uint tag = U32(d, at), size = U32(d, at + 4);
            if (size > d.Length - at - 8 || size > MaxPayload || size + 1 < size) return none;
            if (tag == Tag("ALPH"u8))
            {
                if (partial) return none;
                partial = alphaOnly = true;
            }
            else if (tag == Tag("VP8 "u8) || tag == Tag("VP8L"u8))
            {
                partial = false;
                images++;
            }
            else
            {
                if (partial) return none;
                if (tag == Tag("ANMF"u8))
                {
                    // MuxImageParse(): a frame has to begin with its image.
                    if (size < 24 || U32(d, at + 24) is var part && part != Tag("ALPH"u8) && part != Tag("VP8 "u8) && part != Tag("VP8L"u8)) return none;
                    frames++;
                }
                else if (!chunks.TryAdd(tag, data.Slice(at + 8, (int)size)) && (tag == Tag("VP8X"u8) || tag == Tag("ICCP"u8)
                    || tag == Tag("EXIF"u8) || tag == Tag("XMP "u8) || tag == Tag("ANIM"u8))) return none;
            }
            at = (int)Math.Min(at + 8L + size + (size & 1), d.Length);
        }
        if (partial) return none;
        if (extended) flags = d[20];
        else if (images != 1 || alphaOnly) return none;
        bool animated = (flags & Animated) != 0, control = chunks.ContainsKey(Tag("ANIM"u8));
        if (chunks.ContainsKey(Tag("ICCP"u8)) != ((flags & Icc) != 0) || chunks.ContainsKey(Tag("EXIF"u8)) != ((flags & Exif) != 0)
            || chunks.ContainsKey(Tag("XMP "u8)) != ((flags & Xmp) != 0)) return none;
        if (animated ? !control || frames == 0 : control || frames > 0 || images != 1) return none;
        if (alphaOnly && (flags & AlphaFlag) == 0) return none;
        return chunks;
    }
}
