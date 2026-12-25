namespace MagickSharp;

/// <summary>
/// The write mask and the composite mask of an image, one sample per pixel: where they are set, writing keeps the old pixel.
/// </summary>
/// <param name="Active">MagickCore's mask_trait: masks are stored but idle unless the last mask call set one.</param>
internal sealed record PixelMasks(int Width, int Height, float[]? Write, float[]? Composite, bool Active)
{
    public bool Applies => Active && (Write ?? Composite) is not null;

    /// <summary>
    /// Blends a row written over (<paramref name="old"/>) with what was there, as the cache does when synchronising
    /// under a mask. Both spans hold the same pixels starting at column <paramref name="x"/>.
    /// </summary>
    /// <param name="alpha">Index of the alpha sample, or -1.</param>
    public void Apply(ReadOnlySpan<float> old, Span<float> row, int x, int y, int channels, int alpha)
    {
        int colors = alpha < 0 ? channels : alpha;
        if (Write is { } write)
        {
            ReadOnlySpan<float> m = write.AsSpan(y * Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double mask = m[k];
                if (Math.Abs(mask) < Quantum.Epsilon) continue;
                double maskAlpha = Quantum.Scale * mask * (alpha < 0 ? Quantum.Range : old[i + alpha]), destinationAlpha = alpha < 0 ? Quantum.Range : row[i + alpha];
                for (int c = 0; c < colors; c++) row[i + c] = Quantum.FromDouble(Over(old[i + c], maskAlpha, row[i + c], destinationAlpha));
                if (alpha >= 0) row[i + alpha] = old[i + alpha];
            }
        }
        if (Composite is { } composite)
        {
            ReadOnlySpan<float> m = composite.AsSpan(y * Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double mask = m[k], beta = alpha < 0 ? Quantum.Range : old[i + alpha];
                if (Math.Abs(mask) < Quantum.Epsilon)
                {
                    old.Slice(i, channels).CopyTo(row[i..]);
                    continue;
                }
                double gamma = Quantum.SafeReciprocal(Quantum.Scale * mask + Quantum.Scale * beta - Quantum.Scale * Quantum.Scale * mask * beta);
                for (int c = 0; c < channels; c++) row[i + c] = Quantum.FromDouble(gamma * Over(row[i + c], mask, old[i + c], beta));
            }
        }
    }

    /// <summary>MagickOver_().</summary>
    private static double Over(double p, double alpha, double q, double beta)
    {
        double sa = Quantum.Scale * alpha, da = Quantum.Scale * beta;
        return Math.FusedMultiplyAdd(sa, p, da * q * (1.0 - sa));
    }
}
