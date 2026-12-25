using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Dr. Halo CUT (coders/cut.c): run-length encoded indices. The palette, a separate file, is not read. Read only.</summary>
internal sealed class CutCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["CUT"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int width = r.U16LE(), height = r.U16LE();
        if (width == 0 || height == 0 || r.U16LE() != 0) throw CoderSupport.Corrupt("improper image header");
        // The depth follows from the length of the first row.
        long encoded = r.U16LE(), stored = 0;
        for (int code = r.Byte(); (code & 127) != 0; code = r.Byte())
        {
            int n = code < 128 ? code : 1;
            r.Skip(n);
            encoded -= n + 1;
            stored += code & 127;
        }
        int bits = stored == width ? 8 : 2 * stored == width ? 4 : 8 * stored == width ? 1 : 0, rowBytes = (int)stored;
        if (encoded != 1 || bits == 0) throw CoderSupport.Corrupt("improper image header");

        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, false, data.Length, 1024);
        image.Attributes.Depth = 8;
        PixelColor[] map = FormatSupport.GrayRamp(256);
        PaletteReader palette = FormatSupport.SetColormap(image, map);
        byte[] row = new byte[rowBytes];
        r.Position = 6;
        for (int y = 0; y < height; y++)
        {
            if (!ReadRow(ref r, row))
            {
                image.Dispose();
                throw CoderSupport.Truncated();
            }
            palette.Expand(row, bits, image, y);
        }
        // Values of 0 and 1 only are meant to be black and white.
        float highest = 0;
        for (int y = 0; y < height; y++) highest = Math.Max(highest, System.Numerics.Tensors.TensorPrimitives.Max(image.Row(y)));
        if (highest < 2 * 257f)
        {
            map[1] = new(Quantum.Range, Quantum.Range, Quantum.Range);
            foreach (ref float v in image.MutablePixels) if (v == 257f) v = Quantum.Range;
        }
        return [image];
    }

    /// <summary>Bytes that a row does not store keep the value of the previous row. Returns false when the data ended.</summary>
    private static bool ReadRow(ref ByteReader r, Span<byte> row)
    {
        r.Position = Math.Min(r.Position + 2, r.Length);
        for (int code = Math.Max(r.TryByte(), 0); (code & 127) != 0; code = Math.Max(r.TryByte(), 0))
        {
            int n = Math.Min(code & 127, row.Length);
            if (n == 0) break;
            if (code > 128)
            {
                int value = r.TryByte();
                if (value < 0) return false;
                row[..n].Fill((byte)value);
            }
            else
            {
                if (r.Remaining < n) return false;
                r.Take(n).CopyTo(row);
            }
            row = row[n..];
        }
        return true;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
