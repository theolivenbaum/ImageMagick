using System.Buffers;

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
        return RenderMap(image, source, offsetX, offsetY, 24, (red, green, _, alpha, x, y) =>
        {
            double px = sx * (red - midpoint) / midpoint + cx + (distort ? 0 : x);
            double py = sy * (green - midpoint) / midpoint + cy + (distort ? 0 : y);
            PixelSampler.Sample s = PixelSampler.Interpolate(image, method, px, py);
            s.A = Quantum.Scale * s.A * alpha;
            return s;
        });
    }

    /// <summary>Blur: per-pixel elliptical Gaussian whose axes scale with the source's red and green channels.</summary>
    private static Image BlurByMap(Image image, Image source, int offsetX, int offsetY, string? args)
    {
        GeometryFlags f = Geometry.Parse(args, out GeometryInfo g);
        if ((f & GeometryFlags.Width) == 0) throw new MagickException($"invalid setting 'compose:args' '{args}'");
        double width = 2.0 * g.Rho, height = (f & GeometryFlags.Height) != 0 ? 2.0 * g.Sigma : width;
        // Not double.DegreesToRadians(): it rounds differently.
        double start = (f & GeometryFlags.X) != 0 ? Math.PI * g.Xi / 180.0 : 0.0;
        double range = (f & GeometryFlags.Y) != 0 ? Math.PI * g.Psi / 180.0 - Math.PI * g.Xi / 180.0 : 0.0;
        (double fixedSin, double fixedCos) = Math.SinCos(start);
        double[] weights = EllipticalSampler.GaussianTable(out double support);
        return RenderMap(image, source, offsetX, offsetY, 200, (red, green, blue, _, x, y) =>
        {
            (double sin, double cos) = Math.Abs(range) > Quantum.Epsilon
                ? Math.SinCos(Math.FusedMultiplyAdd(range * Quantum.Scale, blue, start)) : (fixedSin, fixedCos);
            EllipticalSampler sampler = new(image, weights, support, width * cos * Quantum.Scale * red,
                -height * sin * Quantum.Scale * green, width * sin * Quantum.Scale * red, height * cos * Quantum.Scale * green);
            return sampler.Resample(offsetX + x, offsetY + y);
        });
    }

    private delegate PixelSampler.Sample MapFunction(double red, double green, double blue, double alpha, int x, int y);

    private static Image RenderMap(Image image, Image source, int offsetX, int offsetY, long cost, MapFunction map)
    {
        Image result = image.CloneEmpty(source.Width, source.Height, clear: true);
        int ch = image.Channels, sc = source.Channels;
        bool color = source.ColorChannels >= 3 && image.ColorChannels > 1;
        int x0 = Math.Max(0, -offsetX), x1 = Math.Min(source.Width, image.Width - offsetX);
        int y0 = Math.Max(0, -offsetY), y1 = Math.Min(source.Height, image.Height - offsetY);
        RowParallel.ForRange(y1 - y0, source.Width * cost, (from, to) =>
        {
            for (int y = y0 + from; y < y0 + to; y++)
            {
                ReadOnlySpan<float> s = source.Row(y);
                Span<float> o = result.MutableRow(y);
                for (int x = x0; x < x1; x++)
                {
                    ReadOnlySpan<float> p = s.Slice(x * sc, sc);
                    double alpha = source.HasAlpha ? p[source.ColorChannels] : Quantum.Opaque;
                    PixelSampler.Sample r = color ? map(p[0], p[1], p[2], alpha, x, y) : map(p[0], p[0], p[0], alpha, x, y);
                    PixelSampler.Store(image, r, o.Slice(x * ch, ch));
                }
            }
        });
        return result;
    }

    /// <summary>
    /// ResamplePixelColor(): a weighted mean over an ellipse in the image, with the weights read from a table indexed by
    /// squared radius (the EWA method of resample.c). Whether a pixel on the rim counts is decided by the last bit, so the
    /// multiply-adds are fused exactly where gcc fuses them.
    /// </summary>
    private readonly struct EllipticalSampler
    {
        private const int TableSize = 1024;
        private readonly Image _image;
        private readonly double[] _weights;
        private readonly double _a, _b, _c, _uLimit, _vLimit, _uWidth, _slope;
        private readonly bool _limitReached;

        /// <summary>The Gaussian filter of resize.c with its default sigma of 1/2.</summary>
        public static double[] GaussianTable(out double support)
        {
            support = 2.0;
            double[] w = new double[TableSize];
            for (int q = 0; q < TableSize; q++) w[q] = Math.Exp(-2.0 * (q * support * support / TableSize));
            return w;
        }

        /// <summary>ScaleResampleFilter().</summary>
        public EllipticalSampler(Image image, double[] weights, double support, double dux, double duy, double dvx, double dvy)
        {
            this = default;
            _image = image;
            _weights = weights;
            (double major, double minor, double ux, double uy) = ClampAxes(dux, dvx, duy, dvy);
            double majorX = ux * major, majorY = uy * major, minorX = -uy * minor, minorY = ux * minor;
            double a = Fma(majorY, majorY, minorY * minorY), b = -2.0 * Fma(majorX, majorY, minorX * minorY);
            double c = Fma(majorX, majorX, minorX * minorX), f = major * minor;
            f = f * f * support * support;
            const double maximum = 1.79769313486231570e+308;
            double det = Fma(a, c, -(0.25 * b * b));
            _limitReached = !(4 * a * c - b * b <= maximum) || !(a > 0.0) || !(det > 0.0) || !(f <= maximum);
            if (_limitReached) return;
            _uLimit = Math.Sqrt(c * f / det);
            _vLimit = Math.Sqrt(a * f / det);
            _uWidth = Math.Sqrt(f / a);
            _slope = -b / (2.0 * a);
            _limitReached = !(_uWidth * _vLimit <= 4.0 * ((double)image.Width * image.Height));
            double scale = TableSize * Quantum.SafeReciprocal(f);
            (_a, _b, _c) = (a * scale, b * scale, c * scale);
        }

        public PixelSampler.Sample Resample(double u0, double v0)
        {
            if (OnlyConstant(u0, v0)) return PixelSampler.Interpolate(_image, InterpolateMethod.Integer, u0, v0);
            if (_limitReached)
            {
                return _image.Attributes.VirtualPixel switch
                {
                    VirtualPixelMethod.HorizontalTile or VirtualPixelMethod.VerticalTile
                        => PixelSampler.Interpolate(_image, InterpolateMethod.Integer, -1, -1),
                    // The original averages the whole image for tiled canvases; its edge rule is close to that.
                    _ => PixelSampler.Interpolate(_image, InterpolateMethod.Average, u0, v0),
                };
            }
            int v1 = (int)Math.Ceiling(v0 - _vLimit), v2 = (int)Math.Floor(v0 + _vLimit);
            double u1 = Fma(v1 - v0, _slope, u0) - _uWidth, ddq = 2 * _a;
            int uw = (int)(2.0 * _uWidth) + 1, ch = _image.Channels, colors = _image.ColorChannels;
            bool alpha = _image.HasAlpha;
            double r = 0, g = 0, b = 0, k = 0, m = 0, divisorColor = 0, divisorAlpha = 0;
            float[] rented = ArrayPool<float>.Shared.Rent(uw * ch);
            for (int v = v1; v <= v2; v++, u1 += _slope)
            {
                int start = (int)Math.Ceiling(u1);
                double du = start - u0, dv = v - v0;
                double q = Fma(Fma(_a, du, _b * dv), du, _c * dv * dv), dq = Fma(_a, 2.0 * du + 1, _b * dv);
                ReadOnlySpan<float> pixels;
                if ((uint)v < (uint)_image.Height && start >= 0 && start + uw <= _image.Width)
                    pixels = _image.Row(v).Slice(start * ch, uw * ch);
                else
                {
                    VirtualPixels.CopyRow(_image, start, v, uw, rented);
                    pixels = rented.AsSpan(0, uw * ch);
                }
                for (; pixels.Length >= ch; pixels = pixels[ch..], q += dq, dq += ddq)
                {
                    if (!(q > -1.0 && q < TableSize)) continue;
                    double w = _weights[(int)q];
                    divisorAlpha += w;
                    if (alpha)
                    {
                        m += w * pixels[colors];
                        w *= Quantum.Scale * pixels[colors];
                    }
                    r += w * pixels[0];
                    if (colors >= 3)
                    {
                        g += w * pixels[1];
                        b += w * pixels[2];
                        if (colors == 4) k += w * pixels[3];
                    }
                    divisorColor += w;
                }
            }
            ArrayPool<float>.Shared.Return(rented);
            if (divisorAlpha <= Quantum.Epsilon || divisorColor <= Quantum.Epsilon)
                return PixelSampler.Interpolate(_image, _image.Attributes.Interpolate, u0, v0);
            if (colors == 1) g = b = r;
            double n = 1.0 / divisorColor;
            return new PixelSampler.Sample
                { R = n * r, G = n * g, B = n * b, K = n * k, A = alpha ? m / divisorAlpha : Quantum.Opaque };
        }

        private static double Fma(double x, double y, double z) => Math.FusedMultiplyAdd(x, y, z);

        /// <summary>Whether the ellipse lies entirely where all virtual pixels are the same.</summary>
        private bool OnlyConstant(double u, double v)
        {
            double right = _image.Width - 1.0, bottom = _image.Height - 1.0;
            bool offX = u + _uLimit < 0.0 || u - _uLimit > right, offY = v + _vLimit < 0.0 || v - _vLimit > bottom;
            return _image.Attributes.VirtualPixel switch
            {
                VirtualPixelMethod.Background or VirtualPixelMethod.Transparent or VirtualPixelMethod.Black
                    or VirtualPixelMethod.Gray or VirtualPixelMethod.White or VirtualPixelMethod.Mask
                    => _limitReached || offX || offY,
                VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge => offX && offY,
                VirtualPixelMethod.HorizontalTile => offY,
                VirtualPixelMethod.VerticalTile => offX,
                _ => false,
            };
        }

        /// <summary>ClampUpAxes(): major and minor axis lengths of at least 1, and the major direction.</summary>
        private static (double Major, double Minor, double X, double Y) ClampAxes(double a, double c, double b, double d)
        {
            double n11 = Fma(a, a, b * b), n12 = Fma(a, c, b * d), n22 = Fma(c, c, d * d);
            double twice = 2.0 * Fma(a, d, -(b * c)), frobenius = n11 + n22;
            double discriminant = (frobenius + twice) * (frobenius - twice);
            double root = Math.Sqrt(discriminant > 0.0 ? discriminant : 0.0);
            double s1 = 0.5 * (frobenius + root), s2 = 0.5 * (frobenius - root), d1 = s1 - n11, d2 = s1 - n22;
            bool first = d1 * d1 >= d2 * d2;
            double u = first ? n12 : d2, v = first ? d1 : n12, norm = Math.Sqrt(Fma(n12, n12, first ? d1 * d1 : d2 * d2));
            (u, v) = norm > 0.0 ? (u / norm, v / norm) : (1.0, 0.0);
            return (s1 <= 1.0 ? 1.0 : Math.Sqrt(s1), s2 <= 1.0 ? 1.0 : Math.Sqrt(s2), u, v);
        }
    }
}
