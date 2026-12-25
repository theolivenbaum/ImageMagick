using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Deblocking filter and sample adaptive offset (H.265 clause 8.7), a CTB row at a time. There are only intra blocks, so
/// the boundary strength of every marked edge is 2.
/// </summary>
internal static class LoopFilters
{
    public static void Run(HevcPicture picture)
    {
        bool deblock = false, sao = false;
        SliceHeader? previous = null;
        for (int i = 0; i < picture.WidthInCtbs * picture.HeightInCtbs; i++)
        {
            SliceHeader s = picture.Slices[i]!;
            if (s == previous) continue;
            previous = s;
            deblock |= !s.DeblockingDisabled;
            sao |= s.SaoLuma || s.SaoChroma;
        }
        long cost = (long)picture.Width << picture.CtbLog2;
        if (deblock)
        {
            // All vertical edges come before all horizontal ones.
            RowParallel.ForRange(picture.HeightInCtbs, cost, (from, to) => { for (int row = from; row < to; row++) DeblockRow(picture, row, true); });
            RowParallel.ForRange(picture.HeightInCtbs, cost, (from, to) => { for (int row = from; row < to; row++) DeblockRow(picture, row, false); });
        }
        if (sao) SampleAdaptiveOffset.Run(picture, cost);
    }

    private static void DeblockRow(HevcPicture p, int row, bool vertical)
    {
        for (int column = 0; column < p.WidthInCtbs; column++)
        {
            SliceHeader slice = p.Slices[row * p.WidthInCtbs + column]!;
            if (slice.DeblockingDisabled) continue;
            int x0 = column << p.CtbLog2, y0 = row << p.CtbLog2;
            int x1 = Math.Min(x0 + (1 << p.CtbLog2), p.Width), y1 = Math.Min(y0 + (1 << p.CtbLog2), p.Height);
            if (vertical) VerticalLuma(p, slice, x0, y0, x1, y1);
            else HorizontalLuma(p, slice, x0, y0, x1, y1);
            for (int c = 1; c < p.Components; c++) Chroma(p, slice, c, x0, y0, x1, y1, vertical);
        }
    }

    /// <summary>beta and tC of an edge of luma by the QPs on its sides (8-347 to 8-351).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Beta, int Tc) Thresholds(SliceHeader slice, int qpP, int qpQ, int depth)
    {
        int qp = qpP + qpQ + 1 >> 1;
        int beta = HevcTables.Beta[Math.Clamp(qp + slice.BetaOffset, 0, 51)] << depth - 8;
        int tc = HevcTables.Tc[Math.Clamp(qp + 2 + slice.TcOffset, 0, 53)] << depth - 8;
        return (beta, tc);
    }

    private static void VerticalLuma(HevcPicture p, SliceHeader slice, int x0, int y0, int x1, int y1)
    {
        ushort[] plane = p.Plane(0);
        int stride = p.Stride(0), depth = p.Sps.LumaDepth;
        byte[] edges = p.Edges;
        for (int y = y0; y < y1; y += 8)
            for (int x = x0; x < x1; x += 8)
            {
                int at = (y >> 2) * p.Stride4 + (x >> 2);
                int first = edges[at] & HevcPicture.VerticalEdge, second = edges[at + p.Stride4] & HevcPicture.VerticalEdge;
                if ((first | second) == 0) continue;
                int block = (y >> 3) * p.Stride8 + (x >> 3);
                (int beta, int tc) = Thresholds(slice, p.Qps[block - 1], p.Qps[block], depth);
                if (beta == 0) continue;
                Span<ushort> target = plane.AsSpan(y * stride + x - 4, 7 * stride + 8);
                LumaEdge e = default;
                Load8(target, stride, ref e);
                Transpose8(ref e);
                if (!FilterLuma(ref e, beta, tc, Segments(first != 0, second != 0), p.HasUnfiltered && p.Unfiltered[block - 1], p.HasUnfiltered && p.Unfiltered[block], depth)) continue;
                Transpose8(ref e);
                e.P3.AsUInt16().CopyTo(target);
                e.P2.AsUInt16().CopyTo(target[stride..]);
                e.P1.AsUInt16().CopyTo(target[(2 * stride)..]);
                e.P0.AsUInt16().CopyTo(target[(3 * stride)..]);
                e.Q0.AsUInt16().CopyTo(target[(4 * stride)..]);
                e.Q1.AsUInt16().CopyTo(target[(5 * stride)..]);
                e.Q2.AsUInt16().CopyTo(target[(6 * stride)..]);
                e.Q3.AsUInt16().CopyTo(target[(7 * stride)..]);
            }
    }

    private static void HorizontalLuma(HevcPicture p, SliceHeader slice, int x0, int y0, int x1, int y1)
    {
        ushort[] plane = p.Plane(0);
        int stride = p.Stride(0), depth = p.Sps.LumaDepth;
        byte[] edges = p.Edges;
        for (int y = y0; y < y1; y += 8)
            for (int x = x0; x < x1; x += 8)
            {
                int at = (y >> 2) * p.Stride4 + (x >> 2);
                int first = edges[at] & HevcPicture.HorizontalEdge, second = edges[at + 1] & HevcPicture.HorizontalEdge;
                if ((first | second) == 0) continue;
                int block = (y >> 3) * p.Stride8 + (x >> 3), above = block - p.Stride8;
                (int beta, int tc) = Thresholds(slice, p.Qps[above], p.Qps[block], depth);
                if (beta == 0) continue;
                Span<ushort> target = plane.AsSpan((y - 4) * stride + x, 7 * stride + 8);
                LumaEdge e = default;
                Load8(target, stride, ref e);
                if (!FilterLuma(ref e, beta, tc, Segments(first != 0, second != 0), p.HasUnfiltered && p.Unfiltered[above], p.HasUnfiltered && p.Unfiltered[block], depth)) continue;
                e.P2.AsUInt16().CopyTo(target[stride..]);
                e.P1.AsUInt16().CopyTo(target[(2 * stride)..]);
                e.P0.AsUInt16().CopyTo(target[(3 * stride)..]);
                e.Q0.AsUInt16().CopyTo(target[(4 * stride)..]);
                e.Q1.AsUInt16().CopyTo(target[(5 * stride)..]);
                e.Q2.AsUInt16().CopyTo(target[(6 * stride)..]);
            }
    }

    /// <summary>Samples on eight lines across an edge: P3 to P0 before it, Q0 to Q3 behind.</summary>
    private struct LumaEdge
    {
        public Vector128<short> P3, P2, P1, P0, Q0, Q1, Q2, Q3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Segments(bool first, bool second)
        => Vector128.Create(first ? -1L : 0, second ? -1L : 0).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load8(ReadOnlySpan<ushort> s, int stride, ref LumaEdge e)
    {
        e.P3 = Vector128.Create(s).AsInt16();
        e.P2 = Vector128.Create(s[stride..]).AsInt16();
        e.P1 = Vector128.Create(s[(2 * stride)..]).AsInt16();
        e.P0 = Vector128.Create(s[(3 * stride)..]).AsInt16();
        e.Q0 = Vector128.Create(s[(4 * stride)..]).AsInt16();
        e.Q1 = Vector128.Create(s[(5 * stride)..]).AsInt16();
        e.Q2 = Vector128.Create(s[(6 * stride)..]).AsInt16();
        e.Q3 = Vector128.Create(s[(7 * stride)..]).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8(ref LumaEdge e)
    {
        Vector256<short> r0 = Vector256.Create(e.P3, e.Q0), r1 = Vector256.Create(e.P2, e.Q1), r2 = Vector256.Create(e.P1, e.Q2), r3 = Vector256.Create(e.P0, e.Q3);
        Vector256<int> a0 = Lossy.CodecSimd.UnpackLow(r0, r1).AsInt32(), a1 = Lossy.CodecSimd.UnpackLow(r2, r3).AsInt32();
        Vector256<int> a2 = Lossy.CodecSimd.UnpackHigh(r0, r1).AsInt32(), a3 = Lossy.CodecSimd.UnpackHigh(r2, r3).AsInt32();
        (e.P3, e.P2) = Halves(Lossy.CodecSimd.UnpackLow(a0, a1));
        (e.P1, e.P0) = Halves(Lossy.CodecSimd.UnpackHigh(a0, a1));
        (e.Q0, e.Q1) = Halves(Lossy.CodecSimd.UnpackLow(a2, a3));
        (e.Q2, e.Q3) = Halves(Lossy.CodecSimd.UnpackHigh(a2, a3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<short>, Vector128<short>) Halves(Vector256<int> v)
    {
        Vector256<ulong> w = Vector256.Shuffle(v.AsUInt64(), Vector256.Create(0ul, 2, 1, 3));
        return (w.GetLower().AsInt16(), w.GetUpper().AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clip(Vector128<short> v, Vector128<short> low, Vector128<short> high) => Vector128.Min(Vector128.Max(v, low), high);

    /// <summary>
    /// 8.7.2.5.3, 8.7.2.5.6 and 8.7.2.5.7 for two segments of four lines. Lanes 0 to 3 are the first one; its decisions
    /// look at lanes 0 and 3.
    /// </summary>
    /// <returns>False when nothing changes.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FilterLuma(ref LumaEdge e, int betaValue, int tcValue, Vector128<short> active, bool keepP, bool keepQ, int depth)
    {
        Vector128<short> p3 = e.P3, p2 = e.P2, p1 = e.P1, p0 = e.P0, q0 = e.Q0, q1 = e.Q1, q2 = e.Q2, q3 = e.Q3;
        Vector128<short> beta = Vector128.Create((short)betaValue);
        Vector128<short> dp = Vector128.Abs(p2 - p1 - p1 + p0), dq = Vector128.Abs(q2 - q1 - q1 + q0), dpq = dp + dq;
        // Lane k of a sum of a vector and this has lines 0 and 3 of the segment in lanes 0 and 3.
        Vector128<short> swap = Vector128.Create((short)3, 3, 3, 0, 7, 7, 7, 4), spread = Vector128.Create((short)0, 0, 0, 0, 4, 4, 4, 4);
        Vector128<short> d = Vector128.Shuffle(dpq + Vector128.Shuffle(dpq, swap), spread);
        Vector128<short> filter = Vector128.LessThan(d, beta) & active;
        if (filter == Vector128<short>.Zero) return false;

        Vector128<short> tc = Vector128.Create((short)tcValue), zero = Vector128<short>.Zero, max = Vector128.Create((short)((1 << depth) - 1));
        Vector128<short> flat = Vector128.LessThan(dpq + dpq, beta >> 2)
            & Vector128.LessThan(Vector128.Abs(p3 - p0) + Vector128.Abs(q0 - q3), beta >> 3)
            & Vector128.LessThan(Vector128.Abs(p0 - q0), Vector128.Create((short)(5 * tcValue + 1 >> 1)));
        Vector128<short> strong = Vector128.Shuffle(flat & Vector128.Shuffle(flat, swap), spread) & filter;
        Vector128<short> weak = Vector128.AndNot(filter, strong);
        Vector128<short> keepingP = keepP ? zero : Vector128<short>.AllBitsSet, keepingQ = keepQ ? zero : Vector128<short>.AllBitsSet;

        if (strong != zero)
        {
            Vector128<short> tc2 = tc + tc, mask = strong & keepingP, middle = p0 + q0, two = Vector128.Create((short)2), four = Vector128.Create((short)4);
            Vector128<short> n0 = p2 + p1 + p1 + middle + middle + q1 + four >> 3, n1 = p2 + p1 + middle + two >> 2, n2 = p3 + p3 + p2 + p2 + p2 + p1 + middle + four >> 3;
            e.P0 = Vector128.ConditionalSelect(mask, Clip(n0, p0 - tc2, p0 + tc2), p0);
            e.P1 = Vector128.ConditionalSelect(mask, Clip(n1, p1 - tc2, p1 + tc2), p1);
            e.P2 = Vector128.ConditionalSelect(mask, Clip(n2, p2 - tc2, p2 + tc2), p2);
            mask = strong & keepingQ;
            n0 = p1 + middle + middle + q1 + q1 + q2 + four >> 3;
            n1 = middle + q1 + q2 + two >> 2;
            n2 = middle + q1 + q2 + q2 + q2 + q3 + q3 + four >> 3;
            e.Q0 = Vector128.ConditionalSelect(mask, Clip(n0, q0 - tc2, q0 + tc2), q0);
            e.Q1 = Vector128.ConditionalSelect(mask, Clip(n1, q1 - tc2, q1 + tc2), q1);
            e.Q2 = Vector128.ConditionalSelect(mask, Clip(n2, q2 - tc2, q2 + tc2), q2);
        }
        if (weak != zero)
        {
            // (9 (q0 - p0) - 3 (q1 - p1) + 8) >> 4 = (3 t + 8) >> 4, taken apart so that it fits 16 bits.
            Vector128<short> step = q0 - p0, t = step + step + step - (q1 - p1), low = t & Vector128.Create((short)15);
            Vector128<short> high = t >> 4, delta = high + high + high + (low + low + low + Vector128.Create((short)8) >> 4);
            Vector128<short> lines = weak & Vector128.LessThan(Vector128.Abs(delta), Vector128.Create((short)(tcValue * 10)));
            delta = Clip(delta, -tc, tc);
            Vector128<short> side = Vector128.Create((short)(betaValue + (betaValue >> 1) >> 3)), half = tc >> 1, one = Vector128<short>.One;
            Vector128<short> sideP = lines & Vector128.LessThan(Vector128.Shuffle(dp + Vector128.Shuffle(dp, swap), spread), side) & keepingP;
            Vector128<short> sideQ = lines & Vector128.LessThan(Vector128.Shuffle(dq + Vector128.Shuffle(dq, swap), spread), side) & keepingQ;
            Vector128<short> dp1 = Clip((p2 + p0 + one >> 1) - p1 + delta >> 1, -half, half), dq1 = Clip((q2 + q0 + one >> 1) - q1 - delta >> 1, -half, half);
            e.P0 = Vector128.ConditionalSelect(lines & keepingP, Clip(p0 + delta, zero, max), e.P0);
            e.Q0 = Vector128.ConditionalSelect(lines & keepingQ, Clip(q0 - delta, zero, max), e.Q0);
            e.P1 = Vector128.ConditionalSelect(sideP, Clip(p1 + dp1, zero, max), e.P1);
            e.Q1 = Vector128.ConditionalSelect(sideQ, Clip(q1 + dq1, zero, max), e.Q1);
        }
        return true;
    }

    /// <summary>8.7.2.5.5 and 8.7.2.5.8 for the edges of a CTB in one chroma component.</summary>
    private static void Chroma(HevcPicture p, SliceHeader slice, int c, int x0, int y0, int x1, int y1, bool vertical)
    {
        ushort[] plane = p.Plane(c);
        int stride = p.Stride(c), depth = p.Sps.ChromaDepth, max = (1 << depth) - 1, qpOffset = c == 1 ? p.Pps.CbQpOffset : p.Pps.CrQpOffset;
        bool is420 = p.Sps.Chroma == ChromaFormat.Yuv420;
        // Edges are on a grid of 8 chroma samples; along them it goes in steps of 4 luma samples.
        int stepX = vertical ? 8 << p.ShiftX : 4, stepY = vertical ? 4 : 8 << p.ShiftY;
        int across = vertical ? 1 : stride, along = vertical ? stride : 1, count = 4 >> (vertical ? p.ShiftY : p.ShiftX);
        byte flag = vertical ? HevcPicture.VerticalEdge : HevcPicture.HorizontalEdge;
        for (int y = y0; y < y1; y += stepY)
            for (int x = x0; x < x1; x += stepX)
            {
                if ((p.Edges[(y >> 2) * p.Stride4 + (x >> 2)] & flag) == 0) continue;
                int block = (y >> 3) * p.Stride8 + (x >> 3), other = block - (vertical ? 1 : p.Stride8);
                int qp = HevcTables.ChromaQp((p.Qps[block] + p.Qps[other] + 1 >> 1) + qpOffset, is420);
                int tc = HevcTables.Tc[Math.Clamp(qp + 2 + slice.TcOffset, 0, 53)] << depth - 8;
                if (tc == 0) continue;
                bool keepP = p.Unfiltered[other], keepQ = p.Unfiltered[block];
                Span<ushort> s = plane.AsSpan((y >> p.ShiftY) * stride + (x >> p.ShiftX) - 2 * across);
                for (int i = 0; i < count; i++)
                {
                    int at = i * along, p1 = s[at], p0 = s[at + across], q0 = s[at + 2 * across], q1 = s[at + 3 * across];
                    int delta = Math.Clamp((q0 - p0 << 2) + p1 - q1 + 4 >> 3, -tc, tc);
                    if (!keepP) s[at + across] = (ushort)Math.Clamp(p0 + delta, 0, max);
                    if (!keepQ) s[at + 2 * across] = (ushort)Math.Clamp(q0 - delta, 0, max);
                }
            }
    }
}
