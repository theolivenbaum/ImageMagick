using MagickSharp.Coders;

namespace MagickSharp.Operators.Drawing;

/// <summary>The image primitive: reads a file and draws it through the current transform (DrawAffineImage).</summary>
internal static class ImagePainter
{
    public static void Draw(DrawSurface surface, DrawInfo info, PointD at, PointD size, string file)
    {
        if (file.Length == 0) throw new MagickException("image primitive without a file name");
        if (file.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            throw new MagickException("inline images are not supported in the image primitive");
        Image image = surface.Image;
        Image source = LoadPattern(file);
        PipelineContext context = new() { Images = [source] };
        int w = PrimitivePainter.Round(size.X), h = PrimitivePainter.Round(size.Y);
        if ((w != 0 && w != source.Width) || (h != 0 && h != source.Height))
        {
            double area = Math.Abs(size.X) * Math.Abs(size.Y);
            if (!double.IsFinite(area) || area > Math.Max((double)image.Width * image.Height, 67108864.0))
                throw new MagickException($"width or height exceeds limit `{file}'");
            source.Attributes.Filter = image.Attributes.Filter;
            Apply(context, "-resize", $"{MvgReader.FormatG(size.X)}x{MvgReader.FormatG(size.Y)}!");
            source = context.Images[0];
        }
        source.AddAlpha();
        Rect r = new(PrimitivePainter.Round(at.X), PrimitivePainter.Round(at.Y), source.Width, source.Height);
        Geometry.AdjustForGravity(image.Width, image.Height, info.Gravity, ref r);
        source.Attributes.Interpolate = image.Attributes.Interpolate;
        if (info.Compose.ToLowerInvariant() is not ("over" or "srcover" or "src-over"))
        {
            // Other operators belong to the compositing code; geometry carries the offset.
            context.Images = [image, source];
            context.Settings.Compose = info.Compose;
            context.Settings.Options["geometry"] = $"{r.X:+0;-0}{r.Y:+0;-0}";
            Apply(context, "-composite");
            if (!ReferenceEquals(context.Images[0], image)) image.ReplacePixels(context.Images[0].Clone());
            surface.Opaque = false;
            image.AddAlpha();
            return;
        }
        Affine(surface, source, info.Affine with { Tx = r.X, Ty = r.Y });
        source.Dispose();
    }

    internal static Image LoadPattern(string file) => ImageFile.ReadFile(file)[0];

    private static void Apply(PipelineContext context, string name, params string[] values)
    {
        if (!OperatorTable.Default.TryGet(name, out OperatorTable.Entry entry))
            throw new NotSupportedException($"the image primitive needs {name}, which is not ported yet");
        entry.Run(context, new OperatorArguments(name, values, context.Settings));
    }

    private static void Affine(DrawSurface surface, Image source, Affine affine)
    {
        Image image = surface.Image;
        InterpolateMethod method = source.Attributes.Interpolate;
        if (method is not (InterpolateMethod.Undefined or InterpolateMethod.Bilinear or InterpolateMethod.Nearest))
            throw new NotSupportedException($"interpolation {method} is not supported by the image primitive");
        double x1 = double.PositiveInfinity, y1 = x1, x2 = double.NegativeInfinity, y2 = x2;
        for (int i = 0; i < 4; i++)
        {
            PointD c = affine.Transform(new(i is 1 or 2 ? source.Width : 0, i >= 2 ? source.Height : 0));
            (x1, x2) = (Math.Min(x1, c.X), Math.Max(x2, c.X));
            (y1, y2) = (Math.Min(y1, c.Y), Math.Max(y2, c.Y));
        }
        Affine inverse = affine.Inverse();
        int start = PrimitivePainter.Round(Math.Max(y1, 0.0)), stop = (int)Math.Floor(Math.Min(y2, image.Height - 1.0) + 0.5);
        if (stop < start) return;
        int channels = image.Channels;
        RowParallel.ForRange(stop - start + 1, image.Stride * 8L, (from, to) =>
        {
            Span<float> tap = stackalloc float[5];
            Span<double> sums = stackalloc double[4];
            for (int y = start + from; y < start + to; y++)
            {
                if (!Edge(source, inverse, y, x1, x2, out double left, out double right)) continue;
                left = Math.Max(left, 0.0);
                right = Math.Min(right, image.Width - 1.0);
                int a = PrimitivePainter.Round(left), b = (int)Math.Floor(right + 0.5);
                if (b < a) continue;
                Span<float> row = image.MutableRow(y).Slice(a * channels, (b - a + 1) * channels);
                float[]? old = surface.Masked ? row.ToArray() : null;
                for (int x = a; x <= b; x++)
                {
                    PointD p = new(x * inverse.Sx + y * inverse.Ry + inverse.Tx, x * inverse.Rx + y * inverse.Sy + inverse.Ty);
                    PixelColor c = method == InterpolateMethod.Nearest
                        ? Tap(source, (int)Math.Floor(p.X + 0.5), (int)Math.Floor(p.Y + 0.5), tap) : Bilinear(source, p, tap, sums);
                    // On a gray image all three samples share one slot, and MagickCore writes blue last.
                    if (image.IsGray) c = c with { Red = c.Blue };
                    DrawSurface.CompositeOver(row.Slice((x - a) * channels, channels), surface.Samples(c), c.Alpha);
                }
                if (old is not null) surface.ApplyMasks(old, row, a, y);
            }
        });
    }

    /// <summary>AffineEdge(): the part of a row that maps into the source.</summary>
    private static bool Edge(Image source, in Affine m, double y, double x1, double x2, out double left, out double right)
    {
        (left, right) = (x1, x2);
        return Clip(m.Sx, m.Ry * y + m.Tx, source.Width, ref left, ref right)
            && Clip(m.Rx, m.Sy * y + m.Ty, source.Height, ref left, ref right) && right >= left;

        static bool Clip(double scale, double z, int size, ref double left, ref double right)
        {
            if (Math.Abs(scale) < Quantum.Epsilon) return z >= 0.0 && Math.Floor(z + 0.5) < size;
            double a = -z / scale, b = (-z + size) / scale;
            if (scale < 0) (a, b) = (b, a);
            if (a > left) left = a;
            if (b < right) right = b;
            return true;
        }
    }

    private static PixelColor Tap(Image source, int x, int y, Span<float> tap)
    {
        VirtualPixels.CopyPixel(source, x, y, tap);
        int a = source.AlphaIndex;
        return a == 1 ? new(tap[0], tap[0], tap[0], tap[1]) : new(tap[0], tap[1], tap[2], tap[a], a == 4 ? tap[3] : 0);
    }

    private static PixelColor Bilinear(Image source, PointD p, Span<float> tap, Span<double> sums)
    {
        double fx = Math.Floor(p.X), fy = Math.Floor(p.Y), dx = p.X - fx, dy = p.Y - fy;
        int x = (int)fx, y = (int)fy;
        double gamma = 0, alpha = 0;
        sums.Clear();
        for (int i = 0; i < 4; i++)
        {
            double w = ((i & 1) != 0 ? dx : 1.0 - dx) * (i >= 2 ? dy : 1.0 - dy);
            PixelColor c = Tap(source, x + (i & 1), y + (i >> 1), tap);
            double a = Quantum.Scale * c.Alpha;
            gamma += w * a;
            alpha += w * c.Alpha;
            sums[0] += w * a * c.Red;
            sums[1] += w * a * c.Green;
            sums[2] += w * a * c.Blue;
            sums[3] += w * a * c.Black;
        }
        gamma = Quantum.SafeReciprocal(gamma);
        return new(gamma * sums[0], gamma * sums[1], gamma * sums[2], alpha, gamma * sums[3]);
    }
}
