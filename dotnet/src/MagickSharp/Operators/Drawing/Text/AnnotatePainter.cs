using System.Globalization;
using System.Runtime.Intrinsics;
using System.Text;
using HarfBuzz.Raster.Hinting;

namespace MagickSharp.Operators.Drawing;

/// <summary>TypeMetric: the extent of a line of text, in pixels.</summary>
internal struct TextMetrics
{
    public double Ascent, Descent, Width, Height, MaxAdvance, UnderlinePosition, UnderlineThickness;
    public int XPixelsPerEm, YPixelsPerEm;
    public Bounds Bounds;
    public PointD Origin;
}

/// <summary>Lays out and paints text: AnnotateImage(), GetTypeMetrics() and RenderFreetype() of annotate.c.</summary>
internal static class AnnotatePainter
{
    private const int MaxGlyphs = 32768;

    [ThreadStatic] private static GlyphRasterizer? s_rasterizer;

    /// <param name="area">The size that gravity refers to (the size in DrawInfo.geometry), else that of the image.</param>
    public static void Annotate(Image image, DrawInfo info, double x, double y, (int Width, int Height)? area = null)
        => Annotate(image, null, info, x, y, area);

    public static void Annotate(DrawSurface surface, DrawInfo info, double x, double y) => Annotate(surface.Image, surface, info, x, y, null);

    /// <summary>The surface is created when something is painted, because empty text must not add an alpha channel.</summary>
    private static void Annotate(Image image, DrawSurface? surface, DrawInfo info, double x, double y, (int Width, int Height)? area)
    {
        (int Width, int Height) size = area ?? (image.Width, image.Height);
        if (string.IsNullOrEmpty(info.Text)) return;
        CheckLength(info.Text);
        // The offset passes through a geometry string with six decimals.
        x = SixDecimals(x) - image.Attributes.Page.X;
        y = SixDecimals(y) - image.Attributes.Page.Y;
        string[] lines = SplitLines(info.Text);
        if (image.IsGray && surface is null)
        {
            // Text always turns gray into sRGB, even when no glyph is drawn.
            DrawSurface.GrayToColor(image);
        }
        else surface?.EnsureColor();
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            DrawInfo line = info.Clone();
            line.Text = lines[i];
            line.Hinting = !image.Attributes.Properties.TryGetValue("type:hinting", out string? hinting) || !hinting.Equals("off", StringComparison.OrdinalIgnoreCase);
            TextMetrics m = Measure(line);
            double height = Math.Floor(m.Ascent - m.Descent + 0.5);
            if (height <= 0) height = Math.Floor(info.PointSize);
            height = Math.Max(Math.Floor(height + info.InterlineSpacing + 0.5), 0);
            PointD offset = Offset(size, info, m, x, y, i, lines.Length, height);

            if (info.Undercolor.Alpha != 0)
            {
                DrawInfo box = new() { Fill = info.Undercolor, Affine = info.Affine, Budget = info.Budget };
                box.Affine.Tx = offset.X - info.Affine.Ry * m.Ascent;
                box.Affine.Ty = offset.Y - info.Affine.Sy * m.Ascent;
                Draw(box, $"rectangle 0.0,0.0 {MvgReader.FormatG(m.Origin.X)},{MvgReader.FormatG(height)}");
            }
            double shift = info.Affine.Sy * m.UnderlinePosition;
            if (info.Decorate == TextDecoration.Overline) shift = info.Affine.Sy * (m.Ascent + m.Descent - m.UnderlinePosition);
            if (info.Decorate is TextDecoration.Overline or TextDecoration.Underline) Decorate(shift);
            surface ??= new DrawSurface(image);
            RenderLine(surface, line, offset, out _);
            image.Settle();
            if (info.Decorate == TextDecoration.LineThrough)
                Decorate(info.Affine.Sy * (height + m.UnderlinePosition + m.Descent * 2) / 2.0);

            void Decorate(double up)
            {
                DrawInfo rule = info.Clone();
                rule.Affine.Tx = offset.X;
                rule.Affine.Ty = offset.Y - up;
                PixelColor color = Written(info.Stroke.Alpha != 0 ? info.Stroke : info.Fill);
                bool faded = rule.StrokeAlpha != Quantum.Range && (rule.Compliance != Compliance.SVG || color.Alpha != 0);
                rule.Stroke = faded ? color with { Alpha = rule.StrokeAlpha } : color;
                Draw(rule, $"stroke-width {MvgReader.FormatG(m.UnderlineThickness)} line 0,0 {MvgReader.FormatG(m.Width)},0");
            }

            // The original passes the colour as "#RRGGBBAA" with as many bits as it was given in. That number is not known
            // here: it is 8 for a colour that fits into 8 bits, but also for rgb() with percentages.
            static PixelColor Written(in PixelColor c)
            {
                double unit = c.Red % 257.0 == 0 && c.Green % 257.0 == 0 && c.Blue % 257.0 == 0 ? 257.0 : 1.0;
                return c with { Red = Round(c.Red), Green = Round(c.Green), Blue = Round(c.Blue), Alpha = Round(c.Alpha) };
                double Round(double v) => Math.Floor(Math.Clamp(v, 0.0, Quantum.Range) / unit + 0.5) * unit;
            }

            void Draw(DrawInfo what, string text)
            {
                surface ??= new DrawSurface(image);
                MvgInterpreter.Render(surface, what, text, 0);
            }
        }
    }

    /// <summary>GetTypeMetrics() for one line.</summary>
    public static TextMetrics Measure(DrawInfo info)
    {
        CheckLength(info.Text ?? "");
        RenderLine(null, info, default, out TextMetrics m);
        return m;
    }

    private static double SixDecimals(double v) =>
        double.Parse(v.ToString("F6", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static void CheckLength(string text)
    {
        if (text.Length <= MaxGlyphs) return;
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
            if (++count > MaxGlyphs) throw new MagickException($"text glyph limit exceeded `{MaxGlyphs}'");
    }

    internal static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Split('\n', '\r');

    /// <summary>Position of line i for the gravity or alignment.</summary>
    private static PointD Offset((int Width, int Height) size, DrawInfo info, in TextMetrics m, double tx, double ty, int i, int lines, double height)
    {
        // The products that are added are fused, as the original's compiler does: what ends in .5 depends on it.
        Affine a = info.Affine;
        double w = size.Width, h = size.Height, rise = m.Ascent + m.Descent, half = rise - (lines - 1.0) * height;
        double stepX = i * a.Ry, stepY = i * a.Sy, backX = -a.Ry * (lines - 1.0), backY = -a.Sy * (lines - 1.0);
        PointD start = new(Fma(stepX, height, tx), Fma(stepY, height, ty));
        // An area of no size turns the offset around.
        if (size.Width == 0) tx = -tx;
        if (size.Height == 0) ty = -ty;
        double top = Fma(a.Sy, m.Ascent, Fma(stepY, height, ty + (m.Bounds.Y2 - m.Ascent)));
        double middle = Fma(stepY, height, ty + h / 2.0), bottom = Fma(stepY, height, -ty + h);
        double left = Fma(stepX, height, tx), center = Fma(stepX, height, tx + w / 2.0), right = Fma(stepX, height, -tx + w);
        double halfWidth = a.Sx * m.Width / 2.0, halfRise = a.Rx * m.Width / 2.0;
        PointD o = info.Gravity switch
        {
            Gravity.NorthWest => new(Fma(a.Ry, rise, left), top),
            Gravity.North => new(Fma(a.Ry, rise, center - halfWidth), top - halfRise),
            Gravity.NorthEast => new(Fma(a.Ry, rise, Fma(-a.Sx, m.Width, right)) - 1.0, Fma(-a.Rx, m.Width, top)),
            Gravity.West => new(left + a.Ry * half / 2.0, middle + a.Sy * half / 2.0),
            Gravity.Center => new(center - halfWidth + a.Ry * half / 2.0, middle - halfRise + a.Sy * half / 2.0),
            Gravity.East => new(Fma(-a.Sx, m.Width, right) + a.Ry * half / 2.0 - 1.0, Fma(-a.Rx, m.Width, middle) + a.Sy * half / 2.0),
            Gravity.SouthWest => new(Fma(backX, height, left), Fma(backY, height, bottom) + m.Descent),
            Gravity.South => new(center - halfWidth + backX * height / 2.0, Fma(backY, height, bottom - halfRise) + m.Descent),
            Gravity.SouthEast => new(Fma(backX, height, Fma(-a.Sx, m.Width, right)) - 1.0,
                Fma(backY, height, Fma(-a.Rx, m.Width, bottom)) + m.Descent),
            _ => start,
        };
        return info.Align switch
        {
            TextAlign.Left => start,
            TextAlign.Center => new(start.X - halfWidth, start.Y - halfRise),
            TextAlign.Right => new(Fma(-a.Sx, m.Width, start.X), Fma(-a.Rx, m.Width, start.Y)),
            _ => o,
        };

        static double Fma(double x, double y, double z) => Math.FusedMultiplyAdd(x, y, z);
    }

    /// <summary>FT_Request_Size(): point size and resolution to 26.6 pixels.</summary>
    private static FontSize OpenSize(DrawInfo info, out FontSource font)
    {
        if (info.Type is not { } type || type.Font != info.Font || type.Family != info.Family || type.Style != info.Style || type.Stretch != info.Stretch || type.Weight != info.Weight)
        {
            (string file, int index) = TypeCatalog.Select(info);
            info.Type = type = new(info.Font, info.Family, info.Style, info.Stretch, info.Weight, file, index);
        }
        font = FontSource.Open(type.File, type.Index);
        (double x, double y) = (72.0, 72.0);
        if (info.Density is not null)
        {
            GeometryFlags flags = Geometry.Parse(info.Density, out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) != 0) x = g.Rho;
            y = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : x;
        }
        long size = Math.Max((long)Math.Clamp(64.0 * info.PointSize, 0, int.MaxValue), 64);
        (long rx, long ry) = ((long)Math.Clamp(x, 0, uint.MaxValue), (long)Math.Clamp(y, 0, uint.MaxValue));
        if (rx == 0) rx = ry;
        if (ry == 0) ry = rx;
        return font.Size(Scale(size, rx), Scale(size, ry), info.Hinting, !info.TextAntialias);

        static int Scale(long size, long resolution)
        {
            long v = resolution == 0 ? size : (size * resolution + 36) / 72;
            return v <= 0x3FFFFFF ? (int)v : throw new MagickException("font size is out of range");
        }
    }

    /// <summary>RenderFreetype(): measures a line, and paints it when there is a surface.</summary>
    private static void RenderLine(DrawSurface? surface, DrawInfo info, PointD offset, out TextMetrics m)
    {
        FontSize size = OpenSize(info, out FontSource font);
        double perUnit = size.XPixelsPerEm * Quantum.SafeReciprocal(font.UnitsPerEm);
        m = new TextMetrics
        {
            Ascent = size.Ascender / 64.0, Descent = size.Descender / 64.0, Height = size.Height / 64.0,
            MaxAdvance = Math.Max(size.MaxAdvance / 64.0, 0), XPixelsPerEm = size.XPixelsPerEm, YPixelsPerEm = size.YPixelsPerEm,
            UnderlinePosition = font.UnderlinePosition * perUnit, UnderlineThickness = font.UnderlineThickness * perUnit,
        };
        if (size.Ascender == 0)
        {
            m.Ascent = size.YPixelsPerEm;
            if (size.Descender == 0) m.Descent = size.YPixelsPerEm / -3.5;
        }
        m.Bounds = new() { Y1 = m.Descent, X2 = m.Ascent + m.Descent, Y2 = m.Ascent + m.Descent };
        string text = info.Text ?? "";
        if (text.Length == 0) return;

        Affine a = info.Affine;
        (int xx, int yx, int xy, int yy) = (Fixed(a.Sx), Fixed(-a.Rx), Fixed(-a.Ry), Fixed(a.Sy));
        bool stroked = surface is not null && (info.Stroke.Alpha != 0 || info.StrokePattern is not null);
        int missing = font.Face.GetGlyphIndex(' ').Value;
        int kerning = (int)(64.0 * info.Kerning), interword = (int)(64.0 * info.InterwordSpacing);
        bool words = Math.Abs(info.InterwordSpacing) >= Quantum.Epsilon;
        long originX = 0;
        double width = 0;
        int lastGlyph = 0, code = 0;

        // Simple layout: one glyph per character and the kern table.
        StringRuneEnumerator runes = text.EnumerateRunes();
        bool more = runes.MoveNext();
        int index = more ? font.Face.GetGlyphIndex(runes.Current).Value : 0;
        while (more)
        {
            int character = runes.Current.Value;
            int layout = index, advance = (surface is null ? null : size.LoadBitmap(layout))?.Advance ?? size.Load(layout).Advance;
            more = runes.MoveNext();
            if (more)
            {
                index = font.Face.GetGlyphIndex(runes.Current).Value;
                if (font.HasKerning && index != 0 && layout != 0)
                    advance += (surface is not null && info.Direction == TextDirection.RightToLeft ? -1 : 1) * size.Kerning(layout, index);
            }
            int id = layout != 0 ? layout : missing;
            if (id != 0 && lastGlyph != 0) originX += kerning;
            GlyphBitmap? bitmap = surface is null || id == 0 ? null : size.LoadBitmap(id);
            Glyph glyph = bitmap is null ? size.Load(id) : Glyph.Empty;
            // A bitmap is not transformed, and only a monochrome one is moved to its place in the line.
            if (bitmap is not null) Paint(surface!, info, bitmap, offset with { X = offset.X + (bitmap.Mono ? originX / 64.0 : 0) });
            if (!glyph.IsEmpty)
            {
                if (glyph.MinX < m.Bounds.X1 && glyph.MinX != 0) m.Bounds.X1 = glyph.MinX;
                if (glyph.MinY < m.Bounds.Y1 && glyph.MinY != 0) m.Bounds.Y1 = glyph.MinY;
                if (glyph.MaxX > m.Bounds.X2 && glyph.MaxX != 0) m.Bounds.X2 = glyph.MaxX;
                if (glyph.MaxY > m.Bounds.Y2 && glyph.MaxY != 0) m.Bounds.Y2 = glyph.MaxY;
                if (surface is not null)
                {
                    Paint(surface, info, glyph, offset, FixedPoint.Multiply(originX, xx), FixedPoint.Multiply(originX, yx), xx, xy, yx, yy);
                    if (stroked) Stroke(surface, info, glyph, offset, originX / 64.0);
                }
            }
            if (words && IsSpace(character) && !IsSpace(code)) originX += interword;
            else originX += more ? advance : Math.Max(advance, glyph.MaxX);
            if (originX > width) width = originX;
            lastGlyph = id;
            code = character;
        }
        m.Origin.X = originX / 64.0;
        m.Bounds.X1 /= 64.0;
        m.Bounds.Y1 /= 64.0;
        m.Bounds.X2 /= 64.0;
        m.Bounds.Y2 /= 64.0;
        m.Width = Math.Ceiling(width / 64.0);

        static int Fixed(double v) => (int)(65536.0 * v + 0.5);
    }

    internal static bool IsSpace(int c) =>
        c is (>= 0x09 and <= 0x0D) or 0x20 or 0x85 or 0xA0 or 0x1680 or 0x180E or (>= 0x2000 and <= 0x200A) or 0x2028 or 0x2029
            or 0x202F or 0x205F or 0x3000;

    private static void Paint(DrawSurface surface, DrawInfo info, Glyph glyph, PointD offset, int dx, int dy, int xx, int xy, int yx, int yy)
    {
        Image image = surface.Image;
        (int X, int Y)[] rented = System.Buffers.ArrayPool<(int, int)>.Shared.Rent(glyph.Points.Length);
        Span<(int X, int Y)> points = rented.AsSpan(0, glyph.Points.Length);
        for (int i = 0; i < points.Length; i++)
        {
            (int x, int y) = glyph.Points[i];
            points[i] = (FixedPoint.Multiply(x, xx) + FixedPoint.Multiply(y, xy) + dx, FixedPoint.Multiply(x, yx) + FixedPoint.Multiply(y, yy) + dy);
        }
        for (int i = 0; i < points.Length; i++)
        {
            (int a, int b) = glyph.Middles[i];
            if (a >= 0) points[i] = ((points[a].X + points[b].X) >> 1, (points[a].Y + points[b].Y) >> 1);
        }
        int left = int.MaxValue, high = int.MinValue;
        foreach ((int x, int y) in points) (left, high) = (Math.Min(left, x), Math.Max(high, y));
        // Rounding happens at the bitmap's corner and in each row, which matters when the offset ends in .5 but for the last bit.
        left >>= 6;
        high = (high + 63) >> 6;
        int column = PrimitivePainter.Round(offset.X + left) - left, row = PrimitivePainter.Round(offset.Y - high) + high;
        GlyphRasterizer raster = s_rasterizer ??= new GlyphRasterizer();
        // Row r of the image shows grid row (row - 1 - r).
        int spare = column + left < 0 ? 1 : 0;
        bool visible = raster.Render(glyph.Verbs, points, glyph.Overlap, -column - spare, row - image.Height, image.Width - column + spare, row);
        System.Buffers.ArrayPool<(int, int)>.Shared.Return(rented);
        if (!visible) return;

        Columns(surface, info, offset.X + left, raster.Left - left, raster.Width, raster.Height,
            y => PrimitivePainter.Round(offset.Y - high + (high - 1 - raster.Bottom - y)), y => raster.Row(y));
    }

    private static void Paint(DrawSurface surface, DrawInfo info, GlyphBitmap bitmap, PointD at)
    {
        double x = at.X + bitmap.Left, y = at.Y - bitmap.Top;
        Columns(surface, info, x, 0, bitmap.Width, bitmap.Height, i => PrimitivePainter.Round(y + i), i => bitmap.Coverage.AsSpan(i * bitmap.Width, bitmap.Width));
    }

    /// <summary>
    /// Paints the columns of a glyph's bitmap that are inside the image. Where the bitmap starts left of the image, the original
    /// rounds the place of each column, which at a tie can leave one out or put two on top of each other.
    /// </summary>
    /// <param name="x">Where the bitmap starts.</param>
    /// <param name="from">The column of the bitmap that the coverage starts with.</param>
    private static void Columns(DrawSurface surface, DrawInfo info, double x, int from, int width, int height, Func<int, int> rowOf,
        ByteRow coverageOf)
    {
        int corner = PrimitivePainter.Round(x);
        for (int k = 0, n; k < width; k += n)
        {
            n = width - k;
            int at = corner + from + k;
            if (corner < 0)
            {
                at = PrimitivePainter.Round(x + (from + k));
                n = 1;
                while (k + n < width && PrimitivePainter.Round(x + (from + k + n)) == at + n) n++;
            }
            int start = k + Math.Max(-at, 0), count = Math.Min(k + n, k + surface.Image.Width - at) - start;
            if (count > 0) Rows(surface, info, count, height, at + start - k, rowOf, y => coverageOf(y).Slice(start, count));
        }
    }

    private delegate ReadOnlySpan<byte> ByteRow(int y);

    /// <summary>Paints rows of coverage starting at column <paramref name="first"/>. Rows outside of the image are skipped.</summary>
    private static void Rows(DrawSurface surface, DrawInfo info, int width, int height, int first, Func<int, int> rowOf, ByteRow coverageOf)
    {
        Image image = surface.Image;
        bool erase = info.Fill.Alpha == 0 && info.FillPattern is null && info.Stroke.Alpha == 0 && info.StrokePattern is null;
        if (erase) surface.Opaque = false;
        int channels = image.Channels;
        Vector256<double> color = surface.Samples(info.Fill);
        double alpha = info.Fill.Alpha;
        float[]? old = surface.Masked ? new float[width * channels] : null;
        for (int y = 0; y < height; y++)
        {
            int target = rowOf(y);
            if ((uint)target >= (uint)image.Height) continue;
            ReadOnlySpan<byte> coverage = coverageOf(y);
            Span<float> pixels = image.MutableRow(target).Slice(first * channels, coverage.Length * channels);
            if (old is not null) pixels.CopyTo(old);
            for (int x = 0, i = 0; x < coverage.Length; x++, i += channels)
            {
                int c = coverage[x];
                if (c == 0 && surface.Opaque) continue;
                double opacity = c / 255.0;
                if (!info.TextAntialias) opacity = opacity >= 0.5 ? 1.0 : 0.0;
                Span<float> q = pixels.Slice(i, channels);
                if (erase)
                {
                    double da = Math.FusedMultiplyAdd(-Quantum.Scale, q[^1], 1.0);
                    q[^1] = (float)((1.0 - DrawSurface.RoundToUnity(Math.FusedMultiplyAdd(-opacity, da, opacity + da))) * Quantum.Range);
                }
                else if (info.FillPattern is { } pattern)
                {
                    PixelColor f = PolygonRasterizer.Pattern(pattern, info.FillAlpha, first + x, target);
                    DrawSurface.CompositeOver(q, surface.Samples(f), opacity * f.Alpha);
                }
                else DrawSurface.CompositeOver(q, color, opacity * alpha);
            }
            if (old is not null) surface.ApplyMasks(old, pixels, first, target);
        }
    }

    /// <summary>Draws the glyph's outline as a path, which strokes it, and fills it once more.</summary>
    private static void Stroke(DrawSurface surface, DrawInfo info, Glyph glyph, PointD offset, double tx)
    {
        StringBuilder path = new("path '");
        int p = 0;
        foreach (OutlineVerb v in glyph.Verbs)
        {
            path.Append(v switch { OutlineVerb.MoveTo => 'M', OutlineVerb.LineTo => 'L', OutlineVerb.QuadTo => 'Q', _ => 'C' });
            int count = v switch { OutlineVerb.QuadTo => 2, OutlineVerb.CurveTo => 3, _ => 1 };
            for (int i = 0; i < count; i++, p++)
            {
                if (i > 0) path.Append(' ');
                path.Append(MvgReader.FormatG(tx + glyph.Points[p].X / 64.0)).Append(',').Append(MvgReader.FormatG(-glyph.Points[p].Y / 64.0));
            }
        }
        path.Append('\'');
        DrawInfo outline = info.Clone();
        outline.DashPattern = null;
        outline.LineJoin = LineJoin.Round;
        outline.Affine.Tx = offset.X;
        outline.Affine.Ty = offset.Y;
        MvgInterpreter.Render(surface, outline, path.ToString(), 0);
    }
}
