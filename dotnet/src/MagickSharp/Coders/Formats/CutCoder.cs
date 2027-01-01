using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Dr. Halo CUT (coders/cut.c): run-length encoded indices. The palette is a separate file beside it. Read only.</summary>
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
        PixelColor[]? colors = settings.Session.FileName is { } file ? ReadPalette(file) : null;
        PixelColor[] map = colors ?? FormatSupport.GrayRamp(256);
        PaletteReader palette = FormatSupport.SetColormap(image, map);
        byte[] row = new byte[rowBytes];
        r.Position = 6;
        bool wrong = false;
        for (int y = 0; y < height; y++)
        {
            if (!ReadRow(ref r, row))
            {
                image.Dispose();
                throw Session.EndOfFile(settings.Session.FileName, colors is null ? "No such file or directory" : "Invalid argument");
            }
            // Without a colour the original takes the first one.
            if (map.Length < 256 && !wrong && Highest(row, bits) >= map.Length && bits > 1)
            {
                wrong = true;
                settings.Session.Error("invalid colormap index `" + settings.Session.FileName + "'");
            }
            palette.Expand(row, bits, image, y);
        }
        if (colors is not null) return [image];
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

    private static int Highest(ReadOnlySpan<byte> row, int bits)
    {
        int highest = 0;
        foreach (byte b in row) highest = Math.Max(highest, bits == 8 ? b : Math.Max(b >> 4, b & 15));
        return highest;
    }

    /// <summary>The colours from NAME.PAL, NAME.pal or NAME, whichever exists; null when that file is not a palette.</summary>
    private static PixelColor[]? ReadPalette(string file)
    {
        int end = file.LastIndexOfAny(['.', '/', '\\', ':']);
        string name = end > 0 && file[end] == '.' ? file[..end] : file;
        if (name.Length == 0) return null;
        byte[] data = new byte[MaxPalette];
        int length = -1;
        foreach (string path in (string[])[name + ".PAL", name + ".pal", name])
        {
            try
            {
                using FileStream stream = File.OpenRead(path);
                length = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (length < 2 || data[0] != 'A' || data[1] != 'H') return null;
        ReadOnlySpan<byte> d = data.AsSpan(0, length);
        if (length < HeaderSize) throw new MagickException("unexpected end-of-file `'");
        int last = U16(d, 12);
        if (last < 1) return null;
        Span<int> highest = [U16(d, 14), U16(d, 16), U16(d, 18)];
        PixelColor[] map = new PixelColor[last + 1];
        Span<float> c = stackalloc float[3];
        for (int i = 0, at = HeaderSize; i <= last; i++)
        {
            // Entries do not cross blocks of 512 bytes.
            if (at % 512 > 512 - 6) at = (at / 512 + 1) * 512;
            if (at + 6 > length) throw new MagickException("unexpected end-of-file `'");
            for (int k = 0; k < 3; k++, at += 2)
            {
                c[k] = U16(d, at);
                int max = highest[k];
                if (max is not (0 or 65535)) c[k] = Quantum.FromDouble((c[k] * (double)Quantum.Range + (max >> 1)) / max);
            }
            map[i] = new(c[0], c[1], c[2]);
        }
        return map;

        static int U16(ReadOnlySpan<byte> s, int at) => s[at] | s[at + 1] << 8;
    }

    private const int HeaderSize = 40;
    /// <summary>65536 entries of six bytes, 85 to a block.</summary>
    private const int MaxPalette = 800 * 512;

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
