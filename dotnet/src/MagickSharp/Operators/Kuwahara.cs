using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// KuwaharaImage (effect.c): takes the colour of whichever of the four neighbouring squares varies least. All four are the
/// same squares at different offsets, so each square's variance is computed once.
/// </summary>
internal static class Kuwahara
{
    public static void Apply(Image image, double radius, double sigma)
    {
        if (!(radius is >= 0 and < 16384)) throw new MagickException("invalid Kuwahara radius");
        int size = (int)radius + 1, reach = size - 1;
        Effect.Blur(image, radius, sigma);
        // Variance of the square whose top-left corner is (x - reach, y - reach).
        int columns = image.Width + reach, rows = image.Height + reach;
        double[] variance = ArrayPool<double>.Shared.Rent(checked(columns * rows));
        RowParallel.ForRange(rows, (long)columns * size * size, (from, to) =>
        {
            Variances(image, size, from, to, columns, variance);
        });
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride * 4, (from, to) =>
        {
            int ch = image.Channels;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<double> above = variance.AsSpan(y * columns, columns), below = variance.AsSpan((y + reach) * columns, columns);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < image.Width; x++)
                {
                    double least = above[x];
                    int left = x - reach, top = y - reach;
                    if (above[x + reach] < least) (least, left) = (above[x + reach], x);
                    if (below[x] < least) (least, left, top) = (below[x], x - reach, y);
                    if (below[x + reach] < least) (left, top) = (x, y);
                    Interpolation.SampleChannels(image, InterpolateMethod.Undefined, left + size / 2.0, top + size / 2.0, d.Slice(x * ch, ch));
                }
            }
        });
        ArrayPool<double>.Shared.Return(variance);
        image.ReplacePixels(result);
    }

    private static void Variances(Image image, int size, int from, int to, int columns, double[] variance)
    {
        int ch = image.Channels, cc = image.ColorChannels, reach = size - 1, padded = columns + reach, plane = padded + 8;
        // Ring of luma rows, and running column sums of the luma.
        double[] luma = ArrayPool<double>.Shared.Rent(checked(plane * size));
        float[] line = ArrayPool<float>.Shared.Rent(checked(padded * ch));
        double[] mean = ArrayPool<double>.Shared.Rent(columns + 8);
        double inverse = 1.0 / ((double)size * size);
        luma.AsSpan(0, plane * size).Clear();
        int next = from - reach;
        for (int y = from; y < to; y++)
        {
            for (; next <= y; next++)
            {
                VirtualPixels.CopyRow(image, -reach, next, padded, line);
                Span<double> l = luma.AsSpan((next + reach) % size * plane, padded);
                for (int x = 0, i = 0; x < l.Length; x++, i += ch)
                {
                    double r = line[i];
                    l[x] = cc == 1 || (r == line[i + 1] && r == line[i + 2]) ? r
                        : 0.212656 * r + 0.715158 * line[i + 1] + 0.072186 * line[i + 2];
                }
            }
            int length = (columns + 7) & ~7;
            Span<double> m = mean.AsSpan(0, length);
            m.Clear();
            for (int v = 0; v < size; v++)
            {
                ReadOnlySpan<double> l = luma.AsSpan(v * plane, plane);
                for (int u = 0; u < size; u++)
                {
                    ReadOnlySpan<double> s = l[u..];
                    for (int x = 0; x < columns && x + 8 <= s.Length; x += 8)
                    {
                        Span<double> d = m[x..];
                        (Vector512.Create<double>(d) + Vector512.Create(s[x..])).CopyTo(d);
                    }
                }
            }
            Span<double> target = variance.AsSpan(y * columns, columns);
            Vector512<double> scale = Vector512.Create(inverse);
            for (int x = 0; x < columns; x += 8)
            {
                Vector512<double> average = Vector512.Create<double>(m[x..]) * scale, sum = Vector512<double>.Zero;
                for (int v = 0; v < size; v++)
                {
                    ReadOnlySpan<double> l = luma.AsSpan(v * plane + x, reach + 8);
                    for (; l.Length >= 8; l = l[1..])
                    {
                        Vector512<double> difference = Vector512.Create(l) - average;
                        sum += difference * difference;
                    }
                }
                if (target.Length - x >= 8) sum.CopyTo(target[x..]);
                else for (int i = 0; x + i < target.Length; i++) target[x + i] = sum[i];
            }
        }
        ArrayPool<double>.Shared.Return(mean);
        ArrayPool<float>.Shared.Return(line);
        ArrayPool<double>.Shared.Return(luma);
    }
}
