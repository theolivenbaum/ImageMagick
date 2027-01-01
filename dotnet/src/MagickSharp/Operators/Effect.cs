using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterEffect(OperatorTable table)
    {
        table.Each("-blur", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Effect.Blur(image, g.Rho, g.Sigma);
        });
        table.Each("-gaussian-blur", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Effect.GaussianBlur(image, g.Rho, g.Sigma);
        });
        table.Each("-sharpen", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Effect.Sharpen(image, g.Rho, g.Sigma);
        });
        table.Each("-unsharp", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            Effect.Unsharp(image, g.Rho, g.Sigma, (f & GeometryFlags.Xi) != 0 ? g.Xi : 1.0,
                (f & GeometryFlags.Psi) != 0 ? g.Psi : 0.05);
        });
        table.Each("-edge", 1, static (image, a) =>
        {
            RequireFlags(a[0], GeometryFlags.Rho | GeometryFlags.Sigma, out GeometryInfo g);
            Effect.Edge(image, g.Rho);
        });
        table.Each("-emboss", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Effect.Emboss(image, g.Rho, g.Sigma);
        });
        table.Each("-motion-blur", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            if ((f & GeometryFlags.Sigma) == 0) g.Sigma = 1.0;
            Effect.MotionBlur(image, g.Rho, g.Sigma, g.Xi);
        });
        table.Each("-rotational-blur", 1, static (image, a) => RotationalBlur.Apply(image, Angle(a[0])));
        table.Each("-radial-blur", 1, static (image, a) => RotationalBlur.Apply(image, Angle(a[0])));
        table.Each("-selective-blur", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            WeightedBlur.Selective(image, g.Rho, g.Sigma,
                (f & GeometryFlags.Percent) != 0 ? Quantum.Range * g.Xi / 100.0 : g.Xi);
        });
        table.Each("-local-contrast", 1, static (image, a) =>
        {
            GeometryFlags f = Geometry.Parse(a[0], out GeometryInfo g);
            LocalContrast.Apply(image, (f & GeometryFlags.Rho) == 0 ? 10.0 : g.Rho, (f & GeometryFlags.Sigma) == 0 ? 12.5 : g.Sigma);
        });
        table.Each("-guided-filter", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho, out GeometryInfo g);
            if ((f & GeometryFlags.Sigma) == 0) g.Sigma = 0.01;
            if ((f & GeometryFlags.Xi) == 0)
            {
                // radius x epsilon x subsampling: the geometry parser stops at the second x.
                int first = a[0].AsSpan().IndexOfAny('x', 'X'), second = first < 0 ? -1 : a[0].AsSpan(first + 1).IndexOfAny('x', 'X');
                g.Xi = second < 0 ? 1.0 : OptionParser.Number(a[0][(first + second + 2)..]);
            }
            int subsampling = (int)(Math.Clamp(double.IsNaN(g.Xi) ? 1.0 : g.Xi, 1.0, Math.Max(image.Width, image.Height)) + 0.5);
            using Image? guide = a.Settings.Option("guided-filter:guide") is { } file ? Coders.ImageFile.ReadFile(file, a.Settings)[0] : null;
            GuidedFilter.Apply(image, guide, g.Rho, g.Sigma, subsampling);
        });
        table.Each("-bilateral-blur", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho | GeometryFlags.Sigma, out GeometryInfo g);
            if ((f & GeometryFlags.Sigma) == 0) g.Sigma = g.Rho;
            if (!(g.Rho is >= 0 and < int.MaxValue && g.Sigma is >= 0 and < int.MaxValue))
                throw new MagickException($"invalid argument '{a[0]}'");
            double diagonal = Math.Sqrt(g.Rho * g.Rho + g.Sigma * g.Sigma);
            WeightedBlur.Bilateral(image, (int)g.Rho, (int)g.Sigma, (f & GeometryFlags.Xi) != 0 ? g.Xi : diagonal,
                (f & GeometryFlags.Psi) != 0 ? g.Psi : 0.25 * diagonal);
        });
        table.Each("-adaptive-blur", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            AdaptiveBlur.Apply(image, g.Rho, g.Sigma, sharpen: false);
        });
        table.Each("-adaptive-sharpen", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            AdaptiveBlur.Apply(image, g.Rho, g.Sigma, sharpen: true);
        });
        table.Each("-despeckle", 0, static (image, _) => Despeckle.Apply(image));
        table.Each("-kuwahara", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho | GeometryFlags.Sigma, out GeometryInfo g);
            Kuwahara.Apply(image, g.Rho, (f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho - 0.5);
        });
        table.Each("-canny", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            double percent = (f & GeometryFlags.Percent) != 0 ? 0.01 : 1.0;
            Canny.Apply(image, g.Rho, g.Sigma, (f & GeometryFlags.Xi) != 0 ? g.Xi * percent : 0.10,
                (f & GeometryFlags.Psi) != 0 ? g.Psi * percent : 0.30);
        });
        table.Each("-shade", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho, out GeometryInfo g);
            if ((f & GeometryFlags.Sigma) == 0) throw new MagickException($"invalid argument '{a[0]}'");
            Effect.Shade(image, gray: true, g.Rho, g.Sigma);
        });
        table.Each("-spread", 1, static (image, a) =>
        {
            RequireFlags(a[0], GeometryFlags.Rho, out GeometryInfo g);
            Effect.Spread(image, g.Rho, FilterRandom.FromSettings(a.Settings));
        });
    }

    private static double Angle(string text)
    {
        RequireFlags(text, GeometryFlags.Rho, out GeometryInfo g);
        return g.Rho;
    }

    /// <summary>Parses "radius[xsigma]" with the usual default sigma of 1.</summary>
    private static GeometryInfo RadiusSigma(string text, out GeometryFlags flags)
    {
        flags = RequireFlags(text, GeometryFlags.Rho | GeometryFlags.Sigma, out GeometryInfo g);
        if ((flags & GeometryFlags.Sigma) == 0) g.Sigma = 1.0;
        return g;
    }

    /// <summary>Parses a geometry that must supply at least one of the given parts.</summary>
    private static GeometryFlags RequireFlags(string text, GeometryFlags any, out GeometryInfo g)
    {
        GeometryFlags f = Geometry.Parse(text, out g);
        return (f & any) != 0 ? f : throw new MagickException($"invalid argument '{text}'");
    }
}

/// <summary>Filters of MagickCore/effect.c that reduce to a convolution or a simple per-pixel pass.</summary>
public static class Effect
{
    /// <summary>MagickSigma: a sigma that is safe to divide by.</summary>
    internal static double SafeSigma(double sigma) => Math.Abs(sigma) < Quantum.Epsilon ? Quantum.Epsilon : sigma;

    /// <summary>exp(-(u²+v²)/2σ²)/(2πσ²)</summary>
    internal static double Gaussian(int u, int v, double sigma)
    {
        double s = SafeSigma(sigma);
        return Math.Exp(-((double)u * u + (double)v * v) / (2.0 * s * s)) / (2.0 * Math.PI * s * s);
    }

    public static void Blur(Image image, double radius, double sigma) => Blur(image, radius, sigma, precise: false);

    /// <summary>BlurImage(), optionally in double precision for results that go on to a histogram.</summary>
    internal static void Blur(Image image, double radius, double sigma, bool precise)
    {
        if (MetaPlanes.Split(image, plane => Blur(plane, radius, sigma, precise))) return;
        Kernel kernel = Kernel.Blur(radius, sigma);
        for (Kernel? k = kernel; k is not null; k = k.Next) k.Precise = precise;
        Morphology.Apply(image, MorphologyMethod.Convolve, 1, kernel);
    }

    public static void GaussianBlur(Image image, double radius, double sigma)
        => Morphology.Apply(image, MorphologyMethod.Convolve, 1,
            Kernel.BuiltIn(KernelType.Gaussian, new GeometryInfo(radius, sigma, 0, 0, 0))
            ?? throw new MagickException("invalid Gaussian kernel"));

    public static void Sharpen(Image image, double radius, double sigma)
    {
        if (MetaPlanes.Split(image, plane => Sharpen(plane, radius, sigma))) return;
        int width = Kernel.OptimalWidth(radius, sigma, twoDimensional: true), half = (width - 1) / 2;
        double[] k = new double[checked(width * width)];
        double sum = 0;
        for (int v = -half, i = 0; v <= half; v++)
            for (int u = -half; u <= half; u++) sum += k[i++] = -Gaussian(u, v, sigma);
        k[k.Length / 2] = -2.0 * sum;
        Normalize(k);
        Morphology.Apply(image, MorphologyMethod.Convolve, 1, new Kernel(width, width, k).WithoutRange());
    }

    public static void Edge(Image image, double radius)
    {
        if (MetaPlanes.Split(image, plane => Edge(plane, radius))) return;
        int width = Kernel.OptimalWidth(radius, 0.5, twoDimensional: false);
        double[] k = new double[checked(width * width)];
        Array.Fill(k, -1.0);
        k[k.Length / 2] = k.Length - 1.0;
        Morphology.Apply(image, MorphologyMethod.Convolve, 1, new Kernel(width, width, k).WithoutRange());
    }

    public static void Emboss(Image image, double radius, double sigma)
    {
        int width = Kernel.OptimalWidth(radius, sigma, twoDimensional: false), half = (width - 1) / 2;
        double[] k = new double[checked(width * width)];
        for (int v = -half, i = 0; v <= half; v++)
            for (int u = -half; u <= half; u++, i++)
                if (u == -v) k[i] = (u < 0 || v < 0 ? -8.0 : 8.0) * Gaussian(u, v, sigma);
        Normalize(k);
        Morphology.Apply(image, MorphologyMethod.Convolve, 1, new Kernel(width, width, k) { Precise = true }.WithoutRange());
        // A sample on the edge between two histogram levels would move by a whole step of the equalized scale.
        HistogramOperations.Equalize(image);
    }

    private static void Normalize(double[] kernel)
    {
        double sum = 0;
        foreach (double v in kernel) sum += v;
        double gamma = Quantum.SafeReciprocal(sum);
        foreach (ref double v in kernel.AsSpan()) v *= gamma;
    }

    public static void Unsharp(Image image, double radius, double sigma, double gain, double threshold)
    {
        if (MetaPlanes.Split(image, plane => Unsharp(plane, radius, sigma, gain, threshold))) return;
        Image blurred = image.Clone();
        Blur(blurred, radius, sigma);
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        float g = (float)gain, limit = (float)(Quantum.Range * threshold);
        // Written over the blurred image, whose pixels a mask keeps.
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> d = blurred.MutableRow(y);
            ReadOnlySpan<float> s = image.Row(y)[..d.Length];
            if (!all)
            {
                for (int i = 0, c = 0; i < d.Length; i++)
                {
                    float v = s[i] - d[i];
                    d[i] = update[c] && !(MathF.Abs(2f * v) < limit) ? s[i] + g * v : s[i];
                    if (++c == update.Length) c = 0;
                }
                return;
            }
            Vector512<float> vg = Vector512.Create(g), vl = Vector512.Create(limit);
            for (; d.Length >= 16 && s.Length >= 16; d = d[16..], s = s[16..])
            {
                Vector512<float> p = Vector512.Create(s), v = p - Vector512.Create<float>(d);
                Vector512<float> flat = Vector512.LessThan(Vector512.Abs(v + v), vl);
                Vector512.ConditionalSelect(flat, p, Vector512.FusedMultiplyAdd(vg, v, p)).CopyTo(d);
            }
            for (int i = 0; i < d.Length && i < s.Length; i++)
            {
                float v = s[i] - d[i];
                d[i] = !(MathF.Abs(2f * v) < limit) ? s[i] + g * v : s[i];
            }
        });
        image.ReplacePixels(blurred);
    }

    /// <summary>
    /// MotionBlurImage(): a half Gaussian laid along the angle, which is a convolution with one element per step.
    /// </summary>
    public static void MotionBlur(Image image, double radius, double sigma, double angle)
    {
        if (MetaPlanes.Split(image, plane => MotionBlur(plane, radius, sigma, angle))) return;
        int width = Kernel.OptimalWidth(radius, sigma, twoDimensional: false);
        double s = SafeSigma(sigma), sum = 0, radians = Math.PI * angle / 180.0;
        double[] weights = new double[width];
        for (int i = 0; i < width; i++)
            sum += weights[i] = Math.Exp(-((double)i * i) / (2.0 * s * s)) / (Math.Sqrt(2.0 * Math.PI) * s);
        double px = width * Math.Sin(radians), py = width * Math.Cos(radians), length = FilterMath.Hypot(px, py);
        (int X, int Y)[] steps = new (int, int)[width];
        int left = 0, right = 0, top = 0, bottom = 0;
        for (int w = 0; w < width; w++)
        {
            int dx = (int)Math.Ceiling(w * py / length - 0.5), dy = (int)Math.Ceiling(w * px / length - 0.5);
            steps[w] = (dx, dy);
            (left, right) = (Math.Min(left, dx), Math.Max(right, dx));
            (top, bottom) = (Math.Min(top, dy), Math.Max(bottom, dy));
        }
        if (RandomWindows.Applies(image))
        {
            RandomWindows.Motion(image, steps, [.. weights.Select(w => w / sum)]);
            return;
        }
        int kw = right - left + 1, kh = bottom - top + 1;
        // The constructor drops tiny weights, which still count where everything nearer is transparent; so fill it afterwards.
        Kernel kernel = new(kw, kh, new double[checked(kw * kh)], right, bottom);
        for (int w = 0; w < width; w++)
        {
            // Convolution reads the kernel reflected.
            int column = right - steps[w].X, row = bottom - steps[w].Y;
            kernel.Values[row * kw + column] += weights[w] / sum;
        }
        Image result = image.CloneEmpty(image.Width, image.Height);
        Convolution.Apply(image, result, kernel, 0.0, Quantum.Epsilon);
        image.ReplacePixels(result);
    }

    /// <summary>ShadeImage(): lights the image as a height map.</summary>
    public static void Shade(Image image, bool gray, double azimuth, double elevation)
    {
        if (MetaPlanes.Split(image, plane => Shade(plane, gray, azimuth, elevation))) return;
        double a = Math.PI * azimuth / 180.0, e = Math.PI * elevation / 180.0;
        double lx = Quantum.Range * Math.Cos(a) * Math.Cos(e), ly = Quantum.Range * Math.Sin(a) * Math.Cos(e),
            lz = Quantum.Range * Math.Sin(e);
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride * 8, (from, to) =>
        {
            using GuideRows rows = new(image.Guide ?? image, 3, 3, 1, 1, GuideRows.Mode.Clamped);
            int ch = image.Channels, width = image.Width;
            for (int y = from; y < to; y++)
            {
                rows.MoveTo(y);
                ReadOnlySpan<double> pre = rows.Row(y, 0), mid = rows.Row(y, 1), post = rows.Row(y, 2);
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < width; x++)
                {
                    // The original adds the intensities up as floats: even those of a flat area need not cancel out.
                    float a0 = (float)pre[x], a1 = (float)pre[x + 1], a2 = (float)pre[x + 2];
                    float c0 = (float)post[x], c1 = (float)post[x + 1], c2 = (float)post[x + 2];
                    double nx = a0 + (float)mid[x] + c0 - a2 - (float)mid[x + 2] - c2, ny = c0 + c1 + c2 - a0 - a1 - a2;
                    const double nz = 2.0 * Quantum.Range;
                    double shade = lz;
                    if (Math.Abs(nx) > Quantum.Epsilon || Math.Abs(ny) > Quantum.Epsilon)
                    {
                        double distance = nx * lx + ny * ly + nz * lz;
                        shade = distance > Quantum.Epsilon ? distance / Math.Sqrt(nx * nx + ny * ny + nz * nz) : 0.0;
                    }
                    for (int c = 0, i = x * ch; c < ch; c++, i++)
                        d[i] = !update[c] ? s[i] : gray ? (float)shade : Quantum.FromDouble(Quantum.Scale * shade * s[i]);
                }
            }
        });
        image.ReplacePixels(result);
    }

    /// <summary>
    /// SpreadImage(): samples a random point near each pixel. Rows run in order on one thread, because that is how the
    /// original consumes a seeded generator.
    /// </summary>
    internal static void Spread(Image image, double radius, FilterRandom random)
    {
        int width = Kernel.OptimalWidth(radius, 0.5, twoDimensional: false), ch = image.Channels;
        Image result = image.CloneEmpty(image.Width, image.Height);
        Image[] planes = MetaPlanes.All(image);
        bool[]? update = Interpolation.UpdateFlags(image);
        result.SetMetaChannels(planes.Length);
        Span<float> sample = stackalloc float[2];
        (double[] columns, double[] rows) = image.Masks is null ? ([], []) : (new double[image.Width * image.Height], new double[image.Width * image.Height]);
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < image.Width; x++)
            {
                double px = x + width * (random.Next() - 0.5), py = y + width * (random.Next() - 0.5);
                if (columns.Length > 0) (columns[y * image.Width + x], rows[y * image.Width + x]) = (px, py);
                Interpolation.SampleChannels(image, InterpolateMethod.Undefined, px, py, d.Slice(x * ch, ch), update);
                for (int m = 0; m < planes.Length; m++)
                {
                    Interpolation.SampleChannels(planes[m], InterpolateMethod.Undefined, px, py, sample[..planes[m].Channels]);
                    result.MutableMetaRow(m, y)[x] = sample[0];
                }
            }
        }
        foreach (Image plane in planes) plane.Dispose();
        image.ReplacePixels(result);
        if (columns.Length > 0) image.Masks = image.Masks!.Resample(image, columns, rows);
    }
}
