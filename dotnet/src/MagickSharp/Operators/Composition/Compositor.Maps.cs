using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

public static partial class Compositor
{
    /// <summary>
    /// Displace and Distort: samples the canvas at offsets given by the source's red and green channels. The result has the
    /// canvas layout and the source size, ready to replace the overlaid area.
    /// </summary>
    private static Image DisplaceByMap(Image image, Image source, int offsetX, int offsetY, string? args, bool distort)
    {
        GeometryFlags f = Geometry.Parse(args, out GeometryInfo g);
        bool relativeToCanvas = (f & GeometryFlags.Aspect) != 0;
        int width = relativeToCanvas ? image.Width : source.Width, height = relativeToCanvas ? image.Height : source.Height;
        double sx = (width - 1) / 2.0, sy = (height - 1) / 2.0;
        if ((f & (GeometryFlags.Width | GeometryFlags.Height)) != 0)
        {
            (sx, sy) = (g.Rho, g.Sigma);
            if ((f & GeometryFlags.Percent) != 0) { sx *= (width - 1) / 200.0; sy *= (height - 1) / 200.0; }
            if ((f & GeometryFlags.Height) == 0) sy = sx;
        }
        double cx = offsetX, cy = offsetY;
        if (distort)
        {
            double middleX = (f & GeometryFlags.X) != 0 ? g.Xi : (width - 1) / 2.0;
            double middleY = (f & GeometryFlags.Y) != 0 ? g.Psi : (height - 1) / 2.0;
            (cx, cy) = relativeToCanvas ? (middleX, middleY) : (cx + middleX, cy + middleY);
        }
        const double midpoint = (Quantum.Range + 1.0) / 2.0;
        InterpolateMethod method = image.Attributes.Interpolate;
        return RenderMap(image, source, offsetX, offsetY, 24, null, (_, red, green, _, alpha, x, y) =>
        {
            double px = sx * (red - midpoint) / midpoint + cx + (distort ? 0 : x);
            double py = sy * (green - midpoint) / midpoint + cy + (distort ? 0 : y);
            V s = Interpolation.SampleColor(image, method, px, py);
            return s.WithElement(4, Quantum.Scale * s.GetElement(4) * alpha);
        });
    }

    /// <summary>Blur: per-pixel elliptical Gaussian whose axes scale with the source's red and green channels.</summary>
    /// <returns>Null when "compose:args" gives no width: the original only warns then, and leaves the canvas as it is.</returns>
    private static Image? BlurByMap(Image image, Image source, int offsetX, int offsetY, string? args)
    {
        GeometryFlags f = Geometry.Parse(args, out GeometryInfo g);
        if ((f & GeometryFlags.Width) == 0)
        {
            Session.Notify($"invalid setting 'compose:args' '{args}'");
            return null;
        }
        double width = 2.0 * g.Rho, height = (f & GeometryFlags.Height) != 0 ? 2.0 * g.Sigma : width;
        // Not double.DegreesToRadians(): it rounds differently.
        double start = (f & GeometryFlags.X) != 0 ? Math.PI * g.Xi / 180.0 : 0.0;
        double range = (f & GeometryFlags.Y) != 0 ? Math.PI * g.Psi / 180.0 - Math.PI * g.Xi / 180.0 : 0.0;
        (double fixedSin, double fixedCos) = Math.SinCos(start);
        using ResampleFilter gaussian = new(image, FilterType.Gaussian);
        return RenderMap(image, source, offsetX, offsetY, 200, gaussian, (sampler, red, green, blue, _, x, y) =>
        {
            (double sin, double cos) = Math.Abs(range) > Quantum.Epsilon
                ? Math.SinCos(Math.FusedMultiplyAdd(range * Quantum.Scale, blue, start)) : (fixedSin, fixedCos);
            sampler!.Scale(width * cos * Quantum.Scale * red, -height * sin * Quantum.Scale * green,
                width * sin * Quantum.Scale * red, height * cos * Quantum.Scale * green);
            Span<double> pixel = stackalloc double[5];
            pixel = pixel[..image.Channels];
            sampler.Sample(offsetX + x, offsetY + y, pixel);
            return Interpolation.ToColor(image, pixel);
        });
    }

    private delegate V MapFunction(ResampleFilter? sampler, double red, double green, double blue, double alpha, int x, int y);

    private static Image RenderMap(Image image, Image source, int offsetX, int offsetY, long cost, ResampleFilter? filter,
        MapFunction map)
    {
        // CloneImage() keeps the pixels when the size stays the same. They show where the source reaches over the canvas.
        Image result = image.Width == source.Width && image.Height == source.Height ? image.Clone()
            : image.CloneEmpty(source.Width, source.Height, clear: true);
        _ = result.MutablePixels;
        int ch = image.Channels, sc = source.Channels;
        bool color = source.ColorChannels >= 3 && image.ColorChannels > 1;
        int x0 = Math.Max(0, -offsetX), x1 = Math.Min(source.Width, image.Width - offsetX);
        int y0 = Math.Max(0, -offsetY), y1 = Math.Min(source.Height, image.Height - offsetY);
        RowParallel.ForRange(y1 - y0, source.Width * cost, (from, to) =>
        {
            using ResampleFilter? own = filter?.Clone();
            for (int y = y0 + from; y < y0 + to; y++)
            {
                ReadOnlySpan<float> s = source.Row(y);
                Span<float> o = result.MutableRow(y);
                for (int x = x0; x < x1; x++)
                {
                    ReadOnlySpan<float> p = s.Slice(x * sc, sc);
                    double alpha = source.HasAlpha ? p[source.ColorChannels] : Quantum.Opaque;
                    V r = color ? map(own, p[0], p[1], p[2], alpha, x, y) : map(own, p[0], p[0], p[0], alpha, x, y);
                    Interpolation.Store(image, r, o.Slice(x * ch, ch));
                }
            }
        });
        return result;
    }
}
