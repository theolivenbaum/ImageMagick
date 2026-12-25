// The filters are those of OpenJPEG 2.5.0 (dwt.c), BSD-2-Clause: licenses/openjpeg.txt. The schedule is our own.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Bounds of a resolution level of a tile component.</summary>
internal readonly record struct J2kRect(int X0, int Y0, int X1, int Y1)
{
    public int Width => X1 - X0;
    public int Height => Y1 - Y0;
}

/// <summary>One lifting step: the new value of a sample from its own and its two neighbours.</summary>
internal interface ILiftingStep<T> where T : unmanaged
{
    Vector256<T> Apply(Vector256<T> w, Vector256<T> a, Vector256<T> b);
    T Apply(T w, T a, T b);
}

/// <summary>A synthesis filter bank.</summary>
internal interface ISynthesis<T> where T : unmanaged
{
    /// <summary>Lifting steps, alternating between low and high samples.</summary>
    static abstract int Steps { get; }
    /// <summary>Applies a step to rows; all spans have the length of the target.</summary>
    static abstract void Rows(int step, Span<T> target, ReadOnlySpan<T> a, ReadOnlySpan<T> b);
    /// <summary>Applies a step to a row of one phase; the neighbours are at i and i + 1 of <paramref name="other"/>. May
    /// write up to seven samples past the count.</summary>
    static abstract void Along(int step, Span<T> target, ReadOnlySpan<T> other, int count);
    /// <summary>Copies a row and scales it as the filter wants its low or high input.</summary>
    static abstract void Load(ReadOnlySpan<T> source, Span<T> destination, bool high);
    static abstract Vector256<T> Scale(Vector256<T> v, bool high);
    static abstract T Scale(T v, bool high);
    /// <summary>What happens to a line of one sample.</summary>
    static abstract T Single(T v, bool high);
}

internal readonly struct Reversible53 : ISynthesis<int>
{
    private readonly struct Even : ILiftingStep<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<int> Apply(Vector256<int> w, Vector256<int> a, Vector256<int> b) => w - (a + b + Vector256.Create(2) >> 2);
        public int Apply(int w, int a, int b) => w - (a + b + 2 >> 2);
    }

    private readonly struct Odd : ILiftingStep<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<int> Apply(Vector256<int> w, Vector256<int> a, Vector256<int> b) => w + (a + b >> 1);
        public int Apply(int w, int a, int b) => w + (a + b >> 1);
    }

    public static int Steps => 2;

    public static void Rows(int step, Span<int> target, ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        if (step == 0) InverseDwt.Rows(target, a, b, new Even()); else InverseDwt.Rows(target, a, b, new Odd());
    }

    public static void Along(int step, Span<int> target, ReadOnlySpan<int> other, int count)
    {
        if (step == 0) InverseDwt.Along(target, other, count, new Even()); else InverseDwt.Along(target, other, count, new Odd());
    }

    public static void Load(ReadOnlySpan<int> source, Span<int> destination, bool high) => source.CopyTo(destination);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Scale(Vector256<int> v, bool high) => v;
    public static int Scale(int v, bool high) => v;
    public static int Single(int v, bool high) => high ? v / 2 : v;
}

internal readonly struct Irreversible97 : ISynthesis<float>
{
    private const float Alpha = -1.586134342f, Beta = -0.052980118f, Gamma = 0.882911075f, Delta = 0.443506852f;
    private const float K = 1.230174105f, TwoInvK = 1.625732422f;

    private readonly struct Step(float c) : ILiftingStep<float>
    {
        private readonly float _c = c;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<float> Apply(Vector256<float> w, Vector256<float> a, Vector256<float> b) => w + (a + b) * Vector256.Create(_c);
        public float Apply(float w, float a, float b) => w + (a + b) * _c;
    }

    public static int Steps => 4;

    private static float Coefficient(int step) => step switch { 0 => -Delta, 1 => -Gamma, 2 => -Beta, _ => -Alpha };

    public static void Rows(int step, Span<float> target, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        => InverseDwt.Rows(target, a, b, new Step(Coefficient(step)));

    public static void Along(int step, Span<float> target, ReadOnlySpan<float> other, int count)
        => InverseDwt.Along(target, other, count, new Step(Coefficient(step)));

    public static void Load(ReadOnlySpan<float> source, Span<float> destination, bool high)
        => System.Numerics.Tensors.TensorPrimitives.Multiply(source, high ? TwoInvK : K, destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Scale(Vector256<float> v, bool high) => v * Vector256.Create(high ? TwoInvK : K);
    public static float Scale(float v, bool high) => v * (high ? TwoInvK : K);
    public static float Single(float v, bool high) => v;
}

/// <summary>
/// The inverse wavelet transform. Rows are synthesised horizontally one by one, straight into the destination, and the
/// vertical lifting steps follow a few rows behind, so that everything happens in the cache. Bands of rows run in
/// parallel; each starts a few rows early in scratch memory to get its first rows right.
/// </summary>
internal static class InverseDwt
{
    /// <summary>Slack at the end of line buffers for whole vectors, and one mirrored sample at each side.</summary>
    private const int Slack = 24;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Rows<T, TStep>(Span<T> target, ReadOnlySpan<T> a, ReadOnlySpan<T> b, TStep step)
        where T : unmanaged where TStep : struct, ILiftingStep<T>
    {
        a = a[..target.Length];
        b = b[..target.Length];
        while (target.Length >= Vector256<T>.Count)
        {
            step.Apply(Vector256.Create<T>(target), Vector256.Create(a), Vector256.Create(b)).CopyTo(target);
            target = target[Vector256<T>.Count..];
            a = a[Vector256<T>.Count..];
            b = b[Vector256<T>.Count..];
        }
        for (int i = 0; i < target.Length; i++) target[i] = step.Apply(target[i], a[i], b[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Along<T, TStep>(Span<T> target, ReadOnlySpan<T> other, int count, TStep step)
        where T : unmanaged where TStep : struct, ILiftingStep<T>
    {
        for (int left = count; left > 0; left -= Vector256<T>.Count)
        {
            step.Apply(Vector256.Create<T>(target), Vector256.Create(other), Vector256.Create(other[1..])).CopyTo(target);
            target = target[Vector256<T>.Count..];
            other = other[Vector256<T>.Count..];
        }
    }

    /// <summary>
    /// Transforms the coefficients in Mallat layout in <paramref name="bands"/> up to resolution
    /// <paramref name="levels"/>[^1]. The result has the row stride of the destination.
    /// </summary>
    public static void Run<T, TFilter>(T[] bands, int bandStride, T[] destination, int stride, J2kRect[] levels)
        where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        J2kRect full = levels[^1];
        if (full.Width == 0 || full.Height == 0) return;
        if (levels.Length == 1)
        {
            for (int y = 0; y < full.Height; y++) bands.AsSpan(y * bandStride, full.Width).CopyTo(destination.AsSpan(y * stride));
            return;
        }
        T[]? other = null;
        try
        {
            T[] low = bands;
            int lowStride = bandStride;
            for (int r = 1; r < levels.Length; r++)
            {
                // Levels alternate between the destination and one more buffer, such that the last lands in the destination.
                bool direct = (levels.Length - 1 - r & 1) == 0;
                if (!direct) other ??= ArrayPool<T>.Shared.Rent(Math.Max(levels[^2].Width * levels[^2].Height, 1));
                T[] result = direct ? destination : other!;
                int resultStride = direct ? stride : levels[r].Width;
                J2kRect from = levels[r - 1], to = levels[r];
                if (to.Width == 0 || to.Height == 0) continue;
                T[] source = low;
                int sourceStride = lowStride;
                RowParallel.ForRange(to.Height, to.Width * 6L, (y0, y1) =>
                    Level<T, TFilter>(source, sourceStride, bands, bandStride, result, resultStride, from, to, y0, y1));
                (low, lowStride) = (result, resultStride);
            }
        }
        finally
        {
            if (other is not null) ArrayPool<T>.Shared.Return(other);
        }
    }

    private static void Level<T, TFilter>(T[] low, int lowStride, T[] bands, int bandStride, T[] result, int stride,
        J2kRect from, J2kRect to, int y0, int y1) where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        int width = to.Width, height = to.Height, lowRows = from.Height, lowColumns = from.Width;
        int casX = to.X0 & 1, casY = to.Y0 & 1, steps = TFilter.Steps;
        int first = Math.Max(0, y0 - steps), last = Math.Min(height, y1 + steps), line = (width + 1) / 2 + Slack;
        T[] scratch = ArrayPool<T>.Shared.Rent(2 * line + 2 * steps * width);
        try
        {
            Span<T> l = scratch.AsSpan(0, line), h = scratch.AsSpan(line, line);
            Span<T> outside = scratch.AsSpan(2 * line, 2 * steps * width);

            Span<T> Row(int n, Span<T> outside) => n < y0 ? outside.Slice((y0 - 1 - n) * width, width)
                : n >= y1 ? outside.Slice((steps + n - y1) * width, width) : result.AsSpan(n * stride, width);

            for (int n = first; n < last + steps; n++)
            {
                bool highRow = (n + casY & 1) != 0;
                if (n < last)
                {
                    int i = n >> 1;
                    ReadOnlySpan<T> lowHalf = highRow ? bands.AsSpan((lowRows + i) * bandStride, lowColumns) : low.AsSpan(i * lowStride, lowColumns);
                    ReadOnlySpan<T> highHalf = bands.AsSpan((highRow ? lowRows + i : i) * bandStride + lowColumns, width - lowColumns);
                    Line<T, TFilter>(lowHalf, highHalf, l, h, casX, Row(n, outside), highRow, height > 1);
                    if (height == 1 && highRow)
                    {
                        Span<T> row = Row(n, outside);
                        for (int x = 0; x < width; x++) row[x] = TFilter.Single(row[x], true);
                    }
                }
                if (!highRow || height == 1) continue;
                // This high row completes the neighbours of the low row before it, that one those of the row before, ...
                for (int step = 0; step < steps; step++)
                {
                    int m = n - 1 - step;
                    if (m < first) break;
                    if (m >= last) continue;
                    int above = m > first ? m - 1 : m + 1, below = m + 1 < last ? m + 1 : m - 1;
                    TFilter.Rows(step, Row(m, outside), Row(above, outside), Row(below, outside));
                }
            }
        }
        finally
        {
            ArrayPool<T>.Shared.Return(scratch);
        }
    }

    /// <summary>Synthesises one row and scales it for the vertical filter.</summary>
    private static void Line<T, TFilter>(ReadOnlySpan<T> low, ReadOnlySpan<T> high, Span<T> l, Span<T> h, int cas, Span<T> result,
        bool highRow, bool scale) where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        if (result.Length == 1)
        {
            T v = cas == 0 ? low[0] : TFilter.Single(high[0], true);
            result[0] = scale ? TFilter.Scale(v, highRow) : v;
            return;
        }
        // Samples start at index 1; index 0 and the one after the last hold the mirrored neighbours.
        TFilter.Load(low, l[1..], false);
        TFilter.Load(high, h[1..], true);
        for (int step = 0; step < TFilter.Steps; step++)
        {
            bool odd = (step & 1) != 0;
            Span<T> target = odd ? h : l, other = odd ? l : h;
            int count = odd ? high.Length : low.Length, n = low.Length + high.Length - count;
            other[0] = other[1];
            other[n + 1] = other[n];
            TFilter.Along(step, target[1..], other[(odd == (cas == 0) ? 1 : 0)..], count);
        }
        ReadOnlySpan<T> a = cas == 0 ? l[1..] : h[1..], b = cas == 0 ? h[1..] : l[1..];
        if (scale) Interleave<T, TFilter>(a, b, result, highRow);
        else
        {
            for (int x = 0; x < result.Length; x++) result[x] = (x & 1) == 0 ? a[x >> 1] : b[x >> 1];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave<T, TFilter>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, Span<T> result, bool highRow)
        where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        while (result.Length >= 16)
        {
            Vector256<int> va = Vector256.Create(a).AsInt32(), vb = Vector256.Create(b).AsInt32();
            Vector256<int> lo = Lossy.CodecSimd.UnpackLow(va, vb), hi = Lossy.CodecSimd.UnpackHigh(va, vb);
            TFilter.Scale(Vector256.Create(lo.GetLower(), hi.GetLower()).As<int, T>(), highRow).CopyTo(result);
            TFilter.Scale(Vector256.Create(lo.GetUpper(), hi.GetUpper()).As<int, T>(), highRow).CopyTo(result[8..]);
            result = result[16..];
            a = a[8..];
            b = b[8..];
        }
        for (int x = 0; x < result.Length; x++) result[x] = TFilter.Scale((x & 1) == 0 ? a[x >> 1] : b[x >> 1], highRow);
    }
}
