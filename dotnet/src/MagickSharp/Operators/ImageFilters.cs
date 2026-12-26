namespace MagickSharp.Operators;

/// <summary>-process: the filter modules of the original (filters/), of which there is one.</summary>
internal static class ImageFilters
{
    public static void Run(IReadOnlyList<Image> images, string text)
    {
        string[] words = text.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return;
        int equal = words[0].IndexOf('=');
        string name = equal >= 0 ? words[0][..equal] : words[0].Replace("-", "");
        if (!name.Equals("analyze", StringComparison.Ordinal)) throw new MagickException($"unable to load module `{name}'");
        foreach (Image image in images) Analyze(image);
    }

    /// <summary>filters/analyze.c: statistics of lightness and saturation as properties.</summary>
    private static void Analyze(Image image)
    {
        int ch = image.Channels, green = image.IsGray ? 0 : 1, blue = image.IsGray ? 0 : 2;
        // One set of sums per row, so that the result does not depend on the number of threads.
        double[] sums = new double[image.Height * 8];
        RowParallel.ForRange(image.Height, image.Stride * 24L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                double l1 = 0, l2 = 0, l3 = 0, l4 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
                for (int i = 0; i + blue < s.Length; i += ch)
                {
                    (double saturation, double lightness) = Describe(s[i], s[i + green], s[i + blue]);
                    double b = lightness * Quantum.Range, b2 = b * b, v = saturation * Quantum.Range, v2 = v * v;
                    l1 += b; l2 += b2; l3 += b2 * b; l4 += b2 * b2;
                    s1 += v; s2 += v2; s3 += v2 * v; s4 += v2 * v2;
                }
                ReadOnlySpan<double> row = [l1, l2, l3, l4, s1, s2, s3, s4];
                row.CopyTo(sums.AsSpan(y * 8));
            }
        });
        Span<double> total = stackalloc double[8];
        for (int i = 0; i < sums.Length; i++) total[i & 7] += sums[i];
        Report("brightness", total[..4]);
        Report("saturation", total[4..]);

        void Report(string name, ReadOnlySpan<double> sum)
        {
            double area = (double)image.Width * image.Height, mean = sum[0] / area, kurtosis = 0, skewness = 0;
            double deviation = Math.Sqrt(sum[1] / area - sum[0] / area * sum[0] / area);
            if (Math.Abs(deviation) >= Quantum.Epsilon)
            {
                kurtosis = (sum[3] / area - 4.0 * mean * sum[2] / area + 6.0 * mean * mean * sum[1] / area - 3.0 * mean * mean * mean * mean)
                    / (deviation * deviation * deviation * deviation) - 3.0;
                skewness = (sum[2] / area - 3.0 * mean * sum[1] / area + 2.0 * mean * mean * mean) / (deviation * deviation * deviation);
            }
            Dictionary<string, string> p = image.Attributes.Properties;
            p[$"filter:{name}.mean"] = CFormat.G(mean);
            p[$"filter:{name}.standard-deviation"] = CFormat.G(deviation);
            p[$"filter:{name}.kurtosis"] = CFormat.G(kurtosis);
            p[$"filter:{name}.skewness"] = CFormat.G(skewness);
        }
    }

    /// <summary>ConvertRGBToHSL() without the hue.</summary>
    private static (double Saturation, double Lightness) Describe(double r, double g, double b)
    {
        double max = Math.Max(Quantum.Scale * r, Math.Max(Quantum.Scale * g, Quantum.Scale * b));
        double min = Math.Min(Quantum.Scale * r, Math.Min(Quantum.Scale * g, Quantum.Scale * b));
        double c = max - min, lightness = (max + min) / 2.0;
        if (c <= 0) return (0, lightness);
        return (lightness <= 0.5 ? c * Quantum.SafeReciprocal(2.0 * lightness) : c * Quantum.SafeReciprocal(2.0 - 2.0 * lightness), lightness);
    }
}
