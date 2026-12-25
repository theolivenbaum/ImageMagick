using System.Globalization;

namespace MagickSharp;

/// <summary>Number formatting as C's printf does it.</summary>
internal static class CFormat
{
    /// <summary>%.<paramref name="precision"/>g</summary>
    public static string G(double value, int precision = 6)
        => double.IsNaN(value) ? "nan" : double.IsInfinity(value) ? (value < 0 ? "-inf" : "inf")
            : value.ToString("g" + Math.Clamp(precision, 1, 99), CultureInfo.InvariantCulture);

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
