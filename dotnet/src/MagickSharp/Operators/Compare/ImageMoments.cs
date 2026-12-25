namespace MagickSharp.Operators;

/// <summary>GetImageMoments() and GetImagePerceptualHash() (MagickCore/statistic.c), as far as the PHASH metric needs them.</summary>
internal static class ImageMoments
{
    /// <summary>Hash values per channel and colorspace: the logarithms of the image's invariant moments.</summary>
    public const int HashCount = 7;

    /// <summary>Hashes indexed by channel number (red, green, blue, black, alpha), colorspace, invariant.</summary>
    public static double[,,] PerceptualHash(Image image)
    {
        string[] names = (image.Attributes.Artifacts.GetValueOrDefault("phash:colorspaces") ?? "xyY,HSB")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        List<Colorspace> spaces = [];
        foreach (string name in names.Take(6))
        {
            if (!OptionParser.TryEnum(name, out Colorspace space)) break;
            spaces.Add(space);
        }
        double[,,] hash = new double[5, spaces.Count, HashCount];
        using Image blurred = ImageComparison.RunOperator(image, "-blur", "0x1");
        for (int j = 0; j < spaces.Count; j++)
        {
            using Image converted = blurred.Clone();
            ColorspaceTransform.Convert(converted, spaces[j]);
            double[][] invariants = Invariants(converted);
            for (int c = 0; c < 5; c++)
                for (int k = 0; k < HashCount; k++)
                    hash[c, j, k] = -Math.Log10(Math.Max(Math.Abs(invariants[c][k]), double.Epsilon));
        }
        return hash;
    }

    /// <summary>Hu's invariants by channel number.</summary>
    private static double[][] Invariants(Image image)
    {
        double[][] result = [new double[HashCount], new double[HashCount], new double[HashCount], new double[HashCount], new double[HashCount]];
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        for (int c = 0; c < image.Channels; c++) if (update[c]) result[c == image.AlphaIndex ? 4 : c] = Invariants(image, c);
        return result;
    }

    private static double[] Invariants(Image image, int channel)
    {
        int width = image.Width, height = image.Height, ch = image.Channels;
        double m00 = 0, m10 = 0, m01 = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            double s0 = 0, s1 = 0;
            for (int x = 0, i = channel; x < width; x++, i += ch)
            {
                double p = Quantum.Scale * row[i];
                s0 += p;
                s1 += x * p;
            }
            m00 += s0;
            m10 += s1;
            m01 += y * s0;
        }
        double cx = m10 * Quantum.SafeReciprocal(m00), cy = m01 * Quantum.SafeReciprocal(m00);
        double m11 = 0, m20 = 0, m02 = 0, m21 = 0, m12 = 0, m30 = 0, m03 = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0, v = y - cy;
            for (int x = 0, i = channel; x < width; x++, i += ch)
            {
                double u = x - cx, p = Quantum.Scale * row[i];
                s0 += p;
                s1 += p *= u;
                s2 += p *= u;
                s3 += p * u;
            }
            m11 += v * s1;
            m20 += s2;
            m02 += v * v * s0;
            m21 += v * s2;
            m12 += v * v * s1;
            m30 += s3;
            m03 += v * v * v * s0;
        }
        double second = Quantum.SafeReciprocal(Math.Pow(m00, 2.0)), third = Quantum.SafeReciprocal(Math.Pow(m00, 2.5));
        m11 *= second; m20 *= second; m02 *= second;
        m21 *= third; m12 *= third; m30 *= third; m03 *= third;
        double a = m30 + m12, b = m21 + m03, d = m20 - m02, e = m30 - 3.0 * m12, f = 3.0 * m21 - m03;
        return
        [
            m20 + m02,
            d * d + 4.0 * m11 * m11,
            e * e + f * f,
            a * a + b * b,
            e * a * (a * a - 3.0 * b * b) + f * b * (3.0 * a * a - b * b),
            d * (a * a - b * b) + 4.0 * m11 * a * b,
            f * a * (a * a - 3.0 * b * b) - e * b * (3.0 * a * a - b * b),
        ];
    }
}
