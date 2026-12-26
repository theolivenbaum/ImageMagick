using System.Buffers;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// Turns primitives into point lists: the Trace* functions of draw.c. <see cref="Items"/> is a growable buffer; every
/// function writes at <see cref="Offset"/> and leaves the subpath's point count in its first point.
/// </summary>
internal sealed class PrimitiveTracer
{
    public const int BezierQuantum = 200;
    private const int Pad = 4296;

    /// <summary>Bound on traced points, so a tiny MVG cannot ask for gigabytes.</summary>
    private const int MaxPoints = 1 << 25;
    private const double Tau = 2.0 * Math.PI;

    public PrimitiveInfo[] Items = new PrimitiveInfo[256];
    public int Offset;

    /// <summary>Makes room for <paramref name="count"/> points after <see cref="Offset"/>, plus a terminator.</summary>
    public void Ensure(double count)
    {
        double needed = Offset + count + 16;
        if (needed <= Items.Length) return;
        if (!(needed < MaxPoints)) throw new MagickException("drawing primitive has too many points");
        Array.Resize(ref Items, (int)Math.Min(MaxPoints, Math.Max(needed + Pad, Items.Length * 2.0)));
    }

    internal static double Radians(double degrees) => Math.PI * degrees / 180.0;

    /// <summary>
    /// hypot() rounded as in glibc. A square cap on a line of width 1 is exactly half a pixel long, which is also where the
    /// stroke tracer starts to ignore segments, so the last bit is visible.
    /// </summary>
    internal static double Hypot(double x, double y)
    {
        double a = Math.Abs(x), b = Math.Abs(y);
        if (a < b) (a, b) = (b, a);
        if (!(a < 1e150) || b < 1e-130) return double.Hypot(x, y);
        if (b <= a * (1.0 / (1L << 54))) return a + b;
        double h = Math.Sqrt(a * a + b * b), t1, t2;
        if (h <= 2.0 * b)
        {
            double delta = h - b;
            t1 = a * (2.0 * delta - a);
            t2 = (delta - 2.0 * (a - b)) * delta;
        }
        else
        {
            double delta = h - a;
            t1 = 2.0 * delta * (a - 2.0 * b);
            t2 = (4.0 * delta - b) * b + delta * delta;
        }
        return h - (t1 + t2) / (2.0 * h);
    }

    private void Point(int i, PointD p)
    {
        ref PrimitiveInfo item = ref Items[i];
        item.Point = p;
        item.Coordinates = 1;
        item.Closed = false;
    }

    /// <summary>Closes the subpath [first, end): sets its count and copies the primitive type, one past the end too.</summary>
    private void Finish(int first, int end, bool closed)
    {
        int n = end - first;
        Items[first].Coordinates = n;
        Items[first].Closed = closed;
        PrimitiveType type = Items[first].Primitive;
        for (int i = end; i > first; i--) Items[i].Primitive = type;
    }

    public void Line(int i, PointD start, PointD end)
    {
        Point(i, start);
        Point(i + 1, end);
        Items[i + 1].Primitive = Items[i].Primitive;
        Items[i].Coordinates = 2;
    }

    public void Rectangle(int i, PointD start, PointD end)
    {
        Point(i, start);
        Point(i + 1, new(start.X, end.Y));
        Point(i + 2, end);
        Point(i + 3, new(end.X, start.Y));
        Point(i + 4, start);
        Finish(i, i + 5, closed: true);
    }

    public void Circle(PointD center, PointD perimeter)
    {
        double r = Hypot(perimeter.X - center.X, perimeter.Y - center.Y);
        Ellipse(center, new(r, r), new(0, 360));
    }

    public void Arc(PointD start, PointD end, PointD degrees)
    {
        PointD c = new(0.5 * (end.X + start.X), 0.5 * (end.Y + start.Y));
        Ellipse(c, new(Math.Abs(c.X - start.X), Math.Abs(c.Y - start.Y)), degrees);
    }

    public void Ellipse(PointD center, PointD radii, PointD arc)
    {
        int first = Offset;
        Items[first].Coordinates = 0;
        if (Math.Abs(radii.X) < Quantum.Epsilon || Math.Abs(radii.Y) < Quantum.Epsilon) return;
        double delta = Quantum.SafeReciprocal(radii.X > radii.Y ? radii.X : radii.Y);
        double step = Math.PI / (Math.PI * Quantum.SafeReciprocal(delta)) / 8.0;
        const double maxAngle = 1099511627776.0;
        if (!double.IsFinite(arc.X) || !double.IsFinite(arc.Y) || Math.Abs(arc.X) > maxAngle || Math.Abs(arc.Y) > maxAngle)
            throw new MagickException("ellipse angle out of range");
        double y = arc.Y;
        if (y < arc.X) y += 360.0 * Math.Ceiling((arc.X - y) / 360.0);
        if (y < arc.X) y = arc.X;
        double angle = Radians(arc.X), stop = Radians(y);
        double count = Math.Ceiling((stop - angle) / step + 1.0);
        Ensure(count + 1);
        int p = first;
        for (int i = 0; angle < stop; angle += step)
        {
            double a = angle % Radians(360.0);
            if (i++ >= count) break;
            Point(p++, new(Math.FusedMultiplyAdd(Math.Cos(a), radii.X, center.X), Math.FusedMultiplyAdd(Math.Sin(a), radii.Y, center.Y)));
        }
        double last = stop % Radians(360.0);
        Point(p++, new(Math.FusedMultiplyAdd(Math.Cos(last), radii.X, center.X), Math.FusedMultiplyAdd(Math.Sin(last), radii.Y, center.Y)));
        PointD a0 = Items[first].Point, a1 = Items[p - 1].Point;
        Finish(first, p, Math.Abs(a0.X - a1.X) < Quantum.Epsilon && Math.Abs(a0.Y - a1.Y) < Quantum.Epsilon);
    }

    public void RoundRectangle(PointD start, PointD end, PointD arc)
    {
        int first = Offset;
        double w = Math.Abs(end.X - start.X), h = Math.Abs(end.Y - start.Y);
        if (w < Quantum.Epsilon || h < Quantum.Epsilon)
        {
            Items[first].Coordinates = 0;
            return;
        }
        if (arc.X > 0.5 * w) arc.X = 0.5 * w;
        if (arc.Y > 0.5 * h) arc.Y = 0.5 * h;
        Corner(new(start.X + w - arc.X, start.Y + arc.Y), 270);
        Corner(new(start.X + w - arc.X, start.Y + h - arc.Y), 0);
        Corner(new(start.X + arc.X, start.Y + h - arc.Y), 90);
        Corner(new(start.X + arc.X, start.Y + arc.Y), 180);
        Ensure(1);
        int p = Offset;
        Point(p, Items[first].Point);
        Offset = first;
        Finish(first, p + 1, closed: true);

        void Corner(PointD center, double from)
        {
            Ellipse(center, arc, new(from, from + 90));
            Offset += Items[Offset].Coordinates;
        }
    }

    private static double Permutate(int n, int k)
    {
        double r = 1.0;
        for (int i = k + 1; i <= n; i++) r *= i;
        for (int i = 1; i <= n - k; i++) r /= i;
        return r;
    }

    /// <summary>Flattens the Bezier curve whose control points are at <see cref="Offset"/>.</summary>
    public void Bezier(int controls)
    {
        int first = Offset;
        double maximum = controls;
        ReadOnlySpan<PrimitiveInfo> c = Items.AsSpan(first, controls);
        for (int i = 0; i < controls; i++)
        {
            for (int j = i + 1; j < controls; j++)
            {
                double a = Math.Abs(c[j].Point.X - c[i].Point.X), b = Math.Abs(c[j].Point.Y - c[i].Point.Y);
                if (double.IsInfinity(a) || double.IsInfinity(b)) throw new MagickException("bezier coordinates out of range");
                if (a > maximum) maximum = a;
                if (b > maximum) maximum = b;
            }
        }
        double steps = maximum / controls;
        int quantum = (int)(steps < BezierQuantum ? steps : BezierQuantum);
        if ((double)quantum * controls * controls > 1e9) throw new MagickException("bezier curve has too many control points");
        int n = quantum * controls;
        Ensure(n + 1.0);

        double[]? rented = controls > 8 ? ArrayPool<double>.Shared.Rent(controls * 3) : null;
        Span<double> scratch = rented ?? stackalloc double[24];
        Span<double> coefficients = scratch[..controls], px = scratch.Slice(controls, controls), py = scratch.Slice(2 * controls, controls);
        for (int i = 0; i < controls; i++)
        {
            coefficients[i] = Permutate(controls - 1, i);
            (px[i], py[i]) = (Items[first + i].Point.X, Items[first + i].Point.Y);
        }
        PointD end = Items[first + controls - 1].Point;
        for (int i = 0; i < n; i++)
        {
            double weight = (double)i / n, x = 0, y = 0;
            double alpha = Math.Pow(1.0 - weight, controls - 1.0);
            for (int j = 0; j < px.Length; j++)
            {
                x = Math.FusedMultiplyAdd(alpha * coefficients[j], px[j], x);
                y = Math.FusedMultiplyAdd(alpha * coefficients[j], py[j], y);
                if (1.0 - weight > Quantum.Epsilon) alpha *= weight / (1.0 - weight);
                else alpha = 0.0;
            }
            Point(first + i, new(x, y));
        }
        if (rented is not null) ArrayPool<double>.Shared.Return(rented);
        Point(first + n, end);
        Finish(first, first + n + 1, closed: false);
    }

    /// <summary>SVG elliptical arc as cubic segments (TraceArcPath).</summary>
    private void ArcPath(PointD start, PointD end, PointD arc, double angle, bool large, bool sweep)
    {
        int first = Offset;
        Ensure(8);
        Items[first].Coordinates = 0;
        if (Math.Abs(start.X - end.X) < Quantum.Epsilon && Math.Abs(start.Y - end.Y) < Quantum.Epsilon)
        {
            Point(first, end);
            return;
        }
        double rx = Math.Abs(arc.X), ry = Math.Abs(arc.Y);
        if (rx < Quantum.Epsilon || ry < Quantum.Epsilon)
        {
            Line(first, start, end);
            return;
        }
        double cosine = Math.Cos(Radians(angle % 360.0)), sine = Math.Sin(Radians(angle % 360.0));
        double cx = cosine * (end.X - start.X) / 2 + sine * (end.Y - start.Y) / 2;
        double cy = cosine * (end.Y - start.Y) / 2 - sine * (end.X - start.X) / 2;
        double delta = cx * cx / (rx * rx) + cy * cy / (ry * ry);
        if (delta < Quantum.Epsilon)
        {
            Line(first, start, end);
            return;
        }
        if (delta > 1.0)
        {
            rx *= Math.Sqrt(delta);
            ry *= Math.Sqrt(delta);
        }
        double x0 = cosine * start.X / rx + sine * start.Y / rx, y0 = cosine * start.Y / ry - sine * start.X / ry;
        double x1 = cosine * end.X / rx + sine * end.Y / rx, y1 = cosine * end.Y / ry - sine * end.X / ry;
        double alpha = x1 - x0, beta = y1 - y0;
        if (Math.Abs(Affine.Dot(alpha, alpha, beta, beta)) < Quantum.Epsilon)
        {
            Line(first, start, end);
            return;
        }
        double factor = Quantum.SafeReciprocal(Affine.Dot(alpha, alpha, beta, beta)) - 0.25;
        if (factor <= 0.0) factor = 0.0;
        else
        {
            factor = Math.Sqrt(factor);
            if (sweep == large) factor = -factor;
        }
        cx = Math.FusedMultiplyAdd(-factor, beta, (x0 + x1) / 2);
        cy = Math.FusedMultiplyAdd(factor, alpha, (y0 + y1) / 2);
        alpha = Math.Atan2(y0 - cy, x0 - cx);
        double theta = Math.Atan2(y1 - cy, x1 - cx) - alpha;
        if (theta < 0.0 && sweep) theta += Tau;
        else if (theta > 0.0 && !sweep) theta -= Tau;
        int segments = (int)Math.Ceiling(Math.Abs(theta / (0.5 * Math.PI + Quantum.Epsilon)));
        double full = Radians(360.0);
        int p = first;
        for (int i = 0; i < segments; i++)
        {
            Ensure(4);
            beta = 0.5 * ((alpha + (i + 1) * theta / segments) - (alpha + i * theta / segments));
            double gamma = 8.0 / 3.0 * Math.Sin(0.5 * beta % full) * Math.Sin(0.5 * beta % full) / Math.Sin(beta % full);
            double from = (alpha + (double)i * theta / segments) % full, to = (alpha + (double)(i + 1) * theta / segments) % full;
            double ax = Math.FusedMultiplyAdd(-gamma, Math.Sin(from), cx + Math.Cos(from)), ay = Math.FusedMultiplyAdd(gamma, Math.Cos(from), cy + Math.Sin(from));
            double ex = cx + Math.Cos(to), ey = cy + Math.Sin(to);
            double bx = Math.FusedMultiplyAdd(gamma, Math.Sin(to), ex), by = Math.FusedMultiplyAdd(-gamma, Math.Cos(to), ey);
            Items[p].Point = p == first ? start : Items[p - 1].Point;
            Items[p + 1].Point = new(Affine.Dot(cosine * rx, ax, -(sine * ry), ay), Affine.Dot(sine * rx, ax, cosine * ry, ay));
            Items[p + 2].Point = new(Affine.Dot(cosine * rx, bx, -(sine * ry), by), Affine.Dot(sine * rx, bx, cosine * ry, by));
            Items[p + 3].Point = i == segments - 1 ? end
                : new(Affine.Dot(cosine * rx, ex, -(sine * ry), ey), Affine.Dot(sine * rx, ex, cosine * ry, ey));
            Bezier(4);
            p = Offset += Items[Offset].Coordinates;
        }
        Offset = first;
        Finish(first, p, closed: false);
    }

    /// <summary>Traces SVG path data at <see cref="Offset"/>. Returns the number of points (TracePath).</summary>
    public int Path(string path)
    {
        MvgReader r = new(path);
        int start0 = Offset, subpath = Offset, q = Offset;
        PrimitiveType type = Items[Offset].Primitive;
        PaintMethod method = Items[Offset].Method;
        PointD start = default, end = default, point = default;
        Span<PointD> points = stackalloc PointD[4];
        points.Clear();
        int closes = 0;
        char attribute = '\0';
        while (true)
        {
            r.SkipSpace();
            if (r.AtEnd) break;
            char last = attribute;
            attribute = r.Text[r.Position++];
            bool relative = char.IsAsciiLetterLower(attribute);
            switch (attribute)
            {
                case 'a' or 'A':
                    do
                    {
                        PointD arc = new(r.ListNumber(), r.ListNumber());
                        double angle = r.ListNumber();
                        bool large = ArcFlag(r), sweep = ArcFlag(r);
                        end = Pair(r, relative, point);
                        ArcPath(point, end, arc, angle, large, sweep);
                        q = Advance();
                        point = end;
                    }
                    while (More(r));
                    break;
                case 'c' or 'C':
                    do
                    {
                        points[0] = point;
                        for (int i = 1; i < 4; i++) points[i] = end = Pair(r, relative, point);
                        q = Curve(points);
                        point = end;
                    }
                    while (More(r));
                    break;
                case 'h' or 'H' or 'v' or 'V':
                    do
                    {
                        double v = r.ListNumber();
                        if (attribute is 'h' or 'H') point.X = relative ? point.X + v : v;
                        else point.Y = relative ? point.Y + v : v;
                        q = Append(point);
                    }
                    while (More(r));
                    break;
                case 'l' or 'L':
                    do
                    {
                        point = Pair(r, relative, point);
                        q = Append(point);
                    }
                    while (More(r));
                    break;
                case 'm' or 'M':
                {
                    // A subpath that is only a moveto is dropped.
                    if (Offset - subpath == 1) q = Offset = subpath;
                    if (Offset != subpath)
                    {
                        Items[subpath].Coordinates = q - subpath;
                        subpath = Offset;
                    }
                    bool first = true;
                    do
                    {
                        point = Pair(r, relative, point);
                        if (first) start = point;
                        first = false;
                        q = Append(point);
                    }
                    while (More(r));
                    break;
                }
                case 'q' or 'Q':
                    do
                    {
                        points[0] = point;
                        for (int i = 1; i < 3; i++)
                        {
                            points[i] = end = Pair(r, relative, point);
                            if (r.Current == ',') r.Position++;
                        }
                        q = Curve(points[..3]);
                        point = end;
                    }
                    while (More(r));
                    break;
                case 's' or 'S':
                    do
                    {
                        points[0] = points[3];
                        points[1] = new(2.0 * points[3].X - points[2].X, 2.0 * points[3].Y - points[2].Y);
                        for (int i = 2; i < 4; i++)
                        {
                            points[i] = end = Pair(r, relative, point);
                            if (r.Current == ',') r.Position++;
                        }
                        // strchr() also finds the terminator, so a path that starts with S counts as following a curve.
                        if (last is not ('C' or 'c' or 'S' or 's' or '\0')) points[0] = points[1] = point;
                        q = Curve(points);
                        point = end;
                        last = attribute;
                    }
                    while (More(r));
                    break;
                case 't' or 'T':
                    do
                    {
                        points[0] = points[2];
                        points[1] = new(2.0 * points[2].X - points[1].X, 2.0 * points[2].Y - points[1].Y);
                        points[2] = end = Pair(r, relative, point);
                        if (last is not ('Q' or 'q' or 'T' or 't' or '\0')) points[0] = points[1] = point;
                        q = Curve(points[..3]);
                        point = end;
                        last = attribute;
                    }
                    while (More(r));
                    break;
                case 'z' or 'Z':
                    point = start;
                    q = Append(point);
                    Items[subpath].Coordinates = q - subpath;
                    Items[subpath].Closed = true;
                    subpath = Offset;
                    closes++;
                    break;
                default:
                    throw MvgReader.Error(path);
            }
        }
        Items[subpath].Coordinates = q - subpath;
        for (int i = start0; i < q; i++)
        {
            Items[i].Primitive = type;
            if (closes > 1) Items[i].Method = PaintMethod.FillToBorder;
        }
        return q - start0;
    }

    private int Curve(ReadOnlySpan<PointD> controls)
    {
        Ensure(4);
        for (int i = 0; i < controls.Length; i++) Items[Offset + i].Point = controls[i];
        Bezier(controls.Length);
        return Advance();
    }

    private int Append(PointD p)
    {
        Ensure(1);
        Point(Offset, p);
        return Advance();
    }

    private int Advance() => Offset += Items[Offset].Coordinates;

    private static PointD Pair(MvgReader r, bool relative, PointD origin)
    {
        double x = r.ListNumber(), y = r.ListNumber();
        return relative ? new(origin.X + x, origin.Y + y) : new(x, y);
    }

    private static bool More(MvgReader r)
    {
        r.SkipSpace();
        if (r.Current == ',') r.Position++;
        return r.AtNumber;
    }

    /// <summary>An arc flag is a single 0 or 1 and need not be separated from what follows.</summary>
    private static bool ArcFlag(MvgReader r)
    {
        r.SkipSpace();
        if (r.Current == ',') r.Position++;
        r.SkipSpace();
        if (r.Current is not ('0' or '1')) throw MvgReader.Error(r.Text[Math.Min(r.Position, r.Text.Length)..]);
        return r.Text[r.Position++] == '1';
    }
}
