using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders;

/// <summary>ReadOneJNGImage(): colours as a JPEG stream, transparency as another one or as the data of a gray PNG.</summary>
internal static class JngDecoder
{
    internal static ReadOnlySpan<byte> Signature => [0x8b, 0x4a, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    /// <summary>Decodes the chunks from JHDR to IEND, and moves the reader after them.</summary>
    public static Image Decode(ref ByteReader r)
    {
        int width = 0, height = 0, type = 0, alphaDepth = 8, alphaMethod = 0;
        bool started = false, ended = false;
        ImageAttributes a = new() { Depth = 16 };
        using PooledBufferWriter color = new(), alpha = new();
        while (r.Remaining >= 8)
        {
            uint length = r.U32BE(), name = r.U32BE();
            if (length > int.MaxValue) throw MngDecoder.Error("improper image header");
            if (length > r.Length) throw CoderSupport.Truncated();
            // Whatever is missing at the end counts as zeros.
            int available = Math.Min((int)length, r.Remaining);
            ReadOnlySpan<byte> s = r.Take(available);
            if (available < length)
            {
                byte[] padded = new byte[length];
                s.CopyTo(padded);
                s = padded;
            }
            r.Skip(Math.Min(4, r.Remaining));
            if (!started && name is 0x4a444154 or 0x4a644141 or 0x49444154 or 0x4a444141) // JDAT, JdAA, IDAT, JDAA
            {
                started = true;
                if (width == 0) throw MngDecoder.Error("negative or zero image size");
                if (type >= 12 && alphaMethod is not (0 or 8)) throw MngDecoder.Error("improper image header");
            }
            switch (name)
            {
                case 0x4a484452: // JHDR
                    if (length != 16) break;
                    uint w = BinaryPrimitives.ReadUInt32BigEndian(s), h = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
                    if (w == 0 || h == 0) throw MngDecoder.Error("negative or zero image size");
                    if (w > 65535 || h > 65535) throw MngDecoder.Error("improper image header");
                    (width, height, type, alphaDepth, alphaMethod) = ((int)w, (int)h, s[8], s[12], s[13]);
                    a.Interlace = s[11] != 0 ? Interlace.PNG : Interlace.None;
                    break;
                case 0x4a444154: Append(color, s); break;
                case 0x49444154:
                    // The checksum that the original computes for an empty chunk is wrong.
                    if (type >= 12 && length == 0) throw new MagickException("IDAT: CRC error");
                    if (type >= 12) PngEncoder.Chunk(alpha, "IDAT"u8, s);
                    break;
                case 0x4a444141 or 0x4a644141:
                    if (type >= 12) Append(alpha, s);
                    break;
                case 0x624b4744: // bKGD
                    if (length == 2) a.Background = PixelColor.FromBytes(s[1], s[1], s[1]);
                    else if (length == 6) a.Background = PixelColor.FromBytes(s[1], s[3], s[5]);
                    break;
                case 0x67414d41: // gAMA
                    if (length == 4) a.Gamma = BinaryPrimitives.ReadUInt32BigEndian(s) * 0.00001;
                    break;
                case 0x6348524d: // cHRM
                    if (length == 32) a.Chromaticity = ReadPrimaries(s);
                    break;
                case 0x73524742: // sRGB
                    if (length != 1) break;
                    a.RenderingIntent = PngDecoder.IntentOf(s[0]);
                    a.Gamma = 0.45455f;
                    a.Chromaticity = new(0.64f, 0.33f, 0.3f, 0.6f, 0.15f, 0.06f, 0.3127f, 0.329f);
                    break;
                case 0x6f464673: // oFFs
                    if (length <= 8) break;
                    int x = BinaryPrimitives.ReadInt32BigEndian(s), y = BinaryPrimitives.ReadInt32BigEndian(s[4..]), divisor = s[8] != 0 ? 10000 : 1;
                    a.Page = a.Page with { X = x / divisor, Y = y / divisor };
                    break;
                case 0x70485973: // pHYs
                    if (length <= 8) break;
                    a.ResolutionX = BinaryPrimitives.ReadUInt32BigEndian(s);
                    a.ResolutionY = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
                    if (s[8] != 1) break;
                    a.Units = ResolutionUnits.PixelsPerCentimeter;
                    a.ResolutionX /= 100.0;
                    a.ResolutionY /= 100.0;
                    break;
            }
            if (ended = name == 0x49454e44) break; // IEND
        }
        if (!ended) throw MngDecoder.Error("improper image header");
        if (!started) throw CoderSupport.Truncated();

        MagickSettings plain = new();
        using Image colors = new JpegCoder().Read(color.WrittenMemory, "JPEG", plain)[0];
        if (colors.Width != width || colors.Height != height) throw MngDecoder.Error("improper image header");
        using Image? opacity = type >= 12 ? ReadAlpha() : null;
        if (opacity is not null && (opacity.Width != width || opacity.Height != height)) throw MngDecoder.Error("improper image header");
        if (a.Page.Width == 0 && a.Page.Height == 0) a.Page = a.Page with { Width = width, Height = height };
        return Join(colors, opacity, a);

        Image ReadAlpha()
        {
            if (alphaMethod == 8) return new JpegCoder().Read(alpha.WrittenMemory, "JPEG", plain)[0];
            using PooledBufferWriter png = new();
            png.Write(PngCoder.Signature);
            Span<byte> header = stackalloc byte[13];
            header.Clear();
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
            header[8] = (byte)alphaDepth;
            PngEncoder.Chunk(png, "IHDR"u8, header);
            png.Write(alpha.WrittenSpan);
            PngEncoder.Chunk(png, "IEND"u8, default);
            return new PngDecoder(png.WrittenMemory, plain).Decode();
        }
    }

    private static void Append(PooledBufferWriter target, ReadOnlySpan<byte> s) => target.Write(s);

    private static Chromaticity ReadPrimaries(ReadOnlySpan<byte> s)
    {
        Span<double> p = stackalloc double[8];
        for (int i = 0; i < 8; i++) p[i] = 0.00001 * BinaryPrimitives.ReadUInt32BigEndian(s[(4 * i)..]);
        return new(p[2], p[3], p[4], p[5], p[6], p[7], p[0], p[1]);
    }

    private static Image Join(Image colors, Image? opacity, ImageAttributes attributes)
    {
        Image image = new(colors.Width, colors.Height, Colorspace.sRGB, opacity is not null, clear: false) { Attributes = attributes };
        int from = colors.Channels, to = image.Channels, green = colors.IsGray ? 0 : 1, blue = colors.IsGray ? 0 : 2, alphaChannels = opacity?.Channels ?? 0;
        RowParallel.ForRange(image.Height, image.Stride, (start, end) =>
        {
            for (int y = start; y < end; y++)
            {
                ReadOnlySpan<float> s = colors.Row(y);
                Span<float> t = image.MutableRow(y);
                for (int i = 0, j = 0; j < t.Length; i += from, j += to) (t[j], t[j + 1], t[j + 2]) = (s[i], s[i + green], s[i + blue]);
                if (opacity is null) continue;
                ReadOnlySpan<float> o = opacity.Row(y);
                for (int i = 0, j = 3; j < t.Length; i += alphaChannels, j += to) t[j] = o[i];
            }
        });
        return image;
    }
}
