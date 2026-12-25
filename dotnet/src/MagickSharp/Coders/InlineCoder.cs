using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace MagickSharp.Coders;

/// <summary>Images in the text of a "data:" URL (coders/inline.c), given directly or in a file.</summary>
internal sealed class InlineCoder : IPseudoCoder
{
    public IReadOnlyList<string> Formats { get; } = ["INLINE", "DATA"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => Decode(Encoding.Latin1.GetString(data.Span), settings);

    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        if (format.Equals("DATA", StringComparison.OrdinalIgnoreCase)) return Decode("data:" + specification, settings);
        if (specification.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return Decode(specification, settings);
        try
        {
            return Decode(File.ReadAllText(specification, Encoding.Latin1), settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MagickException($"unable to open image '{specification}': {e.Message}");
        }
    }

    /// <summary>ReadInlineImage(): "data:image/TYPE;base64,...".</summary>
    public static List<Image> Decode(string url, MagickSettings settings)
    {
        int comma = url.IndexOf(',');
        if (comma < 0) throw new MagickException("corrupt inline image");
        ReadOnlySpan<char> type = url.AsSpan(0, comma);
        int end = type.IndexOf(';'), slash = type.IndexOf('/');
        if (end >= 0) type = type[..end];
        if (!type.StartsWith("data:") || slash < 0 || slash + 1 >= type.Length) throw new MagickException("inline image without a type");
        string format = type[(slash + 1)..].ToString();
        int plus = format.IndexOf('+');
        if (plus >= 0) format = format[..plus];
        if (format.StartsWith("x-", StringComparison.OrdinalIgnoreCase)) format = format[2..];
        // Only real files: no images made from specifications.
        if (ImageFile.Find(format) is null or IPseudoCoder or MvgCoder) throw new MagickException($"inline image type `{format}' is not supported");

        ReadOnlySpan<char> text = url.AsSpan(comma + 1).TrimEnd('\0');
        byte[] data = new byte[Base64.GetMaxDecodedFromUtf8Length(text.Length)];
        if (!Convert.TryFromBase64Chars(text, data, out int length) || length == 0) throw new MagickException("corrupt inline image");
        return ImageFile.Read(data.AsMemory(0, length), format, settings);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        string inner = images[0].Attributes.FormatName;
        string? type = inner switch
        {
            "PNG" or "PNG8" or "PNG24" or "PNG32" or "PNG48" or "PNG64" or "PNG00" => "image/png", "GIF" or "GIF87" => "image/gif", "JPEG" or "JPG" or "PJPEG" => "image/jpeg",
            "WEBP" => "image/webp", "TIFF" or "TIF" or "TIFF64" or "PTIF" => "image/tiff", "BMP" or "BMP2" or "BMP3" => "image/bmp", "SVG" or "MSVG" => "image/svg+xml",
            "ICO" => "image/x-icon", "PBM" => "image/x-portable-bitmap", "PGM" => "image/x-portable-greymap", "PPM" => "image/x-portable-pixmap", "PNM" => "image/x-portable-anymap",
            _ => null,
        };
        if (type is null) throw new MagickException($"image type `{inner}' is not supported inline");
        ArrayBufferWriter<byte> data = new();
        ImageFile.Write(images, data, inner, settings);
        output.Write(Encoding.ASCII.GetBytes($"data:{type};base64,"));
        output.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(data.WrittenSpan)));
    }
}
