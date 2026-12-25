using System.Globalization;

namespace MagickSharp.Operators.Drawing;

internal readonly record struct GradientStop(PixelColor Color, double Offset);

/// <summary>GradientImage() and DrawGradientImage() with pad spread, as used for MVG gradient definitions.</summary>
internal static class GradientPainter
{
    public static void Draw(Image image, GradientType type, List<GradientStop> stops)
    {
        GradientStop[] s = [.. stops];
        // qsort is stable in glibc; so must this be.
        s = [.. s.OrderBy(v => v.Offset)];
        Dictionary<string, string> options = image.Attributes.Artifacts;
        string? Option(string key) => options.GetValueOrDefault("gradient:" + key);
        double w = image.Width - 1.0, h = image.Height - 1.0;
        Rect box = new(0, 0, image.Width, image.Height);
        if (Option("bounding-box") is { } bounding) Geometry.ParseRect(bounding, ref box);
        Bounds v = new() { X2 = w, Y2 = h };
        if (Option("direction") is { } direction && OptionParser.TryEnum(direction, out Gravity g))
        {
            bool west = g is Gravity.NorthWest or Gravity.West or Gravity.SouthWest;
            bool east = g is Gravity.NorthEast or Gravity.East or Gravity.SouthEast;
            bool north = g is Gravity.NorthWest or Gravity.North or Gravity.NorthEast;
            bool south = g is Gravity.SouthWest or Gravity.South or Gravity.SouthEast;
            if (west || east || north || south)
                v = new() { X1 = west ? w : 0, X2 = east ? w : 0, Y1 = north ? h : 0, Y2 = south ? h : 0 };
        }
        double angle = Option("angle") is { } text ? OptionParser.Number(text) : 0;
        if (Option("vector") is { } vector)
        {
            Span<double> n = [v.X1, v.Y1, v.X2, v.Y2];
            Scan(vector, n);
            v = new() { X1 = n[0], Y1 = n[1], X2 = n[2], Y2 = n[3] };
        }
        if (Option("angle") is null && Option("direction") is null && Option("extent") is null && Option("vector") is null
            && type == GradientType.Linear && v.Y2 != 0.0) v.X2 = 0.0;
        Span<double> center = [v.X2 / 2.0, v.Y2 / 2.0];
        if (Option("center") is { } c) Scan(c, center);
        if (type == GradientType.Linear && Option("angle") is not null)
        {
            double sine = Math.Sin(PrimitiveTracer.Radians(angle - 90.0)), cosine = Math.Cos(PrimitiveTracer.Radians(angle - 90.0));
            double distance = Math.Abs(w * cosine) + Math.Abs(h * sine);
            v = new()
            {
                X1 = 0.5 * (w - distance * cosine), Y1 = 0.5 * (h - distance * sine),
                X2 = 0.5 * (w + distance * cosine), Y2 = 0.5 * (h + distance * sine),
            };
        }
        Span<double> radii = [Math.Max(w, h) / 2.0, Math.Max(w, h) / 2.0];
        switch (Option("extent")?.ToLowerInvariant())
        {
            case "diagonal": radii.Fill(Math.Sqrt(w * w + h * h) / 2.0); break;
            case "ellipse": (radii[0], radii[1]) = (w / 2.0, h / 2.0); break;
            case "minimum": radii.Fill(Math.Min(w, h) / 2.0); break;
        }
        if (Option("radii") is { } r) Scan(r, radii);

        (double cx, double cy, double rx, double ry) = (center[0], center[1], radii[0], radii[1]);
        double px = v.X2 - v.X1, py = v.Y2 - v.Y1, length = Math.Sqrt(px * px + py * py);
        double radianCos = Math.Cos(PrimitiveTracer.Radians(angle)), radianSin = Math.Sin(PrimitiveTracer.Radians(angle));
        int x1 = Math.Clamp(box.X, 0, image.Width), x2 = Math.Clamp(box.X + box.Width, x1, image.Width);
        int y1 = Math.Clamp(box.Y, 0, image.Height), y2 = Math.Clamp(box.Y + box.Height, y1, image.Height);
        int startX = PrimitivePainter.Round(v.X1), startY = PrimitivePainter.Round(v.Y1), channels = image.Channels;
        bool radial = type == GradientType.Radial;
        RowParallel.For(y2 - y1, (x2 - x1) * 32L, row =>
        {
            int y = y1 + row;
            Span<float> q = image.MutableRow(y).Slice(x1 * channels, (x2 - x1) * channels);
            double offset = OffsetAt(0, y);
            for (int x = x1; x < x2; x++, q = q[channels..])
            {
                if (x != startX || y != startY) offset = OffsetAt(x, y);
                int i = 0;
                while (i < s.Length && !(offset < s[i].Offset)) i++;
                PixelColor color;
                if (offset < 0.0 || i == 0) color = s[0].Color;
                else if (offset > 1.0 || i == s.Length) color = s[^1].Color;
                else color = Blend(s[i - 1].Color, s[i].Color, (offset - s[i - 1].Offset) / (s[i].Offset - s[i - 1].Offset));
                if (image.IsGray) color = color with { Red = color.Blue };
                DrawSurface.CompositeOver(q[..channels], System.Runtime.Intrinsics.Vector256.Create(color.Red, color.Green, color.Blue, color.Black), color.Alpha);
            }
        });

        double OffsetAt(int x, int y)
        {
            if (radial)
            {
                double vx = ((x - cx) * radianCos + (y - cy) * radianSin) * Quantum.SafeReciprocal(rx);
                double vy = ((x - cx) * radianSin - (y - cy) * radianCos) * Quantum.SafeReciprocal(ry);
                return Math.Sqrt(vx * vx + vy * vy);
            }
            double qx = x - v.X1, qy = y - v.Y1, l = Math.Sqrt(qx * qx + qy * qy);
            double gamma = Quantum.SafeReciprocal(Math.Sqrt(px * px + py * py) * l);
            return gamma * (px * qx + py * qy) * l * Quantum.SafeReciprocal(length);
        }
    }

    /// <summary>CompositePixelInfoBlend(): p weighted 1-t against q weighted t, by alpha.</summary>
    private static PixelColor Blend(in PixelColor p, in PixelColor q, double t)
    {
        double sa = Quantum.Scale * ((1.0 - t) * p.Alpha), da = Quantum.Scale * (t * q.Alpha);
        double unity = DrawSurface.RoundToUnity(sa + da), gamma = Quantum.SafeReciprocal(unity);
        return new(gamma * (sa * p.Red + da * q.Red), gamma * (sa * p.Green + da * q.Green), gamma * (sa * p.Blue + da * q.Blue),
            Quantum.Range * unity, gamma * (sa * p.Black + da * q.Black));
    }

    /// <summary>sscanf("%lf%*[ ,]%lf..."): leaves the rest unchanged at the first field that does not parse.</summary>
    private static void Scan(string text, Span<double> values)
    {
        int p = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double d = MvgReader.Value(text, p, out int end);
            if (end == p) return;
            values[i] = d;
            p = end;
            int before = p;
            while (p < text.Length && text[p] is ' ' or ',') p++;
            if (p == before) return;
        }
    }
}
