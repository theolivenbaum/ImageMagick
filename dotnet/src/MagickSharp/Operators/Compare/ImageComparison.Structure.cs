using System.Buffers;
using System.Globalization;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public static partial class ImageComparison
{
    /// <summary>
    /// GetSSIMSimilarity(). The Gaussian window is a product of two 1D ones, so the local sums are formed row by row
    /// and then down the columns.
    /// </summary>
    private static void StructuralSimilarity(ChannelPairs pairs, double[] result)
    {
        double radius = Option("compare:ssim-radius", 5.0), sigma = Option("compare:ssim-sigma", 1.5);
        double c1 = Math.Pow(Option("compare:ssim-k1", 0.01), 2.0), c2 = Math.Pow(Option("compare:ssim-k2", 0.03), 2.0);
        double[] window = Window(radius, sigma);
        int size = window.Length, half = size / 2, width = pairs.Width, count = pairs.Channels.Length;
        double[] totals = new double[count];
        long readable = 0;
        Lock gate = new();
        RowParallel.ForRange(pairs.Height, width * (16L + 2 * size) * Math.Max(count, 1), (from, to) =>
        {
            Image a = pairs.ImageA, b = pairs.ImageB;
            float[] rowA = ArrayPool<float>.Shared.Rent((width + size) * pairs.ChannelsA), rowB = ArrayPool<float>.Shared.Rent((width + size) * pairs.ChannelsB);
            // Per source row five sums over the window: x, y, x*x, y*y, x*y. The last 'size' rows are kept.
            double[] kept = ArrayPool<double>.Shared.Rent(size * count * 5 * width), line = ArrayPool<double>.Shared.Rent(5 * (width + size));
            float[] metaA = new float[pairs.MetaA.Length == 0 ? 0 : width + size], metaB = new float[metaA.Length];
            using RowReader? mask = pairs.IsMasked ? new(pairs) : null;
            long counted = 0;
            double[] sums = new double[count], down = ArrayPool<double>.Shared.Rent(5 * width);
            for (int y = from - half; y < to + half; y++)
            {
                VirtualPixels.CopyRow(a, -half, y, width + size, rowA);
                VirtualPixels.CopyRow(b, -half, y, width + size, rowB);
                int slot = (y + size) % size;
                for (int c = 0; c < count; c++)
                {
                    ChannelPair pair = pairs.Channels[c];
                    int n = width + size;
                    if (pair.Meta >= 0)
                    {
                        VirtualPixels.CopyRow(pairs.MetaA[pair.Meta], -half, y, n, metaA);
                        VirtualPixels.CopyRow(pairs.MetaB[pair.Meta], -half, y, n, metaB);
                    }
                    (float[] sourceA, int p, int stepA) = pair.Meta < 0 ? (rowA, pair.A, pairs.ChannelsA) : (metaA, 0, 1);
                    (float[] sourceB, int q, int stepB) = pair.Meta < 0 ? (rowB, pair.B, pairs.ChannelsB) : (metaB, 0, 1);
                    Span<double> x = line.AsSpan(0, n), z = line.AsSpan(n, n), xx = line.AsSpan(2 * n, n), zz = line.AsSpan(3 * n, n), xz = line.AsSpan(4 * n, n);
                    for (int i = 0; i < n; i++, p += stepA, q += stepB)
                    {
                        double u = Quantum.Scale * sourceA[p], v = Quantum.Scale * sourceB[q];
                        x[i] = u;
                        z[i] = v;
                        xx[i] = u * u;
                        zz[i] = v * v;
                        xz[i] = u * v;
                    }
                    for (int k = 0; k < 5; k++)
                        Slide(line.AsSpan(k * n, n), window, 1, kept.AsSpan(((slot * count + c) * 5 + k) * width, width));
                }
                if (y < from + half) continue;
                mask?.Load(y - half);
                int used = mask?.Count ?? width;
                counted += used;
                for (int c = 0; c < count; c++)
                {
                    Span<double> d = down.AsSpan(0, 5 * width);
                    d.Clear();
                    for (int v = 0; v < size; v++)
                    {
                        int source = (y - size + 1 + v + size) % size;
                        MultiplyAdd(kept.AsSpan((source * count + c) * 5 * width, 5 * width), window[v], d);
                    }
                    if (mask is not null)
                    {
                        for (int k = 0; k < 5; k++)
                        {
                            mask.Compact(d.Slice(k * width, width));
                            d.Slice(k * width, used).CopyTo(d[(k * used)..]);
                        }
                    }
                    sums[c] += Similarities(d, used, c1, c2);
                }
            }
            ArrayPool<float>.Shared.Return(rowA);
            ArrayPool<float>.Shared.Return(rowB);
            ArrayPool<double>.Shared.Return(kept);
            ArrayPool<double>.Shared.Return(line);
            ArrayPool<double>.Shared.Return(down);
            lock (gate)
            {
                for (int c = 0; c < count; c++) totals[c] += sums[c];
                readable += counted;
            }
        });
        double area = Quantum.SafeReciprocal(readable), overall = 0;
        for (int c = 0; c < count; c++) overall += result[pairs.Channels[c].A] = totals[c] * area;
        result[^1] = count > 0 ? overall / count : overall;

        double Option(string key, double fallback) => pairs.ImageA.Attributes.Artifacts.TryGetValue(key, out string? text)
            ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : fallback;
    }

    /// <summary>One axis of the normalised "gaussian:RADIUSxSIGMA" kernel.</summary>
    private static double[] Window(double radius, double sigma)
    {
        sigma = Math.Abs(sigma);
        int width = radius >= 1.0 ? (int)radius * 2 + 1 : Painter.KernelWidth(radius, sigma), half = width / 2;
        double[] w = new double[width];
        if (sigma <= Quantum.Epsilon)
        {
            w[half] = 1.0;
            return w;
        }
        for (int i = 0; i < width; i++) w[i] = Math.Exp(-(i - half) * (double)(i - half) / (2.0 * sigma * sigma));
        double sum = w.Sum();
        foreach (ref double v in w.AsSpan()) v /= sum;
        return w;
    }

    /// <summary>Weighted sums over a sliding window; the window is symmetric.</summary>
    private static void Slide(ReadOnlySpan<double> s, double[] window, int step, Span<double> d)
    {
        d.Clear();
        for (int k = 0; k < window.Length; k++) MultiplyAdd(s.Slice(k * step, d.Length), window[k], d);
    }

    private static void MultiplyAdd(ReadOnlySpan<double> s, double factor, Span<double> d)
    {
        Vector512<double> f = Vector512.Create(factor);
        for (; s.Length >= 8 && d.Length >= 8; s = s[8..], d = d[8..])
            Vector512.FusedMultiplyAdd(Vector512.Create(s), f, Vector512.Create<double>(d)).CopyTo(d);
        for (int i = 0; i < s.Length && i < d.Length; i++) d[i] += s[i] * factor;
    }

    /// <summary>Sum of the similarity index over a row, given the five windowed sums one after another.</summary>
    private static double Similarities(ReadOnlySpan<double> sums, int width, double c1, double c2)
    {
        ReadOnlySpan<double> x = sums[..width], y = sums.Slice(width, width), xx = sums.Slice(2 * width, width),
            yy = sums.Slice(3 * width, width), xy = sums.Slice(4 * width, width);
        double total = 0;
        Vector512<double> all = default, k1 = Vector512.Create(c1), k2 = Vector512.Create(c2), two = Vector512.Create(2.0);
        Vector512<double> epsilon = Vector512.Create(Quantum.Epsilon);
        int i = 0;
        for (; i + 8 <= width; i += 8)
        {
            Vector512<double> mx = Vector512.Create(x.Slice(i, 8)), my = Vector512.Create(y.Slice(i, 8));
            Vector512<double> mxx = mx * mx, myy = my * my, mxy = mx * my;
            Vector512<double> sxy = Vector512.Create(xy.Slice(i, 8)) - mxy;
            Vector512<double> spread = Vector512.Create(xx.Slice(i, 8)) - mxx + (Vector512.Create(yy.Slice(i, 8)) - myy);
            Vector512<double> below = (mxx + myy + k1) * (spread + k2);
            // MagickSafeReciprocal() saturates near zero, which only -define compare:ssim-k2=0 can reach.
            Vector512<double> magnitude = Vector512.Max(Vector512.Abs(below), epsilon);
            below = Vector512.ConditionalSelect(Vector512.LessThan(below, Vector512<double>.Zero), -magnitude, magnitude);
            all += (two * mxy + k1) * (two * sxy + k2) / below;
        }
        for (; i < width; i++)
        {
            double mxx = x[i] * x[i], myy = y[i] * y[i], mxy = x[i] * y[i];
            total += (2.0 * mxy + c1) * (2.0 * (xy[i] - mxy) + c2)
                * Quantum.SafeReciprocal((mxx + myy + c1) * (xx[i] - mxx + (yy[i] - myy) + c2));
        }
        return total + Vector512.Sum(all);
    }

    /// <summary>GetPHASESimilarity() without FFTW: Pearson correlation of the edges found by a Laplacian of Gaussian.</summary>
    private static void EdgeCorrelation(ChannelPairs pairs, double[] result)
    {
        using Image edgesA = Edges(pairs.ImageA), edgesB = Edges(pairs.ImageB);
        int width = pairs.Width, count = pairs.Channels.Length;
        double[,] totals = new double[count, 5];
        using ChannelPairs edges = new(edgesA, edgesB);
        using RowReader reader = new(edges), mask = new(pairs);
        float[] meta = new float[pairs.MetaA.Length == 0 ? 0 : width];
        long readable = 0;
        for (int y = 0; y < pairs.Height; y++)
        {
            reader.Load(y);
            mask.Load(y);
            readable += mask.Count;
            for (int c = 0; c < count; c++)
            {
                double sumA = 0, sumB = 0, squareA = 0, squareB = 0, both = 0;
                ChannelPair pair = pairs.Channels[c];
                if (pair.Meta >= 0) reader.Meta(pair, false)[..width].CopyTo(meta);
                ReadOnlySpan<float> a = pair.Meta >= 0 ? meta : reader.A, b = pair.Meta >= 0 ? reader.Meta(pair, true) : reader.B;
                (int p, int stepA) = pair.Meta >= 0 ? (0, 1) : (pair.A, edges.ChannelsA);
                (int q, int stepB) = pair.Meta >= 0 ? (0, 1) : (pair.B, edges.ChannelsB);
                for (int x = 0; x < width; x++, p += stepA, q += stepB)
                {
                    if (!mask.IsReadable(x)) continue;
                    double u = Quantum.Scale * a[p], v = Quantum.Scale * b[q];
                    sumA += u;
                    sumB += v;
                    squareA += u * u;
                    squareB += v * v;
                    both += u * v;
                }
                totals[c, 0] += sumA;
                totals[c, 1] += sumB;
                totals[c, 2] += squareA;
                totals[c, 3] += squareB;
                totals[c, 4] += both;
            }
        }
        if (readable == 0) throw new MagickException($"insufficient image data in raster `{pairs.ImageA.Attributes.FileName}'");
        double area = readable, overall = 0;
        for (int c = 0; c < count; c++)
        {
            double sumA = totals[c, 0], sumB = totals[c, 1], numerator = area * totals[c, 4] - sumA * sumB;
            double varianceA = area * totals[c, 2] - sumA * sumA, varianceB = area * totals[c, 3] - sumB * sumB, pearson;
            if (varianceA < Quantum.Epsilon && varianceB < Quantum.Epsilon) pearson = Math.Abs(sumA - sumB) < Quantum.Epsilon ? 1.0 : 0.0;
            else
            {
                double denominator = Math.Sqrt(varianceA) * Math.Sqrt(varianceB);
                pearson = denominator < Quantum.Epsilon ? 0.0 : numerator / denominator;
            }
            overall += result[pairs.Channels[c].A] = Math.Clamp(pearson, -1.0, 1.0);
        }
        result[^1] = count > 0 ? overall / count : overall;

        static Image Edges(Image image) => RunOperator(image, "-morphology", "Convolve", "LoG:0,1");
    }

    /// <summary>GetPHASHSimilarity(): distance of the perceptual hashes.</summary>
    private static void PerceptualHashes(ChannelPairs pairs, double[] result)
    {
        ImageAttributes attributes = pairs.ImageA.Attributes;
        double[,,] a = ImageMoments.PerceptualHash(pairs.ImageA), b = ImageMoments.PerceptualHash(pairs.ImageB);
        double overall = 0;
        foreach (ChannelPair pair in pairs.Channels)
        {
            // The original indexes hashes, which are stored by channel number, with sample offsets. These differ for alpha
            // outside CMYK, where a channel without content is compared.
            double difference = 0;
            int index = pair.Meta < 0 ? pair.A : pair.A + (pairs.ImageA.Masks?.Count ?? 0);
            if (index >= Math.Min(a.GetLength(0), b.GetLength(0))) continue;
            for (int j = 0; j < Math.Min(a.GetLength(1), b.GetLength(1)); j++)
                for (int k = 0; k < ImageMoments.HashCount; k++)
                {
                    double error = b[index, j, k] - a[index, j, k];
                    if (!double.IsNaN(error)) difference += error * error;
                }
            result[pair.A] = difference;
            overall += difference;
        }
        result[^1] = pairs.Channels.Length > 0 ? overall / pairs.Channels.Length : overall;
        if (Compositor.IsTrue(attributes.Artifacts.GetValueOrDefault("phash:normalize")))
            foreach (ref double v in Used(pairs, result)) v = Math.Sqrt(v / a.GetLength(1));
    }

    /// <summary>Runs an operator of another family on a copy of the image.</summary>
    internal static Image RunOperator(Image image, string name, params string[] arguments)
    {
        if (!OperatorTable.Default.TryGet(name, out OperatorTable.Entry entry))
            throw new NotSupportedException($"this metric needs the {name} operator");
        PipelineContext context = new() { Images = [image.Clone()] };
        context.Settings.ChannelMask = image.Attributes.ChannelMask;
        entry.Run(context, new OperatorArguments(name, arguments, context.Settings));
        return context.Images[0];
    }
}
