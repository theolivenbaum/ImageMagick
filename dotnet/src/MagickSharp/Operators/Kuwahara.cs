using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// KuwaharaImage (effect.c): takes the colour of whichever of the four neighbouring squares varies least. All four are the
/// same squares at different offsets, so each square's variance is computed once.
/// </summary>
internal static class Kuwahara
{
    public static void Apply(Image original, double radius, double sigma)
    {
        if (!(radius < 16384)) throw new MagickException("invalid Kuwahara radius");
        int size = (int)Math.Max(radius, 0.0) + 1, reach = size - 1;
        using Image image = original.Clone();
        // In double precision, as the last digit can decide between two squares.
        Effect.Blur(image, radius, sigma, precise: true);
        if (RandomWindows.Applies(original))
        {
            RandomWindows.Kuwahara(original, image, size);
            return;
        }
        // Variance of the square whose top-left corner is (x - reach, y - reach).
        int columns = image.Width + reach, rows = image.Height + reach;
        double[] variance = ArrayPool<double>.Shared.Rent(checked(columns * rows));
        RowParallel.ForRange(rows, (long)columns * size * size, (from, to) =>
        {
            Variances(image, size, from, to, columns, variance);
        });
        Image result = original.CloneEmpty(image.Width, image.Height);
        bool[]? update = Interpolation.UpdateFlags(image);
        int meta = image.MetaChannels;
        result.SetMetaChannels(meta);
        Image[] planes = MetaPlanes.All(image);
        (double[] lefts, double[] tops) = image.Masks is null ? ([], []) : (new double[image.Width * image.Height], new double[image.Width * image.Height]);
        RowParallel.ForRange(image.Height, image.Stride * 4, (from, to) =>
        {
            int ch = image.Channels;
            Span<float> sample = stackalloc float[2];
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
                    if (lefts.Length > 0) (lefts[y * image.Width + x], tops[y * image.Width + x]) = (left + size / 2.0, top + size / 2.0);
                    Interpolation.SampleChannels(image, InterpolateMethod.Undefined, left + size / 2.0, top + size / 2.0, d.Slice(x * ch, ch), update);
                    for (int m = 0; m < planes.Length; m++)
                    {
                        Interpolation.SampleChannels(planes[m], InterpolateMethod.Undefined, left + size / 2.0, top + size / 2.0, sample[..planes[m].Channels]);
                        result.MutableMetaRow(m, y)[x] = sample[0];
                    }
                }
            }
        });
        ArrayPool<double>.Shared.Return(variance);
        foreach (Image plane in planes) plane.Dispose();
        original.ReplacePixels(result);
        if (lefts.Length > 0) original.Masks = image.Masks!.Resample(image, lefts, tops);
    }

    private static void Variances(Image image, int size, int from, int to, int columns, double[] variance)
    {
        int ch = image.Channels, cc = image.ColorChannels, reach = size - 1, padded = columns + reach, plane = padded + 8;
        // Ring of rows, each the luma and the colours, and the sums of the colours over the square.
        // The original compares luma with the luma of the mean colour, not with the mean luma. The residue decides between
        // squares of one colour each.
        int colors = cc == 1 ? 0 : 3, planes = 1 + colors, count = Math.Max(colors, 1);
        double[] luma = ArrayPool<double>.Shared.Rent(checked(plane * size * planes));
        float[] line = ArrayPool<float>.Shared.Rent(checked(padded * ch));
        int length = (columns + 7) & ~7;
        double[] mean = ArrayPool<double>.Shared.Rent(length * count);
        Vector512<double> area = Vector512.Create((double)size * size);
        luma.AsSpan(0, plane * size * planes).Clear();
        int next = from - reach;
        for (int y = from; y < to; y++)
        {
            for (; next <= y; next++)
            {
                VirtualPixels.CopyRow(image, -reach, next, padded, line);
                Span<double> l = luma.AsSpan((next + reach) % size * plane * planes, plane * planes);
                for (int x = 0, i = 0; x < padded; x++, i += ch)
                {
                    double r = line[i];
                    if (colors == 0) { l[x] = r; continue; }
                    double g = line[i + 1], b = line[i + 2];
                    l[x] = r == g && r == b ? r : FilterIntensity.Luma(r, g, b);
                    (l[x + plane], l[x + 2 * plane], l[x + 3 * plane]) = (r, g, b);
                }
            }
            mean.AsSpan(0, length * count).Clear();
            for (int c = 0; c < count; c++)
            {
                Span<double> m = mean.AsSpan(c * length, length);
                for (int v = 0; v < size; v++)
                {
                    // From the top row of the square, as the sum depends on the order.
                    ReadOnlySpan<double> l = luma.AsSpan(((y + v) % size * planes + (colors == 0 ? 0 : c + 1)) * plane, plane);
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
            }
            Span<double> means = mean.AsSpan(0, length * count);
            Span<double> target = variance.AsSpan(y * columns, columns);
            for (int x = 0; x < columns; x += 8)
            {
                Vector512<double> r = Vector512.Create<double>(means[x..]) / area, sum = Vector512<double>.Zero;
                Vector512<double> g = colors == 0 ? r : Vector512.Create<double>(means[(x + length)..]) / area;
                Vector512<double> b = colors == 0 ? r : Vector512.Create<double>(means[(x + 2 * length)..]) / area;
                Vector512<double> average = Vector512.FusedMultiplyAdd(Vector512.Create(0.072186), b,
                    Vector512.FusedMultiplyAdd(Vector512.Create(0.212656), r, Vector512.Create(0.715158) * g));
                for (int v = 0; v < size; v++)
                {
                    ReadOnlySpan<double> l = luma.AsSpan((y + v) % size * planes * plane + x, reach + 8);
                    for (; l.Length >= 8; l = l[1..])
                    {
                        Vector512<double> difference = Vector512.Create(l) - average;
                        sum = Vector512.FusedMultiplyAdd(difference, difference, sum);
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
