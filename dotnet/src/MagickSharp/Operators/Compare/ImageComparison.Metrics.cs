using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public static partial class ImageComparison
{
    /// <summary>Sums over one channel's differences; "significant" means beyond the fuzz.</summary>
    private struct ErrorSums
    {
        public double Absolute, Squared, SignificantAbsolute, SignificantSquared, Significant, Maximum;

        public void Add(in ErrorSums o)
        {
            Absolute += o.Absolute;
            Squared += o.Squared;
            SignificantAbsolute += o.SignificantAbsolute;
            SignificantSquared += o.SignificantSquared;
            Significant += o.Significant;
            Maximum = Math.Max(Maximum, o.Maximum);
        }
    }

    /// <summary>The value of each channel of the first image, then the overall one.</summary>
    private static double[] Measure(Image a, Image b, Metric metric)
    {
        double[] result = MeasureRaw(a, b, metric);
        if (metric is Metric.DPC or Metric.NCC or Metric.PHASE or Metric.SSIM)
            foreach (ref double v in result.AsSpan()) v = (1.0 - v) / 2.0;
        foreach (ref double v in result.AsSpan()) if (double.IsNaN(v) || Math.Abs(v) < Quantum.Epsilon) v = 0.0;
        return result;
    }

    /// <summary>As the Get...Similarity() functions return it: correlations and SSIM are highest for equal images.</summary>
    private static double[] MeasureRaw(Image a, Image b, Metric metric)
    {
        using ChannelPairs pairs = new(a, b);
        double[] result = new double[a.Channels + a.MetaChannels + 1];
        switch (metric)
        {
            case Metric.DPC or Metric.NCC: Correlate(pairs, metric == Metric.NCC, result); break;
            case Metric.SSIM: StructuralSimilarity(pairs, result); break;
            case Metric.DSSIM:
                StructuralSimilarity(pairs, result);
                foreach (ref double v in Used(pairs, result)) v = (1.0 - v) / 2.0;
                break;
            case Metric.PHASH: PerceptualHashes(pairs, result); break;
            case Metric.PHASE: EdgeCorrelation(pairs, result); break;
            default: SumErrors(pairs, metric, result); break;
        }
        return result;
    }

    /// <summary>
    /// Iterates over the entries a metric fills in: those of the compared channels and the overall one. Others keep 0.
    /// </summary>
    private static UsedEntries Used(ChannelPairs pairs, double[] result) => new(pairs, result);

    private ref struct UsedEntries(ChannelPairs pairs, double[] result)
    {
        private int _i = -1;
        public readonly UsedEntries GetEnumerator() => this;
        public bool MoveNext() => ++_i <= pairs.Channels.Length;
        public readonly ref double Current => ref result[_i == pairs.Channels.Length ? result.Length - 1 : pairs.Channels[_i].A];
    }

    /// <summary>The metrics that only add up differences.</summary>
    private static void SumErrors(ChannelPairs pairs, Metric metric, double[] result)
    {
        int count = pairs.Channels.Length;
        ErrorSums[] totals = new ErrorSums[count];
        double fuzz = FuzzyColor.Distance(pairs.ImageA, pairs.ImageB), differing = 0;
        long readable = 0;
        double limit = (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);
        Lock gate = new();
        RowParallel.ForRange(pairs.Height, pairs.Width * 16L, (from, to) =>
        {
            using RowReader reader = new(pairs);
            ErrorSums[] sums = new ErrorSums[count];
            byte[]? marks = metric == Metric.PDC ? ArrayPool<byte>.Shared.Rent(pairs.Width) : null;
            long marked = 0, counted = 0;
            for (int y = from; y < to; y++)
            {
                reader.Load(y);
                counted += reader.Count;
                Span<byte> any = marks.AsSpan(0, marks is null ? 0 : pairs.Width);
                any.Clear();
                for (int c = 0; c < count; c++)
                {
                    ReadOnlySpan<double> errors = reader.Errors(pairs.Channels[c]);
                    sums[c].Add(Sum(errors, limit));
                    if (marks is not null) MarkSignificant(errors, limit, any);
                }
                marked += any.Length - any.Count((byte)0);
            }
            if (marks is not null) ArrayPool<byte>.Shared.Return(marks);
            lock (gate)
            {
                for (int c = 0; c < count; c++) totals[c].Add(sums[c]);
                differing += marked;
                readable += counted;
            }
        });
        // AE and PDC are shares of the whole area, the averages leave out what a read mask hides.
        double area = Quantum.SafeReciprocal(metric is Metric.AE or Metric.PDC ? (double)pairs.Width * pairs.Height : readable), square = Quantum.Scale * Quantum.Scale;
        double fuzzArea = Quantum.SafeReciprocal(totals.Sum(t => t.Significant)), overall = 0;
        for (int c = 0; c < count; c++)
        {
            ErrorSums t = totals[c];
            double v = metric switch
            {
                Metric.AE => t.SignificantAbsolute * Quantum.Scale * area,
                Metric.MAE or Metric.MEPP => t.Absolute * Quantum.Scale * area,
                Metric.Fuzz => t.SignificantSquared * square * fuzzArea,
                Metric.PDC => t.Significant * area,
                Metric.PAE => t.Maximum * Quantum.Scale,
                _ => t.Squared * square * area,
            };
            result[pairs.Channels[c].A] = v;
            overall = metric == Metric.PAE ? Math.Max(overall, v) : overall + v;
        }
        // The count of differing pixels and the fuzz error are not averages over the channels.
        if (metric == Metric.PDC) overall = differing * area;
        else if (metric is not (Metric.PAE or Metric.Fuzz) && count > 0) overall /= count;
        result[^1] = overall;
        if (metric == Metric.PSNR)
            foreach (ref double v in Used(pairs, result))
                v = 10.0 * Math.Log10(Math.Max(Quantum.SafeReciprocal(v), double.Epsilon)) / (10.0 * Math.Log10(1.0 / Quantum.Epsilon));
        else if (metric is Metric.RMSE or Metric.Undefined)
            foreach (ref double v in Used(pairs, result)) v = Math.Sqrt(Math.Max(v, 0.0));
    }

    private static ErrorSums Sum(ReadOnlySpan<double> e, double limit)
    {
        ErrorSums r = default;
        Vector512<double> absolute = default, squared = default, far = default, farSquared = default, count = default, most = default;
        Vector512<double> bound = Vector512.Create(limit), one = Vector512<double>.One;
        for (; e.Length >= 8; e = e[8..])
        {
            Vector512<double> v = Vector512.Abs(Vector512.Create<double>(e)), s = v * v;
            Vector512<double> beyond = ~Vector512.LessThanOrEqual(s, bound);
            absolute += v;
            squared += s;
            far += beyond & v;
            farSquared += beyond & s;
            count += beyond & one;
            // The operand order makes NaN lose, as in "if (distance > maximum)".
            most = Vector512.ConditionalSelect(Vector512.GreaterThan(v, most), v, most);
        }
        foreach (double x in e)
        {
            double v = Math.Abs(x), s = v * v;
            r.Absolute += v;
            r.Squared += s;
            if (!(s <= limit)) { r.SignificantAbsolute += v; r.SignificantSquared += s; r.Significant++; }
            if (v > r.Maximum) r.Maximum = v;
        }
        r.Absolute += Vector512.Sum(absolute);
        r.Squared += Vector512.Sum(squared);
        r.SignificantAbsolute += Vector512.Sum(far);
        r.SignificantSquared += Vector512.Sum(farSquared);
        r.Significant += Vector512.Sum(count);
        for (int i = 0; i < 8; i++) r.Maximum = Math.Max(r.Maximum, most[i]);
        return r;
    }

    /// <summary>Sets the marks of pixels whose error is significant, leaving the others.</summary>
    private static void MarkSignificant(ReadOnlySpan<double> errors, double limit, Span<byte> marks)
    {
        for (int x = 0; x < errors.Length && x < marks.Length; x++) if (!(errors[x] * errors[x] <= limit)) marks[x] = 1;
    }

    /// <summary>
    /// GetNCCSimilarity() and GetDPCSimilarity(), which differ only in rounding: the correlation of both images after
    /// subtracting their means. The means are not weighted by alpha, though the samples are.
    /// </summary>
    private static void Correlate(ChannelPairs pairs, bool separateRoots, double[] result)
    {
        int count = pairs.Channels.Length, width = pairs.Width;
        double[] meanA = Means(pairs.ImageA), meanB = Means(pairs.ImageB);
        (double Both, double A, double B)[] totals = new (double, double, double)[count];
        Lock gate = new();
        RowParallel.ForRange(pairs.Height, width * 16L, (from, to) =>
        {
            using RowReader reader = new(pairs);
            double[] rows = ArrayPool<double>.Shared.Rent(2 * width);
            var sums = new (double Both, double A, double B)[count];
            for (int y = from; y < to; y++)
            {
                reader.Load(y);
                for (int c = 0; c < count; c++)
                {
                    ChannelPair pair = pairs.Channels[c];
                    Span<double> a = rows.AsSpan(0, width), b = rows.AsSpan(width, width);
                    reader.Values(pair, false, a);
                    reader.Values(pair, true, b);
                    reader.Compact(a);
                    reader.Compact(b);
                    a = a[..reader.Count];
                    b = b[..reader.Count];
                    // Statistics of a gray image exist for its red alias only, so green and blue see a mean of 0.
                    Accumulate(a, b, meanA[pair.A], pairs.ImageB.IsGray && !pair.IsAlpha && pair.Meta < 0 && pair.A > 0 ? 0.0 : meanB[pair.B], ref sums[c]);
                }
            }
            ArrayPool<double>.Shared.Return(rows);
            lock (gate)
            {
                for (int c = 0; c < count; c++)
                    totals[c] = (totals[c].Both + sums[c].Both, totals[c].A + sums[c].A, totals[c].B + sums[c].B);
            }
        });
        (double both, double sumA, double sumB) = (0, 0, 0);
        for (int c = 0; c < count; c++)
        {
            result[pairs.Channels[c].A] = totals[c].Both * Reciprocal(totals[c].A, totals[c].B);
            both += totals[c].Both;
            sumA += totals[c].A;
            sumB += totals[c].B;
        }
        result[^1] = both * Reciprocal(sumA, sumB);

        double Reciprocal(double x, double y) => Quantum.SafeReciprocal(separateRoots ? Math.Sqrt(x) * Math.Sqrt(y) : Math.Sqrt(x * y));
    }

    private static void Accumulate(ReadOnlySpan<double> a, ReadOnlySpan<double> b, double meanA, double meanB, ref (double Both, double A, double B) sums)
    {
        Vector512<double> both = default, squareA = default, squareB = default, scale = Vector512.Create(Quantum.Scale);
        Vector512<double> ma = Vector512.Create(meanA), mb = Vector512.Create(meanB);
        for (; a.Length >= 8 && b.Length >= 8; a = a[8..], b = b[8..])
        {
            Vector512<double> p = scale * (Vector512.Create<double>(a) - ma), q = scale * (Vector512.Create<double>(b) - mb);
            both += p * q;
            squareA += p * p;
            squareB += q * q;
        }
        for (int i = 0; i < a.Length && i < b.Length; i++)
        {
            double p = Quantum.Scale * (a[i] - meanA), q = Quantum.Scale * (b[i] - meanB);
            sums.Both += p * q;
            sums.A += p * p;
            sums.B += q * q;
        }
        sums.Both += Vector512.Sum(both);
        sums.A += Vector512.Sum(squareA);
        sums.B += Vector512.Sum(squareB);
    }

    /// <summary>Mean of each channel over the pixels that the read mask shows.</summary>
    private static double[] Means(Image image)
    {
        int ch = image.Channels;
        float[]? read = image.Masks?.Read;
        long count = 0;
        double[] totals = new double[ch];
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            Span<double> sums = stackalloc double[5];
            long counted = 0;
            for (int y = from; y < to; y++)
            {
                if (read is not null)
                {
                    ReadOnlySpan<float> row = image.Row(y);
                    for (int x = 0; x < image.Width; x++)
                    {
                        if (!PixelMasks.IsReadable(read, y * image.Width + x)) continue;
                        counted++;
                        for (int c = 0; c < ch; c++) sums[c] += row[x * ch + c];
                    }
                    continue;
                }
                counted += image.Width;
                for (ReadOnlySpan<float> s = image.Row(y); s.Length >= ch; s = s[ch..])
                    for (int c = 0; c < s.Length && c < ch; c++) sums[c] += s[c];
            }
            lock (gate)
            {
                for (int c = 0; c < ch; c++) totals[c] += sums[c];
                count += counted;
            }
        });
        foreach (ref double v in totals.AsSpan()) v = count == 0 ? 0.0 : v / count;
        if (image.MetaChannels == 0) return totals;
        Image[] planes = MetaPlanes.All(image, withAlpha: false);
        double[] all = [.. totals, .. planes.Select(static p => Means(p)[0])];
        foreach (Image plane in planes) plane.Dispose();
        return all;
    }
}
