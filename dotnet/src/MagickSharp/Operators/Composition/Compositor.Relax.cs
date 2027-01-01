using System.Buffers;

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
        using Image divergent = Divergence(crop, mapped, source.ColorChannels == 4);
        using Image relax = FillMaskedWithMean(crop, source);
        MaskAlpha(crop, source);
        Relax(relax, crop, iterations, threshold, divergent);
        Overlay(image, relax, x, y);
    }

    private static void SeamlessBlend(Image image, Image source, int x, int y, string? args)
    {
        (double iterations, double threshold) = RelaxArguments(args);
        using Image crop = CropForRelax(image, source, x, y);
        Combine(crop, source, -1.0);
        using Image mean = FillMaskedWithMean(crop, source);
        using Image relax = mean.Clone();
        MaskAlpha(mean, source);
        Relax(relax, mean, iterations, threshold, null);
        using Image sum = source.Clone();
        Combine(sum, relax, 1.0);
        using Image foreground = MatchColors(sum, image);
        if (foreground.Masks is { } masks) foreground.Masks = masks with { Read = null, Active = false };
        // Without black of its own the source leaves that of the canvas alone, apart from what masks do to it.
        Overlay(image, foreground, x, y, source.ColorChannels == 4 || image.ColorChannels != 4 ? ChannelMask.None : ChannelMask.Black);
    }

    private static void Overlay(Image image, Image source, int x, int y, ChannelMask missing = ChannelMask.None)
    {
        if (image.IsMasked)
        {
            CompositeMasked(image, source, ComposeOperator.Over, true, x, y, inside: false, missing);
            return;
        }
        ChannelMask selected = image.Attributes.ChannelMask;
        image.Attributes.ChannelMask &= ~missing;
        CompositeOver(image, source, true, x, y, ClampOf(image));
        image.Attributes.ChannelMask = selected;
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

    /// <summary>
    /// BlendSumImage(): a += sign * b, for the channels both have. The second image may be the smaller one: then it goes on with
    /// virtual pixels. The one channel of a gray image is all colours to others, and red if they have more.
    /// </summary>
    private static void Combine(Image a, Image b, double sign)
    {
        bool[] update = new bool[5];
        b.GetUpdateFlags(update);
        _ = a.MutablePixels;
        int ac = a.Channels, bc = b.Channels, colors = a.ColorChannels;
        bool same = a.Width == b.Width && a.Height == b.Height;
        RowParallel.ForRange(a.Height, a.Stride, (from, to) =>
        {
            float[] wide = ArrayPool<float>.Shared.Rent(same ? 0 : a.Width * bc);
            for (int y = from; y < to; y++)
            {
                Span<float> d = a.MutableRow(y);
                ReadOnlySpan<float> s;
                if (same) s = b.Row(y);
                else
                {
                    VirtualPixels.CopyRow(b, 0, y, a.Width, wide.AsSpan(0, a.Width * bc));
                    s = wide;
                }
                for (int c = 0; c < ac; c++)
                {
                    bool alpha = c == colors;
                    if (alpha ? !b.HasAlpha : c == 3 && b.ColorChannels != 4) continue;
                    int source = alpha ? b.ColorChannels : b.IsGray ? 0 : c;
                    // -channel rules the red of a gray image only.
                    if (!update[source] && (alpha || !b.IsGray || c == 0)) continue;
                    for (int i = c, j = source, n = a.Width; n > 0; n--, i += ac, j += bc) d[i] = Quantum.FromDouble(d[i] + sign * s[j]);
                }
            }
            ArrayPool<float>.Shared.Return(wide);
        });
        a.Synchronize();
    }

    /// <summary>
    /// BlendDivergentImage(): per sample, takes the gradient of whichever image has the larger one there, then a quarter of
    /// the divergence of that field. The result has colour channels only.
    /// </summary>
    private static Image Divergence(Image alpha, Image beta, bool black)
    {
        int colors = alpha.ColorChannels;
        using Image ax = Gradient(alpha, horizontal: true), ay = Gradient(alpha, horizontal: false);
        using Image bx = Gradient(beta, horizontal: true), by = Gradient(beta, horizontal: false);
        int width = Math.Min(ax.Width, bx.Width) * colors;
        bool plain = black || colors != 4;
        if (alpha.IsMasked || beta.IsMasked || !plain)
        {
            using Image x = SelectSteeper(ax, ay, bx, by, vertical: false, plain ? colors : 3), y = SelectSteeper(ax, ay, bx, by, vertical: true, plain ? colors : 3);
            return Divergence(x, y);
        }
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
        return Divergence(ax, ay);
    }

    private static Image Divergence(Image horizontal, Image vertical)
    {
        Image dx = Gradient(horizontal, horizontal: true);
        using Image dy = Gradient(vertical, horizontal: false);
        RowParallel.ForRange(dx.Height, dx.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = dx.MutableRow(y);
                ReadOnlySpan<float> s = dy.Row(y);
                for (int i = 0; i < d.Length; i++) d[i] = Quantum.FromDouble(0.25 * ((double)d[i] + s[i]));
            }
        });
        dx.Synchronize();
        return dx;
    }

    /// <summary>
    /// The same choice step by step, as every step blends under masks: the magnitudes (BlendMagnitudeImage()) start out as
    /// horizontal gradients, the results (BlendMaxMagnitudeImage()) as magnitudes. Channels that the second image lacks stay
    /// at the magnitude.
    /// </summary>
    private static Image SelectSteeper(Image ax, Image ay, Image bx, Image by, bool vertical, int compared)
    {
        using Image a = Magnitude(ax, ay), b = Magnitude(bx, by);
        Image first = vertical ? ay : ax, second = vertical ? by : bx, result = a.Clone();
        for (int row = 0; row < Math.Min(result.Height, second.Height); row++)
        {
            Span<float> d = result.MutableRow(row);
            ReadOnlySpan<float> p = a.Row(row), q = b.Row(row), r = first.Row(row), s = second.Row(row);
            for (int i = 0; i < d.Length && i < q.Length; i++)
                if (i % result.Channels < compared) d[i] = p[i] > q[i] ? r[i] : s[i];
        }
        result.Synchronize();
        return result;

        static Image Magnitude(Image dx, Image dy)
        {
            Image r = dx.Clone();
            Span<float> d = r.MutablePixels;
            ReadOnlySpan<float> p = dx.Pixels, q = dy.Pixels;
            for (int i = 0; i < d.Length; i++) d[i] = (float)double.Hypot(p[i], q[i]);
            r.Synchronize();
            return r;
        }
    }

    /// <summary>Half the difference between the previous and the next neighbour, without alpha.</summary>
    private static Image Gradient(Image image, bool horizontal)
    {
        int ch = image.Channels, colors = image.ColorChannels;
        Image r;
        if (!image.IsMasked) r = image.CloneEmpty(image.Width, image.Height, hasAlpha: false);
        else
        {
            r = image.Clone();
            r.RemoveAlphaChannel();
            r.Synchronize();
        }
        RowParallel.ForRange(image.Height, image.Stride * 2L, (from, to) =>
        {
            float[] beforeRow = ArrayPool<float>.Shared.Rent(image.Stride), afterRow = ArrayPool<float>.Shared.Rent(image.Stride);
            Span<float> before = beforeRow.AsSpan(0, image.Stride), after = afterRow.AsSpan(0, image.Stride);
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(image, horizontal ? -1 : 0, horizontal ? y : y - 1, image.Width, before);
                VirtualPixels.CopyRow(image, horizontal ? 1 : 0, horizontal ? y : y + 1, image.Width, after);
                Span<float> o = r.MutableRow(y);
                for (int c = 0; c < colors; c++)
                    for (int i = c, j = c; j < o.Length; i += ch, j += colors)
                        o[j] = Quantum.FromDouble(0.5 * before[i] - 0.5 * after[i]);
            }
            ArrayPool<float>.Shared.Return(beforeRow);
            ArrayPool<float>.Shared.Return(afterRow);
        });
        r.Synchronize();
        return r;
    }

    private static float MaskAt(Image mask, ReadOnlySpan<float> row, int x)
        => mask.HasAlpha ? row[x * mask.Channels + mask.ColorChannels] : Quantum.Opaque;

    /// <summary>
    /// BlendMeanImage(): pixels where the mask is not transparent become the image's mean colour, those that its read mask
    /// hides black. The same happens to the image's own masks, which are channels to the original.
    /// </summary>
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
                if (!PixelMasks.IsReadable(mask.Masks?.Read, y * mask.Width + x))
                {
                    d.Slice(x * ch, ch).Clear();
                    continue;
                }
                if (Math.Abs(MaskAt(mask, m, x)) < Quantum.Epsilon) continue;
                for (int c = 0; c < ch; c++) d[x * ch + c] = Quantum.FromDouble(mean[c]);
            }
        }
        r.Synchronize();
        if (r.Masks is { } masks) r.Masks = masks with { Read = Fill(masks.Read), Write = Fill(masks.Write), Composite = Fill(masks.Composite) };
        return r;

        float[]? Fill(float[]? samples)
        {
            if (samples is null) return null;
            double sum = 0;
            foreach (float v in samples) sum += Quantum.Scale * v;
            float average = Quantum.FromDouble(Quantum.Range * sum / image.Width / image.Height);
            float[] filled = [.. samples];
            for (int y = 0; y < r.Height; y++)
                for (int x = 0; x < r.Width; x++)
                {
                    if (!PixelMasks.IsReadable(mask.Masks?.Read, y * mask.Width + x)) filled[y * r.Width + x] = 0f;
                    else if (Math.Abs(MaskAt(mask, mask.Row(y), x)) >= Quantum.Epsilon) filled[y * r.Width + x] = average;
                }
            return filled;
        }
    }

    /// <summary>BlendMaskAlphaChannel(): opaque where the mask is transparent, else transparent.</summary>
    private static void MaskAlpha(Image image, Image mask)
    {
        AlphaChannel.Set(image, Quantum.Opaque);
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> d = image.MutableRow(y);
            ReadOnlySpan<float> m = mask.Row(y);
            for (int x = 0; x < image.Width; x++)
                d[x * image.Channels + image.ColorChannels] = Math.Abs(MaskAt(mask, m, x)) >= Quantum.Epsilon ? 0f : d[x * image.Channels + image.ColorChannels];
        }
        image.Synchronize();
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
                if (relax.IsMasked) Overlay(relax, fixedPixels, 0, 0);
                else CompositeOver(relax, fixedPixels, true, 0, 0, clamp);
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
            int wide = stride + 2 * ch;
            float[] rented = ArrayPool<float>.Shared.Rent(2 * stride + wide);
            Span<float> above = rented.AsSpan(0, stride), below = rented.AsSpan(stride, stride), middle = rented.AsSpan(2 * stride, wide);
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(image, 0, y - 1, image.Width, above);
                VirtualPixels.CopyRow(image, 0, y + 1, image.Width, below);
                VirtualPixels.CopyRow(image, -1, y, image.Width + 2, middle);
                Span<float> o = r.MutableRow(y);
                ReadOnlySpan<float> n = above[..o.Length], s = below[..o.Length];
                ReadOnlySpan<float> w = middle[..o.Length], e = middle.Slice(2 * ch, o.Length);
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
            ArrayPool<float>.Shared.Return(rented);
        });
        image.ReplacePixels(r);
        image.Synchronize();
    }

    /// <summary>BlendRMSEResidual() for images of the same layout.</summary>
    private static double Residual(Image a, Image b)
    {
        int ch = a.Channels, colors = a.ColorChannels;
        bool[] update = new bool[5];
        a.GetUpdateFlags(update);
        double[] rows = ArrayPool<double>.Shared.Rent(a.Height);
        // Both images are steps of one relaxation and share their masks.
        float[]? read = a.Masks?.Read;
        RowParallel.ForRange(a.Height, a.Stride * 2L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> p = a.Row(y), q = b.Row(y);
                double sum = 0;
                if (read is not null)
                {
                    for (int x = 0; x < a.Width; x++)
                        if (PixelMasks.IsReadable(read, y * a.Width + x)) sum += Difference(p.Slice(x * ch, ch), q.Slice(x * ch, ch));
                    rows[y] = sum;
                    continue;
                }
                for (; p.Length >= ch && q.Length >= ch; p = p[ch..], q = q[ch..])
                    sum += Difference(p[..ch], q[..ch]);
                rows[y] = sum;
            }
        });
        double total = 0;
        foreach (double v in rows.AsSpan(0, a.Height)) total += v;
        ArrayPool<double>.Shared.Return(rows);
        int channels = update.AsSpan(0, ch).Count(true);
        double area = read is null ? (double)a.Width * a.Height : Enumerable.Range(0, read.Length).Count(i => PixelMasks.IsReadable(read, i));
        return Math.Sqrt(total * Quantum.SafeReciprocal(area) / Math.Max(channels, 1));

        double Difference(ReadOnlySpan<float> p, ReadOnlySpan<float> q)
        {
            double sum = 0, sa = a.HasAlpha ? Quantum.Scale * p[colors] : 1.0, da = b.HasAlpha ? Quantum.Scale * q[colors] : 1.0;
            for (int c = 0; c < ch; c++)
            {
                if (!update[c]) continue;
                double e = Quantum.Scale * (c == colors ? (double)p[c] - q[c] : sa * p[c] - da * q[c]);
                sum += e * e;
            }
            return sum;
        }
    }
}
