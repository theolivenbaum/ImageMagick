using System.Globalization;
using System.Text;

namespace MagickSharp.Operators;

/// <summary>
/// SegmentImage() of MagickCore/segment.c: finds the peaks of each channel's histogram at many scales, takes the stable ones
/// as ranges, and reduces the image to the mean colours of the well filled combinations of ranges.
/// </summary>
internal static class Segmentation
{
    private const int Margin = 3, TreeLength = 600, Bins = 256;
    private const double WeightingExponent = 2.5;

    private readonly record struct Extent(int Left, int Right);

    private sealed class Cluster
    {
        public Extent Red, Green, Blue;
        public double CenterRed, CenterGreen, CenterBlue;
        public long Count;

        public bool Contains(int r, int g, int b) => In(Red, r) && In(Green, g) && In(Blue, b);
        private static bool In(Extent e, int v) => v >= e.Left - Margin && v <= e.Right + Margin;
    }

    /// <param name="clusterThreshold">The least share of the pixels, in percent, that makes a cluster.</param>
    /// <param name="smoothing">Second derivatives of the histogram below this count as flat.</param>
    /// <param name="report">Receives statistics when not null.</param>
    public static void Apply(Image image, double clusterThreshold, double smoothing, TextWriter? report)
    {
        int width = image.Width, n = image.Channels, green = image.ColorChannels > 1 ? 1 : 0, blue = 2 * green;
        long[][] histograms = [new long[Bins], new long[Bins], new long[Bins]];
        Lock gate = new();
        RowParallel.ForRange(image.Height, width * 6L, (from, to) =>
        {
            long[][] own = [new long[Bins], new long[Bins], new long[Bins]];
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> p = image.Row(y);
                for (int i = 0; i < p.Length; i += n)
                {
                    own[0][Quantum.ToByte(p[i])]++;
                    own[1][Quantum.ToByte(p[i + green])]++;
                    own[2][Quantum.ToByte(p[i + blue])]++;
                }
            }
            lock (gate)
                for (int c = 0; c < 3; c++)
                    for (int i = 0; i < Bins; i++) histograms[c][i] += own[c][i];
        });
        double smooth = smoothing == 0.0 ? 1.0 : smoothing;
        Extent[] reds = Regions(Extrema(histograms[0], smooth)), greens = Regions(Extrema(histograms[1], smooth));
        Extent[] blues = Regions(Extrema(histograms[2], smooth));
        List<Cluster> clusters = Collect(image, reds, greens, blues, green, blue, out long counted);
        double least = counted * clusterThreshold / 100.0;
        clusters.RemoveAll(c => c.Count == 0 || c.Count < least);
        if (clusters.Count == 0) clusters.Add(new());
        foreach (Cluster c in clusters)
        {
            if (c.Count == 0) continue;
            c.CenterRed /= c.Count;
            c.CenterGreen /= c.Count;
            c.CenterBlue /= c.Count;
        }
        if (report is not null) Print(report, clusters, clusterThreshold);
        if (clusters.Count > 256) throw new MagickException("-segment: too many clusters");
        Classify(image, clusters, green, blue);
    }

    /// <summary>Counts pixels per combination of ranges; each goes to the first range, widened by a margin, that holds it.</summary>
    private static List<Cluster> Collect(Image image, Extent[] reds, Extent[] greens, Extent[] blues, int green, int blue, out long counted)
    {
        int n = image.Channels;
        // Without any range in one channel there is a single cluster with whatever ranges were found last.
        if (reds.Length == 0 || greens.Length == 0 || blues.Length == 0)
        {
            Cluster only = new()
            {
                Red = new(0, 255),
                Green = reds.Length == 0 ? default : new(0, 255),
                Blue = reds.Length == 0 || greens.Length == 0 ? default : new(0, 255),
            };
            (reds, greens, blues) = ([only.Red], [only.Green], [only.Blue]);
        }
        byte[] r = Lookup(reds), g = Lookup(greens), b = Lookup(blues);
        int size = reds.Length * greens.Length * blues.Length;
        (long Count, long Red, long Green, long Blue)[] totals = new (long, long, long, long)[size];
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Width * 6L, (from, to) =>
        {
            var own = new (long Count, long Red, long Green, long Blue)[size];
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> p = image.Row(y);
                for (int i = 0; i < p.Length; i += n)
                {
                    byte pr = Quantum.ToByte(p[i]), pg = Quantum.ToByte(p[i + green]), pb = Quantum.ToByte(p[i + blue]);
                    int ir = r[pr], ig = g[pg], ib = b[pb];
                    if (ir == 255 || ig == 255 || ib == 255) continue;
                    ref (long Count, long Red, long Green, long Blue) t = ref own[(ir * greens.Length + ig) * blues.Length + ib];
                    t.Count++;
                    t.Red += pr;
                    t.Green += pg;
                    t.Blue += pb;
                }
            }
            lock (gate)
                for (int i = 0; i < size; i++)
                    totals[i] = (totals[i].Count + own[i].Count, totals[i].Red + own[i].Red, totals[i].Green + own[i].Green, totals[i].Blue + own[i].Blue);
        });
        counted = 0;
        List<Cluster> clusters = [];
        for (int i = 0; i < size; i++)
        {
            (long count, long sr, long sg, long sb) = totals[i];
            counted += count;
            if (count == 0) continue;
            int j = i / blues.Length;
            clusters.Add(new()
            {
                Red = reds[j / greens.Length], Green = greens[j % greens.Length], Blue = blues[i % blues.Length],
                Count = count, CenterRed = sr, CenterGreen = sg, CenterBlue = sb,
            });
        }
        return clusters;
    }

    /// <summary>The first range that holds each value, or 255. There are fewer ranges than that: each has two borders.</summary>
    private static byte[] Lookup(Extent[] extents)
    {
        byte[] table = new byte[Bins];
        for (int v = 0; v < Bins; v++)
        {
            int i = Array.FindIndex(extents, e => v >= e.Left - Margin && v <= e.Right + Margin);
            table[v] = (byte)(i < 0 ? 255 : i);
        }
        return table;
    }

    /// <summary>
    /// Gives each pixel the first cluster whose ranges hold it, else the one with the largest fuzzy c-means membership, which
    /// is the one with the nearest colour.
    /// </summary>
    private static void Classify(Image image, List<Cluster> clusters, int green, int blue)
    {
        if (image.IsMasked)
        {
            using Image copy = image.Clone();
            copy.DropMasks();
            Classify(copy, clusters, green, blue);
            image.Rewrite(); // the pass that stores the indexes
            image.Overwrite(copy);
            (image.Attributes.StorageClass, image.Attributes.Colormap) = (StorageClass.Pseudo, copy.Attributes.Colormap);
            return;
        }
        int n = image.Channels;
        PixelColor[] map = new PixelColor[clusters.Count];
        (int R, int G, int B)[] centers = new (int, int, int)[map.Length];
        for (int i = 0; i < map.Length; i++)
        {
            Cluster c = clusters[i];
            centers[i] = ((byte)(c.CenterRed + 0.5), (byte)(c.CenterGreen + 0.5), (byte)(c.CenterBlue + 0.5));
            map[i] = new(centers[i].R * 257.0, centers[i].G * 257.0, centers[i].B * 257.0, Colorspace: image.Colorspace, HasAlpha: image.HasAlpha);
        }
        _ = image.MutablePixels;
        RowParallel.ForRange(image.Height, image.Width * 12L, (from, to) =>
        {
            // Direct-mapped cache from colour to cluster: colour + 1 in the upper bits.
            const int CacheBits = 12;
            Span<long> cache = stackalloc long[1 << CacheBits];
            cache.Clear();
            for (int y = from; y < to; y++)
            {
                Span<float> p = image.MutableRow(y);
                for (int i = 0; i < p.Length; i += n)
                {
                    int r = Quantum.ToByte(p[i]), g = Quantum.ToByte(p[i + green]), b = Quantum.ToByte(p[i + blue]);
                    int key = r << 16 | g << 8 | b;
                    ref long entry = ref cache[(int)((uint)(key * unchecked((int)0x9E3779B1)) >> 32 - CacheBits)];
                    if (entry >> 9 != key + 1) entry = (long)(key + 1) << 9 | (uint)Find(clusters, centers, r, g, b);
                    ref readonly PixelColor c = ref map[(int)(entry & 0x1FF)];
                    if (green == 0) p[i] = (float)c.Blue;
                    else (p[i], p[i + 1], p[i + 2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
                    if (image.ColorChannels == 4) p[i + 3] = 0f;
                    if (image.HasAlpha) p[i + image.ColorChannels] = Quantum.Opaque;
                }
            }
        });
        (image.Attributes.StorageClass, image.Attributes.Colormap) = (StorageClass.Pseudo, map);
    }

    private static int Find(List<Cluster> clusters, (int R, int G, int B)[] centers, int r, int g, int b)
    {
        for (int i = 0; i < clusters.Count; i++) if (clusters[i].Contains(r, g, b)) return i;
        int best = 0, least = int.MaxValue;
        for (int i = 0; i < centers.Length; i++)
        {
            int dr = r - centers[i].R, dg = g - centers[i].G, db = b - centers[i].B, d = dr * dr + dg * dg + db * db;
            if (d < least) (best, least) = (i, d);
        }
        return best;
    }

    private static void Print(TextWriter output, List<Cluster> clusters, double threshold)
    {
        StringBuilder s = new();
        s.Append("Fuzzy C-means Statistics\n===================\n\n");
        s.Append($"\tCluster Threshold = {CFormat.G(threshold)}\n\tWeighting Exponent = {CFormat.G(WeightingExponent)}\n");
        s.Append(CultureInfo.InvariantCulture, $"\tTotal Number of Clusters = {clusters.Count}\n\n");
        s.Append("\n\nNumber of Vectors Per Cluster\n=============================\n\n");
        for (int i = 0; i < clusters.Count; i++) s.Append(CultureInfo.InvariantCulture, $"Cluster #{i} = {clusters[i].Count}\n");
        s.Append("\n\n\nCluster Extents:        (Vector Size: 3)\n================");
        for (int i = 0; i < clusters.Count; i++)
        {
            (Extent r, Extent g, Extent b) = (clusters[i].Red, clusters[i].Green, clusters[i].Blue);
            s.Append(CultureInfo.InvariantCulture, $"\n\nCluster #{i}\n\n{r.Left}-{r.Right}  {g.Left}-{g.Right}  {b.Left}-{b.Right}\n");
        }
        s.Append("\n\n\nCluster Center Values:        (Vector Size: 3)\n=====================");
        for (int i = 0; i < clusters.Count; i++)
        {
            Cluster c = clusters[i];
            s.Append(CultureInfo.InvariantCulture, $"\n\nCluster #{i}\n\n{CFormat.G(c.CenterRed)}  {CFormat.G(c.CenterGreen)}  {CFormat.G(c.CenterBlue)}\n");
        }
        output.Write(s.Append('\n'));
    }

    /// <summary>DefineRegion(): the stretches that start with a peak and end before a valley.</summary>
    private static Extent[] Regions(int[] extrema)
    {
        List<Extent> regions = [];
        for (int i = 0; ;)
        {
            while (i < Bins && extrema[i] <= 0) i++;
            if (i >= Bins) return [.. regions];
            int left = i;
            while (i < Bins && extrema[i] >= 0) i++;
            regions.Add(new(left, i - 1));
        }
    }

    private sealed class Scale
    {
        public double Tau;
        public readonly double[] Histogram = new double[Bins];
        public readonly int[] Crossings = new int[Bins];
    }

    /// <summary>A stretch of the histogram between zero crossings that exists down to scale <see cref="Tau"/>.</summary>
    private sealed class Interval
    {
        public double Tau, MeanStability, Stability;
        public int Left, Right;
        public Interval? Sibling, Child;
    }

    /// <summary>OptimalTau(): positive values mark peaks and negative ones valleys, over the most stable intervals.</summary>
    private static int[] Extrema(long[] histogram, double smoothing)
    {
        const double MaxTau = 5.2f, MinTau = 0.2, Step = 0.5f;
        List<Scale> scales = [];
        double[] first = new double[Bins], second = new double[Bins];
        for (double tau = MaxTau; tau >= MinTau; tau -= Step) Add(tau);
        Add(0.0);
        Consolidate(scales);
        foreach (Scale s in scales)
        {
            int j = 0;
            while (j < 255 && s.Crossings[j] == 0) j++;
            s.Crossings[0] = -s.Crossings[j];
            j = 255;
            while (j > 0 && s.Crossings[j] == 0) j--;
            s.Crossings[255] = -s.Crossings[j];
        }
        Interval root = Tree(scales);
        List<Interval> active = [];
        Activate(active, root.Child);
        int[] extrema = new int[Bins];
        foreach (Interval node in active)
        {
            int k = 0;
            for (int j = 0; j < scales.Count; j++) if (scales[j].Tau == node.Tau) k = j;
            double[] h = scales[k].Histogram;
            bool peak = scales[k].Crossings[node.Right] == -1;
            int index = node.Left;
            for (int x = node.Left; x <= node.Right; x++) if (peak ? h[x] > h[index] : h[x] < h[index]) index = x;
            if (index == 0) index = 256;
            extrema.AsSpan(node.Left, node.Right - node.Left + 1).Fill(peak ? index : -index);
        }
        return extrema;

        void Add(double tau)
        {
            Scale s = new() { Tau = tau };
            Smooth(histogram, tau, s.Histogram);
            Differentiate(s.Histogram, first);
            Differentiate(first, second);
            Cross(second, smoothing, s.Crossings);
            scales.Add(s);
        }
    }

    /// <summary>ScaleSpace(): convolution with a Gaussian.</summary>
    private static void Smooth(long[] histogram, double tau, double[] result)
    {
        if (tau <= 0.0)
        {
            for (int x = 0; x < Bins; x++) result[x] = histogram[x];
            return;
        }
        double alpha = Quantum.SafeReciprocal(tau * Math.Sqrt(2.0 * Math.PI)), beta = -1.0 * Quantum.SafeReciprocal(2.0 * tau * tau);
        double[] gamma = new double[Bins];
        for (int x = 0; x < Bins; x++)
        {
            gamma[x] = Math.Exp(beta * x * x);
            if (gamma[x] < Quantum.Epsilon) break;
        }
        for (int x = 0; x < Bins; x++)
        {
            double sum = 0.0;
            for (int u = 0; u < Bins; u++) sum = Math.FusedMultiplyAdd(histogram[u], gamma[Math.Abs(x - u)], sum);
            result[x] = alpha * sum;
        }
    }

    private static void Differentiate(double[] h, double[] d)
    {
        const int N = 255;
        d[0] = -1.5 * h[0] + 2.0 * h[1] - 0.5 * h[2];
        d[N] = 0.5 * h[N - 2] - 2.0 * h[N - 1] + 1.5 * h[N];
        for (int i = 1; i < N; i++) d[i] = (h[i + 1] - h[i - 1]) / 2.0;
    }

    /// <summary>ZeroCrossHistogram(): 1 where the curvature turns positive, -1 where it turns negative.</summary>
    private static void Cross(double[] curvature, double smoothing, int[] crossings)
    {
        int parity = 0;
        for (int i = 0; i < Bins; i++)
        {
            double c = curvature[i] < smoothing && curvature[i] >= -smoothing ? 0.0 : curvature[i];
            crossings[i] = 0;
            if (c < 0.0)
            {
                if (parity > 0) crossings[i] = -1;
                parity = 1;
            }
            else if (c > 0.0)
            {
                if (parity < 0) crossings[i] = 1;
                parity = -1;
            }
        }
    }

    /// <summary>ConsolidateCrossings(): moves the crossings of coarse scales to those of the next finer one.</summary>
    private static void Consolidate(List<Scale> scales)
    {
        for (int i = scales.Count - 2; i >= 0; i--)
        {
            int[] own = scales[i].Crossings, finer = scales[i + 1].Crossings;
            for (int j = 0; j < Bins; j++)
            {
                if (own[j] == 0) continue;
                int k = j - 1;
                while (k > 0 && finer[k] == 0) k--;
                int left = Math.Max(k, 0), center = j;
                for (k = j + 1; k < 255 && finer[k] == 0;) k++;
                int right = Math.Min(k, 255);
                for (k = j - 1; k >= 0 && own[k] == 0;) k--;
                if (k < 0) k = 0;
                int correct = finer[j] != 0 && Even(center) ? center : Even(left) ? left : Even(right) ? right : -1;
                int value = own[j];
                own[j] = 0;
                if (correct != -1) own[correct] = value;

                bool Even(int end)
                {
                    int count = 0;
                    for (int l = k + 1; l < end; l++) if (finer[l] != 0) count++;
                    return count % 2 == 0 && end != k;
                }
            }
        }
    }

    /// <summary>InitializeIntervalTree(): splits the leaves at the crossings of each scale, coarse to fine.</summary>
    private static Interval Tree(List<Scale> scales)
    {
        Interval root = new() { Right = 255 };
        List<Interval> leaves = [];
        foreach (Scale scale in scales)
        {
            leaves.Clear();
            Leaves(leaves, root);
            foreach (Interval head in leaves)
            {
                int left = head.Left;
                Interval node = head;
                for (int k = head.Left + 1; k < head.Right; k++)
                {
                    if (scale.Crossings[k] == 0) continue;
                    Interval next = new() { Tau = scale.Tau, Left = left, Right = k };
                    if (node == head) head.Child = next;
                    else node.Sibling = next;
                    node = next;
                    left = k;
                }
                if (left != head.Left) node.Sibling = new() { Tau = scale.Tau, Left = left, Right = head.Right };
            }
        }
        Stabilise(root.Child);
        return root;
    }

    // At most 256 siblings and 12 levels, so recursion is shallow.
    private static void Leaves(List<Interval> list, Interval? node)
    {
        for (; node is not null; node = node.Child)
        {
            if (node.Child is null && list.Count < TreeLength) list.Add(node);
            Leaves(list, node.Sibling);
        }
    }

    /// <summary>Stability() and MeanStability().</summary>
    private static void Stabilise(Interval? node)
    {
        for (; node is not null; node = node.Sibling)
        {
            Stabilise(node.Child);
            if (node.Child is null) continue;
            node.Stability = node.Tau - node.Child.Tau;
            double sum = 0.0;
            int count = 0;
            for (Interval? c = node.Child; c is not null; c = c.Sibling, count++) sum += c.Stability;
            node.MeanStability = sum / count;
        }
    }

    private static void Activate(List<Interval> list, Interval? node)
    {
        if (node is null) return;
        if (node.Stability >= node.MeanStability)
        {
            if (list.Count < TreeLength) list.Add(node);
            Activate(list, node.Sibling);
        }
        else
        {
            Activate(list, node.Sibling);
            Activate(list, node.Child);
        }
    }
}
