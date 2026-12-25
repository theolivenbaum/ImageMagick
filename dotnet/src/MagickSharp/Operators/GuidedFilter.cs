using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>
/// GuidedFilterImage() (effect.c): edge-preserving smoothing. Each window gets a linear model of the output in terms of the
/// guide; the models are averaged. All planes are doubles in 0..1.
/// </summary>
internal sealed class GuidedFilter : IDisposable
{
    private enum Mode { Channel, Gray, Color }

    private enum PlaneType { Channel, Intensity, Premultiplied }

    private const int StripWidth = 64;

    private readonly List<double[]> _rented = [];
    private readonly Image _image, _guide;
    private readonly int _columns, _rows, _factor, _subColumns, _subRows, _subRadius;
    private readonly double _epsilon;
    private readonly int[] _offset;
    private readonly double[] _weight;
    private readonly double[] _buffer;

    /// <param name="subsampling">Statistics are computed on blocks of this many pixels squared.</param>
    public static void Apply(Image image, Image? guide, double radius, double epsilon, int subsampling)
    {
        if (guide is not null && (guide.Width != image.Width || guide.Height != image.Height)) throw new MagickException("image size differs");
        Mode mode = guide is null ? Mode.Channel : ImageTypes.IdentifyGray(guide) != ImageType.Undefined ? Mode.Gray : Mode.Color;
        if (image.Attributes.Artifacts.TryGetValue("guided-filter:mode", out string? text))
        {
            mode = text.ToLowerInvariant() switch
            {
                "channel" => Mode.Channel,
                "gray" or "grayscale" => Mode.Gray,
                "color" or "rgb" => Mode.Color,
                _ => mode,
            };
        }
        using GuidedFilter filter = new(image, guide ?? image, radius, epsilon, subsampling);
        image.ReplacePixels(filter.Run(mode, hasGuide: guide is not null));
    }

    private GuidedFilter(Image image, Image guide, double radius, double epsilon, int subsampling)
    {
        (_image, _guide, _columns, _rows) = (image, guide, image.Width, image.Height);
        int window = (int)(Math.Min(Math.Max(radius, 1.0), Math.Max(_columns, _rows)) + 0.5);
        _epsilon = epsilon > Quantum.Epsilon ? epsilon : Quantum.Epsilon;
        _factor = Math.Min(Math.Max(subsampling, 1), Math.Min(_columns, _rows));
        _subColumns = (_columns + _factor - 1) / _factor;
        _subRows = (_rows + _factor - 1) / _factor;
        _subRadius = Math.Max((int)((double)window / _factor + 0.5), 1);
        _buffer = Rent(_subColumns * _subRows);
        // Bilinear positions between the block centres.
        _offset = new int[_factor > 1 ? _columns : 0];
        _weight = new double[_offset.Length];
        for (int i = 0; i < _offset.Length; i++) (_offset[i], _weight[i]) = Position(i, _subColumns);
    }

    private (int Offset, double Weight) Position(int i, int count)
    {
        double sample = Math.Max(Math.Min((i - 0.5 * (_factor - 1.0)) / _factor, count - 1.0), 0.0);
        int offset = (int)sample;
        return (offset, sample - offset);
    }

    private double[] Rent(int length)
    {
        double[] a = ArrayPool<double>.Shared.Rent(length);
        _rented.Add(a);
        return a;
    }

    public void Dispose()
    {
        foreach (double[] a in _rented) ArrayPool<double>.Shared.Return(a);
        _rented.Clear();
    }

    private Image Run(Mode mode, bool hasGuide)
    {
        if (mode == Mode.Color && _guide.IsGray) mode = Mode.Gray;
        int guides = mode == Mode.Color ? 3 : 1, full = _columns * _rows, sub = _subColumns * _subRows;
        bool ownGuide = mode != Mode.Channel || hasGuide, blend = _image.HasAlpha;
        double[] input = Rent(full), inputSub = _factor > 1 ? Rent(sub) : input, mean = Rent(sub);
        double[] alphaPlane = blend ? Rent(full) : [];
        double[][] planes = new double[guides][], planesSub = new double[guides][], meanGuide = new double[guides][], product = new double[guides][];
        for (int k = 0; k < guides; k++)
        {
            planes[k] = ownGuide ? Rent(full) : input;
            planesSub[k] = _factor == 1 ? planes[k] : ownGuide ? Rent(sub) : inputSub;
            meanGuide[k] = Rent(sub);
            product[k] = Rent(sub);
        }
        double[][] statistics = new double[guides == 1 ? 1 : 6][];
        for (int k = 0; k < statistics.Length; k++) statistics[k] = Rent(sub);

        if (mode != Mode.Channel)
        {
            for (int k = 0; k < guides; k++)
            {
                Import(_guide, k, mode == Mode.Gray ? PlaneType.Intensity : PlaneType.Channel, planes[k]);
                if (_factor > 1) Downsample(planes[k], planesSub[k]);
            }
            Statistics(planesSub, meanGuide, statistics);
        }
        bool[] update = new bool[_image.Channels];
        _image.GetUpdateFlags(update);
        Image result = _image.Clone();
        bool normalize = blend && update.AsSpan(0, _image.ColorChannels).Contains(true);
        for (int m = 0; m < _image.MetaChannels; m++) normalize |= blend && _image.UpdatesMeta(m);
        int metaStart = _image.Channels;
        // Alpha first: the colours are divided by the filtered alpha.
        for (int n = blend ? -1 : 0; n < _image.ColorChannels + _image.MetaChannels; n++)
        {
            // Meta channels are numbered after the interleaved ones.
            int c = n < 0 ? _image.AlphaIndex : n < _image.ColorChannels ? n : n - _image.ColorChannels + metaStart;
            bool alpha = n < 0, updated = c < metaStart ? update[c] : _image.UpdatesMeta(c - metaStart);
            if (!updated && !(alpha && normalize)) continue;
            Import(_image, c, blend && !alpha ? PlaneType.Premultiplied : PlaneType.Channel, input);
            if (_factor > 1) Downsample(input, inputSub);
            if (mode == Mode.Channel)
            {
                if (ownGuide)
                {
                    int g = c >= metaStart ? (c - metaStart < _guide.MetaChannels ? c - metaStart + _guide.Channels : -1) : alpha ? _guide.AlphaIndex : c == 3 ? (_guide.ColorChannels == 4 ? 3 : -1) : _guide.IsGray ? 0 : c;
                    Import(_guide, Math.Max(g, 0), g >= 0 ? PlaneType.Channel : PlaneType.Intensity, planes[0]);
                    if (_factor > 1) Downsample(planes[0], planesSub[0]);
                }
                Statistics(planesSub, meanGuide, statistics);
            }
            Coefficients(planesSub, meanGuide, statistics, inputSub, mean, product);
            Write(result, c, alpha, updated, alphaPlane, mean, product, planes);
        }
        return result;
    }

    private void Write(Image result, int channel, bool alpha, bool update, double[] alphaPlane, double[] mean, double[][] product,
        double[][] planes)
    {
        RowParallel.ForRange(_rows, _columns * (4L * planes.Length + (_factor > 1 ? 8 : 0)), (from, to) =>
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(2 * _columns);
            Span<double> value = scratch.AsSpan(0, _columns), term = scratch.AsSpan(_columns, _columns);
            for (int y = from; y < to; y++)
            {
                if (_factor == 1)
                {
                    mean.AsSpan(y * _columns, _columns).CopyTo(value);
                    for (int k = 0; k < planes.Length; k++)
                        TensorPrimitives.MultiplyAdd(product[k].AsSpan(y * _columns, _columns), planes[k].AsSpan(y * _columns, _columns), value, value);
                }
                else
                {
                    Upsample(mean, y, value);
                    for (int k = 0; k < planes.Length; k++)
                    {
                        Upsample(product[k], y, term);
                        TensorPrimitives.MultiplyAdd(term, planes[k].AsSpan(y * _columns, _columns), value, value);
                    }
                }
                if (alpha)
                {
                    Span<double> a = alphaPlane.AsSpan(y * _columns, _columns);
                    for (int x = 0; x < a.Length; x++) a[x] = Math.Max(Math.Min(value[x], 1.0), 0.0);
                    if (!update) continue;
                }
                bool meta = channel >= result.Channels;
                Span<float> d = meta ? result.MutableMetaRow(channel - result.Channels, y) : result.MutableRow(y);
                int step = meta ? 1 : result.Channels;
                ReadOnlySpan<double> divide = !alpha && result.HasAlpha ? alphaPlane.AsSpan(y * _columns, _columns) : default;
                for (int x = 0, i = meta ? 0 : channel; x < value.Length; x++, i += step)
                {
                    double v = value[x];
                    if (!divide.IsEmpty)
                    {
                        if (divide[x] <= Quantum.Epsilon) continue;
                        v /= divide[x];
                    }
                    d[i] = Quantum.FromDouble(Quantum.Range * v);
                }
            }
            ArrayPool<double>.Shared.Return(scratch);
        });
        if (update) result.Synchronize();
        else result.Rewrite();
    }

    private void Upsample(double[] plane, int y, Span<double> target)
    {
        (int top, double w) = Position(y, _subRows);
        ReadOnlySpan<double> a = plane.AsSpan(top * _subColumns, _subColumns),
            b = plane.AsSpan(Math.Min(top + 1, _subRows - 1) * _subColumns, _subColumns);
        for (int x = 0; x < target.Length; x++)
        {
            int i = _offset[x], j = Math.Min(i + 1, a.Length - 1);
            double u = _weight[x];
            target[x] = (1.0 - w) * ((1.0 - u) * a[i] + u * a[j]) + w * ((1.0 - u) * b[i] + u * b[j]);
        }
    }

    private static void Import(Image image, int channel, PlaneType type, double[] plane)
    {
        int columns = image.Width, step = image.Channels, alpha = image.AlphaIndex;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<double> q = plane.AsSpan(y * columns, columns);
            if (type == PlaneType.Intensity)
            {
                FilterIntensity.Row(image, y, q);
                TensorPrimitives.Multiply(q, Quantum.Scale, q);
                return;
            }
            ReadOnlySpan<float> p = image.Row(y);
            if (channel >= image.Channels)
            {
                ReadOnlySpan<float> own = image.MetaRow(channel - image.Channels, y);
                if (type == PlaneType.Premultiplied)
                    for (int x = 0, i = alpha; x < q.Length; x++, i += step) q[x] = Quantum.Scale * p[i] * Quantum.Scale * own[x];
                else
                    for (int x = 0; x < q.Length; x++) q[x] = Quantum.Scale * own[x];
                return;
            }
            if (type == PlaneType.Premultiplied)
                for (int x = 0, i = 0; x < q.Length; x++, i += step) q[x] = Quantum.Scale * p[i + alpha] * Quantum.Scale * p[i + channel];
            else
                for (int x = 0, i = channel; x < q.Length; x++, i += step) q[x] = Quantum.Scale * p[i];
        });
    }

    /// <summary>Averages blocks of factor x factor pixels, partial ones at the edges.</summary>
    private void Downsample(double[] source, double[] target)
    {
        RowParallel.For(_subRows, (long)_columns * _factor, y =>
        {
            int first = y * _factor, last = Math.Min(first + _factor, _rows);
            Span<double> d = target.AsSpan(y * _subColumns, _subColumns);
            d.Clear();
            for (int v = first; v < last; v++)
            {
                ReadOnlySpan<double> s = source.AsSpan(v * _columns, _columns);
                for (int x = 0; x < d.Length; x++)
                {
                    double sum = 0.0;
                    foreach (double t in s[..Math.Min(_factor, s.Length)]) sum += t;
                    s = s[Math.Min(_factor, s.Length)..];
                    d[x] += sum;
                }
            }
            for (int x = 0; x < d.Length; x++) d[x] /= (last - first) * (Math.Min((x + 1) * _factor, _columns) - x * _factor);
        });
    }

    /// <summary>Mean over the window clipped to the plane. Source and target may be the same.</summary>
    private void BoxMean(double[] source, double[] target)
    {
        int columns = _subColumns, rows = _subRows, radius = _subRadius;
        double[] buffer = _buffer;
        RowParallel.For(rows, columns * 6L, y =>
        {
            ReadOnlySpan<double> p = source.AsSpan(y * columns, columns);
            Span<double> q = buffer.AsSpan(y * columns, columns);
            double sum = 0.0;
            int count = Math.Min(radius + 1, columns);
            foreach (double v in p[..count]) sum += v;
            for (int i = 0; i < q.Length; i++)
            {
                q[i] = sum / count;
                if (i + radius + 1 < p.Length)
                {
                    sum += p[i + radius + 1];
                    count++;
                }
                if (i - radius >= 0)
                {
                    sum -= p[i - radius];
                    count--;
                }
            }
        });
        RowParallel.For((columns + StripWidth - 1) / StripWidth, rows * StripWidth * 2L, strip =>
        {
            int x = strip * StripWidth, width = Math.Min(StripWidth, columns - x);
            Span<double> sums = stackalloc double[StripWidth];
            sums = sums[..width];
            sums.Clear();
            int count = Math.Min(radius + 1, rows);
            for (int i = 0; i < count; i++) TensorPrimitives.Add(sums, buffer.AsSpan(i * columns + x, width), sums);
            for (int i = 0; i < rows; i++)
            {
                TensorPrimitives.Multiply(sums, 1.0 / count, target.AsSpan(i * columns + x, width));
                if (i + radius + 1 < rows)
                {
                    TensorPrimitives.Add(sums, buffer.AsSpan((i + radius + 1) * columns + x, width), sums);
                    count++;
                }
                if (i - radius >= 0)
                {
                    TensorPrimitives.Subtract(sums, buffer.AsSpan((i - radius) * columns + x, width), sums);
                    count--;
                }
            }
        });
    }

    private void Multiply(double[] a, double[] b, double[] target)
        => RowParallel.For(_subRows, _subColumns * 2L, y => TensorPrimitives.Multiply(
            a.AsSpan(y * _subColumns, _subColumns), b.AsSpan(y * _subColumns, _subColumns), target.AsSpan(y * _subColumns, _subColumns)));

    /// <summary>
    /// Means of the guide, and 1/(variance + epsilon); for a colour guide the inverse of its regularised 3x3 covariance.
    /// </summary>
    private void Statistics(double[][] guide, double[][] mean, double[][] s)
    {
        for (int k = 0; k < guide.Length; k++) BoxMean(guide[k], mean[k]);
        for (int i = 0, k = 0; i < guide.Length; i++)
        {
            for (int j = i; j < guide.Length; j++, k++)
            {
                Multiply(guide[i], guide[j], s[k]);
                BoxMean(s[k], s[k]);
            }
        }
        int columns = _subColumns;
        V epsilon = Vector512.Create(_epsilon);
        RowParallel.For(_subRows, columns * 8L, y =>
        {
            int start = y * columns, end = start + columns;
            for (int i = start; i < end; i += V.Count)
            {
                int n = Math.Min(V.Count, end - i);
                V r = Load(mean[0], i, n);
                if (guide.Length == 1)
                {
                    Store(V.One / (Vector512.Max(Load(s[0], i, n) - r * r, V.Zero) + epsilon), s[0], i, n);
                    continue;
                }
                V g = Load(mean[1], i, n), b = Load(mean[2], i, n);
                V a = Load(s[0], i, n) - r * r + epsilon, ab = Load(s[1], i, n) - r * g, c = Load(s[2], i, n) - r * b;
                V d = Load(s[3], i, n) - g * g + epsilon, e = Load(s[4], i, n) - g * b, f = Load(s[5], i, n) - b * b + epsilon;
                // LDL' factorisation; no pivot of a regularised covariance is below epsilon.
                a = Vector512.Max(a, epsilon);
                V l10 = ab / a, l20 = c / a;
                d = Vector512.Max(d - l10 * ab, epsilon);
                e -= l10 * c;
                V l21 = e / d;
                f = Vector512.Max(f - l20 * c - l21 * e, epsilon);
                V m20 = l10 * l21 - l20;
                Store(V.One / a + l10 * l10 / d + m20 * m20 / f, s[0], i, n);
                Store(-l10 / d - l21 * m20 / f, s[1], i, n);
                Store(m20 / f, s[2], i, n);
                Store(V.One / d + l21 * l21 / f, s[3], i, n);
                Store(-l21 / f, s[4], i, n);
                Store(V.One / f, s[5], i, n);
            }
        });
    }

    /// <summary>Leaves the averaged slopes in <paramref name="product"/> and the averaged offset in <paramref name="mean"/>.</summary>
    private void Coefficients(double[][] guide, double[][] meanGuide, double[][] s, double[] input, double[] mean, double[][] product)
    {
        BoxMean(input, mean);
        for (int k = 0; k < guide.Length; k++)
        {
            Multiply(guide[k], input, product[k]);
            BoxMean(product[k], product[k]);
        }
        int columns = _subColumns;
        RowParallel.For(_subRows, columns * 6L, y =>
        {
            int start = y * columns, end = start + columns;
            for (int i = start; i < end; i += V.Count)
            {
                int n = Math.Min(V.Count, end - i);
                V m = Load(mean, i, n), g0 = Load(meanGuide[0], i, n), c0 = Load(product[0], i, n) - g0 * m;
                if (guide.Length == 1)
                {
                    V a = c0 * Load(s[0], i, n);
                    Store(a, product[0], i, n);
                    Store(m - a * g0, mean, i, n);
                    continue;
                }
                V g1 = Load(meanGuide[1], i, n), g2 = Load(meanGuide[2], i, n);
                V c1 = Load(product[1], i, n) - g1 * m, c2 = Load(product[2], i, n) - g2 * m;
                V s1 = Load(s[1], i, n), s2 = Load(s[2], i, n), s4 = Load(s[4], i, n);
                V a0 = Load(s[0], i, n) * c0 + s1 * c1 + s2 * c2, a1 = s1 * c0 + Load(s[3], i, n) * c1 + s4 * c2,
                    a2 = s2 * c0 + s4 * c1 + Load(s[5], i, n) * c2;
                Store(a0, product[0], i, n);
                Store(a1, product[1], i, n);
                Store(a2, product[2], i, n);
                Store(m - (a0 * g0 + a1 * g1 + a2 * g2), mean, i, n);
            }
        });
        for (int k = 0; k < guide.Length; k++) BoxMean(product[k], product[k]);
        BoxMean(mean, mean);
    }

    private static V Load(double[] a, int i, int n)
    {
        if (n == V.Count) return Vector512.Create(a, i);
        Span<double> t = stackalloc double[V.Count];
        t.Clear();
        a.AsSpan(i, n).CopyTo(t);
        return Vector512.Create<double>(t);
    }

    private static void Store(V v, double[] a, int i, int n)
    {
        if (n == V.Count) v.CopyTo(a, i);
        else for (int k = 0; k < n; k++) a[i + k] = v[k];
    }
}
