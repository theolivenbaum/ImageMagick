using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp;

/// <summary>
/// Reads an image at fractional coordinates: InterpolatePixelChannels() and InterpolatePixelInfo() from MagickCore/pixel.c.
/// Whole numbers are pixel centres. Pixels outside follow the image's virtual pixel method.
/// </summary>
public static partial class Interpolation
{
    /// <summary>
    /// Interpolates one pixel, weighting colours by alpha. The result has the image's channel layout and is not clamped.
    /// </summary>
    /// <param name="weightByAlpha">False to treat colours like any other channel, as for channels outside the channel mask.</param>
    public static void Sample(Image image, InterpolateMethod method, double x, double y, Span<double> pixel, bool weightByAlpha = true)
    {
        // InterpolatePixelInfo() only blends when the alpha channel is there to blend with.
        int blended = image.HasAlpha && image.Attributes.AlphaTrait == AlphaTrait.Blend ? image.ColorChannels : 0;
        Sample(image, method, x, y, pixel, weightByAlpha ? blended : 0, blended);
    }

    /// <param name="colors">How many channels to weight by alpha: all colours or none.</param>
    /// <param name="blended">The same for the Blend method, which weights whatever the channel mask says.</param>
    private static void Sample(Image image, InterpolateMethod method, double x, double y, Span<double> pixel, int colors, int blended)
    {
        if (method == InterpolateMethod.Undefined) method = image.Attributes.Interpolate;
        int left = Floor(x), top = Floor(y), channels = image.Channels;
        Span<float> storage = stackalloc float[16 * 5];
        pixel = pixel[..channels];
        switch (method)
        {
            case InterpolateMethod.Nearest: Fetch(image, Floor(x + 0.5), Floor(y + 0.5), pixel); break;
            case InterpolateMethod.Integer: Fetch(image, left, top, pixel); break;
            case InterpolateMethod.Average: Average(Block(image, left, top, 2, storage), pixel, 4, colors); break;
            case InterpolateMethod.Average9:
                Average(Block(image, Floor(x + 0.5) - 1, Floor(y + 0.5) - 1, 3, storage), pixel, 9, colors);
                break;
            case InterpolateMethod.Average16: Average(Block(image, left - 1, top - 1, 4, storage), pixel, 16, colors); break;
            case InterpolateMethod.Background: Background(image, pixel); break;
            case InterpolateMethod.Blend:
                Blend(Block(image, left, top, 2, storage), pixel, x - left, y - top, blended);
                break;
            case InterpolateMethod.Catrom or InterpolateMethod.Spline:
            {
                Span<double> cx = stackalloc double[4], cy = stackalloc double[4];
                if (method == InterpolateMethod.Catrom)
                {
                    CatromWeights(x - left, cx);
                    CatromWeights(y - top, cy);
                }
                else
                {
                    SplineWeights(x - left, cx);
                    SplineWeights(y - top, cy);
                }
                Bicubic(Block(image, left - 1, top - 1, 4, storage), pixel, cx, cy, colors);
                break;
            }
            case InterpolateMethod.Mesh: Mesh(image, left, top, storage, pixel, x - left, y - top, colors, premultiply: true); break;
            default: Bilinear(image, left, top, x - left, y - top, pixel, colors, storage); break;
        }
    }

    /// <summary>What <see cref="SampleChannels"/> wants to know about -channel: null if it excludes nothing, which is faster.</summary>
    internal static bool[]? UpdateFlags(Image image)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        return update.AsSpan().Contains(false) ? update : null;
    }

    /// <summary>
    /// InterpolatePixelChannels(): interpolates one pixel into an image of the same layout. Channels outside the channel mask
    /// are not weighted by alpha.
    /// </summary>
    internal static void SampleChannels(Image image, InterpolateMethod method, double x, double y, Span<float> destination,
        bool[]? update = null)
    {
        if (method == InterpolateMethod.Undefined) method = image.Attributes.Interpolate;
        if (update is null || !image.HasAlpha)
        {
            switch (method)
            {
                case InterpolateMethod.Undefined or InterpolateMethod.Bilinear or InterpolateMethod.Background:
                    Bilinear(image, x, y, destination);
                    return;
                case InterpolateMethod.Integer: VirtualPixels.CopyPixel(image, Floor(x), Floor(y), destination); return;
                case InterpolateMethod.Nearest: VirtualPixels.CopyPixel(image, Floor(x + 0.5), Floor(y + 0.5), destination); return;
            }
        }
        SampleChannelsSlow(image, method, x, y, destination, update);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SampleChannelsSlow(Image image, InterpolateMethod method, double x, double y, Span<float> destination,
        bool[]? update)
    {
        if (method == InterpolateMethod.Background) method = InterpolateMethod.Bilinear; // unknown to this function
        Span<double> pixel = stackalloc double[5];
        int colors = image.HasAlpha ? image.ColorChannels : 0;
        if (method == InterpolateMethod.Mesh && image.HasAlpha)
        {
            // InterpolatePixelChannels() divides by the interpolated alpha without having multiplied by alpha first.
            Span<float> storage = stackalloc float[4 * 5];
            int left = Floor(x), top = Floor(y);
            pixel = pixel[..image.Channels];
            Mesh(image, left, top, storage, pixel, x - left, y - top, colors, premultiply: false);
        }
        else Sample(image, method, x, y, pixel, colors, colors);
        for (int c = 0; c < destination.Length; c++) destination[c] = Quantum.FromDouble(pixel[c]);
        if (update is null || !image.HasAlpha) return;
        Sample(image, method, x, y, pixel, 0, colors);
        for (int c = 0; c < image.ColorChannels; c++) if (!update[c]) destination[c] = Quantum.FromDouble(pixel[c]);
    }

    /// <summary>The default method, straight to samples.</summary>
    private static void Bilinear(Image image, double x, double y, Span<float> target)
    {
        double fx = Math.Floor(x), fy = Math.Floor(y);
        int left = Floor(fx), top = Floor(fy), ch = image.Channels, cc = image.ColorChannels, w = image.Width;
        if ((uint)left >= (uint)(w - 1) || (uint)top >= (uint)(image.Height - 1))
        {
            BilinearOutside(image, left, top, x - fx, y - fy, target);
            return;
        }
        ReadOnlySpan<float> pixels = image.Pixels.Slice((top * w + left) * ch, (w + 2) * ch);
        Mix(pixels[..ch], pixels.Slice(ch, ch), pixels.Slice(w * ch, ch), pixels.Slice((w + 1) * ch, ch), x - fx, y - fy, target, cc);
    }

    /// <summary>Apart from the usual case, which should not pay for clearing the buffer.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BilinearOutside(Image image, int left, int top, double dx, double dy, Span<float> target)
    {
        int ch = image.Channels;
        Span<float> p = stackalloc float[4 * 5];
        for (int i = 0; i < 4; i++) VirtualPixels.CopyPixel(image, left + (i & 1), top + (i >> 1), p.Slice(i * ch, ch));
        Mix(p[..ch], p.Slice(ch, ch), p.Slice(2 * ch, ch), p.Slice(3 * ch, ch), dx, dy, target, image.ColorChannels);
    }

    private static void Mix(ReadOnlySpan<float> p0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2, ReadOnlySpan<float> p3,
        double dx, double dy, Span<float> target, int cc)
    {
        double ex = 1.0 - dx, ey = 1.0 - dy;
        double w0 = ey * ex, w1 = ey * dx, w2 = dy * ex, w3 = dy * dx;
        double plain = Quantum.SafeReciprocal(w0 + w1 + w2 + w3);
        if (cc < p0.Length)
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

    /// <summary>floor() to an int; out-of-range values saturate and NaN becomes 0, like CastDoubleToSsizeT().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Floor(double v) => (int)Math.Clamp(Math.Floor(v), -(1 << 29), 1 << 29);

    private static void Fetch(Image image, int x, int y, Span<double> pixel)
    {
        Span<float> p = stackalloc float[5];
        VirtualPixels.CopyPixel(image, x, y, p);
        for (int c = 0; c < pixel.Length; c++) pixel[c] = p[c];
    }

    private static void Background(Image image, Span<double> pixel)
    {
        Span<float> p = stackalloc float[5];
        image.SetPixel(p, image.Attributes.Background);
        for (int c = 0; c < pixel.Length; c++) pixel[c] = p[c];
    }

    /// <summary>A square of pixels, packed.</summary>
    private static ReadOnlySpan<float> Block(Image image, int x, int y, int size, Span<float> storage)
    {
        int row = size * image.Channels;
        if (x >= 0 && y >= 0 && x <= image.Width - size && y <= image.Height - size)
            for (int j = 0; j < size; j++)
                image.Row(y + j).Slice(x * image.Channels, row).CopyTo(storage[(j * row)..]);
        else
            for (int j = 0; j < size; j++) VirtualPixels.CopyRow(image, x, y + j, size, storage[(j * row)..]);
        return storage[..(size * row)];
    }

    private static void Average(ReadOnlySpan<float> p, Span<double> pixel, int count, int colors)
    {
        int n = pixel.Length;
        for (int c = 0; c < n; c++)
        {
            double sum = 0;
            for (int j = 0; j < count; j++)
            {
                double v = p[j * n + c];
                if (c < colors)
                {
                    double alpha = Quantum.Scale * p[j * n + colors];
                    v = Quantum.SafeReciprocal(alpha) * (alpha * v);
                }
                sum += v;
            }
            pixel[c] = sum / count;
        }
    }

    private static void Bilinear(Image image, int left, int top, double dx, double dy, Span<double> pixel, int colors, Span<float> storage)
    {
        int n = pixel.Length;
        ReadOnlySpan<float> p, q;
        if (left >= 0 && top >= 0 && left < image.Width - 1 && top < image.Height - 1)
        {
            p = image.Pixels[(top * image.Stride + left * n)..];
            q = p.Slice(image.Stride, 2 * n);
            p = p[..(2 * n)];
        }
        else
        {
            ReadOnlySpan<float> block = Block(image, left, top, 2, storage);
            p = block[..(2 * n)];
            q = block.Slice(2 * n, 2 * n);
        }
        double ex = 1.0 - dx, ey = 1.0 - dy;
        if (colors > 0)
        {
            double a0 = Quantum.Scale * p[colors], a1 = Quantum.Scale * p[n + colors];
            double a2 = Quantum.Scale * q[colors], a3 = Quantum.Scale * q[n + colors];
            double gamma = Quantum.SafeReciprocal(ey * (ex * a0 + dx * a1) + dy * (ex * a2 + dx * a3));
            for (int c = 0; c < colors; c++)
                pixel[c] = gamma * (ey * (ex * (p[c] * a0) + dx * (p[n + c] * a1)) + dy * (ex * (q[c] * a2) + dx * (q[n + c] * a3)));
        }
        for (int c = colors; c < n; c++)
            pixel[c] = ey * (ex * p[c] + dx * p[n + c]) + dy * (ex * q[c] + dx * q[n + c]);
    }

    /// <summary>Nearest pixel, or the mean of two or four where the point is about halfway.</summary>
    private static void Blend(ReadOnlySpan<float> p, Span<double> pixel, double dx, double dy, int colors)
    {
        int n = pixel.Length;
        Span<double> alpha = stackalloc double[4], v = stackalloc double[4];
        for (int c = 0; c < n; c++)
        {
            for (int j = 0; j < 4; j++)
            {
                alpha[j] = colors > 0 ? Quantum.Scale * p[j * n + colors] : 1.0;
                v[j] = c < colors ? p[j * n + c] * alpha[j] : p[j * n + c];
            }
            double count = 1.0;
            for (int j = 0; j < 2; j++)
            {
                if (dy >= 0.75) (alpha[j], v[j]) = (alpha[j + 2], v[j + 2]);
                else if (dy > 0.25)
                {
                    count = 2.0;
                    alpha[j] += alpha[j + 2];
                    v[j] += v[j + 2];
                }
            }
            if (dx >= 0.75) (alpha[0], v[0]) = (alpha[1], v[1]);
            else if (dx > 0.25)
            {
                count *= 2.0;
                alpha[0] += alpha[1];
                v[0] += v[1];
            }
            pixel[c] = Quantum.SafeReciprocal(c < colors ? alpha[0] : count) * v[0];
        }
    }

    private static void Bicubic(ReadOnlySpan<float> p, Span<double> pixel, ReadOnlySpan<double> cx, ReadOnlySpan<double> cy, int colors)
    {
        int n = pixel.Length;
        double gamma = 0;
        pixel.Clear();
        for (int j = 0, o = 0; j < 4; j++)
            for (int i = 0; i < 4; i++, o += n)
            {
                double w = cy[j] * cx[i], a = w;
                ReadOnlySpan<float> s = p.Slice(o, pixel.Length);
                if (colors > 0)
                {
                    a = w * (Quantum.Scale * s[colors]);
                    gamma += a;
                }
                for (int c = 0; c < s.Length; c++) pixel[c] += (c < colors ? a : w) * s[c];
            }
        if (colors == 0) return;
        gamma = Quantum.SafeReciprocal(gamma);
        for (int c = 0; c < colors; c++) pixel[c] *= gamma;
    }

    /// <summary>Splits the square along the diagonal with the smaller contrast and interpolates within the triangle.</summary>
    private static void Mesh(Image image, int left, int top, Span<float> storage, Span<double> pixel, double dx, double dy, int colors, bool premultiply)
    {
        // The block of the guide first, since both share the storage.
        Image guide = image.Guide ?? image;
        ReadOnlySpan<float> p = Block(guide, left, top, 2, storage);
        int n = guide.Channels, corner, i, j;
        double main = Math.Abs(Luma(guide, p) - Luma(guide, p[(3 * n)..]));
        double anti = Math.Abs(Luma(guide, p[n..]) - Luma(guide, p[(2 * n)..]));
        if (guide != image) p = Block(image, left, top, 2, storage);
        n = pixel.Length;
        if (main < anti)
        {
            if (dx <= dy) { (corner, i, j) = (2, 3, 0); dy = 1.0 - dy; }
            else { (corner, i, j) = (1, 0, 3); dx = 1.0 - dx; }
        }
        else if (dx <= 1.0 - dy) (corner, i, j) = (0, 1, 2);
        else { (corner, i, j) = (3, 2, 1); (dx, dy) = (1.0 - dx, 1.0 - dy); }
        ReadOnlySpan<float> s = p.Slice(corner * n, n), t = p.Slice(i * n, n), u = p.Slice(j * n, n);
        double rest = 1.0 - dx - dy, a = 1.0, b = 1.0, d = 1.0;
        if (colors > 0)
        {
            (a, b, d) = (Quantum.Scale * s[colors], Quantum.Scale * t[colors], Quantum.Scale * u[colors]);
            double gamma = Quantum.SafeReciprocal(dx * b + dy * d + rest * a);
            if (!premultiply) a = b = d = 1.0;
            for (int c = 0; c < colors; c++) pixel[c] = gamma * (dx * (b * t[c]) + dy * (d * u[c]) + rest * (a * s[c]));
        }
        for (int c = colors; c < n; c++) pixel[c] = dx * t[c] + dy * u[c] + rest * s[c];
    }

    /// <summary>
    /// GetPixelLuma(): Rec. 709 weights, on whatever the first three channels are. Fused like the compiled original, because
    /// equal contrasts are common in 8-bit images and the rounding then decides the diagonal.
    /// </summary>
    private static double Luma(Image image, ReadOnlySpan<float> p)
        => image.IsGray || p[0] == p[1] && p[1] == p[2] ? p[0]
            : Math.FusedMultiplyAdd(0.072186, p[2], Math.FusedMultiplyAdd(0.212656, p[0], 0.715158 * p[1]));

    /// <summary>Weights of the four samples around a point <paramref name="x"/> past the second.</summary>
    internal static void CatromWeights(double x, Span<double> w)
    {
        double alpha = 1.0 - x, beta = -0.5 * x * alpha;
        w[0] = alpha * beta;
        w[3] = x * beta;
        double gamma = w[3] - w[0];
        w[1] = alpha - w[0] + gamma;
        w[2] = x - w[3] - gamma;
    }

    internal static void SplineWeights(double x, Span<double> w)
    {
        double alpha = 1.0 - x;
        w[3] = 1.0 / 6.0 * x * x * x;
        w[0] = 1.0 / 6.0 * alpha * alpha * alpha;
        double beta = w[3] - w[0];
        w[1] = alpha - w[0] + beta;
        w[2] = x - w[3] - beta;
    }
}
