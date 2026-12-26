namespace MagickSharp.Operators.Drawing;

/// <summary>A run of points with ascending Y (EdgeInfo).</summary>
internal struct Edge
{
    /// <summary>First point and number of points in <see cref="Polygon.Points"/>.</summary>
    public int First, Count;
    public bool Up, Ghost;
    public double X1, Y1, X2, Y2;
}

/// <summary>
/// Primitive points as monotone edges sorted by top Y: ConvertPrimitiveToPath() and ConvertPathToPolygon() in one pass.
/// Buffers are reused between shapes.
/// </summary>
internal sealed class Polygon
{
    public PointD[] Points = new PointD[256];
    public Edge[] Edges = new Edge[16];
    public int EdgeCount;

    private double[] _keys = new double[16];
    private int _pointCount, _first, _n, _direction;
    private bool _open, _ghost;
    private PointD _point;
    private double _x1, _x2;

    /// <summary>Builds the edges from points up to the first undefined primitive.</summary>
    public void Build(ReadOnlySpan<PrimitiveInfo> primitives)
    {
        EdgeCount = _pointCount = _first = _n = _direction = 0;
        _open = _ghost = false;
        _point = default;
        int coordinates = 0;
        bool closed = false;
        PointD p = new(-1, -1), q = p;
        for (int i = 0; i < primitives.Length && primitives[i].Primitive != PrimitiveType.Undefined; i++)
        {
            ref readonly PrimitiveInfo item = ref primitives[i];
            bool move = coordinates <= 0;
            if (move)
            {
                coordinates = item.Coordinates;
                p = item.Point;
                closed = item.Closed;
            }
            coordinates--;
            // Duplicate points are dropped, except at the ends of a subpath.
            if (move) Move(item.Point, ghost: false);
            else if (coordinates <= 0 || Math.Abs(q.X - item.Point.X) >= Quantum.Epsilon || Math.Abs(q.Y - item.Point.Y) >= Quantum.Epsilon)
                Line(item.Point);
            else continue;
            q = item.Point;
            if (coordinates > 0) continue;
            if (closed)
            {
                closed = false;
                continue;
            }
            // An open subpath is closed for filling by a line that takes no stroke.
            Move(item.Point, ghost: true);
            Line(p);
        }
        if (_open && _n >= 2) FinishEdge();
        if (_keys.Length < EdgeCount) _keys = new double[Edges.Length];
        for (int i = 0; i < EdgeCount; i++) _keys[i] = Edges[i].Y1;
        // MagickCore breaks ties by X and slope, but nothing it computes depends on the order of ties.
        Array.Sort(_keys, Edges, 0, EdgeCount);
    }

    private void Move(PointD point, bool ghost)
    {
        if (_open && _n >= 2) FinishEdge();
        _open = true;
        _ghost = ghost;
        Start(point);
        _direction = 0;
    }

    private void Start(PointD point)
    {
        _first = _pointCount;
        _n = 0;
        _x1 = _x2 = point.X;
        Add(point);
    }

    private void Add(PointD point)
    {
        int i = _first + _n;
        if (i >= Points.Length) Array.Resize(ref Points, Points.Length * 2);
        Points[i] = point;
        _point = point;
        _n++;
    }

    private void Line(PointD point)
    {
        int next = point.Y > _point.Y || (Math.Abs(point.Y - _point.Y) < Quantum.Epsilon && point.X > _point.X) ? 1 : -1;
        if (_direction != 0 && _direction != next)
        {
            PointD last = _point;
            FinishEdge();
            _ghost = false;
            Start(last);
        }
        _direction = next;
        if (point.X < _x1) _x1 = point.X;
        if (point.X > _x2) _x2 = point.X;
        Add(point);
    }

    private void FinishEdge()
    {
        Span<PointD> points = Points.AsSpan(_first, _n);
        if (_direction < 0) points.Reverse();
        if (EdgeCount == Edges.Length) Array.Resize(ref Edges, EdgeCount * 2);
        Edges[EdgeCount++] = new Edge
        {
            First = _first, Count = _n, Up = _direction > 0, Ghost = _ghost,
            X1 = _x1, X2 = _x2, Y1 = points[0].Y, Y2 = points[^1].Y,
        };
        _pointCount = _first + _n;
        _n = 0;
    }
}
