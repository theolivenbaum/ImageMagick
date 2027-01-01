using System.Buffers;
using System.Numerics.Tensors;

namespace MagickSharp.Operators;

/// <summary>Port of MagickCore/paint.c: colour replacement, flood fill and oil painting.</summary>
public static class Painter
{
    /// <summary>OpaquePaintImage(): replaces pixels that match (or with <paramref name="invert"/>, do not match) a colour.</summary>
    public static void Opaque(Image image, in PixelColor target, in PixelColor fill, bool invert)
    {
        Canvas.ConformImage(image, fill);
        Canvas.ConformImage(image, target);
        ColorMatcher matcher = new(image, ColorspaceTransform.Conform(target, image.Colorspace, image));
        float[] color = FillSamples(image, ColorspaceTransform.Conform(fill, image.Colorspace, image));
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        // The channel mask of a gray image governs its red alias only; green and blue are always written.
        if (image.IsGray) update[0] = true;
        int ch = image.Channels;
        EditRows(image, 4, (_, row) =>
        {
            for (; row.Length >= ch; row = row[ch..])
            {
                if (matcher.Matches(row) == invert) continue;
                for (int c = 0; c < color.Length; c++) if (update[c]) row[c] = color[c];
            }
        });
    }

    /// <summary>TransparentPaintImage(): changes the alpha of matching pixels, adding an alpha channel if needed.</summary>
    public static void Transparent(Image image, in PixelColor target, float alpha, bool invert)
    {
        AlphaChannel.Require(image);
        ColorMatcher matcher = new(image, target);
        int ch = image.Channels, a = image.AlphaIndex;
        EditRows(image, 4, (_, row) =>
        {
            for (; row.Length >= ch; row = row[ch..]) if (matcher.Matches(row) != invert) row[a] = alpha;
        });
    }

    /// <summary>TransparentPaintImageChroma(): as <see cref="Transparent"/>, for all colours between two limits.</summary>
    public static void TransparentChroma(Image image, PixelColor low, PixelColor high, float alpha, bool invert)
    {
        AlphaChannel.Require(image);
        int ch = image.Channels, a = image.AlphaIndex, g = image.IsGray ? 0 : 1, b = image.IsGray ? 0 : 2;
        EditRows(image, 2, (_, row) =>
        {
            for (; row.Length >= ch; row = row[ch..])
            {
                bool match = row[0] >= low.Red && row[0] <= high.Red && row[g] >= low.Green && row[g] <= high.Green
                    && row[b] >= low.Blue && row[b] <= high.Blue;
                if (match != invert) row[a] = alpha;
            }
        });
    }

    private readonly record struct Segment(int Row, int Left, int Right, int Step);

    /// <summary>
    /// FloodfillPaintImage(): fills the 4-connected area around a point whose pixels match <paramref name="target"/>, or
    /// with <paramref name="invert"/> the area bounded by that colour. A <paramref name="pattern"/> is tiled over the image in
    /// place of the colour.
    /// </summary>
    public static void FloodFill(Image image, int x, int y, in PixelColor target, in PixelColor fill, bool invert, Image? pattern = null)
    {
        if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height) return;
        Canvas.RetagAsRgb(image);
        if (fill.HasAlpha) image.AddAlpha();
        int width = image.Width, height = image.Height, ch = image.Channels;
        byte[] plane = ArrayPool<byte>.Shared.Rent(width * height);
        Segment[] stack = ArrayPool<Segment>.Shared.Rent(1024);
        try
        {
            plane.AsSpan(0, width * height).Clear();
            if (image.IsMasked) MarkProtected(image, plane);
            FindArea(image, new ColorMatcher(image, target), plane, ref stack, x, y, invert);
            float[] color = FillSamples(image, fill);
            bool[] update = new bool[ch];
            image.GetUpdateFlags(update);
            EditRows(image, 1, (row, d) =>
            {
                ReadOnlySpan<byte> mask = plane.AsSpan(row * width, width);
                for (int start = mask.IndexOf((byte)1); start >= 0;)
                {
                    int length = mask[start..].IndexOf((byte)0);
                    if (length < 0) length = width - start;
                    if (pattern is not null) Tile(image, pattern, d.Slice(start * ch, length * ch), start, row, update);
                    else for (int i = start * ch; i < (start + length) * ch; i += ch)
                        for (int c = 0; c < color.Length; c++) if (update[c]) d[i + c] = color[c];
                    int next = mask[(start + length)..].IndexOf((byte)1);
                    start = next < 0 ? -1 : start + length + next;
                }
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plane);
            ArrayPool<Segment>.Shared.Return(stack);
        }
    }

    /// <summary>GetFillColor() for a run of pixels: the samples of the pattern as they are, whatever its colorspace.</summary>
    private static void Tile(Image image, Image pattern, Span<float> d, int x, int y, ReadOnlySpan<bool> update)
    {
        int ch = update.Length, step = pattern.Channels, from = x % pattern.Width * step;
        ReadOnlySpan<float> s = pattern.Row(y % pattern.Height);
        for (; d.Length >= ch; d = d[ch..])
        {
            ReadOnlySpan<float> p = s.Slice(from, step);
            for (int c = 0; c < ch; c++)
            {
                if (!update[c]) continue;
                d[c] = c == image.AlphaIndex ? pattern.HasAlpha ? p[^1] : Quantum.Opaque
                    : c == 3 ? pattern.ColorChannels == 4 ? p[3] : 0f
                    // A gray image gets red, green and blue in turn.
                    : pattern.IsGray ? p[0] : p[image.IsGray ? 2 : c];
            }
            from += step;
            if (from == s.Length) from = 0;
        }
    }

    /// <summary>
    /// The original collects the area in the red channel of a clone after clearing that. The clone is masked, so what the mask
    /// keeps there counts as part of the area.
    /// </summary>
    private static void MarkProtected(Image image, Span<byte> plane)
    {
        using Image clear = new(image.Width, image.Height, Colorspace.Gray, clear: true);
        using Image red = image.Clone();
        red.RemoveAlphaChannel();
        ColorspaceTransform.Assign(red, Colorspace.Gray);
        red.Overwrite(clear);
        ReadOnlySpan<float> p = red.Pixels;
        for (int i = 0; i < p.Length; i++) if (p[i] != 0f) plane[i] = 1;
    }

    /// <summary>Marks the area in <paramref name="plane"/>, segment by segment in the original's order.</summary>
    private static void FindArea(Image image, ColorMatcher matcher, Span<byte> plane, ref Segment[] stack, int x0, int y0, bool invert)
    {
        const int limit = 524288;
        int width = image.Width, height = image.Height, ch = image.Channels, count = 0, start = 0;
        Push(ref stack, y0, x0, x0, 1);
        Push(ref stack, y0 + 1, x0, x0, -1);
        while (count > 0)
        {
            Segment s = stack[--count];
            int left = s.Left, right = s.Right, step = s.Step, y = s.Row + step, x = left;
            ReadOnlySpan<float> row = image.Row(y);
            Span<byte> marks = plane.Slice(y * width, width);
            for (; x >= 0 && marks[x] == 0 && matcher.Matches(row[(x * ch)..]) != invert; x--) marks[x] = 1;
            bool skip = x >= left;
            if (!skip)
            {
                start = x + 1;
                if (start < left) Push(ref stack, y, start, left - 1, -step);
                x = left + 1;
            }
            do
            {
                if (!skip)
                {
                    for (; x < width && marks[x] == 0 && matcher.Matches(row[(x * ch)..]) != invert; x++) marks[x] = 1;
                    Push(ref stack, y, start, x - 1, step);
                    if (x > right + 1) Push(ref stack, y, right + 1, x - 1, -step);
                }
                skip = false;
                for (x++; x <= right && marks[x] == 0 && matcher.Matches(row[(x * ch)..]) == invert; x++) { }
                start = x;
            } while (x <= right);
        }

        void Push(ref Segment[] segments, int row, int left, int right, int step)
        {
            if (count >= limit) throw new MagickException("segment stack overflow");
            if ((uint)(row + step) >= (uint)height) return;
            if (count == segments.Length)
            {
                Segment[] larger = ArrayPool<Segment>.Shared.Rent(count * 2);
                segments.CopyTo(larger, 0);
                ArrayPool<Segment>.Shared.Return(segments);
                segments = larger;
            }
            segments[count++] = new(row, left, right, step);
        }
    }

    /// <summary>
    /// OilPaintImage(): every pixel takes the colour found where the most frequent brightness level around it first
    /// reaches its final count.
    /// </summary>
    public static Image Oil(Image image, double radius, double sigma)
    {
        int width = KernelWidth(radius, sigma), half = width / 2, columns = image.Width, ch = image.Channels;
        if (RandomWindows.Applies(image))
        {
            Image painted = image.Clone();
            RandomWindows.Oil(painted, width);
            return painted;
        }
        int planeWidth = columns + width, planeHeight = image.Height + width;
        Image result = image.CloneEmpty(columns, image.Height);
        result.SetMetaChannels(image.MetaChannels);
        Image[] planes = MetaPlanes.All(image, withAlpha: false);
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        byte[] plane = ArrayPool<byte>.Shared.Rent(checked(planeWidth * planeHeight));
        try
        {
            // Brightness levels of the image and its surroundings.
            RowParallel.ForRange(planeHeight, planeWidth * 4L, (from, to) =>
            {
                float[] row = ArrayPool<float>.Shared.Rent(planeWidth * ch);
                double[] intensity = ArrayPool<double>.Shared.Rent(planeWidth);
                for (int y = from; y < to; y++)
                {
                    VirtualPixels.CopyRow(image, -half, y - half, planeWidth, row.AsSpan(0, planeWidth * ch));
                    Compositor.IntensityRow(image, image.Colorspace, row, intensity.AsSpan(0, planeWidth));
                    Span<byte> levels = plane.AsSpan(y * planeWidth, planeWidth);
                    for (int x = 0; x < levels.Length; x++) levels[x] = Quantum.ToByte(Quantum.ClampPixel(intensity[x]));
                }
                ArrayPool<float>.Shared.Return(row);
                ArrayPool<double>.Shared.Return(intensity);
            });
            RowParallel.ForRange(image.Height, columns * (32L + 4 * width), (from, to) =>
            {
                Span<int> histogram = stackalloc int[256];
                Span<float> pixel = stackalloc float[ch];
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> window = plane.AsSpan(y * planeWidth, planeWidth * width);
                    ReadOnlySpan<float> center = image.Row(y);
                    Span<float> d = result.MutableRow(y);
                    histogram.Clear();
                    for (int v = 0; v < width; v++) foreach (byte level in window.Slice(v * planeWidth, width)) histogram[level]++;
                    for (int x = 0; ; x++)
                    {
                        (int u, int v) = FirstToReachMaximum(window[x..], histogram, planeWidth, width);
                        VirtualPixels.CopyPixel(image, x + u - half, y + v - half, pixel);
                        for (int c = 0; c < pixel.Length; c++) d[x * ch + c] = update[c] ? pixel[c] : center[x * ch + c];
                        for (int m = 0; m < planes.Length; m++)
                        {
                            if (image.UpdatesMeta(m)) VirtualPixels.CopyPixel(planes[m], x + u - half, y + v - half, pixel);
                            result.MutableMetaRow(m, y)[x] = image.UpdatesMeta(m) ? pixel[0] : image.MetaRow(m, y)[x];
                        }
                        if (x == columns - 1) break;
                        for (int i = x; i < window.Length; i += planeWidth)
                        {
                            histogram[window[i]]--;
                            histogram[window[i + width]]++;
                        }
                    }
                }
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plane);
            foreach (Image meta in planes) meta.Dispose();
        }
        return result;
    }

    /// <summary>
    /// Position in the window of the level that is the first to reach the highest count: of the levels with that count,
    /// the one whose last occurrence comes first.
    /// </summary>
    private static (int U, int V) FirstToReachMaximum(ReadOnlySpan<byte> window, ReadOnlySpan<int> histogram, int stride, int width)
    {
        int most = TensorPrimitives.Max(histogram), first = histogram.IndexOf(most), last = histogram.LastIndexOf(most);
        if (most == 1) return (0, 0);
        if (first == last)
        {
            for (int v = width - 1; ; v--)
            {
                int u = window.Slice(v * stride, width).LastIndexOf((byte)first);
                if (u >= 0) return (u, v);
            }
        }
        Span<bool> open = stackalloc bool[256];
        int left = 0;
        for (int i = first; i <= last; i++) if (histogram[i] == most) { open[i] = true; left++; }
        for (int v = width - 1; ; v--)
        {
            ReadOnlySpan<byte> row = window.Slice(v * stride, width);
            for (int u = width - 1; u >= 0; u--)
            {
                if (!open[row[u]]) continue;
                open[row[u]] = false;
                if (--left == 0) return (u, v);
            }
        }
    }

    /// <summary>GetOptimalKernelWidth2D().</summary>
    internal static int KernelWidth(double radius, double sigma)
    {
        if (radius > Quantum.Epsilon) return (int)(2.0 * Math.Ceiling(radius) + 1.0);
        double gamma = Math.Abs(sigma);
        if (gamma <= Quantum.Epsilon) return 3;
        double alpha = Quantum.SafeReciprocal(2.0 * gamma * gamma), sum = 1.0 + 2.0 * Math.Exp(-alpha);
        int width = 5;
        for (; ; width += 2)
        {
            // The 2D weights are products, so their sum is the square of the 1D sum.
            int j = (width - 1) / 2;
            double edge = Math.Exp(-j * (double)j * alpha);
            sum += 2.0 * edge;
            if (edge / (sum * sum) < Quantum.Scale) return width - 2;
        }
    }

    /// <summary>Samples of a fill colour. In a gray image the blue one wins, being the last the original writes.</summary>
    private static float[] FillSamples(Image image, in PixelColor c)
    {
        float[] samples = new float[image.Channels];
        samples[0] = (float)(image.IsGray ? c.Blue : c.Red);
        if (!image.IsGray) { samples[1] = (float)c.Green; samples[2] = (float)c.Blue; }
        if (image.ColorChannels == 4) samples[3] = (float)c.Black;
        if (image.HasAlpha) samples[image.AlphaIndex] = (float)c.Alpha;
        return samples;
    }

    private delegate void RowEdit(int y, Span<float> row);

    /// <summary>Edits rows in place; shared storage is copied row by row on the way, while the row is in the cache.</summary>
    private static void EditRows(Image image, int costPerSample, RowEdit edit)
    {
        bool fresh = image.IsShared;
        Image result = fresh ? image.CloneEmpty(image.Width, image.Height) : image;
        RowParallel.ForRange(image.Height, image.Stride * (long)costPerSample, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = result.MutableRow(y);
                if (fresh) image.Row(y).CopyTo(row);
                edit(y, row);
            }
        });
        if (fresh) image.ReplacePixels(result);
    }
}
