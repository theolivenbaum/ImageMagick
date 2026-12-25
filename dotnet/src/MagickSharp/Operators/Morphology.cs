using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public enum MorphologyMethod
{
    Undefined, Convolve, Correlate, Erode, Dilate, ErodeIntensity, DilateIntensity, IterativeDistance, Open, Close,
    OpenIntensity, CloseIntensity, Smooth, EdgeIn, EdgeOut, Edge, TopHat, BottomHat, HitAndMiss, Thinning, Thicken,
    Distance, Voronoi,
    // Option aliases.
    ErodeI = ErodeIntensity, DilateI = DilateIntensity, OpenI = OpenIntensity, CloseI = CloseIntensity,
    Hmt = HitAndMiss, HitNMiss = HitAndMiss,
}

internal static partial class BuiltinOperators
{
    static partial void RegisterMorphology(OperatorTable table)
    {
        table.Each("-morphology", 2, static (image, a) => Morphology.FromOption(image, a[0], a[1]));
        table.Each("-convolve", 1, static (image, a) =>
        {
            Kernel k = Kernel.Parse(a[0]);
            double sum = 0;
            foreach (double v in k.Values) sum += v;
            double gamma = 1.0 / (Math.Abs(sum) <= Quantum.Epsilon ? 1.0 : sum);
            foreach (ref double v in k.Values.AsSpan()) v *= gamma;
            Morphology.Apply(image, MorphologyMethod.Correlate, 1, k);
        });
    }
}

/// <summary>Port of the morphology methods of MagickCore/morphology.c.</summary>
public static class Morphology
{
    /// <summary>-morphology METHOD[:iterations] KERNEL.</summary>
    internal static void FromOption(Image image, string method, string kernel)
    {
        int p = 0;
        if (!OptionParser.TryEnum(Kernel.NextToken(method, ref p), out MorphologyMethod m) || m == MorphologyMethod.Undefined)
            throw new MagickException($"unrecognized morphology method '{method}'");
        int iterations = 1;
        Kernel.NextToken(method, ref p);
        if (p < method.Length && method[p] is ':' or ',') Kernel.NextToken(method, ref p);
        if (p < method.Length) iterations = OptionParser.Integer(method[p..]);
        Apply(image, m, iterations, Kernel.Parse(kernel));
    }

    /// <summary>
    /// MorphologyImage(): honours the convolve:bias, convolve:scale and morphology:compose settings, then replaces the
    /// image's pixels with the result.
    /// </summary>
    public static void Apply(Image image, MorphologyMethod method, int iterations, Kernel kernel)
    {
        if (method is MorphologyMethod.Distance or MorphologyMethod.Voronoi && MetaPlanes.Split(image, plane => Apply(plane, method, iterations, kernel))) return;
        Dictionary<string, string> settings = image.Attributes.Artifacts;
        double bias = 0;
        if (method is MorphologyMethod.Convolve or MorphologyMethod.Correlate)
        {
            if (settings.TryGetValue("convolve:bias", out string? b)) bias = OptionParser.NumberOrPercent(b, Quantum.Range + 1.0);
            if (settings.TryGetValue("convolve:scale", out string? scale))
            {
                kernel = kernel.Clone();
                kernel.Scale(scale);
            }
        }
        settings.TryGetValue("morphology:compose", out string? compose);
        Image? result = Compute(image, method, iterations, kernel, compose, bias);
        if (result is not null) image.ReplacePixels(result);
    }

    /// <summary>MorphologyApply(). Returns null when there is nothing to do; the source is left alone.</summary>
    internal static Image? Compute(Image image, MorphologyMethod method, int iterations, Kernel kernel, string? compose = null,
        double bias = 0)
    {
        if (iterations == 0) return null;
        int kernelLimit = iterations < 0 ? Math.Max(image.Width, image.Height) : iterations, methodLimit = 1, stages = 1;
        ComposeOperator? composite = null;
        switch (method)
        {
            case MorphologyMethod.Smooth: stages = 4; break;
            case MorphologyMethod.Open or MorphologyMethod.OpenIntensity or MorphologyMethod.TopHat
                or MorphologyMethod.Close or MorphologyMethod.CloseIntensity or MorphologyMethod.BottomHat
                or MorphologyMethod.Edge:
                stages = 2;
                break;
            case MorphologyMethod.HitAndMiss or MorphologyMethod.Thinning or MorphologyMethod.Thicken:
                if (method == MorphologyMethod.HitAndMiss) composite = ComposeOperator.Lighten;
                (methodLimit, kernelLimit) = (kernelLimit, 1);
                break;
            case MorphologyMethod.Distance or MorphologyMethod.Voronoi:
            {
                Image passes = DistancePasses.Apply(image, kernel);
                if (method == MorphologyMethod.Voronoi) CopyAlpha(image, passes);
                return passes;
            }
        }
        if (compose is not null)
        {
            // An unknown name only warns in the original and keeps the method's default.
            if (OptionParser.TryEnum(compose, out ComposeOperator _)
                || compose.ToLowerInvariant() is "add" or "subtract" or "minus" or "copy-opacity" or "copyopacity")
            {
                ComposeOperator op = ComposeOperators.Parse(compose);
                if (op == ComposeOperator.None) composite = null;
                else if (op != ComposeOperator.Undefined) composite = op;
            }
        }
        Kernel? reflected = method is MorphologyMethod.Correlate or MorphologyMethod.Close or MorphologyMethod.CloseIntensity
            or MorphologyMethod.BottomHat or MorphologyMethod.Smooth ? kernel.Reflected() : null;

        Image current = image;
        Image? work = null, result = null;
        bool methodChanged = true;
        for (int loop = 0; loop < methodLimit && methodChanged; loop++)
        {
            methodChanged = false;
            Kernel? r = reflected;
            for (Kernel? k = kernel; k is not null; k = k.Next, r = r?.Next)
            {
                Image? saved = null;
                for (int stage = 1; stage <= stages; stage++)
                {
                    (MorphologyMethod primitive, bool reflect) = Primitive(method, stage);
                    if (method == MorphologyMethod.Edge && stage == 2) (saved, current) = (current, image);
                    Kernel selected = reflect ? r! : k;
                    bool changed = true;
                    for (int i = 0; i < kernelLimit && changed; i++)
                    {
                        if (work is null)
                        {
                            work = image.CloneEmpty(image.Width, image.Height);
                            work.SetMetaChannels(image.MetaChannels);
                        }
                        changed = ApplyPrimitive(current, work, primitive, selected, bias);
                        // The other methods treat meta channels like colours. These choose whole pixels.
                        if (primitive is not (MorphologyMethod.ErodeIntensity or MorphologyMethod.DilateIntensity))
                            changed |= ApplyToMeta(current, work, primitive, selected, bias);
                        methodChanged |= changed;
                        work.Synchronize();
                        (work, current) = (current, work);
                        if (work == image) work = null;
                    }
                }
                if (method is MorphologyMethod.EdgeIn or MorphologyMethod.EdgeOut or MorphologyMethod.TopHat
                    or MorphologyMethod.BottomHat)
                    Compositor.Composite(current, image, ComposeOperator.Difference, clipToSelf: true, 0, 0);
                else if (saved is not null)
                {
                    Compositor.Composite(current, saved, ComposeOperator.Difference, clipToSelf: true, 0, 0);
                    saved.Dispose();
                }
                if (kernel.Next is null || composite is null) result = current;
                else if (result is null) (result, current) = (current, image);
                else
                {
                    Compositor.Composite(result, current, composite.Value, clipToSelf: true, 0, 0);
                    current.Dispose();
                    current = image;
                }
            }
        }
        if (current != result && current != image) current.Dispose();
        work?.Dispose();
        return result;
    }

    /// <summary>Voronoi results carry the source's alpha, or its intensity when it has none (CopyAlpha composite).</summary>
    private static void CopyAlpha(Image source, Image target)
    {
        target.AddAlpha();
        double[] alpha = ArrayPool<double>.Shared.Rent(source.Width);
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<float> s = source.Row(y);
            Span<float> d = target.MutableRow(y);
            if (!source.HasAlpha) FilterIntensity.Row(source, y, alpha);
            for (int x = 0, i = target.AlphaIndex; x < source.Width; x++, i += target.Channels)
                d[i] = source.HasAlpha ? s[i] : Quantum.ClampPixel(alpha[x]);
        }
        ArrayPool<double>.Shared.Return(alpha);
    }

    /// <summary>The primitive for a stage of a compound method, and whether it takes the reflected kernel.</summary>
    private static (MorphologyMethod, bool Reflect) Primitive(MorphologyMethod method, int stage) => method switch
    {
        MorphologyMethod.EdgeIn => (MorphologyMethod.Erode, false),
        MorphologyMethod.EdgeOut => (MorphologyMethod.Dilate, false),
        MorphologyMethod.Open or MorphologyMethod.TopHat
            => (stage == 1 ? MorphologyMethod.Erode : MorphologyMethod.Dilate, false),
        MorphologyMethod.OpenIntensity
            => (stage == 1 ? MorphologyMethod.ErodeIntensity : MorphologyMethod.DilateIntensity, false),
        MorphologyMethod.Close or MorphologyMethod.BottomHat
            => (stage == 1 ? MorphologyMethod.Dilate : MorphologyMethod.Erode, true),
        MorphologyMethod.CloseIntensity
            => (stage == 1 ? MorphologyMethod.DilateIntensity : MorphologyMethod.ErodeIntensity, true),
        MorphologyMethod.Smooth
            => (stage is 1 or 4 ? MorphologyMethod.Erode : MorphologyMethod.Dilate, stage > 2),
        MorphologyMethod.Edge => (stage == 1 ? MorphologyMethod.Dilate : MorphologyMethod.Erode, false),
        MorphologyMethod.Correlate => (MorphologyMethod.Convolve, true),
        _ => (method, false),
    };

    private static bool ApplyToMeta(Image source, Image target, MorphologyMethod method, Kernel kernel, double bias)
    {
        bool changed = false;
        for (int m = 0; m < source.MetaChannels; m++)
        {
            using Image from = MetaPlanes.Unmasked(source, m, withAlpha: true), to = from.CloneEmpty(from.Width, from.Height);
            changed |= ApplyPrimitive(from, to, method, kernel, bias);
            to.Synchronize();
            target.SetMetaPlane(m, to);
        }
        return changed;
    }

    private static bool ApplyPrimitive(Image source, Image target, MorphologyMethod method, Kernel kernel, double bias)
        => method switch
        {
            MorphologyMethod.Convolve => Convolution.Apply(source, target, kernel, bias),
            MorphologyMethod.Erode or MorphologyMethod.Dilate
                => Extrema.Apply(source, target, kernel, method == MorphologyMethod.Dilate),
            MorphologyMethod.ErodeIntensity or MorphologyMethod.DilateIntensity
                => PickByIntensity(source, target, kernel, method == MorphologyMethod.DilateIntensity),
            MorphologyMethod.IterativeDistance => IterativeDistance(source, target, kernel),
            _ => Match(source, target, kernel, method),
        };

    /// <summary>
    /// HitAndMiss, Thinning and Thicken: smallest foreground sample minus largest background sample, never negative.
    /// </summary>
    private static bool Match(Image source, Image target, Kernel kernel, MorphologyMethod method)
    {
        List<(int Row, int Column)> foreground = [], background = [];
        for (int i = 0; i < kernel.Values.Length; i++)
        {
            double v = kernel.Values[i];
            if (v > 0.7) foreground.Add((i / kernel.Width, i % kernel.Width));
            else if (v < 0.3) background.Add((i / kernel.Width, i % kernel.Width));
        }
        bool[] update = new bool[source.Channels];
        source.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int changed = 0;
        RowParallel.ForRange(source.Height, (long)source.Stride * (kernel.Values.Length / 4 + 2), (from, to) =>
        {
            int ch = source.Channels, samples = source.Stride, length = (samples + 15) & ~15;
            bool different = false;
            float[] low = ArrayPool<float>.Shared.Rent(length), high = ArrayPool<float>.Shared.Rent(length);
            using KernelRows<float> rows = new(source, kernel.Width, kernel.Height, kernel.X, kernel.Y);
            for (int y = from; y < to; y++)
            {
                rows.MoveTo(y);
                low.AsSpan(0, length).Fill(Quantum.Range);
                high.AsSpan(0, length).Clear();
                foreach ((int v, int u) in foreground)
                    Minimum(low.AsSpan(0, length), rows.Ring[(rows.RowStart(y, v) + u * ch)..]);
                foreach ((int v, int u) in background)
                    Maximum(high.AsSpan(0, length), rows.Ring[(rows.RowStart(y, v) + u * ch)..]);
                ReadOnlySpan<float> s = source.Row(y);
                Span<float> d = target.MutableRow(y);
                for (int i = 0; i <= samples - 16; i += 16)
                {
                    Vector512<float> match = Vector512.Max(Vector512.Create<float>(low.AsSpan(i))
                        - Vector512.Create<float>(high.AsSpan(i)), Vector512<float>.Zero), p = Vector512.Create(s[i..]);
                    if (method == MorphologyMethod.Thinning) match = p - match;
                    else if (method == MorphologyMethod.Thicken) match = p + match;
                    match.CopyTo(d[i..]);
                }
                for (int i = samples & ~15; i < samples; i++)
                {
                    float match = MathF.Max(low[i] - high[i], 0f);
                    d[i] = method == MorphologyMethod.Thinning ? s[i] - match
                        : method == MorphologyMethod.Thicken ? s[i] + match : match;
                }
                if (!all) Convolution.RestoreChannels(s, d, update);
                different = different || !s.SequenceEqual(d);
            }
            ArrayPool<float>.Shared.Return(low);
            ArrayPool<float>.Shared.Return(high);
            if (different) Volatile.Write(ref changed, 1);
        });
        return changed != 0;
    }

    private static void Minimum(Span<float> target, ReadOnlySpan<float> source)
    {
        source = source[..target.Length];
        for (int i = 0; i <= target.Length - 16; i += 16)
            Vector512.MinNative(Vector512.Create(source[i..]), Vector512.Create<float>(target[i..])).CopyTo(target[i..]);
    }

    private static void Maximum(Span<float> target, ReadOnlySpan<float> source)
    {
        source = source[..target.Length];
        for (int i = 0; i <= target.Length - 16; i += 16)
            Vector512.MaxNative(Vector512.Create(source[i..]), Vector512.Create<float>(target[i..])).CopyTo(target[i..]);
    }

    /// <summary>target = min(target, source + add).</summary>
    internal static void MinimumOfSum(Span<float> target, ReadOnlySpan<float> source, float add)
    {
        source = source[..target.Length];
        Vector512<float> k = Vector512.Create(add);
        int i = 0;
        for (; i <= target.Length - 16; i += 16)
            Vector512.MinNative(Vector512.Create(source[i..]) + k, Vector512.Create<float>(target[i..])).CopyTo(target[i..]);
        for (; i < target.Length; i++) if (source[i] + add < target[i]) target[i] = source[i] + add;
    }

    /// <summary>The smallest neighbour plus its kernel value, with the reflected kernel.</summary>
    private static bool IterativeDistance(Image source, Image target, Kernel kernel)
    {
        bool[] update = new bool[source.Channels];
        source.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int changed = 0;
        RowParallel.ForRange(source.Height, (long)source.Stride * (kernel.Values.Length / 4 + 2), (from, to) =>
        {
            int ch = source.Channels, w = kernel.Width;
            bool different = false;
            using KernelRows<float> rows = new(source, w, kernel.Height, w - kernel.X - 1, kernel.Height - kernel.Y - 1);
            for (int y = from; y < to; y++)
            {
                rows.MoveTo(y);
                ReadOnlySpan<float> s = source.Row(y);
                Span<float> d = target.MutableRow(y);
                s.CopyTo(d);
                for (int i = 0; i < kernel.Values.Length; i++)
                {
                    double k = kernel.Values[kernel.Values.Length - 1 - i];
                    if (!double.IsNaN(k)) MinimumOfSum(d, rows.Ring[(rows.RowStart(y, i / w) + i % w * ch)..], (float)k);
                }
                if (!all) Convolution.RestoreChannels(s, d, update);
                different = different || !s.SequenceEqual(d);
            }
            if (different) Volatile.Write(ref changed, 1);
        });
        return changed != 0;
    }

    /// <summary>
    /// ErodeIntensity and DilateIntensity: the neighbour of least or greatest intensity, the first one in kernel order
    /// when several tie. Erode uses the kernel as is, dilate its reflection.
    /// </summary>
    private static bool PickByIntensity(Image source, Image target, Kernel kernel, bool dilate)
    {
        int kw = kernel.Width, kh = kernel.Height;
        int offsetX = dilate ? kw - kernel.X - 1 : kernel.X, offsetY = dilate ? kh - kernel.Y - 1 : kernel.Y;
        List<int> elements = [];
        for (int i = 0; i < kernel.Values.Length; i++)
            if (kernel.Values[dilate ? kernel.Values.Length - 1 - i : i] >= 0.5) elements.Add(i);
        bool[] update = new bool[source.Channels];
        source.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int changed = 0, meta = source.MetaChannels;
        Image[] planes = MetaPlanes.All(source, withAlpha: false);
        RowParallel.ForRange(source.Height, (long)source.Width * (elements.Count / 2 + 2 + meta), (from, to) =>
        {
            int ch = source.Channels, width = source.Width, padded = width + kw - 1, stride = padded + 8;
            bool different = false;
            using KernelRows<float> rows = new(source, kw, kh, offsetX, offsetY);
            KernelRows<float>[] others = Array.ConvertAll(planes, plane => new KernelRows<float>(plane, kw, kh, offsetX, offsetY));
            double[] intensity = ArrayPool<double>.Shared.Rent(checked(stride * kh));
            double[] best = ArrayPool<double>.Shared.Rent(width + 8);
            long[] index = ArrayPool<long>.Shared.Rent(width + 8);
            int loaded = from - offsetY;
            for (int y = from; y < to; y++)
            {
                rows.MoveTo(y);
                for (int v = Math.Max(0, loaded - (y - offsetY)); v < kh; v++)
                {
                    int start = rows.RowStart(y, v);
                    FilterIntensity.Row(rows.Ring.Slice(start, padded * ch), ch, source.ColorChannels, source.Colorspace,
                        source.Attributes.Intensity, intensity.AsSpan(start / rows.Stride * stride, padded), source.HasHiddenChannels);
                }
                loaded = y - offsetY + kh;
                best.AsSpan(0, width + 8).Fill(dilate ? double.MinValue : double.MaxValue);
                index.AsSpan(0, width + 8).Fill(-1);
                foreach (int e in elements)
                {
                    int slot = rows.RowStart(y, e / kw) / rows.Stride;
                    Select(best.AsSpan(0, width + 8), index.AsSpan(0, width + 8),
                        intensity.AsSpan(slot * stride + e % kw, width), (long)slot * rows.Stride + e % kw * ch, dilate);
                }
                ReadOnlySpan<float> s = source.Row(y), ring = rows.Ring;
                Span<float> d = target.MutableRow(y);
                for (int x = 0, i = 0; x < width; x++, i += ch)
                {
                    ReadOnlySpan<float> p = index[x] < 0 ? s.Slice(i, ch) : ring.Slice((int)index[x] + i, ch);
                    for (int c = 0; c < p.Length; c++) d[i + c] = p[c];
                }
                if (!all) Convolution.RestoreChannels(s, d, update);
                different = different || !s.SequenceEqual(d);
                for (int m = 0; m < others.Length; m++)
                {
                    others[m].MoveTo(y);
                    ReadOnlySpan<float> own = source.MetaRow(m, y), near = others[m].Ring;
                    Span<float> q = target.MutableMetaRow(m, y);
                    own.CopyTo(q);
                    if (!source.UpdatesMeta(m)) continue;
                    for (int x = 0; x < width; x++)
                        if (index[x] >= 0) q[x] = near[(int)(index[x] / rows.Stride) * others[m].Stride + (int)(index[x] % rows.Stride) / ch + x];
                    different = different || !own.SequenceEqual(q);
                }
            }
            foreach (KernelRows<float> other in others) other.Dispose();
            ArrayPool<double>.Shared.Return(intensity);
            ArrayPool<double>.Shared.Return(best);
            ArrayPool<long>.Shared.Return(index);
            if (different) Volatile.Write(ref changed, 1);
        });
        foreach (Image plane in planes) plane.Dispose();
        return changed != 0;
    }

    /// <summary>Where the candidate beats the best so far, takes it and its origin.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Select(Span<double> best, Span<long> index, ReadOnlySpan<double> candidate, long origin, bool largest)
    {
        Vector512<long> o = Vector512.Create(origin);
        int i = 0;
        for (; i <= candidate.Length - 8; i += 8)
        {
            Vector512<double> c = Vector512.Create(candidate[i..]), b = Vector512.Create<double>(best[i..]);
            Vector512<double> better = largest ? Vector512.GreaterThan(c, b) : Vector512.LessThan(c, b);
            Vector512.ConditionalSelect(better, c, b).CopyTo(best[i..]);
            Vector512.ConditionalSelect(better.AsInt64(), o, Vector512.Create<long>(index[i..])).CopyTo(index[i..]);
        }
        for (; i < candidate.Length; i++)
            if (largest ? candidate[i] > best[i] : candidate[i] < best[i]) (best[i], index[i]) = (candidate[i], origin);
    }
}
