namespace MagickSharp.Operators;

/// <summary>Port of MagickCore/distort.c.</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterDistort(OperatorTable table)
    {
        table.Each("-distort", 2, static (image, args) => Run(image, args, bestFit: false));
        table.Each("+distort", 2, static (image, args) => Run(image, args, bestFit: true));
        table.Each("-sparse-color", 2, static (image, args)
            => SparseColor.Apply(image, OptionParser.Enum<SparseColorMethod>(args[0]), args[1]));

        static void Run(Image image, OperatorArguments args, bool bestFit)
        {
            DistortMethod method = args[0].Replace("-", "").ToLowerInvariant() switch
            {
                "srt" => DistortMethod.ScaleRotateTranslate,
                "bilinear" => DistortMethod.BilinearForward,
                _ => OptionParser.Enum<DistortMethod>(args[0]),
            };
            if (method == DistortMethod.Resize)
            {
                ImageGeometry.ParseRegion(image, args[1], out Rect r);
                Distort.ResizeTo(image, r.Width, r.Height);
                return;
            }
            double[] numbers = OptionParser.Numbers(args[1]);
            if (numbers.Length == 0) throw new MagickException("invalid number list for -distort");
            Distort.Apply(image, method, numbers, bestFit);
        }
    }
}

/// <summary>DistortImage() and friends: output pixels looked up through a reverse mapping, with area resampling.</summary>
public static class Distort
{
    /// <summary>
    /// Distorts in place. The artifacts "distort:viewport" and "distort:scale" choose the part and magnification to render;
    /// pixels where the mapping has no source get the matte colour.
    /// </summary>
    /// <param name="bestFit">Size the canvas, and set its page offset, to contain the whole result.</param>
    public static void Apply(Image image, DistortMethod method, ReadOnlySpan<double> arguments, bool bestFit)
    {
        if (method == DistortMethod.Resize)
        {
            if (arguments.Length != 2) throw new MagickException("invalid argument Resize : 'Invalid number of args: 2 only'");
            ResizeTo(image, (int)arguments[0], (int)arguments[1]);
            return;
        }
        double[] a = arguments.ToArray();
        double offsetX = 0, offsetY = 0;
        if (bestFit && method is not (DistortMethod.Arc or DistortMethod.Barrel or DistortMethod.BarrelInverse))
            (offsetX, offsetY) = (image.Attributes.Page.X, image.Attributes.Page.Y);
        double[] c = DistortCoefficients.Create(image, offsetX, offsetY, ref method, a, 0);
        Rect canvas = new(0, 0, image.Width, image.Height);
        if ((bestFit || method == DistortMethod.Arc) && !Fit(image, method, a.Length, c, ref canvas)) offsetX = offsetY = 0;

        Dictionary<string, string> artifacts = image.Attributes.Artifacts;
        if (artifacts.TryGetValue("distort:viewport", out string? viewport)) Geometry.ParseRect(viewport, ref canvas);
        double scaling = 1.0;
        if (artifacts.TryGetValue("distort:scale", out string? text))
        {
            scaling = Math.Abs(OptionParser.Number(text));
            if (!(scaling >= 0.1) || !double.IsFinite(scaling)) throw new MagickException("invalid argument distort:scale");
            canvas = new((int)(scaling * canvas.X + 0.5), (int)(scaling * canvas.Y + 0.5),
                (int)(scaling * canvas.Width + 0.5), (int)(scaling * canvas.Height + 0.5));
            scaling = 1 / scaling;
        }
        // CloneImage() takes a missing side as "the same size".
        if (canvas.Width <= 0 || canvas.Height <= 0) canvas = canvas with { Width = image.Width, Height = image.Height };

        PixelColor background = image.Attributes.Background;
        Colorspace space = image.IsGray && !background.IsGray ? Colorspace.sRGB : image.Colorspace;
        bool hasAlpha = image.HasAlpha || background.HasAlpha || image.Attributes.MatteColor.HasAlpha;
        Image result = Transform.NewCanvas(image, canvas.Width, canvas.Height, space, hasAlpha);
        // Resampling yields colours; the original leaves the meta channels of the new image empty.
        result.SetMetaChannels(image.MetaChannels);
        PixelColor invalid = ColorspaceTransform.Conform(image.Attributes.MatteColor, space, image);
        if (!invalid.HasAlpha) invalid = invalid with { Alpha = Quantum.Opaque };
        ReverseMap map = new(image, result, method, c, a, canvas, offsetX, offsetY, scaling, invalid);
        using (ResampleFilter filter = new(image))
            RowParallel.ForRange(result.Height, 60L * result.Width, (from, to) =>
            {
                using ResampleFilter own = filter.Clone();
                for (int y = from; y < to; y++) map.Row(y, own);
            });
        Transform.Adopt(image, result);
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Colormap = null;
        image.Attributes.Page = image.Attributes.Page with { X = canvas.X, Y = canvas.Y };
    }

    /// <summary>
    /// Finds the canvas that holds the whole result, adjusting coefficients that depend on it. False when the method has no
    /// such canvas; the caller then ignores the page offset.
    /// </summary>
    private static bool Fit(Image image, DistortMethod method, int count, double[] c, ref Rect canvas)
    {
        double left = image.Attributes.Page.X, top = image.Attributes.Page.Y, right = left + image.Width, bottom = top + image.Height;
        Bounds b = new();
        switch (method)
        {
            case DistortMethod.Affine:
            {
                double[] f = DistortCoefficients.InvertAffine(c);
                foreach ((double x, double y) in new[] { (left, top), (right, top), (left, bottom), (right, bottom) })
                    b.Add(ResampleFilter.Dot(f[0], x, f[1], y) + f[2], ResampleFilter.Dot(f[3], x, f[4], y) + f[5]);
                break;
            }
            case DistortMethod.Perspective:
            {
                double[] f = DistortCoefficients.InvertPerspective(c);
                foreach ((double x, double y) in new[] { (left, top), (right, top), (left, bottom), (right, bottom) })
                {
                    double scale = Quantum.SafeReciprocal(ResampleFilter.Dot(f[6], x, f[7], y) + 1.0);
                    b.Add(scale * (ResampleFilter.Dot(f[0], x, f[1], y) + f[2]), scale * (ResampleFilter.Dot(f[3], x, f[4], y) + f[5]));
                }
                break;
            }
            case DistortMethod.Arc:
            {
                double inner = c[2] - c[3], first = c[0] - c[1] / 2, last = c[0] + c[1] / 2;
                foreach (double angle in new[] { first, last })
                    foreach (double radius in new[] { c[2], inner })
                        b.Add(radius * Math.Cos(angle), radius * Math.Sin(angle));
                // The arc bulges beyond its corners where it crosses an axis.
                double outer = Math.Max(c[2], inner);
                bool full = c[1] >= 2 * Math.PI;
                double a = full ? 0.0 : Math.Ceiling(first / (Math.PI / 2)) * (Math.PI / 2);
                for (int n = 0; n < 4 && (full || a < last); n++, a += Math.PI / 2) b.Add(outer * Math.Cos(a), outer * Math.Sin(a));
                c[1] = 2 * Math.PI * image.Width / c[1];
                c[3] = image.Height * Quantum.SafeReciprocal(c[3]);
                break;
            }
            case DistortMethod.Polar:
                if (count < 2) c[2] = c[3] = 0.0;
                b.Add(c[2] - c[0], c[3] - c[0]);
                b.Add(c[2] + c[0], c[3] + c[0]);
                c[7] = image.Height / (c[0] - c[1]);
                break;
            case DistortMethod.DePolar:
                canvas = new(0, 0, (int)Math.Ceiling((c[0] - c[1]) * Math.Abs(c[5] - c[4]) * 0.5), (int)Math.Ceiling(c[0] - c[1]));
                c[6] = (c[5] - c[4]) * Quantum.SafeReciprocal(canvas.Width);
                c[7] = (c[0] - c[1]) * Quantum.SafeReciprocal(canvas.Height);
                return true;
            case DistortMethod.Cylinder2Plane or DistortMethod.Plane2Cylinder:
                canvas = method == DistortMethod.Cylinder2Plane
                    ? new(0, 0, (int)Math.Ceiling(2.0 * c[1] * Math.Tan(c[0] / 2.0)), (int)Math.Ceiling(image.Height / Math.Cos(c[0] / 2.0)))
                    : new(0, 0, (int)Math.Ceiling(c[0] * c[1]), image.Height);
                (c[4], c[5]) = (canvas.Width / 2.0, canvas.Height / 2.0);
                return true;
            default: return false;
        }
        double originX = Math.Floor(b.MinX - 0.5), originY = Math.Floor(b.MinY - 0.5);
        canvas = new((int)originX, (int)originY, (int)Math.Ceiling(b.MaxX - originX + 0.5), (int)Math.Ceiling(b.MaxY - originY + 0.5));
        return true;
    }

    private struct Bounds()
    {
        public double MinX = double.PositiveInfinity, MinY = double.PositiveInfinity;
        public double MaxX = double.NegativeInfinity, MaxY = double.NegativeInfinity;

        public void Add(double x, double y)
        {
            (MinX, MaxX) = (Math.Min(MinX, x), Math.Max(MaxX, x));
            (MinY, MaxY) = (Math.Min(MinY, y), Math.Max(MaxY, y));
        }
    }

    /// <summary>
    /// DistortResizeImage(): resizes by elliptical resampling, with nothing outside the image and alpha filtered apart from
    /// the colours.
    /// </summary>
    public static void ResizeTo(Image image, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        double[] corners = [0, 0, 0, 0, image.Width, 0, width, 0, 0, image.Height, 0, height];
        ImageAttributes saved = image.Attributes;
        VirtualPixelMethod outside = saved.VirtualPixel;
        using Image original = image.Clone();
        Image? alpha = null;
        // Otherwise the detour over gray of the original's alpha is visible.
        bool plain = (saved.ChannelMask & ChannelMask.RGBA) == ChannelMask.RGBA && saved.Intensity == PixelIntensity.Undefined;
        if (image.HasAlpha && !plain)
        {
            alpha = image.Clone();
            AlphaChannel.Apply(alpha, AlphaChannelOption.Extract);
            AlphaChannel.Apply(alpha, AlphaChannelOption.Opaque);
            Stretch(alpha);
            alpha.RemoveAlphaChannel();
        }
        else if (image.HasAlpha)
        {
            alpha = image.CloneEmpty(image.Width, image.Height, Colorspace.Gray, hasAlpha: true);
            Span<float> d = alpha.MutablePixels;
            ReadOnlySpan<float> s = image.Pixels;
            for (int i = image.AlphaIndex, o = 0; i < s.Length; i += image.Channels, o += 2) (d[o], d[o + 1]) = (s[i], Quantum.Opaque);
            alpha.Attributes.Background = new(0, 0, 0);
            Stretch(alpha);
        }
        else image.AddAlpha();
        Stretch(image);
        if (alpha is null) image.RemoveAlphaChannel();
        else if (!plain)
        {
            image.RemoveAlphaChannel();
            Compositor.Composite(image, alpha, ComposeOperator.CopyAlpha, clipToSelf: true, 0, 0);
            alpha.Dispose();
        }
        else
        {
            Span<float> d = image.MutablePixels;
            ReadOnlySpan<float> s = alpha.Pixels;
            for (int i = image.AlphaIndex, o = 0; i < d.Length; i += image.Channels, o += alpha.Channels) d[i] = s[o];
            // The original composites the alpha in, which clamps every channel.
            foreach (ref float v in d) v = Quantum.ClampPixel(v);
            alpha.Dispose();
        }
        image.Attributes.VirtualPixel = outside;
        if (!Transform.Crop(image, new Rect(0, 0, width, height)))
        {
            // A "distort:viewport" can leave nothing within the new size: the operator then does nothing.
            Transform.Adopt(image, original);
            return;
        }
        image.Attributes.Page = image.Attributes.Page with { Width = 0, Height = 0 };

        void Stretch(Image x)
        {
            x.Attributes.Page = default;
            x.Attributes.VirtualPixel = VirtualPixelMethod.Transparent;
            Apply(x, DistortMethod.Affine, corners, bestFit: true);
        }
    }

    /// <summary>The source position, and the area to sample there, for every output pixel.</summary>
    private sealed class ReverseMap(Image image, Image result, DistortMethod method, double[] c, double[] a, Rect canvas,
        double offsetX, double offsetY, double scaling, PixelColor invalid)
    {
        public void Row(int row, ResampleFilter filter)
        {
            Span<float> output = result.MutableRow(row);
            int channels = result.Channels, colors = result.ColorChannels;
            Span<double> pixel = stackalloc double[5], bad = stackalloc double[4];
            (bad[0], bad[1], bad[2], bad[3]) = (invalid.Red, invalid.Green, invalid.Blue, invalid.Black);
            // The original writes red, green and blue in turn, all into the gray channel.
            if (result.IsGray) bad[0] = invalid.Blue;
            if (method == DistortMethod.Affine) Area(filter, c[0], c[1], c[3], c[4]);
            filter.Blends = result.HasAlpha;
            for (int i = 0; i < result.Width; i++)
            {
                double validity = Map(i, row, filter, out double x, out double y), alpha = invalid.Alpha;
                Span<float> q = output.Slice(i * channels, channels);
                ReadOnlySpan<double> color = bad;
                if (validity > 0.0)
                {
                    alpha = filter.SampleColor(x - (offsetX + 0.5), y - (offsetY + 0.5), pixel, colors);
                    if (validity < 1.0) alpha = BlendInvalid(pixel[..colors], alpha, bad, validity);
                    if (!filter.Blends) alpha = Quantum.Opaque;
                    color = pixel;
                }
                for (int k = 0; k < colors; k++) q[k] = Quantum.FromDouble(color[k]);
                if (result.HasAlpha) q[colors] = Quantum.FromDouble(alpha);
            }
        }

        private void Area(ResampleFilter filter, double dux, double duy, double dvx, double dvy)
            => filter.Scale(scaling * dux, scaling * duy, scaling * dvx, scaling * dvy);

        /// <summary>CompositePixelInfoBlend() with the colour for invalid pixels, to antialias a horizon.</summary>
        private double BlendInvalid(Span<double> pixel, double alpha, ReadOnlySpan<double> bad, double validity)
        {
            double sa = Quantum.Scale * (validity * alpha), da = Quantum.Scale * ((1.0 - validity) * invalid.Alpha);
            double gamma = Math.Clamp(sa + da, 0.0, 1.0), scale = Quantum.SafeReciprocal(gamma);
            for (int k = 0; k < pixel.Length; k++) pixel[k] = scale * (sa * pixel[k] + da * bad[k]);
            return Quantum.Range * gamma;
        }

        /// <summary>Returns how valid the output pixel is, from 0 (no source) to 1.</summary>
        private double Map(int column, int row, ResampleFilter filter, out double x, out double y)
        {
            double dx = (canvas.X + (double)column + 0.5) * scaling, dy = (canvas.Y + (double)row + 0.5) * scaling;
            double validity = 1.0;
            ReadOnlySpan<double> k = c;
            x = dx;
            y = dy;
            switch (method)
            {
                case DistortMethod.Affine:
                    x = ResampleFilter.Dot(k[0], dx, k[1], dy) + k[2];
                    y = ResampleFilter.Dot(k[3], dx, k[4], dy) + k[5];
                    break;
                case DistortMethod.Perspective:
                {
                    double p = ResampleFilter.Dot(k[0], dx, k[1], dy) + k[2], n = ResampleFilter.Dot(k[3], dx, k[4], dy) + k[5];
                    double r = ResampleFilter.Dot(k[6], dx, k[7], dy) + 1.0;
                    validity = r * k[8] < 0.0 ? 0.0 : 1.0;
                    double steepest = Math.Max(Math.Abs(k[6]), Math.Abs(k[7])) * scaling;
                    if (Math.Abs(r) * 2 < steepest) validity = 0.5 + k[8] * r / steepest;
                    if (!(validity > 0.0)) break;
                    double scale = Quantum.SafeReciprocal(r);
                    x = p * scale;
                    y = n * scale;
                    scale *= scale;
                    Area(filter, (r * k[0] - p * k[6]) * scale, (r * k[1] - p * k[7]) * scale,
                        (r * k[3] - n * k[6]) * scale, (r * k[4] - n * k[7]) * scale);
                    break;
                }
                case DistortMethod.BilinearReverse:
                    x = k[0] * dx + k[1] * dy + k[2] * dx * dy + k[3];
                    y = k[4] * dx + k[5] * dy + k[6] * dx * dy + k[7];
                    Area(filter, k[0] + k[2] * dy, k[1] + k[2] * dx, k[4] + k[6] * dy, k[5] + k[6] * dx);
                    break;
                case DistortMethod.BilinearForward: validity = SolveBilinear(k, dx - k[3], dy - k[7], ref x, ref y); break;
                case DistortMethod.Polynomial:
                {
                    int terms = (int)k[1];
                    double ux = 0, uy = 0, vx = 0, vy = 0;
                    x = y = 0;
                    for (int t = 0; t < terms; t++)
                    {
                        double u = k[2 + t], v = k[2 + t + terms], f = DistortCoefficients.Basis(t, dx, dy);
                        double fx = DistortCoefficients.BasisDx(t, dx, dy), fy = DistortCoefficients.BasisDy(t, dx, dy);
                        x = Math.FusedMultiplyAdd(f, u, x);
                        ux = Math.FusedMultiplyAdd(fx, u, ux);
                        uy = Math.FusedMultiplyAdd(fy, u, uy);
                        y = Math.FusedMultiplyAdd(f, v, y);
                        vx = Math.FusedMultiplyAdd(fx, v, vx);
                        vy = Math.FusedMultiplyAdd(fy, v, vy);
                    }
                    Area(filter, ux, uy, vx, vy);
                    break;
                }
                case DistortMethod.Arc:
                {
                    x = (Math.Atan2(dy, dx) - k[0]) / (2 * Math.PI);
                    x -= DistortCoefficients.Round(x);
                    y = Hypotenuse(dx, dy);
                    Area(filter, y > Quantum.Epsilon ? k[1] / (2 * Math.PI * y) : result.Width * 2.0, 0, 0, k[3]);
                    x = Math.FusedMultiplyAdd(x, k[1], k[4]) + 0.5;
                    y = (k[2] - y) * k[3];
                    break;
                }
                case DistortMethod.Polar:
                {
                    dx -= k[2];
                    dy -= k[3];
                    x = (Math.Atan2(dx, dy) - (k[4] + k[5]) / 2) / (2 * Math.PI);
                    x -= DistortCoefficients.Round(x);
                    x *= 2 * Math.PI;
                    y = Hypotenuse(dx, dy);
                    Area(filter, y > Quantum.Epsilon ? k[6] / y : result.Width * 2.0, 0, 0, k[7]);
                    x = Math.FusedMultiplyAdd(x, k[6], image.Width / 2.0) + offsetX;
                    y = Math.FusedMultiplyAdd(y - k[1], k[7], offsetY);
                    break;
                }
                case DistortMethod.DePolar:
                {
                    double angle = Math.FusedMultiplyAdd((column + 0.5) * scaling, k[6], k[4]);
                    double radius = Math.FusedMultiplyAdd((row + 0.5) * scaling, k[7], k[1]);
                    x = Math.FusedMultiplyAdd(radius, Math.Sin(angle), k[2]);
                    y = Math.FusedMultiplyAdd(radius, Math.Cos(angle), k[3]);
                    break;
                }
                case DistortMethod.Cylinder2Plane:
                {
                    dx = (dx - k[4]) / k[1];
                    dy -= k[5];
                    double angle = Math.Atan(dx), cosine = Math.Cos(angle);
                    x = k[1] * angle;
                    y = dy * cosine;
                    Area(filter, 1.0 / (1.0 + dx * dx), 0.0, -dx * y * cosine * cosine / k[1], cosine);
                    x += k[2];
                    y += k[3];
                    break;
                }
                case DistortMethod.Plane2Cylinder:
                {
                    dx -= k[4];
                    dy -= k[5];
                    validity = (k[1] * (Math.PI / 2) - Math.Abs(dx)) / scaling + 0.5;
                    if (validity > 0.0)
                    {
                        dx /= k[1];
                        double secant = Quantum.SafeReciprocal(Math.Cos(dx)), tangent = Math.Tan(dx);
                        x = k[1] * tangent;
                        y = dy * secant;
                        Area(filter, secant * secant, 0.0, y * tangent / k[1], secant);
                    }
                    x += k[2];
                    y += k[3];
                    break;
                }
                case DistortMethod.Barrel or DistortMethod.BarrelInverse: MapBarrel(k, dx - k[8], dy - k[9], filter, ref x, ref y); break;
                case DistortMethod.Shepards: MapShepards(dx, dy, out x, out y); break;
            }
            return validity;
        }

        /// <summary>hypot() as glibc computes it: a square root and one correction step.</summary>
        private static double Hypotenuse(double x, double y)
        {
            (x, y) = (Math.Abs(x), Math.Abs(y));
            if (x < y) (x, y) = (y, x);
            double h = Math.Sqrt(x * x + y * y), t, u;
            if (h == 0.0 || !double.IsFinite(h)) return h;
            if (h <= 2.0 * y)
            {
                double d = h - y;
                t = x * (2.0 * d - x);
                u = (d - 2.0 * (x - y)) * d;
            }
            else
            {
                double d = h - x;
                t = 2.0 * d * (x - 2.0 * y);
                u = (4.0 * d - y) * y + d * d;
            }
            return h - (t + u) / (2.0 * h);
        }

        private static double SolveBilinear(ReadOnlySpan<double> k, double dx, double dy, ref double x, ref double y)
        {
            double b = k[6] * dx - k[2] * dy + k[8], e = k[4] * dx - k[0] * dy;
            if (Math.Abs(k[9]) < Quantum.Epsilon)
            {
                if (Math.Abs(b) < Quantum.Epsilon) return 0.0;
                y = -e / b;
            }
            else
            {
                e = b * b - 2 * k[9] * e;
                if (e < 0.0) return 0.0;
                y = (-b + Math.Sqrt(e)) / k[9];
            }
            double d = k[0] + k[2] * y;
            if (Math.Abs(d) >= Quantum.Epsilon)
            {
                x = (dx - k[1] * y) / d;
                return 1.0;
            }
            d = k[4] + k[6] * y;
            if (Math.Abs(d) < Quantum.Epsilon) return 0.0;
            x = (dy - k[5] * y) / d;
            return 1.0;
        }

        private void MapBarrel(ReadOnlySpan<double> k, double dx, double dy, ResampleFilter filter, ref double x, ref double y)
        {
            bool inverse = method == DistortMethod.BarrelInverse;
            double r = Math.Sqrt(ResampleFilter.Dot(dx, dx, dy, dy));
            if (!(r > Quantum.Epsilon))
            {
                if (inverse) Area(filter, Quantum.SafeReciprocal(k[3]), 0, 0, Quantum.SafeReciprocal(k[7]));
                else Area(filter, k[3], 0, 0, k[7]);
                return;
            }
            double fx = ((k[0] * r + k[1]) * r + k[2]) * r + k[3], fy = ((k[4] * r + k[5]) * r + k[6]) * r + k[7];
            double gx = ((3 * k[0] * r + 2 * k[1]) * r + k[2]) / r, gy = ((3 * k[4] * r + 2 * k[5]) * r + k[6]) / r;
            if (inverse)
            {
                fx = Quantum.SafeReciprocal(fx);
                fy = Quantum.SafeReciprocal(fy);
                gx *= -fx * fx;
                gy *= -fy * fy;
            }
            x = dx * fx + k[8];
            y = dy * fy + k[9];
            Area(filter, gx * dx * dx + fx, gx * dx * dy, gy * dx * dy, gy * dy * dy + fy);
        }

        /// <summary>Moves every point by the displacements of the control points, weighted by inverse distance.</summary>
        private void MapShepards(double dx, double dy, out double x, out double y)
        {
            double nearest = double.MaxValue, sum = 0, power = c[0];
            for (int i = 0; i + 4 <= a.Length; i += 4)
                nearest = Math.Min(nearest, (dx - a[i + 2]) * (dx - a[i + 2]) + (dy - a[i + 3]) * (dy - a[i + 3]));
            nearest = Math.Max(nearest, 1.0);
            x = y = 0;
            for (int i = 0; i + 4 <= a.Length; i += 4)
            {
                double w = nearest / Math.Max((dx - a[i + 2]) * (dx - a[i + 2]) + (dy - a[i + 3]) * (dy - a[i + 3]), 1.0);
                if (power != 1.0) w = Math.Pow(w, power);
                x += (a[i] - a[i + 2]) * w;
                y += (a[i + 1] - a[i + 3]) * w;
                sum += w;
            }
            if (sum > 0.0) (x, y) = (x / sum, y / sum);
            x += dx;
            y += dy;
        }
    }
}
