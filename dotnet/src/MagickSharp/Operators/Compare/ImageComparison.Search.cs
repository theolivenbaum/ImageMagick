using System.Buffers;
using System.Numerics.Tensors;

namespace MagickSharp.Operators;

public static partial class ImageComparison
{
    /// <summary>
    /// SimilarityImage(): compares <paramref name="template"/> with every position in <paramref name="image"/>, also with
    /// those where it sticks out at the right or bottom by up to half its area (artifact "compare:subimage-overlap").
    /// </summary>
    /// <param name="offset">Where the template fits best, with its size; the first of equally good places.</param>
    /// <param name="similarity">
    /// The metric there: the distortion, 0 for a perfect match, except that DPC, NCC, PHASE, PSNR and SSIM give a similarity.
    /// </param>
    /// <param name="threshold">
    /// The search ends after the first row with a place this similar, or with less distortion than this; -1 to search all.
    /// The original tests this in several rows at a time, so with more than one thread it finds one place or another.
    /// </param>
    /// <returns>
    /// A gray image, lighter where the template fits better and -infinity where it was not tried; null when the template is
    /// larger than the image. Rows after the end of the search are black; in the original they are uninitialised memory.
    /// </returns>
    public static Image? Search(Image image, Image template, Metric metric, out Rect offset, out double similarity,
        double threshold = SearchEverything)
    {
        offset = new(0, 0, template.Width, template.Height);
        similarity = 0.0;
        if (image.Width < template.Width || image.Height < template.Height) return null;
        using SubimageSearch search = new(image, template, metric);
        double[] map = ArrayPool<double>.Shared.Rent(image.Width * image.Height);
        try
        {
            int rows = search.Run(map, threshold);
            (offset.X, offset.Y, similarity) = search.Best(map, rows);
            if (Math.Abs(similarity) < Quantum.Epsilon) similarity = 0.0;
            Image result = image.CloneEmpty(image.Width, image.Height, Colorspace.Gray, hasAlpha: false);
            result.SetMetaChannels(image.MetaChannels);
            bool higher = SubimageSearch.HigherIsBetter(metric);
            RowParallel.For(image.Height, image.Width, y =>
            {
                ReadOnlySpan<double> s = map.AsSpan(y * image.Width, image.Width);
                Span<float> d = result.MutableRow(y);
                if (y >= rows)
                {
                    d.Clear();
                    return;
                }
                for (int x = 0; x < d.Length && x < s.Length; x++)
                    d[x] = (float)(Quantum.Range * (higher ? s[x] : 1.0 - s[x]));
            });
            for (int m = 0; m < image.MetaChannels; m++) if (image.UpdatesMeta(m)) result.SetMetaPlane(m, result);
            Dictionary<string, string> properties = image.Attributes.Properties;
            properties["similarity"] = Text(similarity);
            properties["similarity.offset.x"] = Text(offset.X);
            properties["similarity.offset.y"] = Text(offset.Y);
            return result;
        }
        finally { ArrayPool<double>.Shared.Return(map); }

        static string Text(double v) => v.ToString("G6", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant();
    }

    /// <summary>The default of -similarity-threshold.</summary>
    public const double SearchEverything = -1.0;

    /// <summary>
    /// The original measures every position on its own. Here the squared-error and correlation metrics come from one
    /// convolution, computed with Fourier transforms, and running sums; positions that compete for the best place are then
    /// measured exactly. The other simple metrics add up every position from prepared planes; the structural ones do as
    /// the original does.
    /// </summary>
    private sealed class SubimageSearch : IDisposable
    {
        private readonly Image _image, _template;
        private readonly Metric _metric;
        private readonly ChannelPair[] _channels;
        private readonly int _width, _height, _tw, _th, _paddedWidth, _paddedHeight;
        private readonly double[][] _planes = [], _templates = [];
        private readonly double[] _templateMeans = [];
        private readonly double _limit, _minimumOverlap;
        private readonly bool _edgesNeedCrops, _approximate, _hasOffset;

        public static bool HigherIsBetter(Metric metric)
            => metric is Metric.DPC or Metric.NCC or Metric.PSNR or Metric.PHASE or Metric.SSIM;

        public SubimageSearch(Image image, Image template, Metric metric)
        {
            (_image, _template, _metric) = (image, template, metric);
            (_width, _height, _tw, _th) = (image.Width, image.Height, template.Width, template.Height);
            Dictionary<string, string> artifacts = image.Attributes.Artifacts;
            _minimumOverlap = 0.5;
            if (artifacts.TryGetValue("compare:subimage-overlap", out string? overlap))
                _minimumOverlap = Math.Clamp(OptionParser.NumberOrPercent(overlap, 1.0), 0.0, 1.0);
            // Virtual pixels that repeat the crop, not the image, cannot come from a padded copy of the image.
            string? outside = artifacts.GetValueOrDefault("compare:virtual-pixels");
            _edgesNeedCrops = outside is not null && !Compositor.IsTrue(outside) || image.Attributes.VirtualPixel
                is not (VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge or VirtualPixelMethod.Background
                or VirtualPixelMethod.Black or VirtualPixelMethod.White or VirtualPixelMethod.Gray
                or VirtualPixelMethod.Transparent or VirtualPixelMethod.Mask);
            // The original counts the places from the corner of the canvas then, where parts of the template find no pixels.
            _hasOffset = image.Attributes.Page is not { X: 0, Y: 0 };
            using ChannelPairs pairs = new(image, template);
            _channels = pairs.Channels;
            double fuzz = FuzzyColor.Distance(image, template);
            _limit = (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);
            _paddedWidth = _width + _tw - 1;
            _paddedHeight = _height + _th - 1;
            if (metric is Metric.SSIM or Metric.DSSIM or Metric.PHASE or Metric.PHASH) return;
            // What a read mask hides differs from place to place.
            if (_hasOffset || pairs.IsMasked || _channels.Any(static c => c.Meta >= 0)) return;
            if ((long)_paddedWidth * _paddedHeight > int.MaxValue / 2) throw new MagickException("image too large to search");
            _planes = Prepare(image, _paddedWidth, _paddedHeight, false);
            _templates = Prepare(template, _tw, _th, true);
            _approximate = metric is Metric.MSE or Metric.RMSE or Metric.Undefined or Metric.PSNR or Metric.NCC or Metric.DPC;
            double[] means = Means(template);
            _templateMeans = Array.ConvertAll(_channels, c => template.IsGray && !c.IsAlpha && c.A > 0 ? 0.0 : means[c.B]);
        }

        public void Dispose()
        {
            foreach (double[] p in _planes) ArrayPool<double>.Shared.Return(p);
            foreach (double[] p in _templates) ArrayPool<double>.Shared.Return(p);
        }

        /// <summary>One plane per compared channel, in quantum units, colours multiplied by alpha if asked.</summary>
        private double[][] Prepare(Image image, int width, int height, bool second, bool weighted = true)
        {
            double[][] planes = Array.ConvertAll(_channels, _ => ArrayPool<double>.Shared.Rent(width * height));
            int ch = image.Channels, alpha = image.AlphaIndex;
            RowParallel.ForRange(height, (long)width * ch, (from, to) =>
            {
                float[] row = ArrayPool<float>.Shared.Rent(width * ch);
                for (int y = from; y < to; y++)
                {
                    VirtualPixels.CopyRow(image, 0, y, width, row);
                    for (int c = 0; c < planes.Length; c++)
                    {
                        Span<double> d = planes[c].AsSpan(y * width, width);
                        ReadOnlySpan<float> s = row.AsSpan(0, width * ch);
                        int o = second ? _channels[c].B : _channels[c].A;
                        bool weigh = weighted && image.HasAlpha && !_channels[c].IsAlpha;
                        for (int x = 0; x < d.Length && s.Length >= ch; x++, s = s[ch..])
                            d[x] = weigh ? Quantum.Scale * s[alpha] * s[o] : s[o];
                    }
                }
                ArrayPool<float>.Shared.Return(row);
            });
            return planes;
        }

        /// <summary>Fills the map with the metric for every position, up to the row where the search ends. Returns the number of rows.</summary>
        public int Run(double[] map, double threshold)
        {
            // How far the template may stick out. At other places the metric counts as the worst possible.
            double needed = _minimumOverlap * _tw * _th, worst = HigherIsBetter(_metric) ? -double.MaxValue : double.MaxValue;
            bool Allowed(int x, int y) => (double)Math.Min(_tw, _width - x) * Math.Min(_th, _height - y) >= needed;
            if (_approximate) Convolve(map);
            int insideX = _width - _tw, insideY = _height - _th;
            long cost = _approximate ? _width : (_planes.Length == 0 ? 200L : 1) * _width * _tw * _th * Math.Max(_channels.Length, 1);
            // No distortion is below zero.
            bool canStop = threshold != SearchEverything && (HigherIsBetter(_metric) || threshold > 0.0);
            int step = canStop && !_approximate ? RowParallel.MaxThreads : _height;
            for (int top = 0; top < _height; top += step)
            {
                int rows = Math.Min(step, _height - top);
                RowParallel.ForRange(rows, cost, (from, to) => Rows(top + from, top + to));
                for (int y = top; canStop && y < top + rows; y++)
                    if (IsEnough(map, y, threshold)) return y + 1;
            }
            return _height;

            void Rows(int from, int to)
            {
                double[] errors = ArrayPool<double>.Shared.Rent(2 * _tw);
                for (int y = from; y < to; y++)
                {
                    Span<double> row = map.AsSpan(y * _width, _width);
                    for (int x = 0; x < row.Length; x++)
                    {
                        if (!Allowed(x, y)) { row[x] = worst; continue; }
                        if (_planes.Length == 0 && _channels.Length > 0 || _edgesNeedCrops && (x > insideX || y > insideY)) row[x] = MeasureCrop(x, y);
                        else if (!_approximate) row[x] = MeasureExactly(x, y, errors);
                        if (double.IsNaN(row[x])) row[x] = worst;
                    }
                }
                ArrayPool<double>.Shared.Return(errors);
            }
        }

        private bool IsEnough(double[] map, int y, double threshold)
        {
            bool higher = HigherIsBetter(_metric);
            ReadOnlySpan<double> row = map.AsSpan(y * _width, _width);
            if (!_approximate) return higher ? TensorPrimitives.Max(row) >= threshold : TensorPrimitives.Min(row) < threshold;
            double[]? errors = null;
            for (int x = 0; x < row.Length; x++)
            {
                double v = row[x];
                if (Math.Abs(v - threshold) <= 1e-6 && !_edgesNeedCrops) v = MeasureExactly(x, y, errors ??= new double[2 * _tw]);
                if (higher ? v >= threshold : v < threshold) return true;
            }
            return false;
        }

        /// <summary>The best place in the first <paramref name="rows"/> rows of the map.</summary>
        public (int X, int Y, double Value) Best(double[] map, int rows)
        {
            bool higher = HigherIsBetter(_metric), approximate = _approximate;
            ReadOnlySpan<double> all = map.AsSpan(0, _width * rows);
            double best = higher ? TensorPrimitives.Max(all) : TensorPrimitives.Min(all);
            // The initial place is the origin, which others have to beat.
            int first = all.IndexOf(best);
            if (!approximate) return (first % _width, first / _width, all[first]);
            // An error of 1e-12 in the squares shows up as its square root in RMSE.
            double margin = _metric is Metric.RMSE or Metric.Undefined ? Math.Min(1e-6, 1e-11 / Math.Max(best, 1e-11)) : 1e-9;
            double[] errors = new double[2 * _tw];
            double exact = higher ? double.NegativeInfinity : double.PositiveInfinity;
            // When very many places are as good, the picture repeats itself there and the first is as exact as it gets.
            int tries = 0;
            for (int i = 0; i < all.Length && tries < 4096; i++)
            {
                if (higher ? all[i] < best - margin : all[i] > best + margin) continue;
                int x = i % _width, y = i / _width;
                double v = _edgesNeedCrops && (x > _width - _tw || y > _height - _th) ? map[i] : MeasureExactly(x, y, errors);
                map[i] = v;
                tries++;
                if (higher ? v > exact : v < exact) (exact, first) = (v, i);
                if (!higher && v == 0.0) break;
            }
            return (first % _width, first / _width, exact);
        }

        /// <summary>GetSimilarityMetric()</summary>
        private double MeasureCrop(int x, int y)
        {
            using Image crop = _image.Clone(), other = _template.Clone();
            if (!_hasOffset) crop.Attributes.Page = default;
            Transform.Crop(crop, new(x, y, _tw, _th), quiet: true);
            if (crop.Width < _tw || crop.Height < _th)
            {
                if (_metric == Metric.PHASH) Transform.Crop(other, new(0, 0, crop.Width, crop.Height));
                else crop.Attributes.Artifacts.TryAdd("compare:virtual-pixels", "true");
            }
            return MeasureRaw(crop, other, _metric)[^1];
        }

        private double MeasureExactly(int x, int y, double[] scratch)
        {
            if (_metric is Metric.NCC or Metric.DPC) return Correlation(x, y, scratch);
            if (_metric == Metric.PDC) return DifferingPixels(x, y, scratch);
            Span<double> errors = scratch.AsSpan(0, _tw);
            double total = 0, maximum = 0, significant = 0;
            for (int c = 0; c < _channels.Length; c++)
            {
                ErrorSums sums = default;
                for (int j = 0; j < _th; j++)
                {
                    TensorPrimitives.Subtract(_planes[c].AsSpan((y + j) * _paddedWidth + x, _tw), _templates[c].AsSpan(j * _tw, _tw), errors);
                    sums.Add(Sum(errors, _limit));
                }
                maximum = Math.Max(maximum, sums.Maximum);
                significant += sums.Significant;
                total += _metric switch
                {
                    Metric.AE => sums.SignificantAbsolute,
                    Metric.MAE or Metric.MEPP => sums.Absolute,
                    Metric.Fuzz => sums.SignificantSquared,
                    _ => sums.Squared,
                };
            }
            double area = Quantum.SafeReciprocal((double)_tw * _th), channels = Math.Max(_channels.Length, 1);
            return _metric switch
            {
                Metric.PAE => maximum * Quantum.Scale,
                Metric.AE or Metric.MAE or Metric.MEPP => total * Quantum.Scale * area / channels,
                Metric.Fuzz => total * (Quantum.Scale * Quantum.Scale) * Quantum.SafeReciprocal(significant),
                _ => FromSquares(total * (Quantum.Scale * Quantum.Scale) * area / channels),
            };
        }

        /// <summary>From the mean squared error to the metric that is built on it.</summary>
        private double FromSquares(double v) => _metric switch
        {
            Metric.MSE => v,
            Metric.PSNR => 10.0 * Math.Log10(Math.Max(Quantum.SafeReciprocal(v), double.Epsilon)) / (10.0 * Math.Log10(1.0 / Quantum.Epsilon)),
            _ => Math.Sqrt(Math.Max(v, 0.0)),
        };

        private double DifferingPixels(int x, int y, double[] scratch)
        {
            Span<double> errors = scratch.AsSpan(0, _tw);
            byte[] rented = ArrayPool<byte>.Shared.Rent(_tw);
            Span<byte> marks = rented.AsSpan(0, _tw);
            long count = 0;
            for (int j = 0; j < _th; j++)
            {
                marks.Clear();
                for (int c = 0; c < _channels.Length; c++)
                {
                    TensorPrimitives.Subtract(_planes[c].AsSpan((y + j) * _paddedWidth + x, _tw), _templates[c].AsSpan(j * _tw, _tw), errors);
                    MarkSignificant(errors, _limit, marks);
                }
                count += marks.Length - marks.Count((byte)0);
            }
            ArrayPool<byte>.Shared.Return(rented);
            return count * Quantum.SafeReciprocal((double)_tw * _th);
        }

        /// <summary>The mean of a channel over the part of the image under the template, not weighted by alpha.</summary>
        private double MeanUnder(int channel, int x, int y)
        {
            int w = Math.Min(_tw, _width - x), h = Math.Min(_th, _height - y), ch = _image.Channels, o = _channels[channel].A;
            double sum = 0;
            for (int j = 0; j < h; j++)
            {
                ReadOnlySpan<float> s = _image.Row(y + j).Slice(x * ch, w * ch);
                for (int i = o; i < s.Length; i += ch) sum += s[i];
            }
            return sum / ((double)w * h);
        }

        private double Correlation(int x, int y, double[] scratch)
        {
            (double Both, double A, double B) sums = default;
            for (int c = 0; c < _channels.Length; c++)
            {
                double mean = MeanUnder(c, x, y);
                for (int j = 0; j < _th; j++)
                    Accumulate(_planes[c].AsSpan((y + j) * _paddedWidth + x, _tw), _templates[c].AsSpan(j * _tw, _tw), mean, _templateMeans[c], ref sums);
            }
            return Normalize(sums.Both, sums.A, sums.B);
        }

        private double Normalize(double both, double a, double b)
            => both * Quantum.SafeReciprocal(_metric == Metric.NCC ? Math.Sqrt(a) * Math.Sqrt(b) : Math.Sqrt(a * b));

        /// <summary>The convolution metrics for all positions, accurate to about 1e-13 before any square root.</summary>
        private void Convolve(double[] map)
        {
            int count = _channels.Length, area = _tw * _th;
            bool correlate = _metric is Metric.NCC or Metric.DPC;
            // Working with values around zero in units of 1 keeps rounding errors small.
            double[] shift = new double[count], sumB = new double[count];
            double squaresB = 0;
            for (int c = 0; c < count; c++)
            {
                shift[c] = correlate ? _templateMeans[c] : TensorPrimitives.Sum<double>(_templates[c].AsSpan(0, area)) / area;
                foreach (double t in _templates[c].AsSpan(0, area))
                {
                    double v = Quantum.Scale * (t - shift[c]);
                    sumB[c] += v;
                    squaresB += v * v;
                }
            }
            CrossCorrelate(map, shift);
            // Means are of the plain samples, not weighted by alpha.
            double[][] raw = !correlate ? [] : !_image.HasAlpha ? _planes : Prepare(_image, _paddedWidth, _paddedHeight, false, false);
            RowParallel.ForRange(_height, 32L * _width * count, (from, to) =>
            {
                using WindowSums sums = new(_paddedWidth, _width, _tw, _th);
                double[] scratch = ArrayPool<double>.Shared.Rent(2 * _tw);
                // The running sums restart often enough not to accumulate errors.
                for (int y0 = from; y0 < to; y0 += _th)
                {
                    int rows = Math.Min(_th, to - y0);
                    double[][] first = new double[count][], second = new double[count][], means = new double[count][];
                    for (int c = 0; c < count; c++)
                    {
                        first[c] = ArrayPool<double>.Shared.Rent(rows * _width);
                        second[c] = ArrayPool<double>.Shared.Rent(rows * _width);
                        sums.Run(_planes[c], y0, rows, shift[c], first[c], second[c]);
                        if (!correlate) continue;
                        means[c] = ArrayPool<double>.Shared.Rent(rows * _width);
                        sums.RunInside(raw[c], y0, rows, shift[c], _height, means[c]);
                    }
                    for (int k = 0; k < rows; k++)
                    {
                        Span<double> row = map.AsSpan((y0 + k) * _width, _width);
                        for (int x = 0; x < row.Length; x++)
                        {
                            int i = k * _width + x;
                            double a = 0, product = row[x];
                            for (int c = 0; c < count; c++)
                            {
                                if (!correlate) { a += second[c][i]; continue; }
                                // Sum of (P - m)^2 and (P - m) Q from those of P, with m relative to the shift.
                                double m = means[c][i];
                                a += second[c][i] - 2.0 * m * first[c][i] + m * m * area;
                                product -= m * sumB[c];
                            }
                            if (!correlate) row[x] = FromSquares(Math.Max(a - 2.0 * product + squaresB, 0.0) / area / count);
                            // Hardly any contrast: rounding would decide.
                            else if (a < 1e-9 * area) row[x] = Correlation(x, y0 + k, scratch);
                            else row[x] = Normalize(product, a, squaresB);
                        }
                    }
                    foreach (double[]?[] set in (double[]?[][])[first, second, means])
                        foreach (double[]? p in set) if (p is not null) ArrayPool<double>.Shared.Return(p);
                }
                ArrayPool<double>.Shared.Return(scratch);
            });
            if (raw != _planes) foreach (double[] p in raw) ArrayPool<double>.Shared.Return(p);
        }

        /// <summary>Sum over the template of (P - shift) (Q - shift) at each position, all channels together, in units of 1.</summary>
        private void CrossCorrelate(double[] map, double[] shift)
        {
            (int bw, int bh) = (BlockSize(_tw, _paddedWidth), BlockSize(_th, _paddedHeight));
            Fft rowPlan = new(bw), columnPlan = bh == bw ? rowPlan : new(bh);
            int count = _channels.Length, stepX = bw - _tw + 1, stepY = bh - _th + 1;
            int across = (_width + stepX - 1) / stepX, down = (_height + stepY - 1) / stepY;
            bool parallelBlocks = across * down >= RowParallel.MaxThreads;
            RealFft2D[] templates = new RealFft2D[count];
            for (int i = 0; i < count; i++)
            {
                int c = i;
                templates[c] = new(rowPlan, columnPlan, parallel: true);
                templates[c].Forward((y, d) => TensorPrimitives.Subtract(_templates[c].AsSpan(y * _tw, _tw), shift[c], d[.._tw]), _th);
            }
            double scale = Quantum.Scale * Quantum.Scale / ((double)bw * bh);
            if (parallelBlocks) RowParallel.ForRange(across * down, 20L * count * bw * bh, Blocks);
            else Blocks(0, across * down);
            foreach (RealFft2D t in templates) t.Dispose();

            void Blocks(int from, int to)
            {
                using RealFft2D plane = new(rowPlan, columnPlan, !parallelBlocks), sum = new(rowPlan, columnPlan, !parallelBlocks);
                for (int b = from; b < to; b++)
                {
                    int x0 = b % across * stepX, y0 = b / across * stepY;
                    int usedX = Math.Min(bw, _paddedWidth - x0), usedY = Math.Min(bh, _paddedHeight - y0);
                    sum.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        int c = i;
                        plane.Forward((y, d) => TensorPrimitives.Subtract(_planes[c].AsSpan((y0 + y) * _paddedWidth + x0, usedX), shift[c], d[..usedX]), usedY);
                        templates[c].Correlate(plane, sum);
                    }
                    int columns = Math.Min(stepX, _width - x0), rows = Math.Min(stepY, _height - y0);
                    sum.Inverse((y, s) => TensorPrimitives.Multiply(s[..columns], scale, map.AsSpan((y0 + y) * _width + x0, columns)), rows);
                }
            }
        }

        /// <summary>A length that makes the transforms cheap: a few times the template, or all of the image.</summary>
        private static int BlockSize(int template, int padded)
        {
            double best = double.MaxValue;
            int choice = 0;
            for (int power = 16; ; power *= 2)
                foreach (int size in (ReadOnlySpan<int>)[power, power / 4 * 5, power / 2 * 3])
                {
                    if (size < template) continue;
                    int step = size - template + 1;
                    double cost = Math.Ceiling((padded - template + 1.0) / step) * size * (Math.Log2(size) + 4);
                    if (cost < best) (best, choice) = (cost, size);
                    if (size >= padded) return choice;
                }
        }
    }

    /// <summary>Sums of values and squares, less a constant and in units of 1, over a window at every position.</summary>
    private sealed class WindowSums(int stride, int columns, int width, int height) : IDisposable
    {
        private readonly double[] _values = ArrayPool<double>.Shared.Rent(stride + 1), _squares = ArrayPool<double>.Shared.Rent(stride + 1);
        private readonly double[] _sums = ArrayPool<double>.Shared.Rent(2 * columns);

        public void Run(double[] plane, int top, int rows, double shift, double[] first, double[] second)
        {
            Span<double> s = _sums.AsSpan(0, columns), q = _sums.AsSpan(columns, columns);
            s.Clear();
            q.Clear();
            for (int j = 0; j < height; j++) AddRow(plane, top + j, shift, 1.0, s, q);
            for (int k = 0; k < rows; k++)
            {
                if (k > 0)
                {
                    AddRow(plane, top + k + height - 1, shift, 1.0, s, q);
                    AddRow(plane, top + k - 1, shift, -1.0, s, q);
                }
                s.CopyTo(first.AsSpan(k * columns));
                q.CopyTo(second.AsSpan(k * columns));
            }
        }

        /// <summary>Means over the part of the window inside the image, less the constant.</summary>
        public void RunInside(double[] plane, int top, int rows, double shift, int bottom, double[] means)
        {
            Span<double> s = _sums.AsSpan(0, columns);
            s.Clear();
            for (int j = 0; j < height && top + j < bottom; j++) AddInside(plane, top + j, shift, 1.0, s);
            for (int k = 0; k < rows; k++)
            {
                if (k > 0)
                {
                    if (top + k + height - 1 < bottom) AddInside(plane, top + k + height - 1, shift, 1.0, s);
                    AddInside(plane, top + k - 1, shift, -1.0, s);
                }
                double inside = Math.Min(height, bottom - top - k);
                Span<double> d = means.AsSpan(k * columns, columns);
                for (int x = 0; x < d.Length; x++) d[x] = s[x] / (inside * Math.Min(width, columns - x));
            }
        }

        private void AddRow(double[] plane, int y, double shift, double sign, Span<double> s, Span<double> q)
        {
            Span<double> a = _values.AsSpan(0, stride + 1), b = _squares.AsSpan(0, stride + 1);
            Prefix(plane.AsSpan(y * stride, stride), shift, a, b);
            for (int x = 0; x < s.Length; x++)
            {
                s[x] += sign * (a[x + width] - a[x]);
                q[x] += sign * (b[x + width] - b[x]);
            }
        }

        private void AddInside(double[] plane, int y, double shift, double sign, Span<double> s)
        {
            Span<double> a = _values.AsSpan(0, stride + 1), b = _squares.AsSpan(0, stride + 1);
            Prefix(plane.AsSpan(y * stride, columns), shift, a, b);
            for (int x = 0; x < s.Length; x++) s[x] += sign * (a[Math.Min(x + width, columns)] - a[x]);
        }

        private static void Prefix(ReadOnlySpan<double> p, double shift, Span<double> a, Span<double> b)
        {
            double s = 0, q = 0;
            a[0] = b[0] = 0;
            for (int x = 0; x < p.Length; x++)
            {
                double v = Quantum.Scale * (p[x] - shift);
                a[x + 1] = s += v;
                b[x + 1] = q += v * v;
            }
        }

        public void Dispose()
        {
            ArrayPool<double>.Shared.Return(_values);
            ArrayPool<double>.Shared.Return(_squares);
            ArrayPool<double>.Shared.Return(_sums);
        }
    }
}
