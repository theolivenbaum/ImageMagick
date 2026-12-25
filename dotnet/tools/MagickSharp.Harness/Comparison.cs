namespace MagickSharp.Harness;

public readonly record struct Difference(double Max, double Rmse, string? Mismatch = null, string? Where = null)
{
    public override string ToString() => Mismatch ?? $"max={Max:0.###} rmse={Rmse:0.####} at {Where}";
}

public static class Comparison
{
    /// <summary>Sample-wise difference; layout mismatches are reported, except that opaque alpha equals no alpha.</summary>
    public static Difference Compare(IReadOnlyList<Image> actual, IReadOnlyList<Image> expected)
    {
        if (actual.Count != expected.Count) return Bad($"{actual.Count} frames, expected {expected.Count}");
        double max = 0, sum = 0;
        long count = 0;
        string where = "-";
        for (int k = 0; k < actual.Count; k++)
        {
            Image a = actual[k], e = expected[k];
            if (a.Width != e.Width || a.Height != e.Height)
                return Bad($"frame {k}: size {a.Width}x{a.Height}, expected {e.Width}x{e.Height}");
            if (a.ColorChannels != e.ColorChannels || a.Colorspace != e.Colorspace)
                return Bad($"frame {k}: colorspace {a.Colorspace}, expected {e.Colorspace}");
            if (a.HasAlpha != e.HasAlpha) return Bad($"frame {k}: alpha {a.HasAlpha}, expected {e.HasAlpha}");
            if (a.MetaChannels != e.MetaChannels) return Bad($"frame {k}: {a.MetaChannels} meta channels, expected {e.MetaChannels}");
            if (Offset(a) != Offset(e)) return Bad($"frame {k}: page {a.Attributes.Page}, expected {e.Attributes.Page}");
            ReadOnlySpan<float> x = a.Pixels, y = e.Pixels;
            for (int i = 0; i < x.Length; i++)
            {
                double d = Math.Abs((double)x[i] - y[i]);
                if (x[i].Equals(y[i])) d = 0;
                if (!(d <= max))
                {
                    max = double.IsNaN(d) ? double.PositiveInfinity : d;
                    where = $"frame {k} x={i / a.Channels % a.Width} y={i / a.Stride} channel {i % a.Channels}: {x[i]}, expected {y[i]}";
                }
                sum += d * d;
            }
            count += x.Length;
            for (int m = 0; m < a.MetaChannels; m++)
            {
                x = a.MetaPixels(m);
                y = e.MetaPixels(m);
                for (int i = 0; i < x.Length; i++)
                {
                    double d = x[i].Equals(y[i]) ? 0 : Math.Abs((double)x[i] - y[i]);
                    if (!(d <= max))
                    {
                        max = double.IsNaN(d) ? double.PositiveInfinity : d;
                        where = $"frame {k} x={i % a.Width} y={i / a.Width} channel meta{m}: {x[i]}, expected {y[i]}";
                    }
                    sum += d * d;
                }
                count += x.Length;
            }
        }
        return new(max, Math.Sqrt(sum / Math.Max(count, 1)), null, where);

        static Difference Bad(string m) => new(double.PositiveInfinity, double.PositiveInfinity, m);
        static (int, int, int, int) Offset(Image i)
        {
            Rect p = i.Attributes.Page;
            return (p.X, p.Y, p.Width, p.Height);
        }
    }
}
