using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// Blurs whose weights depend on how much a neighbour differs from the centre: SelectiveBlurImage and BilateralBlurImage
/// (effect.c). One window element is processed at a time over a tile of pixels.
/// </summary>
internal static class WeightedBlur
{
    private const int Tile = 512;

    /// <summary>Averages only the neighbours whose intensity is within <paramref name="threshold"/> of the centre.</summary>
    public static void Selective(Image image, double radius, double sigma, double threshold)
    {
        if (MetaPlanes.Split(image, plane => Selective(plane, radius, sigma, threshold))) return;
        int width = Kernel.OptimalWidth(radius, sigma, twoDimensional: false), half = (width - 1) / 2;
        if (RandomWindows.Applies(image))
        {
            RandomWindows.Selective(image, width, sigma, threshold);
            return;
        }
        float[] weights = new float[checked(width * width)];
        for (int v = -half, i = 0; v <= half; v++)
            for (int u = -half; u <= half; u++) weights[i++] = (float)Effect.Gaussian(u, v, sigma);
        Image picture = image.Guide ?? image;
        // The luma of the picture serves in place of a gray copy, unless the copy has other constant colours around it.
        bool lumaWillDo = picture.Colorspace == Colorspace.sRGB && !image.IsMasked && image.Attributes.Intensity == PixelIntensity.Undefined
            && image.Attributes.VirtualPixel is (VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge or VirtualPixelMethod.Tile or VirtualPixelMethod.Mirror);
        if (picture.Colorspace == Colorspace.Gray || lumaWillDo)
        {
            Run(image, picture, picture, width, width, half, half, weights, threshold, selective: true);
            return;
        }
        // Channels that do not blend with alpha compare against a gray copy, the others against the image itself.
        using Image gray = picture.Clone();
        ColorspaceTransform.Convert(gray, Colorspace.Gray);
        if (!image.HasAlpha)
        {
            Run(image, gray, picture, width, width, half, half, weights, threshold, selective: true);
            return;
        }
        ChannelMask mask = image.Attributes.ChannelMask;
        using Image colors = image.Clone();
        using Image alphas = image.Clone();
        colors.DropMasks();
        alphas.DropMasks();
        colors.Attributes.ChannelMask = mask & ~ChannelMask.Alpha;
        Run(colors, picture, picture, width, width, half, half, weights, threshold, selective: true);
        alphas.Attributes.ChannelMask = mask & ChannelMask.Alpha;
        Run(alphas, gray, picture, width, width, half, half, weights, threshold, selective: true);
        int alpha = image.AlphaIndex, step = image.Channels;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> d = colors.MutableRow(y);
            ReadOnlySpan<float> s = alphas.Row(y);
            for (int i = alpha; i < d.Length && i < s.Length; i += step) d[i] = s[i];
        });
        image.ReplacePixels(colors.Clone());
    }

    /// <summary>Weights neighbours by distance and by intensity difference.</summary>
    public static void Bilateral(Image image, int width, int height, double intensitySigma, double spatialSigma)
    {
        if (MetaPlanes.Split(image, plane => Bilateral(plane, width, height, intensitySigma, spatialSigma))) return;
        (width, height) = (Math.Max(width, 1), Math.Max(height, 1));
        int midX = width / 2, midY = height / 2;
        double tonal = Quantum.SafeReciprocal(2.0 * intensitySigma * intensitySigma),
            spatial = Quantum.SafeReciprocal(2.0 * spatialSigma * spatialSigma),
            norm = Quantum.SafeReciprocal(2.0 * Math.PI * intensitySigma * intensitySigma)
                * Quantum.SafeReciprocal(2.0 * Math.PI * spatialSigma * spatialSigma);
        double[] distances = new double[checked(width * height)];
        for (int v = 0, i = 0; v < height; v++)
        {
            for (int u = 0; u < width; u++)
            {
                double dx = u - midX, dy = v - midY;
                distances[i++] = norm * Math.Exp(-(dx * dx + dy * dy) * spatial);
            }
        }
        if (RandomWindows.Applies(image))
        {
            RandomWindows.Bilateral(image, width, height, distances, tonal);
            return;
        }
        float[] weights = [.. distances.Select(static w => (float)w)];
        Run(image, image.Guide ?? image, image.Guide ?? image, width, height, midX, midY, weights, -tonal, selective: false);
    }

    /// <summary>
    /// <paramref name="guide"/> supplies the neighbours' intensities, <paramref name="picture"/> those of the centres. <paramref name="tone"/> is the threshold (selective) or the exponent's factor (bilateral).
    /// </summary>
    private static void Run(Image image, Image guide, Image picture, int width, int height, int offsetX, int offsetY, float[] weights, double tone,
        bool selective)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        GuideRows.Mode mode = !selective ? GuideRows.Mode.Byte : (image.HasAlpha || picture.IsGray) && guide == picture ? GuideRows.Mode.Exact : GuideRows.Mode.Single;
        // The centre keeps full precision; only the gray copy the neighbours come from is rounded.
        RowParallel.ForRange(image.Height, (long)image.Stride * weights.Length, (from, to) =>
        {
            int ch = image.Channels;
            using PlanarRows<float> planes = new(image, width, height, offsetX, offsetY);
            using GuideRows guides = new(guide, width, height, offsetX, offsetY, mode);
            float[] scratch = ArrayPool<float>.Shared.Rent((ch + 2) * Tile);
            double[] center = ArrayPool<double>.Shared.Rent(image.Width + 16);
            Span<float> w = scratch.AsSpan(0, Tile), gamma = scratch.AsSpan(Tile, Tile), sums = scratch.AsSpan(2 * Tile, ch * Tile);
            for (int y = from; y < to; y++)
            {
                planes.MoveTo(y);
                guides.MoveTo(y);
                if (selective) FilterIntensity.Row(picture, y, center);
                else guides.Row(y, offsetY).Slice(offsetX, image.Width).CopyTo(center);
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < image.Width; x += Tile)
                {
                    int count = Math.Min(Tile, image.Width - x), n = (count + 15) & ~15;
                    gamma.Clear();
                    sums.Clear();
                    for (int v = 0, i = 0; v < height; v++)
                    {
                        ReadOnlySpan<double> near = guides.Row(y, v);
                        for (int u = 0; u < width; u++, i++)
                        {
                            float k = weights[i];
                            if (k == 0f) continue;
                            ReadOnlySpan<double> g = near.Slice(x + u, n), m = center.AsSpan(x, n);
                            if (selective) SelectiveWeights(g, m, tone, k, w[..n], gamma[..n]);
                            else BilateralWeights(g, m, (float)tone, k, w[..n], gamma[..n]);
                            for (int c = 0; c < ch; c++) Add(w[..n], planes.Row(y, v, c).Slice(x + u, n), sums.Slice(c * Tile, n));
                        }
                    }
                    Finish(image, s.Slice(x * ch, count * ch), d.Slice(x * ch, count * ch), sums, gamma, update, selective);
                }
            }
            ArrayPool<double>.Shared.Return(center);
            ArrayPool<float>.Shared.Return(scratch);
        });
        image.ReplacePixels(result);
    }

    private static void SelectiveWeights(ReadOnlySpan<double> guide, ReadOnlySpan<double> center, double threshold, float weight,
        Span<float> w, Span<float> gamma)
    {
        Vector512<double> t = Vector512.Create(threshold);
        Vector512<float> k = Vector512.Create(weight);
        for (int i = 0; i <= w.Length - 16; i += 16)
        {
            Vector512<double> a = Vector512.LessThan(
                Vector512.Abs(Vector512.Create(guide[i..]) - Vector512.Create(center[i..])), t);
            Vector512<double> b = Vector512.LessThan(
                Vector512.Abs(Vector512.Create(guide[(i + 8)..]) - Vector512.Create(center[(i + 8)..])), t);
            Vector512<float> r = k & Vector512.Narrow(a.AsInt64(), b.AsInt64()).AsSingle();
            r.CopyTo(w[i..]);
            Span<float> g = gamma[i..];
            (Vector512.Create<float>(g) + r).CopyTo(g);
        }
    }

    private static void BilateralWeights(ReadOnlySpan<double> guide, ReadOnlySpan<double> center, float factor, float weight,
        Span<float> w, Span<float> gamma)
    {
        Vector512<float> f = Vector512.Create(factor), k = Vector512.Create(weight);
        for (int i = 0; i <= w.Length - 16; i += 16)
        {
            Vector512<float> difference = Vector512.Narrow(
                Vector512.Create(guide[i..]) - Vector512.Create(center[i..]),
                Vector512.Create(guide[(i + 8)..]) - Vector512.Create(center[(i + 8)..]));
            Vector512<float> r = k * Vector512.Exp(difference * difference * f);
            r.CopyTo(w[i..]);
            Span<float> g = gamma[i..];
            (Vector512.Create<float>(g) + r).CopyTo(g);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ReadOnlySpan<float> w, ReadOnlySpan<float> samples, Span<float> sums)
    {
        for (int i = 0; i <= sums.Length - 16; i += 16)
        {
            Span<float> d = sums[i..];
            Vector512.FusedMultiplyAdd(Vector512.Create(w[i..]), Vector512.Create(samples[i..]), Vector512.Create<float>(d)).CopyTo(d);
        }
    }

    private static void Finish(Image image, ReadOnlySpan<float> source, Span<float> target, ReadOnlySpan<float> sums,
        ReadOnlySpan<float> gamma, ReadOnlySpan<bool> update, bool copyWhenEmpty)
    {
        int ch = image.Channels, cc = image.ColorChannels;
        for (int c = 0; c < ch; c++)
        {
            ReadOnlySpan<float> sum = sums.Slice(c * Tile, Tile);
            ReadOnlySpan<float> total = image.HasAlpha && c < cc ? sums.Slice(cc * Tile, Tile) : gamma;
            double scale = c == cc ? Quantum.Range : 1.0;
            for (int x = 0, i = c; i < target.Length && x < sum.Length && x < total.Length; x++, i += ch)
            {
                target[i] = !update[c] || (copyWhenEmpty && Math.Abs((double)total[x]) < Quantum.Epsilon) ? source[i]
                    : Quantum.FromDouble(scale * sum[x] * Quantum.SafeReciprocal(total[x]));
            }
        }
    }
}
