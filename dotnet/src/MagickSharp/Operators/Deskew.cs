using System.Buffers;
using System.Numerics;

namespace MagickSharp.Operators;

/// <summary>DeskewImage(): finds the slope of text lines with a Radon transform and rotates it away.</summary>
public static class Deskew
{
    /// <summary>
    /// Straightens the image and records the angle as the artifact "deskew:angle". "deskew:auto-crop" set to true also
    /// crops the result.
    /// </summary>
    /// <param name="threshold">Samples below this count as ink.</param>
    public static void Apply(Image image, double threshold)
    {
        double degrees = FindAngle(image, threshold), radians = DistortCoefficients.Radians(degrees % 360.0);
        ImageAttributes a = image.Attributes;
        a.Artifacts["deskew:angle"] = degrees.ToString("G17", System.Globalization.CultureInfo.InvariantCulture);
        string? option = a.Artifacts.GetValueOrDefault("deskew:auto-crop");
        bool crop = option?.ToLowerInvariant() is "true" or "on" or "yes" or "1";
        (VirtualPixelMethod outside, PixelColor background) = (a.VirtualPixel, a.Background);
        Transform.UseVirtualPixel(image, VirtualPixelMethod.Background);
        // Of the values that mean "true", only "1" is also a border width to take the background colour from.
        if (option == "1") a.Background = BorderAverage(image, background);
        (double sine, double cosine) = Math.SinCos(radians);
        Distort.Apply(image, DistortMethod.AffineProjection, [cosine, sine, -sine, cosine, 0, 0], bestFit: true);
        if (crop) Crop(image);
        (image.Attributes.VirtualPixel, image.Attributes.Background) = (outside, background);
    }

    private static void Crop(Image image)
    {
        Rect page = image.Attributes.Page, r;
        using (Image median = Median(image)) r = BoundingBox.Find(median);
        if (r.Width != 0 && r.Height != 0)
        {
            Transform.Crop(image, new(r.X + page.X, r.Y + page.Y, r.Width, r.Height));
            return;
        }
        PixelColor none = image.Attributes.Background with { Alpha = 0, HasAlpha = true };
        Image dot = Transform.NewBackground(image, 1, 1, ref none);
        dot.Attributes.Page = new(-1, -1, image.Width, image.Height);
        Transform.Adopt(image, dot);
    }

    /// <summary>StatisticImage() with a 3x3 median, which works on values rounded to 16 bits.</summary>
    private static Image Median(Image image)
    {
        Image result = image.CloneEmpty(image.Width, image.Height);
        int ch = image.Channels, stride = (image.Width + 2) * ch;
        RowParallel.ForRange(image.Height, 40L * image.Stride, (from, to) =>
        {
            float[] rows = ArrayPool<float>.Shared.Rent(3 * stride);
            Span<float> window = stackalloc float[9];
            for (int y = from; y < to; y++)
            {
                for (int k = 0; k < 3; k++)
                {
                    Span<float> row = rows.AsSpan(k * stride, stride);
                    VirtualPixels.CopyRow(image, -1, y + k - 1, image.Width + 2, row);
                    foreach (ref float v in row) v = MathF.Floor(Math.Clamp(v, 0f, 65535f) + 0.5f);
                }
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < d.Length; x++)
                {
                    for (int k = 0; k < 9; k++) window[k] = rows[k / 3 * stride + x + k % 3 * ch];
                    window.Sort();
                    d[x] = window[4];
                }
            }
            ArrayPool<float>.Shared.Return(rows);
        });
        return result;
    }

    /// <summary>GetImageBackgroundColor() for a border of one pixel.</summary>
    private static PixelColor BorderAverage(Image image, PixelColor background)
    {
        Span<double> sum = stackalloc double[5];
        sum.Clear();
        int ch = image.Channels, count = 0;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            int step = y == 0 || y == image.Height - 1 ? 1 : Math.Max(1, image.Width - 1);
            for (int x = 0; x < image.Width; x += step, count++)
                for (int c = 0; c < ch; c++) sum[c] += Quantum.Scale * row[x * ch + c];
        }
        double scale = Quantum.Range / (double)count;
        bool gray = image.IsGray;
        return background with
        {
            Red = Quantum.ClampPixel(scale * sum[0]),
            Green = Quantum.ClampPixel(scale * sum[gray ? 0 : 1]),
            Blue = Quantum.ClampPixel(scale * sum[gray ? 0 : 2]),
            Alpha = image.HasAlpha ? Quantum.ClampPixel(scale * sum[image.AlphaIndex]) : background.Alpha,
        };
    }

    private static double FindAngle(Image image, double threshold)
    {
        int width = 1, height = image.Height;
        while (width < (image.Width + 7) / 8) width <<= 1;
        // Ink pixels in every group of eight, stored by column so that the projection can add whole columns.
        ushort[] counts = new ushort[width * height], left = new ushort[width * height], scratch = new ushort[width * height];
        RowParallel.ForRange(height, image.Stride, (from, to) =>
        {
            int ch = image.Channels, colors = Math.Min(3, image.ColorChannels);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                for (int x = 0; x < image.Width; x++, row = row[ch..])
                {
                    bool ink = row[0] < threshold;
                    if (colors == 3) ink = ink | row[1] < threshold | row[2] < threshold;
                    if (ink) counts[(x >> 3) * height + y]++;
                }
            }
        });
        int groups = (image.Width + 7) / 8;
        for (int x = 0; x < groups; x++) counts.AsSpan(x * height, height).CopyTo(left.AsSpan((groups - 1 - x) * height));
        long[] projection = new long[2 * width - 1];
        Project(left, scratch, width, height, -1, projection);
        Project(counts, scratch, width, height, 1, projection);
        long most = 0;
        int skew = 0;
        for (int i = 0; i < projection.Length; i++)
            if (projection[i] > most) (most, skew) = (projection[i], i - width + 1);
        return -Math.Atan((double)skew / width / 8) * 180.0 / Math.PI;
    }

    /// <summary>
    /// RadonProjection(): sums along lines of every slope, doubling the span each pass, then rates each slope by how much
    /// neighbouring lines differ.
    /// </summary>
    private static void Project(ushort[] p, ushort[] q, int width, int height, int sign, long[] projection)
    {
        for (int step = 1; step < width; step *= 2)
        {
            for (int x = 0; x < width; x += 2 * step)
                for (int i = 0; i < step; i++)
                {
                    ReadOnlySpan<ushort> a = p.AsSpan((x + i) * height, height), b = p.AsSpan((x + i + step) * height, height);
                    AddShifted(a, b, i, q.AsSpan((x + 2 * i) * height, height));
                    AddShifted(a, b, i + 1, q.AsSpan((x + 2 * i + 1) * height, height));
                }
            (p, q) = (q, p);
        }
        for (int x = 0; x < width; x++)
        {
            ReadOnlySpan<ushort> column = p.AsSpan(x * height, height);
            long sum = 0;
            for (int y = 0; y + 1 < column.Length; y++)
            {
                long delta = column[y] - column[y + 1];
                sum += delta * delta;
            }
            projection[width + sign * x - 1] = sum;
        }
    }

    /// <summary>a[y] + b[y + shift], where b is 0 past its end.</summary>
    private static void AddShifted(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, int shift, Span<ushort> sum)
    {
        a.CopyTo(sum);
        if (shift >= b.Length) return;
        b = b[shift..];
        sum = sum[..b.Length];
        for (; b.Length >= Vector<ushort>.Count; b = b[Vector<ushort>.Count..], sum = sum[Vector<ushort>.Count..])
            (new Vector<ushort>(sum) + new Vector<ushort>(b)).CopyTo(sum);
        for (int i = 0; i < b.Length; i++) sum[i] += b[i];
    }
}
