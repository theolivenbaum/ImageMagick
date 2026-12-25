using System.Numerics;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Palettes for blocks with few colours: finds the colours of one plane or of both chroma planes together, assigns the
/// pixels, and knows what the result costs. Holds working memory: one per thread.
/// </summary>
internal sealed class Av1Palette
{
    internal const int Most = 8;
    private const int MostDistinct = 64;

    private readonly ushort[] _u = new ushort[MostDistinct], _v = new ushort[MostDistinct];
    private readonly int[] _count = new int[MostDistinct];
    private readonly byte[] _assigned = new byte[MostDistinct], _pixels = new byte[64 * 64];
    private readonly int[] _sums = new int[Most * 3];
    private int _distinct;

    /// <summary>First the colours of the first plane, from index 8 those of the second.</summary>
    internal readonly ushort[] Colors = new ushort[2 * Most];
    /// <summary>Colour of each pixel, without gaps.</summary>
    internal readonly byte[] Map = new byte[64 * 64];
    /// <summary>All pixels have exactly the colour assigned to them.</summary>
    internal bool Exact;

    /// <summary>Colours in the block, or 0 if there are too many for a palette. The second plane is optional.</summary>
    internal int Count(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, int stride, int w, int h, int limit = MostDistinct)
    {
        int n = 0, last = 0;
        bool two = !b.IsEmpty;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> ra = a.Slice(y * stride, w), rb = two ? b.Slice(y * stride, w) : ra;
            for (int x = 0; x < w; x++)
            {
                ushort p = ra[x], q = two ? rb[x] : (ushort)0;
                if (n == 0 || _u[last] != p || _v[last] != q)
                {
                    for (last = 0; last < n; last++)
                        if (_u[last] == p && _v[last] == q) break;
                    if (last == n)
                    {
                        if (n == limit) return 0;
                        (_u[n], _v[n], _count[n]) = (p, q, 0);
                        n++;
                    }
                }
                _count[last]++;
                _pixels[y * w + x] = (byte)last;
            }
        }
        return _distinct = n;
    }

    /// <summary>Groups the counted colours into at most <paramref name="size"/>; returns how many there are.</summary>
    internal int Cluster(int size, int pixels)
    {
        int n = _distinct;
        Span<int> cu = stackalloc int[Most], cv = stackalloc int[Most];
        Exact = size >= n;
        if (Exact)
        {
            size = n;
            for (int i = 0; i < n; i++) (cu[i], cv[i], _assigned[i]) = (_u[i], _v[i], (byte)i);
        }
        else
        {
            // Starts from the most frequent colours, each far from those taken before.
            long mostWeight = -1;
            for (int k = 0; k < size; k++)
            {
                int best = 0;
                mostWeight = -1;
                for (int i = 0; i < n; i++)
                {
                    long near = long.MaxValue;
                    for (int j = 0; j < k; j++) near = Math.Min(near, Distance(i, cu[j], cv[j]));
                    long weight = k == 0 ? _count[i] : near * _count[i];
                    if (weight > mostWeight) (mostWeight, best) = (weight, i);
                }
                (cu[k], cv[k]) = (_u[best], _v[best]);
            }
            for (int round = 0; round < 6; round++)
            {
                bool changed = round == 0;
                _sums.AsSpan().Clear();
                for (int i = 0; i < n; i++)
                {
                    int best = 0;
                    long near = long.MaxValue;
                    for (int j = 0; j < size; j++)
                    {
                        long d = Distance(i, cu[j], cv[j]);
                        if (d < near) (near, best) = (d, j);
                    }
                    changed |= _assigned[i] != best;
                    _assigned[i] = (byte)best;
                    _sums[best * 3] += _count[i];
                    _sums[best * 3 + 1] += _count[i] * _u[i];
                    _sums[best * 3 + 2] += _count[i] * _v[i];
                }
                if (!changed) break;
                for (int j = 0; j < size; j++)
                    if (_sums[j * 3] is var c and not 0) (cu[j], cv[j]) = ((_sums[j * 3 + 1] + c / 2) / c, (_sums[j * 3 + 2] + c / 2) / c);
            }
        }

        // In ascending order, equal and unused ones left out.
        Span<byte> number = stackalloc byte[Most];
        Span<int> used = stackalloc int[Most];
        used.Clear();
        for (int i = 0; i < n; i++) used[_assigned[i]] = 1;
        int found = 0;
        while (true)
        {
            int next = -1;
            for (int j = 0; j < size; j++)
                if (used[j] == 1 && (next < 0 || cu[j] < cu[next] || (cu[j] == cu[next] && cv[j] < cv[next]))) next = j;
            if (next < 0) break;
            used[next] = 2;
            if (found == 0 || Colors[found - 1] != cu[next] || Colors[Most + found - 1] != cv[next])
                (Colors[found], Colors[Most + found]) = ((ushort)cu[next], (ushort)cv[next]);
            else found--;
            number[next] = (byte)found++;
        }
        Span<byte> to = stackalloc byte[MostDistinct];
        for (int i = 0; i < n; i++) to[i] = number[_assigned[i]];
        ReadOnlySpan<byte> from = _pixels.AsSpan(0, pixels);
        Span<byte> map = Map.AsSpan(0, pixels);
        for (int i = 0; i < map.Length && i < from.Length; i++) map[i] = to[from[i]];
        return found;
    }

    private long Distance(int i, int u, int v)
    {
        long a = _u[i] - u, b = _v[i] - v;
        return a * a + b * b;
    }

    /// <summary>Writes the colours of the pixels.</summary>
    internal static void Paint(ReadOnlySpan<ushort> colors, ReadOnlySpan<byte> map, int mapStride, Span<ushort> d, int stride, int w, int h)
    {
        colors = colors[..Most];
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> m = map.Slice(y * mapStride, w);
            Span<ushort> row = d.Slice(y * stride, w);
            for (int x = 0; x < row.Length && x < m.Length; x++) row[x] = colors[m[x] & 7];
        }
    }

    /// <summary>Place of a pixel's colour in the order of likelihood that its neighbours suggest, and the context.</summary>
    internal static int Rank(ReadOnlySpan<byte> map, int w, int x, int y, out int context)
    {
        int at = y * w + x, v = map[at];
        if (x == 0 || y == 0)
        {
            context = 0;
            int near = map[x == 0 ? at - w : at - 1];
            return v == near ? 0 : v < near ? v + 1 : v;
        }
        int l = map[at - 1], t = map[at - w], tl = map[at - w - 1], a, b, c = -1;
        if (t == l)
        {
            a = t;
            b = tl == t ? -1 : tl;
            context = b < 0 ? 4 : 3;
        }
        else if (t == tl || l == tl)
        {
            context = 2;
            a = tl;
            b = t == tl ? l : t;
        }
        else
        {
            context = 1;
            a = Math.Min(t, l);
            b = Math.Max(t, l);
            c = tl;
        }
        if (v == a) return 0;
        if (v == b) return 1;
        if (v == c) return 2;
        return v + (a > v ? 1 : 0) + (b > v ? 1 : 0) + (c > v ? 1 : 0);
    }

    /// <summary>Cost of <see cref="Map"/>.</summary>
    internal int MapCost(int plane, int size, int w, int h, ReadOnlySpan<ushort> costs)
    {
        ReadOnlySpan<ushort> table = costs.Slice(Av1Cdf.ColorMap + (plane * 7 + size - 2) * 40, 40);
        ReadOnlySpan<byte> map = Map.AsSpan(0, w * h);
        int cost = (BitOperations.Log2((uint)size) + 1) * Av1Costs.Bit;
        for (int y = 0; y < h; y++)
            for (int x = y == 0 ? 1 : 0; x < w; x++)
            {
                int rank = Rank(map, w, x, y, out int context);
                cost += table[context * 8 + rank];
            }
        return cost;
    }

    /// <summary>Colours of the blocks above and left, sorted; returns their number.</summary>
    internal static int Cache(Av1SyntaxContext above, Av1SyntaxContext left, int x, int ly, int plane, Span<ushort> cache)
    {
        int nl = plane == 0 ? left.Palette[ly] : left.PaletteUv[ly], na = (ly & 15) == 0 ? 0 : plane == 0 ? above.Palette[x] : above.PaletteUv[x];
        ReadOnlySpan<ushort> l = left.Colors.AsSpan(ly * 24 + plane * 8, nl), a = above.Colors.AsSpan(x * 24 + plane * 8, na);
        int cached = 0, il = 0, ia = 0;
        while (il < nl || ia < na)
        {
            ushort v;
            if (ia == na || (il < nl && l[il] < a[ia])) v = l[il++];
            else
            {
                v = a[ia++];
                if (il < nl && l[il] == v) il++;
            }
            if (cached == 0 || cache[cached - 1] != v) cache[cached++] = v;
        }
        return cached;
    }

    /// <summary>Cost of the number of colours and the colours, the one of deltas estimated.</summary>
    internal static int ColorCost(ReadOnlySpan<ushort> colors, int size, int plane, int kind, ReadOnlySpan<ushort> cache, int depth, ReadOnlySpan<ushort> costs)
    {
        int fresh = 0, first = 0;
        for (int i = 0; i < size; i++)
        {
            if (cache.Contains(colors[i])) continue;
            if (fresh++ == 0) first = colors[i];
        }
        int bits = cache.Length + (fresh > 0 ? depth : 0);
        if (fresh > 1) bits += 2 + (fresh - 1) * Math.Max(depth - 3, BitOperations.Log2((uint)(colors[size - 1] - first + 1)));
        if (plane != 0) bits += 1 + size * depth;
        return costs[Av1Cdf.PaletteSize + (plane * 7 + kind) * 8 + size - 2] + bits * Av1Costs.Bit;
    }

    /// <summary>Writes the number of colours and the colours of luma or both chroma planes.</summary>
    internal static void WriteColors(Av1SymbolWriter w, ReadOnlySpan<int> colors, int size, int plane, int kind, ReadOnlySpan<ushort> cache, int depth)
    {
        w.Symbol8(Av1Cdf.PaletteSize + (plane * 7 + kind) * 8, 6, size - 2);
        // Each cached colour serves once: chroma may have the same U in two entries.
        Span<int> fresh = stackalloc int[Most];
        int n = 0, taken = 0, at = 0;
        Span<bool> reuse = stackalloc bool[16];
        reuse.Clear();
        for (int i = 0; i < size; i++)
        {
            while (at < cache.Length && cache[at] < colors[i]) at++;
            if (at < cache.Length && cache[at] == colors[i]) reuse[at++] = true;
            else fresh[n++] = colors[i];
        }
        for (int i = 0; i < cache.Length && taken < size; i++)
        {
            w.Bit(reuse[i] ? 1 : 0);
            if (reuse[i]) taken++;
        }
        if (n > 0)
        {
            int step = plane == 0 ? 1 : 0, max = (1 << depth) - 1;
            w.Literal(fresh[0], depth);
            if (n > 1)
            {
                int widest = 0;
                for (int i = 1; i < n; i++) widest = Math.Max(widest, fresh[i] - fresh[i - 1] - step);
                int least = depth - 3, length = Math.Max(least, widest == 0 ? 0 : BitOperations.Log2((uint)widest) + 1);
                w.Literal(length - least, 2);
                for (int i = 1; i < n; i++)
                {
                    w.Literal(fresh[i] - fresh[i - 1] - step, length);
                    if (fresh[i] + step >= max) break;
                    length = Math.Min(length, 1 + BitOperations.Log2((uint)(max - fresh[i] - step)));
                }
            }
        }
        if (plane == 0) return;
        w.Bit(0);
        for (int i = 0; i < size; i++) w.Literal(colors[Most + i], depth);
    }

    internal static void WriteMap(Av1SymbolWriter s, ReadOnlySpan<byte> map, int size, int plane, int w, int h)
    {
        // A number below the size, the lower ones a bit shorter.
        int bits = BitOperations.Log2((uint)size) + 1, few = (1 << bits) - size;
        if (map[0] < few) s.Literal(map[0], bits - 1);
        else s.Literal(map[0] + few, bits);
        int cdf = Av1Cdf.ColorMap + (plane * 7 + size - 2) * 40;
        for (int i = 1; i < w + h - 1; i++)
            for (int x = Math.Min(i, w - 1), last = Math.Max(0, i - h + 1); x >= last; x--)
            {
                int rank = Rank(map, w, x, i - x, out int context);
                s.Symbol8(cdf + context * 8, size - 1, rank);
            }
    }

    /// <summary>Whether a picture looks like a graphic, by the share of blocks with few colours: the test of libaom.</summary>
    internal static bool IsGraphic(Av1Picture p)
    {
        long few = 0;
        Span<ushort> seen = stackalloc ushort[4];
        for (int y = 0; y + 16 <= p.Height; y += 16)
            for (int x = 0; x + 16 <= p.Width; x += 16)
            {
                int n = 0;
                for (int i = 0; i < 16 && n <= 4; i++)
                {
                    ReadOnlySpan<ushort> row = p.Row(0, y + i).Slice(x, 16);
                    foreach (ushort v in row)
                    {
                        if (seen[..n].Contains(v)) continue;
                        if (n == 4)
                        {
                            n = 5;
                            break;
                        }
                        seen[n++] = v;
                    }
                }
                if (n is > 1 and <= 4) few++;
            }
        return few * 2560 > (long)p.Width * p.Height;
    }
}
