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

    /// <remarks>
    /// The command line takes "data:" as the format, as it does with every prefix. So "data:image/png;base64,..." is a file of
    /// the name "image/png;base64,...", and the URL has to be written "inline:data:image/png;base64,...".
    /// </remarks>
    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        if (specification.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return Decode(Encoding.Latin1.GetBytes("data:" + specification[5..]), specification, settings);
        if (specification is "" or "-" || specification[0] == '|' || specification.StartsWith("fd:", StringComparison.OrdinalIgnoreCase) || !File.Exists(specification))
            throw new MagickException($"attempt to perform an operation not authorized by the security policy `{specification}'");
        return Decode(ImageFile.ReadBytes(specification), specification, settings);
    }

    /// <summary>An image given as "data:image/TYPE;base64,...".</summary>
    public static List<Image> Decode(string url, MagickSettings settings) => Decode(Encoding.Latin1.GetBytes(url), url, settings);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => Decode(data.Span, settings.Session.FileName ?? "", settings);

    private static List<Image> Decode(ReadOnlySpan<byte> s, string file, MagickSettings settings)
    {
        if (s.IndexOf((byte)0) is >= 0 and int zero) s = s[..zero];
        int comma = s.IndexOf((byte)',');
        byte[] decoded = comma < 0 ? [] : Decode(s[(comma + 1)..]);
        if (decoded.Length == 0) throw new MagickException($"corrupt image `{file}'");
        ReadOnlySpan<byte> type = s[..comma];
        if (type.IndexOf((byte)';') is >= 0 and int semicolon) type = type[..semicolon];
        int slash = type.IndexOf((byte)'/');
        string name = type.StartsWith("data:"u8) && slash > 0 ? CoderSupport.Latin1(type[(slash + 1)..]) : "";
        if (name.IndexOf('+') is >= 0 and int plus) name = name[..plus];
        if (name.StartsWith("x-", StringComparison.OrdinalIgnoreCase)) name = name[2..];
        // Only real files: no images made from specifications.
        if (name.Length == 0 || ImageFile.Find(name) is null or IPseudoCoder or MvgCoder or MslCoder) throw new MagickException($"image type not supported `{file}'");
        // The data have no name of their own, and must be of the type that the URL says.
        string? outer = settings.Session.FileName;
        settings.Session.FileName = "";
        try { return ImageFile.Read(decoded, name, settings); }
        finally { settings.Session.FileName = outer; }
    }

    /// <summary>Base64Decode(): blanks are skipped; nothing is returned when padding is missing or anything else is wrong.</summary>
    private static byte[] Decode(ReadOnlySpan<byte> text)
    {
        byte[] clean = ArrayPool<byte>.Shared.Rent(text.Length);
        try
        {
            int n = 0;
            foreach (byte b in text) if (b is not ((byte)' ' or >= 9 and <= 13)) clean[n++] = b;
            if ((n & 3) != 0) return [];
            byte[] result = new byte[n / 4 * 3];
            return Base64.DecodeFromUtf8(clean.AsSpan(0, n), result, out _, out int written) == OperationStatus.Done ? written == result.Length ? result : result[..written] : [];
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
