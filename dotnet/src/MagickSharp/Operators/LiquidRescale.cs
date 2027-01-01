using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// LiquidRescaleImage(): seam carving after Avidan and Shamir. Written from the published algorithm; the details (energy,
/// ties, rigidity, how pixels are inserted) reproduce what the Liquid Rescale library was observed to do.
/// </summary>
public static class LiquidRescale
{
    /// <summary>Resizes by removing or doubling the paths of pixels that matter least, first columns, then rows.</summary>
    /// <param name="maxShift">How far a path may move sideways from one row to the next.</param>
    /// <param name="rigidity">Cost of moving sideways.</param>
    public static void Apply(Image image, int width, int height, int maxShift = 1, double rigidity = 0)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height) return;
        if (width <= 2 || height <= 2)
        {
            Resize.Apply(image, width, height, image.Attributes.Filter);
            return;
        }
        if (maxShift < 0) throw new MagickException("negative seam shift");
        if ((long)width * height * image.Channels > int.MaxValue) throw new MagickException("image too large");
        Rect page = ImageGeometry.ScalePage(image, width, height);
        Image work = Scaled(image);
        // Masks and indexes are channels too: they move along and take part in the choice of paths.
        List<Image> extra = [];
        if (Indexes(image) is { } indexes) extra.Add(indexes);
        image.Attributes.StorageClass = StorageClass.Direct;
        if (image.Masks is not null) extra.AddRange(image.Masks.Images().Select(Scaled));
        int masks = extra.Count;
        // The meta channels as well.
        for (int i = 0; i < image.MetaChannels; i++)
        {
            using Image plane = image.MetaPlane(i);
            extra.Add(Scaled(plane));
        }
        work.DropMasks();
        try
        {
            work = ResizeWidth(work, extra, width, maxShift, (float)rigidity);
            if (height != work.Height)
            {
                Transform.Transpose(work);
                foreach (Image mask in extra) Transform.Transpose(mask);
                work = ResizeWidth(work, extra, height, maxShift, (float)rigidity);
                Transform.Transpose(work);
                foreach (Image mask in extra) Transform.Transpose(mask);
            }
            Unscale(work);
            for (int i = masks; i < extra.Count; i++)
            {
                Unscale(extra[i]);
                work.SetMetaPlane(i - masks, extra[i]);
            }
            image.DropMasks();
            image.ReplacePixels(work);
            image.Attributes.Page = page;
        }
        catch { work.Dispose(); throw; }
        finally { foreach (Image mask in extra) mask.Dispose(); }
    }

    /// <summary>The indexes of an image with a colormap of up to 256 colours, as samples.</summary>
    private static Image? Indexes(Image image)
    {
        if (!ImageTypes.IsIndexed(image) || image.FindIndexes(out PixelBuffer? owner) is not { } indices) return null;
        Image plane = new(image.Width, image.Height, Colorspace.Gray, false);
        Span<float> d = plane.MutablePixels;
        for (int i = 0; i < d.Length; i++) d[i] = (float)(Quantum.Scale * indices[i]);
        owner!.Release();
        return plane;
    }

    private static Image Scaled(Image image)
    {
        Image work = image.CloneEmpty(image.Width, image.Height);
        RowParallel.For(work.Height, work.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> row = work.MutableRow(y);
            for (int i = 0; i < row.Length; i++) row[i] = (float)(Quantum.Scale * s[i]);
        });
        return work;
    }

    private static void Unscale(Image work) => RowParallel.For(work.Height, work.Stride, y =>
    {
        Span<float> row = work.MutableRow(y);
        for (int i = 0; i < row.Length; i++) row[i] = (float)((double)Quantum.Range * row[i]);
    });

    private static Image ResizeWidth(Image image, List<Image> extra, int width, int maxShift, float rigidity)
    {
        while (image.Width != width)
        {
            // An image can at most double, less one column, before new paths are needed; a single column does double.
            int next = Math.Min(width, Math.Max(2 * image.Width - 1, image.Width + 1));
            Image result = image.CloneEmpty(next, image.Height);
            int[] order = ArrayPool<int>.Shared.Rent(image.Width * image.Height);
            try
            {
                using (SeamFinder finder = new(image, extra, maxShift, rigidity)) finder.Run(Math.Abs(next - image.Width), order);
                if (next < image.Width) Remove(image, result, order);
                else Insert(image, result, order);
                for (int i = 0; i < extra.Count; i++)
                {
                    Image mask = extra[i];
                    extra[i] = mask.CloneEmpty(next, mask.Height);
                    if (next < image.Width) Remove(mask, extra[i], order);
                    else Insert(mask, extra[i], order);
                    mask.Dispose();
                }
            }
            finally { ArrayPool<int>.Shared.Return(order); }
            image.Dispose();
            image = result;
        }
        return image;
    }

    private static void Remove(Image image, Image result, int[] order) => RowParallel.For(image.Height, image.Stride, y =>
    {
        int ch = image.Channels;
        ReadOnlySpan<int> o = order.AsSpan(y * image.Width, image.Width);
        ReadOnlySpan<float> s = image.Row(y);
        Span<float> d = result.MutableRow(y);
        for (int x = 0; x < o.Length;)
        {
            // Copy runs of pixels that stay.
            int run = o[x..].IndexOfAnyExcept(0);
            if (run < 0) run = o.Length - x;
            s.Slice(x * ch, run * ch).CopyTo(d);
            d = d[(run * ch)..];
            x += run + 1;
        }
    });

    /// <summary>In front of each pixel on a path goes the mean of it and its left neighbour.</summary>
    private static void Insert(Image image, Image result, int[] order) => RowParallel.For(image.Height, result.Stride, y =>
    {
        int ch = image.Channels;
        ReadOnlySpan<int> o = order.AsSpan(y * image.Width, image.Width);
        ReadOnlySpan<float> s = image.Row(y);
        Span<float> d = result.MutableRow(y);
        for (int x = 0; x < o.Length; x++)
        {
            ReadOnlySpan<float> pixel = s.Slice(x * ch, ch);
            if (o[x] != 0)
            {
                ReadOnlySpan<float> left = s.Slice(Math.Max(x - 1, 0) * ch, ch);
                for (int c = 0; c < ch; c++) d[c] = (float)(((double)left[c] + pixel[c]) / 2.0);
                d = d[ch..];
            }
            pixel.CopyTo(d);
            d = d[ch..];
        }
    });

    /// <summary>
    /// Finds paths from top to bottom one after the other, each the cheapest in what the earlier ones left. The planes keep
    /// the width of the image as distance between rows while the rows get shorter.
    /// </summary>
    private sealed class SeamFinder : IDisposable
    {
        /// <summary>
        /// The original does not follow up smaller changes of a cost, unless the path to the pixel takes another turn. This
        /// decides between paths of nearly the same cost.
        /// </summary>
        private const float Tolerance = 1e-5f;

        private readonly int _stride, _height, _shift;
        private readonly double[] _brightness;
        /// <summary>Cost of the cheapest path from the top to each pixel.</summary>
        private readonly float[] _cost;
        /// <summary>Column in the image of each pixel, and of the pixel above from which the cheapest path comes.</summary>
        private readonly int[] _column, _origin;
        /// <summary>Cost of moving sideways by i - _shift.</summary>
        private readonly float[] _penalty;
        private readonly float[] _row;
        private readonly int[] _rowOrigin, _seam;
        private int _width;

        public SeamFinder(Image image, List<Image> extra, int maxShift, float rigidity)
        {
            _width = _stride = image.Width;
            _height = image.Height;
            _shift = Math.Min(maxShift, _stride);
            int size = _stride * _height;
            _brightness = ArrayPool<double>.Shared.Rent(size);
            _cost = ArrayPool<float>.Shared.Rent(size);
            _column = ArrayPool<int>.Shared.Rent(size);
            _origin = ArrayPool<int>.Shared.Rent(size);
            _row = ArrayPool<float>.Shared.Rent(_stride);
            _rowOrigin = ArrayPool<int>.Shared.Rent(_stride);
            _seam = ArrayPool<int>.Shared.Rent(_height);
            _penalty = new float[2 * _shift + 1];
            for (int i = 0; i < _penalty.Length; i++) _penalty[i] = rigidity * (float)Math.Pow(Math.Abs(i - _shift), 1.5) / _height;
            RowParallel.For(_height, image.Stride, y =>
            {
                if (extra.Count == 0) Measure(image.Channels, image.Row(y), _brightness.AsSpan(y * _stride, _stride));
                else Measure(image, extra, y, _brightness.AsSpan(y * _stride, _stride));
                Span<int> column = _column.AsSpan(y * _stride, _stride);
                for (int x = 0; x < column.Length; x++) column[x] = x;
            });
        }

        public void Dispose()
        {
            ArrayPool<double>.Shared.Return(_brightness);
            ArrayPool<float>.Shared.Return(_cost);
            ArrayPool<int>.Shared.Return(_column);
            ArrayPool<int>.Shared.Return(_origin);
            ArrayPool<float>.Shared.Return(_row);
            ArrayPool<int>.Shared.Return(_rowOrigin);
            ArrayPool<int>.Shared.Return(_seam);
        }

        /// <summary>
        /// The original only sees the number of channels: CMYK without alpha counts as RGB with black for alpha.
        /// </summary>
        private static void Measure(int ch, ReadOnlySpan<float> s, Span<double> d)
        {
            for (int x = 0; x < d.Length && s.Length >= ch; x++, s = s[ch..])
            {
                d[x] = ch switch
                {
                    1 => s[0],
                    2 => (double)s[0] * s[1],
                    3 => ((double)s[0] + s[1] + s[2]) / 3.0,
                    4 => ((double)s[0] + s[1] + s[2]) / 3.0 * s[3],
                    5 => (1.0 - ((double)s[0] + s[1] + s[2]) / 3.0) * (1.0 - s[3]) * s[4],
                    // Beyond that the library knows no layout and takes the mean of all.
                    _ => Mean(s[..ch]),
                };
            }
        }

        private static double Mean(ReadOnlySpan<float> s)
        {
            double sum = 0;
            foreach (float v in s) sum += v;
            return sum / s.Length;
        }

        /// <summary>The same with masks as further channels.</summary>
        private static void Measure(Image image, List<Image> extra, int y, Span<double> d)
        {
            int ch = image.Channels, all = ch + extra.Count;
            float[] row = new float[all * image.Width];
            for (int x = 0; x < image.Width; x++)
            {
                image.Row(y).Slice(x * ch, ch).CopyTo(row.AsSpan(x * all));
                for (int i = 0; i < extra.Count; i++) row[x * all + ch + i] = extra[i].Row(y)[x];
            }
            Measure(all, row, d);
        }

        /// <summary>Numbers the pixels of each path in <paramref name="order"/>, from 1; the others get 0.</summary>
        public void Run(int count, int[] order)
        {
            order.AsSpan(0, _stride * _height).Clear();
            Energy(0, 0, _width, _cost);
            for (int y = 1; y < _height; y++) Cost(y, 0, _width, _cost.AsSpan(y * _stride, _width), _origin.AsSpan(y * _stride, _width));
            for (int k = 1; k <= count; k++)
            {
                Trace();
                for (int y = 0; y < _height; y++) order[y * _stride + _column[y * _stride + _seam[y]]] = k;
                if (k == count) break;
                Close();
                Update();
            }
        }

        /// <summary>Follows the cheapest path upwards; the leftmost one if there are several.</summary>
        private void Trace()
        {
            int x = TensorPrimitives.IndexOfMin(_cost.AsSpan((_height - 1) * _stride, _width));
            _seam[_height - 1] = x;
            for (int y = _height - 2; y >= 0; y--)
            {
                ReadOnlySpan<float> above = _cost.AsSpan(y * _stride, _width);
                int best = -1;
                float least = 0;
                for (int i = Math.Max(x - _shift, 0); i <= x + _shift && i < above.Length; i++)
                {
                    float v = above[i] + _penalty[i - x + _shift];
                    if (best < 0 || v < least) (best, least) = (i, v);
                }
                _seam[y] = x = best;
            }
        }

        /// <summary>Takes the path out of all planes.</summary>
        private void Close()
        {
            RowParallel.For(_height, _width, y =>
            {
                int at = y * _stride + _seam[y], rest = _width - 1 - _seam[y];
                _brightness.AsSpan(at + 1, rest).CopyTo(_brightness.AsSpan(at));
                _cost.AsSpan(at + 1, rest).CopyTo(_cost.AsSpan(at));
                _column.AsSpan(at + 1, rest).CopyTo(_column.AsSpan(at));
                _origin.AsSpan(at + 1, rest).CopyTo(_origin.AsSpan(at));
            });
            _width--;
        }

        /// <summary>
        /// Recomputes the costs that the last path changed. That area widens downwards from the path, but only as long as the
        /// values at its borders really differ.
        /// </summary>
        private void Update()
        {
            int from = int.MaxValue, to = -1, above = _seam[0];
            for (int y = 0; y < _height; y++)
            {
                int seam = _seam[y], reach = y == 0 ? 0 : _shift;
                from = Math.Max(Math.Min(Math.Min(seam, above) - 1, from) - reach, 0);
                to = Math.Min(Math.Max(Math.Max(seam, above) + 1, to) + reach + 1, _width);
                above = seam;
                Span<float> row = _cost.AsSpan(y * _stride + from, to - from), fresh = _row.AsSpan(0, row.Length);
                if (y == 0) Energy(0, from, to, fresh);
                else
                {
                    Span<int> origin = _origin.AsSpan(y * _stride + from, to - from), freshOrigin = _rowOrigin.AsSpan(0, origin.Length);
                    Cost(y, from, to, fresh, freshOrigin);
                    Hold(row, fresh, origin, freshOrigin);
                    freshOrigin.CopyTo(origin);
                }
                int same = row.CommonPrefixLength(fresh);
                if (same == row.Length)
                {
                    (from, to) = (int.MaxValue, -1);
                    continue;
                }
                int last = row.Length - 1;
                while (row[last] == fresh[last]) last--;
                fresh.CopyTo(row);
                (from, to) = (from + same, from + last);
            }
        }

        /// <summary>Puts back old costs that hardly changed.</summary>
        private static void Hold(ReadOnlySpan<float> old, Span<float> fresh, ReadOnlySpan<int> origin, ReadOnlySpan<int> freshOrigin)
        {
            int x = 0;
            for (; x <= fresh.Length - 16; x += 16)
            {
                Vector512<float> o = Vector512.Create(old.Slice(x, 16)), f = Vector512.Create<float>(fresh.Slice(x, 16));
                Vector512<float> near = Vector512.LessThan(Vector512.Abs(f - o), Vector512.Create(Tolerance));
                Vector512<int> same = Vector512.Equals(Vector512.Create(origin.Slice(x, 16)), Vector512.Create(freshOrigin.Slice(x, 16)));
                Vector512.ConditionalSelect(near & same.AsSingle(), o, f).CopyTo(fresh.Slice(x, 16));
            }
            for (; x < fresh.Length; x++) if (origin[x] == freshOrigin[x] && Math.Abs(fresh[x] - old[x]) < Tolerance) fresh[x] = old[x];
        }

        /// <summary>The change in brightness across the pixels [from, to) of a row.</summary>
        private void Energy(int y, int from, int to, Span<float> d)
        {
            ReadOnlySpan<double> b = _brightness.AsSpan(y * _stride, _width);
            if (b.Length == 1)
            {
                d[0] = 0;
                return;
            }
            int x = from, o = 0;
            if (x == 0 && x < to)
            {
                d[o++] = (float)Math.Abs(b[1] - b[0]);
                x++;
            }
            int end = Math.Min(to, b.Length - 1);
            Vector512<double> half = Vector512.Create(0.5);
            for (; x + 16 <= end; x += 16, o += 16)
            {
                Vector512<double> p = (Vector512.Create(b.Slice(x + 1, 8)) - Vector512.Create(b.Slice(x - 1, 8))) * half;
                Vector512<double> q = (Vector512.Create(b.Slice(x + 9, 8)) - Vector512.Create(b.Slice(x + 7, 8))) * half;
                Vector512.Narrow(Vector512.Abs(p), Vector512.Abs(q)).CopyTo(d[o..]);
            }
            for (; x < end; x++) d[o++] = (float)Math.Abs((b[x + 1] - b[x - 1]) / 2.0);
            if (x < to) d[o] = (float)Math.Abs(b[x] - b[x - 1]);
        }

        /// <summary>
        /// Energy plus the cheapest way to get here from the row above, for the pixels [from, to), and where it comes from.
        /// </summary>
        private void Cost(int y, int from, int to, Span<float> d, Span<int> origin)
        {
            d = d[..(to - from)];
            Energy(y, from, to, d);
            ReadOnlySpan<float> above = _cost.AsSpan((y - 1) * _stride, _width);
            ReadOnlySpan<int> columns = _column.AsSpan((y - 1) * _stride, _width);
            int x = from;
            // Where all moves stay inside the image they are tried for many pixels at once.
            for (; x < Math.Min(_shift, to); x++) Choose(above, columns, x, ref d[x - from], ref origin[x - from]);
            int end = Math.Min(to, _width - _shift);
            for (; x + 16 <= end; x += 16)
            {
                Vector512<float> least = Vector512.Create(above.Slice(x - _shift, 16)) + Vector512.Create(_penalty[0]);
                Vector512<int> source = Vector512.Create(columns.Slice(x - _shift, 16));
                for (int i = 1; i < _penalty.Length; i++)
                {
                    Vector512<float> v = Vector512.Create(above.Slice(x - _shift + i, 16)) + Vector512.Create(_penalty[i]);
                    Vector512<float> less = Vector512.LessThan(v, least);
                    least = Vector512.ConditionalSelect(less, v, least);
                    source = Vector512.ConditionalSelect(less.AsInt32(), Vector512.Create(columns.Slice(x - _shift + i, 16)), source);
                }
                Span<float> t = d.Slice(x - from, 16);
                (Vector512.Create<float>(t) + least).CopyTo(t);
                source.CopyTo(origin.Slice(x - from, 16));
            }
            for (; x < to; x++) Choose(above, columns, x, ref d[x - from], ref origin[x - from]);
        }

        private void Choose(ReadOnlySpan<float> above, ReadOnlySpan<int> columns, int x, ref float cost, ref int origin)
        {
            float least = float.PositiveInfinity;
            for (int i = Math.Max(x - _shift, 0); i <= x + _shift && i < above.Length; i++)
            {
                float v = above[i] + _penalty[i - x + _shift];
                if (v < least) (least, origin) = (v, columns[i]);
            }
            cost += least;
        }
    }
}
