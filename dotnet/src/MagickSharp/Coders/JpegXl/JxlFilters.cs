// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>
/// The gaborish and edge-preserving filters as a chain that works row by row: each step keeps the last eight rows of its
/// result, so a picture passes through all of them within the processor's cache. One instance serves one range of rows.
/// </summary>
internal sealed class JxlFilterChain : IDisposable
{
    private enum Step { Source, Gaborish, Epf0, Epf1, Epf2 }

    internal const float InverseSigmaNumerator = -1.1715728752538099024f, MinSigma = -3.90524291751269967465540850526868f;
    private const int Margin = 16, Ring = 8;

    private readonly JxlPlane[] _planes;
    private readonly JxlLoopFilter _filter;
    private readonly JxlPlane? _sigma;
    private readonly int _width, _height, _stride, _rowSize;
    private readonly Step[] _steps;
    private readonly int[] _next;
    private readonly float[][] _rows;
    private readonly float[] _sigmaRow, _gaborish = new float[9];
    private int _sigmaAt = -1, _sigmaStep = -1;
    private bool _sigmaAny;

    /// <param name="sigma">For each block of 8x8 the inverse of its filter strength.</param>
    /// <param name="first">The first row that will be asked for.</param>
    internal JxlFilterChain(JxlPlane[] planes, int width, int height, JxlLoopFilter filter, JxlPlane? sigma, int first)
    {
        (_planes, _width, _height, _filter, _sigma) = (planes, width, height, filter, sigma);
        _stride = JxlPlane.Pad(width) + 2 * Margin;
        _rowSize = _stride * 3;
        _steps = Steps(filter);
        _next = new int[_steps.Length];
        _rows = new float[_steps.Length][];
        for (int i = _steps.Length - 1; i >= 0; i--)
        {
            _next[i] = first;
            first = Math.Max(0, first - Border(_steps[i]));
            _rows[i] = ArrayPool<float>.Shared.Rent(_rowSize * Ring);
        }
        _sigmaRow = ArrayPool<float>.Shared.Rent(_stride);
        for (int c = 0; c < 3; c++)
        {
            float w1 = filter.GaborishWeights[2 * c], w2 = filter.GaborishWeights[2 * c + 1], mul = 1f / (1f + 4 * (w1 + w2));
            (_gaborish[3 * c], _gaborish[3 * c + 1], _gaborish[3 * c + 2]) = (mul, w1 * mul, w2 * mul);
        }
    }

    internal static bool IsNeeded(JxlLoopFilter f) => f.Gaborish || f.EpfIterations > 0;

    private static Step[] Steps(JxlLoopFilter f)
    {
        List<Step> steps = [Step.Source];
        if (f.Gaborish) steps.Add(Step.Gaborish);
        if (f.EpfIterations >= 3) steps.Add(Step.Epf0);
        if (f.EpfIterations >= 1) steps.Add(Step.Epf1);
        if (f.EpfIterations >= 2) steps.Add(Step.Epf2);
        return [.. steps];
    }

    private static int Border(Step s) => s switch { Step.Epf0 => 3, Step.Epf1 => 2, Step.Source => 0, _ => 1 };

    public void Dispose()
    {
        foreach (float[] r in _rows) ArrayPool<float>.Shared.Return(r);
        ArrayPool<float>.Shared.Return(_sigmaRow);
    }

    /// <summary>The filtered row y. Rows must be asked for in order.</summary>
    internal void CopyRow(int y, Span<float> r, Span<float> g, Span<float> b)
    {
        int last = _steps.Length - 1, n = _stride - 2 * Margin;
        Ensure(last, y);
        ReadOnlySpan<float> rows = Row(last, y);
        rows.Slice(Margin, n).CopyTo(r);
        rows.Slice(_stride + Margin, n).CopyTo(g);
        rows.Slice(2 * _stride + Margin, n).CopyTo(b);
    }

    private Span<float> Row(int step, int y) => _rows[step].AsSpan((y & Ring - 1) * _rowSize, _rowSize);

    /// <summary>Row y + offset of a step, reflected at the edges of the picture.</summary>
    private ReadOnlySpan<float> Input(int step, int y)
    {
        while ((uint)y >= (uint)_height) y = y < 0 ? -1 - y : 2 * _height - 1 - y;
        return Row(step, y);
    }

    private void Ensure(int step, int y)
    {
        while (_next[step] <= y)
        {
            int at = _next[step]++;
            Span<float> o = Row(step, at);
            if (step == 0)
            {
                for (int c = 0; c < 3; c++) _planes[c].Row(at).CopyTo(o[(c * _stride + Margin)..]);
            }
            else
            {
                Ensure(step - 1, Math.Min(at + Border(_steps[step]), _height - 1));
                switch (_steps[step])
                {
                    case Step.Gaborish: Gaborish(step - 1, at, o); break;
                    case Step.Epf0: Epf0(step - 1, at, o); break;
                    case Step.Epf1: Epf1(step - 1, at, o); break;
                    default: Epf2(step - 1, at, o); break;
                }
            }
            for (int c = 0; c < 3; c++) Mirror(o.Slice(c * _stride, _stride), _width);
        }
    }

    /// <summary>Reflects the ends of a row into its margins.</summary>
    private static void Mirror(Span<float> row, int width)
    {
        for (int i = 0; i < 3; i++)
        {
            int k = i, j = width - 1 - i;
            while ((uint)k >= (uint)width) k = k < 0 ? -1 - k : 2 * width - 1 - k;
            while ((uint)j >= (uint)width) j = j < 0 ? -1 - j : 2 * width - 1 - j;
            row[Margin - 1 - i] = row[Margin + k];
            row[Margin + width + i] = row[Margin + j];
        }
    }

    private void Gaborish(int from, int y, Span<float> output)
    {
        ReadOnlySpan<float> top = Input(from, y - 1), middle = Input(from, y), bottom = Input(from, y + 1);
        for (int c = 0; c < 3; c++)
        {
            Vector512<float> w0 = Vector512.Create(_gaborish[3 * c]), w1 = Vector512.Create(_gaborish[3 * c + 1]), w2 = Vector512.Create(_gaborish[3 * c + 2]);
            int at = c * _stride + Margin - 1, n = _stride - 2 * Margin;
            ReadOnlySpan<float> t = top.Slice(at, n + 2), m = middle.Slice(at, n + 2), b = bottom.Slice(at, n + 2);
            Span<float> o = output.Slice(at + 1, n);
            while (o.Length >= 16)
            {
                Vector512<float> s1 = Load(m, 0) + Load(m, 2) + (Load(t, 1) + Load(b, 1));
                Vector512<float> s2 = Load(t, 0) + Load(t, 2) + (Load(b, 0) + Load(b, 2));
                Vector512.FusedMultiplyAdd(s2, w2, Vector512.FusedMultiplyAdd(s1, w1, Load(m, 1) * w0)).CopyTo(o);
                t = t[16..];
                m = m[16..];
                b = b[16..];
                o = o[16..];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Load(ReadOnlySpan<float> s, int at) => Vector512.Create(s.Slice(at, 16));

    /// <summary>
    /// Fills the row with the factors of the weights: zero where the block is not filtered. False when the whole row is not.
    /// </summary>
    private bool PrepareSigma(int y, Step step)
    {
        // Rows of one step within a block differ at its first and last row only.
        bool edge = (y & 7) is 0 or 7;
        int key = (y >> 3) * 2 + (edge ? 1 : 0);
        if (_sigmaAt == key && _sigmaStep == (int)step) return _sigmaAny;
        (_sigmaAt, _sigmaStep) = (key, (int)step);
        float scale = step switch { Step.Epf0 => (float)(_filter.Pass0SigmaScale * 1.65), Step.Epf1 => 1.65f, _ => (float)(_filter.Pass2SigmaScale * 1.65) };
        float border = scale * _filter.BorderSadMul, inner = edge ? border : scale;
        ReadOnlySpan<float> sigma = _sigma is null ? default : _sigma.Row(y >> 3);
        float same = InverseSigmaNumerator / _filter.SigmaForModular;
        _sigmaAny = false;
        int n = _stride - 2 * Margin;
        Span<float> row = _sigmaRow.AsSpan(0, n);
        for (int x = 0; x < n; x += 8)
        {
            float s = sigma.IsEmpty ? same : x < _width ? sigma[x >> 3] : float.NegativeInfinity;
            Span<float> block = row.Slice(x, 8);
            if (s < MinSigma)
            {
                block.Clear();
                continue;
            }
            _sigmaAny = true;
            block.Fill(s * inner);
            block[0] = block[7] = s * border;
        }
        return _sigmaAny;
    }

    private void Copy(int from, int y, Span<float> output) => Input(from, y).CopyTo(output);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Distance(Vector512<float> a, Vector512<float> b) => Vector512.Abs(a - b);

    /// <summary>The sums of the samples, their weights and the way to write their quotient.</summary>
    private struct Sums(Vector512<float> x, Vector512<float> y, Vector512<float> b)
    {
        private Vector512<float> _x = x, _y = y, _b = b, _w = Vector512<float>.One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(Vector512<float> x, Vector512<float> y, Vector512<float> b, Vector512<float> sad, Vector512<float> sigma)
        {
            Vector512<float> w = Vector512.MaxNative(Vector512.FusedMultiplyAdd(sad, sigma, Vector512<float>.One), Vector512<float>.Zero);
            _w += w;
            _x = Vector512.FusedMultiplyAdd(w, x, _x);
            _y = Vector512.FusedMultiplyAdd(w, y, _y);
            _b = Vector512.FusedMultiplyAdd(w, b, _b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void Store(Vector512<float> sigma, Vector512<float> x, Vector512<float> y, Vector512<float> b, Span<float> ox, Span<float> oy, Span<float> ob)
        {
            Vector512<float> i = Vector512<float>.One / _w, skip = Vector512.Equals(sigma, Vector512<float>.Zero);
            Vector512.ConditionalSelect(skip, x, _x * i).CopyTo(ox);
            Vector512.ConditionalSelect(skip, y, _y * i).CopyTo(oy);
            Vector512.ConditionalSelect(skip, b, _b * i).CopyTo(ob);
        }
    }

    private static ReadOnlySpan<sbyte> Offsets0 => [-2, 0, -1, -1, -1, 0, -1, 1, 0, -2, 0, -1, 0, 1, 0, 2, 1, -1, 1, 0, 1, 1, 2, 0];

    private void Epf0(int from, int y, Span<float> output)
    {
        if (!PrepareSigma(y, Step.Epf0))
        {
            Copy(from, y, output);
            return;
        }
        int n = _stride - 2 * Margin, stride = _stride;
        // The rows once more, one after another, so that offsets are plain additions.
        float[] rented = ArrayPool<float>.Shared.Rent(_rowSize * 7);
        Span<float> rows = rented.AsSpan(0, _rowSize * 7);
        for (int i = 0; i < 7; i++) Input(from, y - 3 + i).CopyTo(rows[(i * _rowSize)..]);
        ReadOnlySpan<float> sigmaRow = _sigmaRow;
        for (int x = 0; x < n; x += 16)
        {
            Vector512<float> sigma = Load(sigmaRow, x);
            int center = 3 * _rowSize + Margin + x;
            Vector512<float> cx = Load(rows, center), cy = Load(rows, center + stride), cb = Load(rows, center + 2 * stride);
            Sums sums = new(cx, cy, cb);
            for (int i = 0; i < 12; i++)
            {
                int other = center + Offsets0[2 * i] * _rowSize + Offsets0[2 * i + 1];
                Vector512<float> sad = Vector512<float>.Zero;
                for (int c = 0; c < 3; c++)
                {
                    int p = center + c * stride, q = other + c * stride;
                    Vector512<float> s = Distance(Load(rows, p), Load(rows, q)) + Distance(Load(rows, p - _rowSize), Load(rows, q - _rowSize));
                    s += Distance(Load(rows, p - 1), Load(rows, q - 1));
                    s += Distance(Load(rows, p + _rowSize), Load(rows, q + _rowSize));
                    s += Distance(Load(rows, p + 1), Load(rows, q + 1));
                    sad = Vector512.FusedMultiplyAdd(s, Vector512.Create(_filter.ChannelScale[c]), sad);
                }
                sums.Add(Load(rows, other), Load(rows, other + stride), Load(rows, other + 2 * stride), sad, sigma);
            }
            int o = Margin + x;
            sums.Store(sigma, cx, cy, cb, output.Slice(o, 16), output.Slice(o + stride, 16), output.Slice(o + 2 * stride, 16));
        }
        ArrayPool<float>.Shared.Return(rented);
    }

    private void Epf1(int from, int y, Span<float> output)
    {
        if (!PrepareSigma(y, Step.Epf1))
        {
            Copy(from, y, output);
            return;
        }
        int n = _stride - 2 * Margin, stride = _stride;
        ReadOnlySpan<float> r0 = Input(from, y - 2), r1 = Input(from, y - 1), r2 = Input(from, y), r3 = Input(from, y + 1), r4 = Input(from, y + 2);
        ReadOnlySpan<float> sigmaRow = _sigmaRow;
        Vector512<float> scale0 = Vector512.Create(_filter.ChannelScale[0]), scale1 = Vector512.Create(_filter.ChannelScale[1]), scale2 = Vector512.Create(_filter.ChannelScale[2]);
        for (int x = 0; x < n; x += 16)
        {
            Vector512<float> sigma = Load(sigmaRow, x);
            int at = Margin + x;
            Vector512<float> sad0 = Vector512<float>.Zero, sad1 = sad0, sad2 = sad0, sad3 = sad0;
            Sad1(r0, r1, r2, r3, r4, at, scale0, ref sad0, ref sad1, ref sad2, ref sad3);
            Sad1(r0, r1, r2, r3, r4, at + stride, scale1, ref sad0, ref sad1, ref sad2, ref sad3);
            Sad1(r0, r1, r2, r3, r4, at + 2 * stride, scale2, ref sad0, ref sad1, ref sad2, ref sad3);
            Vector512<float> cx = Load(r2, at), cy = Load(r2, at + stride), cb = Load(r2, at + 2 * stride);
            Sums sums = new(cx, cy, cb);
            sums.Add(Load(r1, at), Load(r1, at + stride), Load(r1, at + 2 * stride), sad0, sigma);
            sums.Add(Load(r2, at - 1), Load(r2, at + stride - 1), Load(r2, at + 2 * stride - 1), sad1, sigma);
            sums.Add(Load(r2, at + 1), Load(r2, at + stride + 1), Load(r2, at + 2 * stride + 1), sad2, sigma);
            sums.Add(Load(r3, at), Load(r3, at + stride), Load(r3, at + 2 * stride), sad3, sigma);
            sums.Store(sigma, cx, cy, cb, output.Slice(at, 16), output.Slice(at + stride, 16), output.Slice(at + 2 * stride, 16));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sad1(ReadOnlySpan<float> r0, ReadOnlySpan<float> r1, ReadOnlySpan<float> r2, ReadOnlySpan<float> r3, ReadOnlySpan<float> r4, int at,
        Vector512<float> scale, ref Vector512<float> sad0, ref Vector512<float> sad1, ref Vector512<float> sad2, ref Vector512<float> sad3)
    {
        Vector512<float> p20 = Load(r0, at), p11 = Load(r1, at - 1), p21 = Load(r1, at), p31 = Load(r1, at + 1);
        Vector512<float> p02 = Load(r2, at - 2), p12 = Load(r2, at - 1), p22 = Load(r2, at), p32 = Load(r2, at + 1), p42 = Load(r2, at + 2);
        Vector512<float> p13 = Load(r3, at - 1), p23 = Load(r3, at), p33 = Load(r3, at + 1), p24 = Load(r4, at);
        Vector512<float> a = Distance(p12, p22), b = Distance(p22, p21), c = Distance(p22, p32), d = Distance(p22, p23);
        sad0 = Vector512.FusedMultiplyAdd(Distance(p20, p21) + Distance(p11, p12) + b + Distance(p31, p32) + d, scale, sad0);
        sad1 = Vector512.FusedMultiplyAdd(Distance(p11, p21) + Distance(p02, p12) + a + c + Distance(p13, p23), scale, sad1);
        sad2 = Vector512.FusedMultiplyAdd(Distance(p31, p21) + a + c + Distance(p42, p32) + Distance(p33, p23), scale, sad2);
        sad3 = Vector512.FusedMultiplyAdd(b + Distance(p13, p12) + d + Distance(p33, p32) + Distance(p24, p23), scale, sad3);
    }

    private void Epf2(int from, int y, Span<float> output)
    {
        if (!PrepareSigma(y, Step.Epf2))
        {
            Copy(from, y, output);
            return;
        }
        int n = _stride - 2 * Margin, stride = _stride;
        ReadOnlySpan<float> r0 = Input(from, y - 1), r1 = Input(from, y), r2 = Input(from, y + 1), sigmaRow = _sigmaRow;
        Vector512<float> scale0 = Vector512.Create(_filter.ChannelScale[0]), scale1 = Vector512.Create(_filter.ChannelScale[1]), scale2 = Vector512.Create(_filter.ChannelScale[2]);
        for (int x = 0; x < n; x += 16)
        {
            Vector512<float> sigma = Load(sigmaRow, x);
            int at = Margin + x;
            Vector512<float> cx = Load(r1, at), cy = Load(r1, at + stride), cb = Load(r1, at + 2 * stride);
            Sums sums = new(cx, cy, cb);
            for (int i = 0; i < 4; i++)
            {
                ReadOnlySpan<float> r = i == 0 ? r0 : i == 3 ? r2 : r1;
                int p = i == 1 ? at - 1 : i == 2 ? at + 1 : at;
                Vector512<float> px = Load(r, p), py = Load(r, p + stride), pb = Load(r, p + 2 * stride);
                Vector512<float> sad = Vector512.FusedMultiplyAdd(Distance(pb, cb), scale2, Vector512.FusedMultiplyAdd(Distance(py, cy), scale1, Distance(px, cx) * scale0));
                sums.Add(px, py, pb, sad, sigma);
            }
            sums.Store(sigma, cx, cy, cb, output.Slice(at, 16), output.Slice(at + stride, 16), output.Slice(at + 2 * stride, 16));
        }
    }
}

/// <summary>Filters that make a new plane: upsampling of colour, chroma and extra channels.</summary>
internal static class JxlResample
{
    private const int Margin = 16;

    private static int Reflect(int i, int size)
    {
        while ((uint)i >= (uint)size) i = i < 0 ? -1 - i : 2 * size - 1 - i;
        return i;
    }

    /// <summary>A row with reflected margins of 16 samples.</summary>
    private static void Load(JxlPlane plane, int width, int y, Span<float> row)
    {
        plane.Row(y).CopyTo(row[Margin..]);
        for (int i = 1; i <= 2; i++)
        {
            row[Margin - i] = row[Margin + Reflect(-i, width)];
            row[Margin + width - 1 + i] = row[Margin + Reflect(width - 1 + i, width)];
        }
    }

    /// <summary>Doubles a chroma plane that has <paramref name="width"/> x <paramref name="height"/> samples in use.</summary>
    internal static JxlPlane UpsampleChroma(JxlPlane source, int width, int height, bool horizontal)
    {
        Vector512<float> most = Vector512.Create(0.75f), rest = Vector512.Create(0.25f);
        JxlPlane result = new(horizontal ? source.Stride * 2 : source.Width, horizontal ? source.Height : source.Height * 2);
        RowParallel.ForRange(height, width * 4L, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(source.Stride + 2 * Margin);
            Span<float> row = rented.AsSpan(0, source.Stride + 2 * Margin);
            for (int y = from; y < to; y++)
            {
                if (horizontal)
                {
                    Load(source, width, y, row);
                    Span<float> o = result.Row(y);
                    for (int x = 0; x < source.Stride; x += 16)
                    {
                        ReadOnlySpan<float> at = row.Slice(Margin - 1 + x, 18);
                        Vector512<float> current = Vector512.Create(at[1..]) * most;
                        Vector512<float> left = Vector512.FusedMultiplyAdd(rest, Vector512.Create(at), current);
                        Vector512<float> right = Vector512.FusedMultiplyAdd(rest, Vector512.Create(at[2..]), current);
                        Interleave(left, right, o.Slice(2 * x, 32));
                    }
                    continue;
                }
                ReadOnlySpan<float> top = source.Row(Reflect(y - 1, height)), middle = source.Row(y), bottom = source.Row(Reflect(y + 1, height));
                Span<float> o0 = result.Row(2 * y), o1 = result.Row(2 * y + 1);
                for (int x = 0; x < source.Stride; x += 16)
                {
                    Vector512<float> current = Vector512.Create(middle[x..]) * most;
                    Vector512.FusedMultiplyAdd(Vector512.Create(top[x..]), rest, current).CopyTo(o0[x..]);
                    Vector512.FusedMultiplyAdd(Vector512.Create(bottom[x..]), rest, current).CopyTo(o1[x..]);
                }
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        return result;
    }

    private static void Interleave(Vector512<float> a, Vector512<float> b, Span<float> o)
    {
        Span<float> t = stackalloc float[32];
        a.CopyTo(t);
        b.CopyTo(t[16..]);
        for (int i = 0; i < 16; i++) (o[2 * i], o[2 * i + 1]) = (t[i], t[16 + i]);
    }

    /// <summary>UpsamplingStage: by 2, 4 or 8, with a kernel of 5x5 samples for each position.</summary>
    internal static JxlPlane Upsample(JxlPlane source, int width, int height, int factor, float[] weights)
    {
        // One kernel for each position in the enlarged sample.
        float[] kernels = new float[factor * factor * 25];
        int half = factor / 2;
        for (int oy = 0; oy < factor; oy++)
            for (int ox = 0; ox < factor; ox++)
                for (int k = 0; k < 25; k++)
                {
                    int iy = k / 5, ix = k % 5, ky = oy, kx = ox;
                    if (oy >= half) (ky, iy) = (factor - 1 - oy, 4 - iy);
                    if (ox >= half) (kx, ix) = (factor - 1 - ox, 4 - ix);
                    int i = 5 * ky + iy, j = 5 * kx + ix, low = Math.Min(i, j), high = Math.Max(i, j);
                    kernels[(oy * factor + ox) * 25 + k] = weights[5 * half * low - low * (low - 1) / 2 + high - low];
                }
        JxlPlane result = new(source.Stride * factor, height * factor);
        RowParallel.ForRange(height, (long)width * factor * factor * 25, (from, to) =>
        {
            int stride = source.Stride + 2 * Margin, padded = JxlPlane.Pad(width);
            float[] rented = ArrayPool<float>.Shared.Rent(stride * 5);
            Span<float> rows = rented.AsSpan(0, stride * 5);
            Span<float> points = stackalloc float[16 * 8];
            for (int y = from; y < to; y++)
            {
                for (int i = 0; i < 5; i++) Load(source, width, Reflect(y - 2 + i, height), rows.Slice(i * stride, stride));
                for (int x = 0; x < padded; x += 16)
                {
                    Vector512<float> min = Vector512.Create<float>(rows.Slice(2 * stride + Margin + x, 16)), max = min;
                    for (int k = 0; k < 25; k++)
                    {
                        Vector512<float> v = Vector512.Create<float>(rows.Slice(k / 5 * stride + Margin + x + k % 5 - 2, 16));
                        min = Vector512.MinNative(v, min);
                        max = Vector512.MaxNative(v, max);
                    }
                    for (int oy = 0; oy < factor; oy++)
                    {
                        for (int ox = 0; ox < factor; ox++)
                        {
                            ReadOnlySpan<float> kernel = kernels.AsSpan((oy * factor + ox) * 25, 25);
                            Vector512<float> sum = Vector512<float>.Zero;
                            for (int k = 0; k < kernel.Length; k++)
                            {
                                Vector512<float> v = Vector512.Create<float>(rows.Slice(k / 5 * stride + Margin + x + k % 5 - 2, 16));
                                sum = Vector512.FusedMultiplyAdd(Vector512.Create(kernel[k]), v, sum);
                            }
                            Vector512.MinNative(Vector512.MaxNative(sum, min), max).CopyTo(points[(ox * 16)..]);
                        }
                        Span<float> o = result.Row(y * factor + oy).Slice(x * factor, 16 * factor);
                        for (int i = 0; i < 16; i++)
                            for (int ox = 0; ox < factor; ox++) o[i * factor + ox] = points[ox * 16 + i];
                    }
                }
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        return result;
    }
}

/// <summary>Synthetic film grain.</summary>
internal sealed class JxlNoise
{
    private const int Lanes = 8, Batch = 16;
    private readonly float[] _strength = new float[8];

    internal JxlNoise(ref JxlBitReader br)
    {
        foreach (ref float f in _strength.AsSpan()) f = br.Read(10) / 1024f;
    }

    private bool HasAny => Array.Exists(_strength, static f => Math.Abs(f) > 1e-3f);

    private static ulong Mix(ulong z)
    {
        z = (z ^ z >> 30) * 0xBF58476D1CE4E5B9;
        z = (z ^ z >> 27) * 0x94D049BB133111EB;
        return z ^ z >> 31;
    }

    /// <summary>Random3Planes() for one tile of 256 (group size) samples, cut at the edges of the planes.</summary>
    private static void Fill(JxlPlane[] planes, int x0, int y0, int size, uint visible, uint invisible, int width, int height)
    {
        Span<ulong> s = stackalloc ulong[2 * Lanes];
        s[0] = Mix(((ulong)visible << 32) + invisible + 0x9E3779B97F4A7C15);
        s[Lanes] = Mix(((ulong)(uint)x0 << 32) + (uint)y0 + 0x9E3779B97F4A7C15);
        for (int i = 1; i < Lanes; i++) (s[i], s[Lanes + i]) = (Mix(s[i - 1]), Mix(s[Lanes + i - 1]));
        Vector512<ulong> a = Vector512.Create<ulong>(s), b = Vector512.Create<ulong>(s[Lanes..]);
        int w = Math.Min(size, width - x0), h = Math.Min(size, height - y0);
        foreach (JxlPlane p in planes)
        {
            for (int y = 0; y < h; y++)
            {
                Span<float> row = p.Row(y0 + y)[x0..];
                // The original draws a batch after the last full one even when the row has no more samples.
                for (int x = 0; x <= w; x += Batch)
                {
                    Vector512<ulong> bits = a + b, t = a ^ a << 23;
                    a = b;
                    b = t ^ b ^ t >> 18 ^ b >> 5;
                    if (x < w) (bits.AsUInt32() >> 9 | Vector512.Create(0x3F800000u)).AsSingle().CopyTo(row[x..]);
                }
            }
        }
    }

    /// <summary>Adds noise to the colour planes.</summary>
    internal void Apply(JxlPlane[] color, int width, int height, int groupSize, uint visible, uint invisible, JxlCorrelation correlation)
    {
        if (!HasAny) return;
        JxlPlane[] noise = [new(width, height), new(width, height), new(width, height)];
        int tilesX = JxlFrameSize.DivCeil(width, groupSize), tilesY = JxlFrameSize.DivCeil(height, groupSize);
        RowParallel.For(tilesX * tilesY, (long)groupSize * groupSize * 3, i => Fill(noise, i % tilesX * groupSize, i / tilesX * groupSize, groupSize, visible, invisible, width, height));
        float toX = correlation.X(0), toB = correlation.B(0);
        RowParallel.ForRange(height, width * 60L, (from, to) =>
        {
            int padded = JxlPlane.Pad(width), stride = padded + 32;
            float[] rented = ArrayPool<float>.Shared.Rent(stride * 5 + 3 * padded);
            Span<float> rows = rented.AsSpan(0, stride * 5), convolved = rented.AsSpan(stride * 5, 3 * padded);
            for (int y = from; y < to; y++)
            {
                for (int c = 0; c < 3; c++) Convolve(noise[c], y, rows, stride, convolved.Slice(c * padded, padded));
                Add(color[0].Row(y), color[1].Row(y), color[2].Row(y), convolved, padded, toX, toB);
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        foreach (JxlPlane p in noise) p.Release();
    }

    private static void Convolve(JxlPlane noise, int y, Span<float> rows, int stride, Span<float> output)
    {
        int width = noise.Width, height = noise.Height;
        for (int i = 0; i < 5; i++)
        {
            int at = y - 2 + i;
            while ((uint)at >= (uint)height) at = at < 0 ? -1 - at : 2 * height - 1 - at;
            Span<float> row = rows.Slice(i * stride, stride);
            noise.Row(at).CopyTo(row[16..]);
            for (int k = 1; k <= 2; k++)
            {
                int l = k - 1, r = width - k;
                while ((uint)l >= (uint)width) l = 2 * width - 1 - l < 0 ? 0 : 2 * width - 1 - l;
                while ((uint)r >= (uint)width) r = -1 - r;
                row[16 - k] = row[16 + l];
                row[16 + width - 1 + k] = row[16 + r];
            }
        }
        for (int x = 0; x < output.Length; x += 16)
        {
            Vector512<float> others = Vector512<float>.Zero;
            for (int i = -2; i <= 2; i++)
            {
                int at = 16 + x + i;
                others += Vector512.Create<float>(rows.Slice(at, 16));
                others += Vector512.Create<float>(rows.Slice(stride + at, 16));
                others += Vector512.Create<float>(rows.Slice(3 * stride + at, 16));
                others += Vector512.Create<float>(rows.Slice(4 * stride + at, 16));
            }
            int center = 2 * stride + 16 + x;
            others += Vector512.Create<float>(rows.Slice(center - 2, 16));
            others += Vector512.Create<float>(rows.Slice(center - 1, 16));
            others += Vector512.Create<float>(rows.Slice(center + 1, 16));
            others += Vector512.Create<float>(rows.Slice(center + 2, 16));
            Vector512.FusedMultiplyAdd(others, Vector512.Create(0.16f), Vector512.Create<float>(rows.Slice(center, 16)) * Vector512.Create(-3.84f)).CopyTo(output[x..]);
        }
    }

    private void Add(Span<float> px, Span<float> py, Span<float> pb, ReadOnlySpan<float> noise, int padded, float toX, float toB)
    {
        Vector512<float> half = Vector512.Create(0.5f), norm = Vector512.Create(0.22f), own = Vector512.Create(0.0078125f), shared = Vector512.Create(0.9921875f);
        for (int x = 0; x < padded; x += 16)
        {
            Vector512<float> vx = Vector512.Create<float>(px.Slice(x, 16)), vy = Vector512.Create<float>(py.Slice(x, 16)), vb = Vector512.Create<float>(pb.Slice(x, 16));
            Vector512<float> strengthG = Strength((vy - vx) * half), strengthR = Strength((vy + vx) * half);
            Vector512<float> r = Vector512.Create(noise.Slice(x, 16)) * norm, g = Vector512.Create(noise.Slice(padded + x, 16)) * norm, c = Vector512.Create(noise.Slice(2 * padded + x, 16)) * norm;
            Vector512<float> red = strengthR * Vector512.FusedMultiplyAdd(own, r, shared * c), green = strengthG * Vector512.FusedMultiplyAdd(own, g, shared * c);
            Vector512<float> both = red + green;
            (Vector512.FusedMultiplyAdd(Vector512.Create(toX), both, red - green) + vx).CopyTo(px[x..]);
            (vy + both).CopyTo(py[x..]);
            Vector512.FusedMultiplyAdd(Vector512.Create(toB), both, vb).CopyTo(pb[x..]);
        }
    }

    private Vector512<float> Strength(Vector512<float> x)
    {
        const float Scale = 6;
        Vector512<float> scaled = Vector512.MaxNative(Vector512<float>.Zero, x * Vector512.Create(Scale)), floor = Vector512.Floor(scaled), fraction = scaled - floor;
        Vector512<float> high = Vector512.GreaterThanOrEqual(scaled, Vector512.Create(Scale));
        floor = Vector512.ConditionalSelect(high, Vector512.Create(Scale - 1), floor);
        fraction = Vector512.ConditionalSelect(high, Vector512<float>.One, fraction);
        Vector512<int> index = Vector512.ConvertToInt32Native(floor);
        Vector512<float> table = Vector512.Create(Vector256.Create<float>(_strength), Vector256<float>.Zero);
        Vector512<float> low = Vector512.Shuffle(table, index), next = Vector512.Shuffle(table, index + Vector512<int>.One);
        return Vector512.MaxNative(Vector512.MinNative(Vector512.FusedMultiplyAdd(next - low, fraction, low), Vector512<float>.One), Vector512<float>.Zero);
    }
}
