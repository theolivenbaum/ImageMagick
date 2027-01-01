using System.Collections.Concurrent;
using HarfBuzz;
using HarfBuzz.Raster.Hinting;

namespace MagickSharp.Operators.Drawing;

/// <summary>A scaled outline in 26.6 pixels, Y up, in the order FT_Outline_Decompose() walks it.</summary>
internal sealed class Glyph
{
    public static readonly Glyph Empty = new() { Verbs = [], Points = [] };

    public required OutlineVerb[] Verbs;

    /// <summary>One point per move or line, two per conic, three per cubic. The closing line is explicit.</summary>
    public required (int X, int Y)[] Points;

    /// <summary>
    /// Points that are not in the font but halfway between the control points at these two indexes, or -1. They have to be
    /// computed again after a transform, because rounding depends on where the outline is.
    /// </summary>
    public (int A, int B)[] Middles = [];
    public int Advance;

    /// <summary>The font marks the contours as overlapping, which FreeType renders with 4x4 oversampling.</summary>
    public bool Overlap;

    /// <summary>FT_Outline_Get_BBox(): exact extrema of the curves.</summary>
    public int MinX, MinY, MaxX, MaxY;

    public bool IsEmpty => Verbs.Length == 0;
}

/// <summary>
/// A font scaled like FT_Set_Char_Size(), loading glyphs like FT_LOAD_TARGET_LIGHT: the automatic hinter moves points
/// vertically only and advances are whole pixels. Glyphs are cached. Thread-safe.
/// </summary>
internal sealed class FontSize
{
    private const int MaxCachedGlyphs = 4096;

    private readonly FontSource _font;
    private readonly ConcurrentDictionary<int, Glyph> _glyphs = new();
    private readonly GlyphHinter _hinter = new();
    private readonly Lock _lock = new();
    private readonly int _xScale, _yScale;

    private readonly Strike? _strike;

    /// <summary>
    /// The glyph's bitmap for painting, when the font has bitmaps of this size. Measuring never uses them. In a font without
    /// outlines a missing glyph is an empty bitmap.
    /// </summary>
    public GlyphBitmap? LoadBitmap(int glyph)
    {
        if (_strike is not { } strike) return null;
        return _font.Bitmaps!.ReadGlyph(strike, glyph)
            ?? (_font.Scalable ? null : new(0, 0, 0, 0, FixedPoint.Round(FixedPoint.Multiply(_font.Face.GetAdvanceWidth(new((ushort)glyph)), _xScale)), [], false));
    }

    /// <summary>Requested size in 26.6 pixels.</summary>
    public readonly int Width, HeightPerEm;
    public readonly bool Hinted, Mono;

    public readonly int XPixelsPerEm, YPixelsPerEm;

    /// <summary>Face metrics in 26.6 pixels, rounded outwards to whole pixels.</summary>
    public readonly int Ascender, Descender, Height, MaxAdvance;

    public FontSize(FontSource font, int width, int height, bool hinted, bool mono, Strike? strike)
    {
        _hinter.Mode = mono ? HintingMode.Mono : HintingMode.Light;
        (_font, Width, HeightPerEm, Hinted, Mono) = (font, width, height, hinted, mono);
        _xScale = FixedPoint.Divide(width, font.UnitsPerEm);
        _yScale = FixedPoint.Divide(height, font.UnitsPerEm);
        XPixelsPerEm = (width + 32) >> 6;
        YPixelsPerEm = (height + 32) >> 6;
        if (XPixelsPerEm > ushort.MaxValue || YPixelsPerEm > ushort.MaxValue) throw new MagickException("font size is out of range");
        Ascender = FixedPoint.Ceiling(FixedPoint.Multiply(font.Ascender, _yScale));
        Descender = FixedPoint.Floor(FixedPoint.Multiply(font.Descender, _yScale));
        Height = FixedPoint.Round(FixedPoint.Multiply(font.Height, _yScale));
        MaxAdvance = FixedPoint.Round(FixedPoint.Multiply(font.MaxAdvance, _xScale));
        _strike = strike;
        if (strike is { } s && !font.Scalable) (Ascender, Descender, Height, MaxAdvance) = (s.Ascender, s.Descender, s.Height, s.MaxAdvance);
    }

    /// <summary>FT_Get_Kerning() with ft_kerning_default: damped below 25 pixels per em and rounded to whole pixels.</summary>
    public int Kerning(int left, int right)
    {
        int k = FixedPoint.Multiply(_font.Kerning(left, right), _xScale);
        if (XPixelsPerEm < 25) k = FixedPoint.MultiplyDivide(k, XPixelsPerEm, 25);
        return FixedPoint.Round(k);
    }

    public Glyph Load(int glyph)
    {
        if (_glyphs.TryGetValue(glyph, out Glyph? g)) return g;
        lock (_lock)
        {
            if (_glyphs.TryGetValue(glyph, out g)) return g;
            if (_glyphs.Count >= MaxCachedGlyphs) _glyphs.Clear();
            g = Create(glyph);
            _glyphs[glyph] = g;
            return g;
        }
    }

    private Glyph Create(int index)
    {
        // Measuring text of a font without outlines finds nothing.
        if (!_font.Scalable) return Glyph.Empty;
        GlyphId id = new((ushort)index);
        int advance = FixedPoint.Multiply(_font.Face.GetAdvanceWidth(id), _xScale);
        if (Hinted) advance = FixedPoint.Round(advance);
        if (_font.Composites is { } composites && composites.TryGetValue(index, out (int Letter, int Accent) parts))
        {
            Glyph a = Create(parts.Letter), b = Create(parts.Accent);
            Glyph both = new() { Verbs = [.. a.Verbs, .. b.Verbs], Points = [.. a.Points, .. b.Points], Advance = advance };
            both.Middles = new (int, int)[both.Points.Length];
            both.Middles.AsSpan().Fill((-1, -1));
            if (!both.IsEmpty) Measure(both);
            return both;
        }
        GlyphBuilder builder = new(), wide = new();
        if (Hinted && GlyphHinter.Supports(_font.Face))
        {
            if (!_hinter.TryGetOutline(_font.Face, id, HeightPerEm / 64f, out HintedOutline? outline)) return new Glyph { Verbs = [], Points = [], Advance = advance };
            if (Mono && outline.Advance != 0) advance = FixedPoint.Round(outline.Advance);
            outline.Emit(ref builder);
            if (Mono && Width != HeightPerEm && _hinter.TryGetOutline(_font.Face, id, Width / 64f, out HintedOutline? other))
            {
                // The hinter knows one scale only, so X and the advance come from a second run with that of X.
                if (other.Advance != 0) advance = FixedPoint.Round(other.Advance);
                wide = new();
                other.Emit(ref wide);
            }
        }
        else
        {
            builder.Fixed = true;
            _font.Face.GetGlyphOutline(id, ref builder);
        }
        bool overlap = false;
        List<bool[]>? flags = _font.Flags?.Contours(index, out overlap);
        if (builder.Fixed && _font.Points?.Scale(index, _xScale, _yScale) is { } scaled)
        {
            Glyph exact = new() { Verbs = [.. scaled.Verbs], Points = [.. scaled.Points], Advance = advance, Overlap = overlap };
            if (exact.IsEmpty) return exact;
            FindMiddles(exact, flags);
            Measure(exact);
            return exact;
        }
        Glyph glyph = builder.Finish(advance, overlap);
        if (glyph.IsEmpty) return glyph;
        if (wide.Finish(0, false) is { } second && second.Points.Length == glyph.Points.Length)
            for (int i = 0; i < second.Points.Length; i++) glyph.Points[i].X = second.Points[i].X;
        FindMiddles(glyph, flags);
        if (builder.Fixed) Scale(glyph, glyph, scaleY: true);
        else if (Width != HeightPerEm)
        {
            // The hinter knows one scale only. Light hinting leaves X alone, so it can come from the font's own outline.
            GlyphBuilder original = new() { Fixed = true };
            if (_font.Face.GetGlyphOutline(id, ref original) && original.Finish(0, false) is { } plain && plain.Points.Length == glyph.Points.Length)
                Scale(plain, glyph, scaleY: false);
        }
        Measure(glyph);
        return glyph;
    }

    /// <summary>Scales coordinates in font units, and puts implied points halfway between the results.</summary>
    private void Scale(Glyph source, Glyph target, bool scaleY)
    {
        (int X, int Y)[] points = target.Points;
        for (int i = 0; i < points.Length; i++)
        {
            points[i].X = FixedPoint.Multiply(source.Points[i].X, _xScale);
            if (scaleY) points[i].Y = FixedPoint.Multiply(source.Points[i].Y, _yScale);
        }
        for (int i = 0; i < points.Length; i++)
        {
            (int a, int b) = target.Middles[i];
            if (a >= 0) points[i] = ((points[a].X + points[b].X) / 2, (points[a].Y + points[b].Y) / 2);
        }
    }

    private struct GlyphBuilder() : IGlyphOutlineSink
    {
        private readonly List<OutlineVerb> _verbs = [];
        private readonly List<(int X, int Y)> _points = [];
        private (int X, int Y) _start;

        /// <summary>Coordinates are font units, not pixels.</summary>
        public bool Fixed;

        private readonly void Add(float x, float y) =>
            _points.Add(Fixed ? ((int)x, (int)y) : ((int)Math.Round(x * 64.0), (int)Math.Round(y * 64.0)));

        public void MoveTo(float x, float y)
        {
            Add(x, y);
            _start = _points[^1];
            _verbs.Add(OutlineVerb.MoveTo);
        }

        public readonly void LineTo(float x, float y)
        {
            Add(x, y);
            _verbs.Add(OutlineVerb.LineTo);
        }

        public readonly void QuadraticTo(float cx, float cy, float x, float y)
        {
            Add(cx, cy);
            Add(x, y);
            _verbs.Add(OutlineVerb.QuadTo);
        }

        public readonly void CubicTo(float c1x, float c1y, float c2x, float c2y, float x, float y)
        {
            Add(c1x, c1y);
            Add(c2x, c2y);
            Add(x, y);
            _verbs.Add(OutlineVerb.CurveTo);
        }

        public readonly void Close()
        {
            // A contour of a single point also gets its line; strokes show it as a dot.
            if (_verbs.Count == 0 || (_points[^1] == _start && _verbs[^1] != OutlineVerb.MoveTo)) return;
            _points.Add(_start);
            _verbs.Add(OutlineVerb.LineTo);
        }

        public readonly Glyph Finish(int advance, bool overlap) =>
            new() { Verbs = [.. _verbs], Points = [.. _points], Advance = advance, Overlap = overlap };
    }

    /// <summary>
    /// Finds the points that TrueType implies between two control points. Without the font's own flags, a point exactly in
    /// the middle counts as implied; one that is real after all then moves by at most 1/64 pixel.
    /// </summary>
    private static void FindMiddles(Glyph g, List<bool[]>? flags)
    {
        (int X, int Y)[] points = g.Points;
        g.Middles = new (int, int)[points.Length];
        g.Middles.AsSpan().Fill((-1, -1));
        int contour = -1;
        for (int i = 0, p = 0; i < g.Verbs.Length;)
        {
            // One contour: verbs [i, end) and points [p, ...).
            int end = i + 1, conics = 0;
            for (; end < g.Verbs.Length && g.Verbs[end] != OutlineVerb.MoveTo; end++)
                if (g.Verbs[end] == OutlineVerb.QuadTo) conics++;
            contour++;
            bool[]? on = null;
            if (flags is not null)
            {
                while (contour < flags.Count && flags[contour].Length == 0) contour++;
                if (contour < flags.Count && flags[contour].AsSpan().Count(false) == conics) on = flags[contour];
            }
            int start = p++, conic = -1;
            for (int v = i + 1; v < end; v++)
            {
                if (g.Verbs[v] != OutlineVerb.QuadTo)
                {
                    p += g.Verbs[v] == OutlineVerb.CurveTo ? 3 : 1;
                    continue;
                }
                p += 2;
                bool last = v + 1 == end;
                // The matching control point in the font.
                if (on is not null) for (conic++; on[conic]; conic++) { }
                if (last ? g.Verbs[i + 1] != OutlineVerb.QuadTo : g.Verbs[v + 1] != OutlineVerb.QuadTo) continue;
                int next = last ? start + 1 : p;
                if (on is not null)
                {
                    if (on[(conic + 1) % on.Length]) continue;
                }
                else if (points[p - 1] != ((points[p - 2].X + points[next].X) / 2, (points[p - 2].Y + points[next].Y) / 2)) continue;
                g.Middles[p - 1] = (p - 2, next);
                if (last) g.Middles[start] = g.Middles[p - 1];
            }
            i = end;
        }
    }

    private static void Measure(Glyph g)
    {
        (int minX, int minY, int maxX, int maxY) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
        // First all points on the curves, then the extrema of curves whose control points stick out.
        int p = 0;
        foreach (OutlineVerb v in g.Verbs)
        {
            p += v switch { OutlineVerb.QuadTo => 2, OutlineVerb.CurveTo => 3, _ => 1 };
            (int x, int y) = g.Points[p - 1];
            (minX, maxX) = (Math.Min(minX, x), Math.Max(maxX, x));
            (minY, maxY) = (Math.Min(minY, y), Math.Max(maxY, y));
        }
        p = 0;
        foreach (OutlineVerb v in g.Verbs)
        {
            switch (v)
            {
                case OutlineVerb.QuadTo:
                {
                    (var a, var b, var c) = (g.Points[p - 1], g.Points[p], g.Points[p + 1]);
                    if (b.X < minX || b.X > maxX) Conic(a.X, b.X, c.X, ref minX, ref maxX);
                    if (b.Y < minY || b.Y > maxY) Conic(a.Y, b.Y, c.Y, ref minY, ref maxY);
                    p += 2;
                    break;
                }
                case OutlineVerb.CurveTo:
                {
                    (var a, var b, var c, var d) = (g.Points[p - 1], g.Points[p], g.Points[p + 1], g.Points[p + 2]);
                    if (Math.Min(b.X, c.X) < minX || Math.Max(b.X, c.X) > maxX) Cubic(a.X, b.X, c.X, d.X, ref minX, ref maxX);
                    if (Math.Min(b.Y, c.Y) < minY || Math.Max(b.Y, c.Y) > maxY) Cubic(a.Y, b.Y, c.Y, d.Y, ref minY, ref maxY);
                    p += 3;
                    break;
                }
                default: p++; break;
            }
        }
        (g.MinX, g.MinY, g.MaxX, g.MaxY) = (minX, minY, maxX, maxY);

        static void Conic(int a, int b, int c, ref int min, ref int max)
        {
            int v = b + FixedPoint.MultiplyDivide(a - b, c - b, a - b + (c - b));
            if (v < min) min = v;
            if (v > max) max = v;
        }

        static void Cubic(int a, int b, int c, int d, ref int min, ref int max)
        {
            if (b > max || c > max) max += Peak(a - max, b - max, c - max, d - max);
            if (b < min || c < min) min -= Peak(min - a, min - b, min - c, min - d);
        }
    }

    /// <summary>cubic_peak(): the maximum of a cubic above 0 by bisection.</summary>
    private static int Peak(long a, long b, long c, long d)
    {
        long peak = 0;
        int shift = 27 - (int)long.Log2(Math.Abs(a) | Math.Abs(b) | Math.Abs(c) | Math.Abs(d));
        if (shift > 0)
        {
            shift = Math.Min(shift, 2);
            (a, b, c, d) = (a << shift, b << shift, c << shift, d << shift);
        }
        else (a, b, c, d) = (a >> -shift, b >> -shift, c >> -shift, d >> -shift);
        while (b > 0 || c > 0)
        {
            if (a + b > c + d)
            {
                d += c;
                c += b;
                b += a;
                d += c;
                c += b;
                d = (d + c) >> 3;
                c >>= 2;
                b >>= 1;
            }
            else
            {
                a += b;
                b += c;
                c += d;
                a += b;
                b += c;
                a = (a + b) >> 3;
                b >>= 2;
                c >>= 1;
            }
            if (a == b && a >= c)
            {
                peak = a;
                break;
            }
            if (c == d && b <= d)
            {
                peak = d;
                break;
            }
        }
        return (int)(shift > 0 ? peak >> shift : peak << -shift);
    }
}
