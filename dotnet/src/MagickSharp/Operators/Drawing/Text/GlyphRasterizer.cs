using HarfBuzz.Raster.Hinting;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// FreeType's anti-aliasing rasteriser (ftgrays.c, non-zero winding): exact area coverage in 24.8 coordinates. Cells live
/// in two flat arrays rather than linked lists; the sums, and so the coverage bytes, are the same.
/// </summary>
internal sealed class GlyphRasterizer
{
    private const int One = 256;

    private int[] _cover = [], _area = [];
    private byte[] _coverage = [], _averaged = [];
    private int _scale, _minX, _minY, _width, _height, _stride;
    private int _x, _y, _cell;

    /// <summary>Column of the first and bottom row of the last render, in pixels, Y up.</summary>
    public int Left => _minX;
    public int Bottom => _minY;
    public int Width => _width;
    public int Height => _height;

    /// <summary>Coverage of a row counted from the bottom.</summary>
    public ReadOnlySpan<byte> Row(int y) => _coverage.AsSpan(y * _width, _width);

    /// <summary>
    /// Renders an outline given in 26.6 pixels. Only pixels in columns [clipX1, clipX2) and rows [clipY1, clipY2) are
    /// produced. Returns false when there are none. Overlapping contours are averaged from 4x4 samples.
    /// </summary>
    public bool Render(ReadOnlySpan<OutlineVerb> verbs, ReadOnlySpan<(int X, int Y)> points, bool overlap,
        int clipX1, int clipY1, int clipX2, int clipY2)
    {
        if (points.IsEmpty) return false;
        (int x1, int y1, int x2, int y2) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
        foreach ((int x, int y) in points)
        {
            (x1, x2) = (Math.Min(x1, x), Math.Max(x2, x));
            (y1, y2) = (Math.Min(y1, y), Math.Max(y2, y));
        }
        (x1, y1, x2, y2) = (x1 >> 6, y1 >> 6, (x2 + 63) >> 6, (y2 + 63) >> 6);
        // Bitmaps beyond 16 bits are refused, as in ft_glyphslot_preset_bitmap().
        if (x1 < -0x8000 || y1 < -0x8000 || x2 > 0x7FFF || y2 > 0x7FFF) return false;
        (x1, y1) = (Math.Max(x1, clipX1), Math.Max(y1, clipY1));
        (x2, y2) = (Math.Min(x2, clipX2), Math.Min(y2, clipY2));
        if (x1 >= x2 || y1 >= y2) return false;
        int scale = overlap ? 4 : 1;
        // FreeType refuses oversampled bitmaps that need more than 16 bits.
        if ((x2 - x1) * scale > 0x7FFF && overlap) return false;
        _scale = 4 * scale;
        (_minX, _minY, _width, _height) = (x1 * scale, y1 * scale, (x2 - x1) * scale, (y2 - y1) * scale);
        if ((long)_width * _height > Array.MaxLength) throw new MagickException("glyph too large to rasterise");
        // One extra cell on the left collects what is left of the window, one on the right absorbs what is right of it.
        _stride = _width + 2;
        int size = _stride * _height + 1;
        if (_cover.Length < size)
        {
            _cover = new int[size];
            _area = new int[size];
        }
        if (_coverage.Length < _width * _height) _coverage = new byte[_width * _height];
        if (overlap && _averaged.Length < _width * _height) _averaged = new byte[_width * _height];

        int p = 0;
        foreach (OutlineVerb v in verbs)
        {
            switch (v)
            {
                case OutlineVerb.MoveTo:
                    (_x, _y) = (points[p].X * _scale, points[p].Y * _scale);
                    SetCell(_x >> 8, _y >> 8);
                    p++;
                    break;
                case OutlineVerb.LineTo:
                    Line(points[p].X * _scale, points[p].Y * _scale);
                    p++;
                    break;
                case OutlineVerb.QuadTo:
                    Conic(points[p], points[p + 1]);
                    p += 2;
                    break;
                case OutlineVerb.CurveTo:
                    Cubic(points[p], points[p + 1], points[p + 2]);
                    p += 3;
                    break;
            }
        }
        Sweep();
        if (overlap) Average();
        return true;
    }

    /// <summary>ft_smooth_overlap_spans(): each sample adds a rounded sixteenth, and 256 saturates to 255.</summary>
    private void Average()
    {
        int width = _width / 4, height = _height / 4;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int sum = 0;
                for (int j = 0; j < 4; j++)
                    foreach (byte c in _coverage.AsSpan((y * 4 + j) * _width + x * 4, 4)) sum += (c + 8) >> 4;
                _averaged[y * width + x] = (byte)(sum - (sum >> 8));
            }
        }
        (_coverage, _averaged) = (_averaged, _coverage);
        (_minX, _minY, _width, _height) = (_minX / 4, _minY / 4, width, height);
    }

    private void Sweep()
    {
        for (int y = 0; y < _height; y++)
        {
            Span<int> covers = _cover.AsSpan(y * _stride, _stride), areas = _area.AsSpan(y * _stride, _stride);
            Span<byte> row = _coverage.AsSpan(y * _width, _width);
            int cover = covers[0] * (One * 2);
            for (int x = 0; x < row.Length; x++)
            {
                cover += covers[x + 1] * (One * 2);
                int c = (cover - areas[x + 1]) >> 9;
                if (c < 0) c = ~c;
                row[x] = (byte)Math.Min(c, 255);
            }
            covers.Clear();
            areas.Clear();
        }
        _cover[^1] = _area[^1] = 0;
    }

    private void SetCell(int x, int y)
    {
        int row = y - _minY;
        _cell = (uint)row >= (uint)_height ? _cover.Length - 1
            : row * _stride + Math.Clamp(x - _minX + 1, 0, _stride - 1);
    }

    private void Add(int dy, int x)
    {
        _cover[_cell] += dy;
        _area[_cell] += dy * x;
    }

    private void Line(int toX, int toY)
    {
        int ey1 = _y >> 8, ey2 = toY >> 8, top = _minY + _height;
        if ((ey1 >= top && ey2 >= top) || (ey1 < _minY && ey2 < _minY))
        {
            (_x, _y) = (toX, toY);
            return;
        }
        int ex1 = _x >> 8, ex2 = toX >> 8, fx1 = _x & 255, fy1 = _y & 255, fx2, fy2;
        long dx = (long)toX - _x, dy = (long)toY - _y;
        if (ex1 == ex2 && ey1 == ey2) { }
        else if (dy == 0)
        {
            SetCell(ex2, ey2);
            (_x, _y) = (toX, toY);
            return;
        }
        else if (dx == 0)
        {
            int step = dy > 0 ? 1 : -1, end = dy > 0 ? One : 0;
            do
            {
                Add(end - fy1, fx1 * 2);
                fy1 = One - end;
                ey1 += step;
                SetCell(ex1, ey1);
            }
            while (ey1 != ey2);
        }
        else
        {
            long prod = dx * fy1 - dy * fx1;
            long inverseX = ex1 != ex2 ? 0xFFFFFFFF / dx : 0, inverseY = ey1 != ey2 ? 0xFFFFFFFF / dy : 0;
            do
            {
                if (prod - dx * One > 0 && prod <= 0)
                {
                    fx2 = 0;
                    fy2 = (int)((ulong)-prod * (ulong)-inverseX >> 32);
                    prod -= dy * One;
                    Add(fy2 - fy1, fx1 + fx2);
                    fx1 = One;
                    fy1 = fy2;
                    ex1--;
                }
                else if (prod - dx * One + dy * One > 0 && prod - dx * One <= 0)
                {
                    prod -= dx * One;
                    fx2 = (int)((ulong)-prod * (ulong)inverseY >> 32);
                    Add(One - fy1, fx1 + fx2);
                    fx1 = fx2;
                    fy1 = 0;
                    ey1++;
                }
                else if (prod + dy * One >= 0 && prod - dx * One + dy * One <= 0)
                {
                    prod += dy * One;
                    fy2 = (int)((ulong)prod * (ulong)inverseX >> 32);
                    Add(fy2 - fy1, fx1 + One);
                    fx1 = 0;
                    fy1 = fy2;
                    ex1++;
                }
                else
                {
                    fx2 = (int)((ulong)prod * (ulong)-inverseY >> 32);
                    prod += dx * One;
                    Add(-fy1, fx1 + fx2);
                    fx1 = fx2;
                    fy1 = One;
                    ey1--;
                }
                SetCell(ex1, ey1);
            }
            while (ex1 != ex2 || ey1 != ey2);
        }
        Add((toY & 255) - fy1, fx1 + (toX & 255));
        (_x, _y) = (toX, toY);
    }

    private bool OutsideRows(int min, int max) => min >> 8 >= _minY + _height || max >> 8 < _minY;

    private void Conic((int X, int Y) control, (int X, int Y) to)
    {
        long x0 = _x, y0 = _y, x1 = control.X * _scale, y1 = control.Y * _scale, x2 = to.X * _scale, y2 = to.Y * _scale;
        if (OutsideRows((int)Math.Min(y0, Math.Min(y1, y2)), (int)Math.Max(y0, Math.Max(y1, y2))))
        {
            (_x, _y) = ((int)x2, (int)y2);
            return;
        }
        long bx = x1 - x0, by = y1 - y0, ax = x2 - x1 - bx, ay = y2 - y1 - by;
        long d = Math.Max(Math.Abs(ax), Math.Abs(ay));
        if (d <= One / 4)
        {
            Line((int)x2, (int)y2);
            return;
        }
        int shift = 0;
        do
        {
            d >>= 2;
            shift++;
        }
        while (d > One / 4);
        // Forward differences in 32.32 fixed point.
        long rx = ax << (33 - 2 * shift), ry = ay << (33 - 2 * shift);
        long qx = (bx << (33 - shift)) + (ax << (32 - 2 * shift)), qy = (by << (33 - shift)) + (ay << (32 - 2 * shift));
        long px = x0 << 32, py = y0 << 32;
        for (int count = 1 << shift; count > 0; count--)
        {
            px += qx;
            py += qy;
            qx += rx;
            qy += ry;
            Line((int)(px >> 32), (int)(py >> 32));
        }
    }

    private void Cubic((int X, int Y) c1, (int X, int Y) c2, (int X, int Y) to)
    {
        Span<int> x = stackalloc int[49], y = stackalloc int[49];
        (x[0], y[0]) = (to.X * _scale, to.Y * _scale);
        (x[1], y[1]) = (c2.X * _scale, c2.Y * _scale);
        (x[2], y[2]) = (c1.X * _scale, c1.Y * _scale);
        (x[3], y[3]) = (_x, _y);
        if (OutsideRows(Math.Min(Math.Min(y[0], y[1]), Math.Min(y[2], y[3])), Math.Max(Math.Max(y[0], y[1]), Math.Max(y[2], y[3]))))
        {
            (_x, _y) = (x[0], y[0]);
            return;
        }
        for (int arc = 0; ;)
        {
            if (arc <= 42 && (Bends(x.Slice(arc, 4)) || Bends(y.Slice(arc, 4))))
            {
                Split(x.Slice(arc, 7));
                Split(y.Slice(arc, 7));
                arc += 3;
                continue;
            }
            Line(x[arc], y[arc]);
            if (arc == 0) return;
            arc -= 3;
        }

        static bool Bends(ReadOnlySpan<int> v) =>
            Math.Abs(2 * v[0] - 3 * v[1] + v[3]) > One / 2 || Math.Abs(v[0] - 3 * v[2] + 2 * v[3]) > One / 2;

        static void Split(Span<int> v)
        {
            v[6] = v[3];
            int a = v[0] + v[1], b = v[1] + v[2], c = v[2] + v[3];
            v[5] = c >> 1;
            c += b;
            v[4] = c >> 2;
            v[1] = a >> 1;
            a += b;
            v[2] = a >> 2;
            v[3] = (a + c) >> 3;
        }
    }
}
