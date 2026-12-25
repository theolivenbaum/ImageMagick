namespace MagickSharp.Operators.Drawing;

/// <summary>Paints traced primitives: DrawPrimitive(), DrawDashPolygon(), DrawStrokePolygon() and the pixel primitives.</summary>
internal static class PrimitivePainter
{
    public static void Draw(DrawSurface surface, DrawInfo info, ReadOnlySpan<PrimitiveInfo> primitives, string? text)
    {
        if (!Gray(info.Fill) || !Gray(info.Stroke)) surface.EnsureColor();
        if (info.Compliance == Compliance.SVG)
        {
            surface.SetWriteMask(info.ClippingMask);
            surface.SetCompositeMask(info.CompositeMask);
        }
        PointD at = primitives[0].Point;
        switch (primitives[0].Primitive)
        {
            case PrimitiveType.Alpha or PrimitiveType.Color:
                PixelPainter.Draw(surface, info, primitives[0]);
                break;
            case PrimitiveType.Point:
                Point(surface, info, Round(at.X), Round(at.Y));
                break;
            case PrimitiveType.Image:
                ImagePainter.Draw(surface, info, at, primitives[1].Point, text!);
                break;
            case PrimitiveType.Text:
            {
                DrawInfo clone = info.Clone();
                clone.Text = text;
                AnnotatePainter.Annotate(surface, clone, at.X, at.Y);
                break;
            }
            default:
                Shape(surface, info, primitives);
                break;
        }
        if (info.Compliance == Compliance.SVG)
        {
            surface.SetWriteMask(null);
            surface.SetCompositeMask(null);
        }
    }

    internal static bool Gray(in PixelColor c) =>
        Math.Abs(c.Red - c.Green) < Quantum.Epsilon && Math.Abs(c.Green - c.Blue) < Quantum.Epsilon;

    /// <summary>The pixel that contains a coordinate.</summary>
    internal static int Round(double v) => (int)Math.Ceiling(v - 0.5);

    private static void Point(DrawSurface surface, DrawInfo info, int x, int y)
    {
        Image image = surface.Image;
        if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height) return;
        PixelColor c = info.FillPattern is { } pattern
            ? PolygonRasterizer.Pattern(pattern, info.FillPatternOffset, info.FillAlpha, x, y) : info.Fill;
        Span<float> pixel = image.MutableRow(y).Slice(x * image.Channels, image.Channels);
        Span<float> old = stackalloc float[image.Channels];
        pixel.CopyTo(old);
        DrawSurface.CompositeOver(pixel, surface.Samples(c), c.Alpha);
        if (surface.Masked) surface.ApplyMasks(old, pixel, x, y);
    }

    private static void Shape(DrawSurface surface, DrawInfo info, ReadOnlySpan<PrimitiveInfo> primitives)
    {
        double scale = info.Affine.Expansion;
        if (info.DashPattern is { } dash && Math.Abs(dash[0]) >= Quantum.Epsilon
            && Math.Abs(scale * info.StrokeWidth) >= Quantum.Epsilon && info.Stroke.Alpha != 0)
        {
            surface.Rasterizer.Draw(surface, WithoutStroke(info), primitives);
            Dash(surface, info, primitives, scale);
            return;
        }
        double mid = scale * info.StrokeWidth / 2.0;
        if (mid > 1.0 && (info.Stroke.Alpha != 0 || info.StrokePattern is not null))
        {
            // Wide strokes respect line caps and joins; the distance rule already rounds both.
            int n = primitives[0].Coordinates;
            if (n < 1) return;
            PointD a = primitives[0].Point, b = primitives[n - 1].Point;
            bool closed = primitives[0].Closed || (Math.Abs(b.X - a.X) < Quantum.Epsilon && Math.Abs(b.Y - a.Y) < Quantum.Epsilon);
            bool single = primitives[n].Primitive == PrimitiveType.Undefined;
            if (single && !((info.LineCap == LineCap.Round || closed) && info.LineJoin == LineJoin.Round))
            {
                surface.Rasterizer.Draw(surface, WithoutStroke(info), primitives);
                Stroke(surface, info, primitives);
                return;
            }
        }
        surface.Rasterizer.Draw(surface, info, primitives);
    }

    private static DrawInfo WithoutStroke(DrawInfo info)
    {
        DrawInfo clone = info.Clone();
        clone.StrokeWidth = 0.0;
        clone.Stroke = info.Stroke with { Alpha = 0 };
        return clone;
    }

    /// <summary>DrawStrokePolygon(): fills the outline of each stroked subpath with the stroke colour.</summary>
    private static void Stroke(DrawSurface surface, DrawInfo info, ReadOnlySpan<PrimitiveInfo> primitives)
        => Stroke(surface, info, StrokeAsFill(info), primitives);

    private static DrawInfo StrokeAsFill(DrawInfo info)
    {
        DrawInfo clone = WithoutStroke(info);
        clone.Fill = info.Stroke;
        clone.FillPattern = info.StrokePattern;
        clone.FillPatternOffset = default;
        clone.FillRule = FillRule.NonZero;
        return clone;
    }

    private static void Stroke(DrawSurface surface, DrawInfo info, DrawInfo asFill, ReadOnlySpan<PrimitiveInfo> primitives)
    {
        Span<PrimitiveInfo> cap = stackalloc PrimitiveInfo[5];
        for (int i = 0; i < primitives.Length && primitives[i].Primitive != PrimitiveType.Undefined;)
        {
            ReadOnlySpan<PrimitiveInfo> p = primitives[i..];
            int n = p[0].Coordinates;
            if (n < 1) return;
            i += n;
            if (n == 1) continue;
            surface.Rasterizer.Draw(surface, asFill, surface.Stroker.Trace(info, p));
            if (info.LineCap != LineCap.Round || p[0].Closed) continue;
            Cap(p[0], cap);
            Cap(p[n - 1], cap);
        }

        // DrawRoundLinecap(): a dot, stroked by the distance rule.
        void Cap(in PrimitiveInfo at, Span<PrimitiveInfo> points)
        {
            if (at.Coordinates < 1) return;
            points[..4].Fill(at);
            points[0].Coordinates = 4;
            points[1].Point.X += 2.0 * Quantum.Epsilon;
            points[2].Point.X += 2.0 * Quantum.Epsilon;
            points[2].Point.Y += 2.0 * Quantum.Epsilon;
            points[3].Point.Y += 2.0 * Quantum.Epsilon;
            points[4].Primitive = PrimitiveType.Undefined;
            surface.Rasterizer.Draw(surface, info, points);
        }
    }

    /// <summary>DrawDashPolygon(): walks the path and strokes each dash on its own.</summary>
    private static void Dash(DrawSurface surface, DrawInfo info, ReadOnlySpan<PrimitiveInfo> primitives, double scale)
    {
        const double maxSegment = 67108864 >> 2, minDash = 0.01;
        const int maxDashes = 4194304;
        double[] pattern = info.DashPattern!;
        int count = 0;
        while (primitives[count].Primitive != PrimitiveType.Undefined) count++;
        for (int k = 0; Math.Abs(pattern[k]) >= Quantum.Epsilon; k++)
        {
            if (scale * pattern[k] >= minDash) continue;
            Stroke(surface, info, primitives);
            return;
        }
        DrawInfo clone = info.Clone();
        clone.MiterLimit = 0;
        DrawInfo asFill = StrokeAsFill(clone);
        int capacity = 2 * count + 32;
        PrimitiveInfo[] dash = new PrimitiveInfo[capacity + 1];
        dash[0] = primitives[0];
        dash[0].Closed = false;
        double length = scale * pattern[0];
        double offset = Math.Abs(info.DashOffset) >= Quantum.Epsilon ? scale * info.DashOffset : 0.0;
        int j = 1, n = 0;
        for (; offset > 0.0; j = 0)
        {
            if (pattern[n] <= 0.0) break;
            length = scale * (pattern[n] + (n == 0 ? -0.5 : 0.5));
            if (offset > length)
            {
                offset -= length;
                n++;
                length = scale * pattern[n];
                continue;
            }
            if (offset < length)
            {
                length -= offset;
                offset = 0.0;
                break;
            }
            offset = 0.0;
            n++;
        }
        double maximum = 0.0, total = 0.0;
        int i;
        for (i = 1; i < count && length >= 0.0; i++)
        {
            PointD from = primitives[i - 1].Point;
            double dx = primitives[i].Point.X - from.X, dy = primitives[i].Point.Y - from.Y;
            maximum = PrimitiveTracer.Hypot(dx, dy);
            if (maximum > maxSegment) continue;
            if (Math.Abs(length) < Quantum.Epsilon) NextDash();
            int dashes = 0;
            for (total = 0.0; length >= 0.0 && maximum >= total + length && dashes++ < maxDashes;)
            {
                total += length;
                // Fused like the reference build: whether a dash ends on a pixel boundary hangs on the last bit.
                double inverse = Quantum.SafeReciprocal(maximum);
                PointD at = new(Math.FusedMultiplyAdd(dx * total, inverse, from.X), Math.FusedMultiplyAdd(dy * total, inverse, from.Y));
                if ((n & 1) != 0)
                {
                    dash[0] = primitives[0];
                    dash[0].Closed = false;
                    dash[0].Point = at;
                    j = 1;
                }
                else
                {
                    if (j + 1 > count) break;
                    dash[j] = primitives[i - 1];
                    dash[j].Closed = false;
                    dash[j].Point = at;
                    dash[j].Coordinates = 1;
                    Flush(j + 1);
                }
                NextDash();
            }
            length -= maximum - total;
            if ((n & 1) != 0) continue;
            if (j + 2 >= capacity) break;
            dash[j] = primitives[i];
            dash[j].Coordinates = 1;
            j++;
        }
        if (total < maximum && (n & 1) == 0 && j > 1)
        {
            dash[j] = primitives[i - 1];
            dash[j].Closed = false;
            dash[j].Point.X += Quantum.Epsilon;
            dash[j].Point.Y += Quantum.Epsilon;
            dash[j].Coordinates = 1;
            Flush(j + 1);
        }

        void NextDash()
        {
            if (Math.Abs(pattern[n]) >= Quantum.Epsilon) n++;
            if (Math.Abs(pattern[n]) < Quantum.Epsilon) n = 0;
            length = scale * pattern[n];
        }

        void Flush(int end)
        {
            j = end;
            dash[0].Coordinates = end;
            dash[end].Primitive = PrimitiveType.Undefined;
            Stroke(surface, clone, asFill, dash.AsSpan(0, end + 1));
        }
    }
}
