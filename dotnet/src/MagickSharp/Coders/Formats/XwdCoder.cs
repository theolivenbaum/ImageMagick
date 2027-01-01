// The access to pixels is derived from ImUtil.c of libX11, copyright 1986, 1998 The Open Group. See licenses/libx11.txt.
using MagickSharp.Coders.Metadata;
using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>Window dumps of the X Window System (coders/xwd.c).</summary>
internal sealed class XwdCoder : IImageCoder
{
    private const int HeaderSize = 100, ColorSize = 12, FileVersion = 7;
    private const int XYBitmap = 0, XYPixmap = 1, ZPixmap = 2, MsbFirst = 1;
    private const int PseudoColor = 3, DirectColor = 5;

    public IReadOnlyList<string> Formats { get; } = ["XWD"];
    public bool CanWrite => true;
    public bool CopiesData => true;
    public bool Matches(ReadOnlySpan<byte> h)
        => h.Length >= 8 && h[1] == 0 && h[2] == 0 && (h[4] == 7 && h[5] == 0 && h[6] == 0 || h[5] == 0 && h[6] == 0 && h[7] == 7);

    /// <summary>The part of XWDFileHeader and XImage that matters for the pixels.</summary>
    private readonly record struct Layout(int Format, int Depth, int Width, int Height, int Offset, bool BytesMsb, int Unit, bool BitsMsb, int Pad, int BitsPerPixel, int RowBytes)
    {
        private uint DepthMask => Depth == 32 ? uint.MaxValue : (1u << Depth) - 1;

        /// <summary>XGetPixel() for a line. Bytes behind the end of the data, which strange headers can ask for, are 0 here.</summary>
        public void GetPixels(ReadOnlySpan<byte> data, int y, Span<uint> line)
        {
            ReadOnlySpan<byte> s = data[Math.Min(data.Length, y * RowBytes)..];
            uint mask = DepthMask;
            if ((BitsPerPixel | Depth) == 1) for (int x = 0; x < line.Length; x++) line[x] = GetBit(s, x);
            else if (Format == XYPixmap)
            {
                line.Clear();
                for (int plane = 0; plane < Depth; plane++)
                {
                    ReadOnlySpan<byte> t = data[(int)Math.Min(data.Length, ((long)plane * Height + y) * RowBytes)..];
                    for (int x = 0; x < line.Length; x++) line[x] = line[x] << 1 | GetBit(t, x);
                }
                if (BitsPerPixel != Depth) foreach (ref uint v in line) v &= mask;
            }
            else if (Format != ZPixmap) line.Clear();
            else switch (BitsPerPixel)
            {
                case 8: for (int x = 0; x < line.Length && x < s.Length; x++) line[x] = s[x] & mask; break;
                case 16:
                    for (int x = 0; x < line.Length; x++, s = s[2..]) line[x] = (BytesMsb ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s)) & mask;
                    break;
                case 32:
                    for (int x = 0; x < line.Length; x++, s = s[4..]) line[x] = (BytesMsb ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s)) & mask;
                    break;
                case 24:
                    for (int x = 0; x < line.Length; x++, s = s[3..]) line[x] = (BytesMsb ? (uint)(s[0] << 16 | s[1] << 8 | s[2]) : (uint)(s[2] << 16 | s[1] << 8 | s[0])) & mask;
                    break;
                default:
                    // Other sizes are not shifted into place, except for 4 bits.
                    for (int x = 0; x < line.Length; x++)
                    {
                        int at = x * BitsPerPixel >> 3;
                        uint v = At(s, at);
                        if (BitsPerPixel > 8) v |= At(s, at + 1) << 8;
                        if (BitsPerPixel == 4) v = ((x & 1) != 0) == BytesMsb ? v & 15 : v >> 4;
                        line[x] = BitsPerPixel == Depth ? v : v & mask;
                    }
                    break;
            }
        }

        private static uint At(ReadOnlySpan<byte> s, int index) => (uint)index < (uint)s.Length ? s[index] : 0u;

        private uint GetBit(ReadOnlySpan<byte> s, int x)
        {
            int bit = (x + Offset) % Unit, unit = Unit >> 3, start = (x + Offset) / Unit * unit, b = bit >> 3;
            // _xynormalizeimagebits(): bytes in the order of the bits, and bits from the lowest up.
            if (BytesMsb != BitsMsb) b = unit - 1 - b;
            return At(s, start + b) >> (BitsMsb ? 7 - (bit & 7) : bit & 7) & 1;
        }
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s.Length < HeaderSize) throw new MagickException("unable to read image header `'");
        uint[] h = new uint[HeaderSize / 4];
        for (int i = 0; i < h.Length; i++) h[i] = BinaryPrimitives.ReadUInt32BigEndian(s[(4 * i)..]);
        (uint headerSize, uint pixmap, uint depth, uint width, uint height, uint offset, uint byteOrder) = (h[0], h[2], h[3], h[4], h[5], h[6], h[7]);
        (uint unit, uint bitOrder, uint pad, uint bits, uint rowBytes, uint visual) = (h[8], h[9], h[10], h[11], h[12], h[13]);
        uint colorCount = h[19];
        if (h[1] != FileVersion) throw new MagickException("file format version mismatch `'");
        Check(headerSize >= HeaderSize && offset < width);
        Check(visual switch { 0 or 1 => bits == 1, 2 or 3 => bits is >= 1 and <= 15 && h[18] != 0, 4 or 5 => bits is 16 or 24 or 32, _ => false });
        Check(pixmap switch { XYBitmap => depth == 1, XYPixmap or ZPixmap => depth is >= 1 and <= 32 && pad is 8 or 16 or 32, _ => false });
        Check(unit is 8 or 16 or 32 && byteOrder <= 1 && bitOrder <= 1 && pad % 8 == 0 && pad <= 32);
        uint commentSize = headerSize - HeaderSize;
        if (commentSize > s.Length) throw new MagickException("insufficient image data in file `'");
        if (commentSize > s.Length - HeaderSize) throw End();
        string comment = Metadata.ProfileReader.Text(Terminated(s.Slice(HeaderSize, (int)commentSize)).ToArray());
        s = s[(int)headerSize..];
        Check(rowBytes <= int.MaxValue && width <= 65535 && height <= 65535 && offset <= int.MaxValue);
        // XInitImage() rounds to the padding, the check before it to the unit.
        long needed = pixmap == ZPixmap ? (width * bits + 7) / 8 : (width + (long)offset + unit - 1) / unit * (unit >> 3);
        Check(rowBytes == 0 || rowBytes >= needed);
        if (pad == 0) throw End();
        long rounded = ((pixmap == ZPixmap ? width * bits : width + (long)offset) + pad - 1) / pad * (pad >> 3);
        if (rowBytes == 0) rowBytes = (uint)rounded;
        else if (rowBytes < rounded) throw End();
        bool isDirect = colorCount == 0 || (h[14] | h[15] | h[16]) != 0, isAuthentic = false;
        PixelColor[] colors = [];
        if (colorCount != 0)
        {
            Check((ulong)colorCount * ColorSize <= (ulong)data.Length);
            if (colorCount > s.Length / ColorSize) throw End();
            colors = new PixelColor[colorCount];
            for (int i = 0; i < colors.Length; i++, s = s[ColorSize..])
            {
                colors[i] = new(BinaryPrimitives.ReadUInt16BigEndian(s[4..]), BinaryPrimitives.ReadUInt16BigEndian(s[6..]), BinaryPrimitives.ReadUInt16BigEndian(s[8..]));
                isAuthentic |= s[10] != 0;
            }
        }
        long size = (long)rowBytes * height * (pixmap == ZPixmap ? 1 : depth);
        if (size > data.Length) throw new MagickException("insufficient image data in file `'");
        if (size > s.Length) throw new MagickException("unable to read image data `'");
        if (size == 0) throw new MagickException("memory allocation failed `'");
        ReadOnlyMemory<byte> source = data[^s.Length..][..(int)size];
        Layout layout = new((int)pixmap, (int)depth, (int)width, (int)height, (int)offset, byteOrder == MsbFirst, (int)unit, bitOrder == MsbFirst, (int)pad, (int)bits, (int)rowBytes);

        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, false, size, 8, clear: false);
        image.Attributes.Depth = 8;
        image.Attributes.Properties["comment"] = comment;
        if (isDirect && isAuthentic && colors.Length > 0) StoreMapped(image, source, layout, colors, h.AsSpan(14, 3).ToArray(), settings);
        else if (isDirect) StoreDirect(image, source, layout, h.AsSpan(14, 3).ToArray());
        else if (colors.Length > 65536)
        {
            image.Dispose();
            throw new MagickException("memory allocation failed `'");
        }
        else StorePalette(image, source, layout, colors, settings);
        return [image];

        static void Check(bool isRight)
        {
            if (!isRight) throw new MagickException("improper image header `'");
        }

        static MagickException End() => new("unexpected end-of-file `'");

        static ReadOnlySpan<byte> Terminated(ReadOnlySpan<byte> s) => s.IndexOf((byte)0) is >= 0 and { } n ? s[..n] : s;
    }

    private delegate void LineReader(ReadOnlySpan<uint> pixels, Span<float> row, int y);

    private static void Store(Image image, ReadOnlyMemory<byte> source, Layout layout, LineReader convert)
        => RowParallel.ForRange(image.Height, image.Stride * 4L * (layout.Format == XYPixmap ? layout.Depth : 1), (from, to) =>
        {
            uint[] pixels = ArrayPool<uint>.Shared.Rent(image.Width);
            try
            {
                Span<uint> line = pixels.AsSpan(0, image.Width);
                for (int y = from; y < to; y++)
                {
                    layout.GetPixels(source.Span, y, line);
                    convert(line, image.MutableRow(y), y);
                }
            }
            finally { ArrayPool<uint>.Shared.Return(pixels); }
        });

    private static (int Shift, uint Mask) Split(uint mask)
    {
        int shift = mask == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(mask);
        return (shift, mask >> shift);
    }

    private static void StoreDirect(Image image, ReadOnlyMemory<byte> source, Layout layout, uint[] masks)
    {
        if (layout is { Format: ZPixmap, BitsPerPixel: 24 or 32, Depth: >= 24 } && masks is [0xff0000, 0xff00, 0xff])
        {
            int start = layout is { BitsPerPixel: 32, BytesMsb: true } ? 1 : 0;
            RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
            {
                byte[] scratch = Zlib.Pool.Rent(3 * image.Width);
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> s = source.Span[(y * layout.RowBytes)..];
                    if (layout.BitsPerPixel == 32)
                    {
                        Span<byte> t = scratch.AsSpan(0, 3 * image.Width);
                        for (int i = 0, o = 0; o < t.Length - 2; i += 4, o += 3) (t[o], t[o + 1], t[o + 2]) = (s[i + start], s[i + start + 1], s[i + start + 2]);
                        s = t;
                    }
                    SampleConversion.UnpackRow(s[..(3 * image.Width)], layout.BytesMsb ? SampleLayout.Rgb : SampleLayout.Bgr, SampleFormat.UInt8, image, y);
                }
                Zlib.Pool.Return(scratch);
            });
            return;
        }
        ((int rs, uint rm), (int gs, uint gm), (int bs, uint bm)) = (Split(masks[0]), Split(masks[1]), Split(masks[2]));
        Store(image, source, layout, (pixels, row, _) =>
        {
            foreach (uint v in pixels)
            {
                row[2] = Scale(v >> bs & bm, bm);
                row[1] = Scale(v >> gs & gm, gm);
                row[0] = Scale(v >> rs & rm, rm);
                row = row[3..];
            }
        });

        static float Scale(uint v, uint mask) => mask == 0 ? 0 : (ushort)(v * 65535UL / mask);
    }

    private static void StoreMapped(Image image, ReadOnlyMemory<byte> source, Layout layout, PixelColor[] colors, uint[] masks, MagickSettings settings)
    {
        ((int rs, uint rm), (int gs, uint gm), (int bs, uint bm)) = (Split(masks[0]), Split(masks[1]), Split(masks[2]));
        int failed = 0;
        Store(image, source, layout, (pixels, row, _) =>
        {
            foreach (uint v in pixels)
            {
                row[2] = (float)colors[Constrain(v >> bs & bm)].Blue;
                row[1] = (float)colors[Constrain(v >> gs & gm)].Green;
                row[0] = (float)colors[Constrain(v >> rs & rm)].Red;
                row = row[3..];
            }
        });
        if (failed != 0) ReportIndex(settings);

        int Constrain(uint index)
        {
            if (index < (uint)colors.Length) return (int)index;
            Volatile.Write(ref failed, 1);
            return 0;
        }
    }

    private static void StorePalette(Image image, ReadOnlyMemory<byte> source, Layout layout, PixelColor[] colors, MagickSettings settings)
    {
        image.Attributes.Colormap = colors;
        image.Attributes.StorageClass = StorageClass.Pseudo;
        int failed = 0;
        byte[]? indices = colors.Length is > 0 and <= 256 ? IndexPlane.Rent(image.Width * image.Height) : null;
        Store(image, source, layout, (pixels, row, y) =>
        {
            Span<byte> kept = indices is null ? default : indices.AsSpan(y * image.Width, image.Width);
            for (int x = 0; x < pixels.Length; x++, row = row[3..])
            {
                uint v = pixels[x];
                if (v >= (uint)colors.Length)
                {
                    Volatile.Write(ref failed, 1);
                    v = 0;
                }
                PixelColor c = colors[v];
                (row[2], row[1], row[0]) = ((float)c.Blue, (float)c.Green, (float)c.Red);
                if (x < kept.Length) kept[x] = (byte)v;
            }
        });
        if (indices is not null) PaletteReader.AttachIndices(image, indices);
        if (failed != 0) ReportIndex(settings);
    }

    private static void ReportIndex(MagickSettings settings)
    {
        if (settings.Session.CollectsErrors) settings.Session.Error("invalid colormap index `'");
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (images[0].Width > 65535 || images[0].Height > 65535) throw new MagickException("width or height exceeds limit `'");
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        using IndexedImage? indexed = IndexedImage.ForWriter(image);
        byte[]? comment = images[0].Attributes.Properties.TryGetValue("comment", out string? text) ? ProfileReader.Bytes(text) : null;
        uint width = (uint)image.Width, height = (uint)image.Height, colors = (uint)(indexed?.Count ?? 0);
        bool isDirect = indexed is null;
        uint pad = isDirect ? 32u : 8, bits = isDirect ? 24u : 8, rowBytes = (width * bits + pad - 1) / pad * (pad >> 3);
        foreach (uint v in (ReadOnlySpan<uint>)[(uint)(HeaderSize + (comment?.Length ?? 0) + 1), FileVersion, ZPixmap, bits, width, height, 0, MsbFirst, pad, MsbFirst, pad, bits, rowBytes,
            isDirect ? DirectColor : (uint)PseudoColor, isDirect ? 0xff0000u : 0, isDirect ? 0xff00u : 0, isDirect ? 0xffu : 0, bits, isDirect ? 256 : colors, colors,
            width, height, 0, 0, 0]) output.WriteU32BE(v);
        if (comment is not null) output.Write(comment);
        output.WriteByte(0);
        if (indexed is null)
        {
            CoderSupport.PackRows(image, output, (int)rowBytes, SampleLayout.Rgb, SampleFormat.UInt8);
            return;
        }
        PixelColor[] map = image.Attributes.Colormap!;
        for (int i = 0; i < map.Length; i++)
        {
            output.WriteU32BE((uint)i);
            foreach (double v in (ReadOnlySpan<double>)[map[i].Red, map[i].Green, map[i].Blue]) output.WriteU16BE(Quantum.ToUInt16((float)v));
            output.WriteByte(7);
            output.WriteByte(0);
        }
        for (int y = 0; y < image.Height; y++)
        {
            indexed.PackRow(y, image.Width, 8, output.GetSpan((int)rowBytes)[..(int)rowBytes]);
            output.Advance((int)rowBytes);
        }
    }
}
