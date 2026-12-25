using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Chooses and writes sample adaptive offsets. The choice is made on samples before the deblocking filter, because those
/// after it depend on the next CTUs; so it is not quite the best one.
/// </summary>
internal static class SaoCoder
{
    private const int Size = EncoderPicture.CtbSize;

    /// <summary>Per category: how many samples, and the sum of source minus coded. Bands 0 to 31, then 4 classes of 4.</summary>
    [InlineArray(48)]
    private struct Statistics { private (int Count, int Sum) _first; }

    public static void Decide(EncoderPicture p, ushort[][] source, int column, int row, float lambda, float lambdaC)
    {
        int address = row * p.WidthInCtbs + column;
        Statistics luma = default, cb = default, cr = default;
        Collect(p, source[0], 0, column, row, ref luma);
        if (p.Components > 1)
        {
            Collect(p, source[1], 1, column, row, ref cb);
            Collect(p, source[2], 2, column, row, ref cr);
        }

        SaoParameters own = default;
        float best = Choose(luma, default, false, p.Depth, lambda, ref own[0], ref own[0]);
        if (p.Components > 1) best += Choose(cb, cr, true, p.Depth, lambdaC, ref own[1], ref own[2]) * (lambda / lambdaC);
        best += lambda * ((column > 0 ? 1 : 0) + (row > 0 ? 1 : 0)) * 0.5f;
        SaoParameters chosen = own;
        for (int i = 0; i < 2; i++)
        {
            if (i == 0 ? column == 0 : row == 0) continue;
            SaoParameters other = p.SaoOf[address - (i == 0 ? 1 : p.WidthInCtbs)];
            float cost = Gain(luma, other[0]);
            if (p.Components > 1) cost += (Gain(cb, other[1]) + Gain(cr, other[2])) * (lambda / lambdaC);
            cost += lambda * 0.5f;
            if (cost < best) (best, chosen) = (cost, other);
        }
        p.SaoOf[address] = chosen;
    }

    private static void Collect(EncoderPicture p, ushort[] source, int c, int column, int row, ref Statistics statistics)
    {
        int shiftX = c == 0 ? 0 : p.ShiftX, shiftY = c == 0 ? 0 : p.ShiftY, stride = p.Stride(c), bandShift = p.Depth - 5;
        int x0 = column * Size >> shiftX, y0 = row * Size >> shiftY;
        int width = Math.Min(Size >> shiftX, (p.Width >> shiftX) - x0), height = Math.Min(Size >> shiftY, (p.Height >> shiftY) - y0);
        ReadOnlySpan<ushort> plane = p.Plane(c);
        Span<(int Count, int Sum)> s = statistics;
        Span<(int Count, int Sum)> edges = stackalloc (int, int)[4 * 5];
        edges.Clear();
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<ushort> coded = plane.Slice((y0 + y) * stride + x0, width), from = source.AsSpan(y * Size, width);
            for (int x = 0; x < coded.Length; x++)
            {
                ref (int Count, int Sum) band = ref s[coded[x] >> bandShift & 31];
                band.Count++;
                band.Sum += from[x] - coded[x];
            }
            // Neighbours are only known for sure inside the block.
            if (y == 0 || y == height - 1) continue;
            ReadOnlySpan<ushort> above = plane.Slice((y0 + y - 1) * stride + x0, width), below = plane.Slice((y0 + y + 1) * stride + x0, width);
            for (int x = 1; x < coded.Length - 1; x++)
            {
                int v = coded[x], d = from[x] - v;
                Add(edges, 0, v, coded[x - 1], coded[x + 1], d);
                Add(edges, 5, v, above[x], below[x], d);
                Add(edges, 10, v, above[x - 1], below[x + 1], d);
                Add(edges, 15, v, above[x + 1], below[x - 1], d);
            }
        }
        for (int k = 0; k < 4; k++)
            (s[32 + 4 * k], s[33 + 4 * k], s[34 + 4 * k], s[35 + 4 * k]) = (edges[5 * k], edges[5 * k + 1], edges[5 * k + 3], edges[5 * k + 4]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sign(int v) => v >> 31 | (int)((uint)-v >> 31);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<(int Count, int Sum)> edges, int at, int v, int a, int b, int d)
    {
        ref (int Count, int Sum) e = ref edges[at + 2 + Sign(v - a) + Sign(v - b)];
        e.Count++;
        e.Sum += d;
    }

    /// <summary>The offset for one category within its limits, and what it changes in squared error and bits.</summary>
    private static (int, float) Offset((int Count, int Sum) s, int low, int high, float lambda, bool signed)
    {
        if (s.Count == 0) return (0, lambda);
        int offset = Math.Clamp((int)MathF.Round((float)s.Sum / s.Count), low, high), best = 0;
        float bestCost = lambda;
        for (; offset != 0; offset -= Math.Sign(offset))
        {
            float cost = (float)s.Count * offset * offset - 2f * offset * s.Sum + lambda * (Math.Abs(offset) + 1 + (signed ? 1 : 0));
            if (cost < bestCost) (best, bestCost) = (offset, cost);
        }
        return (best, bestCost);
    }

    private static float Choose(in Statistics a, in Statistics b, bool two, int depth, float lambda, ref SaoComponent first, ref SaoComponent second)
    {
        int max = (1 << Math.Min(depth, 10) - 5) - 1;
        float best = lambda;
        // Edges: the class is common to both.
        Span<int> offsets = stackalloc int[8];
        for (int k = 0; k < 4; k++)
        {
            float cost = lambda * 4;
            for (int i = 0; i < (two ? 8 : 4); i++)
            {
                (offsets[i], float part) = Offset((i < 4 ? a : b)[32 + 4 * k + (i & 3)], (i & 3) < 2 ? 0 : -max, (i & 3) < 2 ? max : 0, lambda, false);
                cost += part;
            }
            if (cost >= best) continue;
            best = cost;
            first = Make(2, k, offsets);
            if (two) second = Make(2, k, offsets[4..]);
        }
        (SaoComponent x, float costX) = Band(a, max, lambda);
        (SaoComponent y, float costY) = two ? Band(b, max, lambda) : default;
        if (costX + costY + 2 * lambda < best)
        {
            best = costX + costY + 2 * lambda;
            first = x;
            if (two) second = y;
        }
        return best;
    }

    private static (SaoComponent, float) Band(in Statistics s, int max, float lambda)
    {
        Span<int> offsets = stackalloc int[32];
        Span<float> costs = stackalloc float[32];
        for (int i = 0; i < 32; i++) (offsets[i], costs[i]) = Offset(s[i], -max, max, lambda, true);
        int at = 0;
        float best = float.MaxValue;
        for (int i = 0; i <= 28; i++)
        {
            float cost = costs[i] + costs[i + 1] + costs[i + 2] + costs[i + 3];
            if (cost < best) (best, at) = (cost, i);
        }
        return (Make(1, at, offsets[at..]), best + 5 * lambda);
    }

    private static SaoComponent Make(int type, int position, ReadOnlySpan<int> o)
        => new() { Type = (byte)type, Position = (byte)position, Offset1 = (short)o[0], Offset2 = (short)o[1], Offset3 = (short)o[2], Offset4 = (short)o[3] };

    /// <summary>Change of the squared error by given parameters.</summary>
    private static float Gain(in Statistics s, in SaoComponent sao)
    {
        if (sao.Type == 0) return 0;
        int at = sao.Type == 1 ? sao.Position : 32 + 4 * sao.Position;
        float sum = 0;
        for (int i = 0; i < 4; i++)
        {
            int o = i switch { 0 => sao.Offset1, 1 => sao.Offset2, 2 => sao.Offset3, _ => sao.Offset4 };
            (int count, int difference) = s[sao.Type == 1 ? at + i & 31 : at + i];
            sum += (float)count * o * o - 2f * o * difference;
        }
        return sum;
    }

    private static bool Same(in SaoComponent a, in SaoComponent b)
        => a.Type == b.Type && (a.Type == 0 || a.Position == b.Position && a.Offset1 == b.Offset1 && a.Offset2 == b.Offset2 && a.Offset3 == b.Offset3 && a.Offset4 == b.Offset4);

    private static bool Same(in SaoParameters a, in SaoParameters b, int components)
    {
        for (int c = 0; c < components; c++) if (!Same(a[c], b[c])) return false;
        return true;
    }

    /// <summary>sao( ) (7.3.8.3).</summary>
    public static void Write(ref CabacEncoder cabac, byte[] contexts, EncoderPicture p, int column, int row)
    {
        int address = row * p.WidthInCtbs + column;
        ref SaoParameters sao = ref p.SaoOf[address];
        if (column > 0)
        {
            bool same = Same(sao, p.SaoOf[address - 1], p.Components);
            cabac.Bit(ref contexts[HevcTables.SaoMerge], same ? 1 : 0);
            if (same) return;
        }
        if (row > 0)
        {
            bool same = Same(sao, p.SaoOf[address - p.WidthInCtbs], p.Components);
            cabac.Bit(ref contexts[HevcTables.SaoMerge], same ? 1 : 0);
            if (same) return;
        }
        int max = (1 << Math.Min(p.Depth, 10) - 5) - 1;
        Span<int> offsets = stackalloc int[4];
        for (int c = 0; c < p.Components; c++)
        {
            ref SaoComponent s = ref sao[c];
            if (c < 2)
            {
                cabac.Bit(ref contexts[HevcTables.SaoType], s.Type != 0 ? 1 : 0);
                if (s.Type != 0) cabac.Bypass((uint)(s.Type - 1), 1);
            }
            if (s.Type == 0) continue;
            (offsets[0], offsets[1], offsets[2], offsets[3]) = (s.Offset1, s.Offset2, s.Offset3, s.Offset4);
            foreach (int o in offsets)
            {
                int magnitude = Math.Abs(o);
                for (int i = 0; i < magnitude; i++) cabac.Bypass(1, 1);
                if (magnitude < max) cabac.Bypass(0, 1);
            }
            if (s.Type == 1)
            {
                foreach (int o in offsets) if (o != 0) cabac.Bypass(o < 0 ? 1u : 0, 1);
                cabac.Bypass(s.Position, 5);
            }
            else if (c < 2) cabac.Bypass(s.Position, 2);
        }
    }
}
