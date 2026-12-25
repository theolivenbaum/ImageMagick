using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>Number formatting as C's printf does it.</summary>
internal static class CFormat
{
    /// <summary>%.<paramref name="precision"/>g. Unlike .NET, C rounds exact halves to the even digit.</summary>
    public static string G(double value, int precision = 6)
    {
        if (double.IsNaN(value)) return "nan";
        if (double.IsInfinity(value)) return value < 0 ? "-inf" : "inf";
        if (value == 0.0) return double.IsNegative(value) ? "-0" : "0";
        precision = Math.Clamp(precision, 1, 50);
        (string digits, int exponent) = Digits(Math.Abs(value), precision);
        digits = digits.TrimEnd('0');
        StringBuilder s = new(value < 0 ? "-" : "");
        if (exponent < -4 || exponent >= precision)
        {
            s.Append(digits[0]);
            if (digits.Length > 1) s.Append('.').Append(digits, 1, digits.Length - 1);
            return s.Append(CultureInfo.InvariantCulture, $"e{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent):00}").ToString();
        }
        if (exponent < 0) return s.Append("0.").Append('0', -exponent - 1).Append(digits).ToString();
        if (digits.Length <= exponent + 1) return s.Append(digits.PadRight(exponent + 1, '0')).ToString();
        return s.Append(digits, 0, exponent + 1).Append('.').Append(digits, exponent + 1, digits.Length - exponent - 1).ToString();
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

    /// <summary>Significant digits, rounded half to even, and the decimal exponent of the first.</summary>
    private static (string Digits, int Exponent) Digits(double value, int precision)
    {
        string s = value.ToString("E100", CultureInfo.InvariantCulture);
        int e = s.IndexOf('E');
        int exponent = int.Parse(s.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        char[] all = (s[0] + s[2..e]).ToCharArray();
        ReadOnlySpan<char> rest = all.AsSpan(precision);
        bool up = rest[0] > '5' || rest[0] == '5' && (rest[1..].ContainsAnyExcept('0') || (all[precision - 1] - '0' & 1) != 0);
        if (up)
        {
            int i = precision - 1;
            for (; i >= 0 && all[i] == '9'; i--) all[i] = '0';
            if (i < 0) return ("1".PadRight(precision, '0'), exponent + 1);
            all[i]++;
        }
        return (new string(all, 0, precision), exponent);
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
