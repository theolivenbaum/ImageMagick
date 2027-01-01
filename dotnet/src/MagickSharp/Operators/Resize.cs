using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>Port of MagickCore/resize.c.</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterResize(OperatorTable table)
    {
        table.Each("-resize", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Apply(image, r.Width, r.Height, image.Attributes.Filter);
        });
        // -geometry is registered with -composite, which reads the offset it records.
        table.Each("-thumbnail", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Thumbnail(image, r.Width, r.Height);
        });
        table.Each("-sample", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Sample(image, r.Width, r.Height);
        });
        table.Each("-scale", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Scale(image, r.Width, r.Height);
        });
        table.Each("-liquid-rescale", 1, (image, args) =>
        {
            GeometryFlags flags = ImageGeometry.ParseRegion(image, args[0], out Rect r);
            LiquidRescale.Apply(image, r.Width, r.Height, (flags & GeometryFlags.X) != 0 ? r.X : 1, (flags & GeometryFlags.Y) != 0 ? r.Y : 0);
        });
        table.Each("-adaptive-resize", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Interpolate(image, r.Width, r.Height, InterpolateMethod.Mesh);
        });
        table.Each("-interpolative-resize", 1, static (image, args) =>
        {
            ImageGeometry.ParseRegion(image, args[0], out Rect r);
            Resize.Interpolate(image, r.Width, r.Height, image.Attributes.Interpolate);
        });
        table.Each("-magnify", 0, static (image, args) => Magnify.Apply(image, args.Settings.Option("magnify:method") ?? "scale2x"));
        table.Each("-resample", 1, static (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if ((flags & (GeometryFlags.Rho | GeometryFlags.Sigma)) == 0)
                throw new MagickException($"invalid argument '{args[0]}' for -resample");
            Resize.Resample(image, g.Rho, (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho);
        });
    }
}

/// <summary>Changing the pixel dimensions of an image, in place.</summary>
public static partial class Resize
{
    /// <summary>ResizeImage(): separable filtering, by default Lanczos to shrink and Mitchell to enlarge.</summary>
    public static void Apply(Image image, int width, int height, FilterType filter = FilterType.Undefined)
    {
        if (MetaPlanes.Split(image, plane => Apply(plane, width, height, filter))) return;
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height && filter == FilterType.Undefined) return;
        double fx = width * Quantum.SafeReciprocal(image.Width), fy = height * Quantum.SafeReciprocal(image.Height);
        if (filter == FilterType.Undefined)
            filter = fx == 1.0 && fy == 1.0 ? FilterType.Point
                : image.Attributes.StorageClass == StorageClass.Pseudo || image.HasAlpha || fx * fy > 1.0
                    ? FilterType.Mitchell : FilterType.Lanczos;
        ResizeFilter weights = new(image.Attributes, filter);
        using Contributions columns = new(weights, image.Width, width, fx), rows = new(weights, image.Height, height, fy);

        Span<bool> update = stackalloc bool[image.Channels];
        image.GetUpdateFlags(update);
        bool[]? protectedChannels = update.Contains(false) ? update.ToArray() : null;
        Image result = Transform.NewCanvas(image, width, height);
        if (fx > 1.15 * fy) HorizontalFirst(image, result, columns, rows, protectedChannels);
        else VerticalFirst(image, result, columns, rows, protectedChannels, image.Masks?.Write);
        PixelMasks? masks = image.Masks;
        Transform.Adopt(image, result);
        if (masks is not null) image.Masks = masks.Map(mask => Nearest(mask, columns, rows));
        if (columns.Support > 0.5 || rows.Support > 0.5) MakeDirect(image);
    }

    /// <summary>The pixel nearest to the middle of each window, as the original gives masks and channels it must not filter.</summary>
    private static Image Nearest(Image image, Contributions columns, Contributions rows)
    {
        Image result = new(columns.Nearest.Length, rows.Nearest.Length, Colorspace.Gray, clear: false);
        for (int y = 0; y < result.Height; y++)
        {
            ReadOnlySpan<float> s = image.Row(rows.Nearest[y]);
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < d.Length; x++) d[x] = s[columns.Nearest[x]];
        }
        return result;
    }

    /// <summary>
    /// Takes the nearest pixel of the source instead of the filtered one where a write mask, active or not, protects at most
    /// half: that is what the original does.
    /// </summary>
    private static void KeepNearest(ReadOnlySpan<float> source, Span<float> target, ReadOnlySpan<float> mask, ReadOnlySpan<int> nearest, int channels)
    {
        for (int x = 0; x < target.Length / channels; x++)
        {
            int from = nearest.IsEmpty ? x : nearest[x];
            if (mask[from] <= Quantum.Range / 2) source.Slice(from * channels, channels).CopyTo(target[(x * channels)..]);
        }
    }

    private static void MakeDirect(Image image)
    {
        // The type survives this, unlike elsewhere.
        ImageType type = image.Attributes.Type;
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Type = type;
        image.Attributes.Colormap = null;
    }

    /// <summary>Filters each output row vertically into a scratch row, then horizontally into place.</summary>
    private static void VerticalFirst(Image image, Image result, Contributions columns, Contributions rows, bool[]? keep, float[]? mask)
    {
        int ch = image.Channels, samples = image.Stride;
        bool alpha = image.HasAlpha;
        long cost = (long)samples * Math.Min(rows.Taps, 64) / 4 + (long)result.Stride * Math.Min(columns.Taps, 64) / 2;
        RowParallel.ForRange(result.Height, alpha ? cost * 3 : cost, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(samples + FilterKernels.Padding);
            try
            {
                scratch.AsSpan(samples).Clear();
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<float> m = mask is null ? default : mask.AsSpan(rows.Nearest[y] * image.Width, image.Width);
                    FilterRow(image, y, alpha, rows, scratch.AsSpan(0, samples), keep);
                    if (mask is not null) KeepNearest(image.Row(rows.Nearest[y]), scratch.AsSpan(0, samples), m, default, ch);
                    FilterColumns(scratch, result.MutableRow(y), ch, alpha, columns, keep);
                    if (mask is not null) KeepNearest(scratch, result.MutableRow(y), m, columns.Nearest, ch);
                }
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
        });
    }

    private static void HorizontalFirst(Image image, Image result, Contributions columns, Contributions rows, bool[]? keep)
    {
        int ch = image.Channels, samples = image.Stride;
        float[]? mask = image.Masks?.Write;
        using Image middle = image.CloneEmpty(result.Width, image.Height);
        RowParallel.ForRange(image.Height, (long)middle.Stride * Math.Min(columns.Taps, 64) / 2 * (image.HasAlpha ? 3 : 1), (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(samples + FilterKernels.Padding);
            try
            {
                scratch.AsSpan(samples).Clear();
                for (int y = from; y < to; y++)
                {
                    image.Row(y).CopyTo(scratch);
                    FilterColumns(scratch, middle.MutableRow(y), ch, image.HasAlpha, columns, keep);
                    if (mask is not null) KeepNearest(scratch, middle.MutableRow(y), mask.AsSpan(y * image.Width, image.Width), columns.Nearest, ch);
                }
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
        });
        RowParallel.ForRange(result.Height, (long)result.Stride * Math.Min(rows.Taps, 64) / 4 * (image.HasAlpha ? 3 : 1), (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                FilterRow(middle, y, middle.HasAlpha, rows, result.MutableRow(y), keep);
                if (mask is null) continue;
                ReadOnlySpan<float> m = mask.AsSpan(rows.Nearest[y] * image.Width, image.Width), s = middle.Row(rows.Nearest[y]);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < result.Width; x++)
                    if (m[columns.Nearest[x]] <= Quantum.Range / 2) s.Slice(x * ch, ch).CopyTo(d[(x * ch)..]);
            }
        });
    }

    private static void FilterRow(Image source, int y, bool alpha, Contributions rows, Span<float> d, bool[]? keep)
    {
        int stride = source.Stride, ch = source.Channels;
        ReadOnlySpan<float> s = source.Pixels[(rows.Starts[y] * stride)..];
        if (rows.Counts[y] == 0) d.Clear();
        else if (alpha) FilterKernels.RowsAlpha(s, stride, rows.PreciseWeightsAt(y), d, ch);
        else FilterKernels.Rows(s, stride, rows.WeightsAt(y), d);
        if (keep is null) return;
        ReadOnlySpan<float> nearest = source.Row(rows.Nearest[y]);
        for (int c = 0; c < ch; c++) if (!keep[c]) for (int i = c; i < d.Length; i += ch) d[i] = nearest[i];
    }

    private static void FilterColumns(ReadOnlySpan<float> s, Span<float> d, int ch, bool alpha, Contributions columns, bool[]? keep)
    {
        if (alpha) FilterKernels.ColumnsAlpha(s, d, ch, columns.Starts, columns.Counts, columns.PreciseWeights, columns.Taps);
        else FilterKernels.Columns(s, d, ch, columns.Starts, columns.Counts, columns.Weights, columns.Taps);
        if (keep is null) return;
        ReadOnlySpan<int> nearest = columns.Nearest;
        for (int c = 0; c < ch; c++) if (!keep[c]) for (int x = 0; x < nearest.Length; x++) d[x * ch + c] = s[nearest[x] * ch + c];
    }

    /// <summary>InterpolativeResizeImage(): one interpolated lookup per output pixel, whatever the reduction.</summary>
    public static void Interpolate(Image image, int width, int height, InterpolateMethod method)
    {
        if (MetaPlanes.Split(image, plane => Interpolate(plane, width, height, method))) return;
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height) return;
        Image result = Transform.NewCanvas(image, width, height);
        double sx = (double)image.Width / width, sy = (double)image.Height / height;
        Span<bool> flags = stackalloc bool[image.Channels];
        image.GetUpdateFlags(flags);
        bool[]? update = flags.Contains(false) ? flags.ToArray() : null;
        if (method == InterpolateMethod.Undefined) method = image.Attributes.Interpolate;
        if (method is InterpolateMethod.Catrom or InterpolateMethod.Spline && (update is null || !image.HasAlpha)
            && image.Attributes.VirtualPixel != VirtualPixelMethod.Random) InterpolateBicubic(image, result, sx, sy, method);
        else RowParallel.ForRange(height, 20L * width, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = result.MutableRow(y);
                double v = (y + 0.5) * sy - 0.5;
                for (int x = 0; x < width; x++)
                    Interpolation.SampleChannels(image, method, (x + 0.5) * sx - 0.5, v, d.Slice(x * image.Channels, image.Channels), update);
            }
        });
        Transform.Adopt(image, result);
        MakeDirect(image);
    }

    /// <summary>
    /// The 4x4 interpolations of <see cref="Interpolation"/> for a grid: the weights of rows and columns multiply, so each row
    /// is a mix of four rows of the source, sampled along.
    /// </summary>
    private static void InterpolateBicubic(Image image, Image result, double sx, double sy, InterpolateMethod method)
    {
        const int margin = 3;
        int width = result.Width, ch = image.Channels, cc = image.ColorChannels, samples = (image.Width + 2 * margin) * ch;
        bool alpha = image.HasAlpha;
        int[] starts = ArrayPool<int>.Shared.Rent(width);
        double[] weights = ArrayPool<double>.Shared.Rent(4 * width);
        for (int x = 0; x < width; x++) starts[x] = (Weights((x + 0.5) * sx - 0.5, weights.AsSpan(4 * x, 4)) - 1 + margin) * ch;
        RowParallel.ForRange(result.Height, 12L * result.Stride + 4L * samples, (from, to) =>
        {
            float[] row = ArrayPool<float>.Shared.Rent(samples);
            double[] rows = ArrayPool<double>.Shared.Rent(5 * samples + Vector256<double>.Count);
            Span<double> mix = rows.AsSpan(4 * samples, samples + Vector256<double>.Count), wy = stackalloc double[4];
            int held = int.MinValue;
            for (int y = from; y < to; y++)
            {
                int top = Weights((y + 0.5) * sy - 0.5, wy) - 1;
                for (int j = held == int.MinValue ? top : Math.Max(top, held); j < top + 4; j++)
                {
                    Span<float> source = row.AsSpan(0, samples);
                    VirtualPixels.CopyRow(image, -margin, j, image.Width + 2 * margin, source);
                    Span<double> d = rows.AsSpan((j & 3) * samples, samples);
                    TensorPrimitives.ConvertTruncating<float, double>(source, d);
                    if (!alpha) continue;
                    for (; d.Length >= ch; d = d[ch..])
                        for (int c = 0; c < cc; c++) d[c] *= Quantum.Scale * d[cc];
                }
                held = top + 4;
                Span<double> m = mix[..samples];
                TensorPrimitives.Multiply(rows.AsSpan((top & 3) * samples, samples), wy[0], m);
                for (int j = 1; j < 4; j++) TensorPrimitives.MultiplyAdd(rows.AsSpan(((top + j) & 3) * samples, samples), wy[j], m, m);
                // Pixels are read four samples at a time, whatever their size.
                mix[samples..].Clear();
                Span<float> o = result.MutableRow(y);
                if (ch <= 4) Sample(mix, starts.AsSpan(0, width), weights, o, ch, alpha);
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        Span<double> w = weights.AsSpan(4 * x, 4);
                        ReadOnlySpan<double> s = mix.Slice(starts[x], 4 * ch);
                        Span<float> d = o.Slice(x * ch, ch);
                        double gamma = 1.0;
                        for (int c = ch - 1; c >= 0; c--)
                        {
                            double v = w[0] * s[c] + w[1] * s[c + ch] + w[2] * s[c + 2 * ch] + w[3] * s[c + 3 * ch];
                            d[c] = Quantum.FromDouble(alpha && c < cc ? gamma * v : v);
                            if (alpha && c == cc) gamma = Quantum.SafeReciprocal(Quantum.Scale * v);
                        }
                    }
                }
            }
            ArrayPool<float>.Shared.Return(row);
            ArrayPool<double>.Shared.Return(rows);
        });
        ArrayPool<int>.Shared.Return(starts);
        ArrayPool<double>.Shared.Return(weights);

        // The pixel at or before a position.
        int Weights(double position, Span<double> w)
        {
            int first = Interpolation.Floor(position);
            if (method == InterpolateMethod.Catrom) Interpolation.CatromWeights(position - first, w);
            else Interpolation.SplineWeights(position - first, w);
            return first;
        }

        static void Sample(ReadOnlySpan<double> mix, ReadOnlySpan<int> starts, ReadOnlySpan<double> weights, Span<float> o, int ch, bool alpha)
        {
            for (int x = 0; x < starts.Length; x++, weights = weights[4..], o = o[ch..])
            {
                ReadOnlySpan<double> s = mix.Slice(starts[x], 3 * ch + 4);
                Vector256<double> v = Vector256.Create(weights[0]) * Vector256.Create(s) + Vector256.Create(weights[1]) * Vector256.Create(s[ch..])
                    + Vector256.Create(weights[2]) * Vector256.Create(s[(2 * ch)..]) + Vector256.Create(weights[3]) * Vector256.Create(s[(3 * ch)..]);
                if (alpha) v = (v * Quantum.SafeReciprocal(Quantum.Scale * v.GetElement(ch - 1))).WithElement(ch - 1, v.GetElement(ch - 1));
                Vector128<float> f = Vector128.Narrow(v.GetLower(), v.GetUpper());
                f &= Vector128.Equals(f, f);
                if (o.Length >= 4) f.CopyTo(o);
                else for (int c = 0; c < ch; c++) o[c] = f.GetElement(c);
            }
        }
    }

    /// <summary>ResampleImage(): resizes so that the image keeps its physical size at a new resolution.</summary>
    public static void Resample(Image image, double resolutionX, double resolutionY)
    {
        const double defaultResolution = 72.0;
        if (!(resolutionX > 0.0) || !(resolutionY > 0.0)) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        ImageAttributes a = image.Attributes;
        double width = resolutionX * image.Width / (a.ResolutionX == 0.0 ? defaultResolution : a.ResolutionX) + 0.5;
        double height = resolutionY * image.Height / (a.ResolutionY == 0.0 ? defaultResolution : a.ResolutionY) + 0.5;
        if (!(width < int.MaxValue) || !(height < int.MaxValue)) throw new MagickException("width or height exceeds limit");
        Apply(image, (int)width, (int)height, a.Filter);
        image.Attributes.ResolutionX = resolutionX;
        image.Attributes.ResolutionY = resolutionY;
    }

    /// <summary>ThumbnailImage(): a cheap multi-step reduction that also drops metadata.</summary>
    public static void Thumbnail(Image image, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        int columns = image.Width, rows = image.Height;
        if (width != columns || height != rows)
        {
            int fx = (int)(columns * Quantum.SafeReciprocal(width)), fy = (int)(rows * Quantum.SafeReciprocal(height));
            FilterType filter = image.Attributes.Filter;
            if (fx > 4 && fy > 4) Sample(image, 4 * width, 4 * height);
            if (fx > 2 && fy > 2) Apply(image, 2 * width, 2 * height, FilterType.Box);
            Apply(image, width, height, filter == FilterType.Undefined ? FilterType.LanczosSharp : filter);
        }
        ImageAttributes a = image.Attributes;
        a.Page = default;
        a.Depth = 8;
        a.Interlace = Interlace.None;
        foreach (string name in a.Profiles.Keys.Where(k => k is not ("icc" or "icm")).ToList()) a.Profiles.Remove(name);
        a.Properties.Remove("comment");
        a.Properties["Thumb::Image::Width"] = columns.ToString();
        a.Properties["Thumb::Image::Height"] = rows.ToString();
    }

    /// <summary>ScaleImage(): averages the source area each output pixel covers.</summary>
    public static void Scale(Image image, int width, int height)
    {
        if (MetaPlanes.Split(image, plane => Scale(plane, width, height))) return;
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height) return;
        Image result = Transform.NewCanvas(image, width, height);
        using Contributions columns = new(image.Width, width, horizontal: true), rows = new(image.Height, height, horizontal: false);
        if (image.HasAlpha) ScaleAlpha(image, result, columns, rows);
        else VerticalFirst(image, result, columns, rows, null, null);
        Transform.Adopt(image, result, mask => Scale(mask, width, height));
        MakeDirect(image);
    }

    private static void ScaleAlpha(Image image, Image result, Contributions columns, Contributions rows)
    {
        bool[] blend = new bool[image.Channels];
        image.GetUpdateFlags(blend);
        blend[^1] = false;
        int samples = image.Stride;
        long cost = (long)samples * Math.Min(rows.Taps, 64) + (long)result.Stride * Math.Min(columns.Taps, 64);
        RowParallel.ForRange(result.Height, cost, (from, to) =>
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(samples);
            try
            {
                for (int y = from; y < to; y++)
                {
                    FilterKernels.RowsPremultiplied(image.Pixels[(rows.Starts[y] * samples)..], samples, rows.PreciseWeightsAt(y),
                        scratch.AsSpan(0, samples), blend);
                    FilterKernels.ColumnsPremultiplied(scratch, result.MutableRow(y), blend, columns);
                }
            }
            finally { ArrayPool<double>.Shared.Return(scratch); }
        });
    }

    /// <summary>SampleImage(): picks one source pixel per output pixel.</summary>
    public static void Sample(Image image, int width, int height)
    {
        if (MetaPlanes.Split(image, plane => Sample(plane, width, height))) return;
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height) return;
        double offsetX = 0.5 - Quantum.Epsilon, offsetY = offsetX;
        if (image.Attributes.Artifacts.TryGetValue("sample:offset", out string? text))
        {
            GeometryFlags flags = Geometry.Parse(text, out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) != 0)
            {
                offsetX = offsetY = g.Rho / 100.0 - Quantum.Epsilon;
                if ((flags & GeometryFlags.Sigma) != 0) offsetY = g.Sigma / 100.0 - Quantum.Epsilon;
            }
        }
        Image result = Transform.NewCanvas(image, width, height);
        int[] offsets = ArrayPool<int>.Shared.Rent(width);
        try
        {
            for (int x = 0; x < width; x++)
                offsets[x] = Math.Clamp((int)((x + offsetX) * image.Width / width), 0, image.Width - 1) * image.Channels;
            PixelLayout.Dispatch(image.Channels, new SampleAction(image, result, offsets, offsetY));
        }
        finally { ArrayPool<int>.Shared.Return(offsets); }
        Transform.Adopt(image, result, mask => Sample(mask, width, height));
    }

    private readonly struct SampleAction(Image source, Image result, int[] offsets, double offsetY) : IPixelLayoutAction
    {
        public void Run<TLayout>() where TLayout : struct, ICopyLayout
        {
            Image s = source, d = result;
            int[] columns = offsets;
            double shift = offsetY;
            RowParallel.ForRange(d.Height, d.Stride, (from, to) =>
            {
                int previous = -1, n = TLayout.Channels;
                for (int y = from; y < to; y++)
                {
                    int row = Math.Clamp((int)((y + shift) * s.Height / d.Height), 0, s.Height - 1);
                    Span<float> q = d.MutableRow(y);
                    if (row == previous) { d.Row(y - 1).CopyTo(q); continue; }
                    previous = row;
                    ReadOnlySpan<float> p = s.Row(row);
                    foreach (int o in columns.AsSpan(0, d.Width))
                    {
                        TLayout.Copy(p[o..], q);
                        q = q[n..];
                    }
                }
            });
        }
    }
}
