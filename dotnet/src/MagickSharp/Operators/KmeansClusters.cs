using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>The clusters of KmeansImage(). Distances are computed for eight pixels at a time.</summary>
internal sealed class KmeansClusters : IDisposable
{
    internal const int Components = 5;          // red, green, blue, alpha, black
    private const int Sums = 8;                 // the components, count, distortion, padding

    /// <summary>Pixel sums are formed per part and then added in order, so results do not depend on the thread count.</summary>
    private const int Parts = 4;

    private readonly Image _image;
    private readonly double[] _means;
    private readonly int _count, _stride;
    private readonly bool _hue;
    private readonly bool[]? _opaque;
    /// <summary>The cluster of each pixel as of the last round.</summary>
    private readonly int[] _assigned;

    /// <summary>Length of each component's array: whole vectors.</summary>
    internal static int PaddedLength(int count) => (count + V.Count - 1) & -V.Count;

    /// <param name="means">Component after component, each <see cref="PaddedLength"/> long, in quantum units.</param>
    /// <param name="opaque">Clusters whose seed colour had no alpha stay opaque.</param>
    public KmeansClusters(Image image, double[] means, int count, bool[]? opaque)
    {
        (_image, _means, _count, _stride, _opaque) = (image, means, count, PaddedLength(count), opaque);
        _assigned = ArrayPool<int>.Shared.Rent(image.Width * image.Height);
        _hue = image.Colorspace is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB or Colorspace.HSI or Colorspace.HSL or Colorspace.HSV;
    }

    public void Dispose() => ArrayPool<int>.Shared.Return(_assigned);

    /// <summary>One round: assigns every pixel to its cluster and moves the clusters. Returns the distortion.</summary>
    public double Iterate()
    {
        int size = Sums * _count, height = _image.Height, parts = Math.Min(Parts, height);
        double[] sums = ArrayPool<double>.Shared.Rent(parts * size);
        sums.AsSpan(0, parts * size).Clear();
        RowParallel.ForRange(parts, (long)_image.Stride * height / parts * _count, (from, to) =>
        {
            for (int part = from; part < to; part++)
            {
                // The split of a static OpenMP schedule: the first rows % parts parts get one row more.
                int rows = height / parts, extra = height % parts;
                int first = part * rows + Math.Min(part, extra), end = first + rows + (part < extra ? 1 : 0);
                Accumulate(first, end, sums.AsSpan(part * size, size));
            }
        });
        Span<double> total = sums.AsSpan(0, size);
        for (int part = 1; part < parts; part++)
            System.Numerics.Tensors.TensorPrimitives.Add(total, sums.AsSpan(part * size, size), total);
        double distortion = 0.0;
        for (int i = 0; i < _count; i++)
        {
            ReadOnlySpan<double> s = total.Slice(i * Sums, Sums);
            double gamma = Quantum.SafeReciprocal(s[5]);
            for (int c = 0; c < Components; c++)
            {
                if ((c == 3 && (!_image.HasAlpha || (_opaque is not null && _opaque[i]))) || (c == 4 && _image.ColorChannels != 4)) continue;
                _means[c * _stride + i] = gamma * Quantum.Range * s[c];
            }
            distortion += s[6];
        }
        ArrayPool<double>.Shared.Return(sums);
        return distortion;
    }

    private void Accumulate(int firstRow, int endRow, Span<double> sums)
    {
        int width = _image.Width, n = _image.Channels, stride = PaddedLength(width);
        bool cmyk = _image.ColorChannels == 4, hasAlpha = _image.HasAlpha;
        // Component rows of the distinct runs, then their distance and cluster.
        double[] scratch = ArrayPool<double>.Shared.Rent((Components + 2) * stride);
        Span<double> red = scratch.AsSpan(0, stride), green = scratch.AsSpan(stride, stride), blue = scratch.AsSpan(2 * stride, stride),
            alpha = scratch.AsSpan(3 * stride, stride), black = scratch.AsSpan(4 * stride, stride),
            distances = scratch.AsSpan(5 * stride, stride), nearest = scratch.AsSpan(6 * stride, stride);
        alpha.Fill(Quantum.Range);
        black.Clear();
        for (int y = firstRow; y < endRow; y++)
        {
            ReadOnlySpan<float> row = _image.Row(y);
            Span<int> assigned = _assigned.AsSpan(y * width, width);
            int runs = 0;
            for (int x = 0; x < width; x++)
            {
                ReadOnlySpan<float> pixel = row.Slice(x * n, n);
                if (x == 0 || !Same(pixel, row.Slice((x - 1) * n, n)))
                {
                    red[runs] = green[runs] = blue[runs] = pixel[0];
                    if (n > 2) (green[runs], blue[runs]) = (pixel[1], pixel[2]);
                    if (cmyk) black[runs] = pixel[3];
                    if (hasAlpha) alpha[runs] = pixel[^1];
                    runs++;
                }
                assigned[x] = runs - 1;
            }
            FindNearest(scratch, stride, runs, cmyk, hasAlpha);
            foreach (ref int entry in assigned)
            {
                int run = entry;
                double distance = distances[run];
                if (double.IsNaN(distance))
                {
                    entry = 0;
                    continue;
                }
                entry = (int)nearest[run];
                Span<double> s = sums.Slice(entry * Sums, Sums);
                V add = Vector512.Create(
                    Vector256.Create(red[run], green[run], blue[run], alpha[run]) * Vector256.Create(Quantum.Scale),
                    Vector256.Create(black[run] * Quantum.Scale, 1.0, distance, 0.0));
                (Vector512.Create<double>(s) + add).CopyTo(s);
            }
        }
        ArrayPool<double>.Shared.Return(scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Same(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>
    /// KmeansMetrics() and the search for its minimum, for eight pixels at once: the first cluster that is closest, or
    /// the first one that is as good as exact.
    /// </summary>
    private void FindNearest(Span<double> scratch, int stride, int count, bool cmyk, bool hasAlpha)
    {
        ReadOnlySpan<double> means = _means;
        ReadOnlySpan<double> meanRed = means.Slice(0, _count), meanGreen = means.Slice(_stride, _count),
            meanBlue = means.Slice(2 * _stride, _count), meanAlpha = means.Slice(3 * _stride, _count), meanBlack = means.Slice(4 * _stride, _count);
        V scale = Vector512.Create(Quantum.Scale), range = Vector512.Create((double)Quantum.Range);
        bool plain = !cmyk && !hasAlpha && !meanAlpha.ContainsAnyExcept((double)Quantum.Range);
        for (int x = 0; x < count; x += V.Count)
        {
            V red = Vector512.Create<double>(scratch.Slice(x, V.Count)), green = Vector512.Create<double>(scratch.Slice(stride + x, V.Count)),
                blue = Vector512.Create<double>(scratch.Slice(2 * stride + x, V.Count)),
                alpha = Vector512.Create<double>(scratch.Slice(3 * stride + x, V.Count)),
                black = Vector512.Create<double>(scratch.Slice(4 * stride + x, V.Count));
            V opacity = hasAlpha ? scale * alpha : V.One, notBlack = scale * (range - black);
            V best = V.Zero, found = V.Zero;
            for (int i = 0; i < meanRed.Length; i++)
            {
                V metric = V.Zero, gamma = V.One, p;
                if (!plain)
                {
                    V clusterAlpha = Vector512.Create(meanAlpha[i]);
                    p = scale * (alpha - clusterAlpha);
                    metric = p * p;
                    gamma = opacity * (scale * clusterAlpha);
                    if (cmyk)
                    {
                        V clusterBlack = Vector512.Create(meanBlack[i]);
                        p = scale * (black - clusterBlack);
                        metric = Vector512.MultiplyAddEstimate(gamma * p, p, metric);
                        gamma *= notBlack;
                        gamma *= scale * (range - clusterBlack);
                    }
                    metric *= Vector512.Create(3.0);
                }
                p = scale * (red - Vector512.Create(meanRed[i]));
                if (_hue)
                {
                    // Hue is an angle, the shorter arc counts.
                    p = Vector512.Abs(p);
                    p = Vector512.ConditionalSelect(Vector512.GreaterThan(p, Vector512.Create(0.5)), V.One - p, p) * 2.0;
                }
                metric = Vector512.MultiplyAddEstimate(gamma * p, p, metric);
                p = scale * (green - Vector512.Create(meanGreen[i]));
                metric = Vector512.MultiplyAddEstimate(gamma * p, p, metric);
                p = scale * (blue - Vector512.Create(meanBlue[i]));
                metric = Vector512.MultiplyAddEstimate(gamma * p, p, metric);
                if (i == 0)
                {
                    best = metric;
                    continue;
                }
                V closer = Vector512.LessThan(metric, best) & Vector512.GreaterThan(best, Vector512.Create(Quantum.Epsilon));
                best = Vector512.ConditionalSelect(closer, metric, best);
                found = Vector512.ConditionalSelect(closer, Vector512.Create((double)i), found);
            }
            best.CopyTo(scratch.Slice(5 * stride + x, V.Count));
            found.CopyTo(scratch.Slice(6 * stride + x, V.Count));
        }
    }

    /// <summary>Gives every pixel the mean colour of its cluster.</summary>
    public void Store()
    {
        int n = _image.Channels, colorChannels = _image.ColorChannels;
        float[] colors = new float[_count * n];
        PixelColor[] map = new PixelColor[_count];
        for (int i = 0; i < _count; i++)
        {
            PixelColor c = map[i] = new(_means[i], _means[_stride + i], _means[2 * _stride + i], _means[3 * _stride + i],
                _means[4 * _stride + i], _image.Colorspace, _image.HasAlpha);
            Span<float> d = colors.AsSpan(i * n, n);
            d[0] = Quantum.FromDouble(c.Red);
            if (colorChannels > 1) (d[1], d[2]) = (Quantum.FromDouble(c.Green), Quantum.FromDouble(c.Blue));
            if (colorChannels == 4) d[3] = Quantum.FromDouble(c.Black);
            if (_image.HasAlpha) d[^1] = Quantum.FromDouble(c.Alpha);
        }
        _ = _image.MutablePixels;
        RowParallel.For(_image.Height, _image.Stride, y =>
        {
            Span<float> row = _image.MutableRow(y);
            foreach (int index in _assigned.AsSpan(y * _image.Width, _image.Width))
            {
                colors.AsSpan(index * n, n).CopyTo(row);
                row = row[n..];
            }
        });
        _image.Attributes.Colormap = map;
        _image.Attributes.StorageClass = StorageClass.Pseudo;
    }
}
