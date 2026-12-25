using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// The ConvolveMorphology primitive of MagickCore/morphology.c: a weighted sum with the reflected kernel, colour weighted
/// by alpha. Each output row is accumulated a kernel element at a time over whole vectors of samples, so zero and NaN
/// elements cost nothing.
/// </summary>
internal static class Convolution
{
    /// <summary>Samples accumulated at a time, so the accumulator stays in L1.</summary>
    private const int Tile = 1024;

    /// <summary>
    /// Convolves with one kernel (its list is ignored). Returns whether any sample changed. Where the alpha weights sum to
    /// nothing, MorphologyApply leaves the colour sum alone; <paramref name="emptyWeight"/> is the divisor to use instead.
    /// </summary>
    public static bool Apply(Image source, Image target, Kernel kernel, double bias, double emptyWeight = 1.0)
    {
        double[] values = kernel.Values;
        int count = 0;
        double sum = 0, magnitude = 0, minimum = 0;
        foreach (double v in values)
        {
            if (double.IsNaN(v)) continue;
            sum += v;
            magnitude += Math.Abs(v);
            minimum = Math.Min(minimum, v);
            if (v != 0) count++;
        }
        Element[] elements = new Element[count];
        for (int i = 0, n = 0; i < values.Length; i++)
        {
            double v = values[values.Length - 1 - i];
            if (!double.IsNaN(v) && v != 0) elements[n++] = new(i / kernel.Width, i % kernel.Width, v);
        }
        bool zeroSum = Math.Abs(sum) <= Quantum.Epsilon * Math.Max(magnitude, 1.0);
        // Single precision keeps the error well below one quantum unless weights are large or alpha weights can cancel.
        bool wide = kernel.Precise || !(magnitude <= 8) || Math.Abs(bias) > 4 * Quantum.Range || (source.HasAlpha && (minimum < 0 || bias != 0));
        return wide
            ? Run<double>(source, target, kernel, elements, bias, zeroSum, emptyWeight)
            : Run<float>(source, target, kernel, elements, bias, zeroSum, emptyWeight);
    }

    private readonly record struct Element(int Row, int Column, double Weight);

    private static bool Run<T>(Image source, Image target, Kernel kernel, Element[] elements, double bias, bool zeroSum,
        double emptyWeight) where T : unmanaged, INumber<T>
    {
        bool[] update = new bool[source.Channels];
        source.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int changed = 0;
        RowParallel.ForRange(source.Height, (long)source.Stride * (elements.Length / 4 + 2), (from, to) =>
        {
            int ch = source.Channels, samples = source.Stride, vector = Vector512<T>.Count;
            int length = (samples + vector - 1) / vector * vector;
            bool different = false;
            T[] sums = ArrayPool<T>.Shared.Rent(length);
            T[] weights = ArrayPool<T>.Shared.Rent(elements.Length);
            int[] offsets = ArrayPool<int>.Shared.Rent(Math.Max(elements.Length, 1));
            using KernelRows<T> rows = new(source, kernel.Width, kernel.Height, kernel.Width - kernel.X - 1,
                kernel.Height - kernel.Y - 1, source.HasAlpha, byColumns: kernel.Width == 1);
            for (int i = 0; i < elements.Length; i++) weights[i] = T.CreateTruncating(elements[i].Weight);
            for (int y = from; y < to; y++)
            {
                rows.MoveTo(y);
                for (int i = 0, row = -1, start = 0; i < elements.Length; i++)
                {
                    if (elements[i].Row != row) start = rows.RowStart(y, row = elements[i].Row);
                    offsets[i] = start + elements[i].Column * ch;
                }
                for (int x = 0; x < length; x += Tile)
                {
                    Accumulate(sums.AsSpan(x, Math.Min(Tile, length - x)), rows.Ring[x..],
                        offsets.AsSpan(0, elements.Length), weights.AsSpan(0, elements.Length));
                }
                ReadOnlySpan<float> s = source.Row(y);
                Span<float> d = target.MutableRow(y);
                Finish(sums, length, d, ch, source.HasAlpha, T.CreateTruncating(bias), zeroSum,
                    T.CreateTruncating(emptyWeight));
                if (!all) RestoreChannels(s, d, update);
                different = different || !s.SequenceEqual(d);
            }
            ArrayPool<int>.Shared.Return(offsets);
            ArrayPool<T>.Shared.Return(weights);
            ArrayPool<T>.Shared.Return(sums);
            if (different) Volatile.Write(ref changed, 1);
        });
        return changed != 0;
    }

    /// <summary>Puts back the samples outside the channel mask.</summary>
    public static void RestoreChannels(ReadOnlySpan<float> source, Span<float> target, ReadOnlySpan<bool> update)
    {
        int ch = update.Length;
        for (int c = 0; c < ch; c++)
            if (!update[c]) for (int i = c; i < target.Length && i < source.Length; i += ch) target[i] = source[i];
    }

    /// <summary>sums[x] = sum of weights[k] * ring[offsets[k] + x]; the length is a multiple of the vector size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Accumulate<T>(Span<T> sums, ReadOnlySpan<T> ring, ReadOnlySpan<int> offsets, ReadOnlySpan<T> weights)
        where T : unmanaged, INumber<T>
    {
        sums.Clear();
        int n = sums.Length;
        for (; offsets.Length >= 4; offsets = offsets[4..], weights = weights[4..])
        {
            ReadOnlySpan<T> s0 = ring.Slice(offsets[0], n), s1 = ring.Slice(offsets[1], n),
                s2 = ring.Slice(offsets[2], n), s3 = ring.Slice(offsets[3], n);
            Vector512<T> w0 = Vector512.Create(weights[0]), w1 = Vector512.Create(weights[1]),
                w2 = Vector512.Create(weights[2]), w3 = Vector512.Create(weights[3]);
            for (int i = 0; i <= n - Vector512<T>.Count; i += Vector512<T>.Count)
            {
                Span<T> d = sums[i..];
                Vector512<T> v = Vector512.Create<T>(d);
                v = FilterSimd.MultiplyAdd(Vector512.Create(s0[i..]), w0, v);
                v = FilterSimd.MultiplyAdd(Vector512.Create(s1[i..]), w1, v);
                v = FilterSimd.MultiplyAdd(Vector512.Create(s2[i..]), w2, v);
                v = FilterSimd.MultiplyAdd(Vector512.Create(s3[i..]), w3, v);
                v.CopyTo(d);
            }
        }
        for (int k = 0; k < offsets.Length; k++)
        {
            ReadOnlySpan<T> s0 = ring.Slice(offsets[k], n);
            Vector512<T> w0 = Vector512.Create(weights[k]);
            for (int i = 0; i <= n - Vector512<T>.Count; i += Vector512<T>.Count)
            {
                Span<T> d = sums[i..];
                FilterSimd.MultiplyAdd(Vector512.Create(s0[i..]), w0, Vector512.Create<T>(d)).CopyTo(d);
            }
        }
    }

    /// <summary>Adds the bias, divides colour by the alpha weights and stores the row.</summary>
    private static void Finish<T>(T[] row, int length, Span<float> target, int channels, bool blend, T bias, bool zeroSum,
        T emptyWeight) where T : unmanaged, INumber<T>
    {
        Span<T> sums = row.AsSpan(0, length);
        if (blend)
        {
            T scale = T.CreateTruncating(Quantum.Scale), epsilon = T.CreateTruncating(Quantum.Epsilon);
            if (channels is 2 or 4)
            {
                Vector512<T> vb = Vector512.Create(bias), vs = Vector512.Create(scale), ve = Vector512.Create(epsilon),
                    one = Vector512<T>.One, alphaLanes = FilterSimd.AlphaLanes<T>(channels), empty = Vector512.Create(emptyWeight);
                for (Span<T> s = sums; s.Length >= Vector512<T>.Count; s = s[Vector512<T>.Count..])
                {
                    Vector512<T> v = Vector512.Create<T>(s), gamma = FilterSimd.SplatAlpha(v, channels) * vs;
                    gamma = Vector512.ConditionalSelect(Vector512.LessThan(Vector512.Abs(gamma), ve), empty, gamma);
                    Vector512<T> keep = zeroSum ? Vector512<T>.AllBitsSet : alphaLanes;
                    ((v + vb) / Vector512.ConditionalSelect(keep, one, gamma)).CopyTo(s);
                }
            }
            else
            {
                for (Span<T> s = sums; s.Length >= channels; s = s[channels..])
                {
                    T gamma = s[channels - 1] * scale;
                    if (zeroSum) gamma = T.One;
                    else if (T.Abs(gamma) < epsilon) gamma = emptyWeight;
                    for (int c = 0; c < channels - 1; c++) s[c] = (s[c] + bias) / gamma;
                    s[channels - 1] += bias;
                }
            }
        }
        else if (bias != T.Zero)
        {
            foreach (ref T v in sums) v += bias;
        }
        if (typeof(T) == typeof(float)) FilterSimd.ToQuantum(((float[])(object)row).AsSpan(0, target.Length), target);
        else FilterSimd.ToQuantum(((double[])(object)row).AsSpan(0, target.Length), target);
    }
}
