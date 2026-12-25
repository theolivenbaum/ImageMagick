namespace MagickSharp.Operators;

/// <summary>
/// InterpolatePixelChannels() (pixel.c) for the filters that move pixels. Covers the simple methods; the full set belongs to
/// the geometry port, which should replace this class.
/// </summary>
internal static class FilterSampler
{
    /// <summary>Samples the image at a point, honouring its -interpolate and -virtual-pixel settings.</summary>
    public static void Sample(Image image, double x, double y, Span<float> target)
    {
        double fx = Math.Floor(x), fy = Math.Floor(y);
        int left = ToOffset(fx), top = ToOffset(fy);
        switch (image.Attributes.Interpolate)
        {
            case InterpolateMethod.Undefined or InterpolateMethod.Bilinear:
                break;
            case InterpolateMethod.Integer:
                VirtualPixels.CopyPixel(image, left, top, target);
                return;
            case InterpolateMethod.Nearest:
                VirtualPixels.CopyPixel(image, ToOffset(Math.Floor(x + 0.5)), ToOffset(Math.Floor(y + 0.5)), target);
                return;
            default:
                throw new NotSupportedException($"-interpolate {image.Attributes.Interpolate} in this operator");
        }
        int ch = image.Channels, cc = image.ColorChannels, w = image.Width;
        scoped ReadOnlySpan<float> p0, p1, p2, p3;
        Span<float> outside = stackalloc float[4 * 5];
        if ((uint)left < (uint)(w - 1) && (uint)top < (uint)(image.Height - 1))
        {
            ReadOnlySpan<float> pixels = image.Pixels.Slice((top * w + left) * ch, (w + 2) * ch);
            p0 = pixels[..ch];
            p1 = pixels.Slice(ch, ch);
            p2 = pixels.Slice(w * ch, ch);
            p3 = pixels.Slice((w + 1) * ch, ch);
        }
        else
        {
            for (int i = 0; i < 4; i++)
                VirtualPixels.CopyPixel(image, left + (i & 1), top + (i >> 1), outside.Slice(i * ch, ch));
            p0 = outside[..ch];
            p1 = outside.Slice(ch, ch);
            p2 = outside.Slice(2 * ch, ch);
            p3 = outside.Slice(3 * ch, ch);
        }
        double dx = x - fx, dy = y - fy, ex = 1.0 - dx, ey = 1.0 - dy;
        double w0 = ey * ex, w1 = ey * dx, w2 = dy * ex, w3 = dy * dx;
        double plain = Quantum.SafeReciprocal(w0 + w1 + w2 + w3);
        if (cc < ch)
        {
            target[cc] = Quantum.FromDouble(plain * (w0 * p0[cc] + w1 * p1[cc] + w2 * p2[cc] + w3 * p3[cc]));
            w0 *= Quantum.Scale * p0[cc];
            w1 *= Quantum.Scale * p1[cc];
            w2 *= Quantum.Scale * p2[cc];
            w3 *= Quantum.Scale * p3[cc];
            plain = Quantum.SafeReciprocal(w0 + w1 + w2 + w3);
        }
        for (int c = 0; c < cc; c++) target[c] = Quantum.FromDouble(plain * (w0 * p0[c] + w1 * p1[c] + w2 * p2[c] + w3 * p3[c]));
    }

    /// <summary>A coordinate as an integer, saturating well inside the int range so that neighbours cannot overflow.</summary>
    private static int ToOffset(double v) => double.IsNaN(v) ? 0 : (int)Math.Clamp(v, -1e9, 1e9);
}
