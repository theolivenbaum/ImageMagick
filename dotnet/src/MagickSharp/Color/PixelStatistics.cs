using System.Buffers;
using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>Statistics of one channel, in quantum units (ChannelStatistics).</summary>
public sealed record ChannelStatistics
{
    public int Depth { get; internal set; } = 1;
    /// <summary>Number of samples.</summary>
    public double Area { get; internal set; }
    public double Minima { get; internal set; } = double.MaxValue;
    public double Maxima { get; internal set; } = -double.MaxValue;
    public double Mean { get; internal set; }
    public double Median { get; internal set; }
    public double Variance { get; internal set; }
    public double StandardDeviation { get; internal set; }
    public double Skewness { get; internal set; }
    public double Kurtosis { get; internal set; }
    public double Entropy { get; internal set; }
}

/// <summary>
/// GetImageStatistics() of MagickCore/statistic.c: moments, extremes, median and entropy per channel. Channels outside the
/// channel mask are left at their defaults and do not count towards <see cref="Composite"/>.
/// </summary>
public sealed class PixelStatistics
{
    /// <summary>The number of the first meta channel (MetaPixelChannels).</summary>
    internal const int FirstMeta = 10;

    private const int Bins = 65536;

    private readonly ChannelStatistics[] _channels;

    private PixelStatistics(ChannelStatistics[] channels, ChannelStatistics composite) => (_channels, Composite) = (channels, composite);

    /// <summary>The average over the channels (extremes: over all samples).</summary>
    public ChannelStatistics Composite { get; }

    /// <summary>Statistics by channel in the order of <see cref="ChannelMask"/>'s bits: R G B K A, and meta channels from 10.</summary>
    public ChannelStatistics this[int channel] => channel < _channels.Length ? _channels[channel] : new();

    public static PixelStatistics Measure(Image image)
    {
        ChannelStatistics[] all = new ChannelStatistics[image.MetaChannels == 0 ? 5 : FirstMeta + image.MetaChannels];
        for (int i = 0; i < all.Length; i++) all[i] = new();
        ChannelStatistics composite = new();
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        int used = 0;
        double minima = double.MaxValue, maxima = -double.MaxValue;
        for (int c = 0; c < image.Channels; c++)
        {
            if (!update[c]) continue;
            used++;
            ChannelStatistics s = all[c == image.AlphaIndex ? 4 : c];
            if (image.Masks is { Read: { } read }) MeasureReadable(image, c, read, s);
            else MeasureChannel(image, c, s);
            Add(s);
        }
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            used++;
            using Image plane = image.MetaPlane(m);
            if (image.Masks is { Read: { } read }) MeasureReadable(plane, 0, read, all[FirstMeta + m]);
            else MeasureChannel(plane, 0, all[FirstMeta + m]);
            Add(all[FirstMeta + m]);
        }
        (composite.Minima, composite.Maxima) = (minima, maxima);
        // A gray image has no channel left under a mask without red.
        if (used == 0) return new(all, composite);
        composite.Area /= used;
        composite.Mean /= used;
        composite.Median /= used;
        composite.Variance /= used;
        composite.StandardDeviation /= used;
        composite.Skewness /= used;
        composite.Kurtosis /= used;
        composite.Entropy /= used;
        return new(all, composite);

        void Add(ChannelStatistics s)
        {
            minima = Math.Min(minima, s.Minima);
            maxima = Math.Max(maxima, s.Maxima);
            composite.Depth = Math.Max(composite.Depth, s.Depth);
            composite.Area += s.Area;
            composite.Mean += s.Mean;
            composite.Median += s.Median;
            composite.Variance += s.Variance;
            composite.StandardDeviation += s.StandardDeviation;
            composite.Skewness += s.Skewness;
            composite.Kurtosis += s.Kurtosis;
            composite.Entropy += s.Entropy;
        }
    }

    /// <summary>Statistics of the pixels where the read mask is light.</summary>
    private static void MeasureReadable(Image image, int channel, float[] read, ChannelStatistics result)
    {
        int count = 0;
        for (int i = 0; i < read.Length; i++) if (PixelMasks.IsReadable(read, i)) count++;
        if (count == 0) return;
        using Image line = new(count, 1, Colorspace.Gray, clear: false);
        Span<float> d = line.MutablePixels;
        ReadOnlySpan<float> s = image.Pixels;
        for (int i = 0, n = 0; i < read.Length; i++)
            if (PixelMasks.IsReadable(read, i)) d[n++] = s[i * image.Channels + channel];
        MeasureChannel(line, 0, result);
    }

    /// <summary>GetImageDepth(): the smallest depth, up to 16, that holds every sample exactly.</summary>
    public static int Depth(Image image)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        bool[] use = update[..image.Channels].ToArray();
        int depth = 1;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            int d = 1;
            for (int y = from; y < to && Volatile.Read(ref depth) < 16; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                float previous = float.NaN;
                for (int c = 0; c < use.Length; c++)
                    for (int i = c; use[c] && i < row.Length; i += use.Length)
                        if (row[i] != previous) d = Math.Max(d, SampleDepth(previous = row[i], d));
                if (d > 1) Raise(ref depth, d);
            }
        });
        for (int m = 0; m < image.MetaChannels && depth < 16; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            foreach (float v in image.MetaPixels(m)) depth = SampleDepth(v, depth);
        }
        return depth;
    }

    private static void Raise(ref int target, int value)
    {
        int seen = Volatile.Read(ref target);
        while (seen < value)
        {
            int before = Interlocked.CompareExchange(ref target, value, seen);
            if (before == seen) return;
            seen = before;
        }
    }

    private static int SampleDepth(float sample, int depth)
    {
        for (; depth < 16; depth++)
        {
            double range = (1 << depth) - 1;
            double any = !(sample > 0f) ? 0.0 : sample >= Quantum.Range ? range
                : Math.Min(range, Math.Floor(range * sample / Quantum.Range + 0.5));
            if (sample == (float)(Quantum.Range * (any * (1.0 / range)))) break;
        }
        return depth;
    }

    private static void MeasureChannel(Image image, int channel, ChannelStatistics result)
    {
        int width = image.Width, height = image.Height;
        long count = (long)width * height;
        Lock gate = new();
        int[] histogram = ArrayPool<int>.Shared.Rent(Bins);
        histogram.AsSpan(0, Bins).Clear();
        try
        {
            // First pass: extremes, sum and histogram.
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            double sum = 0;
            int depth = 1;
            RowParallel.ForRange(height, width * 4L, (from, to) =>
            {
                float[] plane = ArrayPool<float>.Shared.Rent(width + F.Count);
                int[] bins = ArrayPool<int>.Shared.Rent(Bins);
                bins.AsSpan(0, Bins).Clear();
                F low = Vector512.Create(float.PositiveInfinity), high = -low;
                double total = 0;
                int d = 1;
                for (int y = from; y < to; y++)
                {
                    Plane(image, y, channel, plane, padding: 0f);
                    V s = V.Zero;
                    for (ReadOnlySpan<float> p = plane.AsSpan(0, width); ;)
                    {
                        F v;
                        if (p.Length >= F.Count) v = Vector512.Create(p);
                        else if (p.IsEmpty) break;
                        else
                        {
                            foreach (float x in p) (low, high) = (Vector512.Min(low, Vector512.Create(x)), Vector512.Max(high, Vector512.Create(x)));
                            v = Vector512.Create(plane.AsSpan(width - p.Length));
                            (V t0, V t1) = Vector512.Widen(v);
                            s += t0 + t1;
                            break;
                        }
                        low = Vector512.Min(low, v);
                        high = Vector512.Max(high, v);
                        (V a, V b) = Vector512.Widen(v);
                        s += a + b;
                        p = p[F.Count..];
                    }
                    total += Vector512.Sum(s);
                    Span<int> h = bins.AsSpan(0, Bins);
                    float previous = float.NaN;
                    foreach (float x in plane.AsSpan(0, width))
                    {
                        h[Quantum.ToUInt16(x)]++;
                        if (d == 16 || x == previous) continue;
                        previous = x;
                        d = SampleDepth(x, d);
                    }
                }
                lock (gate)
                {
                    for (int i = 0; i < F.Count; i++) (min, max) = (Math.Min(min, low[i]), Math.Max(max, high[i]));
                    sum += total;
                    depth = Math.Max(depth, d);
                    System.Numerics.Tensors.TensorPrimitives.Add(histogram.AsSpan(0, Bins), bins.AsSpan(0, Bins), histogram.AsSpan(0, Bins));
                }
                ArrayPool<float>.Shared.Return(plane);
                ArrayPool<int>.Shared.Return(bins);
            });
            (result.Area, result.Depth, result.Minima, result.Maxima) = (count, depth, min, max);
            double mean = sum / count;

            // Second pass: central moments, and the samples of the histogram bin that holds the median.
            int bin = 0;
            long rank = (count - 1) / 2, below = 0;
            while (bin < Bins - 1 && below + histogram[bin] <= rank) below += histogram[bin++];
            float[] candidates = ArrayPool<float>.Shared.Rent(Math.Max(histogram[bin], 1));
            int found = 0;
            double m2 = 0, m3 = 0, m4 = 0;
            RowParallel.ForRange(height, width * 4L, (from, to) =>
            {
                float[] plane = ArrayPool<float>.Shared.Rent(width + F.Count);
                V center = Vector512.Create(mean), s2 = V.Zero, s3 = V.Zero, s4 = V.Zero;
                for (int y = from; y < to; y++)
                {
                    Plane(image, y, channel, plane, padding: 0f);
                    ReadOnlySpan<float> p = plane.AsSpan(0, width);
                    while (p.Length >= F.Count)
                    {
                        (V a, V b) = Vector512.Widen(Vector512.Create(p));
                        a -= center;
                        b -= center;
                        V aa = a * a, bb = b * b;
                        s2 += aa + bb;
                        s3 += aa * a + bb * b;
                        s4 += aa * aa + bb * bb;
                        p = p[F.Count..];
                    }
                    foreach (float x in p)
                    {
                        V a = Vector512.CreateScalar(x - mean), aa = a * a;
                        s2 += aa;
                        s3 += aa * a;
                        s4 += aa * aa;
                    }
                    foreach (float x in plane.AsSpan(0, width))
                        if (Quantum.ToUInt16(x) == bin) candidates[Interlocked.Increment(ref found) - 1] = x;
                }
                lock (gate)
                {
                    m2 += Vector512.Sum(s2);
                    m3 += Vector512.Sum(s3);
                    m4 += Vector512.Sum(s4);
                }
                ArrayPool<float>.Shared.Return(plane);
            });
            Span<float> inBin = candidates.AsSpan(0, found);
            if (found > 0)
            {
                // Eight and sixteen bit images have one value per bin.
                if (System.Numerics.Tensors.TensorPrimitives.Min(inBin) != System.Numerics.Tensors.TensorPrimitives.Max(inBin)) inBin.Sort();
                result.Median = inBin[(int)Math.Clamp(rank - below, 0, found - 1)];
            }
            ArrayPool<float>.Shared.Return(candidates);
            result.Mean = mean;
            double area = count, adjust = count > 1 ? area / (area - 1.0) : 1.0;
            if (m2 != 0.0)
            {
                result.StandardDeviation = Math.Sqrt(m2 / (count > 1 ? area - 1.0 : area));
                result.Variance = result.StandardDeviation * result.StandardDeviation;
                result.Skewness = Math.Sqrt(area) * m3 / Math.Pow(m2 * adjust, 1.5);
                result.Kurtosis = area * m4 / (m2 * m2 * adjust * adjust) - 3.0;
            }
            result.Entropy = Entropy(histogram.AsSpan(0, Bins), area);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(histogram);
        }
    }

    /// <summary>Entropy relative to that of an even spread over the bins in use.</summary>
    private static double Entropy(ReadOnlySpan<int> histogram, double area)
    {
        int used = 0;
        double entropy = 0;
        foreach (int n in histogram) if (n > 0) used++;
        double scale = Quantum.SafeReciprocal(Math.Log2(used));
        foreach (int n in histogram)
        {
            if (n == 0) continue;
            double share = n / area;
            entropy -= share * Math.Log2(share) * scale;
        }
        return entropy;
    }

    private static void Plane(Image image, int y, int channel, float[] plane, float padding)
    {
        ReadOnlySpan<float> row = image.Row(y);
        Span<float> d = plane.AsSpan(0, image.Width);
        plane.AsSpan(image.Width, F.Count).Fill(padding);
        if (image.Channels == 1) row.CopyTo(d);
        else for (int x = 0, i = channel, n = image.Channels; x < d.Length && i < row.Length; x++, i += n) d[x] = row[i];
    }
}
