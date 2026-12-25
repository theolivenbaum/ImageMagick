using System.Buffers;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>The clusters of KmeansImage(). Distances to all clusters are computed eight at a time.</summary>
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
        // NaN never compares as closer, so the padding can not win.
        for (int c = 0; c < Components; c++) means.AsSpan(c * _stride + count, _stride - count).Fill(double.NaN);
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
        int width = _image.Width, n = _image.Channels, stride = _stride;
        bool cmyk = _image.ColorChannels == 4, hasAlpha = _image.HasAlpha;
        double[] scratch = ArrayPool<double>.Shared.Rent(stride);
        Span<double> metrics = scratch.AsSpan(0, stride);
        for (int y = firstRow; y < endRow; y++)
        {
            ReadOnlySpan<float> row = _image.Row(y);
            Span<int> assigned = _assigned.AsSpan(y * width, width);
            int nearest = 0;
            double distance = 0.0;
            for (int x = 0; x < width; x++)
            {
                ReadOnlySpan<float> pixel = row.Slice(x * n, n);
                double red = pixel[0], green = red, blue = red, black = 0.0;
                if (n > 2) (green, blue) = (pixel[1], pixel[2]);
                if (cmyk) black = pixel[3];
                double alpha = hasAlpha ? pixel[^1] : Quantum.Range;
                if (x == 0 || !pixel.SequenceEqual(row.Slice((x - 1) * n, n)))
                    nearest = Nearest(red, green, blue, alpha, black, cmyk, hasAlpha, metrics, out distance);
                if (double.IsNaN(distance))
                {
                    assigned[x] = 0;
                    continue;
                }
                assigned[x] = nearest;
                Span<double> s = sums.Slice(nearest * Sums, Sums);
                V add = Vector512.Create(Vector256.Create(red, green, blue, alpha) * Vector256.Create(Quantum.Scale),
                    Vector256.Create(black * Quantum.Scale, 1.0, distance, 0.0));
                (Vector512.Create<double>(s) + add).CopyTo(s);
            }
        }
        ArrayPool<double>.Shared.Return(scratch);
    }

    /// <summary>KmeansMetrics() and the search for its minimum: the first cluster that is closest, or close to exact.</summary>
    private int Nearest(double red, double green, double blue, double alpha, double black, bool cmyk, bool hasAlpha,
        Span<double> metrics, out double distance)
    {
        int stride = _stride;
        ReadOnlySpan<double> means = _means;
        ReadOnlySpan<double> r = means.Slice(0, stride), g = means.Slice(stride, stride), b = means.Slice(2 * stride, stride),
            a = means.Slice(3 * stride, stride), k = means.Slice(4 * stride, stride);
        V scale = Vector512.Create(Quantum.Scale), opacity = Vector512.Create(hasAlpha ? Quantum.Scale * alpha : 1.0);
        V vr = Vector512.Create(red), vg = Vector512.Create(green), vb = Vector512.Create(blue), va = Vector512.Create(alpha),
            vk = Vector512.Create(black), notBlack = Vector512.Create(Quantum.Scale * (Quantum.Range - black));
        V best = Vector512.Create(double.PositiveInfinity), found = V.Zero, position = Vector512.Create(0.0, 1, 2, 3, 4, 5, 6, 7);
        for (int i = 0; i < stride; i += V.Count)
        {
            V clusterAlpha = Vector512.Create(a[i..]), p = scale * (va - clusterAlpha);
            V metric = p * p, gamma = opacity * (scale * clusterAlpha);
            if (cmyk)
            {
                V clusterBlack = Vector512.Create(k[i..]);
                p = scale * (vk - clusterBlack);
                metric += gamma * p * p;
                gamma *= notBlack;
                gamma *= scale * (Vector512.Create((double)Quantum.Range) - clusterBlack);
            }
            p = scale * (vr - Vector512.Create(r[i..]));
            if (_hue)
            {
                // Hue is an angle, the shorter arc counts.
                p = Vector512.Abs(p);
                p = Vector512.ConditionalSelect(Vector512.GreaterThan(p, Vector512.Create(0.5)), V.One - p, p) * 2.0;
            }
            metric = Vector512.Create(3.0) * metric + gamma * p * p;
            p = scale * (vg - Vector512.Create(g[i..]));
            metric += gamma * p * p;
            p = scale * (vb - Vector512.Create(b[i..]));
            metric += gamma * p * p;
            metric.CopyTo(metrics[i..]);
            V closer = Vector512.LessThan(metric, best);
            best = Vector512.ConditionalSelect(closer, metric, best);
            found = Vector512.ConditionalSelect(closer, position, found);
            position += Vector512.Create((double)V.Count);
        }
        distance = metrics[0];
        if (double.IsNaN(distance)) return 0;
        double index = double.PositiveInfinity;
        distance = double.PositiveInfinity;
        for (int lane = 0; lane < V.Count; lane++)
        {
            double d = best.GetElement(lane), f = found.GetElement(lane);
            if (d < distance || (d == distance && f < index)) (distance, index) = (d, f);
        }
        if (distance > Quantum.Epsilon) return (int)index;
        int near = 0;
        while (!(metrics[near] <= Quantum.Epsilon)) near++;
        distance = metrics[near];
        return near;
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
