using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>
/// MorphologyPrimitiveDirect(): the Distance and Voronoi methods, which reuse their own results in one pass down and one
/// pass up the image. Rows depend on each other, so this is single threaded; the part of the kernel in other rows is
/// still handled a vector at a time.
/// </summary>
internal static class DistancePasses
{
    public static Image Apply(Image source, Kernel kernel)
    {
        Image image = source.Clone();
        // From the start with pixels of its own, as their generator supplies the random virtual pixels.
        _ = image.MutablePixels;
        int kw = kernel.Width, kh = kernel.Height, ch = image.Channels, w = image.Width;
        int offsetX = kw - kernel.X - 1, offsetY = kh - kernel.Y - 1;
        ReadOnlySpan<double> values = kernel.Values;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        int padded = checked((w + kw - 1) * ch);
        float[] window = ArrayPool<float>.Shared.Rent(padded), best = ArrayPool<float>.Shared.Rent(w * ch);
        // Kernel values for the neighbours already visited in the same row, nearest last.
        float[] left = new float[offsetX], right = new float[kw - 1 - offsetX];
        for (int u = 0; u < left.Length; u++) left[u] = (float)values[kw * (kernel.Y + 1) - 1 - u];
        for (int u = 0; u < right.Length; u++) right[u] = (float)values[kw * kernel.Y + kernel.X - 1 - u];

        Span<float> minimum = best.AsSpan(0, w * ch);
        // Under a mask, the next row sees this one blended with what was there.
        float[]? before = image.Masks is { Applies: true } ? new float[image.Stride] : null;
        for (int y = 0; y < image.Height; y++)
        {
            minimum.Fill(Quantum.Range);
            // Window rows 0..offsetY, the last being the unmodified row itself.
            for (int v = 0; v <= offsetY; v++)
                Gather(image, y - offsetY + v, offsetX, window.AsSpan(0, padded), minimum, values, kernel.Values.Length - 1 - v * kw, kw);
            Span<float> q = image.MutableRow(y);
            if (before is not null) q.CopyTo(before);
            for (int x = 0; x < w; x++)
                for (int c = 0; c < ch; c++)
                {
                    if (!update[c]) continue;
                    int i = x * ch + c;
                    float pixel = minimum[i];
                    for (int u = Math.Max(0, offsetX - x); u < left.Length; u++)
                    {
                        float t = q[i - (offsetX - u) * ch] + left[u];
                        if (t < pixel) pixel = t;
                    }
                    q[i] = pixel;
                }
            if (before is not null) image.SynchronizeRow(y, before);
        }
        for (int y = image.Height - 1; y >= 0; y--)
        {
            minimum.Fill(Quantum.Range);
            // Window rows offsetY..kh-1, the first being the row itself.
            for (int v = offsetY; v < kh; v++)
                Gather(image, y + v - offsetY, offsetX, window.AsSpan(0, padded), minimum, values,
                    kw * (kernel.Y + 1) - 1 - (v - offsetY) * kw, kw);
            Span<float> q = image.MutableRow(y);
            if (before is not null) q.CopyTo(before);
            for (int x = w - 1; x >= 0; x--)
                for (int c = 0; c < ch; c++)
                {
                    if (!update[c]) continue;
                    int i = x * ch + c;
                    float pixel = minimum[i];
                    for (int u = 0; u < right.Length && x + u + 1 < w; u++)
                    {
                        float t = q[i + (u + 1) * ch] + right[u];
                        if (t < pixel) pixel = t;
                    }
                    q[i] = pixel;
                }
            if (before is not null) image.SynchronizeRow(y, before);
        }
        image.Settle();
        ArrayPool<float>.Shared.Return(window);
        ArrayPool<float>.Shared.Return(best);
        return image;
    }

    private static void Gather(Image image, int row, int offsetX, Span<float> window, Span<float> minimum,
        ReadOnlySpan<double> values, int last, int kernelWidth)
    {
        int ch = image.Channels;
        VirtualPixels.CopyRow(image, -offsetX, row, image.Width + kernelWidth - 1, window);
        for (int u = 0; u < kernelWidth; u++)
        {
            double k = values[last - u];
            if (!double.IsNaN(k)) Morphology.MinimumOfSum(minimum, window.Slice(u * ch, minimum.Length), (float)k);
        }
    }
}
