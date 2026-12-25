using System.Buffers;
using System.Text;

namespace MagickSharp.Operators;

/// <summary>
/// Haralick's texture features of one channel (ChannelFeatures). Each has four values, for the directions horizontal,
/// vertical, left diagonal and right diagonal.
/// </summary>
public sealed class ChannelFeatures
{
    public double[] AngularSecondMoment { get; } = new double[4];
    public double[] Contrast { get; } = new double[4];
    public double[] Correlation { get; } = new double[4];
    public double[] VarianceSumOfSquares { get; } = new double[4];
    public double[] InverseDifferenceMoment { get; } = new double[4];
    public double[] SumAverage { get; } = new double[4];
    public double[] SumVariance { get; } = new double[4];
    public double[] SumEntropy { get; } = new double[4];
    public double[] Entropy { get; } = new double[4];
    public double[] DifferenceVariance { get; } = new double[4];
    public double[] DifferenceEntropy { get; } = new double[4];
    public double[] MeasureOfCorrelation1 { get; } = new double[4];
    public double[] MeasureOfCorrelation2 { get; } = new double[4];

    /// <summary>Not a number, as in the original, which never computes it.</summary>
    public double[] MaximumCorrelationCoefficient { get; } = [double.NaN, double.NaN, double.NaN, double.NaN];
}

/// <summary>GetImageFeatures() of MagickCore/feature.c, shown by "-features N -verbose -identify".</summary>
public static class ImageFeatures
{
    /// <summary>
    /// The number of different sample values the co-occurrence matrices may have. The original has no limit but needs
    /// 320 bytes for each pair of them.
    /// </summary>
    private const int MaxLevels = 8192;

    /// <summary>Features of pixels <paramref name="distance"/> apart, by channel of the image; empty if it is too small.</summary>
    /// <exception cref="MagickException">The image has too many different sample values.</exception>
    public static ChannelFeatures[] Measure(Image image, int distance)
    {
        if (distance < 0 || distance >= image.Width || distance >= image.Height) return [];
        int n = image.Channels, levels = 0;
        int[][] indices = new int[n][];
        for (int c = 0; c < n; c++)
        {
            bool[] used = new bool[65536];
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> p = image.Row(y);
                for (int i = c; i < p.Length; i += n) used[Quantum.ToUInt16(p[i])] = true;
            }
            int count = 0;
            int[] index = indices[c] = new int[65536];
            for (int i = 0; i < index.Length; i++) index[i] = used[i] ? count++ : -1;
            levels = Math.Max(levels, count);
        }
        if (levels > MaxLevels) throw new MagickException($"features: {levels} different sample values, more than {MaxLevels}");
        ChannelFeatures[] result = new ChannelFeatures[n];
        for (int c = 0; c < n; c++) result[c] = new();
        RowParallel.For(4 * n, Math.Max((long)levels * levels, image.Width * (long)image.Height) * 16, job =>
        {
            int size = levels * levels;
            double[] matrix = ArrayPool<double>.Shared.Rent(size);
            matrix.AsSpan(0, size).Clear();
            Count(image, job / 4, distance, job % 4, indices[job / 4], matrix, levels);
            Compute(matrix, levels, job % 4, result[job / 4]);
            ArrayPool<double>.Shared.Return(matrix);
        });
        return result;
    }

    /// <summary>The share of each pair of levels among all pairs in a direction, both ways.</summary>
    private static void Count(Image image, int channel, int distance, int direction, int[] index, double[] matrix, int levels)
    {
        int width = image.Width, n = image.Channels;
        int dx = direction switch { 1 => 0, 2 => -distance, _ => distance }, dy = direction == 0 ? 0 : distance;
        float[] other = ArrayPool<float>.Shared.Rent(width * n);
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> p = image.Row(y);
            VirtualPixels.CopyRow(image, dx, y + dy, width, other);
            for (int i = channel; i < p.Length; i += n)
            {
                int u = index[Quantum.ToUInt16(p[i])], v = index[Quantum.ToUInt16(other[i])];
                if (v < 0) continue;
                matrix[u * levels + v]++;
                matrix[v * levels + u]++;
            }
        }
        ArrayPool<float>.Shared.Return(other);
        double pairs = 2.0 * (image.Height - dy) * (image.Width - (direction == 1 ? 0 : distance));
        System.Numerics.Tensors.TensorPrimitives.Multiply(matrix.AsSpan(0, levels * levels), Quantum.SafeReciprocal(pairs), matrix);
    }

    private static double Log2(double x) => Math.Log2(x < 1.0e-11 ? 1.0e-11 : x);

    private static void Compute(double[] matrix, int levels, int d, ChannelFeatures f)
    {
        // The matrix is symmetric, so the distributions over x and y are the same.
        double[] density = new double[levels], sums = new double[2 * levels + 2], differences = new double[levels];
        double moment = 0, product = 0, inverse = 0, entropy = 0, mean = 0, squares = 0;
        for (int y = 0; y < levels; y++)
        {
            ReadOnlySpan<double> row = matrix.AsSpan(y * levels, levels);
            double total = 0;
            for (int x = 0; x < row.Length; x++)
            {
                double p = row[x];
                if (p == 0.0) continue;
                moment += p * p;
                total += p;
                product += (double)((long)x * y) * p;
                inverse += p / ((double)(y - x) * (y - x) + 1);
                sums[x + y + 2] += p;
                differences[Math.Abs(y - x)] += p;
                entropy -= p * Log2(p);
            }
            density[y] = total;
            mean += y * total;
            squares += (double)((long)y * y) * total;
        }
        f.AngularSecondMoment[d] = moment;
        f.InverseDifferenceMoment[d] = inverse;
        f.Entropy[d] = entropy;
        double deviation = Math.Sqrt(squares - mean * mean);
        f.Correlation[d] = (product - mean * mean) / (deviation * deviation);

        double average = 0, sumEntropy = 0, sumVariance = 0;
        for (int i = 2; i < 2 * levels; i++)
        {
            average += i * sums[i];
            sumEntropy -= sums[i] * Log2(sums[i]);
        }
        // As in the original, the entropy stands in for the average here.
        for (int i = 2; i < 2 * levels; i++) sumVariance += (i - sumEntropy) * (i - sumEntropy) * sums[i];
        (f.SumAverage[d], f.SumEntropy[d], f.SumVariance[d]) = (average, sumEntropy, sumVariance);

        double variance = 0, crossed1 = 0, crossed2 = 0, single = 0;
        for (int y = 0; y < levels; y++)
        {
            variance += (y - mean + 1) * (y - mean + 1) * density[y];
            single -= density[y] * Log2(density[y]);
            for (int x = 0; x < levels; x++)
            {
                double independent = density[x] * density[y];
                if (independent == 0.0) continue;
                double log = Log2(independent);
                crossed1 -= matrix[y * levels + x] * log;
                crossed2 -= independent * log;
            }
        }
        f.VarianceSumOfSquares[d] = variance;
        double sum = 0, squared = 0, differenceEntropy = 0, contrast = 0;
        for (int i = 0; i < levels; i++)
        {
            double p = differences[i];
            sum += p;
            squared += p * p;
            differenceEntropy -= p * Log2(p);
            contrast += (double)((long)i * i) * p;
        }
        double n = levels;
        f.DifferenceVariance[d] = (n * n * squared - sum * sum) / (n * n * n * n);
        f.DifferenceEntropy[d] = differenceEntropy;
        f.Contrast[d] = contrast;
        f.MeasureOfCorrelation1[d] = (entropy - crossed1) / single;
        f.MeasureOfCorrelation2[d] = Math.Sqrt(Math.Abs(1.0 - Math.Exp(-2.0 * (crossed2 - entropy))));
    }

    /// <summary>The section of the verbose listing, or an empty string when there are no features.</summary>
    public static string Describe(Image image, int distance, int precision = 6)
    {
        ChannelFeatures[] features = Measure(image, distance);
        if (features.Length == 0) return "";
        string[] names = image.Colorspace switch
        {
            Colorspace.RGB or Colorspace.sRGB => ["Red", "Green", "Blue"],
            Colorspace.CMYK => ["Cyan", "Magenta", "Yellow", "Black"],
            Colorspace.Gray or Colorspace.LinearGray => ["Gray"],
            _ => [.. Enumerable.Range(0, image.Channels).Select(static i => $"Channel {i}")],
        };
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        StringBuilder s = new("  Channel features (horizontal, vertical, left and right diagonals, average):\n");
        for (int c = 0; c < names.Length; c++) if (update[c]) Append(names[c], features[c]);
        if (image.HasAlpha) Append("Alpha", features[image.AlphaIndex]);
        return s.ToString();

        void Append(string name, ChannelFeatures f)
        {
            s.Append($"    {name}:\n");
            Line("Angular Second Moment", f.AngularSecondMoment);
            Line("Contrast", f.Contrast);
            Line("Correlation", f.Correlation);
            Line("Sum of Squares Variance", f.VarianceSumOfSquares);
            Line("Inverse Difference Moment", f.InverseDifferenceMoment);
            Line("Sum Average", f.SumAverage);
            Line("Sum Variance", f.SumVariance);
            Line("Sum Entropy", f.SumEntropy);
            Line("Entropy", f.Entropy);
            Line("Difference Variance", f.DifferenceVariance);
            Line("Difference Entropy", f.DifferenceEntropy);
            Line("Information Measure of Correlation 1", f.MeasureOfCorrelation1);
            Line("Information Measure of Correlation 2", f.MeasureOfCorrelation2);
            Line("Maximum Correlation Coefficient", f.MaximumCorrelationCoefficient);
        }

        void Line(string title, double[] v)
            => s.Append($"      {title}:\n        {G(v[0])}, {G(v[1])}, {G(v[2])}, {G(v[3])}, {G((v[0] + v[1] + v[2] + v[3]) / 4.0)}\n");

        // glibc shows the sign of the result of sqrt(-1).
        string G(double v) => double.IsNaN(v) ? "-nan" : CFormat.G(v, precision);
    }
}
