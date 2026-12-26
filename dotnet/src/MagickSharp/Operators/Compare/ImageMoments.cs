using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>GetImageMoments() and GetImagePerceptualHash() (MagickCore/statistic.c).</summary>
internal static class ImageMoments
{
    /// <summary>Hash values per channel and colorspace: the logarithms of the image's invariant moments.</summary>
    public const int HashCount = 7;

    /// <summary>Hashes indexed by channel number (red, green, blue, black, alpha), colorspace, invariant.</summary>
    public static double[,,] PerceptualHash(Image image) => PerceptualHash(image, out _);

    public static double[,,] PerceptualHash(Image image, out List<Colorspace> spaces)
    {
        string[] names = (image.Attributes.Artifacts.GetValueOrDefault("phash:colorspaces") ?? "xyY,HSB")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        spaces = [];
        foreach (string name in names.Take(6))
        {
            if (!OptionParser.TryEnum(name, out Colorspace space)) break;
            spaces.Add(space);
        }
        int channels = ChannelCount(image);
        double[,,] hash = new double[channels, spaces.Count, HashCount];
        // The hue of nearly gray pixels depends on the last bit of each sample, so the blur has to sum as the original does.
        using Image blurred = image.Clone();
        Effect.Blur(blurred, 0.0, 1.0, precise: true);
        for (int j = 0; j < spaces.Count; j++)
        {
            using Image converted = blurred.Clone();
            ColorspaceTransform.Convert(converted, spaces[j]);
            double[][] invariants = Invariants(converted);
            for (int c = 0; c < channels; c++)
                for (int k = 0; k < HashCount; k++)
                    hash[c, j, k] = -Math.Log10(Math.Max(Math.Abs(invariants[c][k]), double.Epsilon));
        }
        return hash;
    }

    /// <summary>Hu's invariants by channel number.</summary>
    private static double[][] Invariants(Image image)
    {
        ChannelMoments?[] moments = Measure(image, out _);
        return Array.ConvertAll(moments, static m => m is null ? new double[HashCount] : m.Invariants);
    }

    /// <summary>Entries of the tables by channel number: red, green, blue, black, alpha and, from the 11th, the meta channels.</summary>
    private static int ChannelCount(Image image) => image.MetaChannels == 0 ? 5 : MetaPlanes.FirstChannel + image.MetaChannels;

    /// <summary>Moments by channel number (red, green, blue, black, alpha, from 10 meta), null for channels that are not selected.</summary>
    public static ChannelMoments?[] Measure(Image image, out ChannelMoments composite)
    {
        ChannelMoments?[] result = new ChannelMoments?[ChannelCount(image)];
        Sums[] sums = new Sums[image.Channels];
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        RowParallel.Run(image.Channels, RowParallel.MaxThreads, c => { if (update[c]) sums[c] = new(image, c); });
        double used = update.Count(static u => u);
        Sums all = default;
        for (int c = 0; c < image.Channels; c++)
        {
            if (!update[c]) continue;
            result[c == image.AlphaIndex ? 4 : c] = new(sums[c]);
            all.Add(sums[c]);
        }
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            using Image plane = MetaPlanes.Plane(image, m, withAlpha: false);
            Sums meta = new(plane, 0);
            result[MetaPlanes.FirstChannel + m] = new(meta);
            all.Add(meta);
            used++;
        }
        all.Divide(used);
        composite = new(all);
        return result;
    }

    /// <summary>Raw sums of a channel, the higher ones about its centroid.</summary>
    internal struct Sums
    {
        public double M00, M10, M01, X, Y, M11, M20, M02, M21, M12, M30, M03;

        public void Add(in Sums s)
        {
            M00 += s.M00; M10 += s.M10; M01 += s.M01;
            M11 += s.M11; M20 += s.M20; M02 += s.M02;
            M21 += s.M21; M12 += s.M12; M30 += s.M30; M03 += s.M03;
        }

        public void Divide(double n)
        {
            // The centroid comes from the undivided sums, which only matters when they are close to 0.
            (X, Y) = (M10 * Quantum.SafeReciprocal(M00), M01 * Quantum.SafeReciprocal(M00));
            M00 /= n; M10 /= n; M01 /= n;
            M11 /= n; M20 /= n; M02 /= n;
            M21 /= n; M12 /= n; M30 /= n; M03 /= n;
        }

        public Sums(Image image, int channel)
        {
            int width = image.Width, height = image.Height, ch = image.Channels;
            // Hu's higher invariants of a constant channel are nothing but the rounding errors of these sums. PHASH takes their
            // logarithm, so the sums run pixel by pixel and multiply in the order of the original,
            // whose compiler fuses the last multiplication with the addition where the processor can.
            Vector256<double> first = Vector256<double>.Zero;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                for (int x = 0, i = channel; x < width; x++, i += ch)
                    first = Vector256.FusedMultiplyAdd(Vector256.Create(1.0, x, y, 0.0), Vector256.Create(Quantum.Scale * row[i]), first);
            }
            (M00, M10, M01) = (first[0], first[1], first[2]);
            (X, Y) = (M10 * Quantum.SafeReciprocal(M00), M01 * Quantum.SafeReciprocal(M00));
            // In the lanes: 11, 20, 02, 21, 12, 30, 03.
            V sums = V.Zero, scale = Vector512.Create(Quantum.Scale);
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                double v = y - Y;
                for (int x = 0, i = channel; x < width; x++, i += ch)
                {
                    double u = x - X;
                    V weights = Vector512.Create(u, u, v, u, u, u, v, 0.0) * Vector512.Create(v, u, v, u, v, u, v, 0.0)
                        * Vector512.Create(1.0, 1.0, 1.0, v, v, u, v, 0.0) * scale;
                    sums = Vector512.FusedMultiplyAdd(weights, Vector512.Create((double)row[i]), sums);
                }
            }
            (M11, M20, M02, M21, M12, M30, M03) = (sums[0], sums[1], sums[2], sums[3], sums[4], sums[5], sums[6]);
        }
    }
}

/// <summary>Position, shape and Hu's invariants of a channel (ChannelMoments).</summary>
internal sealed class ChannelMoments
{
    public double CentroidX { get; }
    public double CentroidY { get; }
    public double MajorAxis { get; }
    public double MinorAxis { get; }
    /// <summary>In degrees.</summary>
    public double Angle { get; }
    public double Eccentricity { get; }
    public double Intensity { get; }
    /// <summary>Hu's seven invariants and the eighth by Flusser.</summary>
    public double[] Invariants { get; }

    public ChannelMoments(in ImageMoments.Sums s)
    {
        double m00 = s.M00, m11 = s.M11, m20 = s.M20, m02 = s.M02, m21 = s.M21, m12 = s.M12, m30 = s.M30, m03 = s.M03, difference = m20 - m02;
        double root = Math.Sqrt(4.0 * m11 * m11 + difference * difference), scale = 2.0 * Quantum.SafeReciprocal(m00);
        (CentroidX, CentroidY) = (s.X, s.Y);
        MajorAxis = Math.Sqrt(scale * (m20 + m02 + root));
        MinorAxis = Math.Sqrt(scale * (m20 + m02 - root));
        Angle = 180.0 * (1.0 / 2.0 * Math.Atan(2.0 * m11 * Quantum.SafeReciprocal(difference))) / Math.PI;
        if (difference < 0.0) Angle += 90.0;
        else if (m11 < 0.0) Angle += 180.0;
        Eccentricity = Math.Sqrt(1.0 - MinorAxis * MinorAxis * Quantum.SafeReciprocal(MajorAxis * MajorAxis));
        Intensity = m00 * Quantum.SafeReciprocal(Math.PI * MajorAxis * MinorAxis + Quantum.Epsilon);
        double second = Quantum.SafeReciprocal(Math.Pow(m00, 2.0)), third = Quantum.SafeReciprocal(Math.Pow(m00, 2.5));
        m11 *= second; m20 *= second; m02 *= second;
        m21 *= third; m12 *= third; m30 *= third; m03 *= third;
        double a = m30 + m12, b = m21 + m03, d = m20 - m02, e = m30 - 3.0 * m12, f = 3.0 * m21 - m03;
        Invariants =
        [
            m20 + m02,
            d * d + 4.0 * m11 * m11,
            e * e + f * f,
            a * a + b * b,
            e * a * (a * a - 3.0 * b * b) + f * b * (3.0 * a * a - b * b),
            d * (a * a - b * b) + 4.0 * m11 * a * b,
            f * a * (a * a - 3.0 * b * b) - e * b * (3.0 * a * a - b * b),
            m11 * (a * a - b * b) - d * a * b,
        ];
    }
}
