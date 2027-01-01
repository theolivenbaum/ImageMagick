using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>PlayStation TIM (coders/tim.c): 4 or 8-bit indices, 5-5-5 or 24-bit colour. Read only.</summary>
internal sealed class TimCoder : IImageCoder
{
    private const uint Magic = 0x10;

    public IReadOnlyList<string> Formats { get; } = ["TIM"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        ByteReader r = new(data.Span);
        if (r.U32LE() != Magic) throw CoderSupport.Corrupt("improper image header");
        do
        {
            uint flags = r.U32LE();
            int bits = (flags & 7) switch { 1 => 8, 2 => 16, 3 => 24, _ => 4 };
            PixelColor[]? map = null;
            if ((flags & 8) != 0)
            {
                r.Skip(12);
                map = new PixelColor[(flags & 7) == 1 ? 256 : 16];
                for (int i = 0; i < map.Length; i++) map[i] = Color(r.U16LE());
            }
            r.Skip(8);
            int row = 2 * r.U16LE(), height = r.U16LE(), width = row * 8 / bits;
            if ((long)row * height > r.Remaining) throw CoderSupport.Truncated();
            Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 2, clear: true));
            image.Attributes.Depth = 8;
            PaletteReader? palette = map is null ? null : FormatSupport.SetColormap(image, map);
            ReadOnlyMemory<byte> source = data.Slice(r.Position, row * height);
            r.Skip(source.Length);
            // Indices without a colormap are lost: black. A colormap wins over direct colours: all pixels have index 0.
            if (palette is not null || bits > 8) RowParallel.ForRange(height, image.Stride, (from, to) =>
            {
                byte[] scratch = Zlib.Pool.Rent(Math.Max(width, row));
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> s = source.Span.Slice(y * row, row);
                    Span<float> t = image.MutableRow(y);
                    Span<byte> indices = scratch.AsSpan(0, width);
                    if (palette is not null)
                    {
                        if (bits == 4) for (int x = 0; x < indices.Length; x++) indices[x] = (byte)(s[x >> 1] >> (4 * (x & 1)) & 15);
                        else if (bits == 8) s.CopyTo(indices);
                        else indices.Clear();
                        palette.Expand(indices, t, false);
                    }
                    else if (bits == 24) SampleConversion.FromBytes(s[..(3 * width)], t);
                    else for (; t.Length >= 3; t = t[3..], s = s[2..])
                    {
                        int w = s[0] | s[1] << 8;
                        (t[0], t[1], t[2]) = (Level(w), Level(w >> 5), Level(w >> 10));
                    }
                }
                Zlib.Pool.Return(scratch);
            });
            palette?.Report(settings, isWarning: true);
        } while (r.Remaining >= 4 && r.U32LE() == Magic);
        return frames.Take();
    }

    private static float Level(int v) => Quantum.FromByte((byte)((v & 31) << 3 | (v & 31) >> 2));
    private static PixelColor Color(int w) => new(Level(w), Level(w >> 5), Level(w >> 10));

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
