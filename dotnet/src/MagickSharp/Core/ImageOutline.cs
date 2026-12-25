using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>GetImageConvexHull() and GetImageMinimumBoundingBox() from MagickCore/attribute.c.</summary>
internal static class ImageOutline
{
    /// <summary>
    /// The hull around all pixels unlike the background, counterclockwise on screen and ending with its first point. Empty
    /// without such pixels.
    /// </summary>
    public static List<(double X, double Y)> ConvexHull(Image image)
    {
        int width = image.Width, height = image.Height, n = image.Channels;
        float[] background = FindBackground(image);
        FuzzyComparer fuzzy = new(image);
        // Of each row only the outermost pixels can be corners.
        List<(double X, double Y)> points = [];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            int first = 0, last = width - 1;
            while (first < width && fuzzy.Equal(row.Slice(first * n, n), background)) first++;
            if (first == width) continue;
            while (fuzzy.Equal(row.Slice(last * n, n), background)) last--;
            points.Add((first, y));
            if (last > first) points.Add((last, y));
        }
        List<(double X, double Y)> chain = [];
        foreach (var p in points)
        {
            while (chain.Count >= 2 && Turn(chain[^2], chain[^1], p) <= 0) chain.RemoveAt(chain.Count - 1);
            chain.Add(p);
        }
        int demark = chain.Count + 1;
        for (int i = points.Count - 2; i >= 0; i--)
        {
            while (chain.Count >= demark && Turn(chain[^2], chain[^1], points[i]) <= 0) chain.RemoveAt(chain.Count - 1);
            chain.Add(points[i]);
        }
        return chain;

        static double Turn((double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
            => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    }

    /// <summary>GetEdgeBackgroundColor(): of the corner colours, the one that its edge has least of.</summary>
    private static float[] FindBackground(Image image)
    {
        int width = image.Width, height = image.Height, n = image.Channels;
        Dictionary<string, string> artifacts = image.Attributes.Artifacts;
        float[]? own = null;
        if ((artifacts.GetValueOrDefault("convex-hull:background-color") ?? artifacts.GetValueOrDefault("background")) is { } name
            && ColorParser.TryParse(name, out PixelColor color))
        {
            own = new float[n];
            image.SetPixel(own, color);
        }
        float[] best = [];
        int most = -1;
        // West, east, north and south, with the corners at the bottom left, top right, top left and bottom right.
        foreach ((int cornerX, int cornerY, Rect edge) in (ReadOnlySpan<(int, int, Rect)>)
            [
                (0, height - 1, new(0, 0, 1, height)), (width - 1, 0, new(width - 1, 0, 1, height)),
                (0, 0, new(0, 0, width, 1)), (width - 1, height - 1, new(0, height - 1, width, 1)),
            ])
        {
            float[] corner = own ?? image.Row(cornerY).Slice(cornerX * n, n).ToArray();
            int different = 0;
            // The position counts from the canvas, so with an offset this is another part of the image.
            using Image strip = Cropper.Crop(image, edge);
            FuzzyComparer near = new(strip);
            float[] wanted = strip.Channels == n ? corner : [.. corner, Quantum.Opaque];
            for (int y = 0; y < strip.Height; y++)
            {
                ReadOnlySpan<float> row = strip.Row(y);
                for (int i = 0; i < row.Length; i += strip.Channels) if (!near.Equal(row.Slice(i, strip.Channels), wanted)) different++;
            }
            if (different > most) (best, most) = (corner, different);
        }
        return best;
    }

    /// <summary>The topmost, rightmost, lowest and leftmost corner of the hull; null without a hull.</summary>
    public static string? ExtremePoints(Image image)
    {
        List<(double X, double Y)> hull = ConvexHull(image);
        if (hull.Count == 0) return null;
        (double X, double Y) top = hull[0], right = top, bottom = top, left = top;
        foreach (var p in hull)
        {
            if (p.Y < top.Y || p.Y == top.Y && p.X < top.X) top = p;
            if (p.X > right.X || p.X == right.X && p.Y < right.Y) right = p;
            if (p.Y > bottom.Y || p.Y == bottom.Y && p.X > bottom.X) bottom = p;
            if (p.X < left.X || p.X == left.X && p.Y > left.Y) left = p;
        }
        return Describe([top, right, bottom, left]);
    }

    public static string Describe(IEnumerable<(double X, double Y)> points)
        => string.Concat(points.Select(static p => $"{CFormat.G(p.X)},{CFormat.G(p.Y)} "));

    /// <summary>
    /// The corners of the smallest rotated rectangle around the hull. Its measures become "minimum-bounding-box:*"
    /// properties of the image.
    /// </summary>
    public static (double X, double Y)[]? MinimumBoundingBox(Image image, int precision)
    {
        List<(double X, double Y)> hull = ConvexHull(image);
        int count = hull.Count, p = -1, q = -1, v = -1;
        if (count == 0) return null;
        double area = 2.0 * image.Width * image.Height, width = (double)image.Width + image.Height, height = 0, projection = 0;
        for (int i = 0; i < count; i++)
        {
            int next = (i + 1) % count, farthest = -1;
            double diameter = -1, low = 0, high = 0;
            for (int j = 0; j < count; j++)
            {
                double d = Math.Abs(Diameter(hull[i], hull[next], hull[j]));
                if (diameter < d) (diameter, farthest) = (d, j);
            }
            if (farthest < 0) continue;
            for (int k = 0; k < count; k++)
            {
                double along = Projection(hull[i], hull[next], hull[k]);
                low = Min(low, along);
                high = Max(high, along);
            }
            double size = diameter * (high - low);
            if (area > size) (area, width, height, projection, p, q, v) = (size, diameter, high - low, high, i, next, farthest);
        }
        if (p < 0) return null;
        double across = Diameter(hull[p], hull[q], hull[v]), angle = Math.Atan2(hull[q].Y - hull[p].Y, hull[q].X - hull[p].X);
        (double X, double Y)[] box = new (double, double)[4];
        box[0] = (hull[p].X + Math.Cos(angle) * projection, hull[p].Y + Math.Sin(angle) * projection);
        box[1] = Step(box[0], angle + Math.PI / 2.0, across);
        box[2] = Step(box[1], angle, -height);
        box[3] = Step(box[2], angle + Math.PI / 2.0, -across);

        Dictionary<string, string> properties = image.Attributes.Properties;
        string G(double value) => CFormat.G(value, precision);
        void Set(string name, string value) => properties["minimum-bounding-box:" + name] = value;
        Set("area", G(area));
        Set("width", G(width));
        Set("height", G(height));
        Set("_p", $"{G(hull[p].X)},{G(hull[p].Y)}");
        Set("_q", $"{G(hull[q].X)},{G(hull[q].Y)}");
        Set("_v", $"{G(hull[v].X)},{G(hull[v].Y)}");

        // The direction of the side that starts nearest to the origin.
        int nearest = 0;
        for (int i = 1; i < 4; i++) if (Length(box[i].X, box[i].Y) < Length(box[nearest].X, box[nearest].Y)) nearest = i;
        (double X, double Y) from = box[nearest], to = box[(nearest + 1) % 4];
        double degrees = 180.0 * Math.Atan2(to.Y - from.Y, to.X - from.X) / Math.PI;
        if (image.Attributes.Artifacts.TryGetValue("minimum-bounding-box:orientation", out string? orientation))
            degrees = Orient(box, width, height, orientation);
        Set("angle", G(degrees));
        Set("unrotate", G(-degrees));
        return box;

        static (double X, double Y) Step((double X, double Y) from, double angle, double length)
            => (Math.Floor(from.X + Math.Cos(angle) * length + 0.5), Math.Floor(from.Y + Math.Sin(angle) * length + 0.5));
    }

    private static double Orient((double X, double Y)[] box, double width, double height, string orientation)
    {
        double left = box[0].X, top = box[0].Y, least = 0, stepX = 0, stepY = 0;
        foreach (var corner in box) (left, top) = (Math.Min(left, corner.X), Math.Min(top, corner.Y));
        for (int i = 0; i < 4; i++) box[i] = (box[i].X - left, box[i].Y - top);
        for (int i = 0; i < 4; i++)
        {
            var next = box[(i + 1) % 4];
            double dx = next.X - box[i].X, dy = next.Y - box[i].Y, slope = dy * Quantum.SafeReciprocal(dx), intercept = next.Y - slope * box[i].X;
            double d = Math.Abs((slope * box[i].X - box[i].Y + intercept) * Quantum.SafeReciprocal(Math.Sqrt(slope * slope + 1.0)));
            if (i == 0 || d < least) (least, stepX, stepY) = (d, dx, dy);
        }
        double angle = 180.0 * Math.Atan(stepY * Quantum.SafeReciprocal(stepX)) / Math.PI, length = Length(stepX, stepY);
        double toLonger = Math.Abs(Math.Max(width, height) - length), toShorter = Math.Abs(length - Math.Min(width, height));
        if (orientation.Equals("landscape", StringComparison.OrdinalIgnoreCase))
        {
            if (toLonger > toShorter) angle += angle < 0.0 ? 90.0 : -90.0;
        }
        else if (orientation.Equals("portrait", StringComparison.OrdinalIgnoreCase) && toLonger < toShorter) angle += angle >= 0.0 ? 90.0 : -90.0;
        return angle;
    }

    // MagickMin() and MagickMax() take the second operand when a comparison with NaN fails.
    private static double Min(double x, double y) => x < y ? x : y;
    private static double Max(double x, double y) => x > y ? x : y;

    private static double Length(double x, double y) => double.Hypot(x, y);

    private static double Projection((double X, double Y) p, (double X, double Y) q, (double X, double Y) v)
    {
        double d = Length(p.X - q.X, p.Y - q.Y), squared = d * d;
        return squared < Quantum.Epsilon ? double.PositiveInfinity : ((q.X - p.X) * (v.X - p.X) + (v.Y - p.Y) * (q.Y - p.Y)) / Math.Sqrt(squared);
    }

    private static double Diameter((double X, double Y) p, (double X, double Y) q, (double X, double Y) v)
    {
        double d = Length(p.X - q.X, p.Y - q.Y), squared = d * d;
        return squared < Quantum.Epsilon ? double.PositiveInfinity : ((q.X - p.X) * (v.Y - p.Y) - (v.X - p.X) * (q.Y - p.Y)) / Math.Sqrt(squared);
    }
}
