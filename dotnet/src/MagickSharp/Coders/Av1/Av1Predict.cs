// Intra prediction of AV1, after dav1d's ipred_prepare_tmpl.c and ipred_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Intra predictors on 16-bit samples. The neighbours of a block lie in one array around <see cref="Corner"/>: the row
/// above to the right, the column left to the left, going down.
/// </summary>
internal static partial class Av1Predict
{
    internal const int Corner = 160, EdgeLength = 2 * Corner;

    private const int LeftDc = 14, TopDc = 15, MidDc = 16, Zone1 = 17, Zone2 = 18, Zone3 = 19;

    /// <summary>The place of a block: neighbours inside the tile, and the pixels up to the ends of tile and frame.</summary>
    internal struct Place
    {
        public bool HasLeft, HasTop, HasTopRight, HasBottomLeft;
        /// <summary>Pixels from the block's origin to the right and lower end of the tile.</summary>
        public int TileWidth, TileHeight;
        /// <summary>The same for the frame.</summary>
        public int FrameWidth, FrameHeight;
        public bool FilterEdges, Smooth;
        public int BitDepth;
    }

    private static ReadOnlySpan<byte> ModeAngles => [90, 180, 45, 135, 113, 157, 203, 67];

    /// <summary>Predicts a block of w x h at <paramref name="at"/>; <paramref name="angle"/> is in steps of three degrees.</summary>
    internal static void Predict(ushort[] plane, int at, int stride, int w, int h, int mode, int angle, in Place p, ushort[] edges,
        ushort[] scratch)
    {
        Span<ushort> e = edges.AsSpan(0, EdgeLength);
        Span<ushort> d = plane.AsSpan(at);
        switch (mode)
        {
            case PredictionMode.Dc:
                Dc(plane, at, stride, w, h, in p, e);
                return;
            case PredictionMode.Paeth:
                if (p is { HasLeft: true, HasTop: true })
                {
                    Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
                    Paeth(d, stride, e, w, h);
                }
                else if (p.HasTop) Vertical(plane, at, stride, w, h, in p, e);
                else if (p.HasLeft) Horizontal(d, stride, plane, at, w, h, in p, e);
                else Fill(d, stride, w, h, (ushort)(1 << (p.BitDepth - 1)));
                return;
            case PredictionMode.Smooth:
                Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
                Smooth(d, stride, e, w, h);
                return;
            case PredictionMode.SmoothV:
                Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
                SmoothVertical(d, stride, e, w, h);
                return;
            case PredictionMode.SmoothH:
                Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
                SmoothHorizontal(d, stride, e, w, h);
                return;
            case PredictionMode.Filter:
                Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
                FilterIntra(d, stride, e, w, h, angle, (1 << p.BitDepth) - 1);
                return;
        }
        int degrees = ModeAngles[mode - 1] + 3 * angle;
        if (degrees <= 90)
        {
            if (degrees == 90 || !p.HasTop) Vertical(plane, at, stride, w, h, in p, e);
            else
            {
                Gather(plane, at, stride, w, h, in p, e, false, true, false, true);
                FromTop(d, stride, e, w, h, degrees, in p, scratch);
            }
        }
        else if (degrees < 180)
        {
            Gather(plane, at, stride, w, h, in p, e, true, true, false, false);
            if (w + h >= 24 && p.FilterEdges)
                e[Corner] = (ushort)(((e[Corner - 1] + e[Corner + 1]) * 5 + e[Corner] * 6 + 8) >> 4);
            FromBoth(d, stride, e, w, h, degrees, in p, scratch);
        }
        else if (degrees > 180 && p.HasLeft)
        {
            Gather(plane, at, stride, w, h, in p, e, true, false, true, false);
            FromLeft(d, stride, e, w, h, degrees, in p, scratch);
        }
        else Horizontal(d, stride, plane, at, w, h, in p, e);
    }

    /// <summary>Collects the neighbours; what is outside the tile or not decoded yet is replaced as the standard says.</summary>
    private static void Gather(ushort[] plane, int at, int stride, int w, int h, in Place p, Span<ushort> e, bool left, bool top,
        bool below, bool beyond)
    {
        int mid = 1 << (p.BitDepth - 1);
        ushort corner = p.HasLeft ? plane[p.HasTop ? at - stride - 1 : at - 1] : p.HasTop ? plane[at - stride] : (ushort)mid;
        e[Corner] = corner;
        if (left)
        {
            Span<ushort> l = e.Slice(Corner - 2 * h, 2 * h);
            if (p.HasLeft)
            {
                int have = Math.Min(h, p.TileHeight), more = below && p.HasBottomLeft && p.TileHeight > h
                    ? Math.Min(h, p.TileHeight - h) : 0;
                if (more != 0) have = h + more;
                int from = at - 1, to = l.Length - 1;
                for (int i = 0; i < have; i++, from += stride) l[to--] = plane[from];
                int needed = below ? 2 * h : h;
                if (have < needed) l.Slice(2 * h - needed, needed - have).Fill(l[2 * h - have]);
            }
            else l.Fill(p.HasTop ? plane[at - stride] : (ushort)(mid + 1));
        }
        if (top)
        {
            Span<ushort> t = e.Slice(Corner + 1, 2 * w);
            if (p.HasTop)
            {
                int have = Math.Min(w, p.TileWidth), more = beyond && p.HasTopRight && p.TileWidth > w
                    ? Math.Min(w, p.TileWidth - w) : 0;
                if (more != 0) have = w + more;
                plane.AsSpan(at - stride, have).CopyTo(t);
                int needed = beyond ? 2 * w : w;
                if (have < needed) t[have..needed].Fill(t[have - 1]);
            }
            else t.Fill(p.HasLeft ? plane[at - 1] : (ushort)(mid - 1));
        }
    }

    internal static void Fill(Span<ushort> d, int stride, int w, int h, ushort v)
    {
        if (w == 4)
        {
            Vector64<ushort> x = Vector64.Create(v);
            for (int y = 0; y < h; y++) x.CopyTo(d.Slice(y * stride, 4));
        }
        else if (w == 8)
        {
            Vector128<ushort> x = Vector128.Create(v);
            for (int y = 0; y < h; y++) x.CopyTo(d.Slice(y * stride, 8));
        }
        else
        {
            Vector256<ushort> x = Vector256.Create(v);
            for (int y = 0; y < h; y++)
                for (Span<ushort> r = d.Slice(y * stride, w); r.Length >= 16; r = r[16..]) x.CopyTo(r);
        }
    }

    private static int Sum(ReadOnlySpan<ushort> s)
    {
        Vector256<uint> sum = default;
        for (; s.Length >= 16; s = s[16..])
        {
            (Vector256<uint> a, Vector256<uint> b) = Vector256.Widen(Vector256.Create<ushort>(s));
            sum += a + b;
        }
        int n = (int)Vector256.Sum(sum);
        foreach (ushort v in s) n += v;
        return n;
    }

    private static void Dc(ushort[] plane, int at, int stride, int w, int h, in Place p, Span<ushort> e)
        => Fill(plane.AsSpan(at), stride, w, h, (ushort)DcValue(plane, at, stride, w, h, in p, e));

    /// <summary>Mean of the neighbours inside the tile.</summary>
    internal static int DcValue(ushort[] plane, int at, int stride, int w, int h, in Place p, Span<ushort> e)
    {
        if (!p.HasLeft && !p.HasTop) return 1 << (p.BitDepth - 1);
        int n = 0, sum = 0;
        Gather(plane, at, stride, w, h, in p, e, p.HasLeft, p.HasTop, false, false);
        if (p.HasTop)
        {
            sum += Sum(e.Slice(Corner + 1, w));
            n += w;
        }
        if (p.HasLeft)
        {
            sum += Sum(e.Slice(Corner - h, h));
            n += h;
        }
        return (int)((uint)(sum + (n >> 1)) / (uint)n);
    }

    private static void Vertical(ushort[] plane, int at, int stride, int w, int h, in Place p, Span<ushort> e)
    {
        Gather(plane, at, stride, w, h, in p, e, false, true, false, false);
        Span<ushort> d = plane.AsSpan(at);
        ReadOnlySpan<ushort> top = e.Slice(Corner + 1, w);
        if (w == 4)
        {
            Vector64<ushort> v = Vector64.Create(top);
            for (int y = 0; y < h; y++) v.CopyTo(d.Slice(y * stride, 4));
        }
        else if (w == 8)
        {
            Vector128<ushort> v = Vector128.Create(top);
            for (int y = 0; y < h; y++) v.CopyTo(d.Slice(y * stride, 8));
        }
        else
            for (int y = 0; y < h; y++) top.CopyTo(d.Slice(y * stride, w));
    }

    private static void Horizontal(Span<ushort> d, int stride, ushort[] plane, int at, int w, int h, in Place p, Span<ushort> e)
    {
        Gather(plane, at, stride, w, h, in p, e, true, false, false, false);
        for (int y = 0; y < h; y++) Fill(d[(y * stride)..], stride, w, 1, e[Corner - 1 - y]);
    }

    private static void Paeth(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h)
    {
        ReadOnlySpan<ushort> top = e.Slice(Corner + 1, w);
        int corner = e[Corner];
        if (w == 4)
        {
            Vector128<short> t = Vector64.Create(top).ToVector128().AsInt16(), c = Vector128.Create((short)corner);
            for (int y = 0; y < h; y++)
                Row(t, Vector128.Create((short)e[Corner - 1 - y]), c).AsUInt16().GetLower().CopyTo(d.Slice(y * stride, 4));
        }
        else if (w == 8)
        {
            Vector128<short> t = Vector128.Create(top).AsInt16(), c = Vector128.Create((short)corner);
            for (int y = 0; y < h; y++)
                Row(t, Vector128.Create((short)e[Corner - 1 - y]), c).AsUInt16().CopyTo(d.Slice(y * stride, 8));
        }
        else
            for (int x = 0; x < w; x += 16)
            {
                Vector256<short> t = Vector256.Create(top[x..]).AsInt16(), c = Vector256.Create((short)corner);
                Vector256<short> dl = Vector256.Abs(t - c);
                for (int y = 0; y < h; y++)
                {
                    Vector256<short> l = Vector256.Create((short)e[Corner - 1 - y]);
                    Vector256<short> dt = Vector256.Abs(l - c), dc = Vector256.Abs(t + l - c - c);
                    Vector256<short> r = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(dt, dc), t, c);
                    r = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(dl, Vector256.Min(dt, dc)), l, r);
                    r.AsUInt16().CopyTo(d.Slice(y * stride + x, 16));
                }
            }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Row(Vector128<short> t, Vector128<short> l, Vector128<short> c)
        {
            Vector128<short> dl = Vector128.Abs(t - c), dt = Vector128.Abs(l - c), dc = Vector128.Abs(t + l - c - c);
            Vector128<short> r = Vector128.ConditionalSelect(Vector128.LessThanOrEqual(dt, dc), t, c);
            return Vector128.ConditionalSelect(Vector128.LessThanOrEqual(dl, Vector128.Min(dt, dc)), l, r);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load8(ReadOnlySpan<ushort> s) => Vector256.WidenLower(Vector128.Create<ushort>(s).ToVector256()).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load8(ReadOnlySpan<byte> s)
        => Vector256.Create(s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7]);

    /// <summary>Stores the first w of 8 values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<int> v, Span<ushort> d, int w)
    {
        Vector128<ushort> n = Vector128.Narrow(v.GetLower(), v.GetUpper()).AsUInt16();
        if (w >= 8) n.CopyTo(d);
        else n.GetLower().CopyTo(d);
    }

    private static void Smooth(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h)
    {
        ReadOnlySpan<byte> weightsX = Av1Tables.SmoothWeights.Slice(w, w), weightsY = Av1Tables.SmoothWeights.Slice(h, h);
        int right = e[Corner + w], bottom = e[Corner - h];
        ReadOnlySpan<ushort> top = e.Slice(Corner + 1, Math.Max(w, 8));
        Span<int> wx = stackalloc int[8];
        for (int x = 0; x < w; x += 8)
        {
            wx.Clear();
            for (int i = 0; i < Math.Min(w, 8); i++) wx[i] = weightsX[x + i];
            Vector256<int> vx = Vector256.Create<int>(wx), t = Load8(top[x..]) - Vector256.Create(bottom);
            for (int y = 0; y < h; y++)
            {
                Vector256<int> v = t * Vector256.Create((int)weightsY[y]) + vx * Vector256.Create(e[Corner - 1 - y] - right)
                    + Vector256.Create(256 * (bottom + right) + 256);
                Store(v >> 9, d[(y * stride + x)..], w);
            }
        }
    }

    private static void SmoothVertical(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h)
    {
        ReadOnlySpan<byte> weights = Av1Tables.SmoothWeights.Slice(h, h);
        int bottom = e[Corner - h];
        ReadOnlySpan<ushort> top = e.Slice(Corner + 1, Math.Max(w, 8));
        for (int x = 0; x < w; x += 8)
        {
            Vector256<int> t = Load8(top[x..]) - Vector256.Create(bottom);
            for (int y = 0; y < h; y++)
                Store((t * Vector256.Create((int)weights[y]) + Vector256.Create(256 * bottom + 128)) >> 8, d[(y * stride + x)..], w);
        }
    }

    private static void SmoothHorizontal(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h)
    {
        ReadOnlySpan<byte> weights = Av1Tables.SmoothWeights.Slice(w, w);
        int right = e[Corner + w];
        Span<int> wx = stackalloc int[8];
        for (int x = 0; x < w; x += 8)
        {
            wx.Clear();
            for (int i = 0; i < Math.Min(w, 8); i++) wx[i] = weights[x + i];
            Vector256<int> vx = Vector256.Create<int>(wx);
            for (int y = 0; y < h; y++)
                Store((vx * Vector256.Create(e[Corner - 1 - y] - right) + Vector256.Create(256 * right + 128)) >> 8,
                    d[(y * stride + x)..], w);
        }
    }

    private static readonly int[] s_filterTaps = BuildFilterTaps();

    /// <summary>[filter * 56 + tap * 8 + pixel].</summary>
    private static int[] BuildFilterTaps()
    {
        var t = new int[5 * 56];
        for (int f = 0; f < 5; f++)
            for (int i = 0; i < 56; i++) t[f * 56 + i] = Av1Tables.FilterIntraTaps[f * 64 + i];
        return t;
    }

    private static void FilterIntra(Span<ushort> d, int stride, Span<ushort> e, int w, int h, int filter, int max)
    {
        ReadOnlySpan<int> taps = s_filterTaps.AsSpan(filter * 56, 56);
        Vector256<int> t0 = Vector256.Create(taps), t1 = Vector256.Create(taps[8..]), t2 = Vector256.Create(taps[16..]),
            t3 = Vector256.Create(taps[24..]), t4 = Vector256.Create(taps[32..]), t5 = Vector256.Create(taps[40..]),
            t6 = Vector256.Create(taps[48..]);
        Vector256<int> round = Vector256.Create(8), top = Vector256.Create(max);
        Span<ushort> above = stackalloc ushort[33];
        e.Slice(Corner, w + 1).CopyTo(above);
        for (int y = 0; y < h; y += 2)
        {
            above[0] = e[Corner - y];
            int l0 = e[Corner - 1 - y], l1 = e[Corner - 2 - y];
            Span<ushort> r0 = d.Slice(y * stride, w), r1 = d.Slice((y + 1) * stride, w);
            for (int x = 0; x < w; x += 4)
            {
                ReadOnlySpan<ushort> a = above.Slice(x, 5);
                Vector256<int> v = t0 * Vector256.Create((int)(x == 0 ? above[0] : a[0])) + t1 * Vector256.Create((int)a[1])
                    + t2 * Vector256.Create((int)a[2]) + t3 * Vector256.Create((int)a[3]) + t4 * Vector256.Create((int)a[4])
                    + t5 * Vector256.Create(l0) + t6 * Vector256.Create(l1);
                v = Vector256.Min(Vector256.Max((v + round) >> 4, Vector256<int>.Zero), top);
                Vector128<ushort> n = Vector128.Narrow(v.GetLower(), v.GetUpper()).AsUInt16();
                n.GetLower().CopyTo(r0[x..]);
                n.GetUpper().CopyTo(r1[x..]);
                (l0, l1) = (r0[x + 3], r1[x + 3]);
            }
            r1.CopyTo(above[1..]);
        }
    }

    private static int FilterStrength(int size, int angle, bool smooth)
    {
        if (smooth)
            return size switch
            {
                <= 8 => angle >= 64 ? 2 : angle >= 40 ? 1 : 0,
                <= 16 => angle >= 48 ? 2 : angle >= 20 ? 1 : 0,
                <= 24 => angle >= 4 ? 3 : 0,
                _ => 3,
            };
        return size switch
        {
            <= 8 => angle >= 56 ? 1 : 0,
            <= 16 => angle >= 40 ? 1 : 0,
            <= 24 => angle >= 32 ? 3 : angle >= 16 ? 2 : angle >= 8 ? 1 : 0,
            <= 32 => angle >= 32 ? 3 : angle >= 4 ? 2 : 1,
            _ => 3,
        };
    }

    private static bool Upsample(int size, int angle, bool smooth) => angle < 40 && size <= (smooth ? 8 : 16);

    /// <summary>
    /// Smooths an edge: <paramref name="d"/>[i] for i in [0, n) from <paramref name="s"/>[base + i], whose index is limited to
    /// [from, to). Only i in [first, last) are filtered, the others copied.
    /// </summary>
    private static void FilterEdge(Span<ushort> d, int n, int first, int last, ReadOnlySpan<ushort> s, int start, int from, int to,
        int strength)
    {
        // Copy with the ends repeated, then a plain convolution.
        Span<ushort> x = stackalloc ushort[128 + 4 + 16];
        int low = Math.Max(from, -2), high = Math.Min(to, n + 2);
        s.Slice(start + low, high - low).CopyTo(x[(low + 2)..]);
        for (int i = -2; i < low; i++) x[i + 2] = s[start + from];
        x[(high + 2)..].Fill(s[start + to - 1]);
        (int outer, int inner, int middle) = strength switch { 1 => (0, 4, 8), 2 => (0, 5, 6), _ => (2, 4, 4) };
        x.Slice(2, n).CopyTo(d);
        first = Math.Max(first, 0);
        last = Math.Min(last, n);
        int k = first;
        Vector128<ushort> vo = Vector128.Create((ushort)outer), vi = Vector128.Create((ushort)inner), vm = Vector128.Create((ushort)middle);
        for (; k + 8 <= last; k += 8)
        {
            ReadOnlySpan<ushort> w = x.Slice(k, 12);
            Vector128<ushort> v = (Vector128.Create(w) + Vector128.Create(w[4..])) * vo
                + (Vector128.Create(w[1..]) + Vector128.Create(w[3..])) * vi + Vector128.Create(w[2..]) * vm + Vector128.Create((ushort)8);
            (v >>> 4).CopyTo(d[k..]);
        }
        for (; k < last; k++)
            d[k] = (ushort)(((x[k] + x[k + 4]) * outer + (x[k + 1] + x[k + 3]) * inner + x[k + 2] * middle + 8) >> 4);
    }

    /// <summary>Doubles the resolution of an edge: 2 n - 1 values.</summary>
    private static void UpsampleEdge(Span<ushort> d, int n, ReadOnlySpan<ushort> s, int start, int from, int to, int max)
    {
        for (int i = 0; i < n; i++)
        {
            int b = s[start + Math.Clamp(i, from, to - 1)];
            d[2 * i] = (ushort)b;
            if (i == n - 1) break;
            int a = s[start + Math.Clamp(i - 1, from, to - 1)], c = s[start + Math.Clamp(i + 1, from, to - 1)],
                e = s[start + Math.Clamp(i + 2, from, to - 1)];
            d[2 * i + 1] = (ushort)Math.Clamp((9 * (b + c) - a - e + 8) >> 4, 0, max);
        }
    }

    /// <summary>Angles below 90 degrees: from the row above.</summary>
    private static void FromTop(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h, int angle, in Place p, Span<ushort> scratch)
    {
        int dx = Av1Tables.DirectionalDerivative[angle >> 1], n = w + h, max = (1 << p.BitDepth) - 1;
        Span<ushort> top = scratch[..(256 + 64)];
        int end;
        bool twice = p.FilterEdges && Upsample(n, 90 - angle, p.Smooth);
        if (twice)
        {
            UpsampleEdge(top, n, e, Corner + 1, -1, w + Math.Min(w, h), max);
            end = 2 * n - 2;
            dx <<= 1;
        }
        else
        {
            int strength = p.FilterEdges ? FilterStrength(n, 90 - angle, p.Smooth) : 0;
            if (strength != 0)
            {
                FilterEdge(top, n, 0, n, e, Corner + 1, -1, w + Math.Min(w, h), strength);
                end = n - 1;
            }
            else
            {
                end = w + Math.Min(w, h) - 1;
                e.Slice(Corner + 1, end + 1).CopyTo(top);
            }
        }
        top.Slice(end + 1, 80).Fill(top[end]);
        Project(d, stride, top, end, dx, twice, w, h, p.BitDepth);
    }

    /// <summary>Angles above 180 degrees: the same with the column left, turned.</summary>
    private static void FromLeft(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h, int angle, in Place p, Span<ushort> scratch)
    {
        int dy = Av1Tables.DirectionalDerivative[(270 - angle) >> 1], n = w + h, max = (1 << p.BitDepth) - 1;
        Span<ushort> left = scratch[..(256 + 64)], reversed = scratch.Slice(320, 160), turned = scratch[512..];
        for (int i = 0; i <= n; i++) reversed[i] = e[Corner - i];
        int end;
        bool twice = p.FilterEdges && Upsample(n, angle - 180, p.Smooth);
        if (twice)
        {
            UpsampleEdge(left, n, reversed, 1, -1, h + Math.Min(w, h), max);
            end = 2 * n - 2;
            dy <<= 1;
        }
        else
        {
            int strength = p.FilterEdges ? FilterStrength(n, angle - 180, p.Smooth) : 0;
            if (strength != 0)
            {
                FilterEdge(left, n, 0, n, reversed, 1, -1, h + Math.Min(w, h), strength);
                end = n - 1;
            }
            else
            {
                end = h + Math.Min(w, h) - 1;
                reversed.Slice(1, end + 1).CopyTo(left);
            }
        }
        left.Slice(end + 1, 80).Fill(left[end]);
        Project(turned, h, left, end, dy, twice, h, w, p.BitDepth);
        Transpose(turned, h, d, stride, w, h);
    }

    /// <summary>Rows of a block as shifted, interpolated copies of one line. The line continues past its end.</summary>
    private static void Project(Span<ushort> d, int stride, ReadOnlySpan<ushort> line, int end, int step, bool twice, int w, int h, int depth)
    {
        Span<ushort> even = stackalloc ushort[48], odd = stackalloc ushort[48];
        if (twice)
        {
            // Every other value of the line: keep them apart, a row then needs neighbours again.
            for (int i = 0; i < 48; i++) (even[i], odd[i]) = (line[2 * i], line[2 * i + 1]);
        }
        for (int y = 0, x = step; y < h; y++, x += step)
        {
            int at = x >> 6, fraction = x & 0x3E;
            Span<ushort> row = d.Slice(y * stride, w);
            if (at >= end)
            {
                Fill(d[(y * stride)..], stride, w, h - y, line[end]);
                return;
            }
            if (!twice) Blend(row, line[at..], line[(at + 1)..], fraction, depth);
            else if ((at & 1) == 0) Blend(row, even[(at >> 1)..], odd[(at >> 1)..], fraction, depth);
            else Blend(row, odd[(at >> 1)..], even[((at >> 1) + 1)..], fraction, depth);
        }
    }

    /// <summary>(a (64 - f) + b f + 32) / 64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Blend(Span<ushort> d, ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, int f, int depth)
    {
        if (depth > 10)
        {
            for (int i = 0; i < d.Length; i++) d[i] = (ushort)((a[i] * (64 - f) + b[i] * f + 32) >> 6);
            return;
        }
        // 1023 * 64 + 32 just fits.
        if (d.Length == 4)
        {
            Vector128<ushort> v = Vector64.Create(a).ToVector128() * (ushort)(64 - f) + Vector64.Create(b).ToVector128() * (ushort)f
                + Vector128.Create((ushort)32);
            (v >>> 6).GetLower().CopyTo(d);
            return;
        }
        if (d.Length == 8)
        {
            Vector128<ushort> v = Vector128.Create(a) * Vector128.Create((ushort)(64 - f)) + Vector128.Create(b) * Vector128.Create((ushort)f)
                + Vector128.Create((ushort)32);
            (v >>> 6).CopyTo(d);
            return;
        }
        Vector256<ushort> fa = Vector256.Create((ushort)(64 - f)), fb = Vector256.Create((ushort)f), round = Vector256.Create((ushort)32);
        for (; d.Length >= 16; d = d[16..], a = a[16..], b = b[16..])
            ((Vector256.Create(a) * fa + Vector256.Create(b) * fb + round) >>> 6).CopyTo(d);
    }

    /// <summary>Angles between: from both edges.</summary>
    private static void FromBoth(Span<ushort> d, int stride, ReadOnlySpan<ushort> e, int w, int h, int angle, in Place p, Span<ushort> scratch)
    {
        int dy = Av1Tables.DirectionalDerivative[(angle - 90) >> 1], dx = Av1Tables.DirectionalDerivative[(180 - angle) >> 1];
        int n = w + h, max = (1 << p.BitDepth) - 1;
        bool twiceLeft = p.FilterEdges && Upsample(n, 180 - angle, p.Smooth), twiceTop = p.FilterEdges && Upsample(n, angle - 90, p.Smooth);
        // Both lines start with the corner at index 16.
        const int Zero = 16;
        Span<ushort> top = scratch[..160], left = scratch.Slice(160, 160), reversed = scratch.Slice(320, 160), turned = scratch[512..];
        for (int i = 0; i <= h; i++) reversed[i] = e[Corner - i];
        if (twiceTop)
        {
            UpsampleEdge(top[Zero..], w + 1, e, Corner, 0, w + 1, max);
            dx <<= 1;
        }
        else
        {
            int strength = p.FilterEdges ? FilterStrength(n, angle - 90, p.Smooth) : 0;
            if (strength != 0) FilterEdge(top[(Zero + 1)..], w, 0, p.FrameWidth, e, Corner + 1, -1, w, strength);
            else e.Slice(Corner + 1, w).CopyTo(top[(Zero + 1)..]);
        }
        if (twiceLeft)
        {
            UpsampleEdge(left[Zero..], h + 1, reversed, 0, 0, h + 1, max);
            dy <<= 1;
        }
        else
        {
            int strength = p.FilterEdges ? FilterStrength(n, 180 - angle, p.Smooth) : 0;
            if (strength != 0) FilterEdge(left[(Zero + 1)..], h, 0, p.FrameHeight, reversed, 1, -1, h, strength);
            else reversed.Slice(1, h).CopyTo(left[(Zero + 1)..]);
        }
        top[Zero] = left[Zero] = e[Corner];

        int stepX = twiceTop ? 2 : 1, stepY = twiceLeft ? 2 : 1;
        // Columns that need the left edge: turned, each is a line again.
        int columns = Math.Min(w, (h * dx + 63 >> 6) / stepX + 1);
        for (int x = 0; x < columns; x++)
        {
            int start = (stepY << 6) - dy * (x + 1), first = 0;
            // Rows whose position along the left edge would be before the corner take the top edge anyway.
            int at = start >> 6, fraction = start & 0x3E;
            if (at < 0) first = (-at + stepY - 1) / stepY;
            if (first >= h) continue;
            Span<ushort> t = turned.Slice(x * 64, h);
            for (int y = first, b = Zero + at + first * stepY; y < h; y++, b += stepY)
                t[y] = (ushort)((left[b] * (64 - fraction) + left[b + 1] * fraction + 32) >> 6);
        }
        for (int y = 0, position = (stepX << 6) - dx; y < h; y++, position -= dx)
        {
            int at = position >> 6, fraction = position & 0x3E;
            int first = at >= 0 ? 0 : Math.Min(w, (-at + stepX - 1) / stepX);
            Span<ushort> row = d.Slice(y * stride, w);
            for (int x = 0; x < first; x++) row[x] = turned[x * 64 + y];
            for (int x = first, b = Zero + at + first * stepX; x < w; x++, b += stepX)
                row[x] = (ushort)((top[b] * (64 - fraction) + top[b + 1] * fraction + 32) >> 6);
        }
    }

    /// <summary>Turns a block of h columns and w rows into one of w columns and h rows.</summary>
    internal static void Transpose(ReadOnlySpan<ushort> s, int sourceStride, Span<ushort> d, int stride, int w, int h)
    {
        if (w >= 8 && h >= 8)
        {
            for (int x = 0; x < w; x += 8)
                for (int y = 0; y < h; y += 8)
                    Transpose8(s[(x * sourceStride + y)..], sourceStride, d[(y * stride + x)..], stride);
            return;
        }
        for (int x = 0; x < w; x += 4)
            for (int y = 0; y < h; y += 4)
            {
                ReadOnlySpan<ushort> a = s[(x * sourceStride + y)..];
                Vector128<ushort> r0 = Vector128.Create(Vector64.Create(a), Vector64.Create(a[sourceStride..]));
                Vector128<ushort> r1 = Vector128.Create(Vector64.Create(a[(2 * sourceStride)..]), Vector64.Create(a[(3 * sourceStride)..]));
                // 0 1 2 3 | 4 5 6 7 and 8 ... : pick columns.
                Vector128<ushort> i0 = Vector128.Shuffle(r0, Vector128.Create((ushort)0, 4, 1, 5, 2, 6, 3, 7));
                Vector128<ushort> i1 = Vector128.Shuffle(r1, Vector128.Create((ushort)0, 4, 1, 5, 2, 6, 3, 7));
                Vector128<ushort> lo = Vector128.Create(i0.AsUInt32()[0], i1.AsUInt32()[0], i0.AsUInt32()[1], i1.AsUInt32()[1]).AsUInt16();
                Vector128<ushort> hi = Vector128.Create(i0.AsUInt32()[2], i1.AsUInt32()[2], i0.AsUInt32()[3], i1.AsUInt32()[3]).AsUInt16();
                Span<ushort> o = d[(y * stride + x)..];
                lo.GetLower().CopyTo(o);
                lo.GetUpper().CopyTo(o[stride..]);
                hi.GetLower().CopyTo(o[(2 * stride)..]);
                hi.GetUpper().CopyTo(o[(3 * stride)..]);
            }
    }

    private static void Transpose8(ReadOnlySpan<ushort> s, int ss, Span<ushort> d, int ds)
    {
        Vector128<short> a = L(s, 0), b = L(s, ss), c = L(s, 2 * ss), e = L(s, 3 * ss), f = L(s, 4 * ss), g = L(s, 5 * ss),
            h = L(s, 6 * ss), i = L(s, 7 * ss);
        (a, b, c, e, f, g, h, i) = Av1Vectors.Transpose(a, b, c, e, f, g, h, i);
        S(a, d, 0);
        S(b, d, ds);
        S(c, d, 2 * ds);
        S(e, d, 3 * ds);
        S(f, d, 4 * ds);
        S(g, d, 5 * ds);
        S(h, d, 6 * ds);
        S(i, d, 7 * ds);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> L(ReadOnlySpan<ushort> s, int at) => Vector128.Create(s.Slice(at, 8)).AsInt16();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void S(Vector128<short> v, Span<ushort> d, int at) => v.AsUInt16().CopyTo(d.Slice(at, 8));
    }

    /// <summary>
    /// The luma block at chroma resolution, times 8 and without its mean, for the prediction of chroma. Only
    /// <paramref name="visibleW"/> x <paramref name="visibleH"/> are decoded, the rest repeats their edge.
    /// </summary>
    internal static void LumaForChroma(Span<short> ac, ReadOnlySpan<ushort> luma, int stride, int w, int h, int visibleW, int visibleH,
        int sx, int sy)
    {
        for (int y = 0; y < visibleH; y++)
        {
            ReadOnlySpan<ushort> a = luma.Slice((y << sy) * stride, visibleW << sx);
            Span<short> r = ac.Slice(y * w, w);
            if (sx == 0)
                for (int x = 0; x < visibleW; x += 4) (Vector64.Create(a[x..]).ToVector128() << 3).AsInt16().GetLower().CopyTo(r[x..]);
            else
            {
                Vector128<ushort> ones = Vector128.Create((ushort)1);
                ReadOnlySpan<ushort> b = sy == 0 ? a : luma.Slice(((y << 1) + 1) * stride, visibleW << 1);
                for (int x = 0; x < visibleW; x += 4)
                {
                    Vector128<ushort> v = Vector128.Create(a[(2 * x)..]) + Vector128.Create(b[(2 * x)..]);
                    // Pairs: 12 bits twice stay below 32768.
                    Vector128<uint> s = (v.AsUInt32() & Vector128.Create(0xFFFFu)) + (v.AsUInt32() >>> 16);
                    (Vector128.Narrow(s, s) << 1).AsInt16().GetLower().CopyTo(r[x..]);
                }
            }
            if (visibleW < w) r[visibleW..].Fill(r[visibleW - 1]);
        }
        for (int y = visibleH; y < h; y++) ac.Slice((visibleH - 1) * w, w).CopyTo(ac[(y * w)..]);
        ac = ac[..(w * h)];
        int sum = ac.Length >> 1;
        Vector256<int> total = default;
        for (ReadOnlySpan<short> r = ac; r.Length >= 16; r = r[16..])
        {
            (Vector256<int> l, Vector256<int> u) = Vector256.Widen(Vector256.Create(r));
            total += l + u;
        }
        sum = (sum + Vector256.Sum(total)) / ac.Length;
        Vector256<short> mean = Vector256.Create((short)sum);
        for (Span<short> r = ac; r.Length >= 16; r = r[16..]) (Vector256.Create<short>(r) - mean).CopyTo(r);
    }

    /// <summary>Chroma as its mean plus the scaled luma variation.</summary>
    internal static void ChromaFromLuma(Span<ushort> d, int stride, ReadOnlySpan<short> ac, int w, int h, int dc, int alpha, int max)
    {
        Vector128<short> vdc = Vector128.Create((short)dc), top = Vector128.Create((short)max);
        Vector128<short> scale = Vector128.Create((short)(Math.Abs(alpha) << 9)), sign = Vector128.Create((short)(alpha >> 31));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x += 8)
            {
                Vector128<short> v = w == 4 ? Vector64.Create(ac.Slice(y * 4, 4)).ToVector128() : Vector128.Create(ac.Slice(y * w + x, 8));
                Vector128<short> s = v >> 15, m = (v ^ s) - s;
                m = Ssse3.IsSupported ? Ssse3.MultiplyHighRoundScale(m, scale) : Scale(m, scale);
                s ^= sign;
                v = Vector128.Min(Vector128.Max(vdc + ((m ^ s) - s), Vector128<short>.Zero), top);
                if (w == 4) v.AsUInt16().GetLower().CopyTo(d[(y * stride)..]);
                else v.AsUInt16().CopyTo(d[(y * stride + x)..]);
            }

        static Vector128<short> Scale(Vector128<short> a, Vector128<short> b)
        {
            (Vector128<int> al, Vector128<int> ah) = Vector128.Widen(a);
            (Vector128<int> bl, Vector128<int> bh) = Vector128.Widen(b);
            Vector128<int> round = Vector128.Create(1 << 14);
            return Vector128.Narrow((al * bl + round) >> 15, (ah * bh + round) >> 15);
        }
    }
}
