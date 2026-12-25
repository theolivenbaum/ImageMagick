using System.Buffers;

namespace MagickSharp;

/// <summary>GetImageStatistics(): the channels selected by the channel mask, and their average ("composite").</summary>
internal readonly struct ImageStatistics
{
    private const int Bins = 65536;

    public double Minimum { get; private init; }
    public double Maximum { get; private init; }
    public double Mean { get; private init; }
    public double StandardDeviation { get; private init; }
    public double Skewness { get; private init; }
    public double Kurtosis { get; private init; }
    public double Entropy { get; private init; }

    /// <summary>One entry per channel of the image; channels that are not selected stay at their defaults.</summary>
    public static ImageStatistics[] Channels(Image image)
    {
        int n = image.Channels;
        ImageStatistics[] result = new ImageStatistics[n];
        bool[] update = new bool[n];
        image.GetUpdateFlags(update);
        Parallel.For(0, n, c => { if (update[c]) result[c] = Measure(image, c); });
        return result;
    }

    public static ImageStatistics Composite(Image image)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        int count = update.Count(static u => u);
        if (count == 0) return default;
        ImageStatistics[] all = Channels(image);
        double min = double.MaxValue, max = -double.MaxValue, mean = 0, deviation = 0, skewness = 0, kurtosis = 0, entropy = 0;
        for (int c = 0; c < all.Length; c++)
        {
            if (!update[c]) continue;
            ImageStatistics s = all[c];
            (min, max) = (Math.Min(min, s.Minimum), Math.Max(max, s.Maximum));
            mean += s.Mean;
            deviation += s.StandardDeviation;
            skewness += s.Skewness;
            kurtosis += s.Kurtosis;
            entropy += s.Entropy;
        }
        return new()
        {
            Minimum = min, Maximum = max, Mean = mean / count, StandardDeviation = deviation / count,
            Skewness = skewness / count, Kurtosis = kurtosis / count, Entropy = entropy / count,
        };
    }

    private static ImageStatistics Measure(Image image, int channel)
    {
        int[] histogram = ArrayPool<int>.Shared.Rent(Bins);
        try
        {
            histogram.AsSpan(0, Bins).Clear();
            int n = image.Channels;
            double min = double.MaxValue, max = -double.MaxValue, sum = 0, area = (double)image.Width * image.Height;
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                double line = 0;
                for (int i = channel; i < row.Length; i += n)
                {
                    float v = row[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                    line += v;
                    histogram[Quantum.ToUInt16(v)]++;
                }
                sum += line;
            }
            double mean = sum / area, m2 = 0, m3 = 0, m4 = 0;
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                double a2 = 0, a3 = 0, a4 = 0;
                for (int i = channel; i < row.Length; i += n)
                {
                    double d = row[i] - mean, d2 = d * d;
                    a2 += d2;
                    a3 += d2 * d;
                    a4 += d2 * d2;
                }
                m2 += a2;
                m3 += a3;
                m4 += a4;
            }
            if (min == max) m2 = 0;
            double adjust = area > 1 ? area / (area - 1) : 1, scaled = m2 * adjust, bins = 0, entropy = 0;
            foreach (int count in histogram.AsSpan(0, Bins)) if (count > 0) bins++;
            double normalise = Quantum.SafeReciprocal(Math.Log2(bins));
            foreach (int count in histogram.AsSpan(0, Bins))
                if (count > 0) entropy -= count / area * Math.Log2(count / area) * normalise;
            return new()
            {
                Minimum = min, Maximum = max, Mean = mean, Entropy = entropy,
                StandardDeviation = m2 == 0 ? 0 : Math.Sqrt(m2 / (area > 1 ? area - 1 : area)),
                Skewness = m2 == 0 ? 0 : Math.Sqrt(area) * m3 / Math.Pow(scaled, 1.5),
                Kurtosis = m2 == 0 ? 0 : area * m4 / (scaled * scaled) - 3.0,
            };
        }
        finally { ArrayPool<int>.Shared.Return(histogram); }
    }

    /// <summary>The average of the channels' medians.</summary>
    public static double Median(Image image)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        int count = update.Count(static u => u), size = checked(image.Width * image.Height);
        if (count == 0) return 0;
        double sum = 0;
        float[] samples = ArrayPool<float>.Shared.Rent(size);
        for (int c = 0; c < update.Length; c++)
        {
            if (!update[c]) continue;
            ReadOnlySpan<float> pixels = image.Pixels;
            for (int k = 0, i = c; k < size; k++, i += update.Length) samples[k] = pixels[i];
            samples.AsSpan(0, size).Sort();
            sum += samples[(size - 1) / 2];
        }
        ArrayPool<float>.Shared.Return(samples);
        return sum / count;
    }
}
