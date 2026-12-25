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

    /// <summary>What a plane is made from.</summary>
    private readonly record struct Origin(Image Image, int Channel, PlaneType Type);

    private const int StripWidth = 64;

    private readonly List<double[]> _rented = [];
    private readonly Image _image, _guide;
    private readonly int _columns, _rows, _factor, _subColumns, _subRows, _subRadius;
    private readonly double _epsilon;
    private readonly int[] _offset;
    private readonly double[] _weight;
    private double[] _buffer;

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
        double[] input = Rent(sub);
        double[][] mean = [Rent(sub)];
        double[] alphaPlane = blend ? Rent(full) : [];
        // Without subsampling these are the whole planes; else their pixels are read from the images where they are needed.
        Origin[] origins = new Origin[guides];
        double[][] planes = new double[guides][], meanGuide = new double[guides][], product = new double[guides][];
        for (int k = 0; k < guides; k++)
        {
            planes[k] = ownGuide ? Rent(sub) : input;
            meanGuide[k] = Rent(sub);
            product[k] = Rent(sub);
        }
        double[][] statistics = new double[guides == 1 ? 1 : 6][];
        for (int k = 0; k < statistics.Length; k++) statistics[k] = Rent(sub);

        if (mode != Mode.Channel)
        {
            for (int k = 0; k < guides; k++)
            {
                origins[k] = new(_guide, k, mode == Mode.Gray ? PlaneType.Intensity : PlaneType.Channel);
                Import(origins[k], planes[k]);
            }
            Statistics(planes, meanGuide, statistics);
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
            Origin origin = new(_image, c, blend && !alpha ? PlaneType.Premultiplied : PlaneType.Channel);
            Import(origin, input);
            if (mode == Mode.Channel && !hasGuide)
            {
                origins[0] = origin;
                SelfCoefficients(input, mean, product);
            }
            else
            {
                if (mode == Mode.Channel)
                {
                    int g = c >= metaStart ? (c - metaStart < _guide.MetaChannels ? c - metaStart + _guide.Channels : -1) : alpha ? _guide.AlphaIndex : c == 3 ? (_guide.ColorChannels == 4 ? 3 : -1) : _guide.IsGray ? 0 : c;
                    origins[0] = new(_guide, Math.Max(g, 0), g >= 0 ? PlaneType.Channel : PlaneType.Intensity);
                    Import(origins[0], planes[0]);
                    Statistics(planes, meanGuide, statistics);
                }
                Coefficients(planes, meanGuide, statistics, input, mean, product);
            }
            Write(result, c, alpha, updated, alphaPlane, mean[0], product, planes, origins);
        }
        return result;
    }

    private void Write(Image result, int channel, bool alpha, bool update, double[] alphaPlane, double[] mean, double[][] product,
        double[][] planes, Origin[] origins)
    {
        RowParallel.ForRange(_rows, _columns * (4L * planes.Length + (_factor > 1 ? 8 : 0)), (from, to) =>
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(3 * _columns + 2 * _subColumns);
            Span<double> value = scratch.AsSpan(0, _columns), guide = scratch.AsSpan(_columns, _columns), slope = scratch.AsSpan(2 * _columns, _columns);
            Span<double> between = scratch.AsSpan(3 * _columns, 2 * _subColumns);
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
                    Upsample(mean, y, between, value);
                    for (int k = 0; k < planes.Length; k++)
                    {
                        Upsample(product[k], y, between, slope);
                        ImportRow(origins[k], y, guide);
                        TensorPrimitives.MultiplyAdd(slope, guide, value, value);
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
                if (divide.IsEmpty)
                    for (int x = 0, i = meta ? 0 : channel; x < value.Length && i < d.Length; x++, i += step) d[i] = Quantum.FromDouble(Quantum.Range * value[x]);
                else
                    for (int x = 0, i = meta ? 0 : channel; x < value.Length && x < divide.Length; x++, i += step)
                        if (divide[x] > Quantum.Epsilon) d[i] = Quantum.FromDouble(Quantum.Range * (value[x] / divide[x]));
            }
            ArrayPool<double>.Shared.Return(scratch);
        });
        if (update) result.Synchronize();
        else result.Rewrite();
    }

    /// <summary>Bilinear interpolation of a row, first between two rows, then along them.</summary>
    private void Upsample(double[] plane, int y, Span<double> scratch, Span<double> target)
    {
        (int top, double w) = Position(y, _subRows);
        Span<double> a = scratch[.._subColumns], b = scratch.Slice(_subColumns, _subColumns);
        TensorPrimitives.Multiply(plane.AsSpan(top * _subColumns, _subColumns), 1.0 - w, a);
        TensorPrimitives.Multiply(plane.AsSpan(Math.Min(top + 1, _subRows - 1) * _subColumns, _subColumns), w, b);
        TensorPrimitives.Add(a, b, a);
        // The way to the next column; the last one has none, and there the weight is 0.
        for (int i = 0; i + 1 < a.Length; i++) b[i] = a[i + 1] - a[i];
        b[^1] = 0.0;
        ReadOnlySpan<int> offset = _offset.AsSpan(0, target.Length);
        ReadOnlySpan<double> weight = _weight.AsSpan(0, target.Length);
        int done = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            // Eight pixels lie within eight columns from the first one's.
            for (; done + V.Count <= target.Length && offset[done] + V.Count <= a.Length; done += V.Count)
            {
                int from = offset[done];
                Vector512<long> within = Vector512.WidenLower(Vector512.Create(Vector256.Create(offset.Slice(done, V.Count)), default)) - Vector512.Create((long)from);
                V start = Vector512.Shuffle(Vector512.Create<double>(a.Slice(from, V.Count)), within);
                V way = Vector512.Shuffle(Vector512.Create<double>(b.Slice(from, V.Count)), within);
                (start + Vector512.Create(weight.Slice(done, V.Count)) * way).CopyTo(target[done..]);
            }
        }
        for (int x = done; x < target.Length; x++)
        {
            int i = offset[x];
            target[x] = a[i] + weight[x] * b[i];
        }
    }

    /// <summary>One value for each block of pixels.</summary>
    private void Import(Origin origin, double[] plane)
    {
        if (_factor > 1) Downsample(origin, plane);
        else RowParallel.For(_rows, _image.Stride, y => ImportRow(origin, y, plane.AsSpan(y * _columns, _columns)));
    }

    private static void ImportRow(in Origin origin, int y, Span<double> q)
    {
        (Image image, int channel, PlaneType type) = origin;
        if (type == PlaneType.Intensity)
        {
            FilterIntensity.Row(image, y, q);
            TensorPrimitives.Multiply(q, Quantum.Scale, q);
            return;
        }
        int step = image.Channels, alpha = image.AlphaIndex;
        ReadOnlySpan<float> p = image.Row(y);
        if (channel >= image.Channels)
        {
            ReadOnlySpan<float> own = image.MetaRow(channel - image.Channels, y);
            if (type == PlaneType.Premultiplied)
                for (int x = 0, i = alpha; x < q.Length; x++, i += step) q[x] = Quantum.Scale * p[i] * Quantum.Scale * own[x];
            else
                for (int x = 0; x < q.Length; x++) q[x] = Quantum.Scale * own[x];
        }
        else if (type == PlaneType.Premultiplied)
            for (int x = 0, i = 0; x < q.Length; x++, i += step) q[x] = Quantum.Scale * p[i + alpha] * Quantum.Scale * p[i + channel];
        else
            for (int x = 0, i = channel; x < q.Length && i < p.Length; x++, i += step) q[x] = Quantum.Scale * p[i];
    }

    /// <summary>Averages blocks of factor x factor pixels, partial ones at the edges.</summary>
    private void Downsample(Origin origin, double[] target)
    {
        RowParallel.For(_subRows, (long)_columns * _factor, y =>
        {
            int first = y * _factor, last = Math.Min(first + _factor, _rows);
            double[] rented = ArrayPool<double>.Shared.Rent(2 * _columns);
            Span<double> sums = rented.AsSpan(0, _columns), row = rented.AsSpan(_columns, _columns);
            ImportRow(origin, first, sums);
            for (int v = first + 1; v < last; v++)
            {
                ImportRow(origin, v, row);
                TensorPrimitives.Add(sums, row, sums);
            }
            Span<double> d = target.AsSpan(y * _subColumns, _subColumns);
            for (int x = 0; x < d.Length; x++)
            {
                double sum = 0.0;
                int n = Math.Min(_factor, sums.Length);
                foreach (double t in sums[..n]) sum += t;
                sums = sums[n..];
                d[x] = sum / ((last - first) * n);
            }
            ArrayPool<double>.Shared.Return(rented);
        });
    }

    /// <summary>
    /// Mean over the window clipped to the plane, of one plane or of the product of two. The target must be another one.
    /// </summary>
    private void BoxMean(double[] source, double[]? factor, double[] target)
    {
        const int largestStreamed = 16;
        if (_subRadius <= largestStreamed) BoxMeanStreamed(source, factor, target);
        else BoxMeanPlanes(source, factor, target);
    }

    private void BoxMeanInPlace(double[][] planes, int k)
    {
        BoxMean(planes[k], null, _buffer);
        (planes[k], _buffer) = (_buffer, planes[k]);
    }

    /// <summary>
    /// Keeps only the rows of the window, which stay in the cache. The blocks do not depend on the number of threads, as the
    /// running sums of each start anew.
    /// </summary>
    private void BoxMeanStreamed(double[] source, double[]? factor, double[] target)
    {
        int columns = _subColumns, rows = _subRows, radius = _subRadius, block = Math.Max(64, 8 * radius);
        RowParallel.For((rows + block - 1) / block, columns * 6L * block, b =>
        {
            int from = b * block, to = Math.Min(from + block, rows), end = Math.Min(to + radius, rows), next = Math.Max(from - radius, 0);
            int held = 2 * radius + 2 + RowsAtOnce;
            double[] rented = ArrayPool<double>.Shared.Rent((held + RowsAtOnce + 1) * columns);
            Span<double> window = rented.AsSpan(0, held * columns), products = rented.AsSpan(held * columns, RowsAtOnce * columns);
            Span<double> sums = rented.AsSpan((held + RowsAtOnce) * columns, columns);
            sums.Clear();
            int count = 0;
            for (int added = next; added < Math.Min(from + radius + 1, rows); added++, count++) TensorPrimitives.Add(sums, Row(added, window, products), sums);
            for (int y = from; y < to; y++)
            {
                TensorPrimitives.Multiply(sums, 1.0 / count, target.AsSpan(y * columns, columns));
                if (y + 1 == to) break;
                if (y + radius + 1 < rows)
                {
                    TensorPrimitives.Add(sums, Row(y + radius + 1, window, products), sums);
                    count++;
                }
                if (y - radius >= 0)
                {
                    TensorPrimitives.Subtract(sums, Row(y - radius, window, products), sums);
                    count--;
                }
            }
            ArrayPool<double>.Shared.Return(rented);

            ReadOnlySpan<double> Row(int y, Span<double> window, Span<double> products)
            {
                while (next <= y)
                {
                    int n = Math.Min(RowsAtOnce, end - next), at = next % held;
                    n = Math.Min(n, held - at);
                    RowMeans(source, factor, next, n, products, window.Slice(at * columns, n * columns));
                    next += n;
                }
                return window.Slice(y % held * columns, columns);
            }
        });
    }

    private const int RowsAtOnce = 4;

    /// <summary>Running means along up to four rows. Together they hide the latency of the additions.</summary>
    private void RowMeans(double[] source, double[]? factor, int y, int rows, Span<double> products, Span<double> target)
    {
        int columns = _subColumns, radius = _subRadius;
        ReadOnlySpan<double> p = source.AsSpan(y * columns, rows * columns);
        if (factor is not null)
        {
            TensorPrimitives.Multiply(p, factor.AsSpan(y * columns, rows * columns), products);
            p = products[..(rows * columns)];
        }
        if (rows == RowsAtOnce)
        {
            ReadOnlySpan<double> p0 = p[..columns], p1 = p.Slice(columns, columns), p2 = p.Slice(2 * columns, columns), p3 = p.Slice(3 * columns, columns);
            Span<double> q0 = target[..columns], q1 = target.Slice(columns, columns), q2 = target.Slice(2 * columns, columns), q3 = target.Slice(3 * columns, columns);
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0;
            for (int i = 0; i <= radius && i < p0.Length; i++)
            {
                s0 += p0[i];
                s1 += p1[i];
                s2 += p2[i];
                s3 += p3[i];
            }
            for (int i = 0; i < q0.Length; i++)
            {
                q0[i] = s0;
                q1[i] = s1;
                q2[i] = s2;
                q3[i] = s3;
                int right = i + radius + 1, left = i - radius;
                if (right < p0.Length)
                {
                    s0 += p0[right];
                    s1 += p1[right];
                    s2 += p2[right];
                    s3 += p3[right];
                }
                if (left >= 0)
                {
                    s0 -= p0[left];
                    s1 -= p1[left];
                    s2 -= p2[left];
                    s3 -= p3[left];
                }
            }
        }
        else
        {
            for (int k = 0; k < rows; k++)
            {
                ReadOnlySpan<double> r = p.Slice(k * columns, columns);
                Span<double> q = target.Slice(k * columns, columns);
                double sum = 0.0;
                for (int i = 0; i <= radius && i < r.Length; i++) sum += r[i];
                for (int i = 0; i < q.Length; i++)
                {
                    q[i] = sum;
                    if (i + radius + 1 < r.Length) sum += r[i + radius + 1];
                    if (i - radius >= 0) sum -= r[i - radius];
                }
            }
        }
        for (int k = 0; k < rows; k++)
        {
            Span<double> q = target.Slice(k * columns, columns);
            int edge = Math.Min(radius, columns), inner = Math.Max(columns - 2 * edge, 0);
            for (int i = 0; i < edge; i++) q[i] /= Math.Min(i + radius + 1, columns);
            TensorPrimitives.Divide(q.Slice(edge, inner), 2 * radius + 1.0, q.Slice(edge, inner));
            for (int i = edge + inner; i < columns; i++) q[i] /= Math.Min(i + radius + 1, columns) - Math.Max(i - radius, 0);
        }
    }

    private void BoxMeanPlanes(double[] source, double[]? factor, double[] target)
    {
        int columns = _subColumns, rows = _subRows, radius = _subRadius;
        double[] buffer = _buffer;
        // In place, the target is the buffer: then the rows need another one.
        double[]? own = target == buffer ? ArrayPool<double>.Shared.Rent(rows * columns) : null;
        if (own is not null) buffer = own;
        RowParallel.For((rows + RowsAtOnce - 1) / RowsAtOnce, columns * 6L * RowsAtOnce, b =>
        {
            int y = b * RowsAtOnce, n = Math.Min(RowsAtOnce, rows - y);
            Span<double> q = buffer.AsSpan(y * columns, n * columns);
            double[] products = ArrayPool<double>.Shared.Rent(RowsAtOnce * columns);
            RowMeans(source, factor, y, n, products, q);
            ArrayPool<double>.Shared.Return(products);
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
        if (own is not null) ArrayPool<double>.Shared.Return(own);
    }

    /// <summary>
    /// Means of the guide, and 1/(variance + epsilon); for a colour guide the inverse of its regularised 3x3 covariance.
    /// </summary>
    private void Statistics(double[][] guide, double[][] mean, double[][] s)
    {
        for (int k = 0; k < guide.Length; k++) BoxMean(guide[k], null, mean[k]);
        for (int i = 0, k = 0; i < guide.Length; i++)
        {
            for (int j = i; j < guide.Length; j++, k++) BoxMean(guide[i], guide[j], s[k]);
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
    private void Coefficients(double[][] guide, double[][] meanGuide, double[][] s, double[] input, double[][] mean, double[][] product)
    {
        BoxMean(input, null, mean[0]);
        for (int k = 0; k < guide.Length; k++) BoxMean(guide[k], input, product[k]);
        int columns = _subColumns;
        RowParallel.For(_subRows, columns * 6L, y =>
        {
            int start = y * columns, end = start + columns;
            for (int i = start; i < end; i += V.Count)
            {
                int n = Math.Min(V.Count, end - i);
                V m = Load(mean[0], i, n), g0 = Load(meanGuide[0], i, n), c0 = Load(product[0], i, n) - g0 * m;
                if (guide.Length == 1)
                {
                    V a = c0 * Load(s[0], i, n);
                    Store(a, product[0], i, n);
                    Store(m - a * g0, mean[0], i, n);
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
                Store(m - (a0 * g0 + a1 * g1 + a2 * g2), mean[0], i, n);
            }
        });
        for (int k = 0; k < guide.Length; k++) BoxMeanInPlace(product, k);
        BoxMeanInPlace(mean, 0);
    }

    /// <summary>Statistics and coefficients of a channel that is its own guide: both need the same means.</summary>
    private void SelfCoefficients(double[] input, double[][] mean, double[][] product)
    {
        BoxMean(input, null, mean[0]);
        BoxMean(input, input, product[0]);
        int columns = _subColumns;
        V epsilon = Vector512.Create(_epsilon);
        double[] means = mean[0], squares = product[0];
        RowParallel.For(_subRows, columns * 4L, y =>
        {
            int start = y * columns, end = start + columns;
            for (int i = start; i < end; i += V.Count)
            {
                int n = Math.Min(V.Count, end - i);
                V m = Load(means, i, n), variance = Load(squares, i, n) - m * m;
                V a = variance * (V.One / (Vector512.Max(variance, V.Zero) + epsilon));
                Store(a, squares, i, n);
                Store(m - a * m, means, i, n);
            }
        });
        BoxMeanInPlace(product, 0);
        BoxMeanInPlace(mean, 0);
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
