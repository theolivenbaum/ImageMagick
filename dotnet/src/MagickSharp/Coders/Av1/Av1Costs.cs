namespace MagickSharp.Coders.Av1;

/// <summary>
/// What symbols cost under given distributions, in 1/256 bits. The table is laid out like the distributions: a symbol's
/// cost is at the start of its distribution plus the symbol.
/// </summary>
internal sealed class Av1Costs
{
    internal const int Bit = 256;

    internal readonly ushort[] Of = new ushort[Av1Cdf.Length + 16];

    /// <summary>First distribution, their number, distance and highest symbol.</summary>
    private static readonly (int Start, int Count, int Stride, int Last)[] s_groups =
    [
        (Av1Cdf.UvMode, 13, 16, 12), (Av1Cdf.UvMode + 13 * 16, 13, 16, 13),
        (Av1Cdf.Partition, 4, 16, 7), (Av1Cdf.Partition + 64, 12, 16, 9), (Av1Cdf.Partition + 256, 4, 16, 3),
        (Av1Cdf.CflAlpha, 6, 16, 15), (Av1Cdf.TxTypeIntra1, 26, 8, 6), (Av1Cdf.TxTypeIntra2, 39, 8, 4),
        (Av1Cdf.CflSign, 1, 8, 7), (Av1Cdf.AngleDelta, 8, 8, 6), (Av1Cdf.FilterIntra, 1, 8, 4),
        (Av1Cdf.TxSize, 3, 4, 1), (Av1Cdf.TxSize + 12, 9, 4, 2), (Av1Cdf.YMode, 25, 16, 12),
        (Av1Cdf.UseFilterIntra, 22, 2, 1), (Av1Cdf.Skip, 3, 2, 1), (Av1Cdf.PaletteY, 21, 2, 1), (Av1Cdf.PaletteUv, 2, 2, 1),
        (Av1Cdf.PaletteSize, 14, 8, 6),
        (Av1Cdf.ColorMap, 5, 8, 1), (Av1Cdf.ColorMap + 40, 5, 8, 2), (Av1Cdf.ColorMap + 80, 5, 8, 3), (Av1Cdf.ColorMap + 120, 5, 8, 4),
        (Av1Cdf.ColorMap + 160, 5, 8, 5), (Av1Cdf.ColorMap + 200, 5, 8, 6), (Av1Cdf.ColorMap + 240, 5, 8, 7),
        (Av1Cdf.ColorMap + 280, 5, 8, 1), (Av1Cdf.ColorMap + 320, 5, 8, 2), (Av1Cdf.ColorMap + 360, 5, 8, 3), (Av1Cdf.ColorMap + 400, 5, 8, 4),
        (Av1Cdf.ColorMap + 440, 5, 8, 5), (Av1Cdf.ColorMap + 480, 5, 8, 6), (Av1Cdf.ColorMap + 520, 5, 8, 7),
        (Av1Cdf.EobBin16, 4, 8, 4), (Av1Cdf.EobBin32, 4, 8, 5), (Av1Cdf.EobBin64, 4, 8, 6), (Av1Cdf.EobBin128, 4, 8, 7),
        (Av1Cdf.EobBin256, 4, 16, 8), (Av1Cdf.EobBin512, 2, 16, 9), (Av1Cdf.EobBin1024, 2, 16, 10),
        (Av1Cdf.EobBaseToken, 40, 4, 2), (Av1Cdf.BaseToken, 410, 4, 3), (Av1Cdf.BrToken, 168, 4, 3),
        (Av1Cdf.EobHighBit, 110, 2, 1), (Av1Cdf.CoefSkip, 65, 2, 1), (Av1Cdf.DcSign, 6, 2, 1),
    ];

    /// <summary>Cost by probability in 1/1024.</summary>
    private static readonly ushort[] s_cost = [.. Enumerable.Range(0, 1025).Select(static p => (ushort)Math.Round(Math.Min(-Math.Log2(Math.Max(p, 0.5) / 1024), 14) * Bit))];

    internal void Update(ReadOnlySpan<ushort> cdf)
    {
        foreach ((int start, int count, int stride, int last) in s_groups)
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<ushort> c = cdf.Slice(start + i * stride, stride);
                Span<ushort> to = Of.AsSpan(start + i * stride, stride);
                int before = 32768;
                for (int s = 0; s <= last; s++)
                {
                    int after = s == last ? 0 : c[s];
                    to[s] = s_cost[(before - after + 16) >> 5];
                    before = after;
                }
            }
    }

    /// <summary>Cost of the bits for a magnitude above 14.</summary>
    internal static int Golomb(int magnitude) => (2 * System.Numerics.BitOperations.Log2((uint)(magnitude - 14)) + 1) * Bit;
}
