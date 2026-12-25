using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// Kodak Photo CD (coders/pcd.c). A file holds one picture in several sizes, from 192x128 to 3072x2048; those above
/// 768x512 are stored as Huffman-coded differences to the next smaller one. "[n]" or -size selects one.
/// </summary>
internal sealed class PcdCoder : IImageCoder
{
    private const int Sector = 0x800;

    public IReadOnlyList<string> Formats { get; } = ["PCD", "PCDS"];
    public bool CanWrite => true;
    /// <remarks>The signature is further into the file than what coders are shown; the original knows files by their extension as well.</remarks>
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s.Length < 3 * Sector) throw CoderSupport.Corrupt("improper image header");
        if (s.StartsWith("PCD_OPA"u8)) throw new MagickException("Photo CD overview files are not supported");
        if (!s[Sector..].StartsWith("PCD"u8)) throw CoderSupport.Corrupt("improper image header");
        int rotate = s[0xe02] & 3, scene = 3;
        Rect wanted = default;
        if (settings.Size is { } size) Geometry.ParseRect(size, ref wanted);
        if (wanted.Width > 0 && wanted.Height > 0)
            for (scene = 1; scene < 6 && (192 << (scene - 1) < wanted.Width || 128 << (scene - 1) < wanted.Height); scene++) { }
        if (settings.FirstScene is { } first) scene = Math.Min(first, 6);
        int stored = Math.Clamp(scene, 1, 3) - 1, full = Math.Max(scene, 1) - 1;
        int width = 192 << stored, height = 128 << stored, columns = 192 << full, rows = 128 << full;

        int length = columns * rows;
        byte[] planes = Zlib.Pool.Rent(3 * length);
        try
        {
            planes.AsSpan(0, 3 * length).Clear();
            Memory<byte> luma = planes.AsMemory(0, length), chroma1 = planes.AsMemory(length, length), chroma2 = planes.AsMemory(2 * length, length);
            ByteReader r = new(s);
            r.Skip((3 + (scene == 2 ? 20 : scene <= 1 ? 1 : 93)) * Sector);
            for (int y = 0; y < height; y++)
            {
                r.Take(width).CopyTo(luma.Span[(y * columns)..]);
                if ((y & 1) == 0) continue;
                r.Take(width / 2).CopyTo(chroma1.Span[(y / 2 * columns)..]);
                r.Take(width / 2).CopyTo(chroma2.Span[(y / 2 * columns)..]);
            }
            for (int level = 4; level <= scene; level++)
            {
                (width, height) = (2 * width, 2 * height);
                Upsample(luma, width / 2, height / 2, columns);
                if (level == 6) break;
                Upsample(chroma1, width / 4, height / 4, columns);
                Upsample(chroma2, width / 4, height / 4, columns);
                if (level == 4) r.Skip(4 * Sector);
                else r.Position = Math.Min((r.Position / Sector + 12) * Sector, r.Length);
                AddDetail(s, ref r, [luma, chroma1, chroma2], columns, height);
            }
            if (scene >= 6)
            {
                Upsample(chroma1, width / 4, height / 4, columns);
                Upsample(chroma2, width / 4, height / 4, columns);
            }
            Upsample(chroma1, columns / 2, rows / 2, columns);
            Upsample(chroma2, columns / 2, rows / 2, columns);

            Image image = new(columns, rows, Colorspace.sRGB, false, clear: false);
            RowParallel.ForRange(rows, image.Stride, (from, to) =>
            {
                float[] rented = ArrayPool<float>.Shared.Rent(columns);
                Span<float> samples = rented.AsSpan(0, columns);
                for (int y = from; y < to; y++)
                    for (int c = 0; c < 3; c++)
                    {
                        SampleConversion.FromBytes(planes.AsSpan(c * length + y * columns, columns), samples);
                        Planes.Insert(samples, image.MutableRow(y), c, 3);
                    }
                ArrayPool<float>.Shared.Return(rented);
            });
            if (rotate is 1 or 3) Shear.Rotate(image, rotate == 1 ? -90 : 90);
            image.Attributes.Depth = 8;
            image.Attributes.Gamma = 1.0 / 2.2f;
            ColorspaceTransform.Assign(image, format == "PCDS" ? Colorspace.sRGB : Colorspace.YCC);
            return [image];
        }
        finally { Zlib.Pool.Return(planes); }
    }

    /// <summary>Doubles the picture in the corner of the plane in place.</summary>
    private static void Upsample(Memory<byte> plane, int width, int height, int stride)
    {
        Span<byte> pixels = plane.Span;
        for (int y = height - 1; y >= 0; y--)
        {
            ReadOnlySpan<byte> p = pixels.Slice(y * stride, width);
            Span<byte> q = pixels.Slice(2 * y * stride, 2 * width);
            // From right to left, because the first row is its own source; there one average sees a value already replaced.
            q[2 * width - 2] = q[2 * width - 1] = p[width - 1];
            for (int x = width - 2; x >= 0; x--)
            {
                q[2 * x] = p[x];
                q[2 * x + 1] = (byte)((p[x] + p[x + 1] + 1) >> 1);
            }
        }
        RowParallel.ForRange(height - 1, 4L * width, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> p = plane.Span.Slice(2 * y * stride, 2 * width), r = plane.Span.Slice((2 * y + 2) * stride, 2 * width);
                Span<byte> q = plane.Span.Slice((2 * y + 1) * stride, 2 * width);
                int x = 0;
                for (; x < 2 * width - 2; x += 2)
                {
                    q[x] = (byte)((p[x] + r[x] + 1) >> 1);
                    q[x + 1] = (byte)((p[x] + p[x + 2] + r[x] + r[x + 2] + 2) >> 2);
                }
                for (; x < 2 * width; x++) q[x] = (byte)((p[x] + r[x] + 1) >> 1);
            }
        });
        pixels.Slice((2 * height - 2) * stride, 2 * width).CopyTo(pixels[((2 * height - 1) * stride)..]);
    }

    /// <summary>A window of 32 bits onto the sectors. It starts with zeros, before the data.</summary>
    private ref struct BitWindow(ReadOnlySpan<byte> data, int start)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly int _start = start;
        private int _position = start, _bits = 32;
        private ulong _buffer = 0;

        /// <summary>The next 32 bits.</summary>
        public uint Sum { get; private set; }

        /// <summary>Position after the sector that the original has read last.</summary>
        public readonly int SectorEnd
        {
            get
            {
                int read = _position - _bits / 8 - _start;
                return _start + (read + Sector - 1) / Sector * Sector;
            }
        }

        public void Drop(int count)
        {
            if (_bits < 32 + count)
            {
                while (_bits <= 56)
                {
                    if (_position >= _data.Length)
                    {
                        if (_bits < 32 + count) throw CoderSupport.Truncated();
                        break;
                    }
                    _buffer |= (ulong)_data[_position++] << (56 - _bits);
                    _bits += 8;
                }
            }
            _buffer <<= count;
            _bits -= count;
            Sum = (uint)(_buffer >> 32);
        }

        public readonly bool IsSync => (Sum & 0xffffff00) == 0xfffffe00;

        public void SkipToSync()
        {
            while ((Sum & 0x00fff000) != 0x00fff000) Drop(8);
            while (!IsSync) Drop(1);
        }
    }

    /// <summary>DecodeImage(): rows of differences, each after a sync mark with the plane and the row number.</summary>
    private static void AddDetail(ReadOnlySpan<byte> data, ref ByteReader r, Memory<byte>[] planes, int columns, int rows)
    {
        BitWindow w = new(data, r.Position);
        // For the largest sizes the original expects a table for each plane at both levels.
        ushort[]?[] tables = new ushort[]?[3];
        for (int i = 0; i < (columns > 1536 ? 3 : 1); i++) tables[i] = ReadTable(ref w);
        w.Drop(16);
        w.Drop(16);
        w.SkipToSync();
        int plane = 0, row = 0;
        long at = 0;
        while (true)
        {
            if (w.IsSync)
            {
                w.Drop(16);
                row = (int)(w.Sum >> 9 & 0x1fff);
                if (row == rows) break;
                w.Drop(8);
                plane = (int)(w.Sum >> 30);
                w.Drop(16);
                if (plane == 1) throw CoderSupport.Corrupt("corrupt image");
                at = plane == 0 ? (long)row * columns : (long)(row >> 1) * columns;
                if (plane > 0) plane--;
                continue;
            }
            if (row > rows || tables[plane] is not { } table)
            {
                w.SkipToSync();
                continue;
            }
            Span<byte> target = planes[plane].Span;
            // Length and difference of the next code; up to the end of the row marks are rare.
            while (!w.IsSync)
            {
                int code = table[w.Sum >> 16];
                if (at < target.Length) target[(int)at] = (byte)Math.Clamp(target[(int)at] + (sbyte)code, 0, 255);
                else if (at > 10L * target.Length) throw CoderSupport.Corrupt("corrupt image");
                at++;
                w.Drop(code >> 8);
            }
        }
        r.Position = Math.Min(w.SectorEnd, r.Length);
    }

    /// <summary>For every 16 bits: code length times 256 plus difference. The first code that fits counts, else the last one.</summary>
    private static ushort[] ReadTable(ref BitWindow w)
    {
        w.Drop(8);
        int count = (int)(w.Sum & 0xff) + 1;
        Span<(int Length, int Code, byte Key)> codes = stackalloc (int, int, byte)[count];
        foreach (ref (int Length, int Code, byte Key) c in codes)
        {
            w.Drop(8);
            int length = (int)(w.Sum & 0xff) + 1;
            if (length > 16) throw CoderSupport.Corrupt("corrupt image");
            w.Drop(16);
            int code = (int)(w.Sum & 0xffff);
            w.Drop(8);
            c = (length, code, (byte)w.Sum);
        }
        ushort[] table = new ushort[65536];
        table.AsSpan().Fill((ushort)(codes[^1].Length << 8 | codes[^1].Key));
        for (int i = count - 2; i >= 0; i--)
        {
            (int length, int code, byte key) = codes[i];
            int span = 1 << (16 - length);
            if ((code & span - 1) == 0) table.AsSpan(code, span).Fill((ushort)(length << 8 | key));
        }
        return table;
    }

    // ---- writing

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image source = images[0];
        using Image image = source.Clone();
        if (source.Width < source.Height) Shear.Rotate(image, 90);
        if (image.Colorspace is not (Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Transparent or Colorspace.Gray or Colorspace.LinearGray))
            ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Span<byte> header = output.GetSpan(4 * Sector)[..(4 * Sector)];
        header.Clear();
        header[..32].Fill(0xff);
        header.Slice(32, 4).Fill(0x0e);
        header.Slice(44, 4).Fill(1);
        header.Slice(48, 4).Fill(5);
        header.Slice(60, 4).Fill(0x0a);
        header.Slice(100, 4).Fill(1);
        "PCD_IPI"u8.CopyTo(header[Sector..]);
        header[Sector + 7] = 6;
        header[Sector + 1538] = (byte)(source.Width < source.Height ? 1 : 0);
        output.Advance(4 * Sector);

        // Scaled to fit 768x512, with a border where the proportions differ.
        Rect size = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta("768x512>", ref size);
        size.Width = size.Width % 2 != 0 ? Math.Max(size.Width - 1, 1) : size.Width;
        size.Height = size.Height % 2 != 0 ? Math.Max(size.Height - 1, 1) : size.Height;
        using Image tile = FormatSupport.Resize(image, size.Width, size.Height);
        if (size.Width != 768 || size.Height != 512)
            Decorator.Border(tile, (768 - size.Width + 1) >> 1, (512 - size.Height + 1) >> 1, ComposeOperators.Parse(settings.Compose));
        for (int width = 192, height = 128; width <= 768; width *= 2, height *= 2) WriteTile(tile, width, height, output);
    }

    private static void WriteTile(Image source, int width, int height, IBufferWriter<byte> output)
    {
        using Image tile = source.Width == width && source.Height == height ? source.Clone() : FormatSupport.Resize(source, width, height, source.Attributes.Filter);
        ColorspaceTransform.Convert(tile, Colorspace.YCC);
        using Image half = FormatSupport.Resize(tile, width / 2, height / 2);
        float[] rented = ArrayPool<float>.Shared.Rent(width);
        try
        {
            for (int y = 0; y < height; y++)
            {
                Put(tile, y, 0);
                if ((y & 1) == 0) continue;
                Put(half, y / 2, 1);
                Put(half, y / 2, 2);
            }
        }
        finally { ArrayPool<float>.Shared.Return(rented); }
        output.GetSpan(Sector)[..Sector].Clear();
        output.Advance(Sector);

        void Put(Image image, int y, int channel)
        {
            Span<float> samples = rented.AsSpan(0, image.Width);
            Planes.Extract(image.Row(y), samples, channel, image.Channels);
            SampleConversion.ToBytes(samples, output.GetSpan(image.Width)[..image.Width]);
            output.Advance(image.Width);
        }
    }
}
