using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>
/// InterpolatePixelInfo() (MagickCore/pixel.c). Colours travel as one vector with lanes red, green, blue, black, alpha;
/// gray images repeat their value and images without alpha are opaque.
/// </summary>
internal static class PixelInterpolation
{
    /// <summary>Samples the image at a fractional position.</summary>
    public static V Sample(Image image, InterpolateMethod method, double x, double y)
    {
        if (method == InterpolateMethod.Undefined) method = image.Attributes.Interpolate;
        double fx = Math.Floor(x), fy = Math.Floor(y);
        int x0 = (int)fx, y0 = (int)fy;
        double dx = x - fx, dy = y - fy;
        switch (method)
        {
            case InterpolateMethod.Average: return Average(image, x0, y0, 2);
            case InterpolateMethod.Average9:
                return Average(image, (int)(Math.Floor(x + 0.5) - 1.0), (int)(Math.Floor(y + 0.5) - 1.0), 3);
            case InterpolateMethod.Average16: return Average(image, x0 - 1, y0 - 1, 4);
            case InterpolateMethod.Background:
                PixelColor c = image.Attributes.Background;
                return Vector512.Create(c.Red, c.Green, c.Blue, c.Black, c.Alpha, 0, 0, 0);
            case InterpolateMethod.Integer: return Load(image, x0, y0);
            case InterpolateMethod.Nearest: return Load(image, (int)Math.Floor(x + 0.5), (int)Math.Floor(y + 0.5));
            case InterpolateMethod.Catrom: return Bicubic(image, x0, y0, CatromWeights(dx), CatromWeights(dy));
            case InterpolateMethod.Spline: return Bicubic(image, x0, y0, SplineWeights(dx), SplineWeights(dy));
            case InterpolateMethod.Blend: return Blend(image, x0, y0, dx, dy);
            case InterpolateMethod.Mesh: return Mesh(image, x0, y0, dx, dy);
            default: return Bilinear(image, x0, y0, dx, dy);
        }
    }

    /// <summary>One pixel, inside the image or virtual.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Load(Image image, int x, int y)
    {
        if ((uint)x < (uint)image.Width && (uint)y < (uint)image.Height)
            return Unpack(image, image.Row(y).Slice(x * image.Channels, image.Channels));
        return LoadVirtual(image, x, y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static V LoadVirtual(Image image, int x, int y)
    {
        Span<float> pixel = stackalloc float[5];
        VirtualPixels.CopyPixel(image, x, y, pixel);
        return Unpack(image, pixel[..image.Channels]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Unpack(Image image, ReadOnlySpan<float> p)
    {
        double alpha = image.HasAlpha ? p[^1] : 65535.0;
        if (image.ColorChannels == 1) return Vector512.Create(p[0], p[0], p[0], 0, alpha, 0, 0, 0);
        return Vector512.Create(p[0], p[1], p[2], image.ColorChannels == 4 ? p[3] : 0, alpha, 0, 0, 0);
    }

    /// <summary>AlphaBlendPixelInfo(): colours multiplied by alpha, and the weight they carry.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V LoadWeighted(Image image, int x, int y, out double weight)
    {
        V p = Load(image, x, y);
        if (!image.HasAlpha || image.Attributes.AlphaTrait != AlphaTrait.Blend)
        {
            weight = 1.0;
            return p;
        }
        weight = Quantum.Scale * p.GetElement(4);
        return p * ColorScale(weight, 1.0);
    }

    /// <summary>Lane factors: one for the four colours, another for alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V ColorScale(double color, double alpha) => Vector512.Create(color, color, color, color, alpha, 0, 0, 0);

    private static V Bilinear(Image image, int x0, int y0, double dx, double dy)
    {
        V p0 = LoadWeighted(image, x0, y0, out double a0), p1 = LoadWeighted(image, x0 + 1, y0, out double a1);
        double ex = 1.0 - dx, ey = 1.0 - dy;
        V p2 = LoadWeighted(image, x0, y0 + 1, out double a2), p3 = LoadWeighted(image, x0 + 1, y0 + 1, out double a3);
        double gamma = Quantum.SafeReciprocal(ey * (ex * a0 + dx * a1) + dy * (ex * a2 + dx * a3));
        return ((p0 * ex + p1 * dx) * ey + (p2 * ex + p3 * dx) * dy) * ColorScale(gamma, 1.0);
    }

    private static V Average(Image image, int x0, int y0, int count)
    {
        V sum = V.Zero;
        for (int v = 0; v < count; v++)
            for (int u = 0; u < count; u++)
            {
                V p = LoadWeighted(image, x0 + u, y0 + v, out double weight);
                sum += p * ColorScale(Quantum.SafeReciprocal(weight), 1.0);
            }
        return sum * (1.0 / (count * count));
    }

    private static V Bicubic(Image image, int x0, int y0, Vector256<double> cx, Vector256<double> cy)
    {
        V sum = V.Zero;
        double weights = 0.0;
        for (int v = 0; v < 4; v++)
            for (int u = 0; u < 4; u++)
            {
                double w = cy.GetElement(v) * cx.GetElement(u);
                sum += LoadWeighted(image, x0 - 1 + u, y0 - 1 + v, out double alpha) * w;
                weights += w * alpha;
            }
        return sum * ColorScale(Quantum.SafeReciprocal(weights), 1.0);
    }

    private static Vector256<double> CatromWeights(double x)
    {
        double alpha = 1.0 - x, beta = -0.5 * x * alpha;
        double w0 = alpha * beta, w3 = x * beta, gamma = w3 - w0;
        return Vector256.Create(w0, alpha - w0 + gamma, x - w3 - gamma, w3);
    }

    private static Vector256<double> SplineWeights(double x)
    {
        double alpha = 1.0 - x;
        double w3 = 1.0 / 6.0 * x * x * x, w0 = 1.0 / 6.0 * alpha * alpha * alpha, beta = w3 - w0;
        return Vector256.Create(w0, alpha - w0 + beta, x - w3 - beta, w3);
    }

    private static V Blend(Image image, int x0, int y0, double dx, double dy)
    {
        V left = Column(0, out double leftWeight, out double count), right = Column(1, out double rightWeight, out _);
        if (dx >= 0.75) (left, leftWeight) = (right, rightWeight);
        else if (dx > 0.25)
        {
            count *= 2.0;
            left += right;
            leftWeight += rightWeight;
        }
        return left * ColorScale(Quantum.SafeReciprocal(leftWeight), 1.0 / count);

        V Column(int u, out double weight, out double pixels)
        {
            pixels = 1.0;
            V top = LoadWeighted(image, x0 + u, y0, out weight), bottom = LoadWeighted(image, x0 + u, y0 + 1, out double w);
            if (dy >= 0.75)
            {
                weight = w;
                return bottom;
            }
            if (dy <= 0.25) return top;
            pixels = 2.0;
            weight += w;
            return top + bottom;
        }
    }

    private static V Mesh(Image image, int x0, int y0, double dx, double dy)
    {
        V p0 = LoadWeighted(image, x0, y0, out double a0), p1 = LoadWeighted(image, x0 + 1, y0, out double a1);
        V p2 = LoadWeighted(image, x0, y0 + 1, out double a2), p3 = LoadWeighted(image, x0 + 1, y0 + 1, out double a3);
        double lx = Luma(Load(image, x0, y0)) - Luma(Load(image, x0 + 1, y0 + 1));
        double ly = Luma(Load(image, x0 + 1, y0)) - Luma(Load(image, x0, y0 + 1));
        // The triangle that holds the position, split along the diagonal with the smaller difference.
        if (Math.Abs(lx) < Math.Abs(ly))
            return dx <= dy ? Triangle(dx, 1.0 - dy, p2, p3, p0, a2, a3, a0) : Triangle(1.0 - dx, dy, p1, p0, p3, a1, a0, a3);
        return dx <= 1.0 - dy ? Triangle(dx, dy, p0, p1, p2, a0, a1, a2) : Triangle(1.0 - dx, 1.0 - dy, p3, p2, p1, a3, a2, a1);

        static V Triangle(double u, double v, V p, V x, V y, double wp, double wx, double wy)
        {
            double w = 1.0 - u - v;
            return (x * u + y * v + p * w) * ColorScale(Quantum.SafeReciprocal(u * wx + v * wy + w * wp), 1.0);
        }

        static double Luma(V p) => Math.FusedMultiplyAdd(0.072186, p[2], Math.FusedMultiplyAdd(0.212656, p[0], 0.715158 * p[1]));
    }
}
