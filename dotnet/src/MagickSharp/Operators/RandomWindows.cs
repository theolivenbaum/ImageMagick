namespace MagickSharp.Operators;

/// <summary>
/// Operators of effect.c and paint.c under "-virtual-pixel random". Every fetch of a pixel outside the image draws two new
/// numbers there, so the result depends on how often and in which order the original fetches: once per window, per channel or
/// per step. These versions follow it literally, without vectors, on one thread. They serve no other purpose.
/// </summary>
internal static class RandomWindows
{
    public static bool Applies(Image image)
        => image.Attributes.VirtualPixel == VirtualPixelMethod.Random && image is { IsMasked: false, MetaChannels: 0 };

    private delegate void PixelFilter(int x, int y, ReadOnlySpan<float> source, Span<float> target);

    /// <summary>Calls the filter for each pixel in turn.</summary>
    private static void Run(Image image, PixelFilter filter, Action<int>? beginRow = null)
    {
        Image result = image.CloneEmpty(image.Width, image.Height);
        int ch = image.Channels;
        for (int y = 0; y < image.Height; y++)
        {
            beginRow?.Invoke(y);
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < image.Width; x++) filter(x, y, s.Slice(x * ch, ch), d.Slice(x * ch, ch));
        }
        image.ReplacePixels(result);
    }

    private static bool[] Update(Image image)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        return update;
    }

    /// <summary>One fetch of a rectangle.</summary>
    private static void Fetch(Image image, int x, int y, int width, int height, float[] window)
    {
        int stride = width * image.Channels;
        for (int v = 0; v < height; v++) VirtualPixels.CopyRow(image, x, y + v, width, window.AsSpan(v * stride, stride));
    }

    /// <summary>The mean of one channel over a square inside a fetched window, colours weighted by alpha.</summary>
    /// <param name="at">First sample of the square.</param>
    private static double Mean(Image image, float[] window, int at, int stride, int width, int height, ReadOnlySpan<double> weights, int weightStride,
        int channel, out double gamma)
    {
        int ch = image.Channels, cc = image.ColorChannels;
        bool blend = image.HasAlpha && channel < cc;
        double sum = 0;
        gamma = 0;
        for (int v = 0; v < height; v++)
            for (int u = 0; u < width; u++)
            {
                int i = at + v * stride + u * ch;
                double k = weights[v * weightStride + u];
                if (blend) k *= Quantum.Scale * window[i + cc];
                sum += k * window[i + channel];
                gamma += k;
            }
        return sum;
    }

    /// <param name="sizeOf">Which window a pixel takes.</param>
    public static void Adaptive(Image image, int width, Func<int, int, int> sizeOf, (int Size, int Stride, double[] Weights)[] windows)
    {
        bool[] update = Update(image);
        int ch = image.Channels;
        float[] window = new float[width * width * ch];
        Run(image, (x, y, s, d) =>
        {
            (int size, int stride, double[] weights) = windows[sizeOf(x, y)];
            Fetch(image, x - size / 2, y - size / 2, size, size, window);
            for (int c = 0; c < ch; c++)
                d[c] = !update[c] ? s[c] : Quantum.FromDouble(Mean(image, window, 0, size * ch, size, size, weights, stride, c, out double gamma)
                    * Quantum.SafeReciprocal(gamma));
        });
    }

    /// <summary>Fetches single pixels, again for each channel.</summary>
    /// <param name="step">Where the j-th sample for a pixel lies, and its weight; null ends the list.</param>
    private static void Along(Image image, Func<int, int, int, (int X, int Y, double Weight)?> step, bool normalized)
    {
        bool[] update = Update(image);
        int ch = image.Channels, cc = image.ColorChannels;
        float[] pixel = new float[ch];
        Run(image, (x, y, s, d) =>
        {
            for (int c = 0; c < ch; c++)
            {
                d[c] = s[c];
                if (!update[c]) continue;
                bool blend = image.HasAlpha && c < cc;
                double sum = 0, gamma = 0;
                for (int j = 0; step(x, y, j) is { } at; j++)
                {
                    VirtualPixels.CopyPixel(image, at.X, at.Y, pixel);
                    double k = blend ? at.Weight * (Quantum.Scale * pixel[cc]) : at.Weight;
                    sum += k * pixel[c];
                    gamma += k;
                }
                d[c] = Quantum.FromDouble(blend || !normalized ? Quantum.SafeReciprocal(gamma) * sum : sum);
            }
        });
    }

    public static void Motion(Image image, (int X, int Y)[] steps, double[] weights)
        => Along(image, (x, y, j) => j < steps.Length ? (x + steps[j].X, y + steps[j].Y, weights[j]) : null, normalized: true);

    public static void Rotational(Image image, double[] cos, double[] sin, double centerX, double centerY, double blurRadius)
    {
        int n = cos.Length;
        Along(image, (x, y, j) =>
        {
            double dx = x - centerX, dy = y - centerY, radius = FilterMath.Hypot(dx, dy);
            long i = (long)j * (radius == 0 ? 1 : Math.Clamp((int)(blurRadius / radius), 1, n - 1));
            if (i >= n) return null;
            (int u, int v) = RotationalBlur.Position(centerX, centerY, dx, dy, cos[i], sin[i]);
            return (u, v, 1.0);
        }, normalized: false);
    }

    public static void Selective(Image image, int width, double sigma, double threshold)
    {
        int half = (width - 1) / 2, ch = image.Channels, cc = image.ColorChannels, columns = image.Width + width, size = columns * width;
        double[] weights = new double[width * width], chosen = new double[weights.Length];
        for (int i = 0; i < weights.Length; i++) weights[i] = Effect.Gaussian(i % width - half, i / width - half, sigma);
        // For a gray image this shares the pixels, and with them the random numbers.
        using Image gray = image.Clone();
        ColorspaceTransform.Convert(gray, Colorspace.Gray);
        float[] window = new float[checked(size * ch)], luminance = new float[size * gray.Channels];
        double[] own = new double[size], other = new double[size];
        bool[] update = Update(image);
        Run(image, (x, y, s, d) =>
        {
            double intensity = own[half * columns + x + half];
            for (int c = 0; c < ch; c++)
            {
                d[c] = s[c];
                if (!update[c]) continue;
                double[] compared = image.HasAlpha && c < cc ? own : other;
                for (int i = 0; i < weights.Length; i++)
                    chosen[i] = Math.Abs(compared[i / width * columns + x + i % width] - intensity) < threshold ? weights[i] : 0.0;
                double sum = Mean(image, window, x * ch, columns * ch, width, width, chosen, width, c, out double gamma);
                if (Math.Abs(gamma) >= Quantum.Epsilon) d[c] = Quantum.FromDouble(Quantum.SafeReciprocal(gamma) * sum);
            }
        }, y =>
        {
            Fetch(image, -half, y - half, columns, width, window);
            Fetch(gray, -half, y - half, columns, width, luminance);
            Intensities(image, window, own);
            Intensities(gray, luminance, other);
        });
    }

    private static void Intensities(Image image, float[] window, double[] target)
        => FilterIntensity.Row(window, image.Channels, image.ColorChannels, image.Colorspace, image.Attributes.Intensity, target);

    /// <param name="spatial">Weights by distance, all constant factors included.</param>
    public static void Bilateral(Image image, int width, int height, double[] spatial, double tonal)
    {
        int midX = width / 2, midY = height / 2, ch = image.Channels, centre = midY * width + midX;
        float[] window = new float[checked(width * height * ch)];
        double[] intensity = new double[spatial.Length], weights = new double[spatial.Length];
        bool[] update = Update(image);
        Run(image, (x, y, s, d) =>
        {
            Fetch(image, x - midX, y - midY, width, height, window);
            Intensities(image, window, intensity);
            foreach (ref double v in intensity.AsSpan()) v = Quantum.ToByte((float)v);
            for (int i = 0; i < weights.Length; i++)
            {
                double difference = intensity[i] - intensity[centre];
                weights[i] = spatial[i] * Math.Exp(-difference * difference * tonal);
            }
            for (int c = 0; c < ch; c++)
                d[c] = !update[c] ? s[c] : Quantum.FromDouble(Mean(image, window, 0, width * ch, width, height, weights, width, c, out double gamma)
                    * Quantum.SafeReciprocal(gamma));
        });
    }

    /// <param name="image">Replaced by the result.</param>
    /// <param name="blurred">The smoothed copy that everything is read from.</param>
    public static void Kuwahara(Image image, Image blurred, int size)
    {
        int ch = image.Channels, cc = image.ColorChannels, reach = size - 1, area = size * size;
        float[] window = new float[checked(area * ch)];
        double[] mean = new double[ch];
        bool[]? update = Interpolation.UpdateFlags(blurred);
        Run(image, (x, y, _, d) =>
        {
            double least = double.MaxValue;
            int left = 0, top = 0;
            for (int q = 0; q < 4; q++)
            {
                int qx = (q & 1) == 0 ? x - reach : x, qy = q < 2 ? y - reach : y;
                Fetch(blurred, qx, qy, size, size, window);
                Array.Clear(mean);
                for (int i = 0; i < window.Length; i++) mean[i % ch] += window[i];
                for (int c = 0; c < ch; c++) mean[c] /= area;
                double centre = Luma(mean[0], cc == 1 ? mean[0] : mean[1], cc == 1 ? mean[0] : mean[2], cc), variance = 0;
                for (int i = 0; i < window.Length; i += ch)
                {
                    double difference = Luma(window[i], window[cc == 1 ? i : i + 1], window[cc == 1 ? i : i + 2], cc) - centre;
                    variance += difference * difference;
                }
                if (variance < least) (least, left, top) = (variance, qx, qy);
            }
            Interpolation.SampleChannels(blurred, InterpolateMethod.Undefined, left + size / 2.0, top + size / 2.0, d, update);
        });

        static double Luma(double r, double g, double b, int colors) => colors == 1 ? r : FilterIntensity.Luma(r, g, b);
    }

    public static void Oil(Image image, int width)
    {
        int half = width / 2, ch = image.Channels, columns = image.Width + width;
        float[] window = new float[checked(columns * width * ch)];
        double[] intensity = new double[columns * width];
        int[] histogram = new int[256];
        bool[] update = Update(image);
        Run(image, (x, _, s, d) =>
        {
            Array.Clear(histogram);
            int count = 0, best = 0;
            for (int i = 0; i < width * width; i++)
            {
                int at = i / width * columns + i % width, level = Quantum.ToByte(Quantum.ClampPixel(intensity[at + x]));
                if (++histogram[level] > count) (count, best) = (histogram[level], at);
            }
            for (int c = 0; c < ch; c++) d[c] = update[c] ? window[(x + best) * ch + c] : s[c];
        }, y =>
        {
            Fetch(image, -half, y - half, columns, width, window);
            Compositor.IntensityRow(image, image.Colorspace, window, intensity);
        });
    }
}
