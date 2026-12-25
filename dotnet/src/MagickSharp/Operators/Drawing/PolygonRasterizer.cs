using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// DrawPolygonPrimitive(). MagickCore evaluates GetFillAlpha() for every pixel of the bounding box against every edge.
/// The coverage it computes depends only on (a) the winding number and (b) the squared distance to the nearest segment,
/// and (b) matters only within a pixel or a stroke width of the outline. So for each row this finds the exact crossing
/// column of each edge, takes minimum distances in the short intervals around segments, and fills the rest as solid runs.
/// </summary>
internal sealed class PolygonRasterizer
{
    private static readonly ConcurrentBag<Scratch> Pool = [];

    private readonly Polygon _polygon = new();

    private sealed class Scratch
    {
        /// <summary>Squared distance to the nearest edge (Fill) or stroked edge (Stroke); infinite between rows.</summary>
        public double[] Fill = [], Stroke = [];
        public int[] Active = new int[32], High = new int[32];
        public int[] CrossX = new int[32], CrossDelta = new int[32];
        public int[] From = new int[32], To = new int[32];
        public float[] Saved = [];

        public void Resize(int width, int edges)
        {
            if (Fill.Length < width)
            {
                Fill = new double[width];
                Stroke = new double[width];
                Fill.AsSpan().Fill(double.PositiveInfinity);
                Stroke.AsSpan().Fill(double.PositiveInfinity);
            }
            if (Active.Length < edges)
            {
                int n = Math.Max(edges, Active.Length * 2);
                Active = new int[n];
                High = new int[n];
                CrossX = new int[n];
                CrossDelta = new int[n];
            }
        }
    }

    /// <summary>What to paint: colours or patterns, and the stroke radius.</summary>
    private readonly struct Job(DrawSurface surface, DrawInfo info, bool fill, double mid, int x1, int y1, int x2, int y2)
    {
        public readonly DrawSurface Surface = surface;
        public readonly DrawInfo Info = info;
        public readonly bool Fill = fill;
        public readonly double Mid = mid;
        public readonly int X1 = x1, Y1 = y1, X2 = x2, Y2 = y2;
        public readonly bool Stroke = info.StrokePattern is not null || info.Stroke.Alpha != 0;
        public readonly bool FillVisible = fill && (info.FillPattern is not null || info.Fill.Alpha != 0);
        public readonly Vector256<double> FillColor = surface.Samples(info.Fill), StrokeColor = surface.Samples(info.Stroke);
    }

    /// <summary>Fills and thinly strokes the polygon whose points start at <paramref name="primitives"/>[0].</summary>
    public void Draw(DrawSurface surface, DrawInfo info, ReadOnlySpan<PrimitiveInfo> primitives)
    {
        if (primitives[0].Coordinates <= 1) return;
        Image image = surface.Image;
        _polygon.Build(primitives);
        if (_polygon.EdgeCount == 0) return;
        bool fill = primitives[0].Method is PaintMethod.FillToBorder or PaintMethod.Floodfill;
        double mid = info.Affine.Expansion * info.StrokeWidth / 2.0;

        ReadOnlySpan<Edge> edges = _polygon.Edges.AsSpan(0, _polygon.EdgeCount);
        double x1 = edges[0].X1, y1 = edges[0].Y1, x2 = edges[0].X2, y2 = edges[0].Y2;
        foreach (ref readonly Edge e in edges[1..])
        {
            if (e.X1 < x1) x1 = e.X1;
            if (e.Y1 < y1) y1 = e.Y1;
            if (e.X2 > x2) x2 = e.X2;
            if (e.Y2 > y2) y2 = e.Y2;
        }
        x1 -= mid + 1.0;
        y1 -= mid + 1.0;
        x2 += mid + 1.0;
        y2 += mid + 1.0;
        if (x1 >= image.Width || y1 >= image.Height || x2 <= 0.0 || y2 <= 0.0) return;
        Job job = new(surface, info, fill, mid,
            (int)Math.Ceiling(Clamp(x1, image.Width) - 0.5), (int)Math.Ceiling(Clamp(y1, image.Height) - 0.5),
            (int)Math.Floor(Clamp(x2, image.Width) + 0.5), (int)Math.Floor(Clamp(y2, image.Height) + 0.5));
        if (!job.Stroke && !job.FillVisible && surface.Opaque && !surface.Masked) return;

        int rows = job.Y2 - job.Y1 + 1;
        // Solid runs are cheap, so a row costs about half its samples plus work around the outline.
        long cost = (job.X2 - job.X1 + 1) * 2L + edges.Length * 32L;
        if (RowParallel.ThreadCount(rows, cost) == 1) DrawRows(job, 0, rows);
        else
        {
            Job shared = job;
            RowParallel.ForRange(rows, cost, (from, to) => DrawRows(shared, from, to));
        }

        static double Clamp(double v, int size) => v < 0.0 ? 0.0 : v >= size - 1.0 ? size - 1.0 : v;
    }

    private void DrawRows(in Job job, int from, int to)
    {
        if (!Pool.TryTake(out Scratch? scratch)) scratch = new Scratch();
        scratch.Resize(job.Surface.Image.Width, _polygon.EdgeCount);
        ReadOnlySpan<Edge> edges = _polygon.Edges.AsSpan(0, _polygon.EdgeCount);
        ReadOnlySpan<PointD> points = _polygon.Points;
        int[] active = scratch.Active, high = scratch.High;
        double margin = job.Mid + 0.5;
        int activeCount = 0, next = 0;
        for (int row = from; row < to; row++)
        {
            double y = job.Y1 + row;
            for (; next < edges.Length && !(y <= edges[next].Y1 - job.Mid - 0.5); next++)
            {
                active[activeCount] = next;
                high[activeCount++] = 1;
            }
            int kept = 0;
            for (int k = 0; k < activeCount; k++)
            {
                if (y > edges[active[k]].Y2 + margin) continue;
                active[kept] = active[k];
                high[kept++] = high[k];
            }
            activeCount = kept;
            DrawRow(job, scratch, edges, points, activeCount, job.Y1 + row);
        }
        Pool.Add(scratch);
    }

    private static void DrawRow(in Job job, Scratch scratch, ReadOnlySpan<Edge> edges, ReadOnlySpan<PointD> points,
        int activeCount, int row)
    {
        double y = row, mid = job.Mid;
        int crossings = 0, touched = 0;
        double radius = Math.Max(job.Stroke ? mid + 0.75 : 0.0, job.FillVisible ? 1.0 : 0.0);
        for (int k = 0; k < activeCount; k++)
        {
            ref readonly Edge e = ref edges[scratch.Active[k]];
            ReadOnlySpan<PointD> p = points.Slice(e.First, e.Count);
            bool stroke = job.Stroke && !e.Ghost;
            int i = scratch.High[k];
            if (radius > 0 && (stroke || job.FillVisible))
            {
                double low = e.X1 - mid - 0.5, top = e.X2 + mid + 0.5;
                int x1 = low < job.X1 ? job.X1 : low >= job.X2 ? int.MaxValue : (int)Math.Floor(low) + 1;
                int x2 = top >= job.X2 ? job.X2 : top < job.X1 ? int.MinValue : (int)Math.Floor(top);
                bool first = true;
                for (int s = i; s < p.Length; s++)
                {
                    if (y <= p[s - 1].Y - mid - 0.5) break;
                    if (y > p[s].Y + mid + 0.5) continue;
                    if (first) i = scratch.High[k] = s;
                    first = false;
                    if (x1 > x2) break;
                    Interval(p[s - 1], p[s], y, radius, x1, x2, out int a, out int b);
                    if (a > b) continue;
                    Touch(scratch, ref touched, a, b);
                    if (job.FillVisible)
                        Distances(p[s - 1], p[s], y, a, scratch.Fill.AsSpan(a, b - a + 1), stroke ? scratch.Stroke.AsSpan(a, b - a + 1) : default);
                    else Distances(p[s - 1], p[s], y, a, scratch.Stroke.AsSpan(a, b - a + 1), default);
                }
            }
            if (!job.FillVisible || y <= e.Y1 || y > e.Y2) continue;
            for (; i < p.Length - 1; i++)
                if (y <= p[i].Y) break;
            scratch.CrossX[crossings] = Crossing(e, p[i - 1], p[i], y, job.X1, job.X2);
            scratch.CrossDelta[crossings++] = e.Up ? 1 : -1;
        }
        if (crossings > 1) SortPairs(scratch.CrossX.AsSpan(0, crossings), scratch.CrossDelta.AsSpan(0, crossings));
        touched = MergeTouched(scratch, touched);
        if (touched == 0 && crossings == 0 && job.Surface.Opaque) return;

        DrawSurface surface = job.Surface;
        int channels = surface.Image.Channels;
        Span<float> all = surface.Image.MutableRow(row);
        Span<float> box = all.Slice(job.X1 * channels, (job.X2 - job.X1 + 1) * channels);
        if (surface.Masked)
        {
            if (scratch.Saved.Length < box.Length) scratch.Saved = new float[box.Length];
            box.CopyTo(scratch.Saved);
        }
        if (!surface.Opaque) ClearTransparent(box, channels);

        // Walk the row: solid runs between the touched intervals, per-pixel coverage inside them.
        int c = 0, winding = 0, x = job.X1;
        for (int t = 0; t <= touched; t++)
        {
            int stop = t < touched ? scratch.From[t] : job.X2 + 1;
            while (x < stop)
            {
                for (; c < crossings && scratch.CrossX[c] <= x; c++) winding += scratch.CrossDelta[c];
                int end = c < crossings ? Math.Min(scratch.CrossX[c], stop) : stop;
                if (job.FillVisible && Inside(job.Info.FillRule, winding)) Run(job, all, x, end, row);
                x = end;
            }
            if (t == touched) break;
            stop = scratch.To[t] + 1;
            Span<double> fill = scratch.Fill.AsSpan(x, stop - x), stroke = scratch.Stroke.AsSpan(x, stop - x);
            for (int n = 0; n < fill.Length; n++, x++)
            {
                for (; c < crossings && scratch.CrossX[c] <= x; c++) winding += scratch.CrossDelta[c];
                double fillAlpha = !job.FillVisible ? 0.0 : Inside(job.Info.FillRule, winding) ? 1.0 : FillCoverage(fill[n]);
                double strokeAlpha = job.Stroke ? StrokeCoverage(stroke[n], mid) : 0.0;
                if (fillAlpha == 0.0 && strokeAlpha == 0.0) continue;
                if (!job.Info.StrokeAntialias)
                {
                    fillAlpha = fillAlpha >= 1.0 / 3.0 ? 1.0 : 0.0;
                    strokeAlpha = strokeAlpha >= 1.0 / 3.0 ? 1.0 : 0.0;
                }
                Span<float> q = all.Slice(x * channels, channels);
                if (fillAlpha != 0.0)
                {
                    if (job.Info.FillPattern is { } pattern)
                    {
                        PixelColor f = Pattern(pattern, job.Info.FillPatternOffset, job.Info.FillAlpha, x - job.X1, row - job.Y1);
                        DrawSurface.CompositeOver(q, surface.Samples(f), fillAlpha * f.Alpha);
                    }
                    else DrawSurface.CompositeOver(q, job.FillColor, fillAlpha * job.Info.Fill.Alpha);
                }
                if (strokeAlpha != 0.0)
                {
                    if (job.Info.StrokePattern is { } pattern)
                    {
                        PixelColor f = Pattern(pattern, default, job.Info.StrokeAlpha, x - job.X1, row - job.Y1);
                        DrawSurface.CompositeOver(q, surface.Samples(f), strokeAlpha * f.Alpha);
                    }
                    else DrawSurface.CompositeOver(q, job.StrokeColor, strokeAlpha * job.Info.Stroke.Alpha);
                }
            }
            fill.Fill(double.PositiveInfinity);
            stroke.Fill(double.PositiveInfinity);
        }
        if (surface.Masked) surface.ApplyMasks(scratch.Saved.AsSpan(0, box.Length), box, job.X1, row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Inside(FillRule rule, int winding) => rule != FillRule.NonZero ? (winding & 1) != 0 : winding != 0;

    /// <summary>Coverage of a pixel outside the polygon at the given squared distance from it.</summary>
    private static double FillCoverage(double distance)
    {
        if (distance > 1.0) return 0.0;
        if (distance <= 0.0) return 1.0;
        double beta = Math.Abs(distance - 1.0) >= Quantum.Epsilon ? Math.Sqrt(distance) : 1.0;
        return (beta - 1.0) * (beta - 1.0);
    }

    private static double StrokeCoverage(double distance, double mid)
    {
        double alpha = mid + 0.5;
        if (!(distance <= (alpha + 0.25) * (alpha + 0.25))) return 0.0;
        alpha = mid - 0.5;
        if (distance <= (alpha + 0.25) * (alpha + 0.25)) return 1.0;
        double beta = Math.Abs(distance - 1.0) >= Quantum.Epsilon ? Math.Sqrt(distance) : 1.0;
        alpha = beta - mid - 0.5;
        return (alpha - 0.25) * (alpha - 0.25);
    }

    /// <summary>Columns in [x1, x2] that may lie within <paramref name="radius"/> of the segment on row y (a superset).</summary>
    private static void Interval(PointD p, PointD q, double y, double radius, int x1, int x2, out int a, out int b)
    {
        const double slack = 1e-3;
        double reach = radius + slack, dy = q.Y - p.Y, dx = q.X - p.X;
        double from = p.X, to = q.X;
        (a, b) = (1, 0);
        if (p.Y > y + reach || q.Y < y - reach) return;
        if (dy > reach)
        {
            // Long steep segments: only the part within the band around the row counts.
            if (p.Y < y - reach) from = p.X + dx * ((y - reach - p.Y) / dy);
            if (q.Y > y + reach) to = p.X + dx * ((y + reach - p.Y) / dy);
        }
        double low = Math.Min(from, to) - reach, top = Math.Max(from, to) + reach;
        if (!(low <= x2 && top >= x1)) return;
        a = low <= x1 ? x1 : (int)Math.Floor(low);
        b = top >= x2 ? x2 : (int)Math.Floor(top) + 1;
        if (b > x2) b = x2;
    }

    /// <summary>First column in [x1, x2 + 1] that the winding test counts as right of the edge.</summary>
    private static int Crossing(in Edge e, PointD q, PointD r, double y, int x1, int x2)
    {
        double a = (r.X - q.X) * (y - q.Y), dy = r.Y - q.Y;
        double estimate = Math.Ceiling(q.X + a / dy);
        int x = !(estimate > x1) ? x1 : estimate > x2 ? x2 + 1 : (int)estimate;
        double qx = q.X, left = e.X1, right = e.X2;
        if ((x > x2 || Counts(x)) && (x <= x1 || !Counts(x - 1))) return x;
        // Rounding put the estimate off, or the segment is degenerate: the test is monotone in x, so bisect.
        int low = x1, high = x2 + 1;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (Counts(middle)) high = middle;
            else low = middle + 1;
        }
        return low;

        bool Counts(double column) => column > left && (column > right || a <= dy * (column - qx));
    }

    /// <summary>Lowers the minima to the squared distance between each pixel of the span and the segment.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Distances(PointD q, PointD r, double y, int x, Span<double> first, Span<double> second)
    {
        double dx = r.X - q.X, dy = r.Y - q.Y, fromQ = y - q.Y, fromR = y - r.Y;
        double length = double.MultiplyAddEstimate(dx, dx, dy * dy), inverse = Quantum.SafeReciprocal(length);
        double betaY = dy * fromQ, qq = fromQ * fromQ, rr = fromR * fromR;
        int i = 0;
        if (first.Length >= Vector256<double>.Count)
        {
            Vector256<double> column = Vector256.Create((double)x) + Vector256.Create(0.0, 1.0, 2.0, 3.0);
            while (true)
            {
                Vector256<double> a = column - Vector256.Create(q.X), b = column - Vector256.Create(r.X);
                Vector256<double> beta = Vector256.MultiplyAddEstimate(Vector256.Create(dx), a, Vector256.Create(betaY));
                Vector256<double> cross = Vector256.MultiplyAddEstimate(Vector256.Create(dx), Vector256.Create(fromQ), -(dy * a));
                Vector256<double> d = Vector256.ConditionalSelect(
                    Vector256.LessThanOrEqual(beta, Vector256<double>.Zero), Vector256.MultiplyAddEstimate(a, a, Vector256.Create(qq)),
                    Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(beta, Vector256.Create(length)),
                        Vector256.MultiplyAddEstimate(b, b, Vector256.Create(rr)), inverse * cross * cross));
                Span<double> target = first.Slice(i, Vector256<double>.Count);
                Vector256.MinNative(d, Vector256.Create((ReadOnlySpan<double>)target)).CopyTo(target);
                if (!second.IsEmpty)
                {
                    target = second.Slice(i, Vector256<double>.Count);
                    Vector256.MinNative(d, Vector256.Create((ReadOnlySpan<double>)target)).CopyTo(target);
                }
                if (i + Vector256<double>.Count == first.Length) return;
                // Taking a minimum twice is harmless, so the last vector may overlap the one before.
                int step = Math.Min(Vector256<double>.Count, first.Length - Vector256<double>.Count - i);
                i += step;
                column += Vector256.Create((double)step);
            }
        }
        for (; i < first.Length; i++)
        {
            double column = x + i, a = column - q.X, d;
            double beta = double.MultiplyAddEstimate(dx, a, betaY);
            if (beta <= 0.0) d = double.MultiplyAddEstimate(a, a, qq);
            else if (beta >= length)
            {
                double b = column - r.X;
                d = double.MultiplyAddEstimate(b, b, rr);
            }
            else
            {
                double cross = double.MultiplyAddEstimate(dx, fromQ, -(dy * a));
                d = inverse * cross * cross;
            }
            if (d < first[i]) first[i] = d;
            if (!second.IsEmpty && d < second[i]) second[i] = d;
        }
    }

    private static void Touch(Scratch scratch, ref int count, int a, int b)
    {
        if (count > 0 && a <= scratch.To[count - 1] + 1 && b >= scratch.From[count - 1] - 1)
        {
            if (a < scratch.From[count - 1]) scratch.From[count - 1] = a;
            if (b > scratch.To[count - 1]) scratch.To[count - 1] = b;
            return;
        }
        if (count == scratch.From.Length)
        {
            Array.Resize(ref scratch.From, count * 2);
            Array.Resize(ref scratch.To, count * 2);
        }
        scratch.From[count] = a;
        scratch.To[count++] = b;
    }

    private static int MergeTouched(Scratch scratch, int count)
    {
        if (count < 2) return count;
        Span<int> from = scratch.From.AsSpan(0, count), to = scratch.To.AsSpan(0, count);
        SortPairs(from, to);
        int n = 0;
        for (int i = 1; i < count; i++)
        {
            if (from[i] <= to[n] + 1) to[n] = Math.Max(to[n], to[i]);
            else (from[++n], to[n]) = (from[i], to[i]);
        }
        return n + 1;
    }

    private static void SortPairs(Span<int> keys, Span<int> values)
    {
        if (keys.Length > 24)
        {
            keys.Sort(values);
            return;
        }
        for (int i = 1; i < keys.Length; i++)
        {
            int k = keys[i], v = values[i], j = i - 1;
            for (; j >= 0 && keys[j] > k; j--) (keys[j + 1], values[j + 1]) = (keys[j], values[j]);
            (keys[j + 1], values[j + 1]) = (k, v);
        }
    }

    /// <summary>
    /// Compositing even with zero coverage turns fully transparent pixels black, and MagickCore does so over the whole
    /// bounding box. Elsewhere it leaves pixels unchanged.
    /// </summary>
    internal static void ClearTransparent(Span<float> row, int channels)
    {
        for (; row.Length >= channels; row = row[channels..])
        {
            if (row[channels - 1] == 0f) row[..(channels - 1)].Clear();
        }
    }

    /// <summary>GetFillColor() with a pattern: the tile sample, faded by the fill or stroke opacity.</summary>
    internal static PixelColor Pattern(Image pattern, (int X, int Y) offset, double opacity, int x, int y)
    {
        PixelColor c = pattern.GetPixel(Modulo(x + offset.X, pattern.Width), Modulo(y + offset.Y, pattern.Height));
        return Math.Abs(opacity) >= Quantum.Epsilon ? c with { Alpha = c.Alpha * (Quantum.Scale * opacity) } : c;

        static int Modulo(int v, int n)
        {
            int r = v % n;
            return r < 0 ? r + n : r;
        }
    }

    /// <summary>Paints the fully covered pixels [x, end) of a row.</summary>
    private static void Run(in Job job, Span<float> all, int x, int end, int row)
    {
        int channels = job.Surface.Image.Channels;
        Span<float> run = all[(x * channels)..(end * channels)];
        if (job.Info.FillPattern is { } pattern)
        {
            for (; run.Length >= channels; run = run[channels..], x++)
            {
                PixelColor f = Pattern(pattern, job.Info.FillPatternOffset, job.Info.FillAlpha, x - job.X1, row - job.Y1);
                DrawSurface.CompositeOver(run[..channels], job.Surface.Samples(f), f.Alpha);
            }
            return;
        }
        FillRun(run, channels, job.FillColor, job.Info.Fill.Alpha, job.Surface.Opaque);
    }

    /// <summary>CompositePixelOver() of one colour over a run of pixels.</summary>
    internal static void FillRun(Span<float> run, int channels, Vector256<double> color, double alpha, bool opaque)
    {
        double sa = Quantum.Scale * alpha;
        if (sa == 1.0 || (opaque && channels == 4))
        {
            // An opaque source replaces the pixel whatever its alpha was.
            Span<float> pixel = stackalloc float[5];
            for (int c = 0; c < channels - 1; c++) pixel[c] = Quantum.FromDouble(color.GetElement(c));
            pixel[channels - 1] = Quantum.Range;
            if (sa != 1.0)
            {
                BlendRun(run, color, sa);
                return;
            }
            if (channels is 2 or 4)
            {
                Vector512<float> v = channels == 4
                    ? Vector512.Create(Vector256.Create(Vector128.Create(pixel[0], pixel[1], pixel[2], pixel[3])))
                    : Vector512.Create(Vector256.Create(Vector128.Create(pixel[0], pixel[1], pixel[0], pixel[1])));
                for (; run.Length >= Vector512<float>.Count; run = run[Vector512<float>.Count..]) v.CopyTo(run);
            }
            for (; run.Length >= channels; run = run[channels..]) pixel[..channels].CopyTo(run);
            return;
        }
        for (; run.Length >= channels; run = run[channels..]) DrawSurface.CompositeOver(run[..channels], color, alpha);
    }

    /// <summary>A translucent colour over opaque RGBA pixels, in double precision like the scalar code.</summary>
    private static void BlendRun(Span<float> run, Vector256<double> color, double sa)
    {
        double unity = sa + 1.0 - sa, gamma = Quantum.SafeReciprocal(unity);
        float alpha = (float)(Quantum.Range * DrawSurface.RoundToUnity(unity));
        Vector512<double> source = Vector512.Create(color) * sa, keep = Vector512.Create(1.0 - sa), g = Vector512.Create(gamma);
        Vector256<float> a = Vector256.Create(alpha), isAlpha = Vector256.Create(0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
        for (; run.Length >= 8; run = run[8..])
        {
            Vector256<float> q = Vector256.Create((ReadOnlySpan<float>)run);
            Vector512<double> d = Vector512.Create(Vector256.WidenLower(q), Vector256.WidenUpper(q));
            d = g * (source + d * keep);
            Vector256<float> r = Vector256.Narrow(d.GetLower(), d.GetUpper());
            Vector256.ConditionalSelect(isAlpha, a, r).CopyTo(run);
        }
        if (run.Length >= 4) DrawSurface.CompositeOver(run[..4], color, sa * Quantum.Range);
    }
}
