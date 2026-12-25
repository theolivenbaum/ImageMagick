namespace MagickSharp.Operators;

/// <summary>GetImageBoundingBox() from MagickCore/attribute.c.</summary>
public static class BoundingBox
{
    /// <summary>
    /// The smallest box around the pixels that differ (by more than the fuzz) from the corner colours. Empty when
    /// there are none.
    /// </summary>
    public static Rect Find(Image image, PixelColor? background = null)
    {
        Dictionary<string, string> artifacts = image.Attributes.Artifacts;
        if (artifacts.TryGetValue("trim:percent-background", out string? percent))
        {
            if (artifacts.TryGetValue("trim:background-color", out string? name)) background = ColorParser.Parse(name);
            return EdgeCensus.Find(image, OptionParser.Number(percent), background);
        }
        int w = image.Width, h = image.Height;
        // As in the original: X/Y are minima, Width/Height the maxima (inclusive) until the end.
        Rect bounds = artifacts.TryGetValue("trim:edges", out string? edges)
            ? EdgeSelection(edges, w, h) : new(w, h, w == 1 ? 1 : 0, h == 1 ? 1 : 0);
        Rect start = bounds;
        Lock merge = new();
        // Unlike bottom corners make a row's result depend on the rows above it, so such images are scanned in order.
        ReadOnlySpan<float> last = image.Row(h - 1);
        bool ordered = !last[..image.Channels].SequenceEqual(last[^image.Channels..]);
        RowParallel.ForRange(h, ordered ? 0 : image.Stride, (from, to) =>
        {
            Rect local = start;
            for (int y = from; y < to; y++) ScanRow(image, y, ref local);
            lock (merge)
            {
                bounds = new(Math.Min(bounds.X, local.X), Math.Min(bounds.Y, local.Y),
                    Math.Max(bounds.Width, local.Width), Math.Max(bounds.Height, local.Height));
            }
        });
        if (bounds.Width == 0 || bounds.Height == 0 || bounds.X > bounds.Width || bounds.Y > bounds.Height) return bounds;
        bounds.Width -= bounds.X - 1;
        bounds.Height -= bounds.Y - 1;
        return bounds;
    }

    private static Rect EdgeSelection(string edges, int w, int h)
    {
        Rect r = new(0, 0, w, h);
        foreach (string edge in edges.Split(',', StringSplitOptions.RemoveEmptyEntries))
            switch (edge.ToLowerInvariant())
            {
                case "north": r.Y = h; break;
                case "east": r.Width = 0; break;
                case "south": r.Height = 0; break;
                case "west": r.X = w; break;
            }
        return r;
    }

    private static void ScanRow(Image image, int y, ref Rect bounds)
    {
        int ch = image.Channels, w = image.Width;
        ReadOnlySpan<float> row = image.Row(y), first = image.Row(0), last = image.Row(image.Height - 1);
        ReadOnlySpan<float> topLeft = first[..ch], topRight = first.Slice((w - 1) * ch, ch);
        ReadOnlySpan<float> bottomLeft = last[..ch], bottomRight = last.Slice((w - 1) * ch, ch);
        FuzzyComparer fuzzy = new(image);
        Rect box = bounds;

        // The rows are scanned left to right in the original, but only four facts about a row matter: its first pixel
        // unlike the top left corner, its last unlike the top right one, and whether the bottom colours occur.
        int limit = Math.Min(box.X, w);
        for (int x = 0; x < (y < box.Y ? w : limit); x++)
        {
            if (fuzzy.Equal(row.Slice(x * ch, ch), topLeft)) continue;
            if (x < box.X) box.X = x;
            if (y < box.Y) box.Y = y;
            break;
        }
        int maximum = box.Width;
        if (y > box.Height)
        {
            for (int x = 0; x < w; x++)
            {
                ReadOnlySpan<float> pixel = row.Slice(x * ch, ch);
                if (!fuzzy.Equal(pixel, bottomLeft)) { box.Height = y; break; }
                if (x < maximum && !fuzzy.Equal(pixel, bottomRight)) { box.Height = y; break; }
            }
        }
        for (int x = w - 1; x > maximum; x--)
            if (!fuzzy.Equal(row.Slice(x * ch, ch), topRight)) { maximum = x; break; }
        box.Width = maximum;
        bounds = box;
    }
}

/// <summary>IsFuzzyEquivalencePixelInfo() for two pixels of the same image.</summary>
internal readonly struct FuzzyComparer
{
    private readonly double _fuzz;
    private readonly int _colors;
    private readonly bool _alpha, _black, _hue;

    public FuzzyComparer(Image image)
    {
        _fuzz = 2.0 * image.Attributes.Fuzz * image.Attributes.Fuzz;
        _alpha = image.HasAlpha;
        _black = image.ColorChannels == 4;
        _colors = image.ColorChannels;
        _hue = image.Colorspace is Colorspace.HCL or Colorspace.HCLp or Colorspace.HSB or Colorspace.HSI
            or Colorspace.HSL or Colorspace.HSV;
    }

    private static bool Significant(double error, double fuzz)
        => double.IsNaN(error) || error > (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);

    public bool Equal(ReadOnlySpan<float> p, ReadOnlySpan<float> q)
    {
        double fuzz = _fuzz, scale = 1.0, distance = 0.0;
        if (_alpha)
        {
            double d = (double)p[_colors] - q[_colors];
            distance = d * d;
            if (Significant(distance, fuzz)) return false;
            scale = Quantum.Scale * p[_colors] * (Quantum.Scale * q[_colors]);
            if (scale <= Quantum.Epsilon) return true;
        }
        if (_black)
        {
            double d = (double)p[3] - q[3];
            distance += d * d * scale;
            if (Significant(distance, fuzz)) return false;
            scale *= Quantum.Scale * (Quantum.Range - (double)p[3]);
            scale *= Quantum.Scale * (Quantum.Range - (double)q[3]);
        }
        distance *= 3.0;
        fuzz *= 3.0;
        for (int c = 0; c < 3; c++)
        {
            int i = _colors == 1 ? 0 : c;
            double d = (double)p[i] - q[i];
            if (c == 0 && _hue)
            {
                if (Math.Abs(d) > Quantum.Range / 2.0) d -= Quantum.Range;
                d *= 2.0;
            }
            distance += d * d * scale;
            if (Significant(distance, fuzz)) return false;
        }
        return true;
    }
}

/// <summary>GetEdgeBoundingBox(): peels off the edge with the least content until every edge has enough of it.</summary>
internal static class EdgeCensus
{
    private enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

    public static Rect Find(Image image, double percentBackground, PixelColor? background)
    {
        float[]? fixedColor = null;
        if (background is { } color)
        {
            fixedColor = new float[image.Channels];
            image.SetPixel(fixedColor, color);
        }
        int width = image.Width, height = image.Height, x = 0, y = 0;
        double Column(int column, Corner corner) => Census(image, new(column, y, 1, height), corner, fixedColor);
        double Row(int row, Corner corner) => Census(image, new(x, row, width, 1), corner, fixedColor);
        double left = Column(0, Corner.BottomLeft), right = Column(image.Width - 1, Corner.TopRight);
        double top = Row(0, Corner.TopLeft), bottom = Row(image.Height - 1, Corner.BottomRight);
        double wanted = Math.Min(Math.Max(1.0 - percentBackground / 100.0, Quantum.Epsilon), 1.0);
        while (true)
        {
            double least = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
            if (!(least < wanted) || width == 0 || height == 0) break;
            bool isLeft = Math.Abs(left - least) < Quantum.Epsilon, isRight = !isLeft && Math.Abs(right - least) < Quantum.Epsilon;
            bool isTop = !isLeft && !isRight && Math.Abs(top - least) < Quantum.Epsilon;
            if (isLeft) { x++; width--; }
            else if (isRight) width--;
            else if (isTop) { y++; height--; }
            else height--;
            if (width == 0 || height == 0) break;
            if (!isRight) left = Column(x, Corner.TopLeft);
            if (!isLeft) right = Column(x + width - 1, Corner.TopRight);
            if (isLeft || isRight || isTop) top = Row(y, Corner.TopLeft);
            if (!isTop) bottom = Row(y + height - 1, Corner.BottomLeft);
        }
        return new(x, y, width, height);
    }

    /// <summary>Share of pixels in <paramref name="r"/> that differ from the background.</summary>
    private static double Census(Image image, Rect r, Corner corner, float[]? background)
    {
        int ch = image.Channels, count = 0;
        ReadOnlySpan<float> reference = background ?? image
            .Row(corner is Corner.TopLeft or Corner.TopRight ? 0 : image.Height - 1)
            .Slice(corner is Corner.TopLeft or Corner.BottomLeft ? 0 : (image.Width - 1) * ch, ch);
        FuzzyComparer fuzzy = new(image);
        for (int y = r.Y; y < r.Y + r.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y).Slice(r.X * ch, r.Width * ch);
            for (int i = 0; i < row.Length; i += ch) if (!fuzzy.Equal(row.Slice(i, ch), reference)) count++;
        }
        return count / ((double)r.Width * r.Height);
    }
}
