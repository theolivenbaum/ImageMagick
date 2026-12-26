using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>Writes typed arguments in the notation of the options, so that reading them gives the same values.</summary>
internal static class OptionText
{
    public static string Number(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), value, "a finite number is needed");
        // Adding 0 turns -0 into 0.
        return (value + 0.0).ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>A number that starts with its sign, as offsets do.</summary>
    public static string Signed(double value) => value < 0 ? Number(value) : "+" + Number(value);

    public static string Numbers(ReadOnlySpan<double> values)
    {
        StringBuilder text = new();
        foreach (double v in values) text.Append(text.Length > 0 ? "," : "").Append(Number(v));
        return text.ToString();
    }

    public static string Offset(int x, int y) => Signed(x) + Signed(y);

    public static string Color(PixelColor c)
    {
        bool alpha = c.HasAlpha || c.Alpha != Quantum.Range;
        switch (c.Colorspace)
        {
            case Colorspace.sRGB: return "#" + Hex(c.Red) + Hex(c.Green) + Hex(c.Blue) + (alpha ? Hex(c.Alpha) : "");
            case Colorspace.Gray or Colorspace.LinearGray:
                return $"{c.Colorspace.ToString().ToLowerInvariant()}{(alpha ? "a" : "")}({Byte(c.Red)}{(alpha ? "," + Unit(c.Alpha) : "")})";
            case Colorspace.CMYK:
                return $"cmyk{(alpha ? "a" : "")}({Byte(c.Red)},{Byte(c.Green)},{Byte(c.Blue)},{Byte(c.Black)}{(alpha ? "," + Unit(c.Alpha) : "")})";
            case Colorspace.RGB:
                return $"color(rgb{(alpha ? "a" : "")} {Unit(c.Red)},{Unit(c.Green)},{Unit(c.Blue)}{(alpha ? "," + Unit(c.Alpha) : "")})";
            default: throw new ArgumentException($"a color in the colorspace {c.Colorspace} cannot be used here");
        }

        static string Byte(double v) => Number(v / 257.0);
        static string Unit(double v) => Number(v / Quantum.Range);

        static string Hex(double v)
        {
            if (!(v is >= 0 and <= Quantum.Range)) throw new ArgumentOutOfRangeException(nameof(c), v, $"color samples go from 0 to {Quantum.Range}");
            if (v == Math.Floor(v)) return Repeat((ushort)v);
            return ((ulong)(v / Quantum.Range * ulong.MaxValue)).ToString("X16", CultureInfo.InvariantCulture);
        }

        // All samples need the same number of digits; repeating them is exact.
        static string Repeat(ushort v) => string.Concat(Enumerable.Repeat(v.ToString("X4", CultureInfo.InvariantCulture), 4));
    }

    /// <summary>Text that stays as it is where the options interpret percent escapes, backslashes, entities and "@file".</summary>
    public static string Literal(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder r = new(text.Length + 8);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            // White space at the start would be dropped.
            bool first = text.AsSpan(0, i).IsWhiteSpace();
            if (c is '\\' or '&' or '%') r.Append('\\').Append(c);
            else if (!first) r.Append(c);
            else if (c == '\n') r.Append("\\n");
            else if (c == '\r') r.Append("\\r");
            else if (c == '@' || char.IsWhiteSpace(c)) r.Append('\\').Append(c);
            else r.Append(c);
        }
        return r.ToString();
    }

    /// <summary>For small languages where "@NAME" would read a file.</summary>
    public static string NoFile(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.AsSpan().TrimStart() is not ['@', ..] ? text
            : throw new ArgumentException("text that starts with '@' names a file; read the file and pass what is in it", nameof(text));
    }
}
