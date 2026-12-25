namespace MagickSharp.Operators;

/// <summary>SaliencyBlend and SeamlessBlend: iterative relaxation of the canvas under the source's alpha mask.</summary>
public static partial class Compositor
{
    private static (double Iterations, double Residual) RelaxArguments(string? args)
    {
        if (args is null) return (400.0, 0.0002);
        GeometryFlags f = Geometry.Parse(args, out GeometryInfo g);
        return (g.Rho, (f & GeometryFlags.Sigma) != 0 ? g.Sigma : 0.0002);
    }

    private static void SaliencyBlend(Image image, Image source, int x, int y, string? args)
    {
        (double iterations, double threshold) = RelaxArguments(args);
        using Image mapped = MatchColors(source, image);
        using Image crop = CropForRelax(image, source, x, y);
        using Image divergent = Divergence(crop, mapped);
        using Image relax = FillMaskedWithMean(crop, source);
        MaskAlpha(crop, source);
        Relax(relax, crop, iterations, threshold, divergent);
        CompositeOver(image, relax, true, x, y, ClampOf(image));
    }

    private static void SeamlessBlend(Image image, Image source, int x, int y, string? args)
    {
        (double iterations, double threshold) = RelaxArguments(args);
        using Image mapped = MatchColors(source, image);
        using Image crop = CropForRelax(image, source, x, y);
        Combine(crop, mapped, -1.0);
        using Image mean = FillMaskedWithMean(crop, source);
        using Image relax = mean.Clone();
        MaskAlpha(mean, source);
        Relax(relax, mean, iterations, threshold, null);
        using Image foreground = mapped.Clone();
        Combine(foreground, relax, 1.0);
        CompositeOver(image, foreground, true, x, y, ClampOf(image));
    }

    private static bool ClampOf(Image image)
        => !image.Attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || IsTrue(text);

    /// <summary>The source with the canvas's colour layout but its own alpha.</summary>
    private static Image MatchColors(Image source, Image image)
    {
        if (source.ColorChannels == image.ColorChannels) return source.Clone();
        Image r = source.CloneEmpty(source.Width, source.Height, image.Colorspace);
        for (int y = 0; y < source.Height; y++)
            LayoutConverter.Convert(source.Row(y), source.ColorChannels, source.HasAlpha, r.MutableRow(y), r.ColorChannels, r.HasAlpha);
        return r;
    }

    private static Image CropForRelax(Image image, Image source, int x, int y)
    {
        Image crop = Cropper.Crop(image, new Rect(x, y, source.Width, source.Height));
        crop.Attributes.Artifacts.TryAdd("compose:clamp", "off");
        crop.Attributes.Page = default;
        return crop;
    }

    /// <summary>BlendSumImage(): a += sign * b, for the channels both have.</summary>
    private static void Combine(Image a, Image b, double sign)
    {
        bool[] update = new bool[5];
        a.GetUpdateFlags(update);
        _ = a.MutablePixels;
        int ac = a.Channels, bc = b.Channels, colors = a.ColorChannels, width = Math.Min(a.Width, b.Width);
        RowParallel.ForRange(Math.Min(a.Height, b.Height), a.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = a.MutableRow(y);
                ReadOnlySpan<float> s = b.Row(y);
                for (int c = 0; c < ac; c++)
                {
                    if (!update[c] || (c == colors && !b.HasAlpha)) continue;
                    for (int i = c, j = c, n = width; n > 0; n--, i += ac, j += bc) d[i] = Quantum.FromDouble(d[i] + sign * s[j]);
                }
            }
        });
    }

    /// <summary>
    /// BlendDivergentImage(): per sample, takes the gradient of whichever image has the larger one there, then a quarter of
    /// the divergence of that field. The result has colour channels only.
    /// </summary>
    private static Image Divergence(Image alpha, Image beta)
    {
        int colors = alpha.ColorChannels;
        using Image ax = Gradient(alpha, horizontal: true), ay = Gradient(alpha, horizontal: false);
        using Image bx = Gradient(beta, horizontal: true), by = Gradient(beta, horizontal: false);
        int width = Math.Min(ax.Width, bx.Width) * colors;
        RowParallel.ForRange(Math.Min(ax.Height, bx.Height), ax.Stride * 8L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> gx = ax.MutableRow(y), gy = ay.MutableRow(y);
                ReadOnlySpan<float> hx = bx.Row(y), hy = by.Row(y);
                for (int i = 0; i < width; i++)
                {
                    float a = (float)double.Hypot(gx[i], gy[i]), b = (float)double.Hypot(hx[i], hy[i]);
                    if (a > b) continue;
                    (gx[i], gy[i]) = (hx[i], hy[i]);
                }
            }
        });
        Image dx = Gradient(ax, horizontal: true);
        using Image dy = Gradient(ay, horizontal: false);
        RowParallel.ForRange(dx.Height, dx.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = dx.MutableRow(y);
                ReadOnlySpan<float> s = dy.Row(y);
                for (int i = 0; i < d.Length; i++) d[i] = Quantum.FromDouble(0.25 * ((double)d[i] + s[i]));
            }
        });
        return dx;
    }

    /// <summary>Half the difference between the previous and the next neighbour, without alpha.</summary>
    private static Image Gradient(Image image, bool horizontal)
    {
        int ch = image.Channels, colors = image.ColorChannels;
        Image r = image.CloneEmpty(image.Width, image.Height, hasAlpha: false);
        RowParallel.ForRange(image.Height, image.Stride * 2L, (from, to) =>
        {
            float[] before = new float[image.Stride], after = new float[image.Stride];
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(image, horizontal ? -1 : 0, horizontal ? y : y - 1, image.Width, before);
                VirtualPixels.CopyRow(image, horizontal ? 1 : 0, horizontal ? y : y + 1, image.Width, after);
                Span<float> o = r.MutableRow(y);
                for (int c = 0; c < colors; c++)
                    for (int i = c, j = c; j < o.Length; i += ch, j += colors)
                        o[j] = Quantum.FromDouble(0.5 * before[i] - 0.5 * after[i]);
            }
        });
        return r;
    }

    private static float MaskAt(Image mask, ReadOnlySpan<float> row, int x)
        => mask.HasAlpha ? row[x * mask.Channels + mask.ColorChannels] : Quantum.Opaque;

    /// <summary>BlendMeanImage(): pixels where the mask is not transparent become the image's mean colour.</summary>
    private static Image FillMaskedWithMean(Image image, Image mask)
    {
        int ch = image.Channels;
        double[] mean = new double[ch];
        ReadOnlySpan<float> all = image.Pixels;
        for (int i = 0; i + ch <= all.Length; i += ch)
            for (int c = 0; c < mean.Length; c++) mean[c] += Quantum.Scale * all[i + c];
        for (int c = 0; c < ch; c++) mean[c] = Quantum.Range * mean[c] / image.Width / image.Height;
        Image r = image.Clone();
        for (int y = 0; y < r.Height; y++)
        {
            Span<float> d = r.MutableRow(y);
            ReadOnlySpan<float> m = mask.Row(y);
            for (int x = 0; x < r.Width; x++)
            {
                if (Math.Abs(MaskAt(mask, m, x)) < Quantum.Epsilon) continue;
                for (int c = 0; c < ch; c++) d[x * ch + c] = Quantum.FromDouble(mean[c]);
            }
        }
        return r;
    }

    /// <summary>BlendMaskAlphaChannel(): opaque where the mask is transparent, else transparent.</summary>
    private static void MaskAlpha(Image image, Image mask)
    {
        image.AddAlpha();
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> d = image.MutableRow(y);
            ReadOnlySpan<float> m = mask.Row(y);
            for (int x = 0; x < image.Width; x++)
                d[x * image.Channels + image.ColorChannels] = Math.Abs(MaskAt(mask, m, x)) >= Quantum.Epsilon ? 0f : Quantum.Opaque;
        }
    }

    /// <summary>
    /// Repeats: average the four neighbours, optionally subtract the guide, restore the fixed pixels, until the change
    /// drops below the threshold.
    /// </summary>
    private static void Relax(Image relax, Image fixedPixels, double iterations, double threshold, Image? guide)
    {
        bool clamp = ClampOf(relax);
        Image previous = relax.Clone();
        try
        {
            for (int i = 0; i < (long)iterations; i++)
            {
                AverageNeighbours(relax);
                if (guide is not null) Combine(relax, guide, -1.0);
                CompositeOver(relax, fixedPixels, true, 0, 0, clamp);
                if (Residual(relax, previous) < threshold) break;
                previous.Dispose();
                previous = relax.Clone();
            }
        }
        finally { previous.Dispose(); }
    }

    /// <summary>ConvolveImage() with the kernel "3x3:0,0.25,0,0.25,0,0.25,0,0.25,0".</summary>
    private static void AverageNeighbours(Image image)
    {
        int ch = image.Channels, colors = image.ColorChannels, stride = image.Stride;
        bool alpha = image.HasAlpha;
        bool[] update = new bool[5];
        image.GetUpdateFlags(update);
        Image r = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, stride * 4L, (from, to) =>
        {
            float[] above = new float[stride], below = new float[stride], middle = new float[stride + 2 * ch];
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(image, 0, y - 1, image.Width, above);
                VirtualPixels.CopyRow(image, 0, y + 1, image.Width, below);
                VirtualPixels.CopyRow(image, -1, y, image.Width + 2, middle);
                Span<float> o = r.MutableRow(y);
                ReadOnlySpan<float> n = above.AsSpan(0, o.Length), s = below.AsSpan(0, o.Length);
                ReadOnlySpan<float> w = middle.AsSpan(0, o.Length), e = middle.AsSpan(2 * ch, o.Length);
                if (!alpha)
                {
                    for (int i = 0; i < o.Length; i++)
                        o[i] = Quantum.FromDouble(0.25 * n[i] + 0.25 * w[i] + 0.25 * e[i] + 0.25 * s[i]);
                }
                else
                {
                    for (int p = 0; p < o.Length; p += ch)
                    {
                        int k = p + colors;
                        const double q = 0.25 * Quantum.Scale;
                        double an = q * n[k], aw = q * w[k], ae = q * e[k], a = q * s[k], gamma = an + aw + ae + a;
                        gamma = Math.Abs(gamma) < Quantum.Epsilon ? 1.0 : 1.0 / gamma;
                        for (int c = p; c < k; c++) o[c] = Quantum.FromDouble(gamma * (an * n[c] + aw * w[c] + ae * e[c] + a * s[c]));
                        o[k] = Quantum.FromDouble(0.25 * n[k] + 0.25 * w[k] + 0.25 * e[k] + 0.25 * s[k]);
                    }
                }
                for (int c = 0; c < ch; c++)
                    if (!update[c]) for (int i = c; i < o.Length; i += ch) o[i] = middle[i + ch];
            }
        });
        image.ReplacePixels(r);
    }

    /// <summary>BlendRMSEResidual() for images of the same layout.</summary>
    private static double Residual(Image a, Image b)
    {
        int ch = a.Channels, colors = a.ColorChannels;
        bool[] update = new bool[5];
        a.GetUpdateFlags(update);
        double[] rows = new double[a.Height];
        RowParallel.ForRange(a.Height, a.Stride * 2L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> p = a.Row(y), q = b.Row(y);
                double sum = 0;
                for (; p.Length >= ch && q.Length >= ch; p = p[ch..], q = q[ch..])
                {
                    double sa = a.HasAlpha ? Quantum.Scale * p[colors] : 1.0, da = b.HasAlpha ? Quantum.Scale * q[colors] : 1.0;
                    for (int c = 0; c < ch; c++)
                    {
                        if (!update[c]) continue;
                        double e = Quantum.Scale * (c == colors ? (double)p[c] - q[c] : sa * p[c] - da * q[c]);
                        sum += e * e;
                    }
                }
                rows[y] = sum;
            }
        });
        double total = 0;
        foreach (double v in rows) total += v;
        int channels = update.AsSpan(0, ch).Count(true);
        return Math.Sqrt(total / ((double)a.Width * a.Height) / Math.Max(channels, 1));
    }
}
