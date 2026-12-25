using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>plasma: and plasma:fractal, a gradient disturbed by midpoint displacement (coders/plasma.c, PlasmaImage()).</summary>
internal sealed class PlasmaCoder(GradientCoder gradient) : PseudoCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["PLASMA"];

    protected override Image Create(string specification, string format, int width, int height, MagickSettings settings)
    {
        Image image = gradient.Read(specification, "GRADIENT", settings)[0];
        if (image.IsGray) ColorspaceTransform.Assign(image, Colorspace.sRGB);
        if (image.HasAlpha)
        {
            int ch = image.Channels;
            Span<float> p = image.MutablePixels;
            for (int i = image.AlphaIndex; i < p.Length; i += ch) p[i] = Quantum.Range / 2f;
        }
        if (specification.Equals("fractal", StringComparison.OrdinalIgnoreCase)) Scatter(image, FilterRandom.FromSettings(settings));
        // Every depth starts over with the same random sequence when there is a seed.
        FilterRandom start = FilterRandom.FromSettings(settings);
        bool seeded = settings.Option("seed") is not null;
        for (int depth = 1; depth <= 64; depth++)
        {
            FilterRandom random = seeded ? start.Clone() : FilterRandom.FromSettings(settings);
            if (Subdivide(image.MutablePixels, image.Stride, image.Channels, random, 0, 0, image.Width - 1, image.Height - 1, 0, depth)) break;
        }
        return image;
    }

    /// <summary>Random colours at the corners, the middle of the sides and the centre.</summary>
    private static void Scatter(Image image, FilterRandom random)
    {
        double right = image.Width - 1, bottom = image.Height - 1;
        ReadOnlySpan<double> steps = [0.0, 0.5, 1.0];
        foreach (double x in steps)
        {
            foreach (double y in steps)
            {
                Span<float> q = image.MutableRow((int)(y * bottom + 0.5)).Slice((int)(x * right + 0.5) * image.Channels, 3);
                foreach (ref float v in q) v = (float)(Quantum.Range * random.Next() + 0.5);
            }
        }
    }

    /// <summary>PlasmaImageProxy(): true when the area is too small to be divided further.</summary>
    private static bool Subdivide(Span<float> pixels, int stride, int channels, FilterRandom random, int x1, int y1, int x2, int y2,
        int attenuate, int depth)
    {
        if (x1 == x2 && y1 == y2) return true;
        // ceil(v - 0.5) of the middle: halves go down.
        int xm = (x1 + x2) / 2, ym = (y1 + y2) / 2;
        if (depth != 0)
        {
            depth--;
            attenuate++;
            bool done = Subdivide(pixels, stride, channels, random, x1, y1, xm, ym, attenuate, depth);
            done &= Subdivide(pixels, stride, channels, random, x1, ym, xm, y2, attenuate, depth);
            done &= Subdivide(pixels, stride, channels, random, xm, y1, x2, ym, attenuate, depth);
            done &= Subdivide(pixels, stride, channels, random, xm, ym, x2, y2, attenuate, depth);
            return done;
        }
        double noise = Quantum.Range / (2.0 * attenuate);
        if (x1 != xm || x2 != xm)
        {
            Disturb(pixels, stride, channels, random, x1, y1, x1, y2, x1, ym, noise);
            if (x1 != x2) Disturb(pixels, stride, channels, random, x2, y1, x2, y2, x2, ym, noise);
        }
        if (y1 != ym || y2 != ym)
        {
            if (x1 != xm || y2 != ym) Disturb(pixels, stride, channels, random, x1, y2, x2, y2, xm, y2, noise);
            if (y1 != y2) Disturb(pixels, stride, channels, random, x1, y1, x2, y1, xm, y1, noise);
        }
        if (x1 != x2 || y1 != y2) Disturb(pixels, stride, channels, random, x1, y1, x2, y2, xm, ym, noise);
        return x2 - x1 < 3 && y2 - y1 < 3;
    }

    /// <summary>Sets a pixel to the mean of two others plus noise.</summary>
    private static void Disturb(Span<float> pixels, int stride, int channels, FilterRandom random, int ux, int uy, int vx, int vy,
        int x, int y, double noise)
    {
        ReadOnlySpan<float> u = pixels.Slice(uy * stride + ux * channels, channels), v = pixels.Slice(vy * stride + vx * channels, channels);
        Span<float> q = pixels.Slice(y * stride + x * channels, channels);
        for (int c = 0; c < q.Length && c < u.Length && c < v.Length; c++)
            q[c] = Quantum.FromDouble(((double)u[c] + v[c]) / 2.0 + noise * random.Next() - noise / 2.0);
    }
}
