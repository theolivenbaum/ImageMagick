namespace MagickSharp.Operators;

/// <summary>
/// InterpolatePixelInfo() over a grid of virtual pixels. Colours are returned as the image stores them (gray in all of
/// R, G and B).
/// </summary>
internal static class PixelSampler
{
    public struct Sample
    {
        public double R, G, B, K, A;
    }

    private struct Weighted
    {
        public double R, G, B, K, A, Alpha;
    }

    public static Sample Interpolate(Image image, InterpolateMethod method, double x, double y)
    {
        int xo = Floor(x), yo = Floor(y);
        switch (method)
        {
            case InterpolateMethod.Average or InterpolateMethod.Average9 or InterpolateMethod.Average16:
            {
                int n = 2;
                if (method == InterpolateMethod.Average9) { n = 3; xo = Floor(x + 0.5) - 1; yo = Floor(y + 0.5) - 1; }
                else if (method == InterpolateMethod.Average16) { n = 4; xo--; yo--; }
                Sample r = default;
                for (int j = 0; j < n; j++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        Weighted w = Read(image, xo + i, yo + j);
                        double g = Quantum.SafeReciprocal(w.Alpha);
                        r.R += g * w.R; r.G += g * w.G; r.B += g * w.B; r.K += g * w.K; r.A += w.A;
                    }
                }
                return Scale(r, 1.0 / (n * n), 1.0 / (n * n));
            }
            case InterpolateMethod.Background:
            {
                PixelColor c = image.Attributes.Background;
                return new Sample { R = c.Red, G = c.Green, B = c.Blue, K = c.Black, A = c.Alpha };
            }
            case InterpolateMethod.Integer: return Plain(image, xo, yo);
            case InterpolateMethod.Nearest: return Plain(image, Floor(x + 0.5), Floor(y + 0.5));
            case InterpolateMethod.Catrom or InterpolateMethod.Spline:
            {
                Span<double> cx = stackalloc double[4], cy = stackalloc double[4];
                if (method == InterpolateMethod.Catrom) { CatromWeights(x - xo, cx); CatromWeights(y - yo, cy); }
                else { SplineWeights(x - xo, cx); SplineWeights(y - yo, cy); }
                Sample r = default;
                double alpha = 0;
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++) Add(ref r, ref alpha, Read(image, xo - 1 + i, yo - 1 + j), cx[i] * cy[j]);
                return Scale(r, Quantum.SafeReciprocal(alpha), 1.0);
            }
            case InterpolateMethod.Blend:
            {
                // Each axis takes the near pixel, the far pixel or the mean of both.
                double fx = x - xo, fy = y - yo, gamma = 1.0, alpha = 0;
                int i0 = fx >= 0.75 ? 1 : 0, i1 = fx > 0.25 ? 1 : 0, j0 = fy >= 0.75 ? 1 : 0, j1 = fy > 0.25 ? 1 : 0;
                Sample r = default;
                for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++) Add(ref r, ref alpha, Read(image, xo + i, yo + j), 1.0);
                if (j1 != j0) gamma *= 2.0;
                if (i1 != i0) gamma *= 2.0;
                return Scale(r, Quantum.SafeReciprocal(alpha), 1.0 / gamma);
            }
            case InterpolateMethod.Mesh: return Mesh(image, x, y, xo, yo);
            default:
            {
                double dx = x - xo, dy = y - yo, ex = 1.0 - dx, ey = 1.0 - dy;
                Sample r = default;
                double alpha = 0;
                Add(ref r, ref alpha, Read(image, xo, yo), ey * ex);
                Add(ref r, ref alpha, Read(image, xo + 1, yo), ey * dx);
                Add(ref r, ref alpha, Read(image, xo, yo + 1), dy * ex);
                Add(ref r, ref alpha, Read(image, xo + 1, yo + 1), dy * dx);
                return Scale(r, Quantum.SafeReciprocal(alpha), Quantum.SafeReciprocal(ey * (ex + dx) + dy * (ex + dx)));
            }
        }
    }

    /// <summary>SetPixelViaPixelInfo().</summary>
    public static void Store(Image image, in Sample s, Span<float> pixel)
    {
        if (image.ColorChannels == 1) pixel[0] = Quantum.FromDouble(s.B);
        else
        {
            pixel[0] = Quantum.FromDouble(s.R);
            pixel[1] = Quantum.FromDouble(s.G);
            pixel[2] = Quantum.FromDouble(s.B);
            if (image.ColorChannels == 4) pixel[3] = Quantum.FromDouble(s.K);
        }
        if (image.HasAlpha) pixel[image.ColorChannels] = Quantum.FromDouble(s.A);
    }

    private static Sample Mesh(Image image, double x, double y, int xo, int yo)
    {
        double dx = x - xo, dy = y - yo;
        Weighted p0 = Read(image, xo, yo), p1 = Read(image, xo + 1, yo), p2 = Read(image, xo, yo + 1), p3 = Read(image, xo + 1, yo + 1);
        double lx = Luma(image, xo, yo) - Luma(image, xo + 1, yo + 1), ly = Luma(image, xo + 1, yo) - Luma(image, xo, yo + 1);
        if (Math.Abs(lx) < Math.Abs(ly))
            return dx <= dy ? Triangle(dx, 1.0 - dy, p2, p3, p0) : Triangle(1.0 - dx, dy, p1, p0, p3);
        return dx <= 1.0 - dy ? Triangle(dx, dy, p0, p1, p2) : Triangle(1.0 - dx, 1.0 - dy, p3, p2, p1);
    }

    /// <summary>MeshInterpolate(): delta.x * x + delta.y * y + (1 - delta.x - delta.y) * p.</summary>
    private static Sample Triangle(double dx, double dy, in Weighted p, in Weighted px, in Weighted py)
    {
        Sample r = default;
        double alpha = 0;
        Add(ref r, ref alpha, px, dx);
        Add(ref r, ref alpha, py, dy);
        Add(ref r, ref alpha, p, 1.0 - dx - dy);
        return Scale(r, Quantum.SafeReciprocal(alpha), dx + dy + (1.0 - dx - dy));
    }

    private static double Luma(Image image, int x, int y)
    {
        Sample s = Plain(image, x, y);
        return 0.212656 * s.R + 0.715158 * s.G + 0.072186 * s.B;
    }

    private static Sample Scale(Sample r, double gamma, double alphaGamma)
    {
        r.R *= gamma; r.G *= gamma; r.B *= gamma; r.K *= gamma; r.A *= alphaGamma;
        return r;
    }

    private static void Add(ref Sample r, ref double alpha, in Weighted w, double k)
    {
        r.R += k * w.R; r.G += k * w.G; r.B += k * w.B; r.K += k * w.K; r.A += k * w.A;
        alpha += k * w.Alpha;
    }

    private static Sample Plain(Image image, int x, int y)
    {
        Weighted w = Read(image, x, y, premultiply: false);
        return new Sample { R = w.R, G = w.G, B = w.B, K = w.K, A = w.A };
    }

    /// <summary>AlphaBlendPixelInfo().</summary>
    private static Weighted Read(Image image, int x, int y, bool premultiply = true)
    {
        Span<float> outside = stackalloc float[5];
        scoped ReadOnlySpan<float> p;
        int ch = image.Channels, colors = image.ColorChannels;
        if (VirtualPixels.TryResolve(image, ref x, ref y)) p = image.Row(y).Slice(x * ch, ch);
        else
        {
            VirtualPixels.FillConstant(image, outside);
            p = outside[..ch];
        }
        Weighted w = default;
        w.R = p[0];
        (w.G, w.B) = colors >= 3 ? (p[1], p[2]) : (p[0], p[0]);
        if (colors == 4) w.K = p[3];
        w.A = Quantum.Opaque;
        w.Alpha = 1.0;
        if (!image.HasAlpha) return w;
        w.A = p[colors];
        if (!premultiply) return w;
        w.Alpha = Quantum.Scale * w.A;
        w.R *= w.Alpha; w.G *= w.Alpha; w.B *= w.Alpha; w.K *= w.Alpha;
        return w;
    }

    /// <summary>floor() to int; far-off coordinates saturate, leaving headroom for neighbour offsets.</summary>
    private static int Floor(double v)
        => double.IsNaN(v) ? 0 : (int)Math.Clamp(Math.Floor(v), int.MinValue / 4, int.MaxValue / 4);

    private static void CatromWeights(double x, Span<double> w)
    {
        double alpha = 1.0 - x, beta = -0.5 * x * alpha;
        w[0] = alpha * beta;
        w[3] = x * beta;
        double gamma = w[3] - w[0];
        w[1] = alpha - w[0] + gamma;
        w[2] = x - w[3] - gamma;
    }

    private static void SplineWeights(double x, Span<double> w)
    {
        double alpha = 1.0 - x;
        w[3] = 1.0 / 6.0 * x * x * x;
        w[0] = 1.0 / 6.0 * alpha * alpha * alpha;
        double beta = w[3] - w[0];
        w[1] = alpha - w[0] + beta;
        w[2] = x - w[3] - beta;
    }
}
