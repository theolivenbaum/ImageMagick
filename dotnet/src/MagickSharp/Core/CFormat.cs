using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>Number formatting as C's printf does it.</summary>
internal static class CFormat
{
    /// <summary>Characters that <see cref="G(double, int, Span{char})"/> needs at most.</summary>
    public const int MaxLength = 64;

    /// <summary>%.<paramref name="precision"/>g. Unlike .NET, C rounds exact halves to the even digit.</summary>
    public static string G(double value, int precision = 6)
    {
        Span<char> text = stackalloc char[MaxLength];
        return new string(text[..G(value, precision, text)]);
    }

    /// <summary>The same into a buffer of <see cref="MaxLength"/> characters. Returns the length.</summary>
    public static int G(double value, int precision, Span<char> text)
    {
        ReadOnlySpan<char> special = double.IsNaN(value) ? "nan" : double.IsInfinity(value) ? value < 0 ? "-inf" : "inf"
            : value == 0.0 ? double.IsNegative(value) ? "-0" : "0" : "";
        special.CopyTo(text);
        if (special.Length > 0) return special.Length;
        precision = Math.Clamp(precision, 1, 50);
        Span<char> buffer = stackalloc char[DigitsLength];
        int exponent = Digits(Math.Abs(value), precision, buffer);
        ReadOnlySpan<char> digits = buffer[..precision].TrimEnd('0');
        int n = 0;
        if (value < 0) text[n++] = '-';
        if (exponent < -4 || exponent >= precision)
        {
            text[n++] = digits[0];
            if (digits.Length > 1)
            {
                text[n++] = '.';
                digits[1..].CopyTo(text[n..]);
                n += digits.Length - 1;
            }
            text[n++] = 'e';
            text[n++] = exponent < 0 ? '-' : '+';
            Math.Abs(exponent).TryFormat(text[n..], out int length, "00", CultureInfo.InvariantCulture);
            return n + length;
        }
        if (exponent < 0)
        {
            "0.000".AsSpan(0, 1 - exponent).CopyTo(text[n..]);
            n += 1 - exponent;
            digits.CopyTo(text[n..]);
            return n + digits.Length;
        }
        int whole = Math.Min(exponent + 1, digits.Length);
        digits[..whole].CopyTo(text[n..]);
        text.Slice(n + whole, exponent + 1 - whole).Fill('0');
        n += exponent + 1;
        if (digits.Length == whole) return n;
        text[n++] = '.';
        digits[whole..].CopyTo(text[n..]);
        return n + digits.Length - whole;
    }

    /// <summary>%.<paramref name="decimals"/>f</summary>
    public static string Fixed(double value, int decimals)
    {
        if (!double.IsFinite(value)) return G(value);
        decimals = Math.Clamp(decimals, 0, 50);
        double a = Math.Abs(value);
        string text = a.ToString("F" + decimals, CultureInfo.InvariantCulture);
        // An exact half goes to the even digit in C and up in .NET.
        if (a < 1e15 && a * 2.0 * Math.Pow(10, decimals) is double t && Math.Floor(t) == t && t % 2.0 == 1.0
            && (decimal)a * 2m * Pow10(decimals) == (decimal)t)
            text = (Math.Round((decimal)a, Math.Min(decimals, 28), MidpointRounding.ToEven)).ToString("F" + decimals, CultureInfo.InvariantCulture);
        return double.IsNegative(value) ? "-" + text : text;
    }

    private static decimal Pow10(int n)
    {
        decimal d = 1m;
        for (int i = 0; i < Math.Min(n, 20); i++) d *= 10m;
        return d;
    }

    private const int DigitsLength = 112;

    /// <summary>
    /// Significant digits, rounded half to even, at the start of <paramref name="text"/> (<see cref="DigitsLength"/> characters).
    /// Returns the decimal exponent of the first.
    /// </summary>
    private static int Digits(double value, int precision, Span<char> text)
    {
        // d.ddd…E+ddd with 100 decimals
        value.TryFormat(text, out int length, "E100", CultureInfo.InvariantCulture);
        int exponent = int.Parse(text[103..length], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        text[1] = text[0];
        Span<char> all = text[1..102];
        // The point is gone: the first digit took its place.
        ReadOnlySpan<char> rest = all[precision..];
        if (rest[0] > '5' || rest[0] == '5' && (rest[1..].ContainsAnyExcept('0') || (all[precision - 1] - '0' & 1) != 0))
        {
            int i = precision - 1;
            for (; i >= 0 && all[i] == '9'; i--) all[i] = '0';
            if (i >= 0) all[i]++;
            else
            {
                all[0] = '1';
                exponent++;
            }
        }
        all[..precision].CopyTo(text);
        return exponent;
    }

    /// <summary>%+d</summary>
    public static string Signed(int value) => value.ToString("+0;-0", CultureInfo.InvariantCulture);

    /// <summary>FormatMagickSize(): bytes with a K, M, G ... prefix once they need an exponent.</summary>
    public static string Size(long size, bool binary, int precision = 6)
    {
        double extent = size;
        if (!G(extent, precision).Contains("e+")) return $"{size}B";
        double step = binary ? 1024.0 : 1000.0;
        const string prefixes = " KMGTPEZYRQ";
        int i = 0;
        for (; extent >= step && i < prefixes.Length - 1; i++) extent /= step;
        return $"{G(extent, precision)}{(i == 0 ? "" : prefixes[i].ToString() + (binary ? "i" : ""))}B";
    }
}
