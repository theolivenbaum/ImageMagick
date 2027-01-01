using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>Utah run-length encoded image (coders/rle.c): 1, 3 or 4 planes, drawn by opcodes from the bottom up. Read only.</summary>
internal sealed class RleCoder : IImageCoder
{
    private const int ClearFirst = 1, NoBackground = 2, Alpha = 4, Comment = 8;

    public IReadOnlyList<string> Formats { get; } = ["RLE"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => header is [0x52, 0xcc, ..];

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        ByteReader r = new(data.Span);
        if (!Matches(data.Span)) throw CoderSupport.Corrupt("improper image header");
        Span<byte> background = stackalloc byte[5];
        do
        {
            r.Skip(2);
            Rect page = new(r.U16LE(), r.U16LE(), 0, 0);
            int width = r.U16LE(), height = r.U16LE(), flags = r.Byte(), planes = r.Byte(), bits = r.Byte(), maps = r.Byte(), mapLength = r.Byte();
            bool alpha = (flags & Alpha) != 0;
            if (mapLength >= 22 || bits != 8 || planes is not (1 or 3 or 4) || alpha && planes < 3 || width is 0 or >= 32768 || height is 0 or >= 32768)
                throw CoderSupport.Corrupt("improper image header");
            mapLength = 1 << mapLength;
            background.Clear();
            if ((flags & NoBackground) != 0) r.Skip(1);
            else r.Take(planes).CopyTo(background);
            if ((planes & 1) == 0) r.Skip(1);
            if (alpha) background[planes++] = 0;
            long total = (long)width * height * planes;
            if (total / data.Length > 254 || (long)maps * mapLength > data.Length) throw CoderSupport.Truncated();
            byte[] map = new byte[maps * mapLength];
            for (int i = 0; i < map.Length; i++) map[i] = Quantum.ToByte(r.U16LE());
            string? comment = null;
            if ((flags & Comment) != 0 && (int)r.U16LE() is > 0 and int length)
            {
                comment = CoderSupport.Text(r.Take(length - 1));
                if ((length & 1) == 0) r.Skip(1);
            }
            byte[] pixels = Zlib.Pool.Rent(CoderSupport.Size(total));
            try
            {
                Span<byte> p = pixels.AsSpan(0, (int)total);
                if ((flags & (ClearFirst | NoBackground)) == ClearFirst) PixelRuns.Fill(p, background[..planes]);
                else p.Clear();
                Draw(ref r, p, width, height, planes);
                Map(p, map, maps, mapLength, planes);
                Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, alpha, data.Length, 255));
                image.Attributes.Page = page;
                if (comment is not null) image.Attributes.Properties["comment"] = comment;
                Store(image, pixels, planes, maps == 0 ? 256 : mapLength, settings);
            }
            finally { Zlib.Pool.Return(pixels); }
            if (r.Remaining < 3) break;
            r.Skip(1);
        } while (r.Remaining >= 2 && Matches(data.Span[r.Position..]));
        return frames.Take();
    }

    private static void Draw(ref ByteReader r, Span<byte> pixels, int width, int height, int planes)
    {
        long x = 0, y = 0;
        int plane = 0;
        for (int opcode = r.Byte(); (opcode & 0x3f) != 7; opcode = r.Byte())
        {
            int kind = opcode & 0x3f;
            if (kind is not (1 or 2 or 3 or 5 or 6)) continue;
            int operand = r.Byte();
            if (kind == 2)
            {
                plane = operand == 255 ? planes - 1 : operand;
                x = 0;
                continue;
            }
            if ((opcode & 0x40) != 0) operand = (short)r.U16LE();
            if ((opcode & 0x40) != 0 && operand == -1) throw CoderSupport.Truncated();
            if (kind == 1) (x, y) = (0, y + operand);
            else if (kind == 3) x += operand;
            else
            {
                operand++;
                byte value = 0;
                if (kind == 6)
                {
                    value = r.Byte();
                    r.Skip(1);
                }
                long offset = ((height - y - 1) * width + x) * planes + plane;
                int count = Math.Max(operand, 0), visible = y < height ? (int)Math.Clamp(width - x, 0, count) : 0;
                // Runs may go on into the padding of the buffer of the original. It also counts the planes after the last sample, and
                // so rejects all files with four planes that fill the first row: these are read.
                long limit = (long)width * height * Math.Max(planes + (planes & 1), 4), slack = limit == pixels.Length ? Math.Min(plane, planes - 1) : 0;
                if (offset < 0 || offset + (long)operand * planes > limit + slack) throw CoderSupport.Corrupt("unable to read image data");
                ReadOnlySpan<byte> source = kind == 5 ? r.Take(count) : default;
                Span<byte> t = pixels[(int)Math.Min(offset, pixels.Length)..];
                for (int i = 0, o = 0; i < visible && o < t.Length; i++, o += planes) t[o] = kind == 5 ? source[i] : value;
                if (kind == 5 && (operand & 1) != 0) r.Skip(1);
                x += operand;
            }
        }
    }

    private static void Map(Span<byte> pixels, byte[] map, int maps, int mapLength, int planes)
    {
        if (maps == 0) return;
        int mask = mapLength - 1;
        // The original maps only the first width * height samples when there is one colormap.
        if (maps == 1) foreach (ref byte p in pixels[..(pixels.Length / planes)]) p = map[p & mask];
        else if (planes >= 3 && maps >= 3)
        {
            for (; pixels.Length > 0; pixels = pixels[planes..])
                for (int c = 0; c < Math.Min(planes, maps); c++) pixels[c] = map[c * mapLength + (pixels[c] & mask)];
        }
        else throw CoderSupport.Corrupt("unable to read image data");
    }

    /// <summary>Pixels are taken one after the other: like the original, without skipping planes that the image has no channel for.</summary>
    private static void Store(Image image, byte[] pixels, int planes, int colors, MagickSettings settings)
    {
        PaletteReader? palette = null;
        int samples = image.Stride;
        if (planes == 1)
        {
            PixelColor[] map = new PixelColor[Math.Min(colors, 65536)];
            for (int i = 0; i < map.Length; i++) map[i] = PixelColor.FromBytes((byte)i, (byte)i, (byte)i);
            palette = FormatSupport.SetColormap(image, map);
            samples = image.Width;
        }
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = pixels.AsSpan(y * samples, samples);
                if (palette is null) SampleConversion.FromBytes(s, image.MutableRow(y));
                else palette.Expand(s, image.MutableRow(y), false);
            }
        });
        palette?.Report(settings, isWarning: true);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
