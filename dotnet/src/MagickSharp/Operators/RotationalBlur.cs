using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>RotationalBlurImage (effect.c): the mean along an arc about the image centre.</summary>
internal static class RotationalBlur
{
    public static void Apply(Image image, double angle)
    {
        if (MetaPlanes.Split(image, plane => Apply(plane, angle))) return;
        double centerX = (image.Width - 1) / 2.0, centerY = (image.Height - 1) / 2.0;
        double blurRadius = FilterMath.Hypot(centerX, centerY), radians = Math.PI * angle / 180.0;
        double steps = Math.Abs(4.0 * radians * Math.Sqrt(blurRadius));
        if (!(steps < int.MaxValue / 4)) throw new MagickException("rotational blur angle too large");
        int n = (int)steps + 2;
        double theta = radians / (n - 1), offset = theta * (n - 1) / 2.0;
        double[] cos = new double[n], sin = new double[n];
        for (int w = 0; w < n; w++)
        {
            double turn = Math.FusedMultiplyAdd(theta, w, -offset);
            (sin[w], cos[w]) = (Math.Sin(turn), Math.Cos(turn));
        }
        if (RandomWindows.Applies(image))
        {
            RandomWindows.Rotational(image, cos, sin, centerX, centerY, blurRadius);
            return;
        }
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, (long)image.Stride * n / 2, (from, to) =>
        {
            int ch = image.Channels, cc = image.ColorChannels, width = image.Width, height = image.Height;
            ReadOnlySpan<float> pixels = image.Pixels;
            Span<float> outside = stackalloc float[5];
            Span<double> sums = stackalloc double[8];
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = result.MutableRow(y);
                double dy = y - centerY;
                for (int x = 0; x < width; x++)
                {
                    double dx = x - centerX, radius = FilterMath.Hypot(dx, dy);
                    int step = radius == 0 ? 1 : Math.Clamp((int)(blurRadius / radius), 1, n - 1), count = 0;
                    sums.Clear();
                    double weight = 0;
                    Vector256<double> total = Vector256<double>.Zero;
                    for (int j = 0; j < n; j += step, count++)
                    {
                        (int sx, int sy) = Position(centerX, centerY, dx, dy, cos[j], sin[j]);
                        scoped ReadOnlySpan<float> p;
                        if ((uint)sx < (uint)width && (uint)sy < (uint)height)
                        {
                            p = pixels[((sy * width + sx) * ch)..];
                        }
                        else
                        {
                            VirtualPixels.CopyPixel(image, sx, sy, outside);
                            p = outside;
                        }
                        double a = cc < ch ? Quantum.Scale * p[cc] : 1.0;
                        weight += a;
                        if (ch is 3 or 4 && p.Length >= 4)
                        {
                            Vector128<float> v = Vector128.Create(p);
                            total += Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)) * Vector256.Create(a);
                            continue;
                        }
                        for (int c = 0; c < cc; c++) sums[c] += a * p[c];
                    }
                    if (ch is 3 or 4)
                        for (int c = 0; c < cc; c++) sums[c] += total[c];
                    double gamma = Quantum.SafeReciprocal(weight);
                    for (int c = 0, i = x * ch; c < ch; c++, i++)
                    {
                        d[i] = !update[c] ? s[i] : Quantum.FromDouble(c == cc
                            ? Quantum.Range * weight * Quantum.SafeReciprocal(count) : gamma * sums[c]);
                    }
                }
            }
        });
        image.ReplacePixels(result);
    }

    /// <summary>
    /// A point turned about the centre, truncated towards zero. Fused like the compiled original: half a turn puts points right
    /// on the boundary between pixels.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (int X, int Y) Position(double centerX, double centerY, double dx, double dy, double cos, double sin)
        => ((int)(Math.FusedMultiplyAdd(-dy, sin, Math.FusedMultiplyAdd(dx, cos, centerX)) + 0.5),
            (int)(Math.FusedMultiplyAdd(dy, cos, Math.FusedMultiplyAdd(dx, sin, centerY)) + 0.5));
}
