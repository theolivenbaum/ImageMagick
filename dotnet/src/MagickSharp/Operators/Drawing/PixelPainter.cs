namespace MagickSharp.Operators.Drawing;

/// <summary>The color and alpha primitives: point, replace, floodfill, filltoborder and reset.</summary>
internal static class PixelPainter
{
    private const int MaxSegments = 524288;

    public static void Draw(DrawSurface surface, DrawInfo info, in PrimitiveInfo primitive)
    {
        Image image = surface.Image;
        int x = PrimitivePainter.Round(primitive.Point.X), y = PrimitivePainter.Round(primitive.Point.Y);
        bool alphaOnly = primitive.Primitive == PrimitiveType.Alpha;
        switch (primitive.Method)
        {
            case PaintMethod.Reset:
                Paint(surface, info, alphaOnly, null, 0, image.Height);
                break;
            case PaintMethod.Replace:
            {
                PixelColor target = Sample(image, x, y);
                Paint(surface, info, alphaOnly, Match(image, target), 0, image.Height);
                break;
            }
            case PaintMethod.Floodfill or PaintMethod.FillToBorder:
            {
                if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height)
                    throw new MagickException("floodfill starts outside the image");
                bool toBorder = primitive.Method == PaintMethod.FillToBorder;
                surface.EnsureColor();
                PixelColor target = Sample(image, x, y);
                if (toBorder)
                    target = target with { Red = (float)info.BorderColor.Red, Green = (float)info.BorderColor.Green, Blue = (float)info.BorderColor.Blue };
                // FloodfillPaintImage() honours -channel, unlike the code for the other methods.
                Paint(surface, info, alphaOnly, Flood(image, target, x, y, toBorder), 0, image.Height, mask: image.Attributes.ChannelMask);
                break;
            }
            default:
            {
                if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height)
                    throw new MagickException("pixels are not authentic");
                Paint(surface, info, alphaOnly, null, y, y + 1, x, 1);
                break;
            }
        }
    }

    /// <summary>A pixel, with the image's virtual pixel rule outside it.</summary>
    private static PixelColor Sample(Image image, int x, int y)
    {
        if ((uint)x < (uint)image.Width && (uint)y < (uint)image.Height) return image.GetPixel(x, y);
        Span<float> p = stackalloc float[image.Channels];
        VirtualPixels.CopyPixel(image, x, y, p);
        return image.IsGray ? new(p[0], p[0], p[0], p[1], 0, image.Colorspace, true)
            : new(p[0], p[1], p[2], p[image.AlphaIndex], image.ColorChannels == 4 ? p[3] : 0, image.Colorspace, true);
    }

    private static void Paint(DrawSurface surface, DrawInfo info, bool alphaOnly, bool[]? where, int from, int to,
        int left = 0, int width = 0, ChannelMask mask = ChannelMask.All)
    {
        Image image = surface.Image;
        int channels = image.Channels, a = image.AlphaIndex;
        PixelColor fill = info.Fill;
        bool red = (mask & ChannelMask.Red) != 0, green = (mask & ChannelMask.Green) != 0, blue = (mask & ChannelMask.Blue) != 0;
        bool black = (mask & ChannelMask.Black) != 0, alpha = alphaOnly || (mask & ChannelMask.Alpha) != 0;
        if (info.FillPattern is not null || Alpha(fill) != Quantum.Range) surface.Opaque = false;
        RowParallel.For(to - from, image.Stride, r =>
        {
            int y = from + r;
            Span<float> row = image.MutableRow(y)[(left * channels)..];
            if (width > 0) row = row[..(width * channels)];
            float[]? old = surface.Masked ? row.ToArray() : null;
            for (int x = left, i = 0; i + channels <= row.Length; x++, i += channels)
            {
                if (where is not null && !where[y * image.Width + x]) continue;
                PixelColor c = info.FillPattern is { } pattern
                    ? PolygonRasterizer.Pattern(pattern, info.FillAlpha, x, y) : fill;
                if (!alphaOnly)
                {
                    if (red) row[i] = Quantum.FromDouble(a == 1 ? c.Blue : c.Red); // the last one written counts
                    if (a > 1)
                    {
                        if (green) row[i + 1] = Quantum.FromDouble(c.Green);
                        if (blue) row[i + 2] = Quantum.FromDouble(c.Blue);
                        if (a > 3 && black) row[i + 3] = Quantum.FromDouble(c.Black);
                    }
                }
                if (alpha) row[i + a] = Quantum.FromDouble(alphaOnly ? c.Alpha : Alpha(c));
            }
            if (old is not null) surface.ApplyMasks(old, row, left, y);
        });

        // A colour without an alpha trait writes full opacity.
        static double Alpha(in PixelColor c) => c.HasAlpha || c.Alpha != Quantum.Range ? c.Alpha : Quantum.Range;
    }

    private static bool[] Match(Image image, PixelColor target)
    {
        bool[] match = new bool[image.Width * image.Height];
        RowParallel.For(image.Height, image.Stride * 4L, y =>
        {
            Span<bool> m = match.AsSpan(y * image.Width, image.Width);
            ReadOnlySpan<float> row = image.Row(y);
            for (int x = 0; x < m.Length; x++) m[x] = IsSimilar(image, row.Slice(x * image.Channels, image.Channels), target);
        });
        return match;
    }

    /// <summary>IsFuzzyEquivalencePixelInfo() for a pixel and a colour that both carry alpha.</summary>
    private static bool IsSimilar(Image image, ReadOnlySpan<float> p, in PixelColor q)
    {
        double fuzz = image.Attributes.Fuzz;
        fuzz = fuzz * fuzz + fuzz * fuzz;
        int a = p.Length - 1;
        double pixel = p[a] - q.Alpha, distance = pixel * pixel;
        if (Differs(distance, fuzz)) return false;
        double scale = Quantum.Scale * p[a] * (Quantum.Scale * q.Alpha);
        if (scale <= Quantum.Epsilon) return true;
        if (a == 4)
        {
            pixel = p[3] - q.Black;
            distance += pixel * pixel * scale;
            if (Differs(distance, fuzz)) return false;
            scale *= Quantum.Scale * (Quantum.Range - p[3]);
            scale *= Quantum.Scale * (Quantum.Range - q.Black);
        }
        distance *= 3.0;
        fuzz *= 3.0;
        pixel = p[0] - q.Red;
        if (image.Colorspace is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB or Colorspace.HSI or Colorspace.HSL or Colorspace.HSV)
        {
            if (Math.Abs(pixel) > Quantum.Range / 2.0) pixel -= Quantum.Range;
            pixel *= 2.0;
        }
        distance += pixel * pixel * scale;
        if (Differs(distance, fuzz)) return false;
        pixel = (a > 1 ? p[1] : p[0]) - q.Green;
        distance += pixel * pixel * scale;
        if (Differs(distance, fuzz)) return false;
        pixel = (a > 1 ? p[2] : p[0]) - q.Blue;
        distance += pixel * pixel * scale;
        return !Differs(distance, fuzz);

        static bool Differs(double error, double fuzz) =>
            double.IsNaN(error) || error > (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);
    }

    /// <summary>The flood of FloodfillPaintImage(): 4-connected pixels that match (or do not match the border).</summary>
    private static bool[] Flood(Image image, PixelColor target, int x0, int y0, bool invert)
    {
        int width = image.Width, height = image.Height, channels = image.Channels;
        bool[] done = new bool[width * height];
        Stack<(int X1, int Y, int X2, int Delta)> stack = [];
        Push(y0, x0, x0, 1);
        Push(y0 + 1, x0, x0, -1);
        int start = 0;
        while (stack.TryPop(out var s))
        {
            (int x1, int x2, int delta, int y) = (s.X1, s.X2, s.Delta, s.Y + s.Delta);
            ReadOnlySpan<float> row = image.Row(y);
            Span<bool> plane = done.AsSpan(y * width, width);
            int x;
            for (x = x1; x >= 0 && !plane[x]; x--)
            {
                if (IsSimilar(image, row.Slice(x * channels, channels), target) == invert) break;
                plane[x] = true;
            }
            bool skip = x >= x1;
            if (!skip)
            {
                start = x + 1;
                if (start < x1) Push(y, start, x1 - 1, -delta);
                x = x1 + 1;
            }
            do
            {
                if (!skip)
                {
                    for (; x < width && !plane[x]; x++)
                    {
                        if (IsSimilar(image, row.Slice(x * channels, channels), target) == invert) break;
                        plane[x] = true;
                    }
                    Push(y, start, x - 1, delta);
                    if (x > x2 + 1) Push(y, x2 + 1, x - 1, -delta);
                }
                skip = false;
                for (x++; x <= x2 && !plane[x]; x++)
                    if (IsSimilar(image, row.Slice(x * channels, channels), target) != invert) break;
                start = x;
            }
            while (x <= x2);
        }
        return done;

        void Push(int up, int left, int right, int delta)
        {
            if (stack.Count >= MaxSegments) throw new MagickException("segment stack overflow");
            if ((uint)(up + delta) < (uint)height) stack.Push((left, up, right, delta));
        }
    }
}
