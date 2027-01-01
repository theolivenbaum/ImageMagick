using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>CannyEdgeImage (feature.c). The result is a gray image of 0 and QuantumRange.</summary>
internal static class Canny
{
    public static void Apply(Image image, double radius, double sigma, double lowerPercent, double upperPercent)
    {
        ImageTypes.SetDirect(image);
        Effect.Blur(image, radius, sigma, precise: true);
        bool alpha = image.HasAlpha;
        // Alpha only matters where a mask blends the gray pixels with the coloured ones.
        if (!image.IsMasked) image.RemoveAlphaChannel();
        ColorspaceTransform.Convert(image, Colorspace.Gray);
        if (alpha) image.Attributes.Type = ImageType.Undefined;
        image.RemoveAlphaChannel();
        int width = image.Width, height = image.Height, stride = width + 2, length = checked(stride * (height + 2));
        // Gradient magnitudes with a one-pixel border that repeats the edge.
        double[] magnitude = ArrayPool<double>.Shared.Rent(length), intensity = ArrayPool<double>.Shared.Rent(length);
        byte[] orientation = ArrayPool<byte>.Shared.Rent(length);
        // The original fetches both rows each time, and random pixels then differ.
        bool random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        if (image.ChannelsWithMasks > image.Channels) MaskedGradient(image, stride, magnitude, orientation);
        else RowParallel.ForRange(height, width * 8, (from, to) =>
        {
            float[] below = ArrayPool<float>.Shared.Rent(width + 1), here = ArrayPool<float>.Shared.Rent(width + 1);
            for (int y = from; y < to; y++)
            {
                if (y == from || random) VirtualPixels.CopyRow(image, 0, y, width + 1, here);
                else (here, below) = (below, here);
                VirtualPixels.CopyRow(image, 0, y + 1, width + 1, below);
                Gradient(here.AsSpan(0, width + 1), below.AsSpan(0, width + 1), magnitude.AsSpan((y + 1) * stride + 1, width),
                    orientation.AsSpan((y + 1) * stride + 1, width));
            }
            ArrayPool<float>.Shared.Return(below);
            ArrayPool<float>.Shared.Return(here);
        });
        for (int y = 1; y <= height; y++)
        {
            Span<double> row = magnitude.AsSpan(y * stride, stride);
            (row[0], row[^1]) = (row[1], row[^2]);
        }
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
        result.Synchronize();
        Trace(result, intensity, stride, lowerPercent * (max - min) + min, upperPercent * (max - min) + min);
        ArrayPool<double>.Shared.Return(magnitude);
        ArrayPool<double>.Shared.Return(intensity);
        ArrayPool<byte>.Shared.Return(orientation);
        image.ReplacePixels(result);
    }

    /// <summary>
    /// The original steps from sample to sample here, not from pixel to pixel. For a gray image that is the same, but with
    /// mask or meta channels it takes these and pixels of other columns for neighbours.
    /// </summary>
    private static void MaskedGradient(Image image, int stride, double[] magnitude, byte[] orientation)
    {
        int width = image.Width, line = width + 1, ch = image.ChannelsWithMasks;
        Image[] planes = [image, .. image.Masks?.Images() ?? [], .. Enumerable.Range(0, image.MetaChannels).Select(m => image.MetaPlane(m))];
        float[] row = new float[line];
        double[] samples = new double[2 * line * ch];
        for (int y = 0; y < image.Height; y++)
        {
            for (int i = 0; i < 2 * ch; i++)
            {
                VirtualPixels.CopyRow(planes[i % ch], 0, y + i / ch, line, row);
                for (int x = 0; x < line; x++) samples[(i / ch * line + x) * ch + i % ch] = FilterIntensity.Luma(row[x], row[x], row[x]);
            }
            for (int x = 0; x < width; x++)
            {
                int at = x * ch, target = (y + 1) * stride + 1 + x;
                orientation[target] = Gradient(samples[at], samples[at + 1], samples[at + line], samples[at + line + 1], out magnitude[target]);
            }
        }
        foreach (Image plane in planes[1..]) plane.Dispose();
    }

    private static void Gradient(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<double> magnitude, Span<byte> orientation)
    {
        for (int x = 0; x < magnitude.Length; x++)
        {
            orientation[x] = Gradient(a[x], a[x + 1], b[x], b[x + 1], out magnitude[x]);
        }
    }

    /// <summary>Of the pixel, those to its right, below and diagonal.</summary>
    private static byte Gradient(double p, double q, double r, double s, out double magnitude)
    {
        double dx = 0.5 * (q - p + s - r), dy = 0.5 * (p + q - r - s);
        magnitude = Math.Sqrt(dx * dx + dy * dy);
        // 0: north-south, 1: northwest-southeast, 2: east-west, 3: northeast-southwest.
        byte direction = 0;
        if (Math.Abs(dx) > Quantum.Epsilon)
        {
            double slope = dy / dx, steep = Math.Abs(slope);
            direction = steep > 2.41421356237 ? (byte)0 : steep > 0.414213562373 ? (slope < 0.0 ? (byte)1 : (byte)3) : (byte)2;
        }
        return direction;
    }

    /// <summary>Hysteresis: follows edges above the lower threshold from every pixel above the upper one.</summary>
    private static void Trace(Image result, double[] intensity, int stride, double lower, double upper)
    {
        int width = result.Width, height = result.Height;
        Span<float> target = result.MutablePixels;
        Stack<int> pending = new(1024);
        // A mask that keeps a pixel black undoes the mark. The original then finds the pixel again and again and never
        // ends, so marks are kept apart here.
        PixelMasks? masks = result.IsMasked ? result.Masks : null;
        bool[] marked = masks is null ? [] : new bool[target.Length];
        bool Open(ReadOnlySpan<float> pixels, int at) => pixels[at] == 0f && (masks is null || !marked[at]);
        void Mark(Span<float> pixels, int at)
        {
            float old = pixels[at];
            pixels[at] = Quantum.Range;
            if (masks is null) return;
            marked[at] = true;
            masks.Apply(new(in old), pixels.Slice(at, 1), at % width, at / width, 1, -1, [true]);
        }
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!Open(target, y * width + x) || !(intensity[(y + 1) * stride + x + 1] >= upper)) continue;
                Mark(target, y * width + x);
                pending.Push(y * width + x);
                while (pending.TryPop(out int at))
                {
                    int ax = at % width, ay = at / width;
                    for (int v = Math.Max(ay - 1, 0); v <= Math.Min(ay + 1, height - 1); v++)
                    {
                        for (int u = Math.Max(ax - 1, 0); u <= Math.Min(ax + 1, width - 1); u++)
                        {
                            if (!Open(target, v * width + u) || !(intensity[(v + 1) * stride + u + 1] >= lower)) continue;
                            Mark(target, v * width + u);
                            pending.Push(v * width + u);
                        }
                    }
                }
            }
        }
        result.Settle();
    }
}
