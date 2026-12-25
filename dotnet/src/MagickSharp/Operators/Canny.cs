using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>CannyEdgeImage (feature.c). The result is a gray image of 0 and QuantumRange.</summary>
internal static class Canny
{
    public static void Apply(Image image, double radius, double sigma, double lowerPercent, double upperPercent)
    {
        Effect.Blur(image, radius, sigma);
        image.RemoveAlphaChannel();
        ColorspaceTransform.Convert(image, Colorspace.Gray);
        int width = image.Width, height = image.Height, stride = width + 2, length = checked(stride * (height + 2));
        // Gradient magnitudes with a one-pixel border that repeats the edge.
        double[] magnitude = ArrayPool<double>.Shared.Rent(length), intensity = ArrayPool<double>.Shared.Rent(length);
        byte[] orientation = ArrayPool<byte>.Shared.Rent(length);
        RowParallel.ForRange(height, width * 8, (from, to) =>
        {
            float[] below = ArrayPool<float>.Shared.Rent(width + 1), here = ArrayPool<float>.Shared.Rent(width + 1);
            for (int y = from; y < to; y++)
            {
                if (y == from) VirtualPixels.CopyRow(image, 0, y, width + 1, here);
                else (here, below) = (below, here);
                VirtualPixels.CopyRow(image, 0, y + 1, width + 1, below);
                Gradient(here.AsSpan(0, width + 1), below.AsSpan(0, width + 1), magnitude.AsSpan((y + 1) * stride + 1, width),
                    orientation.AsSpan((y + 1) * stride + 1, width));
                Span<double> row = magnitude.AsSpan((y + 1) * stride, stride);
                (row[0], row[^1]) = (row[1], row[^2]);
            }
            ArrayPool<float>.Shared.Return(below);
            ArrayPool<float>.Shared.Return(here);
        });
        magnitude.AsSpan(stride, stride).CopyTo(magnitude);
        magnitude.AsSpan(height * stride, stride).CopyTo(magnitude.AsSpan((height + 1) * stride));

        double min = 0, max = 0;
        Lock gate = new();
        RowParallel.ForRange(height, width * 4, (from, to) =>
        {
            double lo = 0, hi = 0;
            for (int y = from; y < to; y++)
            {
                int start = (y + 1) * stride + 1;
                for (int i = start; i < start + width; i++)
                {
                    int offset = orientation[i] switch { 0 => stride, 1 => stride + 1, 2 => 1, _ => stride - 1 };
                    double m = magnitude[i];
                    if (m < magnitude[i - offset] || m < magnitude[i + offset]) m = 0;
                    intensity[i] = m;
                    if (m < lo) lo = m;
                    if (m > hi) hi = m;
                }
            }
            lock (gate) (min, max) = (Math.Min(min, lo), Math.Max(max, hi));
        });

        Image result = image.CloneEmpty(width, height, clear: true);
        Trace(result, intensity, stride, lowerPercent * (max - min) + min, upperPercent * (max - min) + min);
        ArrayPool<double>.Shared.Return(magnitude);
        ArrayPool<double>.Shared.Return(intensity);
        ArrayPool<byte>.Shared.Return(orientation);
        image.ReplacePixels(result);
    }

    private static void Gradient(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<double> magnitude, Span<byte> orientation)
    {
        for (int x = 0; x < magnitude.Length; x++)
        {
            double p = a[x], q = a[x + 1], r = b[x], s = b[x + 1];
            double dx = 0.5 * (q - p + s - r), dy = 0.5 * (p + q - r - s);
            magnitude[x] = Math.Sqrt(dx * dx + dy * dy);
            // 0: north-south, 1: northwest-southeast, 2: east-west, 3: northeast-southwest.
            byte direction = 0;
            if (Math.Abs(dx) > Quantum.Epsilon)
            {
                double slope = dy / dx, steep = Math.Abs(slope);
                direction = steep > 2.41421356237 ? (byte)0 : steep > 0.414213562373 ? (slope < 0.0 ? (byte)1 : (byte)3) : (byte)2;
            }
            orientation[x] = direction;
        }
    }

    /// <summary>Hysteresis: follows edges above the lower threshold from every pixel above the upper one.</summary>
    private static void Trace(Image result, double[] intensity, int stride, double lower, double upper)
    {
        int width = result.Width, height = result.Height;
        Span<float> target = result.MutablePixels;
        Stack<int> pending = new(1024);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (target[y * width + x] != 0f || !(intensity[(y + 1) * stride + x + 1] >= upper)) continue;
                target[y * width + x] = Quantum.Range;
                pending.Push(y * width + x);
                while (pending.TryPop(out int at))
                {
                    int ax = at % width, ay = at / width;
                    for (int v = Math.Max(ay - 1, 0); v <= Math.Min(ay + 1, height - 1); v++)
                    {
                        for (int u = Math.Max(ax - 1, 0); u <= Math.Min(ax + 1, width - 1); u++)
                        {
                            ref float t = ref target[v * width + u];
                            if (t != 0f || !(intensity[(v + 1) * stride + u + 1] >= lower)) continue;
                            t = Quantum.Range;
                            pending.Push(v * width + u);
                        }
                    }
                }
            }
        }
    }
}
