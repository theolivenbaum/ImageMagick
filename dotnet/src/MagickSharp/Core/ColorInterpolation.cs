using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

public static partial class Interpolation
{
    /// <summary>
    /// InterpolatePixelInfo() as one vector with lanes red, green, blue, black, alpha, whatever the image's layout: gray
    /// repeats its value and images without alpha are opaque.
    /// </summary>
    internal static V SampleColor(Image image, InterpolateMethod method, double x, double y)
    {
        if (method == InterpolateMethod.Undefined) method = image.Attributes.Interpolate;
        switch (method)
        {
            case InterpolateMethod.Undefined or InterpolateMethod.Bilinear:
            {
                double fx = Math.Floor(x), fy = Math.Floor(y);
                return BilinearColor(image, Floor(fx), Floor(fy), x - fx, y - fy);
            }
            case InterpolateMethod.Integer: return Load(image, Floor(x), Floor(y));
            case InterpolateMethod.Nearest: return Load(image, Floor(x + 0.5), Floor(y + 0.5));
            case InterpolateMethod.Background:
                PixelColor c = image.Attributes.Background;
                return Vector512.Create(c.Red, c.Green, c.Blue, c.Black, c.Alpha, 0, 0, 0);
            default: return AnyColor(image, method, x, y);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static V AnyColor(Image image, InterpolateMethod method, double x, double y)
    {
        Span<double> pixel = stackalloc double[5];
        Sample(image, method, x, y, pixel);
        return ToColor(image, pixel[..image.Channels]);
    }

    /// <summary>Spreads a pixel in the image's layout over the lanes that <see cref="SampleColor"/> uses.</summary>
    internal static V ToColor(Image image, ReadOnlySpan<double> p)
    {
        double alpha = image.HasAlpha ? p[^1] : Quantum.Opaque;
        if (image.ColorChannels == 1) return Vector512.Create(p[0], p[0], p[0], 0, alpha, 0, 0, 0);
        return Vector512.Create(p[0], p[1], p[2], image.ColorChannels == 4 ? p[3] : 0, alpha, 0, 0, 0);
    }

    /// <summary>SetPixelViaPixelInfo(): the opposite of <see cref="ToColor"/>.</summary>
    internal static void Store(Image image, V color, Span<float> pixel)
    {
        if (image.HasAlpha) pixel[^1] = Quantum.FromDouble(color.GetElement(4));
        pixel[0] = Quantum.FromDouble(color.GetElement(0));
        if (image.ColorChannels == 1) return;
        pixel[1] = Quantum.FromDouble(color.GetElement(1));
        pixel[2] = Quantum.FromDouble(color.GetElement(2));
        if (image.ColorChannels == 4) pixel[3] = Quantum.FromDouble(color.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Load(Image image, int x, int y)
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
        return p * Lanes(weight);
    }

    /// <summary>A factor for the four colours that leaves alpha alone.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Lanes(double color) => Vector512.Create(color, color, color, color, 1.0, 0, 0, 0);

    private static V BilinearColor(Image image, int left, int top, double dx, double dy)
    {
        V p0 = LoadWeighted(image, left, top, out double a0), p1 = LoadWeighted(image, left + 1, top, out double a1);
        double ex = 1.0 - dx, ey = 1.0 - dy;
        V p2 = LoadWeighted(image, left, top + 1, out double a2), p3 = LoadWeighted(image, left + 1, top + 1, out double a3);
        double gamma = Quantum.SafeReciprocal(ey * (ex * a0 + dx * a1) + dy * (ex * a2 + dx * a3));
        return ((p0 * ex + p1 * dx) * ey + (p2 * ex + p3 * dx) * dy) * Lanes(gamma);
    }
}
