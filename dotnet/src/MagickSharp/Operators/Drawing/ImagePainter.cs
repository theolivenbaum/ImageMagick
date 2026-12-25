using System.Runtime.Intrinsics;
using MagickSharp.Coders;

namespace MagickSharp.Operators.Drawing;

/// <summary>The image primitive: reads a file and draws it through the current transform (DrawAffineImage).</summary>
internal static class ImagePainter
{
    public static void Draw(DrawSurface surface, DrawInfo info, PointD at, PointD size, string file)
    {
        if (file.Length == 0) throw new MagickException("image primitive without a file name");
        Image image = surface.Image;
        bool inline = file.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        if (info.Untrusted && !inline) throw new MagickException($"external references are not allowed `{file}'");
        if (!inline && !file.Contains(':') && !file.EndsWith(']') && !File.Exists(file)) throw new MagickException($"unable to open file `{file}'");
        Image source = inline ? Coders.Formats.InlineCoder.Decode(file, new())[0] : ImageFile.ReadFile(file)[0];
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
            // Other operators belong to the compositing code; -geometry stores the offset.
            context.Images = [source];
            Apply(context, "-geometry", $"{r.X:+0;-0;+0}{r.Y:+0;-0;+0}");
            image.Settle();
            context.Images = [image, source];
            context.Settings.Compose = info.Compose;
            Apply(context, "-composite");
            if (!ReferenceEquals(context.Images[0], image)) image.ReplacePixels(context.Images[0].Clone());
            surface.Opaque = false;
            image.AddAlpha();
            return;
        }
        Affine(surface, source, info.Affine with { Tx = r.X, Ty = r.Y });
        source.Dispose();
    }

    /// <summary>Reads the tile image of a -tile, -fill or -stroke setting, if any, rolled by its -tile-offset.</summary>
    internal static Image? LoadPattern(MagickSettings settings, string key)
    {
        if (settings.Option(key) is not { } file) return null;
        Image tile = ImageFile.ReadFile(file, settings)[0];
        Rect offset = default;
        Geometry.ParseRect(settings.Option(key + "-offset"), ref offset);
        int dx = Modulo(offset.X, tile.Width), dy = Modulo(offset.Y, tile.Height);
        if ((dx | dy) == 0) return tile;
        Image rolled = tile.CloneEmpty(tile.Width, tile.Height);
        int split = dx * tile.Channels;
        for (int y = 0; y < tile.Height; y++)
        {
            ReadOnlySpan<float> from = tile.Row((y + dy) % tile.Height);
            Span<float> to = rolled.MutableRow(y);
            from[split..].CopyTo(to);
            from[..split].CopyTo(to[(from.Length - split)..]);
        }
        tile.Dispose();
        return rolled;

        static int Modulo(int v, int n) => (v % n + n) % n;
    }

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
                    PointD p = inverse.Transform(new(x, y));
                    PixelColor c = method switch
                    {
                        InterpolateMethod.Nearest => Tap(source, (int)Math.Floor(p.X + 0.5), (int)Math.Floor(p.Y + 0.5), tap),
                        InterpolateMethod.Undefined or InterpolateMethod.Bilinear => Bilinear(source, p, tap),
                        _ => Other(source, method, p),
                    };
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
        if (!Clip(m.Sx, Math.FusedMultiplyAdd(m.Ry, y, m.Tx), source.Width, ref left, ref right)) return false;
        // As in MagickCore, a row just outside an unrotated source is drawn from the edge pixels, not skipped.
        if (!Clip(m.Rx, Math.FusedMultiplyAdd(m.Sy, y, m.Ty), source.Height, ref left, ref right)) right = x2;
        return right >= left;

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

    private static PixelColor Other(Image source, InterpolateMethod method, PointD p)
    {
        Span<double> v = stackalloc double[5];
        Interpolation.Sample(source, method, p.X, p.Y, v);
        double alpha = source.HasAlpha ? v[source.AlphaIndex] : Quantum.Range;
        return source.IsGray ? new(v[0], v[0], v[0], alpha) : new(v[0], v[1], v[2], alpha, source.ColorChannels == 4 ? v[3] : 0);
    }

    private static PixelColor Tap(Image source, int x, int y, Span<float> tap)
    {
        VirtualPixels.CopyPixel(source, x, y, tap);
        int a = source.AlphaIndex;
        return a == 1 ? new(tap[0], tap[0], tap[0], tap[1]) : new(tap[0], tap[1], tap[2], tap[a], a == 4 ? tap[3] : 0);
    }

    private static PixelColor Bilinear(Image source, PointD p, Span<float> tap)
    {
        double fx = Math.Floor(p.X), fy = Math.Floor(p.Y), dx = p.X - fx, dy = p.Y - fy, ex = 1.0 - dx, ey = 1.0 - dy;
        int x = (int)fx, y = (int)fy;
        // Four taps of premultiplied colour, then weight and alpha.
        Vector256<double> top = default, bottom = default;
        Span<double> weights = stackalloc double[4], alphas = stackalloc double[4];
        for (int i = 0; i < 4; i++)
        {
            PixelColor c = Tap(source, x + (i & 1), y + (i >> 1), tap);
            double a = Quantum.Scale * c.Alpha;
            (weights[i], alphas[i]) = (a, c.Alpha);
            Vector256<double> v = a * Vector256.Create(c.Red, c.Green, c.Blue, c.Black);
            ref Vector256<double> half = ref i < 2 ? ref top : ref bottom;
            half = (i & 1) == 0 ? v : Vector256.FusedMultiplyAdd(Vector256.Create(ex), half, dx * v);
        }
        double gamma = Quantum.SafeReciprocal(Mix(weights)), one = ex + dx;
        Vector256<double> color = gamma * Vector256.FusedMultiplyAdd(Vector256.Create(ey), top, dy * bottom);
        double unit = Quantum.SafeReciprocal(Drawing.Affine.Dot(ey, one, dy, one));
        return new(color.GetElement(0), color.GetElement(1), color.GetElement(2), unit * Mix(alphas), color.GetElement(3));

        double Mix(ReadOnlySpan<double> v) =>
            Drawing.Affine.Dot(ey, Drawing.Affine.Dot(ex, v[0], dx, v[1]), dy, Drawing.Affine.Dot(ex, v[2], dx, v[3]));
    }
}
