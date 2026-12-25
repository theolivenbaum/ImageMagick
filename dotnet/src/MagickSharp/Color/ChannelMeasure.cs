using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>Whole-image measurements over a set of channels (bit c = channel c).</summary>
internal static class ChannelMeasure
{
    /// <summary>GetImageRange(): smallest and largest sample; (+inf, -inf) when no channel is selected.</summary>
    public static (float Min, float Max) Range(Image image, int channelBits)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            Span<F> masks = stackalloc F[5];
            masks = masks[..image.Channels];
            PointMap.BuildMasks(channelBits, masks);
            F low = Vector512.Create(float.PositiveInfinity), high = -low;
            Span<float> tail = stackalloc float[F.Count];
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                int phase = 0;
                while (!row.IsEmpty)
                {
                    F mask = masks[phase], v;
                    if (row.Length >= F.Count)
                    {
                        v = Vector512.Create(row);
                        row = row[F.Count..];
                    }
                    else
                    {
                        tail.Fill(float.NaN);
                        row.CopyTo(tail);
                        v = Vector512.Create<float>(tail);
                        row = default;
                    }
                    low = Vector512.ConditionalSelect(mask & Vector512.LessThan(v, low), v, low);
                    high = Vector512.ConditionalSelect(mask & Vector512.GreaterThan(v, high), v, high);
                    if (++phase == masks.Length) phase = 0;
                }
            }
            float a = float.PositiveInfinity, b = float.NegativeInfinity;
            for (int i = 0; i < F.Count; i++) (a, b) = (Math.Min(a, low[i]), Math.Max(b, high[i]));
            lock (gate) (min, max) = (Math.Min(min, a), Math.Max(max, b));
        });
        return (min, max);
    }

    /// <summary>Mean of all samples in the selected channels.</summary>
    public static double Mean(Image image, int channelBits)
    {
        double total = 0.0;
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            Span<F> masks = stackalloc F[5];
            masks = masks[..image.Channels];
            PointMap.BuildMasks(channelBits, masks);
            Span<float> tail = stackalloc float[F.Count];
            double sum = 0.0;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                V s0 = V.Zero, s1 = V.Zero;
                int phase = 0;
                while (row.Length >= F.Count)
                {
                    (V a, V b) = Vector512.Widen(Vector512.Create(row) & masks[phase]);
                    s0 += a;
                    s1 += b;
                    row = row[F.Count..];
                    if (++phase == masks.Length) phase = 0;
                }
                tail.Clear();
                row.CopyTo(tail);
                (V c, V d) = Vector512.Widen(Vector512.Create<float>(tail) & masks[phase]);
                sum += Vector512.Sum(s0 + c) + Vector512.Sum(s1 + d);
            }
            lock (gate) total += sum;
        });
        int channels = int.PopCount(channelBits & (1 << image.Channels) - 1);
        return total / ((double)image.Width * image.Height * channels);
    }

    /// <summary>IdentifyImageGray(): whether an RGB-like image has r = g = b everywhere.</summary>
    public static bool LooksGray(Image image)
    {
        if (image.IsGray) return true;
        if (image.ColorChannels != 3) return false;
        int n = image.Channels;
        ReadOnlySpan<float> p = image.Pixels;
        for (int i = 0; i + 2 < p.Length; i += n)
            if (p[i] != p[i + 1] || p[i + 1] != p[i + 2]) return false;
        return true;
    }
}
