using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// WaveletDenoiseImage (visual-effects.c): splits each colour channel into five levels of detail with a hat-shaped
/// low-pass filter and shrinks the detail that is below the noise expected at that level.
/// </summary>
internal static class WaveletDenoise
{
    private static ReadOnlySpan<float> NoiseLevels => [0.8002f, 0.2735f, 0.1202f, 0.0585f, 0.0291f];

    public static void Apply(Image image, double threshold, double softness)
    {
        int width = image.Width, height = image.Height, ch = image.Channels, count = checked(width * height);
        int levels = 5;
        while (levels > 0 && 1 << (levels - 1) >= Math.Min(width, height)) levels--;
        if (levels == 0) return;
        // The sum of the kept detail, the current approximation, the next one, and rows filtered in one direction only.
        float[] kept = ArrayPool<float>.Shared.Rent(count), current = ArrayPool<float>.Shared.Rent(count),
            next = ArrayPool<float>.Shared.Rent(count), partial = ArrayPool<float>.Shared.Rent(count);
        using Image original = image.Clone();
        for (int c = 0; c < Math.Min(image.ColorChannels, 3); c++)
        {
            int channel = c;
            RowParallel.For(height, width, y =>
            {
                ReadOnlySpan<float> s = original.Row(y);
                Span<float> d = current.AsSpan(y * width, width);
                for (int x = 0, i = channel; x < d.Length && i < s.Length; x++, i += ch) d[x] = s[i];
                kept.AsSpan(y * width, width).Clear();
            });
            for (int level = 0; level < levels; level++)
            {
                int scale = 1 << level;
                double magnitude = threshold * NoiseLevels[level];
                (float[] source, float[] low) = (current, next);
                RowParallel.For(height, width, y => HatRow(source.AsSpan(y * width, width), partial.AsSpan(y * width, width), scale));
                RowParallel.For(height, width * 2, y =>
                {
                    (int above, int below) = Neighbours(y, height, scale);
                    Shrink(source.AsSpan(y * width, width), partial.AsSpan(y * width, width), partial.AsSpan(above * width, width),
                        partial.AsSpan(below * width, width), low.AsSpan(y * width, width), kept.AsSpan(y * width, width),
                        (float)magnitude, (float)(magnitude - softness * magnitude), (float)softness);
                });
                (current, next) = (next, current);
            }
            RowParallel.For(height, width, y =>
            {
                Span<float> d = image.MutableRow(y);
                ReadOnlySpan<float> k = kept.AsSpan(y * width, width), l = current.AsSpan(y * width, width);
                for (int x = 0, i = channel; x < k.Length && x < l.Length && i < d.Length; x++, i += ch)
                    d[i] = Quantum.FromDouble((double)k[x] + l[x]);
            });
            image.Synchronize();
        }
        ArrayPool<float>.Shared.Return(kept);
        ArrayPool<float>.Shared.Return(current);
        ArrayPool<float>.Shared.Return(next);
        ArrayPool<float>.Shared.Return(partial);
    }

    /// <summary>
    /// The samples a position is averaged with: <paramref name="scale"/> away on both sides, mirrored at the ends. The
    /// original reads past the row or column when it is shorter than twice the scale, which happens when the shorter side of
    /// the image is under 32 pixels and no power of two. In most of those sizes it gets as far as memory it never wrote, so
    /// that its result depends on what the heap holds; here the position is clamped instead.
    /// </summary>
    private static (int Before, int After) Neighbours(int i, int extent, int scale)
    {
        if (i < scale) return (scale - i, Math.Min(scale + i, extent - 1));
        return i < extent - scale ? (i - scale, i + scale) : (i - scale, Math.Max(2 * extent - 2 - scale - i, 0));
    }

    private static void HatRow(ReadOnlySpan<float> s, Span<float> d, int scale)
    {
        int n = s.Length, x = 0;
        d = d[..n];
        for (; x < Math.Min(scale, n); x++) Edge(s, d, x);
        for (; x <= n - scale - 16; x += 16)
        {
            Vector512<float> v = Vector512.Create(s[x..]);
            (Vector512.Create(0.25f) * (v + v + Vector512.Create(s[(x - scale)..]) + Vector512.Create(s[(x + scale)..]))).CopyTo(d[x..]);
        }
        for (; x < n; x++) Edge(s, d, x);

        void Edge(ReadOnlySpan<float> source, Span<float> target, int i)
        {
            (int before, int after) = Neighbours(i, source.Length, scale);
            target[i] = 0.25f * (source[i] + source[i] + source[before] + source[after]);
        }
    }

    /// <summary>Finishes the low-pass filter for one row, and adds the thresholded difference to the kept detail.</summary>
    private static void Shrink(ReadOnlySpan<float> source, ReadOnlySpan<float> middle, ReadOnlySpan<float> above,
        ReadOnlySpan<float> below, Span<float> low, Span<float> kept, float magnitude, float shift, float softness)
    {
        int n = source.Length, x = 0;
        Vector512<float> quarter = Vector512.Create(0.25f), limit = Vector512.Create(magnitude), vs = Vector512.Create(shift),
            soft = Vector512.Create(softness);
        for (; x <= n - 16; x += 16)
        {
            Vector512<float> m = Vector512.Create(middle[x..]);
            Vector512<float> l = quarter * (m + m + Vector512.Create(above[x..]) + Vector512.Create(below[x..]));
            l.CopyTo(low[x..]);
            Vector512<float> detail = Vector512.Create(source[x..]) - l;
            detail = Vector512.ConditionalSelect(Vector512.LessThan(detail, -limit), detail + vs,
                Vector512.ConditionalSelect(Vector512.GreaterThan(detail, limit), detail - vs, detail * soft));
            (Vector512.Create<float>(kept[x..]) + detail).CopyTo(kept[x..]);
        }
        for (; x < n; x++)
        {
            low[x] = 0.25f * (middle[x] + middle[x] + above[x] + below[x]);
            float detail = source[x] - low[x];
            kept[x] += detail < -magnitude ? detail + shift : detail > magnitude ? detail - shift : detail * softness;
        }
    }
}
