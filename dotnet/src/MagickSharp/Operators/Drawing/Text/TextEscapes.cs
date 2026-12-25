using System.Globalization;
using System.Text;

namespace MagickSharp.Operators.Drawing;

/// <summary>The part of InterpretImageProperties() that annotations need: backslash escapes, entities and simple % letters.</summary>
internal static class TextEscapes
{
    public static string Interpret(Image image, string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart(" \t\n\v\f\r");
        if (trimmed.IsEmpty) return "";
        if (trimmed[0] == '@' && File.Exists(trimmed[1..].ToString())) return File.ReadAllText(trimmed[1..].ToString());
        if (trimmed.IndexOfAny('\\', '&', '%') < 0) return trimmed.ToString();
        StringBuilder r = new(trimmed.Length);
        for (int p = 0; p < trimmed.Length; p++)
        {
            ReadOnlySpan<char> rest = trimmed[p..];
            char next = rest.Length > 1 ? rest[1] : '\0';
            switch (rest[0])
            {
                case '\\':
                    if (next == '\0') break;
                    p++;
                    if (next == 'r') r.Append('\r');
                    else if (next == 'n') r.Append('\n');
                    else if (next == '\r' && rest.Length > 2 && rest[2] == '\n') p++;
                    else if (next is not ('\n' or '\r')) r.Append(next);
                    break;
                case '&' when rest.StartsWith("&lt;", StringComparison.OrdinalIgnoreCase):
                    r.Append('<');
                    p += 3;
                    break;
                case '&' when rest.StartsWith("&gt;", StringComparison.OrdinalIgnoreCase):
                    r.Append('>');
                    p += 3;
                    break;
                case '&' when rest.StartsWith("&amp;", StringComparison.OrdinalIgnoreCase):
                    r.Append('&');
                    p += 4;
                    break;
                case '%' when next is '\0' or '\'' or '"' or '%':
                    r.Append('%');
                    if (next == '%') p++;
                    break;
                case '%' when next != '[' && p > 0 && char.IsAsciiDigit(trimmed[p - 1]):
                    r.Append('%');
                    break;
                case '%' when next is 'w' or 'h':
                    r.Append((next == 'w' ? image.Width : image.Height).ToString(CultureInfo.InvariantCulture));
                    p++;
                    break;
                case '%' when next is 'f' or 't' or 'e' or 'i' or 'd' or 'm':
                    string file = image.Attributes.FileName;
                    r.Append(next switch
                    {
                        'f' => Path.GetFileName(file),
                        't' => Path.GetFileNameWithoutExtension(file),
                        'e' => Path.GetExtension(file).TrimStart('.'),
                        'd' => Path.GetDirectoryName(file),
                        'm' => image.Attributes.Format,
                        _ => file,
                    });
                    p++;
                    break;
                case '%':
                    throw new NotSupportedException($"percent escape `%{next}' is not supported in annotations yet");
                default:
                    r.Append(rest[0]);
                    break;
            }
        }
        return r.ToString();
    }
}
