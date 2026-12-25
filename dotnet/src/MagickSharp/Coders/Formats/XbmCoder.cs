using System.Buffers;
using System.Text.RegularExpressions;

namespace MagickSharp.Coders.Formats;

/// <summary>X11 bitmap, C source with one bit per pixel (coders/xbm.c).</summary>
internal sealed partial class XbmCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["XBM"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("#define"u8);

    [GeneratedRegex(@"^#define\s+(\S+)\s+(\d{1,9})")]
    private static partial Regex Definition { get; }

    [GeneratedRegex(@"^static\s+(short|(?:const\s+)?(?:unsigned\s+)?char)\s+(?:\S*_)?bits\[\]", RegexOptions.IgnoreCase)]
    private static partial Regex Bits { get; }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int width = Find(ref r, "_width"), height = Find(ref r, "_height");
        if (width <= 0 || height <= 0) throw CoderSupport.Corrupt("improper image header");
        bool shorts;
        while (true)
        {
            int start = r.Position;
            if (Line(ref r) is not { } line) throw CoderSupport.Corrupt("improper image header");
            Match m = Bits.Match(line);
            if (!m.Success) continue;
            shorts = m.Groups[1].Value == "short";
            if (line.LastIndexOf('{') is >= 0 and int brace) r.Position = start + brace + 1;
            break;
        }
        int row = (width + 7) / 8, pad = shorts && width % 16 is > 0 and < 9 ? 1 : 0;
        long length = (long)(row + pad) * height;
        if (length > data.Length) throw CoderSupport.Truncated();
        byte[] pixels = new byte[row * height];
        for (int y = 0, o = 0; y < height; y++)
        {
            for (int x = 0; x < row; x++)
            {
                int v = Integer(ref r);
                pixels[o++] = (byte)v;
                if (shorts && ++x < row) pixels[o++] = (byte)(v >> 8);
            }
        }
        Image image = FormatSupport.ReadBilevel(pixels, width, height, row, setBit: 0, lsbFirst: true, whiteFirst: true);
        image.Attributes.Depth = 8;
        return [image];
    }

    /// <summary>ReadBlobString(): the next line, or null at the end.</summary>
    private static string? Line(ref ByteReader r)
    {
        if (r.AtEnd) return null;
        int start = r.Position, c;
        do c = r.TryByte(); while (c >= 0 && c != '\n' && r.Position - start < 4094);
        int end = r.Position;
        r.Position = start;
        return CoderSupport.Latin1(r.Take(end - start)).TrimEnd('\r', '\n');
    }

    private static int Find(ref ByteReader r, string suffix)
    {
        while (Line(ref r) is { } line)
            if (Definition.Match(line) is { Success: true } m && m.Groups[1].Value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return int.Parse(m.Groups[2].Value);
        return 0;
    }

    /// <summary>XBMInteger(): the prefix 0x reads as zeros.</summary>
    private static int Integer(ref ByteReader r)
    {
        int c;
        do c = r.TryByte(); while (c is ' ' or '\t' or '\n' or '\r');
        if (Digit(c) < 0) throw CoderSupport.Corrupt("improper image header");
        int v = 0;
        do
        {
            if (v <= int.MaxValue / 16) v = v * 16 + Digit(c);
            c = r.TryByte();
            if (c < 0) throw CoderSupport.Truncated();
        } while (Digit(c) >= 0);
        return v;

        static int Digit(int c) => c is 'x' or 'X' ? 0 : c >= 0 && char.IsAsciiHexDigit((char)c) ? Convert.ToInt32(((char)c).ToString(), 16) : -1;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        string name = FormatSupport.BaseIdentifier(images[0]);
        output.Write($"#define {name}_width {image.Width}\n#define {name}_height {image.Height}\nstatic char {name}_bits[] = {{\n  ");
        int row = (image.Width + 7) / 8, count = 0;
        using PooledBufferWriter bits = new();
        FormatSupport.WriteBilevel(image, bits, row, dark: true, lsbFirst: true);
        ReadOnlySpan<byte> hex = "0123456789ABCDEF"u8;
        foreach (byte b in bits.WrittenSpan)
        {
            Span<byte> t = output.GetSpan(9);
            "0x00, \n  "u8.CopyTo(t);
            (t[2], t[3]) = (hex[b >> 4], hex[b & 15]);
            bool full = ++count == 12;
            if (full) count = 0;
            output.Advance(full ? 9 : 6);
        }
        output.Write("};\n");
    }
}
