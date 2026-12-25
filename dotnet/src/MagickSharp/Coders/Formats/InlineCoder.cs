using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace MagickSharp.Coders.Formats;

/// <summary>Images as data: URLs (coders/inline.c, ReadInlineImage()): "data:image/png;base64,..." or "inline:file".</summary>
internal sealed class InlineCoder : IPseudoCoder
{
    public IReadOnlyList<string> Formats { get; } = ["INLINE", "DATA"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        if (format == "DATA") return Read(Encoding.Latin1.GetBytes("data:" + specification), format, settings);
        if (specification.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return Read(Encoding.Latin1.GetBytes(specification), format, settings);
        if (specification is "" or "-" || specification[0] == '|') throw new MagickException($"not authorized '{specification}'");
        return Read(ImageFile.ReadBytes(specification), format, settings);
    }

    /// <summary>An image given as "data:image/TYPE;base64,...".</summary>
    public static List<Image> Decode(string url, MagickSettings settings) => Decode(Encoding.Latin1.GetBytes(url), settings);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => Decode(data.Span, settings);

    private static List<Image> Decode(ReadOnlySpan<byte> s, MagickSettings settings)
    {
        int comma = s.IndexOf((byte)',');
        if (comma < 0) throw CoderSupport.Corrupt("no data in inline image");
        ReadOnlySpan<byte> type = s[..comma], text = s[(comma + 1)..];
        if (text.IndexOf((byte)0) is >= 0 and int zero) text = text[..zero];
        if (text.IndexOf((byte)'=') is >= 0 and int end) text = text[..end];
        byte[] decoded = Decode(text);
        if (decoded.Length == 0) throw CoderSupport.Corrupt("no data in inline image");

        if (type.IndexOf((byte)';') is >= 0 and int semicolon) type = type[..semicolon];
        int slash = type.IndexOf((byte)'/');
        if (!type.StartsWith("data:"u8) || slash < 0 || slash + 1 >= type.Length) throw new MagickException("image type not supported");
        string name = CoderSupport.Latin1(type[(slash + 1)..]);
        if (name.IndexOf('+') is >= 0 and int plus) name = name[..plus];
        if (name.StartsWith("x-", StringComparison.OrdinalIgnoreCase)) name = name[2..];
        // Only real files: no images made from specifications.
        if (ImageFile.Find(name) is null or IPseudoCoder or MvgCoder) throw new MagickException($"image type not supported '{name}'");
        // As for any file, the data say what they are; the name only helps with formats that have no signature.
        return ImageFile.Read(decoded, ImageFile.Sniff(decoded) is null ? name : null, settings);
    }

    /// <summary>Base64Decode(): blanks are skipped, a character that is not base64 is an error, missing padding is not.</summary>
    private static byte[] Decode(ReadOnlySpan<byte> text)
    {
        byte[] clean = ArrayPool<byte>.Shared.Rent(text.Length + 3), result = new byte[text.Length / 4 * 3 + 3];
        try
        {
            int n = 0;
            foreach (byte b in text)
            {
                if (b is (byte)' ' or >= 9 and <= 13) continue;
                clean[n++] = b;
            }
            // One left-over character holds no whole byte.
            if ((n & 3) == 1)
            {
                if (!char.IsAsciiLetterOrDigit((char)clean[n - 1]) && clean[n - 1] is not ((byte)'+' or (byte)'/')) return [];
                n--;
            }
            // The original does not mind stray bits after the last byte.
            if ((n & 3) != 0)
            {
                Span<byte> last = clean.AsSpan(n - 1, 1);
                int v = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"u8.IndexOf(last[0]);
                if (v < 0) return [];
                last[0] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"u8[v & ((n & 3) == 2 ? 0x30 : 0x3c)];
                while ((n & 3) != 0) clean[n++] = (byte)'=';
            }
            return Base64.DecodeFromUtf8(clean.AsSpan(0, n), result, out _, out int written) == OperationStatus.Done ? result[..written] : [];
        }
        finally { ArrayPool<byte>.Shared.Return(clean); }
    }

    /// <summary>The image is stored in the format it came in.</summary>
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        string name = images[0].Attributes.FormatName;
        if (FormatInfo.Find(name)?.MimeType is not { } mime) throw new MagickException($"image type not supported '{name}'");
        using PooledBufferWriter encoded = new();
        ImageFile.Write([images[0]], encoded, name, settings);
        output.Write($"data:{mime};base64,");
        Span<byte> t = output.GetSpan(Base64.GetMaxEncodedToUtf8Length(encoded.WrittenSpan.Length));
        Base64.EncodeToUtf8(encoded.WrittenSpan, t, out _, out int written);
        output.Advance(written);
    }
}
