namespace MagickSharp.Coders.Lossy;

/// <summary>Strength of the deblocking filter; port of enc/filter_enc.c and dsp/ssim.c.</summary>
internal sealed partial class Vp8Encoder
{
    private const int MaxLevels = 64;
    /// <summary>With auto-filter: similarity to the source by segment and filter level.</summary>
    private readonly double[] _filterStatistics = new double[4 * MaxLevels];

    private void ClearFilterStatistics() => Array.Clear(_filterStatistics);

    private void CollectFilterStatistics(Worker w, int index)
    {
        ref readonly Macroblock mb = ref _macroblocks[index];
        if (mb.Is16 && mb.Skip) return;
        Segment s = _segments[mb.Segment];
        Span<double> sums = _filterStatistics.AsSpan(mb.Segment * MaxLevels, MaxLevels);
        sums[0] += Similarity(w, w.Luma, w.Chroma);
        for (int d = -s.Quantizer, step = 2 * s.Quantizer >= 4 ? 4 : 1; d <= s.Quantizer; d += step)
        {
            int level = s.Strength + d;
            if (level is <= 0 or >= MaxLevels) continue;
            Filter(w, level);
            sums[level] += Similarity(w, w.OtherLuma, w.OtherChroma);
        }
    }

    private void Filter(Worker w, int level)
    {
        int sharpness = _config.FilterSharpness, inner = level;
        if (sharpness > 0) inner = Math.Min(inner >> (sharpness > 4 ? 2 : 1), 9 - sharpness);
        inner = Math.Max(inner, 1);
        Vp8LoopFilter.Strength strength = new((byte)(2 * level + inner), (byte)inner, (byte)(level >= 40 ? 2 : level >= 15 ? 1 : 0));
        w.Luma.CopyTo(w.OtherLuma, 0);
        w.Chroma.CopyTo(w.OtherChroma, 0);
        if (_config.FilterType == 0) Vp8LoopFilter.Simple(w.OtherLuma, 0, Stride, strength, true, false, false);
        else Vp8LoopFilter.Normal(w.OtherLuma, w.OtherChroma, w.OtherChroma.AsSpan(8), 0, 0, Stride, Stride, strength, true, false, false);
    }

    /// <summary>GetMBSSIM.</summary>
    private static double Similarity(Worker w, byte[] luma, byte[] chroma)
    {
        double sum = 0;
        for (int y = 3; y < 13; y++)
            for (int x = 3; x < 13; x++) sum += Similarity(w.Input, luma, x, y, 16);
        for (int x = 1; x < 7; x++)
            for (int y = 1; y < 7; y++)
            {
                sum += Similarity(w.Input.AsSpan(16), chroma, x, y, 8);
                sum += Similarity(w.Input.AsSpan(24), chroma.AsSpan(8), x, y, 8);
            }
        return sum;
    }

    /// <summary>SSIM around a pixel, with a triangular window of radius 3 cut off at the borders of the block.</summary>
    private static double Similarity(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int centerX, int centerY, int size)
    {
        uint weight = 0, sumA = 0, sumB = 0, squaresA = 0, squaresB = 0, products = 0;
        for (int y = Math.Max(centerY - 3, 0); y <= Math.Min(centerY + 3, size - 1); y++)
            for (int x = Math.Max(centerX - 3, 0); x <= Math.Min(centerX + 3, size - 1); x++)
            {
                uint w = (uint)((4 - Math.Abs(x - centerX)) * (4 - Math.Abs(y - centerY))), p = a[y * Stride + x], q = b[y * Stride + x];
                weight += w;
                sumA += w * p;
                sumB += w * q;
                squaresA += w * p * p;
                squaresB += w * q * q;
                products += w * p * q;
            }
        uint n2 = weight * weight, c1 = 20 * n2, c2 = 60 * n2;
        ulong aa = (ulong)sumA * sumA, bb = (ulong)sumB * sumB;
        if (aa + bb < 64 * n2) return 1;
        ulong ab = (ulong)sumA * sumB;
        long covariance = (long)((ulong)products * weight - ab);
        ulong structure = (2 * (ulong)Math.Max(covariance, 0) + c2) >> 8, variance = ((ulong)squaresA * weight - aa + ((ulong)squaresB * weight - bb) + c2) >> 8;
        return (double)((2 * ab + c1) * structure) / ((aa + bb + c1) * variance);
    }

    private void AdjustFilterStrength()
    {
        if (_config.AutoFilter)
        {
            for (int s = 0; s < 4; s++)
            {
                ReadOnlySpan<double> sums = _filterStatistics.AsSpan(s * MaxLevels, MaxLevels);
                int best = 0;
                double bestSum = 1.00001 * sums[0];
                for (int i = 1; i < MaxLevels; i++) if (sums[i] > bestSum) (best, bestSum) = (i, sums[i]);
                _segments[s].Strength = best;
            }
            return;
        }
        if (_config.FilterStrength == 0) return;
        int max = 0;
        foreach (Segment s in _segments)
        {
            int delta = s.MaxEdge * (s.Y2?.Step[1] ?? 0) >> 3;
            s.Strength = Math.Max(s.Strength, Vp8EncoderTables.LevelsFromDelta[_filterSharpness * 64 + Math.Min(delta, 63)]);
            max = Math.Max(max, s.Strength);
        }
        _filterLevel = max;
    }
}
