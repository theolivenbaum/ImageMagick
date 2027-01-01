using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

public enum EvaluateOperator
{
    Undefined, Abs, Add, AddModulus, And, Cosine, Divide, Exponential, GaussianNoise, ImpulseNoise, LaplacianNoise,
    LeftShift, Log, Max, Mean, Median, Min, MultiplicativeNoise, Multiply, Or, PoissonNoise, Pow, RightShift,
    RootMeanSquare, Set, Sine, Subtract, Sum, ThresholdBlack, Threshold, ThresholdWhite, UniformNoise, Xor, InverseLog,
    Cos = Cosine, Exp = Exponential, Sin = Sine, RMS = RootMeanSquare,
}

public enum ImageFunction { Undefined, Arcsin, Arctan, Polynomial, Sinusoid }

/// <summary>-evaluate, -function, -evaluate-sequence and -poly (MagickCore/statistic.c).</summary>
public static class Evaluation
{
    /// <summary>EvaluateImage(). The noise operators take their -seed from the settings.</summary>
    public static void Evaluate(Image image, EvaluateOperator op, double value, MagickSettings? settings = null)
    {
        bool clamp = image.Attributes.Artifacts.TryGetValue("evaluate:clamp", out string? text)
            && text.ToLowerInvariant() is ("true" or "on" or "yes" or "1");
        NoiseType noise = NoiseOf(op);
        if (noise != NoiseType.Undefined) Visual.AddNoise(image, noise, value, settings ?? new(), clamp);
        else if (op == EvaluateOperator.Mean) PointMap.ApplyDouble(image, new MeanWith(value, clamp));
        else Dispatch(op, new SingleImage(image, value, clamp));
    }

    private static NoiseType NoiseOf(EvaluateOperator op) => op switch
    {
        EvaluateOperator.GaussianNoise => NoiseType.Gaussian,
        EvaluateOperator.ImpulseNoise => NoiseType.Impulse,
        EvaluateOperator.LaplacianNoise => NoiseType.Laplacian,
        EvaluateOperator.MultiplicativeNoise => NoiseType.Multiplicative,
        EvaluateOperator.PoissonNoise => NoiseType.Poisson,
        EvaluateOperator.UniformNoise => NoiseType.Uniform,
        _ => NoiseType.Undefined,
    };

    /// <summary>EvaluateImages(): folds the images pixel by pixel; the canvas covers the largest.</summary>
    public static Image EvaluateSequence(IReadOnlyList<Image> images, EvaluateOperator op, MagickSettings? settings = null)
    {
        Image canvas = Canvas(images);
        if (op == EvaluateOperator.Median) Median(images, canvas);
        else if (NoiseOf(op) is var noise and not NoiseType.Undefined) NoiseSequence(images, canvas, noise, settings ?? new());
        else
        {
            Dispatch(op, new Sequence(images, canvas, op));
            FoldMeta(images, canvas, (planes, target) => Dispatch(op, new Sequence(planes, target, op)));
        }
        return canvas;
    }

    /// <summary>
    /// Whether an image takes part in a meta channel of the canvas: the original goes through as many channels as the image
    /// has, by their position in the canvas.
    /// </summary>
    private static bool HasMeta(Image image, Image canvas, int m) => SharesMeta(image, canvas, m) && canvas.Channels + m < image.ChannelsWithMasks;

    private static bool SharesMeta(Image image, Image canvas, int m)
        => image.UpdatesMeta(m) && m < image.MetaChannels && canvas.UpdatesMeta(m);

    /// <summary>Runs a fold on each meta channel of the canvas, as gray images.</summary>
    private static void FoldMeta(IReadOnlyList<Image> images, Image canvas, Action<IReadOnlyList<Image>, Image> fold)
    {
        for (int m = 0; m < canvas.MetaChannels; m++)
        {
            if (!canvas.UpdatesMeta(m)) continue;
            Image[] planes = new Image[images.Count];
            for (int j = 0; j < planes.Length; j++)
            {
                bool there = HasMeta(images[j], canvas, m);
                planes[j] = there ? images[j].MetaPlane(m) : new(1, 1, Colorspace.Gray);
                planes[j].Attributes.ChannelMask = there ? ChannelMask.Red : 0;
            }
            using Image target = new(canvas.Width, canvas.Height, Colorspace.Gray);
            fold(planes, target);
            canvas.SetMetaPlane(m, target);
            foreach (Image plane in planes) plane.Dispose();
        }
    }

    /// <summary>
    /// A noise operator replaces the value so far by the next image's sample plus noise, whose strength is that value.
    /// </summary>
    private static void NoiseSequence(IReadOnlyList<Image> images, Image canvas, NoiseType type, MagickSettings settings)
    {
        int n = canvas.Channels, stride = canvas.Stride, update = PointMap.UpdateBits(canvas);
        ChannelMap[] maps = [.. images.Select(i => ChannelMap.ByName(i, canvas, i.ChannelsWithMasks))];
        bool two = type is NoiseType.Gaussian or NoiseType.Multiplicative;
        int meta = canvas.MetaChannels;
        if (meta > 0 || images.Any(i => HasGhost(i, canvas)))
        {
            NoiseSequenceWithMeta(images, canvas, type, settings, maps, update);
            return;
        }
        long samples = maps.Skip(1).Sum(static m => (long)System.Numerics.BitOperations.PopCount((uint)m.Bits)) * canvas.Width;
        _ = canvas.MutablePixels;
        FilterRandom.Rows(settings, canvas.Height, samples * (two || type == NoiseType.Laplacian ? 16 : 2) + stride,
            type == NoiseType.Poisson ? -1 : samples * (two ? 2 : 1), (random, from, to) =>
        {
            double[] totals = ArrayPool<double>.Shared.Rent(stride);
            float[] line = ArrayPool<float>.Shared.Rent(canvas.Width * 5);
            Span<double> total = totals.AsSpan(0, stride);
            for (int y = from; y < to; y++)
            {
                total.Clear();
                for (int j = 0; j < images.Count; j++)
                {
                    int ch = images[j].Channels, bits = maps[j].Bits;
                    int[] source = maps[j].Source;
                    VirtualPixels.CopyRow(images[j], 0, y, canvas.Width, line);
                    for (int i = 0, s = 0; i < total.Length; i += n, s += ch)
                        for (int c = 0; c < n; c++)
                        {
                            if ((bits >> c & 1) == 0) continue;
                            double sample = line[s + source[c]];
                            total[i + c] = j == 0 ? sample : Visual.Noise(random, sample, type, total[i + c]);
                        }
                }
                Span<float> q = canvas.MutableRow(y);
                for (int i = 0, c = 0; i < q.Length; i++)
                {
                    if ((update >> c & 1) != 0) q[i] = Quantum.FromDouble(total[i]);
                    if (++c == n) c = 0;
                }
            }
            ArrayPool<double>.Shared.Return(totals);
            ArrayPool<float>.Shared.Return(line);
        });
    }

    /// <summary>
    /// Whether an image has one channel more than the canvas, the index into its colormap. The original takes that for another red
    /// one, which draws random numbers, too.
    /// </summary>
    private static bool HasGhost(Image image, Image canvas)
        => image.Attributes.StorageClass == StorageClass.Pseudo && image.Channels + 1 + image.MetaChannels > canvas.Channels + canvas.MetaChannels;

    /// <summary>The same with meta channels, which take their share of the random numbers. On one thread.</summary>
    private static void NoiseSequenceWithMeta(IReadOnlyList<Image> images, Image canvas, NoiseType type, MagickSettings settings, ChannelMap[] maps, int update)
    {
        int n = canvas.Channels, meta = canvas.MetaChannels, all = n + meta + 1;
        FilterRandom random = FilterRandom.FromSettings(settings);
        double[] total = new double[all * canvas.Width];
        float[] line = new float[canvas.Width * 5], extra = new float[canvas.Width * meta];
        for (int y = 0; y < canvas.Height; y++)
        {
            total.AsSpan().Clear();
            for (int j = 0; j < images.Count; j++)
            {
                Image next = images[j];
                VirtualPixels.CopyRow(next, 0, y, canvas.Width, line);
                bool[] there = new bool[meta];
                for (int m = 0; m < meta; m++)
                {
                    if (!(there[m] = HasMeta(next, canvas, m))) continue;
                    using Image plane = next.MetaPlane(m);
                    VirtualPixels.CopyRow(plane, 0, y, canvas.Width, extra.AsSpan(m * canvas.Width, canvas.Width));
                }
                bool ghost = HasGhost(next, canvas) && (maps[j].Bits & 1) != 0;
                for (int x = 0; x < canvas.Width; x++)
                    for (int c = 0; c < all; c++)
                    {
                        if (c < n ? (maps[j].Bits >> c & 1) == 0 : c < n + meta ? !there[c - n] : !ghost) continue;
                        double sample = c == n + meta ? line[x * next.Channels] : c < n ? line[x * next.Channels + maps[j].Source[c]] : extra[(c - n) * canvas.Width + x];
                        ref double t = ref total[x * all + c];
                        t = j == 0 ? sample : Visual.Noise(random, sample, type, t);
                    }
            }
            Span<float> q = canvas.MutableRow(y);
            for (int x = 0; x < canvas.Width; x++)
                for (int c = 0; c < n; c++) if ((update >> c & 1) != 0) q[x * n + c] = Quantum.FromDouble(total[x * all + c]);
            for (int m = 0; m < meta; m++)
            {
                if (!canvas.UpdatesMeta(m)) continue;
                Span<float> row = canvas.MutableMetaRow(m, y);
                for (int x = 0; x < row.Length; x++) row[x] = Quantum.FromDouble(total[x * all + n + m]);
            }
        }
    }

    /// <summary>FunctionImage().</summary>
    public static void Function(Image image, ImageFunction function, double[] p)
    {
        double P(int i, double missing) => p.Length > i ? p[i] : missing;
        switch (function)
        {
            case ImageFunction.Polynomial:
                PointMap.ApplyDouble(image, new Polynomial(p));
                break;
            case ImageFunction.Sinusoid:
                PointMap.ApplyDouble(image, new Sinusoid(P(0, 1.0), P(1, 0.0), P(2, 0.5), P(3, 0.5)), 8);
                break;
            case ImageFunction.Arcsin:
                PointMap.ApplyDouble(image, new Arcsin(P(0, 1.0), P(1, 0.5), P(2, 1.0), P(3, 0.5)), 8);
                break;
            case ImageFunction.Arctan:
                PointMap.ApplyDouble(image, new Arctan(P(0, 1.0), P(1, 0.5), P(2, 1.0), P(3, 0.5)), 8);
                break;
            default:
                // "Undefined" gives 0.
                PointMap.ApplyDouble(image, new Polynomial([]));
                break;
        }
    }

    /// <summary>PolynomialImage(): sum of coefficient*pixel^degree, one (coefficient, degree) pair per image.</summary>
    public static Image PolynomialSum(IReadOnlyList<Image> images, double[] terms)
    {
        Image canvas = Canvas(images);
        int count = Math.Min(images.Count, terms.Length / 2);
        // Each source's samples are stored by its own channel index, whatever that index means in the canvas.
        ChannelMap[] maps = [.. images.Select(i => ChannelMap.ByIndex(i, canvas))];
        if (images.Any(static i => i.MetaChannels > 0)) PolynomialSumWithMeta(images, canvas, terms, count);
        else FoldRows(images, canvas, maps, count, 8 * count, (j, row, total, masks) =>
        {
            double coefficient = terms[2 * j], degree = terms[2 * j + 1];
            Accumulate(row, total, masks, new PowerTerm(coefficient, degree));
        }, static (total, output) =>
        {
            for (int i = 0; i < output.Length; i++) output[i] = Quantum.FromDouble(65535.0 * total[i]);
        });
        return canvas;
    }

    /// <summary>
    /// The same with meta channels: sample i of a source goes into sample i of the canvas, whatever these are, if the canvas
    /// updates the channel of that name.
    /// </summary>
    private static void PolynomialSumWithMeta(IReadOnlyList<Image> images, Image canvas, double[] terms, int count)
    {
        int n = canvas.Channels, all = n + canvas.MetaChannels;
        Image[][] planes = [.. images.Take(count).Select(static i => MetaPlanes.All(i, withAlpha: false))];
        RowParallel.ForRange(canvas.Height, (long)canvas.Width * all * count * 16, (from, to) =>
        {
            Span<bool> update = stackalloc bool[5], own = stackalloc bool[5];
            canvas.GetUpdateFlags(update);
            double[] total = ArrayPool<double>.Shared.Rent(canvas.Width * all);
            float[] line = ArrayPool<float>.Shared.Rent(canvas.Width * 5);
            for (int y = from; y < to; y++)
            {
                total.AsSpan(0, canvas.Width * all).Clear();
                for (int j = 0; j < count; j++)
                {
                    Image next = images[j];
                    int ch = next.Channels, first = ch + (next.Masks?.Count ?? 0);
                    next.GetUpdateFlags(own);
                    VirtualPixels.CopyRow(next, 0, y, canvas.Width, line);
                    for (int c = 0; c < ch; c++)
                    {
                        int there = c == next.AlphaIndex ? canvas.AlphaIndex : c == 3 && canvas.ColorChannels != 4 ? -1 : canvas.IsGray ? 0 : c;
                        if (own[c] && there >= 0 && update[there]) Add(line.AsSpan(c), ch, total.AsSpan(c), terms.AsSpan(2 * j, 2));
                    }
                    for (int m = 0; m < planes[j].Length; m++)
                    {
                        if (!next.UpdatesMeta(m) || m >= canvas.MetaChannels || !canvas.UpdatesMeta(m)) continue;
                        VirtualPixels.CopyRow(planes[j][m], 0, y, canvas.Width, line);
                        if (first + m < all) Add(line, 1, total.AsSpan(first + m), terms.AsSpan(2 * j, 2));
                    }
                }
                Span<float> q = canvas.MutableRow(y);
                for (int c = 0; c < all; c++)
                {
                    if (c < n ? !update[c] : !canvas.UpdatesMeta(c - n)) continue;
                    Span<float> d = c < n ? q[c..] : canvas.MutableMetaRow(c - n, y);
                    for (int x = 0, step = c < n ? n : 1; x < canvas.Width; x++) d[x * step] = Quantum.FromDouble(65535.0 * total[x * all + c]);
                }
            }
            ArrayPool<double>.Shared.Return(total);
            ArrayPool<float>.Shared.Return(line);
        });
        foreach (Image plane in planes.SelectMany(static p => p)) plane.Dispose();

        void Add(ReadOnlySpan<float> s, int step, Span<double> total, ReadOnlySpan<double> term)
        {
            for (int x = 0; x < canvas.Width; x++) total[x * all] += term[0] * Math.Pow(Quantum.Scale * s[x * step], term[1]);
        }
    }

    // ---- images as operands

    /// <summary>AcquireImageCanvas(): a clone of the first image with the most channels, grown to the largest size.</summary>
    private static Image Canvas(IReadOnlyList<Image> images)
    {
        Image best = images[0];
        int width = best.Width, height = best.Height;
        foreach (Image i in images)
        {
            if (i.ChannelsWithMasks > best.ChannelsWithMasks) best = i;
            (width, height) = (Math.Max(width, i.Width), Math.Max(height, i.Height));
        }
        Image canvas = Transform.NewCanvas(best, width, height);
        canvas.MutablePixels.Clear();
        canvas.SetMetaChannels(best.MetaChannels);
        ImageTypes.SetDirect(canvas);
        return canvas;
    }

    /// <summary>Where each canvas channel finds its sample in a source image (-1: nowhere).</summary>
    private readonly struct ChannelMap
    {
        public readonly int[] Source;
        public readonly int Bits;
        public readonly bool Identity;

        private ChannelMap(int[] source, Image image, Image canvas)
        {
            Source = source;
            Identity = image.Channels == canvas.Channels;
            for (int c = 0; c < source.Length; c++)
            {
                if (source[c] >= 0) Bits |= 1 << c;
                if (source[c] != c && source[c] >= 0) Identity = false;
            }
        }

        /// <summary>Samples matched by channel name; gray stands in for red, green and blue.</summary>
        public static ChannelMap ByName(Image image, Image canvas, int limit)
        {
            Span<bool> from = stackalloc bool[5], to = stackalloc bool[5];
            image.GetUpdateFlags(from);
            canvas.GetUpdateFlags(to);
            int[] map = new int[canvas.Channels];
            for (int c = 0; c < map.Length; c++)
            {
                bool alpha = c == canvas.AlphaIndex;
                int s = alpha ? image.AlphaIndex : c == 3 ? (image.ColorChannels == 4 ? 3 : -1) : image.IsGray ? 0 : c;
                map[c] = c < limit && s >= 0 && from[s] && to[c] ? s : -1;
            }
            return new(map, image, canvas);
        }

        public static ChannelMap ByIndex(Image image, Image canvas)
        {
            Span<bool> from = stackalloc bool[5], to = stackalloc bool[5];
            image.GetUpdateFlags(from);
            canvas.GetUpdateFlags(to);
            int[] map = new int[canvas.Channels];
            for (int c = 0; c < map.Length; c++)
            {
                if (c >= image.Channels || !from[c]) map[c] = -1;
                else if (c == image.AlphaIndex) map[c] = canvas.HasAlpha && to[canvas.AlphaIndex] ? c : -1;
                else map[c] = c == 3 && canvas.ColorChannels != 4 ? -1 : to[canvas.IsGray ? 0 : c] ? c : -1;
            }
            return new(map, image, canvas);
        }
    }

    private delegate void FoldStep(int index, ReadOnlySpan<float> row, Span<double> total, ReadOnlySpan<F> masks);

    private delegate void FoldResult(ReadOnlySpan<double> total, Span<float> output);

    /// <summary>Runs a fold over the first <paramref name="count"/> images row by row, then stores the updated channels.</summary>
    private static void FoldRows(IReadOnlyList<Image> images, Image canvas, ChannelMap[] maps, int count, int cost,
        FoldStep step, FoldResult finish)
    {
        int n = canvas.Channels, stride = canvas.Stride, update = PointMap.UpdateBits(canvas);
        _ = canvas.MutablePixels;
        RowParallel.ForRange(canvas.Height, (long)stride * cost, (from, to) =>
        {
            double[] totals = ArrayPool<double>.Shared.Rent(stride);
            float[] scratch = ArrayPool<float>.Shared.Rent(stride * 2 + 5 * canvas.Width);
            Span<double> total = totals.AsSpan(0, stride);
            Span<float> remapped = scratch.AsSpan(0, stride), output = scratch.AsSpan(stride, stride);
            Span<float> raw = scratch.AsSpan(stride * 2);
            Span<F> masks = stackalloc F[5];
            for (int y = from; y < to; y++)
            {
                total.Clear();
                for (int j = 0; j < count; j++)
                {
                    Image next = images[j];
                    if (maps[j].Bits == 0) continue;
                    ReadOnlySpan<float> row;
                    if (next.Width == canvas.Width && y < next.Height) row = next.Row(y);
                    else
                    {
                        VirtualPixels.CopyRow(next, 0, y, canvas.Width, raw);
                        row = raw[..(canvas.Width * next.Channels)];
                    }
                    if (!maps[j].Identity)
                    {
                        Remap(row, next.Channels, remapped, n, maps[j].Source);
                        row = remapped;
                    }
                    PointMap.BuildMasks(maps[j].Bits, masks[..n]);
                    step(j, row, total, maps[j].Bits == (1 << n) - 1 ? default : masks[..n]);
                }
                Span<float> q = canvas.MutableRow(y);
                if (update == (1 << n) - 1) finish(total, q);
                else
                {
                    finish(total, output);
                    for (int i = 0, c = 0; i < q.Length; i++)
                    {
                        if ((update >> c & 1) != 0) q[i] = output[i];
                        if (++c == n) c = 0;
                    }
                }
            }
            ArrayPool<double>.Shared.Return(totals);
            ArrayPool<float>.Shared.Return(scratch);
        });
    }

    private static void Remap(ReadOnlySpan<float> s, int sourceChannels, Span<float> d, int channels, int[] map)
    {
        for (int c = 0; c < map.Length; c++)
        {
            if (map[c] < 0) continue;
            for (int i = map[c], o = c; i < s.Length && o < d.Length; i += sourceChannels, o += channels) d[o] = s[i];
        }
    }

    private static void Accumulate<TOperation>(ReadOnlySpan<float> row, Span<double> total, ReadOnlySpan<F> masks, TOperation op)
        where TOperation : struct, IFold
    {
        int phase = 0;
        while (row.Length >= F.Count)
        {
            Step(row, total, masks.IsEmpty ? F.AllBitsSet : masks[phase], ref op);
            row = row[F.Count..];
            total = total[F.Count..];
            if (++phase >= masks.Length) phase = 0;
        }
        if (row.IsEmpty) return;
        Span<float> p = stackalloc float[F.Count];
        Span<double> t = stackalloc double[F.Count];
        p.Clear();
        t.Clear();
        row.CopyTo(p);
        total.CopyTo(t);
        Step(p, t, masks.IsEmpty ? F.AllBitsSet : masks[phase], ref op);
        t[..total.Length].CopyTo(total);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Step(ReadOnlySpan<float> row, Span<double> total, F mask, ref TOperation op)
        {
            (V p0, V p1) = Vector512.Widen(Vector512.Create(row));
            (Vector512<long> m0, Vector512<long> m1) = Vector512.Widen(mask.AsInt32());
            V t0 = Vector512.Create<double>(total), t1 = Vector512.Create<double>(total[V.Count..]);
            Select(m0.AsDouble(), op.Invoke(p0, t0), t0).CopyTo(total);
            Select(m1.AsDouble(), op.Invoke(p1, t1), t1).CopyTo(total[V.Count..]);
        }
    }

    /// <summary>At each pixel, the image whose channel sum is in the middle.</summary>
    private static void Median(IReadOnlyList<Image> images, Image canvas)
    {
        int n = canvas.Channels, meta = canvas.MetaChannels, all = n + meta;
        int count = images.Count, stride = canvas.Width * all, update = PointMap.UpdateBits(canvas);
        ChannelMap[] maps = [.. images.Select(i => ChannelMap.ByName(i, canvas, n))];
        _ = canvas.MutablePixels;
        RowParallel.ForRange(canvas.Height, (long)stride * count * 3, (from, to) =>
        {
            float[] samples = ArrayPool<float>.Shared.Rent(count * stride + 5 * canvas.Width);
            double[] sums = ArrayPool<double>.Shared.Rent(count);
            int[] order = ArrayPool<int>.Shared.Rent(count);
            for (int y = from; y < to; y++)
            {
                Span<float> raw = samples.AsSpan(count * stride);
                for (int j = 0; j < count; j++)
                {
                    Span<float> row = samples.AsSpan(j * stride, stride);
                    row.Clear();
                    VirtualPixels.CopyRow(images[j], 0, y, canvas.Width, raw);
                    Remap(raw[..(canvas.Width * images[j].Channels)], images[j].Channels, row, all, maps[j].Source);
                    for (int m = 0; m < meta; m++)
                    {
                        if (!SharesMeta(images[j], canvas, m)) continue;
                        using Image plane = images[j].MetaPlane(m);
                        VirtualPixels.CopyRow(plane, 0, y, canvas.Width, raw);
                        for (int x = 0; x < canvas.Width; x++) row[x * all + n + m] = raw[x];
                    }
                }
                Span<float> q = canvas.MutableRow(y);
                for (int i = 0, x = 0; x < canvas.Width; i += all, x++)
                {
                    for (int j = 0; j < count; j++)
                    {
                        ReadOnlySpan<float> p = samples.AsSpan(j * stride + i, all);
                        double sum = 0.0;
                        foreach (float v in p) sum += v;
                        int k = j;
                        while (k > 0 && sums[k - 1] > sum)
                        {
                            sums[k] = sums[k - 1];
                            order[k] = order[k - 1];
                            k--;
                        }
                        sums[k] = sum;
                        order[k] = j;
                    }
                    ReadOnlySpan<float> middle = samples.AsSpan(order[count / 2] * stride + i, all);
                    for (int c = 0; c < n; c++)
                        if ((update >> c & 1) != 0) q[x * n + c] = middle[c];
                    for (int m = 0; m < meta; m++)
                        if (canvas.UpdatesMeta(m)) canvas.MutableMetaRow(m, y)[x] = middle[n + m];
                }
            }
            ArrayPool<float>.Shared.Return(samples);
            ArrayPool<double>.Shared.Return(sums);
            ArrayPool<int>.Shared.Return(order);
        });
    }

    // ---- operators: result of a sample and the operand (a constant, or the running value of a sequence)

    internal interface IFold
    {
        V Invoke(V pixel, V value);
    }

    private interface IOperatorConsumer
    {
        void Run<TOperation>(int cost) where TOperation : struct, IFold;
    }

    private static void Dispatch<TConsumer>(EvaluateOperator op, TConsumer consumer) where TConsumer : struct, IOperatorConsumer
    {
        switch (op)
        {
            case EvaluateOperator.Undefined: consumer.Run<ZeroOp>(1); break;
            case EvaluateOperator.Abs: consumer.Run<AbsOp>(1); break;
            case EvaluateOperator.Add or EvaluateOperator.Sum or EvaluateOperator.Mean or EvaluateOperator.Median:
                consumer.Run<AddOp>(1);
                break;
            case EvaluateOperator.AddModulus: consumer.Run<AddModulusOp>(2); break;
            case EvaluateOperator.And: consumer.Run<AndOp>(2); break;
            case EvaluateOperator.Cosine: consumer.Run<CosineOp>(8); break;
            case EvaluateOperator.Divide: consumer.Run<DivideOp>(2); break;
            case EvaluateOperator.Exponential: consumer.Run<ExponentialOp>(8); break;
            case EvaluateOperator.InverseLog: consumer.Run<InverseLogOp>(8); break;
            case EvaluateOperator.LeftShift: consumer.Run<LeftShiftOp>(2); break;
            case EvaluateOperator.Log: consumer.Run<LogOp>(8); break;
            case EvaluateOperator.Max: consumer.Run<MaxOp>(1); break;
            case EvaluateOperator.Min: consumer.Run<MinOp>(1); break;
            case EvaluateOperator.Multiply: consumer.Run<MultiplyOp>(1); break;
            case EvaluateOperator.Or: consumer.Run<OrOp>(2); break;
            case EvaluateOperator.Pow: consumer.Run<PowOp>(12); break;
            case EvaluateOperator.RightShift: consumer.Run<RightShiftOp>(2); break;
            case EvaluateOperator.RootMeanSquare: consumer.Run<SquareOp>(1); break;
            case EvaluateOperator.Set: consumer.Run<SetOp>(1); break;
            case EvaluateOperator.Sine: consumer.Run<SineOp>(8); break;
            case EvaluateOperator.Subtract: consumer.Run<SubtractOp>(1); break;
            case EvaluateOperator.Threshold: consumer.Run<ThresholdOp>(1); break;
            case EvaluateOperator.ThresholdBlack: consumer.Run<ThresholdBlackOp>(1); break;
            case EvaluateOperator.ThresholdWhite: consumer.Run<ThresholdWhiteOp>(1); break;
            case EvaluateOperator.Xor: consumer.Run<XorOp>(2); break;
            default: throw new MagickException($"-evaluate {op}: random operators are not supported");
        }
    }

    private readonly struct SingleImage(Image image, double value, bool clamp) : IOperatorConsumer
    {
        public void Run<TOperation>(int cost) where TOperation : struct, IFold
        {
            if (clamp) PointMap.ApplyDouble(image, new WithConstant<TOperation, ClampYes>(value), cost + 1);
            else PointMap.ApplyDouble(image, new WithConstant<TOperation, ClampNo>(value), cost + 1);
        }
    }

    private readonly struct MeanWith(double value, bool clamp) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V r = (sample + Vector512.Create(value)) * 0.5;
            return clamp ? ClampPixel(r) : r;
        }
    }

    private interface IFlag { static abstract bool Value { get; } }
    private readonly struct ClampYes : IFlag { public static bool Value => true; }
    private readonly struct ClampNo : IFlag { public static bool Value => false; }

    private readonly struct WithConstant<TOperation, TClamp>(double value) : IDoubleOperation
        where TOperation : struct, IFold where TClamp : struct, IFlag
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V r = default(TOperation).Invoke(sample, Vector512.Create(value));
            return TClamp.Value ? ClampPixel(r) : r;
        }
    }

    private readonly struct Sequence(IReadOnlyList<Image> images, Image canvas, EvaluateOperator op) : IOperatorConsumer
    {
        public void Run<TOperation>(int cost) where TOperation : struct, IFold
        {
            int count = images.Count;
            Image target = canvas;
            double scale = op switch
            {
                EvaluateOperator.Mean => 1.0 / count,
                EvaluateOperator.Multiply => Math.Pow(Quantum.Scale, count - 1),
                EvaluateOperator.RootMeanSquare => 1.0 / count,
                _ => 1.0,
            };
            bool root = op == EvaluateOperator.RootMeanSquare;
            ChannelMap[] maps = [.. images.Select(i => ChannelMap.ByName(i, target, i.ChannelsWithMasks))];
            FoldRows(images, canvas, maps, count, (cost + 1) * count, static (j, row, total, masks) =>
            {
                if (j == 0) Accumulate(row, total, masks, default(AddOp));
                else Accumulate(row, total, masks, default(TOperation));
            }, (total, output) => Finish(total, output, scale, root));
        }
    }

    private static void Finish(ReadOnlySpan<double> total, Span<float> output, double scale, bool root)
    {
        while (total.Length >= F.Count)
        {
            V a = Vector512.Create(total) * scale, b = Vector512.Create(total[V.Count..]) * scale;
            if (root) (a, b) = (Vector512.Sqrt(a), Vector512.Sqrt(b));
            NaNToZero(Vector512.Narrow(a, b)).CopyTo(output);
            total = total[F.Count..];
            output = output[F.Count..];
        }
        for (int i = 0; i < total.Length; i++)
            output[i] = Quantum.FromDouble(root ? Math.Sqrt(total[i] * scale) : total[i] * scale);
    }

    private readonly struct PowerTerm(double coefficient, double degree) : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V pixel, V value)
        {
            V x = pixel * Quantum.Scale;
            V power = degree switch { 0.0 => V.One, 1.0 => x, 2.0 => x * x, _ => SignedPow(x, Vector512.Create(degree)) };
            return Fma(power, coefficient, value);
        }
    }

    /// <summary>pow(x, y); a negative x gives the sign of an odd y (C returns NaN there for fractional y).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V SignedPow(V x, V y)
    {
        V magnitude = Vector512.Exp(Vector512.Log(Vector512.Abs(x)) * y);
        V whole = Vector512.Floor(y), half = Vector512.Floor(whole * 0.5);
        V odd = ~Vector512.Equals(half + half, whole), fraction = ~Vector512.Equals(whole, y);
        V negative = Vector512.LessThan(x, V.Zero);
        magnitude = Select(negative & odd, -magnitude, magnitude);
        return Select(negative & fraction, Vector512.Create(double.NaN), magnitude);
    }

    private struct ZeroOp : IFold
    {
        public readonly V Invoke(V p, V v) => V.Zero;
    }

    private struct AbsOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.Abs(p + v);
    }

    private struct AddOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p + v;
    }

    private struct AddModulusOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
        {
            V sum = p + v;
            return sum - Vector512.Floor(sum * (1.0 / 65536.0)) * 65536.0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<long> Integer(V v) => Vector512.ConvertToInt64(v);

    private struct AndOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.ConvertToDouble(Integer(p) & Integer(v + Vector512.Create(0.5)));
    }

    private struct OrOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.ConvertToDouble(Integer(p) | Integer(v + Vector512.Create(0.5)));
    }

    private struct XorOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.ConvertToDouble(Integer(p) ^ Integer(v + Vector512.Create(0.5)));
    }

    private struct CosineOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
            => Fma(Vector512.Cos(p * v * (2.0 * Math.PI * Quantum.Scale)), 0.5 * 65535.0, Vector512.Create(0.5 * 65535.0));
    }

    private struct SineOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
            => Fma(Vector512.Sin(p * v * (2.0 * Math.PI * Quantum.Scale)), 0.5 * 65535.0, Vector512.Create(0.5 * 65535.0));
    }

    private struct DivideOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p / Select(Vector512.Equals(v, V.Zero), V.One, v);
    }

    private struct ExponentialOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.Exp(p * v * Quantum.Scale) * 65535.0;
    }

    private struct InverseLogOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
            => Vector512.Exp(Vector512.Log(v + V.One) * (p * Quantum.Scale - V.One)) * 65535.0 * SafeReciprocal(v);
    }

    /// <summary>2^EvaluateShiftCount(value). Beyond 2^1000 a float result has long overflowed or vanished.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V ShiftCount(V v)
        => Vector512.Min(Vector512.Floor(Select(Vector512.GreaterThan(v, V.Zero), v, V.Zero)), Vector512.Create(1000.0));

    private struct LeftShiftOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p * PowerOfTwo(ShiftCount(v));
    }

    private struct RightShiftOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p * PowerOfTwo(-ShiftCount(v));
    }

    private struct LogOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
        {
            V x = p * Quantum.Scale;
            V r = Vector512.Log(Fma(x, v, V.One)) * 65535.0 / Vector512.Log(v + V.One);
            return Select(Vector512.GreaterThanOrEqual(x, Vector512.Create(Quantum.Epsilon)), r, V.Zero);
        }
    }

    private struct MaxOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.MaxNative(p, v);
    }

    private struct MinOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Vector512.MinNative(p, v);
    }

    private struct MultiplyOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p * v;
    }

    private struct PowOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v)
        {
            V x = p * Quantum.Scale;
            V magnitude = Vector512.Exp(Vector512.Log(Vector512.Abs(x)) * v);
            V whole = Vector512.Floor(v), half = Vector512.Floor(whole * 0.5);
            V odd = ~Vector512.Equals(half + half, whole);
            V fraction = Vector512.GreaterThan(v - whole, Vector512.Create(Quantum.Epsilon));
            V r = Select(Vector512.LessThan(p, V.Zero) & (odd | fraction), -magnitude, magnitude) * 65535.0;
            return Select(Vector512.LessThanOrEqual(Vector512.Abs(v), Vector512.Create(Quantum.Epsilon)), V.Zero, r);
        }
    }

    private struct SquareOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Fma(p, p, v);
    }

    private struct SetOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => v;
    }

    private struct SubtractOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => p - v;
    }

    private struct ThresholdOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Select(Vector512.LessThanOrEqual(p, v), V.Zero, Vector512.Create(65535.0));
    }

    private struct ThresholdBlackOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Select(Vector512.LessThanOrEqual(p, v), V.Zero, p);
    }

    private struct ThresholdWhiteOp : IFold
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly V Invoke(V p, V v) => Select(Vector512.GreaterThan(p, v), Vector512.Create(65535.0), p);
    }

    // ---- -function

    private readonly struct Polynomial(double[] coefficients) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V x = sample * Quantum.Scale, r = V.Zero;
            foreach (double c in coefficients) r = Fma(r, x, Vector512.Create(c));
            return r * 65535.0;
        }
    }

    private readonly struct Sinusoid(double frequency, double phase, double amplitude, double bias) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V angle = Fma(sample, frequency * Quantum.Scale, Vector512.Create(phase / 360.0)) * (2.0 * Math.PI);
            return Fma(Vector512.Sin(angle), amplitude * 65535.0, Vector512.Create(bias * 65535.0));
        }
    }

    private readonly struct Arcsin(double width, double center, double range, double bias) : IDoubleOperation
    {
        private readonly double _scale = 2.0 * Quantum.SafeReciprocal(width);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V x = Vector512.Min(Vector512.Max((sample * Quantum.Scale - Vector512.Create(center)) * _scale, -V.One), V.One);
            return Fma(Asin(x), range / Math.PI * 65535.0, Vector512.Create(bias * 65535.0));
        }
    }

    private readonly struct Arctan(double slope, double center, double range, double bias) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V x = (sample * Quantum.Scale - Vector512.Create(center)) * (Math.PI * slope);
            return Fma(Atan2(x, V.One), range / Math.PI * 65535.0, Vector512.Create(bias * 65535.0));
        }
    }
}
