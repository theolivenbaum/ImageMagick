using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// Apple QuickDraw pictures (coders/pict.c). As in the original, only the raster part is drawn: pixel maps, embedded
/// JPEG images and profiles. All other opcodes are skipped.
/// </summary>
internal sealed class PictCoder : IImageCoder
{
    private const int JpegOp = 0x8200;

    public IReadOnlyList<string> Formats { get; } = ["PICT", "PCT"];
    public bool CanWrite => true;
/// <summary>The signature at offset 522 is of no use to the original either: it looks at 512 bytes.</summary>
    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 12 && h.StartsWith("PICT"u8);

    private readonly record struct Box(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    /// <summary>Reads like ReadBlob*(): past the end everything is 0 and only a flag tells.</summary>
    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position { get; private set; }
        public bool AtEnd { get; private set; }

        public ReadOnlySpan<byte> Take(long count)
        {
            int n = (int)Math.Min(count, _data.Length - Position);
            if (n < count) AtEnd = true;
            ReadOnlySpan<byte> s = _data.Slice(Position, n);
            Position += n;
            return s;
        }

        public void Skip(long count)
        {
            if (count > 0) Take(count);
        }

        public int Byte() => Take(1) is [byte b] ? b : -1;
        public int U16() => Take(2) is { Length: 2 } s ? BinaryPrimitives.ReadUInt16BigEndian(s) : 0;
        public uint U32() => Take(4) is { Length: 4 } s ? BinaryPrimitives.ReadUInt32BigEndian(s) : 0;

        public Box Box()
        {
            int top = U16(), left = U16(), bottom = U16(), right = U16();
            if (AtEnd || ((top | left | bottom | right) & 0x8000) != 0 || bottom < top || right < left) throw CoderSupport.Corrupt("improper image header");
            return new(left, top, right, bottom);
        }

        public (int Bits, int Components, int Depth, int X, int Y) Pixmap()
        {
            Skip(8);
            int x = U16();
            Skip(2);
            int y = U16();
            Skip(4);
            int bits = U16(), components = U16(), depth = U16();
            Skip(12);
            if (AtEnd || bits is 0 or > 32 || components is 0 or > 4 || depth is 0 or > 32) throw CoderSupport.Corrupt("improper image header");
            return (bits, components, depth, x, y);
        }

        /// <summary>A size, which may not exceed that of the file.</summary>
        public int Extent()
        {
            int length = U16();
            return length <= _data.Length ? length : throw Short();
        }
    }

    private static MagickException Short() => new("insufficient image data in file");

    /// <summary>Length of the operands of the opcodes 0 to 0xa1 that are skipped; the codes[] table.</summary>
    private static int OperandLength(int code) => code switch
    {
        0x02 or 0x09 or 0x0a or 0x10 or 0x20 => 8,
        0x03 or 0x05 or 0x08 or 0x0d or 0x15 or 0x16 or 0x23 => 2,
        0x04 or 0x11 => 1,
        0x06 or 0x07 or 0x0b or 0x0c or 0x0e or 0x0f or 0x21 => 4,
        0x1a or 0x1b or 0x1d or 0x1f or 0x22 => 6,
        (>= 0x24 and <= 0x27) or (>= 0x2c and <= 0x2f) or (>= 0x92 and <= 0x97) or (>= 0x9c and <= 0x9f) or 0xa0 => 2,
        >= 0x30 and <= 0x5f => (code & 8) == 0 ? 8 : 0,
        >= 0x60 and <= 0x67 => 12,
        >= 0x68 and <= 0x6f => 4,
        _ => 0,
    };

    // ---- reading

    /// <summary>The picture. It is created when first drawn to, as a clip region only sets its size.</summary>
    private sealed class Canvas(int width, int height, long budget)
    {
        private Image? _image;
        public int Width = width, Height = height;
        public bool HasWrongIndex;
        public ImageAttributes Attributes = new() { Depth = 8, ResolutionX = 72, ResolutionY = 72 };

        public Image Image
        {
            get
            {
                if (_image is not null) return _image;
                Spend(Width, Height);
                _image = CoderSupport.NewImage(Width, Height, Colorspace.sRGB, false, Array.MaxLength, 1, true);
                return _image;
            }
        }

        public void Reset(int width, int height)
        {
            (Width, Height) = (width, height);
            _image?.Dispose();
            _image = null;
        }

        /// <summary>Opcodes of a few bytes can ask for any number of pixels, again and again.</summary>
        public void Spend(int width, int height)
        {
            if ((budget -= (long)width * height) < 0) throw new MagickException("cache resources exhausted");
        }

        public Image Finish()
        {
            Image image = Image;
            image.Attributes = Attributes;
            return image;
        }
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        Cursor r = new(data.Span);
        int first = r.Byte(), second = r.Byte();
        // The original compares through signed characters.
        if (first >= 128 || second >= 128 || data.Length % 65536 != (first << 8 | second))
        {
            int third = r.Byte(), fourth = r.Byte();
            if ((first, second, third, fourth) != ('P', 'I', 'C', 'T')) r.Skip(508);
            r.U16();
        }
        Box frame = r.Box();
        int c;
        while ((c = r.Byte()) == 0) { }
        if (c != 0x11) throw CoderSupport.Corrupt("improper image header");
        int version = r.Byte();
        if (version is not (1 or 2) || version == 2 && r.Byte() != 0xff || frame.Width == 0 || frame.Height == 0)
            throw CoderSupport.Corrupt("improper image header");
        Canvas canvas = new(frame.Width, frame.Height, Math.Max(1L << 28, 4096L * data.Length));
        bool jpeg = false;

        // Every error is reported once.
        List<Image> Done()
        {
            if (canvas.HasWrongIndex) PaletteReader.ReportIndex(settings);
            return [canvas.Finish()];
        }

        while (!r.AtEnd)
        {
            int code = 0;
            if (version == 1 || r.Position % 2 != 0) code = r.Byte() & 0xffff;
            if (version == 2) code = r.U16();
            switch (code)
            {
                case 0: continue;
                case 0x01:
                    int length = r.Extent();
                    if (length != 10)
                    {
                        r.Skip(length - 2);
                        break;
                    }
                    frame = r.Box();
                    if (frame.Width == 0 || frame.Height == 0) throw new MagickException("negative or zero image size");
                    canvas.Reset(frame.Width, frame.Height);
                    break;
                case 0x12 or 0x13 or 0x14:
                    frame = SkipPattern(ref r, canvas.Attributes, frame);
                    break;
                case >= 0x70 and <= 0x77: r.Skip(r.Extent() - 2); break;
                case 0x90 or 0x91 or 0x98 or 0x99 or 0x9a or 0x9b: frame = DrawPixels(ref r, code, canvas, jpeg, data.Length); break;
                case 0xa1: ReadComment(ref r, canvas.Attributes); break;
                case <= 0xa1: r.Skip(OperandLength(code)); break;
                case 0xc00: r.Skip(24); break;
                case (>= 0xb0 and <= 0xcf) or (>= 0x8000 and <= 0x80ff): break;
                case JpegOp:
                    jpeg = true;
                    long size = r.U32();
                    if (size > data.Length) throw Short();
                    if (size <= 154) break;
                    r.Skip(24);
                    frame = r.Box();
                    r.Skip(122);
                    int start = r.Position;
                    if (r.Take(size - 154).Length != size - 154) throw CoderSupport.Corrupt("improper image header");
                    DrawJpeg(data.Slice(start, (int)size - 154), canvas, frame, settings);
                    break;
                case 0xff or 0xffff: return Done();
                case (>= 0xd0 and <= 0xfe) or >= 0x8100: r.Skip(r.Extent()); break;
                case >= 0x100 and <= 0x7fff:
                    length = code >> 7 & 0xff;
                    if (length > data.Length) throw Short();
                    r.Skip(length);
                    break;
            }
        }
        return Done();
    }

    private static Box SkipPattern(ref Cursor r, ImageAttributes a, Box frame)
    {
        int kind = r.U16();
        r.Skip(8);
        if (kind == 2)
        {
            r.Skip(5);
            return frame;
        }
        if (kind != 1) throw CoderSupport.Corrupt("unknown pattern type");
        r.Extent();
        frame = r.Box();
        (int bits, _, a.Depth, int x, int y) = r.Pixmap();
        (a.ResolutionX, a.ResolutionY) = (x, y);
        a.Units = ResolutionUnits.PixelsPerInch;
        r.Skip(6);
        int length = r.Extent();
        r.Skip(4 * (length + 1));
        // The original has width and height the wrong way round and takes the number of colours for the size of a row.
        int width = frame.Height, height = frame.Width;
        if (bits <= 8) length &= 0x7fff;
        if (bits == 16) width <<= 1;
        if (length == 0) length = width;
        if (length < 8) r.Skip((long)length * height);
        else for (int i = 0; i < height && !r.AtEnd; i++) r.Skip(length > 250 ? r.Extent() : Math.Max(r.Byte(), 0));
        return frame;
    }

    private static void ReadComment(ref Cursor r, ImageAttributes a)
    {
        int kind = r.U16(), length = r.Extent();
        if (length == 0) return;
        r.Skip(4);
        length -= Math.Min(length, 4);
        if (length == 0) return;
        ReadOnlySpan<byte> s = r.Take(length);
        if (s.Length != length) throw new MagickException("unable to read image data");
        if (kind == 0xe0) Metadata.ProfileReader.Set(a, "icc", s.ToArray());
        else if (kind == 0x1f2) Metadata.ProfileReader.Set(a, "iptc", s.ToArray());
    }

    private static Box DrawPixels(ref Cursor r, int code, Canvas canvas, bool jpeg, int fileLength)
    {
        int rowBytes = 0;
        bool direct = code is 0x9a or 0x9b;
        if (direct) r.Skip(6);
        else rowBytes = r.U16();
        bool pixmap = direct || (rowBytes & 0x8000) != 0;
        Box frame = r.Box();
        (int bits, int components, int depth) = (1, 1, 8);
        if (pixmap) (bits, components, depth, _, _) = r.Pixmap();
        PixelColor[] map = [];
        if (!direct && pixmap)
        {
            r.Skip(4);
            int flags = r.U16(), colors = r.U16() + 1;
            if (6L * colors > fileLength) throw Short();
            map = new PixelColor[colors];
            for (int i = 0; i < colors; i++)
            {
                double gray = i * (Quantum.Range / Math.Max(colors - 1, 1));
                map[i] = new(gray, gray, gray);
            }
            for (int i = 0; i < colors; i++)
            {
                int k = r.U16() % colors;
                if ((flags & 0x8000) != 0) k = i;
                map[k] = new(r.U16(), r.U16(), r.U16());
            }
        }
        if (r.AtEnd) throw Short();
        Box source = r.Box(), target = r.Box();
        r.Skip(2);
        if (code is 0x91 or 0x99 or 0x9b) r.Skip(r.Extent() - 2);
        int width = frame.Width, height = frame.Height;
        if (width == 0 || height == 0) throw new MagickException("negative or zero image size");
        if ((long)height * width / 8 > fileLength) throw Short();
        canvas.Spend(width, height);

        bool alpha = pixmap && components == 4;
        int samples = width * (bits == 16 ? 2 : bits != 32 ? 1 : alpha ? 4 : 3), extent = CoderSupport.Size((long)height * (direct ? 4 * width : samples));
        byte[] pixels = Zlib.Pool.Rent(extent);
        try
        {
            Unpack(ref r, pixels.AsSpan(0, extent), samples, height, rowBytes & 0x7fff, bits);
            // Nor does the original draw plain bitmaps.
            if (jpeg || r.AtEnd || !pixmap) return frame;
            Image tile = new(width, height, Colorspace.sRGB, alpha);
            try
            {
                tile.Attributes.Depth = depth;
                if (!direct)
                {
                    tile.Attributes.StorageClass = StorageClass.Pseudo;
                    tile.Attributes.Colormap = map;
                }
                canvas.HasWrongIndex |= !Fill(tile, pixels, direct ? bits : 0, direct && bits != 16 ? components : bits == 16 && direct ? 2 : 1, map);
                if (source.Width != target.Width || source.Height != target.Height)
                {
                    canvas.Spend(target.Width, target.Height);
                    if (target.Width > 0 && target.Height > 0) Operators.Resize.Apply(tile, target.Width, target.Height);
                }
                Compositor.Composite(canvas.Image, tile, ComposeOperator.Copy, true, target.Left, target.Top);
            }
            finally { tile.Dispose(); }
        }
        finally { Zlib.Pool.Return(pixels); }
        return frame;
    }

    /// <summary>False if the colormap lacks an index.</summary>
    private static bool Fill(Image tile, byte[] pixels, int bits, int rows, PixelColor[] map)
    {
        int width = tile.Width, n = tile.Channels;
        PaletteReader? palette = map.Length > 0 ? new(map) : null;
        RowParallel.ForRange(tile.Height, 3L * tile.Stride, (from, to) =>
        {
            float[] planes = ArrayPool<float>.Shared.Rent(4 * width);
            for (int y = from; y < to; y++)
            {
                // In a DirectClass image the rows of all components follow each other, however many there are.
                ReadOnlySpan<byte> s = pixels.AsSpan(y * rows * width);
                Span<float> t = tile.MutableRow(y);
                if (palette is not null) palette.Expand(s[..width], t, tile.HasAlpha);
                else if (bits == 16)
                {
                    if (tile.HasAlpha) t.Fill(Quantum.Opaque);
                    for (int x = 0; x < width; x++, s = s[2..], t = t[n..])
                    {
                        int v = BinaryPrimitives.ReadUInt16BigEndian(s);
                        t[2] = Quantum.FromByte((byte)((v & 0x1f) << 3));
                        // Green takes one bit too many at its left, and so has one at its right too few.
                        (t[0], t[1]) = (Quantum.FromByte((byte)(v >> 8 << 1 & 0xf8)), Quantum.FromByte((byte)((v >> 8 & 3) << 6 | (v & 0xe0) >> 2)));
                    }
                }
                else
                {
                    int planesUsed = tile.HasAlpha ? 4 : 3, available = Math.Min(s.Length, planesUsed * width);
                    Span<float> p = planes.AsSpan(0, planesUsed * width);
                    p.Clear();
                    SampleConversion.FromBytes(s[..available], p[..available]);
                    if (!tile.HasAlpha) Planes.Interleave(p, t);
                    else for (int k = 0; k < 4; k++) Planes.Insert(p.Slice(k * width, width), t, k == 0 ? 3 : k - 1, 4);
                }
            }
            ArrayPool<float>.Shared.Return(planes);
        });
        return palette is not { HasWrongIndex: true };
    }

    /// <summary>DecodeImage(): PackBits per row, or plain rows when they are shorter than 8 bytes.</summary>
    private static void Unpack(ref Cursor r, Span<byte> pixels, int width, int height, int rowBytes, int bits)
    {
        pixels.Clear();
        if (rowBytes == 0) rowBytes = width;
        Span<byte> unpacked = stackalloc byte[8 * 256];
        unpacked.Clear();
        if (rowBytes < 8)
        {
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> s = r.Take(rowBytes);
                if (s.Length != rowBytes) throw CoderSupport.Corrupt("unable to uncompress image");
                CopyTo(pixels, (long)y * width, Expand(s, bits, unpacked));
            }
            return;
        }
        int limit = rowBytes > 250 ? 65535 : 255, unit = bits == 16 ? 2 : 1;
        // Runs that the row cuts short go on with what the buffer holds from earlier rows, as in the original.
        byte[] rented = Zlib.Pool.Rent(limit + 2 * 256 + 2);
        Span<byte> line = rented.AsSpan(0, limit + 2 * 256 + 2);
        line.Clear();
        try
        {
            for (int y = 0; y < height; y++)
            {
                long at = (long)y * width;
                int length = rowBytes > 250 ? r.U16() : r.Byte();
                if (length <= 0) throw CoderSupport.Corrupt("unable to uncompress image");
                ReadOnlySpan<byte> s = r.Take(length);
                if (s.Length != length) throw CoderSupport.Corrupt("unable to uncompress image");
                s.CopyTo(line);
                for (int j = 0; j < length;)
                {
                    int count = line[j++];
                    if (count < 128)
                    {
                        count = (count + 1) * unit;
                        at += CopyTo(pixels, at, Expand(line.Slice(j, count), bits, unpacked));
                        j += count;
                        continue;
                    }
                    ReadOnlySpan<byte> run = Expand(line.Slice(j, unit), bits, unpacked);
                    count = 257 - count;
                    j += unit;
                    if (run.Length == 1)
                    {
                        if (at < pixels.Length) pixels.Slice((int)at, (int)Math.Min(count, pixels.Length - at)).Fill(run[0]);
                        at += count;
                    }
                    else while (count-- > 0) at += CopyTo(pixels, at, run);
                }
            }
        }
        finally { Zlib.Pool.Return(rented); }

        static int CopyTo(Span<byte> pixels, long at, ReadOnlySpan<byte> s)
        {
            if (at < pixels.Length) s[..(int)Math.Min(s.Length, pixels.Length - at)].CopyTo(pixels[(int)at..]);
            return s.Length;
        }
    }

    /// <summary>UnpackScanline(): one byte per pixel. Unknown depths give black.</summary>
    private static ReadOnlySpan<byte> Expand(ReadOnlySpan<byte> s, int bits, Span<byte> buffer)
    {
        if (bits is 8 or 16 or 32) return s;
        if (bits is not (1 or 2 or 4)) return buffer[..s.Length];
        int o = 0;
        foreach (byte b in s) for (int shift = 8 - bits; shift >= 0; shift -= bits) buffer[o++] = (byte)(b >> shift & (1 << bits) - 1);
        return buffer[..o];
    }

    private static void DrawJpeg(ReadOnlyMemory<byte> data, Canvas canvas, Box frame, MagickSettings settings)
    {
        List<Image> tiles = ImageFile.Read(data, ImageFile.Sniff(data.Span) is null ? "JPEG" : null, settings);
        try
        {
            Image tile = tiles[0];
            int width = Math.Max(canvas.Width, frame.Left + tile.Width), height = Math.Max(canvas.Height, frame.Top + tile.Height);
            if (width != canvas.Width || height != canvas.Height)
            {
                Image old = canvas.Image.Clone();
                canvas.Reset(width, height);
                Compositor.Composite(canvas.Image, old, ComposeOperator.Copy, true, 0, 0);
                old.Dispose();
            }
            ColorspaceTransform.Convert(canvas.Image, tile.Colorspace);
            Compositor.Composite(canvas.Image, tile, ComposeOperator.Copy, true, frame.Left, frame.Top);
            canvas.Attributes.Compression = tile.Attributes.Compression;
        }
        finally { foreach (Image t in tiles) t.Dispose(); }
    }

    // ---- writing

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        int width = image.Width, height = image.Height;
        bool jpeg = settings.Compression?.ToUpperInvariant() == "JPEG";
        using IndexedImage? indexed = jpeg ? null : IndexedImage.ForWriter(image);
        int components = indexed is not null ? 1 : image.HasAlpha ? 4 : 3, used = width * components;
        int rowBytes = indexed is not null ? width : 4 * width;
        if (height > 65535 || used > 0x7fff || rowBytes + 256 >= 0x7fff) throw new MagickException("width or height exceeds limit");
        ImageAttributes a = image.Attributes;
        (double x, double y) = (72, 72);
        if (a.ResolutionX > 1e-12 && a.ResolutionY > 1e-12)
        {
            double scale = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2.54 : 1;
            (x, y) = (a.ResolutionX * scale, a.ResolutionY * scale);
        }

        using PooledBufferWriter w = new();
        w.GetSpan(512)[..512].Clear();
        w.Advance(512);
        w.WriteU16BE(0);
        Rectangle(w, width, height);
        foreach (int v in (ReadOnlySpan<int>)[0x11, 0x2ff, 0xc00, 0xfffe, 0, (ushort)x, 0, (ushort)y, 0]) w.WriteU16BE(v);
        Rectangle(w, width, height);
        w.WriteU32BE(0);
        if (a.Profiles.TryGetValue("iptc", out byte[]? profile)) Comment(w, 0x1f2, 0x3842494d, profile);
        if (a.Profiles.TryGetValue("icc", out profile))
        {
            Comment(w, 0xe0, 0, profile);
            Comment(w, 0xe0, 2, []);
        }
        w.WriteU16BE(1);
        w.WriteU16BE(10);
        Rectangle(w, width, height);
        if (jpeg) WriteJpeg(w, image, settings, (ushort)x, (ushort)y);
        w.WriteU16BE(indexed is not null ? 0x98 : 0x9a);
        if (indexed is null) w.WriteU32BE(0xff);
        w.WriteU16BE(rowBytes | 0x8000);
        Rectangle(w, width, height);
        foreach (int v in (ReadOnlySpan<int>)[0, indexed is null ? 4 : 0, 0, 0, (ushort)(x + 0.5), 0, (ushort)(y + 0.5), 0, indexed is null ? 16 : 0,
            indexed is null ? 32 : 8, components, 8, 0, 0, 0, 0, 0, 0]) w.WriteU16BE(v);
        if (indexed is not null)
        {
            w.WriteU32BE(0);
            w.WriteU16BE(0);
            w.WriteU16BE(indexed.Count - 1);
            for (int i = 0; i < indexed.Count; i++)
            {
                PixelColor c = a.Colormap![i];
                foreach (int v in (ReadOnlySpan<int>)[i, Quantum.ToUInt16((float)c.Red), Quantum.ToUInt16((float)c.Green), Quantum.ToUInt16((float)c.Blue)]) w.WriteU16BE(v);
            }
        }
        Rectangle(w, width, height);
        Rectangle(w, width, height);
        w.WriteU16BE(indexed is null ? 0x40 : 0);

        int before = w.WrittenCount;
        WriteRows(w, image, indexed?.Indices, jpeg, rowBytes, components);
        if ((w.WrittenCount - before) % 2 != 0) w.WriteByte(0);
        w.WriteU16BE(0xff);
        // The size of the picture, or what the original has there: the position it went back to.
        BinaryPrimitives.WriteUInt16BigEndian(w.MutableWrittenSpan[512..], 512);
        output.Write(w.WrittenSpan);
    }

    private static void Rectangle(PooledBufferWriter w, int width, int height)
    {
        w.WriteU32BE(0);
        w.WriteU16BE(height);
        w.WriteU16BE(width);
    }

    private static void Comment(PooledBufferWriter w, int kind, uint tag, ReadOnlySpan<byte> data)
    {
        w.WriteU16BE(0xa1);
        w.WriteU16BE(kind);
        w.WriteU16BE((ushort)(data.Length + 4));
        w.WriteU32BE(tag);
        w.Write(data);
    }

    private static void WriteJpeg(PooledBufferWriter w, Image image, MagickSettings settings, int x, int y)
    {
        using PooledBufferWriter blob = new();
        (ImageFile.Find("JPEG") ?? throw new MagickException("no JPEG coder")).Write([image], blob, "JPEG", settings);
        w.WriteU16BE(JpegOp);
        w.WriteU32BE((uint)blob.WrittenCount + 154);
        w.WriteU16BE(0);
        foreach (uint v in (ReadOnlySpan<uint>)[0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000, 0, 0, 0, 0x400000]) w.WriteU32BE(v);
        foreach (int v in (ReadOnlySpan<int>)[0, image.Height, image.Width, 0, 768, 0]) w.WriteU16BE(v);
        foreach (uint v in (ReadOnlySpan<uint>)[0, 0x566a70, 0x65670000, 0, 1, 0x16170, 0x706c0000, 0]) w.WriteU32BE(v);
        foreach (int v in (ReadOnlySpan<int>)[768, image.Width, image.Height, x, 0, y, 0]) w.WriteU16BE(v);
        w.WriteU32BE((uint)blob.WrittenCount);
        w.WriteU16BE(1);
        foreach (uint v in (ReadOnlySpan<uint>)[0xb466f74, 0x6f202d20, 0x4a504547, 0, 0, 0, 0, 0, 0x18ffff]) w.WriteU32BE(v);
        w.Write(blob.WrittenSpan);
        if (blob.WrittenCount % 2 != 0) w.WriteByte(0);
    }

    /// <param name="blank">The original follows JPEG data with an empty picture, for readers that cannot decode it.</param>
    private static void WriteRows(PooledBufferWriter w, Image image, byte[]? indices, bool blank, int rowBytes, int components)
    {
        const int Band = 256;
        int width = image.Width, n = image.Channels, used = indices is null && !blank ? width * components : rowBytes, slot = used + used / 64 + 8;
        byte[] packed = Zlib.Pool.Rent(Band * slot);
        int[] starts = ArrayPool<int>.Shared.Rent(Band);
        try
        {
            for (int top = 0; top < image.Height; top += Band)
            {
                int first = top, rows = Math.Min(Band, image.Height - top);
                RowParallel.ForRange(rows, 2L * used, (from, to) =>
                {
                    byte[] line = Zlib.Pool.Rent(used);
                    float[] samples = ArrayPool<float>.Shared.Rent(width);
                    line.AsSpan(0, used).Clear();
                    for (int y = from; y < to; y++)
                    {
                        ReadOnlySpan<byte> row = line.AsSpan(0, used);
                        if (indices is not null) row = indices.AsSpan((first + y) * width, width);
                        else if (!blank) for (int c = 0; c < components; c++)
                        {
                            int color = Math.Min(components == 4 ? c - 1 : c, image.ColorChannels - 1);
                            Planes.Extract(image.Row(first + y), samples.AsSpan(0, width), color < 0 ? image.AlphaIndex : color, n);
                            SampleConversion.ToBytes(samples.AsSpan(0, width), line.AsSpan(c * width, width));
                        }
                        starts[y] = Encode(row, packed.AsSpan(y * slot, slot));
                    }
                    Zlib.Pool.Return(line);
                    ArrayPool<float>.Shared.Return(samples);
                });
                for (int y = 0; y < rows; y++) w.Write(packed.AsSpan(y * slot, slot)[starts[y]..]);
            }
        }
        finally
        {
            Zlib.Pool.Return(packed);
            ArrayPool<int>.Shared.Return(starts);
        }
    }

    /// <summary>
    /// EncodeImage(): works from the end of the row to its start, which decides where long runs are split. The result
    /// fills the end of the target.
    /// </summary>
    /// <returns>Where it starts.</returns>
    private static int Encode(ReadOnlySpan<byte> s, Span<byte> t)
    {
        const int Most = 128;
        int o = t.Length;
        for (int end = s.Length; end > 0;)
        {
            int run = EndOfLastRun(s[..end]);
            while (end > run)
            {
                int count = Math.Min(end - run, Most);
                s.Slice(end -= count, count).CopyTo(t[(o -= count)..]);
                t[--o] = (byte)(count - 1);
            }
            if (run == 0) break;
            byte value = s[run - 1];
            end = s[..run].LastIndexOfAnyExcept(value) + 1;
            for (int rest = run - end; rest > 0; rest -= Most)
            {
                t[--o] = value;
                t[--o] = (byte)(257 - Math.Min(rest, Most));
            }
        }
        int length = t.Length - o;
        t[--o] = (byte)length;
        if (s.Length > 250) t[--o] = (byte)(length >> 8);
        return o;
    }

    /// <summary>The position after the last three equal bytes, or 0.</summary>
    private static int EndOfLastRun(ReadOnlySpan<byte> s)
    {
        for (; s.Length >= Vector512<byte>.Count + 2; s = s[..^Vector512<byte>.Count])
        {
            ReadOnlySpan<byte> block = s[^(Vector512<byte>.Count + 2)..];
            Vector512<byte> v = Vector512.Create(block);
            ulong found = (Vector512.Equals(v, Vector512.Create(block[1..])) & Vector512.Equals(v, Vector512.Create(block[2..]))).ExtractMostSignificantBits();
            if (found != 0) return s.Length - BitOperations.LeadingZeroCount(found);
        }
        for (int i = s.Length; i >= 3; i--) if (s[i - 1] == s[i - 2] && s[i - 2] == s[i - 3]) return i;
        return 0;
    }
}
