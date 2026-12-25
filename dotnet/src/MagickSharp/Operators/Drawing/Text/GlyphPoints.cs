using System.Buffers.Binary;
using HarfBuzz.Raster.Hinting;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// Scales TrueType outlines without hinting, exactly as FreeType does: points, component offsets and implied points are each
/// rounded to 1/64 pixel. Returns null for glyphs it cannot read.
/// </summary>
internal sealed class GlyphPoints(ReadOnlyMemory<byte> glyf, ReadOnlyMemory<byte> loca, ReadOnlyMemory<byte> hmtx, int longMetrics, bool longOffsets)
{
    private const int MaxDepth = 8, MaxPoints = 65535;

    private readonly record struct Point(int X, int Y, bool On);

    private sealed class Outline
    {
        public readonly List<Point> Points = [];

        /// <summary>Index after the last point of each contour.</summary>
        public readonly List<int> Ends = [];
        public int Budget = MaxPoints;

        /// <summary>The left edge of the box and of the glyph, in font units.</summary>
        public int MinX, Bearing;
    }

    public OutlineVerbs? Scale(int glyph, int xScale, int yScale)
    {
        Outline o = new();
        if (!Read(o, glyph, 0, xScale, yScale)) return null;
        int shift = FixedPoint.Multiply(o.MinX - o.Bearing, xScale);
        OutlineVerbs result = new();
        int start = 0;
        foreach (int end in o.Ends)
        {
            if (end > start) Decompose(o.Points, start, end, shift, result);
            start = end;
        }
        return result;
    }

    /// <summary>FT_Outline_Decompose().</summary>
    private static void Decompose(List<Point> all, int from, int end, int shift, OutlineVerbs to)
    {
        int count = end - from;
        (int X, int Y) At(int i) => (all[from + i % count].X - shift, all[from + i % count].Y);
        bool On(int i) => all[from + i % count].On;
        static (int, int) Middle((int X, int Y) a, (int X, int Y) b) => ((a.X + b.X) / 2, (a.Y + b.Y) / 2);

        int next = 1, last = count;
        (int X, int Y) start = At(0);
        if (!On(0))
        {
            // Starts at the last point if that is on the curve, else halfway to it.
            if (On(count - 1)) (start, last) = (At(count - 1), count - 1);
            else start = Middle(start, At(count - 1));
            next = 0;
        }
        to.Add(OutlineVerb.MoveTo, start);
        int first = to.Points.Count - 1;
        while (next < last)
        {
            if (On(next))
            {
                to.Add(OutlineVerb.LineTo, At(next++));
                continue;
            }
            (int X, int Y) control = At(next++);
            if (next >= last)
            {
                to.Add(OutlineVerb.QuadTo, control, start);
                return;
            }
            to.Add(OutlineVerb.QuadTo, control, On(next) ? At(next++) : Middle(control, At(next)));
        }
        to.Add(OutlineVerb.LineTo, to.Points[first]);
    }

    /// <summary>Left side bearing and lower edge in font units; null without contours.</summary>
    public (int Bearing, int Bottom)? Origin(int glyph)
    {
        ReadOnlySpan<byte> d = Data(glyph);
        return d.Length < 10 || S16(d, 0) == 0 ? null : (Bearing(glyph), S16(d, 4));
    }

    private ReadOnlySpan<byte> Data(int glyph)
    {
        ReadOnlySpan<byte> l = loca.Span;
        int size = longOffsets ? 4 : 2;
        if ((glyph + 2L) * size > l.Length) return default;
        l = l.Slice(glyph * size, 2 * size);
        (long a, long b) = longOffsets
            ? (BinaryPrimitives.ReadUInt32BigEndian(l), BinaryPrimitives.ReadUInt32BigEndian(l[4..]))
            : (BinaryPrimitives.ReadUInt16BigEndian(l) * 2L, BinaryPrimitives.ReadUInt16BigEndian(l[2..]) * 2L);
        return b <= a || b > glyf.Length ? default : glyf.Span[(int)a..(int)b];
    }

    private int Bearing(int glyph)
    {
        int at = glyph < longMetrics ? glyph * 4 + 2 : longMetrics * 4 + (glyph - longMetrics) * 2;
        return at + 2 <= hmtx.Length ? BinaryPrimitives.ReadInt16BigEndian(hmtx.Span[at..]) : 0;
    }

    private static int S16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt16BigEndian(s[at..]);

    private bool Read(Outline o, int glyph, int depth, int xScale, int yScale)
    {
        ReadOnlySpan<byte> d = Data(glyph);
        if (d.Length < 10) return d.IsEmpty;
        int count = S16(d, 0);
        (o.MinX, o.Bearing) = (S16(d, 2), Bearing(glyph));
        d = d[10..];
        if (count < 0) return depth < MaxDepth && ReadComposite(o, d, depth, xScale, yScale);
        if (count == 0) return true;
        if (d.Length < count * 2 + 2) return false;
        int first = o.Points.Count, points = 0;
        for (int c = 0; c < count; c++)
        {
            int end = (ushort)S16(d, c * 2) + 1;
            if (end < points) return false;
            points = end;
            o.Ends.Add(first + end);
        }
        o.Budget -= points;
        int skip = count * 2 + 2 + (ushort)S16(d, count * 2);
        if (o.Budget < 0 || skip > d.Length) return false;
        d = d[skip..];
        byte[] flags = new byte[points];
        for (int i = 0; i < points;)
        {
            if (d.IsEmpty) return false;
            byte flag = d[0];
            int repeat = 1;
            if ((flag & 8) != 0)
            {
                if (d.Length < 2) return false;
                repeat += d[1];
                d = d[2..];
            }
            else d = d[1..];
            repeat = Math.Min(repeat, points - i);
            flags.AsSpan(i, repeat).Fill(flag);
            i += repeat;
        }
        int[] xs = new int[points];
        if (!Coordinates(ref d, flags, 2, 16, xs)) return false;
        int[] ys = new int[points];
        if (!Coordinates(ref d, flags, 4, 32, ys)) return false;
        for (int i = 0; i < points; i++) o.Points.Add(new(FixedPoint.Multiply(xs[i], xScale), FixedPoint.Multiply(ys[i], yScale), (flags[i] & 1) != 0));
        return true;
    }

    private static bool Coordinates(ref ReadOnlySpan<byte> d, byte[] flags, int isByte, int same, int[] values)
    {
        int v = 0;
        for (int i = 0; i < flags.Length; i++)
        {
            if ((flags[i] & isByte) != 0)
            {
                if (d.IsEmpty) return false;
                v += (flags[i] & same) != 0 ? d[0] : -d[0];
                d = d[1..];
            }
            else if ((flags[i] & same) == 0)
            {
                if (d.Length < 2) return false;
                v += S16(d, 0);
                d = d[2..];
            }
            values[i] = v;
        }
        return true;
    }

    private bool ReadComposite(Outline o, ReadOnlySpan<byte> d, int depth, int xScale, int yScale)
    {
        int start = o.Points.Count;
        (int minX, int bearing) = (o.MinX, o.Bearing);
        while (true)
        {
            if (d.Length < 4 || --o.Budget < 0) return false;
            int flags = (ushort)S16(d, 0), component = (ushort)S16(d, 2);
            d = d[4..];
            int size = ((flags & 1) != 0 ? 4 : 2) + ((flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0);
            if (d.Length < size) return false;
            bool offsets = (flags & 2) != 0;
            (int a, int b) = (flags & 1) != 0 ? offsets ? (S16(d, 0), S16(d, 2)) : ((ushort)S16(d, 0), (ushort)S16(d, 2))
                : offsets ? ((sbyte)d[0], (sbyte)d[1]) : (d[0], d[1]);
            ReadOnlySpan<byte> m = d[((flags & 1) != 0 ? 4 : 2)..size];
            (int xx, int xy, int yx, int yy) = (0x10000, 0, 0, 0x10000);
            if ((flags & 8) != 0) xx = yy = S16(m, 0) * 4;
            else if ((flags & 0x40) != 0) (xx, yy) = (S16(m, 0) * 4, S16(m, 2) * 4);
            else if ((flags & 0x80) != 0) (xx, yx, xy, yy) = (S16(m, 0) * 4, S16(m, 2) * 4, S16(m, 4) * 4, S16(m, 6) * 4);
            d = d[size..];

            int from = o.Points.Count;
            if (!Read(o, component, depth + 1, xScale, yScale)) return false;
            // USE_MY_METRICS
            if ((flags & 0x200) != 0) (minX, bearing) = (o.MinX, o.Bearing);
            bool transformed = (flags & 0xC8) != 0;
            if (transformed)
                for (int i = from; i < o.Points.Count; i++)
                {
                    Point p = o.Points[i];
                    o.Points[i] = p with
                    {
                        X = FixedPoint.Multiply(p.X, xx) + FixedPoint.Multiply(p.Y, xy), Y = FixedPoint.Multiply(p.X, yx) + FixedPoint.Multiply(p.Y, yy),
                    };
                }
            int dx, dy;
            if (offsets)
            {
                if (transformed && (flags & 0x800) != 0)
                    (a, b) = (FixedPoint.Multiply(a, (int)Math.Round(double.Hypot(xx, xy))), FixedPoint.Multiply(b, (int)Math.Round(double.Hypot(yy, yx))));
                (dx, dy) = (FixedPoint.Multiply(a, xScale), FixedPoint.Multiply(b, yScale));
            }
            else
            {
                if (start + a >= from || from + b >= o.Points.Count) return false;
                (dx, dy) = (o.Points[start + a].X - o.Points[from + b].X, o.Points[start + a].Y - o.Points[from + b].Y);
            }
            if ((dx | dy) != 0)
                for (int i = from; i < o.Points.Count; i++) o.Points[i] = o.Points[i] with { X = o.Points[i].X + dx, Y = o.Points[i].Y + dy };
            if ((flags & 0x20) == 0) break;
        }
        (o.MinX, o.Bearing) = (minX, bearing);
        return true;
    }
}

/// <summary>Collects an outline: one point per move or line, two per conic.</summary>
internal sealed class OutlineVerbs
{
    public readonly List<OutlineVerb> Verbs = [];
    public readonly List<(int X, int Y)> Points = [];

    public void Add(OutlineVerb verb, params ReadOnlySpan<(int X, int Y)> points)
    {
        Verbs.Add(verb);
        Points.AddRange(points);
    }
}
