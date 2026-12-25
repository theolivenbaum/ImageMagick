using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// AdaptiveBlurImage and AdaptiveSharpenImage (effect.c): an edge map picks the size of the Gaussian window for each pixel,
/// smaller where the edge is stronger.
/// </summary>
internal static class AdaptiveBlur
{
    /// <summary>Lanes of the vectors a window row is processed in; kernel rows are padded with zeros to a multiple.</summary>
    private const int Lanes = 8;

    private readonly record struct Window(int Size, int Vectors, double[] Weights, double Gamma);

    public static void Apply(Image image, double radius, double sigma, bool sharpen)
    {
        if (MetaPlanes.Split(image, plane => Apply(plane, radius, sigma, sharpen))) return;
        if (Math.Abs(sigma) < Quantum.Epsilon) return;
        using Image edge = (image.Guide ?? image).Clone();
        Effect.Edge(edge, radius);
        Enhancement.AutoLevel(edge);
        // Precise, because a rounding difference can change the window size picked for a pixel.
        Effect.Blur(edge, radius, sigma, precise: true);
        Enhancement.AutoLevel(edge);

        int width = Kernel.OptimalWidth(radius, sigma, twoDimensional: true);
        Window[] windows = new Window[(width + 1) / 2];
        for (int i = 0; i < windows.Length; i++) windows[i] = CreateWindow(width - 2 * i, sigma, sharpen);

        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        int half = width / 2;
        RowParallel.ForRange(image.Height, (long)image.Stride * width * width / 4, (from, to) =>
        {
            // One spare vector on the right, as padded kernel rows read past the window.
            using PlanarRows<double> planes = new(image, width + Lanes, width, half, half);
            using GuideRows guide = new(edge, 1, 1, 0, 0, GuideRows.Mode.Exact);
            int ch = image.Channels, cc = image.ColorChannels;
            for (int y = from; y < to; y++)
            {
                planes.MoveTo(y);
                guide.MoveTo(y);
                ReadOnlySpan<double> strength = guide.Row(y, 0);
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < image.Width; x++)
                {
                    int j = (int)Math.Clamp(Math.Ceiling(width * (1.0 - Quantum.Scale * strength[x]) - 0.5), 0, width) & ~1;
                    ref readonly Window w = ref windows[j / 2];
                    int skip = half - w.Size / 2;
                    double alpha = image.HasAlpha ? Sum(planes, y, skip, cc, x + skip, w) : 0;
                    double gamma = image.HasAlpha ? Quantum.SafeReciprocal(alpha) : w.Gamma;
                    for (int c = 0, i = x * ch; c < ch; c++, i++)
                    {
                        d[i] = !update[c] ? s[i]
                            : c == cc ? Quantum.FromDouble(Quantum.Range * alpha * w.Gamma)
                            : Quantum.FromDouble(gamma * Sum(planes, y, skip, c, x + skip, w));
                    }
                }
            }
        });
        image.ReplacePixels(result);
    }

    private static Window CreateWindow(int size, double sigma, bool sharpen)
    {
        int half = (size - 1) / 2, vectors = (size + Lanes - 1) / Lanes, stride = vectors * Lanes;
        double[] weights = new double[size * stride];
        double normalize = 0;
        for (int v = -half; v <= half; v++)
        {
            for (int u = -half; u <= half; u++)
            {
                double g = Effect.Gaussian(u, v, sigma);
                normalize += weights[(v + half) * stride + u + half] = sharpen ? -g : g;
            }
        }
        ref double center = ref weights[half * stride + half];
        if (sharpen) center = -2.0 * normalize;
        else center += 1.0 - normalize;
        if (sigma < Quantum.Epsilon) center = 1.0;
        double sum = 0;
        foreach (double w in weights) sum += w;
        return new(size, vectors, weights, Quantum.SafeReciprocal(sum));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum(PlanarRows<double> planes, int y, int firstRow, int channel, int x, in Window w)
    {
        Vector512<double> sum = Vector512<double>.Zero;
        ReadOnlySpan<double> k = w.Weights;
        int stride = w.Vectors * Lanes;
        for (int v = 0; v < w.Size; v++)
        {
            ReadOnlySpan<double> p = planes.Row(y, firstRow + v, channel).Slice(x, stride);
            for (; p.Length >= Lanes; p = p[Lanes..], k = k[Lanes..])
                sum = Vector512.FusedMultiplyAdd(Vector512.Create(k), Vector512.Create(p), sum);
        }
        return Vector512.Sum(sum);
    }
}
