namespace MagickSharp.Operators.Drawing;

/// <summary>Outlines a stroked subpath as a polygon: TraceStrokePolygon() and TraceSquareLinecap() of draw.c.</summary>
internal sealed class StrokeTracer
{
    private const double Tau = 2.0 * Math.PI;

    private PointD[] _points = new PointD[64], _p = new PointD[256], _q = new PointD[256];
    private PrimitiveInfo[] _result = new PrimitiveInfo[256];
    private int _np, _nq;

    /// <summary>Traces the subpath at the start of <paramref name="path"/>. The result is valid until the next call.</summary>
    public ReadOnlySpan<PrimitiveInfo> Trace(DrawInfo info, ReadOnlySpan<PrimitiveInfo> path)
    {
        int count = path[0].Coordinates;
        if (_points.Length < count + 2) _points = new PointD[Math.Max(count + 2, _points.Length * 2)];
        PointD[] points = _points;
        for (int k = 0; k < count; k++) points[k] = path[k].Point;
        PointD offset = new(points[count - 1].X - points[0].X, points[count - 1].Y - points[0].Y);
        bool closed = Math.Abs(offset.X) < Quantum.Epsilon && Math.Abs(offset.Y) < Quantum.Epsilon;
        if (info.LineJoin == LineJoin.Round || (info.LineJoin == LineJoin.Miter && closed)) points[count++] = path[1].Point;

        closed = path[0].Closed;
        double dxp = 0.0, dyp = 0.0;
        int n;
        for (n = 1; n < count; n++)
        {
            dxp = points[n].X - points[0].X;
            dyp = points[n].Y - points[0].Y;
            if (Math.Abs(dxp) >= Quantum.Epsilon || Math.Abs(dyp) >= Quantum.Epsilon) break;
        }
        _np = _nq = 0;
        if (n == count)
        {
            if (info.LineCap != LineCap.Round || closed)
            {
                // Zero-length subpath: nothing to stroke.
                _result[0] = path[0];
                _result[0].Coordinates = 0;
                return _result.AsSpan(0, 1);
            }
            n = count - 1;
        }
        Slopes(dxp, dyp, out double slopeP, out double inverseP);
        double mid = info.Affine.Expansion * info.StrokeWidth / 2.0;
        double limit = (double)info.MiterLimit * info.MiterLimit * mid * mid;
        if (info.LineCap == LineCap.Square && !closed) SquareCap(points.AsSpan(0, count), mid);
        offset.X = Math.Sqrt(mid * mid / Math.FusedMultiplyAdd(inverseP, inverseP, 1.0));
        offset.Y = offset.X * inverseP;
        PointD p0, p1, p2, p3, p4, q0, q1, q2, q3, q4;
        if (Affine.Dot(dyp, offset.X, -dxp, offset.Y) > 0.0)
        {
            (p0, p1) = (Shift(points[0], offset, -1), Shift(points[n], offset, -1));
            (q0, q1) = (Shift(points[0], offset, 1), Shift(points[n], offset, 1));
        }
        else
        {
            (p0, p1) = (Shift(points[0], offset, 1), Shift(points[n], offset, 1));
            (q0, q1) = (Shift(points[0], offset, -1), Shift(points[n], offset, -1));
        }

        // Create the joins. (The C code stores the first pair crosswise, which is the same thing at index 0.)
        AddQ(q0);
        AddP(p0);
        for (int i = n + 1; i < count; i++)
        {
            double dxq = points[i].X - points[n].X, dyq = points[i].Y - points[n].Y;
            if (Affine.Dot(dxq, dxq, dyq, dyq) < 0.25) continue;
            Slopes(dxq, dyq, out double slopeQ, out double inverseQ);
            offset.X = Math.Sqrt(mid * mid / Math.FusedMultiplyAdd(inverseQ, inverseQ, 1.0));
            offset.Y = offset.X * inverseQ;
            int side = Affine.Dot(dyq, offset.X, -dxq, offset.Y) > 0.0 ? -1 : 1;
            (p2, p3) = (Shift(points[n], offset, side), Shift(points[i], offset, side));
            (q2, q3) = (Shift(points[n], offset, -side), Shift(points[i], offset, -side));
            if (Math.Abs(slopeP - slopeQ) < Quantum.Epsilon) (p4, q4) = (p1, q1);
            else
            {
                p4.X = (Math.FusedMultiplyAdd(-slopeQ, p3.X, Math.FusedMultiplyAdd(slopeP, p0.X, -p0.Y)) + p3.Y) / (slopeP - slopeQ);
                p4.Y = Math.FusedMultiplyAdd(slopeP, p4.X - p0.X, p0.Y);
                q4.X = (Math.FusedMultiplyAdd(-slopeQ, q3.X, Math.FusedMultiplyAdd(slopeP, q0.X, -q0.Y)) + q3.Y) / (slopeP - slopeQ);
                q4.Y = Math.FusedMultiplyAdd(slopeP, q4.X - q0.X, q0.Y);
            }
            bool sharp = Affine.Dot(q4.X - p4.X, q4.X - p4.X, q4.Y - p4.Y, q4.Y - p4.Y) <= limit;
            bool turn = Affine.Dot(dxq, dyp, -dxp, dyq) <= 0.0;
            switch (info.LineJoin)
            {
                case LineJoin.Miter:
                    if (sharp)
                    {
                        AddQ(q4);
                        AddP(p4);
                    }
                    else
                    {
                        AddQ(q1);
                        AddQ(q2);
                        AddP(p1);
                        AddP(p2);
                    }
                    break;
                case LineJoin.Bevel or LineJoin.Round when turn:
                    if (info.LineJoin == LineJoin.Bevel)
                    {
                        AddQ(q1);
                        AddQ(q2);
                    }
                    else RoundQ(points[n], q1, q2, mid);
                    if (sharp) AddP(p4);
                    else
                    {
                        AddP(p1);
                        AddP(p2);
                    }
                    break;
                case LineJoin.Bevel or LineJoin.Round:
                    if (info.LineJoin == LineJoin.Bevel)
                    {
                        AddP(p1);
                        AddP(p2);
                    }
                    else RoundP(points[n], p1, p2, mid);
                    if (sharp) AddQ(q4);
                    else
                    {
                        AddQ(q1);
                        AddQ(q2);
                    }
                    break;
            }
            slopeP = slopeQ;
            (p0, p1, q0, q1) = (p2, p3, q2, q3);
            (dxp, dyp) = (dxq, dyq);
            n = i;
        }
        AddP(p1);
        AddQ(q1);

        // One side forwards, the other backwards, each closed on itself when the path is.
        int total = _np + _nq + (closed ? 3 : 1);
        if (_result.Length < total + 1) _result = new PrimitiveInfo[Math.Max(total + 1, _result.Length * 2)];
        PrimitiveInfo template = path[0];
        int r = 0;
        for (int i = 0; i < _np; i++) Emit(_p[i]);
        if (closed) Emit(_result[0].Point);
        int back = r;
        for (int i = _nq - 1; i >= 0; i--) Emit(_q[i]);
        if (closed) Emit(_result[back].Point);
        Emit(_result[0].Point);
        _result[r].Primitive = PrimitiveType.Undefined;
        _result[0].Coordinates = total;
        return _result.AsSpan(0, r + 1);

        void Emit(PointD p)
        {
            _result[r] = template;
            _result[r++].Point = p;
        }
    }

    private static PointD Shift(PointD p, PointD offset, int sign) => new(p.X + sign * offset.X, p.Y + sign * offset.Y);

    private void AddP(PointD p)
    {
        if (_np == _p.Length) Array.Resize(ref _p, _np * 2);
        _p[_np++] = p;
    }

    private void AddQ(PointD q)
    {
        if (_nq == _q.Length) Array.Resize(ref _q, _nq * 2);
        _q[_nq++] = q;
    }

    private static void Slopes(double dx, double dy, out double slope, out double inverse)
    {
        slope = inverse = 0.0;
        if (Math.Abs(dx) < Quantum.Epsilon)
            slope = (dx >= 0.0) == (dy < 0.0) ? -1.0 / Quantum.Epsilon : 1.0 / Quantum.Epsilon;
        else if (Math.Abs(dy) < Quantum.Epsilon)
            inverse = (dy >= 0.0) == (dx < 0.0) ? -1.0 / Quantum.Epsilon : 1.0 / Quantum.Epsilon;
        else
        {
            slope = dy / dx;
            inverse = -1.0 * Quantum.SafeReciprocal(slope);
        }
    }

    private static int ArcSegments(double sweep, double mid)
    {
        double n = Math.Ceiling(sweep / (2.0 * Math.Sqrt(Quantum.SafeReciprocal(mid))));
        return n <= 1 << 24 ? (int)n : throw new MagickException("stroke is too wide");
    }

    private void RoundQ(PointD center, PointD from, PointD to, double mid)
    {
        double p = Math.Atan2(from.Y - center.Y, from.X - center.X), q = Math.Atan2(to.Y - center.Y, to.X - center.X);
        if (q < p) q += Tau;
        int segments = ArcSegments(q - p, mid);
        AddQ(from);
        for (int j = 1; j < segments; j++)
        {
            double a = (p + j * (q - p) / segments) % PrimitiveTracer.Radians(360.0);
            AddQ(new(Math.FusedMultiplyAdd(mid, Math.Cos(a), center.X), Math.FusedMultiplyAdd(mid, Math.Sin(a), center.Y)));
        }
        AddQ(to);
    }

    private void RoundP(PointD center, PointD from, PointD to, double mid)
    {
        double p = Math.Atan2(from.Y - center.Y, from.X - center.X), q = Math.Atan2(to.Y - center.Y, to.X - center.X);
        if (p < q) p += Tau;
        int segments = ArcSegments(p - q, mid);
        AddP(from);
        for (int j = 1; j < segments; j++)
        {
            double a = (p + j * (q - p) / segments) % PrimitiveTracer.Radians(360.0);
            AddP(new(Math.FusedMultiplyAdd(mid, Math.Cos(a), center.X), Math.FusedMultiplyAdd(mid, Math.Sin(a), center.Y)));
        }
        AddP(to);
    }

    private static void SquareCap(Span<PointD> points, double offset)
    {
        int last = points.Length - 1;
        for (int i = 1; i <= last; i++)
        {
            if (!Extend(ref points[0], points[i], offset)) continue;
            for (int j = last - 1; j >= 0; j--)
                if (Extend(ref points[last], points[j], offset)) return;
            return;
        }

        static bool Extend(ref PointD end, PointD inner, double offset)
        {
            double dx = end.X - inner.X, dy = end.Y - inner.Y;
            if (Math.Abs(dx) < Quantum.Epsilon && Math.Abs(dy) < Quantum.Epsilon) return false;
            double distance = PrimitiveTracer.Hypot(dx, dy);
            if (distance > Quantum.Epsilon)
            {
                end.X = inner.X + dx * (distance + offset) / distance;
                end.Y = inner.Y + dy * (distance + offset) / distance;
            }
            return true;
        }
    }
}
