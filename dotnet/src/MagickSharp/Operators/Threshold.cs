using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterThreshold(OperatorTable table)
    {
        table.Each("-threshold", 1, static (image, args) => Thresholds.Bilevel(image, OptionParser.NumberOrPercent(args[0], Quantum.Range + 1.0)));
        table.Each("+threshold", 0, static (image, _) => Thresholds.Bilevel(image, Quantum.Range / 2.0));
        table.Each("-black-threshold", 1, static (image, args) => Thresholds.Black(image, args[0]));
        table.Each("-white-threshold", 1, static (image, args) => Thresholds.White(image, args[0]));
        table.Each("-range-threshold", 1, static (image, args) =>
        {
            GeometryInfo g = Parse(args[0], out GeometryFlags flags);
            double lowWhite = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho;
            double highWhite = (flags & GeometryFlags.Xi) != 0 ? g.Xi : lowWhite;
            double highBlack = (flags & GeometryFlags.Psi) != 0 ? g.Psi : highWhite;
            double unit = args[0].Contains('%') ? 0.01 * Quantum.Range : 1.0;
            Thresholds.Range(image, g.Rho * unit, lowWhite * unit, highWhite * unit, highBlack * unit);
        });
        table.Each("-lat", 1, static (image, args) =>
        {
            GeometryInfo g = Parse(args[0], out GeometryFlags flags);
            Thresholds.Adaptive(image, (int)g.Rho, (flags & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : 1,
                (flags & GeometryFlags.Percent) != 0 ? Quantum.Range * g.Xi / 100.0 : g.Xi);
        });
        table.Each("-auto-threshold", 1, static (image, args) => Thresholds.Auto(image, OptionParser.Enum<AutoThresholdMethod>(args[0])));
        table.Each("-ordered-dither", 1, static (image, args) => Thresholds.OrderedDither(image, args[0]));
        table.Each("-color-threshold", 1, static (image, args) => ColorRange(image, args[0]));
        table.Each("-perceptible", 1, static (image, args) => Thresholds.Perceptible(image, OptionParser.Number(args[0])));
        table.Each("-clamp", 0, static (image, _) => Thresholds.Clamp(image));
    }

    /// <summary>GetColorRange(): "start-stop", defaulting to white and black.</summary>
    private static void ColorRange(Image image, string text)
    {
        int dash = 0;
        for (int depth = 0; dash < text.Length && (depth > 0 || text[dash] != '-'); dash++)
            depth += text[dash] switch { '(' => 1, ')' => -1, _ => 0 };
        string start = text.Length == 0 ? "white" : text[..dash], stop = dash < text.Length ? text[(dash + 1)..] : "black";
        Thresholds.ColorRange(image, ColorParser.Parse(start), ColorParser.Parse(stop));
    }
}

public enum AutoThresholdMethod { Undefined, Kapur, OTSU, Triangle }

/// <summary>Port of MagickCore/threshold.c.</summary>
public static class Thresholds
{
    /// <summary>BilevelImage(): black up to the threshold, white above.</summary>
    public static void Bilevel(Image image, double threshold)
    {
        if (!image.IsGray) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Run(image, new BilevelRule(threshold));
    }

    /// <summary>BlackThresholdImage(): blackens what lies below a per-channel threshold.</summary>
    public static void Black(Image image, string thresholds)
    {
        if (image.IsGray) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Run(image, new BlackRule(ParseThresholds(image, thresholds)));
    }

    /// <summary>WhiteThresholdImage(): whitens what lies above a per-channel threshold.</summary>
    public static void White(Image image, string thresholds)
    {
        if (image.IsGray) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Run(image, new WhiteRule(ParseThresholds(image, thresholds)));
    }

    /// <summary>RangeThresholdImage(): white between two levels, with a ramp on either side.</summary>
    public static void Range(Image image, double lowBlack, double lowWhite, double highWhite, double highBlack)
    {
        if (image.IsGray) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Run(image, new RangeRule(lowBlack, lowWhite, highWhite, highBlack));
    }

    /// <summary>PerceptibleImage(): keeps samples at least epsilon away from zero.</summary>
    public static void Perceptible(Image image, double epsilon)
    {
        if (!Colormaps.Apply(image, Run, null, syncs: true)) Run(image);

        void Run(Image image) => PointMap.ApplyDouble(image, new PerceptibleSample(epsilon));
    }

    /// <summary>ClampImage().</summary>
    public static void Clamp(Image image)
    {
        if (!Colormaps.Apply(image, static map =>
            {
                // All of the colormap, whatever -channel says.
                map.Attributes.ChannelMask = ChannelMask.All;
                map.Attributes.AlphaTrait = AlphaTrait.Blend;
                Run(map);
            }, null, syncs: true)) Run(image);

        static void Run(Image image) => PointMap.ApplyDouble(image, default(ClampSample));
    }

    /// <summary>
    /// Red, green, blue, black, alpha thresholds. Later numbers override the first; without its own number alpha stays at
    /// 100 (which is a level, not a percentage, unless a percent sign was given).
    /// </summary>
    private static double[] ParseThresholds(Image image, string text)
    {
        GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
        // Meta channels have no threshold in a PixelInfo and get 0.
        double[] t = [g.Rho, g.Rho, g.Rho, g.Rho, 100.0, 0.0];
        if ((f & GeometryFlags.Sigma) != 0) t[1] = g.Sigma;
        if ((f & GeometryFlags.Xi) != 0) t[2] = g.Xi;
        if ((f & GeometryFlags.Psi) != 0) t[4] = g.Psi;
        if (image.Colorspace == Colorspace.CMYK)
        {
            if ((f & GeometryFlags.Psi) != 0) t[3] = g.Psi;
            if ((f & GeometryFlags.Chi) != 0) t[4] = g.Chi;
        }
        if ((f & GeometryFlags.Percent) != 0)
            for (int i = 0; i < t.Length; i++) t[i] *= Quantum.Range / 100.0;
        return t;
    }

    // ---- rules: the new sample from the old one and the level it is judged by

    private interface IRule
    {
        V Invoke(V sample, V level, int channel);
    }

    /// <summary>With the default channel mask a pixel is judged by its intensity, otherwise each sample by itself.</summary>
    private static void Run<TRule>(Image image, TRule rule) where TRule : struct, IRule
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        bool shared = image.Attributes.ChannelMask == ChannelMask.Default;
        if (image.MetaChannels > 0)
            MetaPlanes.UpdateRows(image, (_, y, row) =>
            {
                double[] levels = ArrayPool<double>.Shared.Rent(row.Length);
                if (shared) FilterIntensity.Row(image, y, levels);
                for (int x = 0; x < row.Length; x++)
                    row[x] = Quantum.FromDouble(rule.Invoke(Vector512.Create((double)row[x]), Vector512.Create(shared ? levels[x] : row[x]), 5)[0]);
                ArrayPool<double>.Shared.Return(levels);
            });
        if (shared && (image.Channels > 1 || image.MetaChannels > 0))
        {
            // The luma methods read plain samples unless the colorspace is linear; that common case skips the gamma tests.
            PixelMap.Apply(image, new SharedKernel<TRule>(rule, IntensityKernel.For(image), new(update, image)), 3);
        }
        else if (image.Channels == 1) PointMap.ApplyDouble(image, new SampleRule<TRule>(rule));
        else PixelMap.Apply(image, new SeparateKernel<TRule>(rule, new(update, image)), 2);
    }

    private readonly struct SampleRule<TRule>(TRule rule) : IDoubleOperation where TRule : struct, IRule
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => rule.Invoke(sample, sample, 0);
    }

    private readonly struct SharedKernel<TRule>(TRule rule, IntensityKernel intensity, LaneMask mask) : IPixelKernel
        where TRule : struct, IRule
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V level = r, y = g, z = b;
            intensity.Invoke(ref level, ref y, ref z, ref k, ref a);
            r = Select(mask.Red, rule.Invoke(r, level, 0), r);
            g = Select(mask.Green, rule.Invoke(g, level, 1), g);
            b = Select(mask.Blue, rule.Invoke(b, level, 2), b);
            k = Select(mask.Black, rule.Invoke(k, level, 3), k);
            a = Select(mask.Alpha, rule.Invoke(a, level, 4), a);
        }
    }

    private readonly struct SeparateKernel<TRule>(TRule rule, LaneMask mask) : IPixelKernel where TRule : struct, IRule
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            r = Select(mask.Red, rule.Invoke(r, r, 0), r);
            g = Select(mask.Green, rule.Invoke(g, g, 1), g);
            b = Select(mask.Blue, rule.Invoke(b, b, 2), b);
            k = Select(mask.Black, rule.Invoke(k, k, 3), k);
            a = Select(mask.Alpha, rule.Invoke(a, a, 4), a);
        }
    }

    private readonly struct BilevelRule(double threshold) : IRule
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample, V level, int channel)
            => Vector512.AndNot(Vector512.Create(65535.0), Vector512.LessThanOrEqual(level, Vector512.Create(threshold)));
    }

    private readonly struct BlackRule(double[] thresholds) : IRule
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample, V level, int channel)
            => Vector512.AndNot(sample, Vector512.LessThan(level, Vector512.Create(thresholds[channel])));
    }

    private readonly struct WhiteRule(double[] thresholds) : IRule
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample, V level, int channel)
            => Select(Vector512.GreaterThan(level, Vector512.Create(thresholds[channel])), Vector512.Create(65535.0), sample);
    }

    private readonly struct RangeRule(double lowBlack, double lowWhite, double highWhite, double highBlack) : IRule
    {
        private readonly double _up = 65535.0 * Quantum.SafeReciprocal(lowWhite - lowBlack);
        private readonly double _down = 65535.0 * Quantum.SafeReciprocal(highBlack - highWhite);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample, V level, int channel)
        {
            V lb = Vector512.Create(lowBlack), lw = Vector512.Create(lowWhite), hw = Vector512.Create(highWhite), hb = Vector512.Create(highBlack);
            // Evaluated from the last test to the first, so that earlier tests win.
            V r = Vector512.GreaterThan(level, hw) & Vector512.LessThanOrEqual(level, hb) & ((hb - level) * _down);
            r = Select(Vector512.GreaterThanOrEqual(level, lw) & Vector512.LessThanOrEqual(level, hw), Vector512.Create(65535.0), r);
            r = Select(Vector512.LessThan(level, lw), (level - lb) * _up, r);
            return Vector512.AndNot(r, Vector512.LessThan(level, lb));
        }
    }

    private readonly struct PerceptibleSample(double epsilon) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V limit = Vector512.Create(epsilon), negative = Vector512.LessThan(sample, V.Zero);
            return Select(Vector512.GreaterThanOrEqual(Vector512.Abs(sample), limit), sample, Select(negative, -limit, limit));
        }
    }

    private readonly struct ClampSample : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => ClampPixel(sample);
    }

    // ---- local and automatic thresholds

    /// <summary>AdaptiveThresholdImage() (-lat): white where a sample exceeds the mean of its neighbourhood plus a bias.</summary>
    public static void Adaptive(Image image, int width, int height, double bias)
    {
        if (width <= 0 || height <= 0) return;
        if (MetaPlanes.Split(image, plane => Adaptive(plane, width, height, bias))) return;
        int n = image.Channels, bits = PointMap.UpdateBits(image);
        double area = (double)width * height;
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, (long)image.Stride * 6 + (long)width * n, (from, to) =>
        {
            // Column sums over the window's rows, updated from row to row; a running sum slides along them. Sums of
            // 24-bit samples stay exact in doubles, so the order of additions does not matter.
            int columns = image.Width + width, stride = columns * n;
            double[] sums = ArrayPool<double>.Shared.Rent(stride);
            float[] scratch = ArrayPool<float>.Shared.Rent(stride);
            Span<double> columnSums = sums.AsSpan(0, stride);
            Span<float> row = scratch.AsSpan(0, stride);
            int left = -(width / 2), top = height / 2;
            bool random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
            for (int y = from; y < to; y++)
            {
                if (y == from || random) // random pixels differ from one window to the next
                {
                    columnSums.Clear();
                    for (int v = 0; v < height; v++)
                    {
                        VirtualPixels.CopyRow(image, left, y - top + v, columns, row);
                        AddRow(columnSums, row, 1.0);
                    }
                }
                else
                {
                    VirtualPixels.CopyRow(image, left, y - 1 - top, columns, row);
                    AddRow(columnSums, row, -1.0);
                    VirtualPixels.CopyRow(image, left, y - 1 - top + height, columns, row);
                    AddRow(columnSums, row, 1.0);
                }
                ReadOnlySpan<float> p = image.Row(y);
                Span<float> q = result.MutableRow(y);
                for (int c = 0; c < n; c++)
                {
                    if ((bits >> c & 1) == 0)
                    {
                        for (int i = c; i < q.Length; i += n) q[i] = p[i];
                        continue;
                    }
                    double sum = 0.0;
                    for (int u = 0; u < width; u++) sum += columnSums[u * n + c];
                    ReadOnlySpan<double> entering = columnSums[(width * n)..];
                    for (int i = c; i < q.Length && i < p.Length && i < entering.Length; i += n)
                    {
                        q[i] = p[i] <= sum / area + bias ? 0f : Quantum.Range;
                        sum = sum - columnSums[i] + entering[i];
                    }
                }
            }
            ArrayPool<double>.Shared.Return(sums);
            ArrayPool<float>.Shared.Return(scratch);
        });
        image.ReplacePixels(result);
    }

    private static void AddRow(Span<double> sums, ReadOnlySpan<float> row, double sign)
    {
        while (row.Length >= F.Count)
        {
            (V a, V b) = Vector512.Widen(Vector512.Create(row));
            Fma(a, sign, Vector512.Create<double>(sums)).CopyTo(sums);
            Fma(b, sign, Vector512.Create<double>(sums[V.Count..])).CopyTo(sums[V.Count..]);
            row = row[F.Count..];
            sums = sums[F.Count..];
        }
        for (int i = 0; i < row.Length; i++) sums[i] += sign * row[i];
    }

    /// <summary>AutoThresholdImage(): a bilevel threshold found from the 256-bin intensity histogram.</summary>
    public static void Auto(Image image, AutoThresholdMethod method)
    {
        uint[] counts = HistogramOperations.IntensityHistogram256(image);
        ImageTypes.SetDirect(image);
        double total = 0.0;
        foreach (uint c in counts) total += c;
        double gamma = Quantum.SafeReciprocal(total);
        double[] histogram = Array.ConvertAll(counts, c => gamma * c);
        int threshold = method switch
        {
            AutoThresholdMethod.Kapur => Kapur(histogram),
            AutoThresholdMethod.Triangle => Triangle(histogram),
            _ => Otsu(histogram),
        };
        double percent = 100.0 * threshold / 255.0;
        image.Attributes.Properties["auto-threshold:threshold"] = PercentText(percent);
        Bilevel(image, 65535.0 * percent / 100.0);
    }

    private static string PercentText(double percent) => percent.ToString("G6", System.Globalization.CultureInfo.InvariantCulture) + "%";

    /// <summary>The split with the largest summed entropy of both sides.</summary>
    private static int Kapur(double[] histogram)
    {
        double best = 0.0, cumulative = 0.0;
        int threshold = 0;
        for (int j = 0; j < 256; j++)
        {
            cumulative += histogram[j];
            double entropy = Entropy(histogram.AsSpan(0, j + 1), cumulative) + Entropy(histogram.AsSpan(j + 1), 1.0 - cumulative);
            if (j > 0 && !(entropy > best)) continue;
            (best, threshold) = (entropy, j);
        }
        return threshold;

        static double Entropy(ReadOnlySpan<double> bins, double total)
        {
            const double tiny = 2.2250738585072014e-308;
            if (!(total > tiny)) return 0.0;
            double entropy = 0.0;
            foreach (double h in bins)
                if (h > tiny) entropy -= h / total * Math.Log(h / total);
            return entropy;
        }
    }

    /// <summary>The split with the largest variance between both sides.</summary>
    private static int Otsu(double[] histogram)
    {
        double[] omega = new double[256], mean = new double[256];
        omega[0] = histogram[0];
        for (int i = 1; i < 256; i++)
        {
            omega[i] = omega[i - 1] + histogram[i];
            mean[i] = mean[i - 1] + i * histogram[i];
        }
        double best = 0.0;
        int threshold = 0;
        for (int i = 0; i < 255; i++)
        {
            if (omega[i] is 0.0 or 1.0) continue;
            double d = mean[255] * omega[i] - mean[i], sigma = d * d / (omega[i] * (1.0 - omega[i]));
            if (sigma > best) (best, threshold) = (sigma, i);
        }
        return threshold;
    }

    /// <summary>The bin farthest from the line between the peak and the longer tail's end.</summary>
    private static int Triangle(double[] histogram)
    {
        int start = Math.Max(Array.FindIndex(histogram, h => h > 0.0), 0), end = Math.Max(Array.FindLastIndex(histogram, h => h > 0.0), 0);
        int peak = 0;
        double count = 0.0;
        for (int i = 0; i < 256; i++)
            if (histogram[i] > count) (peak, count) = (i, histogram[i]);
        double x2 = peak - start >= end - peak ? start : end;
        double a = histogram[peak], b = x2 - peak, c = -1.0 * (a * peak + b * histogram[peak]);
        double scale = Quantum.SafeReciprocal(Math.Sqrt(a * a + b * b)), best = 0.0;
        int threshold = 0;
        if (x2 == start)
        {
            for (int i = start; i < peak; i++) Consider(i, 1.0);
        }
        else
        {
            for (int i = end; i > peak; i--) Consider(i, -1.0);
        }
        return threshold;

        void Consider(int i, double side)
        {
            double distance = side * (scale * (a * i + b * histogram[i] + c));
            if (distance > best && distance > 0.0) (best, threshold) = (distance, i);
        }
    }

    // ---- dithering and colour ranges

    /// <summary>OrderedDitherImage(): "map[,levels...]".</summary>
    public static void OrderedDither(Image image, string text)
    {
        text = text.TrimStart(' ', '\t', '\n', ',');
        int end = text.IndexOfAny([' ', '\t', '\n', ',']);
        ThresholdMap map = ThresholdMap.Find(end < 0 ? text : text[..end]);
        double[] levels = new double[64];
        levels.AsSpan().Fill(2.0);
        int comma = text.IndexOf(',');
        if (comma >= 0 && comma + 1 < text.Length && char.IsAsciiDigit(text[comma + 1]))
        {
            // The first number fills every channel; the following ones then start over at the first channel.
            string[] numbers = text[(comma + 1)..].Split(',', ' ');
            Array.Fill(levels, OptionParser.Number(numbers[0]));
            for (int i = 1; i < numbers.Length && i <= levels.Length; i++) levels[i - 1] = OptionParser.Number(numbers[i]);
        }
        for (int i = 0; i < levels.Length; i++)
            if (Math.Abs(levels[i]) >= 1.0) levels[i] -= 1.0;

        int n = image.Channels, bits = PointMap.UpdateBits(image), k = 0;
        // Levels go to the selected channels in turn.
        double[] channelLevels = new double[n];
        for (int c = 0; c < n; c++)
        {
            if ((bits >> c & 1) == 0) continue;
            channelLevels[c] = levels[k++];
            if (Math.Abs(channelLevels[c]) < Quantum.Epsilon) bits &= ~(1 << c);
        }
        if (bits != 0) OrderedDither(image, map, channelLevels, bits);
        else image.Rewrite();
        if (image.MetaChannels > 0)
            MetaPlanes.Update(image, plane =>
            {
                double level = levels[k++];
                if (Math.Abs(level) >= Quantum.Epsilon) OrderedDither(plane, map, [level], 1);
            });
    }

    private static void OrderedDither(Image image, ThresholdMap map, double[] channelLevels, int bits)
    {
        int n = image.Channels, stride = image.Stride;
        double steps = map.Divisor - 1;
        // One full row of map entries per pattern line, padded so that whole vectors can be read.
        int padded = stride + F.Count;
        float[] pattern = ArrayPool<float>.Shared.Rent(map.Height * padded);
        for (int y = 0; y < map.Height; y++)
            for (int i = 0; i < padded; i++) pattern[y * padded + i] = map.Levels[y * map.Width + i / n % map.Width];
        RowParallel.ForRange(image.Height, (long)stride * 5, (from, to) =>
        {
            Span<F> masks = stackalloc F[5];
            Span<V> scales = stackalloc V[10], quanta = stackalloc V[10];
            PointMap.BuildMasks(bits, masks[..n]);
            for (int i = 0; i < 2 * n; i++)
            {
                V level = V.Zero;
                for (int j = 0; j < V.Count; j++) level = level.WithElement(j, channelLevels[(i * V.Count + j) % n]);
                scales[i] = level * steps + V.One;
                quanta[i] = Vector512.Create(65535.0) / level;
            }
            Span<float> tail = stackalloc float[F.Count];
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                ReadOnlySpan<float> thresholds = pattern.AsSpan(y % map.Height * padded, padded);
                int phase = 0;
                while (row.Length > 0)
                {
                    bool whole = row.Length >= F.Count;
                    if (!whole)
                    {
                        tail.Clear();
                        row.CopyTo(tail);
                    }
                    F q = Vector512.Create<float>(whole ? row : tail);
                    (V low, V high) = Vector512.Widen(q);
                    (V t0, V t1) = Vector512.Widen(Vector512.Create(thresholds));
                    low = Dither(low, t0, scales[2 * phase], quanta[2 * phase], steps);
                    high = Dither(high, t1, scales[2 * phase + 1], quanta[2 * phase + 1], steps);
                    q = Vector512.ConditionalSelect(masks[phase], Vector512.Narrow(low, high), q);
                    if (!whole)
                    {
                        q.CopyTo(tail);
                        tail[..row.Length].CopyTo(row);
                        break;
                    }
                    q.CopyTo(row);
                    row = row[F.Count..];
                    thresholds = thresholds[F.Count..];
                    if (++phase == n) phase = 0;
                }
            }
        });
        ArrayPool<float>.Shared.Return(pattern);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static V Dither(V q, V entry, V scale, V quantum, double steps)
        {
            V position = Vector512.Truncate(q * Quantum.Scale * scale);
            V level = Vector512.Truncate(position / steps);
            position -= level * steps;
            return (level + (Vector512.GreaterThanOrEqual(position, entry) & V.One)) * quantum;
        }
    }

    /// <summary>
    /// ColorThresholdImage(): white where every channel lies within the range of two colours, else black. The result is
    /// sRGB and opaque.
    /// </summary>
    public static void ColorRange(Image image, PixelColor start, PixelColor stop)
    {
        if (image.Colorspace is Colorspace.HCL or Colorspace.HSB or Colorspace.HSL or Colorspace.HSV or Colorspace.HWB or Colorspace.Lab)
        {
            // The components are taken as sRGB whatever the colour's own space.
            start = ColorspaceTransform.Convert(start with { Colorspace = Colorspace.sRGB }, image.Colorspace);
            stop = ColorspaceTransform.Convert(stop with { Colorspace = Colorspace.sRGB }, image.Colorspace);
        }
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        if (image.IsGray)
        {
            // The only channel is compared with the red limits.
            (start, stop) = (start with { Green = double.NegativeInfinity, Blue = double.NegativeInfinity },
                stop with { Green = double.PositiveInfinity, Blue = double.PositiveInfinity });
        }
        ColorRangeKernel kernel = new(start, stop, new(update, image));
        Image result = image.CloneEmpty(image.Width, image.Height, Colorspace.sRGB);
        PixelMap.Apply(image, result, kernel, 2);
        // A PixelInfo has no meta channels, so that their limits are 0 and 0.
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            int step = result.Channels;
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> s = image.MetaRow(m, y);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < s.Length; x++) if (s[x] is < 0f or > 0f) d.Slice(x * step, 3).Clear();
            }
        }
        if (image.IsMasked)
        {
            // One pass for the indexes, one for the colours.
            result.DropMasks();
            image.Rewrite();
            ColorspaceTransform.Assign(image, Colorspace.sRGB);
        }
        image.ReplacePixels(result);
        image.Attributes.Colormap = [PixelColor.FromBytes(0, 0, 0), PixelColor.FromBytes(255, 255, 255)];
        image.Attributes.StorageClass = StorageClass.Pseudo;
    }

    private readonly struct ColorRangeKernel(PixelColor start, PixelColor stop, LaneMask mask) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static V Outside(V x, double low, double high, V selected)
            => (Vector512.LessThan(x, Vector512.Create(low)) | Vector512.GreaterThan(x, Vector512.Create(high))) & selected;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V outside = Outside(r, start.Red, stop.Red, mask.Red) | Outside(g, start.Green, stop.Green, mask.Green)
                | Outside(b, start.Blue, stop.Blue, mask.Blue) | Outside(k, start.Black, stop.Black, mask.Black)
                | Outside(a, start.Alpha, stop.Alpha, mask.Alpha);
            a = Vector512.Create(65535.0);
            r = g = b = Vector512.AndNot(a, outside);
        }
    }
}
