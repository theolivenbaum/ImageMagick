using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>
/// MeanShiftImage() of MagickCore/feature.c: from each pixel a disc moves to the mean place and colour of the similar pixels
/// in it until it settles, and the pixel takes the final colour.
/// </summary>
internal sealed class MeanShift
{
    private const int MaxIterations = 100;

    private readonly Image _image;
    private readonly int _border, _stride, _planeCount;

    /// <summary>Red, green, blue and alpha with a border, one after the other; for gray only one colour plane.</summary>
    private readonly float[] _planes;
    private readonly int _planeSize;

    /// <summary>Runs of up to eight columns of the disc: position, columns as numbers, and which of them belong to it.</summary>
    private readonly (int Dx, int Dy)[] _runs;
    private readonly V[] _columns, _masks;
    private readonly double _limit;
    private readonly bool _random;

    public static void Apply(Image image, int width, int height, double colorDistance)
    {
        MeanShift shift = new(image, width / 2, height / 2, colorDistance * colorDistance);
        try
        {
            Image result = image.Clone();
            _ = result.MutablePixels;
            long area = Math.Max(1L, shift._runs.Length * 8L);
            RowParallel.For(image.Height, image.Width * area * 8, y => shift.Row(y, result.MutableRow(y)));
            image.ReplacePixels(result);
        }
        finally { ArrayPool<float>.Shared.Return(shift._planes); }
    }

    private MeanShift(Image image, int radiusX, int radiusY, double limit)
    {
        (_image, _limit) = (image, limit);
        List<(int, int)> runs = [];
        List<V> columns = [], masks = [];
        long bound = (long)radiusX * radiusY;
        for (int v = -radiusY; v <= radiusY; v++)
        {
            long rest = bound - (long)v * v;
            if (rest < 0) continue;
            int reach = (int)Math.Min(Math.Sqrt(rest), radiusX);
            for (int u = -reach; u <= reach; u += V.Count)
            {
                runs.Add((u, v));
                V column = Vector512.CreateSequence((double)u, 1.0);
                columns.Add(column);
                masks.Add(Vector512.LessThanOrEqual(column, Vector512.Create((double)reach)));
            }
        }
        (_runs, _columns, _masks) = ([.. runs], [.. columns], [.. masks]);
        // Random pixels are drawn at each step, in the order of the original.
        _random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        if (_random)
        {
            _planes = [];
            return;
        }
        // The disc rarely drifts far outside; when it does the slow path takes over.
        _border = Math.Min(Math.Max(radiusX, radiusY), 4096) * 2 + 16;
        _stride = image.Width + 2 * _border;
        _planeSize = checked(_stride * (image.Height + 2 * _border));
        _planeCount = (image.ColorChannels == 1 ? 1 : 3) + (image.HasAlpha ? 1 : 0);
        _planes = ArrayPool<float>.Shared.Rent(checked(_planeSize * _planeCount));
        int n = image.Channels;
        RowParallel.For(image.Height + 2 * _border, _stride * 4L, y =>
        {
            float[] row = ArrayPool<float>.Shared.Rent(_stride * n);
            VirtualPixels.CopyRow(image, -_border, y - _border, _stride, row);
            for (int p = 0; p < _planeCount; p++)
            {
                Span<float> d = _planes.AsSpan(p * _planeSize + y * _stride, _stride);
                int c = image.HasAlpha && p == _planeCount - 1 ? image.ColorChannels : p;
                for (int x = 0, i = c; x < d.Length; x++, i += n) d[x] = row[i];
            }
            ArrayPool<float>.Shared.Return(row);
        });
    }

    private static double Round(double x)
    {
        double low = Math.Floor(x), high = Math.Ceiling(x);
        return x - low < high - x ? low : high;
    }

    private void Row(int y, Span<float> output)
    {
        int n = _image.Channels, colors = _image.ColorChannels;
        bool gray = colors == 1, alpha = _image.HasAlpha;
        ReadOnlySpan<float> input = _image.Row(y);
        Span<float> pixel = stackalloc float[5];
        if (_random)
        {
            for (int x = 0; x < _image.Width; x++) Settle(exact: true, x, y, default, default, default, default, input, output, pixel);
            return;
        }
        ReadOnlySpan<float> red = _planes.AsSpan(0, _planeSize), green = gray ? red : _planes.AsSpan(_planeSize, _planeSize);
        ReadOnlySpan<float> blue = gray ? red : _planes.AsSpan(2 * _planeSize, _planeSize);
        ReadOnlySpan<float> opacity = alpha ? _planes.AsSpan((_planeCount - 1) * _planeSize, _planeSize) : default;
        for (int x = 0, o = 0; x < _image.Width; x++, o += n)
        {
            if (!Settle(exact: false, x, y, red, green, blue, opacity, input, output, pixel))
                Settle(exact: true, x, y, red, green, blue, opacity, input, output, pixel);
        }
    }

    /// <summary>
    /// Follows one pixel. The place decides by rounding which pixels the disc covers, and means like 10.5 are common, so there
    /// the last bit counts: without <paramref name="exact"/> it gives up close to a half, with it sums run in the order of the
    /// original.
    /// </summary>
    private bool Settle(bool exact, int x, int y, ReadOnlySpan<float> red, ReadOnlySpan<float> green, ReadOnlySpan<float> blue,
        ReadOnlySpan<float> opacity, ReadOnlySpan<float> input, Span<float> output, Span<float> pixel)
    {
        int n = _image.Channels, colors = _image.ColorChannels, o = x * n;
        bool gray = colors == 1, alpha = _image.HasAlpha;
        V limit = Vector512.Create(_limit);
        double mx = x, my = y, r = input[o], g = gray ? r : input[o + 1], b = gray ? r : input[o + 2], a = alpha ? input[o + colors] : Quantum.Range;
        for (int i = 0; i < MaxIterations; i++)
        {
            double left = Round(mx) + _border, top = Round(my) + _border;
            double count, sx, sy, sr, sg, sb, sa;
            if (exact || left < _border / 2 || top < _border / 2 || left >= _stride - _border / 2 - V.Count
                || top >= _image.Height + _border + _border / 2)
                Outside(mx, my, r, g, b, pixel, out count, out sx, out sy, out sr, out sg, out sb, out sa);
            else
            {
                V vr = Vector512.Create(r), vg = Vector512.Create(g), vb = Vector512.Create(b);
                V n0 = V.Zero, x0 = V.Zero, y0 = V.Zero, r0 = V.Zero, g0 = V.Zero, b0 = V.Zero, a0 = V.Zero;
                int center = (int)top * _stride + (int)left;
                for (int k = 0; k < _runs.Length; k++)
                {
                    (int dx, int dy) = _runs[k];
                    int at = center + dy * _stride + dx;
                    V pr = Load(red, at), pg = gray ? pr : Load(green, at), pb = gray ? pr : Load(blue, at);
                    V dr = vr - pr, dg = vg - pg, db = vb - pb;
                    V near = Vector512.LessThanOrEqual(dr * dr + dg * dg + db * db, limit) & _masks[k];
                    V one = near & V.One;
                    n0 += one;
                    x0 += near & _columns[k];
                    y0 += one * dy;
                    r0 += near & pr;
                    g0 += near & pg;
                    b0 += near & pb;
                    if (alpha) a0 += near & Load(opacity, at);
                }
                count = Vector512.Sum(n0);
                (sx, sy) = (count * mx + Vector512.Sum(x0), count * my + Vector512.Sum(y0));
                (sr, sg, sb) = (Vector512.Sum(r0), Vector512.Sum(g0), Vector512.Sum(b0));
                sa = Vector512.Sum(a0);
            }
            if (count == 0.0) break;
            double gamma = 1.0 / count;
            // The original's sum of alpha starts at opaque.
            (sx, sy, sr, sg, sb, sa) = (gamma * sx, gamma * sy, gamma * sr, gamma * sg, gamma * sb, gamma * (Quantum.Range + sa));
            double moved = (sx - mx) * (sx - mx) + (sy - my) * (sy - my) + Square(sr - r) + Square(sg - g) + Square(sb - b);
            (mx, my, r, g, b, a) = (sx, sy, sr, sg, sb, sa);
            if (moved <= 3.0) break;
            if (!exact && (NearHalf(mx) || NearHalf(my))) return false;
        }
        output[o] = Quantum.FromDouble(gray ? b : r);
        if (!gray) (output[o + 1], output[o + 2]) = (Quantum.FromDouble(g), Quantum.FromDouble(b));
        if (alpha) output[o + colors] = Quantum.FromDouble(a);
        return true;

        static bool NearHalf(double v) => Math.Abs(v - Math.Floor(v) - 0.5) < 1e-9;
        static double Square(double d) => 255.0 * Quantum.Scale * d * 255.0 * Quantum.Scale * d;
        static V Load(ReadOnlySpan<float> plane, int at) => Vector512.WidenLower(Vector256.Create(plane.Slice(at, 8)).ToVector512());
    }

    /// <summary>One step with the disc beyond the border.</summary>
    private void Outside(double mx, double my, double r, double g, double b, Span<float> pixel, out double count, out double sx,
        out double sy, out double sr, out double sg, out double sb, out double sa)
    {
        count = sx = sy = sr = sg = sb = sa = 0.0;
        int colors = _image.ColorChannels;
        for (int k = 0; k < _runs.Length; k++)
            for (int j = 0; j < V.Count; j++)
            {
                if (_masks[k].AsInt64()[j] == 0) continue;
                double u = _runs[k].Dx + j, v = _runs[k].Dy;
                VirtualPixels.CopyPixel(_image, (int)Math.Clamp(Round(mx + u), int.MinValue / 2, int.MaxValue / 2),
                    (int)Math.Clamp(Round(my + v), int.MinValue / 2, int.MaxValue / 2), pixel);
                double pr = pixel[0], pg = colors == 1 ? pr : pixel[1], pb = colors == 1 ? pr : pixel[2];
                if ((r - pr) * (r - pr) + (g - pg) * (g - pg) + (b - pb) * (b - pb) > _limit) continue;
                count++;
                sx += mx + u;
                sy += my + v;
                sr += pr;
                sg += pg;
                sb += pb;
                if (_image.HasAlpha) sa += pixel[colors];
            }
    }
}
