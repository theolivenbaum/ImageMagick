namespace MagickSharp.Pdf;

/// <summary>Black and white pixels for -monochrome: solid black and white stay, what is between becomes a clustered dot screen.</summary>
internal static class Halftone
{
    /// <summary>Our own screen of 45 degrees with 18 levels, not that of Ghostscript.</summary>
    private static ReadOnlySpan<byte> Screen =>
    [
        7, 9, 11, 13, 10, 8, 6, 4,
        5, 17, 16, 14, 12, 0, 1, 3,
        6, 15, 15, 12, 11, 2, 2, 5,
        8, 13, 10, 9, 9, 4, 7, 8,
        10, 8, 6, 4, 7, 9, 11, 13,
        12, 0, 1, 3, 5, 17, 16, 14,
        11, 2, 2, 5, 6, 15, 15, 12,
        9, 4, 7, 8, 8, 13, 10, 9,
    ];

    public static void Apply(ReadOnlySpan<byte> bgra, Span<float> row, int y, int x)
    {
        for (int i = 0; i < row.Length; i++)
        {
            ReadOnlySpan<byte> p = bgra.Slice(i * 4, 4);
            int gray = (p[2] * 77 + p[1] * 151 + p[0] * 28 + 128) >> 8;
            row[i] = gray * 18 > Screen[(y & 7) << 3 | (x + i) & 7] * 255 + 127 ? Quantum.Range : 0;
        }
    }
}
