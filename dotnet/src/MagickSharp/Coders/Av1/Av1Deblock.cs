// Deblocking of AV1, after dav1d's loopfilter_tmpl.c and lf_apply_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// The deblocking filter. Edges between rows are filtered with 16 columns to a vector; for edges between columns the
/// picture is turned block by block. Holds working memory: one per thread.
/// </summary>
internal sealed class Av1Deblock
{
    private const int BlockUnits = 16, Side = 64, Carry = 8;

    // A turned block of 64 columns, preceded by the last 8 columns of the one before.
    private readonly ushort[] _turned = new ushort[(Side + Carry) * Side];
    private readonly byte[] _classes = new byte[BlockUnits], _levels = new byte[BlockUnits];

    /// <summary>Filters the edges between columns in the rows from <paramref name="y4"/> on (luma units of 4).</summary>
    internal void Vertical(Av1Frame f, Av1Picture picture, int y4, int rows4)
    {
        for (int p = 0; p < picture.PlaneCount; p++)
        {
            if (!Enabled(f, p)) continue;
            int sx = p == 0 ? 0 : f.Sx, sy = p == 0 ? 0 : f.Sy, stride = picture.Strides[p];
            int width4 = ((f.Header.Width + 3 >> 2) + sx) >> sx, height4 = ((f.Header.Height + 3 >> 2) + sy) >> sy;
            int first = y4 >> sy, last = Math.Min((y4 + rows4) >> sy, height4);
            for (int row = first; row < last; row += BlockUnits)
                VerticalStrip(f, p, picture.Planes[p], picture.Origins[p] + row * 4 * stride, stride, row, Math.Min(BlockUnits, last - row), width4,
                    picture.BitDepth);
        }
    }

    /// <summary>Filters the edges between rows, those at the top of the area included.</summary>
    internal void Horizontal(Av1Frame f, Av1Picture picture, int y4, int rows4)
    {
        for (int p = 0; p < picture.PlaneCount; p++)
        {
            if (!Enabled(f, p)) continue;
            int sx = p == 0 ? 0 : f.Sx, sy = p == 0 ? 0 : f.Sy, stride = picture.Strides[p];
            int width4 = ((f.Header.Width + 3 >> 2) + sx) >> sx, height4 = ((f.Header.Height + 3 >> 2) + sy) >> sy;
            int first = Math.Max(y4 >> sy, 1), last = Math.Min((y4 + rows4) >> sy, height4), map = f.Stride4;
            byte[] edges = p == 0 ? f.LumaEdges : f.ChromaEdges;
            ushort[]? levels = p == 0 ? f.LumaLevels : f.ChromaLevels;
            int fixedLevel = Level(f, p, 1), levelShift = p == 2 || p == 0 ? 8 : 0;
            for (int row = first; row < last; row++)
            {
                int at = picture.Origins[p] + row * 4 * stride;
                ReadOnlySpan<byte> current = edges.AsSpan(row * map, width4), above = edges.AsSpan((row - 1) * map, width4);
                for (int x = 0; x < width4; x += BlockUnits)
                {
                    int n = Math.Min(BlockUnits, width4 - x);
                    if (!Classes(current.Slice(x, n), above.Slice(x, n))) continue;
                    if (levels is not null) Levels(levels.AsSpan(row * map + x, n), levels.AsSpan((row - 1) * map + x, n), levelShift);
                    Edge(picture.Planes[p], at + x * 4, stride, n, levels is null ? fixedLevel : -1, p != 0, f.Header.FilterSharpness,
                        picture.BitDepth);
                }
            }
        }
    }

    private static bool Enabled(Av1Frame f, int plane)
        => plane == 0 ? f.LoopFilter : f.LoopFilter && f.Header.FilterLevel[plane + 1] != 0;

    private static int Level(Av1Frame f, int plane, int direction)
        => (int)(f.SegmentLevels[0] >> (8 * (plane == 0 ? direction : plane + 1)) & 255);

    /// <summary>Filter per unit of 4 pixels, 0 none, 1.. the class; false if there is no edge at all.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Classes(ReadOnlySpan<byte> current, ReadOnlySpan<byte> above)
    {
        Span<byte> classes = _classes;
        if (current.Length == 16)
        {
            Vector128<byte> c = Vector128.Create(current), a = Vector128.Create(above), size = Vector128.Create((byte)(3 << 2));
            Vector128<byte> marked = Vector128.Equals(c & Vector128.Create((byte)32), Vector128.Create((byte)32));
            if (marked == Vector128<byte>.Zero) return false;
            Vector128<byte> k = (Vector128.Min(c & size, a & size).AsUInt16() >>> 2).AsByte();
            ((k + Vector128<byte>.One) & marked).CopyTo(classes);
            return true;
        }
        int any = 0;
        classes[..16].Clear();
        for (int i = 0; i < current.Length; i++)
        {
            if ((current[i] & 32) == 0) continue;
            classes[i] = (byte)((Math.Min(current[i] & 12, above[i] & 12) >> 2) + 1);
            any = 1;
        }
        return any != 0;
    }

    private void Levels(ReadOnlySpan<ushort> current, ReadOnlySpan<ushort> above, int shift)
    {
        for (int i = 0; i < current.Length; i++)
        {
            int l = current[i] >> shift & 255;
            if (l == 0) l = above[i] >> shift & 255;
            _levels[i] = (byte)l;
            if (l == 0) _classes[i] = 0;
        }
    }

    private void VerticalStrip(Av1Frame f, int p, ushort[] plane, int at, int stride, int row, int rows, int width4, int depth)
    {
        byte[] edges = p == 0 ? f.LumaEdges : f.ChromaEdges;
        ushort[]? levels = p == 0 ? f.LumaLevels : f.ChromaLevels;
        int fixedLevel = Level(f, p, 0), levelShift = p == 2 ? 8 : 0, map = f.Stride4;
        Span<ushort> turned = _turned;
        bool carried = false;
        for (int x = 0; x < width4; x += BlockUnits)
        {
            int n = Math.Min(BlockUnits, width4 - x);
            // Look for edges first; a block without any and without changes from the one before stays as it is.
            bool loaded = false;
            for (int c = 0; c < n; c++)
            {
                if (x + c == 0) continue;
                int any = 0;
                for (int r = 0; r < rows; r++)
                {
                    int m = (row + r) * map + x + c, e = edges[m];
                    if ((e & 16) == 0)
                    {
                        _classes[r] = 0;
                        continue;
                    }
                    int k = Math.Min(e & 3, edges[m - 1] & 3) + 1;
                    if (levels is not null)
                    {
                        int l = levels[m] >> levelShift & 255;
                        if (l == 0) l = levels[m - 1] >> levelShift & 255;
                        _levels[r] = (byte)l;
                        if (l == 0) k = 0;
                    }
                    _classes[r] = (byte)k;
                    any |= k;
                }
                if (any == 0) continue;
                _classes.AsSpan(rows, 16 - rows).Clear();
                if (!loaded)
                {
                    if (!carried && x != 0) Turn(plane.AsSpan(at + x * 4 - Carry), stride, turned, Carry, rows * 4);
                    Turn(plane.AsSpan(at + x * 4), stride, turned[(Carry * Side)..], n * 4, rows * 4);
                    loaded = true;
                }
                Edge(_turned, (Carry + c * 4) * Side, Side, rows, levels is null ? fixedLevel : -1, p != 0, f.Header.FilterSharpness, depth);
            }
            if (loaded)
            {
                // The last 8 columns may change again with the next block, but are written now all the same.
                int from = x == 0 ? Carry : 0;
                TurnBack(turned[(from * Side)..], plane.AsSpan(at + x * 4 - Carry + from), stride, n * 4 + Carry - from, rows * 4);
                if (n == BlockUnits) turned.Slice(Side * Side, Carry * Side).CopyTo(turned);
                carried = true;
            }
            else carried = false;
        }
    }

    /// <summary>Copies columns to rows of 64; both counts are rounded up to 8.</summary>
    private static void Turn(ReadOnlySpan<ushort> s, int stride, Span<ushort> d, int columns, int rows)
        => Av1Predict.Transpose(s, stride, d, Side, rows + 7 & ~7, columns + 7 & ~7);

    private static void TurnBack(ReadOnlySpan<ushort> s, Span<ushort> d, int stride, int columns, int rows)
    {
        // Rows that are not part of the area belong to another thread: no rounding there.
        if ((rows & 7) == 0) Av1Predict.Transpose(s, Side, d, stride, columns + 7 & ~7, rows);
        else
        {
            if (rows > 7) Av1Predict.Transpose(s, Side, d, stride, columns + 7 & ~7, rows & ~7);
            int y = rows & ~7;
            for (int r = y; r < rows; r++)
                for (int x = 0; x < columns; x++) d[r * stride + x] = s[x * Side + r];
        }
    }

    /// <summary>
    /// Filters across the edge above the row at <paramref name="at"/>, up to 16 units of 4 pixels wide, with the filters in
    /// <see cref="_classes"/> and one level or, if that is negative, those in <see cref="_levels"/>.
    /// </summary>
    private void Edge(ushort[] plane, int at, int stride, int units, int level, bool chroma, int sharpness, int depth)
    {
        int shift = depth - 8;
        Vector256<ushort> e = default, i = default, h = default;
        if (level >= 0)
        {
            if (level == 0) return;
            (int limitE, int limitI) = Limits(level, sharpness);
            e = Vector256.Create((ushort)(limitE << shift));
            i = Vector256.Create((ushort)(limitI << shift));
            h = Vector256.Create((ushort)((level >> 4) << shift));
        }
        Span<ulong> le = stackalloc ulong[4], li = stackalloc ulong[4], lh = stackalloc ulong[4];
        for (int u = 0; u < units; u += 4, at += 16)
        {
            uint classes = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_classes.AsSpan(u));
            if (classes == 0) continue;
            if (level < 0)
            {
                for (int k = 0; k < 4; k++)
                {
                    (int a, int b) = Limits(_levels[u + k], sharpness);
                    const ulong Ones = 0x0001_0001_0001_0001;
                    (le[k], li[k], lh[k]) = ((ulong)(a << shift) * Ones, (ulong)(b << shift) * Ones, (ulong)((_levels[u + k] >> 4) << shift) * Ones);
                }
                (e, i, h) = (Vector256.Create<ulong>(le).AsUInt16(), Vector256.Create<ulong>(li).AsUInt16(), Vector256.Create<ulong>(lh).AsUInt16());
            }
            // One byte per unit, to one 64-bit mask per unit.
            Vector256<ulong> wide = Vector256.Create((ulong)(classes & 255), classes >> 8 & 255, classes >> 16 & 255, classes >> 24);
            Vector256<ushort> any = Vector256.GreaterThan(wide, Vector256<ulong>.Zero).AsUInt16();
            Vector256<ushort> six = Vector256.GreaterThan(wide, Vector256<ulong>.One).AsUInt16();
            Vector256<ushort> long16 = Vector256.GreaterThan(wide, Vector256.Create(2ul)).AsUInt16();
            Filter(plane.AsSpan(at - 8 * stride), stride, e, i, h, any, six, long16, chroma, shift);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int E, int I) Limits(int level, int sharpness)
    {
        int limit = level;
        if (sharpness > 0) limit = Math.Min(limit >> ((sharpness + 3) >> 2), 9 - sharpness);
        limit = Math.Max(limit, 1);
        return (2 * (level + 2) + limit, limit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Distance(Vector256<ushort> a, Vector256<ushort> b) => Vector256.Max(a, b) - Vector256.Min(a, b);

    /// <summary>16 columns; the edge is above row 8 of <paramref name="d"/>.</summary>
    private static void Filter(Span<ushort> d, int s, Vector256<ushort> e, Vector256<ushort> i, Vector256<ushort> h, Vector256<ushort> any,
        Vector256<ushort> longer, Vector256<ushort> longest, bool chroma, int shift)
    {
        Vector256<ushort> p1 = Vector256.Create<ushort>(d[(6 * s)..]), p0 = Vector256.Create<ushort>(d[(7 * s)..]);
        Vector256<ushort> q0 = Vector256.Create<ushort>(d[(8 * s)..]), q1 = Vector256.Create<ushort>(d[(9 * s)..]);
        Vector256<ushort> f = Vector256.Create((ushort)(1 << shift));
        Vector256<ushort> dp = Distance(p1, p0), dq = Distance(q1, q0), step = Vector256.Max(dp, dq);
        Vector256<ushort> mask = any & Vector256.LessThanOrEqual(step, i)
            & Vector256.LessThanOrEqual((Distance(p0, q0) << 1) + (Distance(p1, q1) >>> 1), e);
        if (mask == Vector256<ushort>.Zero) return;
        Vector256<ushort> flat = default, p2 = default, p3 = default, q2 = default, q3 = default;
        bool wide = longer != Vector256<ushort>.Zero;
        if (wide)
        {
            p2 = Vector256.Create<ushort>(d[(5 * s)..]);
            q2 = Vector256.Create<ushort>(d[(10 * s)..]);
            Vector256<ushort> inner = Vector256.Max(Distance(p2, p1), Distance(q2, q1));
            flat = Vector256.Max(step, Vector256.Max(Distance(p2, p0), Distance(q2, q0)));
            if (!chroma)
            {
                p3 = Vector256.Create<ushort>(d[(4 * s)..]);
                q3 = Vector256.Create<ushort>(d[(11 * s)..]);
                inner = Vector256.Max(inner, Vector256.Max(Distance(p3, p2), Distance(q3, q2)));
                flat = Vector256.Max(flat, Vector256.Max(Distance(p3, p0), Distance(q3, q0)));
            }
            mask &= ~longer | Vector256.LessThanOrEqual(inner, i);
            flat = longer & mask & Vector256.LessThanOrEqual(flat, f);
        }

        Vector256<ushort> r1 = p1, r0 = p0, t0 = q0, t1 = q1;
        Vector256<ushort> narrow = Vector256.AndNot(mask, flat);
        if (narrow != Vector256<ushort>.Zero)
        {
            Vector256<short> top = Vector256.Create((short)((128 << shift) - 1)), bottom = ~top;
            Vector256<short> max = Vector256.Create((short)((256 << shift) - 1));
            Vector256<short> steep = Vector256.GreaterThan(step, h).AsInt16();
            Vector256<short> sp0 = p0.AsInt16(), sq0 = q0.AsInt16(), sp1 = p1.AsInt16(), sq1 = q1.AsInt16(), m = narrow.AsInt16();
            Vector256<short> v = Vector256.Min(Vector256.Max(sp1 - sq1, bottom), top) & steep, dd = sq0 - sp0;
            v = Vector256.Min(Vector256.Max(v + dd + dd + dd, bottom), top) & m;
            Vector256<short> f1 = Vector256.Min(v + Vector256.Create((short)4), top) >> 3;
            Vector256<short> f2 = Vector256.Min(v + Vector256.Create((short)3), top) >> 3;
            r0 = Clamp(sp0 + f2, max);
            t0 = Clamp(sq0 - f1, max);
            Vector256<short> outer = Vector256.AndNot((f1 + Vector256<short>.One) >> 1, steep) & m;
            r1 = Clamp(sp1 + outer, max);
            t1 = Clamp(sq1 - outer, max);
        }
        if (flat != Vector256<ushort>.Zero)
        {
            Vector256<ushort> four = Vector256.Create((ushort)4);
            if (chroma)
            {
                Vector256<ushort> sum = p1 + p0 + q0;
                r1 = Vector256.ConditionalSelect(flat, (p2 + ((p2 + p1 + p0) << 1) + q0 + four) >>> 3, r1);
                r0 = Vector256.ConditionalSelect(flat, (p2 + (sum << 1) + q1 + four) >>> 3, r0);
                t0 = Vector256.ConditionalSelect(flat, (p1 + ((p0 + q0 + q1) << 1) + q2 + four) >>> 3, t0);
                t1 = Vector256.ConditionalSelect(flat, (p0 + ((q0 + q1 + q2) << 1) + q2 + four) >>> 3, t1);
            }
            else
            {
                Vector256<ushort> outer = longest & flat;
                Vector256<ushort> p4 = default, p5 = default, p6 = default, q4 = default, q5 = default, q6 = default;
                if (outer != Vector256<ushort>.Zero)
                {
                    p4 = Vector256.Create<ushort>(d[(3 * s)..]);
                    p5 = Vector256.Create<ushort>(d[(2 * s)..]);
                    p6 = Vector256.Create<ushort>(d[s..]);
                    q4 = Vector256.Create<ushort>(d[(12 * s)..]);
                    q5 = Vector256.Create<ushort>(d[(13 * s)..]);
                    q6 = Vector256.Create<ushort>(d[(14 * s)..]);
                    Vector256<ushort> far = Vector256.Max(Vector256.Max(Distance(p4, p0), Distance(p5, p0)), Distance(p6, p0));
                    far = Vector256.Max(far, Vector256.Max(Vector256.Max(Distance(q4, q0), Distance(q5, q0)), Distance(q6, q0)));
                    outer &= Vector256.LessThanOrEqual(far, f);
                }
                Vector256<ushort> r2 = p2, t2 = q2;
                if (Vector256.AndNot(flat, outer) != Vector256<ushort>.Zero)
                {
                    Vector256<ushort> sum = p3 + p3 + p3 + p2 + p2 + p1 + p0 + q0 + four;
                    r2 = Vector256.ConditionalSelect(flat, sum >>> 3, p2);
                    sum += p1 + q1 - p3 - p2;
                    r1 = Vector256.ConditionalSelect(flat, sum >>> 3, r1);
                    sum += p0 + q2 - p3 - p1;
                    r0 = Vector256.ConditionalSelect(flat, sum >>> 3, r0);
                    sum += q0 + q3 - p3 - p0;
                    t0 = Vector256.ConditionalSelect(flat, sum >>> 3, t0);
                    sum += q1 + q3 - p2 - q0;
                    t1 = Vector256.ConditionalSelect(flat, sum >>> 3, t1);
                    sum += q2 + q3 - p1 - q1;
                    t2 = Vector256.ConditionalSelect(flat, sum >>> 3, q2);
                }
                if (outer != Vector256<ushort>.Zero)
                {
                    Vector256<ushort> sum = (p6 << 3) - p6 + ((p5 + p4) << 1) + p3 + p2 + p1 + p0 + q0 + Vector256.Create((ushort)8);
                    Put(d, 2 * s, outer, sum, p5);
                    sum += p3 + q1 - p6 - p6;
                    Put(d, 3 * s, outer, sum, p4);
                    sum += p2 + q2 - p6 - p5;
                    Put(d, 4 * s, outer, sum, p3);
                    sum += p1 + q3 - p6 - p4;
                    r2 = Vector256.ConditionalSelect(outer, sum >>> 4, r2);
                    sum += p0 + q4 - p6 - p3;
                    r1 = Vector256.ConditionalSelect(outer, sum >>> 4, r1);
                    sum += q0 + q5 - p6 - p2;
                    r0 = Vector256.ConditionalSelect(outer, sum >>> 4, r0);
                    sum += q1 + q6 - p6 - p1;
                    t0 = Vector256.ConditionalSelect(outer, sum >>> 4, t0);
                    sum += q2 + q6 - p5 - p0;
                    t1 = Vector256.ConditionalSelect(outer, sum >>> 4, t1);
                    sum += q3 + q6 - p4 - q0;
                    t2 = Vector256.ConditionalSelect(outer, sum >>> 4, t2);
                    sum += q4 + q6 - p3 - q1;
                    Put(d, 11 * s, outer, sum, q3);
                    sum += q5 + q6 - p2 - q2;
                    Put(d, 12 * s, outer, sum, q4);
                    sum += q6 + q6 - p1 - q3;
                    Put(d, 13 * s, outer, sum, q5);
                }
                r2.CopyTo(d[(5 * s)..]);
                t2.CopyTo(d[(10 * s)..]);
            }
        }
        r1.CopyTo(d[(6 * s)..]);
        r0.CopyTo(d[(7 * s)..]);
        t0.CopyTo(d[(8 * s)..]);
        t1.CopyTo(d[(9 * s)..]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Clamp(Vector256<short> v, Vector256<short> max)
            => Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), max).AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<ushort> d, int at, Vector256<ushort> mask, Vector256<ushort> sum, Vector256<ushort> old)
        => Vector256.ConditionalSelect(mask, sum >>> 4, old).CopyTo(d[at..]);
}
