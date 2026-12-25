using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// Flat erode and dilate: MorphologyExtremaPrimitive() in MagickCore/morphology.c. The kernel is split into horizontal
/// runs. For each image row a table holds the extrema over 1, 2, 4, ... pixels, so two entries cover a run of any
/// length and the cost depends on the number of runs, not on the kernel area.
/// </summary>
internal static class Extrema
{
    private const int MaxRows = 32;

    private readonly record struct Run(int Row, int Level, int First, int Last);

    private interface IPick
    {
        static abstract float Neutral { get; }
        static abstract Vector512<float> Of(Vector512<float> a, Vector512<float> b);
    }

    private readonly struct Largest : IPick
    {
        public static float Neutral => float.NegativeInfinity;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<float> Of(Vector512<float> a, Vector512<float> b) => Vector512.MaxNative(a, b);
    }

    private readonly struct Smallest : IPick
    {
        public static float Neutral => float.PositiveInfinity;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<float> Of(Vector512<float> a, Vector512<float> b) => Vector512.MinNative(a, b);
    }

    /// <summary>Returns whether any sample changed.</summary>
    public static bool Apply(Image source, Image target, Kernel kernel, bool dilate)
        => dilate
            ? Apply<Largest>(source, target, kernel, Runs(kernel, true), kernel.Width - kernel.X - 1,
                kernel.Height - kernel.Y - 1)
            : Apply<Smallest>(source, target, kernel, Runs(kernel, false), kernel.X, kernel.Y);

    /// <summary>GetKernelRuns(): the dilate kernel is reflected, the erode kernel is not.</summary>
    private static Run[] Runs(Kernel kernel, bool dilate)
    {
        List<Run> runs = [];
        int w = kernel.Width, n = kernel.Values.Length;
        for (int v = 0; v < kernel.Height; v++)
            for (int u = 0, length = 0; u <= w; u++)
            {
                if (u < w)
                {
                    double value = kernel.Values[dilate ? n - 1 - (v * w + u) : v * w + u];
                    if (dilate ? value > 0.5 : value >= 0.5) { length++; continue; }
                }
                if (length == 0) continue;
                int level = BitOperations.Log2((uint)length);
                runs.Add(new(v, level, u - length, u - (1 << level)));
                length = 0;
            }
        return [.. runs];
    }

    private static bool Apply<TPick>(Image source, Image target, Kernel kernel, Run[] runs, int offsetX, int offsetY)
        where TPick : struct, IPick
    {
        bool[] update = new bool[source.Channels];
        source.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int levels = 1;
        foreach (Run r in runs) levels = Math.Max(levels, r.Level + 1);
        int changed = 0;
        RowParallel.ForRange(source.Height, (long)source.Stride * (runs.Length / 2 + 2), (from, to) =>
        {
            int ch = source.Channels, width = source.Width + kernel.Width - 1, samples = source.Stride;
            int stride = checked(width * ch + 2 * Vector512<float>.Count);
            int blockRows = Math.Min(MaxRows, to - from);
            bool different = false;
            float[] tableArray = ArrayPool<float>.Shared.Rent(checked(levels * stride));
            float[] extremaArray = ArrayPool<float>.Shared.Rent(checked(blockRows * stride));
            Span<float> table = tableArray, extrema = extremaArray;
            for (int y = from; y < to; y += blockRows)
            {
                int rows = Math.Min(blockRows, to - y);
                extrema[..(rows * stride)].Fill(TPick.Neutral);
                // Add each image row to the extrema of the rows whose neighbourhood has it.
                for (int v = 0; v < rows + kernel.Height - 1; v++)
                {
                    VirtualPixels.CopyRow(source, -offsetX, y - offsetY + v, width, table);
                    table.Slice(width * ch, stride - width * ch).Fill(TPick.Neutral);
                    RemoveNaN<TPick>(table[..stride]);
                    for (int level = 1; level < levels; level++)
                    {
                        Span<float> previous = table.Slice((level - 1) * stride, stride);
                        int n = (width + 1 - (1 << level)) * ch;
                        Combine<TPick>(previous[(ch << (level - 1))..], previous, table.Slice(level * stride, stride), n);
                    }
                    foreach (Run run in runs)
                    {
                        if (run.Row > v) break;
                        int r = v - run.Row;
                        if (r >= rows) continue;
                        Span<float> q = table.Slice(run.Level * stride, stride), e = extrema.Slice(r * stride, stride);
                        if (run.First == run.Last) Combine<TPick>(q[(run.First * ch)..], e, e, samples);
                        else Combine<TPick>(q[(run.First * ch)..], q[(run.Last * ch)..], e, samples, accumulate: true);
                    }
                }
                for (int r = 0; r < rows; r++)
                {
                    ReadOnlySpan<float> s = source.Row(y + r);
                    Span<float> d = target.MutableRow(y + r);
                    Finish<TPick>(s, extrema.Slice(r * stride, samples), d);
                    if (!all) Convolution.RestoreChannels(s, d, update);
                    different = different || !s.SequenceEqual(d);
                }
            }
            ArrayPool<float>.Shared.Return(tableArray);
            ArrayPool<float>.Shared.Return(extremaArray);
            if (different) Volatile.Write(ref changed, 1);
        });
        return changed != 0;
    }

    private static void RemoveNaN<TPick>(Span<float> row) where TPick : struct, IPick
    {
        Vector512<float> neutral = Vector512.Create(TPick.Neutral);
        for (; row.Length >= Vector512<float>.Count; row = row[Vector512<float>.Count..])
        {
            Vector512<float> v = Vector512.Create<float>(row);
            Vector512.ConditionalSelect(Vector512.Equals(v, v), v, neutral).CopyTo(row);
        }
    }

    /// <summary>
    /// target = pick(a, b), or pick(target, a, b). Whole vectors are processed, so up to 15 samples beyond
    /// <paramref name="count"/> are touched; every caller has that much slack.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Combine<TPick>(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> target, int count,
        bool accumulate = false) where TPick : struct, IPick
    {
        int n = (count + 15) & ~15;
        a = a[..n];
        b = b[..n];
        target = target[..n];
        if (accumulate)
        {
            for (int i = 0; i <= n - 16; i += 16)
            {
                Span<float> t = target[i..];
                TPick.Of(TPick.Of(Vector512.Create(a[i..]), Vector512.Create(b[i..])), Vector512.Create<float>(t)).CopyTo(t);
            }
            return;
        }
        for (int i = 0; i <= n - 16; i += 16)
            TPick.Of(Vector512.Create(a[i..]), Vector512.Create(b[i..])).CopyTo(target[i..]);
    }

    /// <summary>
    /// Erode includes the pixel itself even if the kernel does not; dilate is zero if the kernel selects no pixel.
    /// </summary>
    private static void Finish<TPick>(ReadOnlySpan<float> source, ReadOnlySpan<float> extrema, Span<float> target)
        where TPick : struct, IPick
    {
        bool dilate = typeof(TPick) == typeof(Largest);
        for (; source.Length >= 16; source = source[16..], extrema = extrema[16..], target = target[16..])
        {
            Vector512<float> e = Vector512.Create(extrema);
            Vector512<float> v = dilate
                ? e & Vector512.GreaterThan(e, Vector512.Create(float.NegativeInfinity))
                : Vector512.MinNative(e, Vector512.Create(source));
            (v & Vector512.Equals(v, v)).CopyTo(target);
        }
        for (int i = 0; i < source.Length; i++)
        {
            float v = extrema[i];
            if (dilate) { if (!(v > float.NegativeInfinity)) v = 0f; }
            else if (!(v < source[i])) v = source[i];
            target[i] = float.IsNaN(v) ? 0f : v;
        }
    }
}
