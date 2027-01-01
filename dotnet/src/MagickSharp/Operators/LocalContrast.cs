using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// LocalContrastImage() (effect.c): pushes each pixel away from the mean of a wide triangular window. The original sums the
/// window for every pixel; two running box sums give the same triangle at a cost that does not depend on its width.
/// </summary>
internal static class LocalContrast
{
    public static void Apply(Image image, double radius, double strength)
    {
        int columns = image.Width, rows = image.Height, ch = image.Channels, cc = image.ColorChannels;
        double size = Math.Max(columns, rows) * 0.002 * Math.Abs(radius);
        if (!(size < (Array.MaxLength / 4 - Math.Max(columns, rows)) / 2)) throw new MagickException("width or height exceeds limit");
        int width = (int)size;
        double total = (float)((width + 1.0) * (width + 1.0));
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        // The original writes green and blue as well, which share the sample of a gray image and which -channel does not lock.
        if (image.IsGray) update[0] = true;
        Image result = image.CloneEmpty(columns, rows);
        // Neighbouring chunks repeat the work of a window's height, so they must be much taller than that.
        int threads = RowParallel.ThreadCount(rows, columns * 16L), chunks = width == 0 ? threads : Math.Clamp(rows / (2 * width), 1, threads);
        RowParallel.For(chunks, columns * 16L * rows / chunks, chunk =>
        {
            int from = (int)((long)rows * chunk / chunks), to = (int)((long)rows * (chunk + 1) / chunks);
            // Rows of luma y - width .. y + width + 1, in a ring.
            int ring = 2 * width + 2;
            float[] lumas = ArrayPool<float>.Shared.Rent(checked(ring * columns));
            float[] line = ArrayPool<float>.Shared.Rent(image.Stride);
            float[] padded = ArrayPool<float>.Shared.Rent(columns + 2 * width + 1);
            double[] sums = ArrayPool<double>.Shared.Rent(3 * columns);
            Span<double> triangle = sums.AsSpan(0, columns), ahead = sums.AsSpan(columns, columns), behind = sums.AsSpan(2 * columns, columns);
            sums.AsSpan(0, 3 * columns).Clear();
            for (int r = from - width; r <= from + width; r++)
            {
                Luma(image, r, line, Slot(r));
                double weight = width + 1 - Math.Abs(r - from);
                ReadOnlySpan<float> s = Slot(r);
                for (int x = 0; x < triangle.Length; x++) triangle[x] += weight * s[x];
                Add(r <= from ? behind : ahead, s, 1.0);
            }
            for (int y = from; y < to; y++)
            {
                if (y > from)
                {
                    // The window moves down: rows y .. y + width gain one weight, rows y - 1 - width .. y - 1 lose one.
                    Luma(image, y + width, line, Slot(y + width));
                    Add(ahead, Slot(y + width), 1.0);
                    TensorPrimitives.Add(triangle, ahead, triangle);
                    TensorPrimitives.Subtract(triangle, behind, triangle);
                    Add(ahead, Slot(y), -1.0);
                    Add(behind, Slot(y), 1.0);
                    Add(behind, Slot(y - 1 - width), -1.0);
                }
                Row(image, result, y, width, total, strength, triangle, Slot(y), padded, update);
            }
            ArrayPool<double>.Shared.Return(sums);
            ArrayPool<float>.Shared.Return(padded);
            ArrayPool<float>.Shared.Return(line);
            ArrayPool<float>.Shared.Return(lumas);

            Span<float> Slot(int row)
            {
                int m = row % ring;
                return lumas.AsSpan((m < 0 ? m + ring : m) * columns, columns);
            }
        });
        image.ReplacePixels(result);
    }

    private static void Add(Span<double> sums, ReadOnlySpan<float> row, double sign)
    {
        for (; sums.Length >= 8; sums = sums[8..], row = row[8..])
        {
            Vector256<float> v = Vector256.Create(row);
            Vector512<double> wide = Vector512.Create(Vector256.WidenLower(v),
                Vector256.WidenUpper(v));
            (Vector512.Create<double>(sums) + wide * sign).CopyTo(sums);
        }
        for (int i = 0; i < sums.Length; i++) sums[i] += sign * row[i];
    }

    /// <summary>GetPixelLuma().</summary>
    private static void Luma(Image image, int y, float[] line, Span<float> target)
    {
        int ch = image.Channels;
        VirtualPixels.CopyRow(image, 0, y, image.Width, line);
        ReadOnlySpan<float> p = line.AsSpan(0, image.Stride);
        if (image.IsGray)
        {
            for (int x = 0, i = 0; x < target.Length; x++, i += ch) target[x] = p[i];
            return;
        }
        for (int x = 0; x < target.Length && p.Length >= 3; x++, p = p[Math.Min(ch, p.Length)..])
        {
            float r = p[0], g = p[1], b = p[2];
            target[x] = r == g && g == b ? r : (float)(0.212656 * r + 0.715158 * g + 0.072186 * b);
        }
    }

    private static void Row(Image image, Image result, int y, int width, double total, double strength, ReadOnlySpan<double> vertical,
        ReadOnlySpan<float> luma, float[] padded, ReadOnlySpan<bool> update)
    {
        int columns = image.Width, ch = image.Channels, colors = Math.Min(image.ColorChannels, 3);
        Span<float> p = padded.AsSpan(0, columns + 2 * width + 1);
        for (int x = 0; x < columns; x++) p[width + x] = (float)(vertical[x] / total);
        // Mirrored around the first and last pixel, as often as the padding needs.
        for (int i = 1; i <= width; i++)
        {
            int offset = 0;
            if (columns > 1)
            {
                offset = i % (2 * (columns - 1));
                if (offset >= columns) offset = 2 * (columns - 1) - offset;
            }
            p[width - i] = p[width + offset];
            p[width + columns - 1 + i] = p[width + columns - 1 - offset];
        }
        p[^1] = 0f;
        double sum = 0.0, behind = 0.0, ahead = 0.0;
        for (int i = 0; i <= 2 * width; i++)
        {
            sum += (width + 1 - Math.Abs(i - width)) * (double)p[i];
            if (i <= width) behind += p[i]; else ahead += p[i];
        }
        ReadOnlySpan<float> s = image.Row(y);
        Span<float> d = result.MutableRow(y);
        s.CopyTo(d);
        ReadOnlySpan<float> entering = p[(2 * width + 1)..], center = p[(width + 1)..], leaving = p;
        double scale = strength / 100.0;
        for (int x = 0; x < luma.Length && d.Length >= colors; x++)
        {
            double v = luma[x], factor = (v + (v - sum / total) * scale) / v;
            for (int c = 0; c < colors; c++) if (update[c]) d[c] = Quantum.FromDouble(d[c] * factor);
            d = d[Math.Min(ch, d.Length)..];
            ahead += entering[x];
            sum += ahead - behind;
            ahead -= center[x];
            behind += (double)center[x] - leaving[x];
        }
    }
}
