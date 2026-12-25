// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Curves of varying colour and width that are added to the picture.</summary>
internal sealed class JxlSplines
{
    private readonly record struct Point(float X, float Y)
    {
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);
        public static Point operator *(float k, Point p) => new(k * p.X, k * p.Y);
    }

    private struct Quantized
    {
        internal (int X, int Y)[] Points;
        internal int[] Dct;
    }

    private struct Segment
    {
        internal float X, Y, MaximumDistance, InverseSigma, Intensity, Color0, Color1, Color2;
    }

    private const int Limit = 1 << 23, MaxPoints = 1 << 20;
    private const float Sqrt2 = 1.41421356237f, SqrtHalf = 0.70710678118f;
    private static readonly Vector512<float> Multipliers0 = Vector512.Create(CreateMultipliers(0)), Multipliers1 = Vector512.Create(CreateMultipliers(16));

    private readonly Point[] _starts;
    private readonly Quantized[] _splines;
    private readonly int _adjustment;
    private readonly List<Segment> _segments = [];
    private int[] _indices = [], _rowStart = [];

    private static float[] CreateMultipliers(int from)
    {
        float[] m = new float[16];
        for (int i = 0; i < 16; i++) m[i] = (float)(Math.PI / 32 * (from + i));
        return m;
    }

    internal JxlSplines(ref JxlBitReader br, long pixels)
    {
        JxlHistograms code = JxlHistograms.Decode(ref br, 6);
        JxlSymbolReader reader = new(code, ref br);
        long count = 1L + reader.Read(2, ref br), max = Math.Min(MaxPoints, pixels / 2);
        if (count > max) throw CoderSupport.Corrupt("splines");
        _starts = new Point[count];
        long lastX = 0, lastY = 0;
        for (int i = 0; i < _starts.Length; i++)
        {
            br.Check();
            long x = reader.Read(1, ref br), y = reader.Read(1, ref br);
            if (i != 0) (x, y) = (JxlBitReader.UnpackSigned((uint)x) + lastX, JxlBitReader.UnpackSigned((uint)y) + lastY);
            Validate(x, y);
            _starts[i] = new(x, y);
            (lastX, lastY) = (x, y);
        }
        _adjustment = JxlBitReader.UnpackSigned(reader.Read(0, ref br));
        _splines = new Quantized[count];
        long total = count;
        foreach (ref Quantized s in _splines.AsSpan())
        {
            uint points = reader.Read(3, ref br);
            total += points;
            if (total > max) throw CoderSupport.Corrupt("splines");
            s.Points = new (int, int)[points];
            foreach (ref (int X, int Y) p in s.Points.AsSpan())
            {
                p = (JxlBitReader.UnpackSigned(reader.Read(4, ref br)), JxlBitReader.UnpackSigned(reader.Read(4, ref br)));
                if (Math.Abs((long)p.X) >= 1 << 30 || Math.Abs((long)p.Y) >= 1 << 30) throw CoderSupport.Corrupt("spline");
            }
            s.Dct = new int[4 * 32];
            foreach (ref int v in s.Dct.AsSpan()) v = JxlBitReader.UnpackSigned(reader.Read(5, ref br));
            br.Check();
        }
        reader.Finish();
    }

    private static void Validate(long x, long y)
    {
        if (x is >= Limit or <= -Limit || y is >= Limit or <= -Limit) throw CoderSupport.Corrupt("spline position");
    }

    /// <summary>InitializeDrawCache(): cuts the splines into dots.</summary>
    internal void Prepare(int width, int height, JxlCorrelation color)
    {
        float limitFloat = 16f * width * height + (1 << 16);
        long limit = limitFloat < 1 << 30 ? (long)limitFloat : 1 << 30;
        List<(int Y, int Index)> byRow = [];
        float[] dct = new float[4 * 32];
        List<Point> control = [], curve = [];
        List<(Point Point, float Weight)> dots = [];
        for (int i = 0; i < _splines.Length; i++)
        {
            Dequantize(i, color, control, dct);
            for (int k = 1; k < control.Count; k++)
                if (control[k] == control[k - 1]) throw CoderSupport.Corrupt("identical control points");
            curve.Clear();
            dots.Clear();
            DrawCatmullRom(control, curve);
            if (!Space(curve, dots, limit)) throw CoderSupport.Corrupt("too many pixels covered with splines");
            float length = (dots.Count - 2) * 1f + dots[^1].Weight;
            if (length <= 0f) continue;
            float inverse = 1f / length;
            for (int k = 0; k < dots.Count; k++)
            {
                float progress = Math.Min(1f, k * inverse), t = 31 * progress;
                Segment s = default;
                s.Color0 = InverseDct(dct.AsSpan(0, 32), t);
                s.Color1 = InverseDct(dct.AsSpan(32, 32), t);
                s.Color2 = InverseDct(dct.AsSpan(64, 32), t);
                AddDot(dots[k].Point, dots[k].Weight, s, InverseDct(dct.AsSpan(96, 32), t), height, byRow, ref limit);
                if (limit == 0) throw CoderSupport.Corrupt("too many pixels covered with splines");
            }
        }
        byRow.Sort();
        _indices = new int[byRow.Count];
        _rowStart = new int[height + 1];
        for (int i = 0; i < byRow.Count; i++)
        {
            _indices[i] = byRow[i].Index;
            _rowStart[byRow[i].Y + 1]++;
        }
        for (int y = 0; y < height; y++) _rowStart[y + 1] += _rowStart[y];
    }

    private void Dequantize(int index, JxlCorrelation color, List<Point> control, float[] dct)
    {
        control.Clear();
        long x = (long)_starts[index].X, y = (long)_starts[index].Y, dx = 0, dy = 0;
        control.Add(new(x, y));
        foreach ((int px, int py) in _splines[index].Points)
        {
            dx += px;
            dy += py;
            Validate(dx, dy);
            x += dx;
            y += dy;
            Validate(x, y);
            control.Add(new(x, y));
        }
        float scale = _adjustment >= 0 ? 1f / (1f + 0.125f * _adjustment) : 1f - 0.125f * _adjustment;
        ReadOnlySpan<float> weights = [0.0042f, 0.075f, 0.07f, 0.3333f];
        for (int c = 0; c < 4; c++)
            for (int i = 0; i < 32; i++)
                dct[c * 32 + i] = _splines[index].Dct[c * 32 + i] * (i == 0 ? SqrtHalf : 1f) * weights[c] * scale;
        float toX = color.X(0), toB = color.B(0);
        for (int i = 0; i < 32; i++)
        {
            dct[i] += toX * dct[32 + i];
            dct[64 + i] += toB * dct[32 + i];
        }
    }

    private static void DrawCatmullRom(List<Point> control, List<Point> result)
    {
        if (control.Count == 1)
        {
            result.Add(control[0]);
            return;
        }
        const int Points = 16;
        control.Insert(0, control[0] + (control[0] - control[1]));
        control.Add(control[^1] + (control[^1] - control[^2]));
        Span<float> d = stackalloc float[3], t = stackalloc float[4];
        Span<Point> a = stackalloc Point[3], b = stackalloc Point[2];
        t[0] = 0;
        for (int start = 0; start < control.Count - 3; start++)
        {
            result.Add(control[start + 1]);
            for (int k = 0; k < 3; k++)
            {
                Point v = control[start + k + 1] - control[start + k];
                d[k] = MathF.Sqrt((float)Math.Sqrt((double)v.X * v.X + (double)v.Y * v.Y));
                t[k + 1] = t[k] + d[k];
            }
            for (int i = 1; i < Points; i++)
            {
                float tt = d[0] + (float)i / Points * d[1];
                for (int k = 0; k < 3; k++)
                    a[k] = control[start + k] + (tt - t[k]) / d[k] * (control[start + k + 1] - control[start + k]);
                for (int k = 0; k < 2; k++) b[k] = a[k] + (tt - t[k]) / (d[k] + d[k + 1]) * (a[k + 1] - a[k]);
                result.Add(b[0] + (tt - t[1]) / d[1] * (b[1] - b[0]));
            }
        }
        result.Add(control[^2]);
    }

    /// <summary>ForEachEquallySpacedPoint(): points along the curve at a distance of one. False when there are too many.</summary>
    private static bool Space(List<Point> points, List<(Point, float)> dots, long limit)
    {
        Point current = points[0];
        dots.Add((current, 1f));
        int next = 0;
        while (next != points.Count)
        {
            Point previous = current;
            float length = 0f;
            while (true)
            {
                if (next == points.Count)
                {
                    dots.Add((previous, length));
                    return dots.Count <= limit;
                }
                Point v = points[next] - previous;
                float step = MathF.Sqrt(v.X * v.X + v.Y * v.Y);
                if (length + step >= 1f)
                {
                    current = previous + (1f - length) / step * v;
                    dots.Add((current, 1f));
                    if (dots.Count > limit) return false;
                    break;
                }
                length += step;
                previous = points[next++];
            }
        }
        return true;
    }

    private void AddDot(Point center, float intensity, Segment s, float sigma, int height, List<(int, int)> byRow, ref long limit)
    {
        if (!(float.IsFinite(sigma) && sigma != 0f && float.IsFinite(1f / sigma) && float.IsFinite(intensity)))
        {
            limit -= Math.Min(limit, 4);
            return;
        }
        float max = Math.Max(Math.Max(0.01f, Math.Abs(s.Color0 * intensity)), Math.Max(Math.Abs(s.Color1 * intensity), Math.Abs(s.Color2 * intensity)));
        float distance = (float)Math.Sqrt(-2 * sigma * sigma * (Math.Log(0.1) * 5f - MathF.Log(max)));
        (s.X, s.Y, s.MaximumDistance) = (center.X, center.Y, distance);
        s.InverseSigma = 1f / sigma;
        s.Intensity = 0.25f * sigma * intensity;
        float cost = 2f * distance + 2f;
        if (!(cost < 1 << 15) || (long)(cost * cost) > limit)
        {
            limit = 0;
            return;
        }
        limit -= (long)(cost * cost);
        long y0 = (long)(center.Y - distance + 0.5f), y1 = (long)(center.Y + distance + 1.5f);
        for (long y = Math.Max(y0, 0); y < Math.Min(y1, height); y++) byRow.Add(((int)y, _segments.Count));
        _segments.Add(s);
    }

    internal bool Touches(int y) => _rowStart[y] != _rowStart[y + 1];

    /// <summary>AddToRow().</summary>
    internal void AddRow(Span<float> x, Span<float> y, Span<float> b, int row)
    {
        for (int i = _rowStart[row]; i < _rowStart[row + 1]; i++) Draw(_segments[_indices[i]], x, y, b, row);
    }

    private static void Draw(in Segment s, Span<float> r0, Span<float> r1, Span<float> r2, int y)
    {
        long x0 = Math.Max(0, (long)(s.X - s.MaximumDistance + 0.5f)), x1 = Math.Min(r0.Length, (long)(s.X + s.MaximumDistance + 1.5f));
        Vector512<float> inverse = Vector512.Create(s.InverseSigma), half = Vector512.Create(0.5f), offset = Vector512.Create(0.353553391f);
        Vector512<float> intensity = Vector512.Create(s.Intensity), dy = Vector512.Create(y - s.Y), dy2 = dy * dy;
        Vector512<float> c0 = Vector512.Create(s.Color0), c1 = Vector512.Create(s.Color1), c2 = Vector512.Create(s.Color2);
        Span<float> tail = stackalloc float[16];
        for (long at = x0; at < x1; at += 16)
        {
            int x = (int)at, n = (int)Math.Min(16, x1 - at);
            Vector512<float> dx = Vector512.ConvertToSingle(Vector512.Create(x) + Vector512<int>.Indices) - Vector512.Create(s.X);
            Vector512<float> distance = Vector512.Sqrt(Vector512.FusedMultiplyAdd(dx, dx, dy2));
            Vector512<float> f = Erf(Vector512.FusedMultiplyAdd(distance, half, offset) * inverse)
                - Erf(Vector512.FusedMultiplyAdd(distance, half, -offset) * inverse);
            Vector512<float> local = intensity * (f * f);
            Add(r0.Slice(x, n), c0, local, tail);
            Add(r1.Slice(x, n), c1, local, tail);
            Add(r2.Slice(x, n), c2, local, tail);
        }
    }

    private static void Add(Span<float> row, Vector512<float> color, Vector512<float> local, Span<float> tail)
    {
        if (row.Length == 16)
        {
            Vector512.FusedMultiplyAdd(color, local, Vector512.Create<float>(row)).CopyTo(row);
            return;
        }
        row.CopyTo(tail);
        Vector512.FusedMultiplyAdd(color, local, Vector512.Create<float>(tail)).CopyTo(tail);
        tail[..row.Length].CopyTo(row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Fma(Vector512<float> a, Vector512<float> b, float c) => Vector512.FusedMultiplyAdd(a, b, Vector512.Create(c));

    /// <summary>FastErff().</summary>
    private static Vector512<float> Erf(Vector512<float> x)
    {
        Vector512<float> a = Vector512.Abs(x);
        Vector512<float> d = Fma(Fma(Fma(Fma(a, Vector512.Create(7.77394369e-02f), 2.05260015e-04f), a, 2.32120216e-01f), a, 2.77820801e-01f), a, 1f);
        d *= d;
        Vector512<float> i = Vector512<float>.One / d, r = Vector512.FusedMultiplyAdd(-i, i, Vector512<float>.One);
        return r ^ (Vector512.LessThanOrEqual(x, Vector512<float>.Zero).AsUInt32() & Vector512.Create(0x80000000u)).AsSingle();
    }

    /// <summary>ContinuousIDCT().</summary>
    private static float InverseDct(ReadOnlySpan<float> dct, float t)
    {
        Vector512<float> at = Vector512.Create(t + 0.5f), root = Vector512.Create(Sqrt2);
        Vector512<float> r = Vector512.FusedMultiplyAdd(root, Vector512.Create(dct) * Cos(Multipliers0 * at), Vector512<float>.Zero);
        return Vector512.Sum(Vector512.FusedMultiplyAdd(root, Vector512.Create(dct[16..]) * Cos(Multipliers1 * at), r));
    }

    /// <summary>FastCosf().</summary>
    private static Vector512<float> Cos(Vector512<float> x)
    {
        Vector512<float> turn = Vector512.Create((float)(Math.PI * 2)), m = x - Vector512.Floor(x * Vector512.Create((float)(0.5 / Math.PI))) * turn;
        Vector512<float> a = Vector512.MinNative(m, turn - m), above = Vector512.GreaterThanOrEqual(a, Vector512.Create((float)(Math.PI / 2)));
        a = Vector512.ConditionalSelect(above, Vector512.Create((float)Math.PI) - a, a) * Vector512.Create(0.25f);
        Vector512<float> x2 = a * a, x4 = x2 * x2;
        Vector512<float> p = Vector512.FusedMultiplyAdd(x4, Vector512.Create(0.06960438f), Fma(x2, Vector512.Create(-0.84087373f), 1.68179268f));
        p = Fma(p, p, -1.414213562f);
        p = Fma(p, p, -1f);
        return p ^ (above.AsUInt32() & Vector512.Create(0x80000000u)).AsSingle();
    }
}
