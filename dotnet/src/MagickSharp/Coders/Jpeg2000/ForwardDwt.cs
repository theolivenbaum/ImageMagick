// The filters are those of OpenJPEG 2.5.0 (dwt.c), BSD-2-Clause: licenses/openjpeg.txt. The schedule is our own.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Jpeg2000;

internal readonly struct Analysis53 : ISynthesis<int>
{
    private readonly struct High : ILiftingStep<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<int> Apply(Vector256<int> w, Vector256<int> a, Vector256<int> b) => w - (a + b >> 1);
        public int Apply(int w, int a, int b) => w - (a + b >> 1);
    }

    private readonly struct Low : ILiftingStep<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<int> Apply(Vector256<int> w, Vector256<int> a, Vector256<int> b) => w + (a + b + Vector256.Create(2) >> 2);
        public int Apply(int w, int a, int b) => w + (a + b + 2 >> 2);
    }

    public static int Steps => 2;

    public static void Rows(int step, Span<int> target, ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        if (step == 0) InverseDwt.Rows(target, a, b, new High()); else InverseDwt.Rows(target, a, b, new Low());
    }

    public static void Along(int step, Span<int> target, ReadOnlySpan<int> other, int count)
    {
        if (step == 0) InverseDwt.Along(target, other, count, new High()); else InverseDwt.Along(target, other, count, new Low());
    }

    public static void Load(ReadOnlySpan<int> source, Span<int> destination, bool high) => source.CopyTo(destination);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Scale(Vector256<int> v, bool high) => v;
    public static int Scale(int v, bool high) => v;
    public static int Single(int v, bool high) => high ? v * 2 : v;
}

internal readonly struct Analysis97 : ISynthesis<float>
{
    private const float K = 1.230174105f, InvK = (float)(1.0 / 1.230174105);

    private readonly struct Step(float c) : ILiftingStep<float>
    {
        private readonly float _c = c;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<float> Apply(Vector256<float> w, Vector256<float> a, Vector256<float> b) => w + (a + b) * Vector256.Create(_c);
        public float Apply(float w, float a, float b) => w + (a + b) * _c;
    }

    public static int Steps => 4;

    private static float Coefficient(int step) => step switch { 0 => -1.586134342f, 1 => -0.052980118f, 2 => 0.882911075f, _ => 0.443506852f };

    public static void Rows(int step, Span<float> target, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        => InverseDwt.Rows(target, a, b, new Step(Coefficient(step)));

    public static void Along(int step, Span<float> target, ReadOnlySpan<float> other, int count)
        => InverseDwt.Along(target, other, count, new Step(Coefficient(step)));

    public static void Load(ReadOnlySpan<float> source, Span<float> destination, bool high)
        => System.Numerics.Tensors.TensorPrimitives.Multiply(source, high ? K : InvK, destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Scale(Vector256<float> v, bool high) => v * Vector256.Create(high ? K : InvK);
    public static float Scale(float v, bool high) => v * (high ? K : InvK);
    public static float Single(float v, bool high) => v;
}

/// <summary>
/// The forward wavelet transform. The vertical lifting steps run over a ring of a few rows; each finished row is then
/// split and filtered horizontally and goes straight to its sub-bands, so that everything happens in the cache.
/// </summary>
internal static class ForwardDwt
{
    private const int Slack = 24;
    /// <summary>Rows of the ring: two new ones and those the lifting steps still need, as a power of two.</summary>
    private const int Ring = 8;

    /// <summary>
    /// Transforms <paramref name="samples"/> (of the size of <paramref name="levels"/>[^1], rows close together), which
    /// are overwritten, into the Mallat layout of the same size.
    /// </summary>
    public static void Run<T, TFilter>(T[] samples, T[] bands, J2kRect[] levels) where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        J2kRect full = levels[^1];
        int stride = full.Width;
        T[]? other = null;
        try
        {
            T[] source = samples;
            for (int r = levels.Length - 1; r > 0; r--)
            {
                J2kRect from = levels[r], low = levels[r - 1];
                // A narrow tile can lose all its columns on the way down. OpenJPEG 2.5.0 then still filters the empty rows when
                // they start at an odd column, which damages coefficients of the next higher level: its file is not lossless
                // where it should be (visibly so in the last tile column). This is not repeated here.
                if (from.Width == 0 || from.Height == 0) return;
                // The low half of the last level is final; before that the levels alternate between two buffers.
                T[] next = r == 1 ? bands : ReferenceEquals(source, samples)
                    ? other ??= ArrayPool<T>.Shared.Rent(Math.Max(low.Width * low.Height, 1)) : samples;
                int nextStride = r == 1 ? stride : low.Width;
                T[] input = source;
                RowParallel.ForRange(from.Height, from.Width * 6L, (y0, y1) =>
                    Level<T, TFilter>(input, next, nextStride, bands, stride, from, low, y0, y1));
                source = next;
            }
            if (levels.Length == 1) samples.AsSpan(0, full.Width * full.Height).CopyTo(bands);
        }
        finally
        {
            if (other is not null) ArrayPool<T>.Shared.Return(other);
        }
    }

    private static void Level<T, TFilter>(T[] source, T[] next, int nextStride, T[] bands, int bandStride, J2kRect from, J2kRect low,
        int y0, int y1) where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        int width = from.Width, height = from.Height, lowRows = low.Height, lowColumns = low.Width;
        int casX = from.X0 & 1, casY = from.Y0 & 1, steps = TFilter.Steps, line = (width + 1) / 2 + Slack;
        int first = Math.Max(0, y0 - steps), last = Math.Min(height, y1 + steps), done = y0;
        T[] scratch = ArrayPool<T>.Shared.Rent(2 * line + Ring * width);
        try
        {
            Span<T> l = scratch.AsSpan(0, line), h = scratch.AsSpan(line, line), ring = scratch.AsSpan(2 * line, Ring * width);
            for (int n = first; n < last + steps + 1; n++)
            {
                if (n < last) source.AsSpan(n * width, width).CopyTo(ring.Slice((n & Ring - 1) * width, width));
                if (height > 1)
                {
                    if ((n + casY & 1) != 0) continue;
                    // This low row completes the neighbours of the high row before it, that one those of the row before, ...
                    for (int step = 0; step < steps; step++)
                    {
                        int m = n - 1 - step;
                        if (m < first) break;
                        if (m >= last) continue;
                        int above = m > first ? m - 1 : m + 1, below = m + 1 < last ? m + 1 : m - 1;
                        TFilter.Rows(step, ring.Slice((m & Ring - 1) * width, width), ring.Slice((above & Ring - 1) * width, width),
                            ring.Slice((below & Ring - 1) * width, width));
                    }
                }
                else if (n > 0) break;
                for (; done < y1 && (height == 1 || done <= n - steps + 1); done++)
                {
                    bool high = (done + casY & 1) != 0;
                    int row = high ? lowRows + (done >> 1) : done >> 1;
                    Span<T> lowHalf = high ? bands.AsSpan(row * bandStride, lowColumns) : next.AsSpan(row * nextStride, lowColumns);
                    Line<T, TFilter>(ring.Slice((done & Ring - 1) * width, width), l, h, casX, lowHalf,
                        bands.AsSpan(row * bandStride + lowColumns, width - lowColumns), high, height > 1);
                }
            }
        }
        finally
        {
            ArrayPool<T>.Shared.Return(scratch);
        }
    }

    /// <summary>Scales one row as the vertical filter wants its result, then splits and filters it.</summary>
    private static void Line<T, TFilter>(ReadOnlySpan<T> row, Span<T> l, Span<T> h, int cas, Span<T> low, Span<T> high, bool highRow, bool scale)
        where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        if (row.Length == 1)
        {
            T v = scale ? TFilter.Scale(row[0], highRow) : TFilter.Single(row[0], highRow);
            if (cas == 0) low[0] = v; else high[0] = TFilter.Single(v, true);
            return;
        }
        // Samples start at index 1; index 0 and the one after the last hold the mirrored neighbours.
        Span<T> a = cas == 0 ? l[1..] : h[1..], b = cas == 0 ? h[1..] : l[1..];
        if (scale) Split<T, TFilter>(row, a, b, highRow);
        else
        {
            for (int x = 0; x < row.Length; x++)
            {
                T v = TFilter.Single(row[x], highRow);
                if ((x & 1) == 0) a[x >> 1] = v; else b[x >> 1] = v;
            }
        }
        for (int step = 0; step < TFilter.Steps; step++)
        {
            bool odd = (step & 1) == 0;
            Span<T> target = odd ? h : l, other = odd ? l : h;
            int count = odd ? high.Length : low.Length, n = row.Length - count;
            other[0] = other[1];
            other[n + 1] = other[n];
            TFilter.Along(step, target[1..], other[(odd == (cas == 0) ? 1 : 0)..], count);
        }
        TFilter.Load(l.Slice(1, low.Length), low, false);
        TFilter.Load(h.Slice(1, high.Length), high, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Split<T, TFilter>(ReadOnlySpan<T> row, Span<T> a, Span<T> b, bool highRow)
        where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        Vector256<int> even = Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7);
        while (row.Length >= 16)
        {
            Vector256<int> v0 = Vector256.Shuffle(TFilter.Scale(Vector256.Create(row), highRow).AsInt32(), even);
            Vector256<int> v1 = Vector256.Shuffle(TFilter.Scale(Vector256.Create(row[8..]), highRow).AsInt32(), even);
            Vector256.Create(v0.GetLower(), v1.GetLower()).As<int, T>().CopyTo(a);
            Vector256.Create(v0.GetUpper(), v1.GetUpper()).As<int, T>().CopyTo(b);
            row = row[16..];
            a = a[8..];
            b = b[8..];
        }
        for (int x = 0; x < row.Length; x++)
        {
            T v = TFilter.Scale(row[x], highRow);
            if ((x & 1) == 0) a[x >> 1] = v; else b[x >> 1] = v;
        }
    }
}
