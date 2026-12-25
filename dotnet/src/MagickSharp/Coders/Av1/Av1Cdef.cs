// The directional enhancement filter of AV1, after dav1d's cdef_tmpl.c and cdef_apply_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>Filters from one picture into another, so rows can be filtered in any order.</summary>
internal static class Av1Cdef
{
    /// <summary>Outside the picture: a large positive number without sign, a large negative one with it.</summary>
    private const ushort Outside = 0x8000;

    /// <summary>Copies and filters rows of superblocks; positions are in luma units of 4 pixels.</summary>
    internal static void Run(Av1Frame f, Av1Picture source, Av1Picture target, int y4, int rows4)
    {
        int end4 = Math.Min(y4 + rows4, f.Height4);
        for (int p = 0; p < source.PlaneCount; p++)
        {
            int sx = p == 0 ? 0 : f.Sx, sy = p == 0 ? 0 : f.Sy, stride = source.Strides[p], origin = source.Origins[p];
            int w = f.Width4 * 4 >> sx, h = f.Height4 * 4 >> sy, first = y4 * 4 >> sy, last = end4 * 4 >> sy;
            for (int y = first; y < last; y++)
                source.Planes[p].AsSpan(origin + y * stride, w).CopyTo(target.Planes[p].AsSpan(origin + y * stride));
            if (!f.Cdef) continue;
            Span<ushort> plane = source.Planes[p];
            if (first == 0)
                for (int y = -2; y < 0; y++) plane.Slice(origin + y * stride - 2, w + 4).Fill(Outside);
            if (last == h)
                for (int y = h; y < h + 2; y++) plane.Slice(origin + y * stride - 2, w + 4).Fill(Outside);
            for (int y = Math.Max(first - 2, 0); y < Math.Min(last + 2, h); y++)
            {
                int row = origin + y * stride;
                (plane[row - 2], plane[row - 1], plane[row + w], plane[row + w + 1]) = (Outside, Outside, Outside, Outside);
            }
        }
        if (!f.Cdef) return;

        for (int by = y4; by < end4; by += 2)
            for (int bx64 = 0; bx64 < f.Width4; bx64 += 16)
            {
                int index = f.CdefIndex[(by >> 4) * f.CdefColumns + (bx64 >> 4)];
                if (index == 255) continue;
                int luma = f.Header.CdefLuma[index], chroma = f.HasChroma ? f.Header.CdefChroma[index] : 0;
                if ((luma | chroma) == 0) continue;
                ReadOnlySpan<byte> coded = f.Coded.AsSpan((by >> 1) * (f.Stride4 >> 1) + (bx64 >> 1), Math.Min(16, f.Width4 - bx64) >> 1);
                for (int i = 0; i < coded.Length; i++)
                    if (coded[i] != 0) Block(f, source, target, bx64 + 2 * i, by, luma, chroma);
            }
    }

    private static ReadOnlySpan<byte> ChromaDirections422 => [7, 0, 2, 4, 5, 6, 6, 6];

    private static void Block(Av1Frame f, Av1Picture source, Av1Picture target, int bx, int by, int luma, int chroma)
    {
        int extra = source.BitDepth - 8, damping = f.Header.CdefDamping + extra;
        int stride = source.Strides[0], at = source.Origins[0] + by * 4 * stride + bx * 4;
        int primary = luma >> 2, secondary = luma & 3, direction = 0, variance = 0;
        if (secondary == 3) secondary = 4;
        if (primary != 0 || chroma >> 2 != 0) direction = Direction(source.Planes[0].AsSpan(at), stride, extra, out variance);
        if (primary != 0)
        {
            int log = variance >> 6 != 0 ? Math.Min(BitOperations.Log2((uint)variance >> 6), 12) : 0;
            primary = variance == 0 ? 0 : ((primary << extra) * (4 + log) + 8) >> 4;
        }
        if ((primary | secondary) != 0)
            Filter<Two8>(source.Planes[0], target.Planes[0], at, stride, 8, primary, secondary << extra, luma >> 2 != 0 ? direction : 0, damping, extra);
        if (chroma == 0) return;
        primary = chroma >> 2;
        secondary = chroma & 3;
        if (secondary == 3) secondary = 4;
        if (primary == 0) direction = 0;
        else if (f.Layout == 2) direction = ChromaDirections422[direction];
        for (int p = 1; p < 3; p++)
        {
            stride = source.Strides[p];
            at = source.Origins[p] + (by * 4 >> f.Sy) * stride + (bx * 4 >> f.Sx);
            if (f.Sx == 0) Filter<Two8>(source.Planes[p], target.Planes[p], at, stride, 8, primary << extra, secondary << extra, direction, damping - 1, extra);
            else Filter<Four4>(source.Planes[p], target.Planes[p], at, stride, 8 >> f.Sy, primary << extra, secondary << extra, direction, damping - 1, extra);
        }
    }

    /// <summary>How a vector of 16 samples is made of rows of a block.</summary>
    private interface IRows
    {
        static abstract int Count { get; }
        static abstract Vector256<ushort> Load(ReadOnlySpan<ushort> s, int stride);
        static abstract void Store(Vector256<ushort> v, Span<ushort> d, int stride);
    }

    private readonly struct Two8 : IRows
    {
        public static int Count => 2;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Load(ReadOnlySpan<ushort> s, int stride)
            => Vector256.Create(Vector128.Create(s), Vector128.Create(s[stride..]));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Vector256<ushort> v, Span<ushort> d, int stride)
        {
            v.GetLower().CopyTo(d);
            v.GetUpper().CopyTo(d[stride..]);
        }
    }

    private readonly struct Four4 : IRows
    {
        public static int Count => 4;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Load(ReadOnlySpan<ushort> s, int stride)
        {
            s = s[..(3 * stride + 4)];
            return Vector256.Create(Vector128.Create(Vector64.Create(s), Vector64.Create(s[stride..])),
                Vector128.Create(Vector64.Create(s[(2 * stride)..]), Vector64.Create(s[(3 * stride)..])));
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Vector256<ushort> v, Span<ushort> d, int stride)
        {
            d = d[..(3 * stride + 4)];
            v.GetLower().GetLower().CopyTo(d);
            v.GetLower().GetUpper().CopyTo(d[stride..]);
            v.GetUpper().GetLower().CopyTo(d[(2 * stride)..]);
            v.GetUpper().GetUpper().CopyTo(d[(3 * stride)..]);
        }
    }

    /// <summary>Distance of the two taps of a direction (offset by 2) in rows of a given stride.</summary>
    private static int Tap(int direction, int k, int stride)
    {
        // The table is made for rows of 12.
        int v = Av1Tables.CdefDirections[direction * 2 + k], dy = (v + 38) / 12 - 3, dx = v - 12 * dy;
        return dy * stride + dx;
    }

    private static void Filter<TRows>(ushort[] source, ushort[] target, int at, int stride, int h, int primary, int secondary, int direction,
        int damping, int extra) where TRows : struct, IRows
    {
        int reach = 2 * stride + 2, rows = TRows.Count;
        int p0 = Tap(direction + 2, 0, stride), p1 = Tap(direction + 2, 1, stride);
        int s0 = Tap(direction + 4, 0, stride), s1 = Tap(direction + 4, 1, stride), t0 = Tap(direction, 0, stride), t1 = Tap(direction, 1, stride);
        Vector256<ushort> strengthP = Vector256.Create((ushort)primary), strengthS = Vector256.Create((ushort)secondary);
        int shiftP = primary == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)primary));
        int shiftS = secondary == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)secondary));
        bool odd = (primary >> extra & 1) != 0;
        for (int y = 0; y < h; y += rows)
        {
            ReadOnlySpan<ushort> s = source.AsSpan(at + y * stride - reach, 2 * reach + rows * stride + 8);
            Vector256<ushort> x = TRows.Load(s[reach..], stride), low = x, high = x;
            Vector256<short> sum = default;
            if (primary != 0)
            {
                Vector256<ushort> a = TRows.Load(s[(reach + p0)..], stride), b = TRows.Load(s[(reach - p0)..], stride);
                Vector256<ushort> c = TRows.Load(s[(reach + p1)..], stride), d = TRows.Load(s[(reach - p1)..], stride);
                Vector256<short> near = Constrain(a, x, strengthP, shiftP) + Constrain(b, x, strengthP, shiftP);
                Vector256<short> far = Constrain(c, x, strengthP, shiftP) + Constrain(d, x, strengthP, shiftP);
                // Weights 4 and 2, or 3 and 3.
                sum = odd ? near + far + ((near + far) << 1) : (near << 2) + (far << 1);
                if (secondary != 0)
                {
                    low = Vector256.Min(Vector256.Min(Vector256.Min(low, a), Vector256.Min(b, c)), d);
                    high = Max(Max(Max(high, a), Max(b, c)), d);
                }
            }
            if (secondary != 0)
            {
                Vector256<ushort> a = TRows.Load(s[(reach + s0)..], stride), b = TRows.Load(s[(reach - s0)..], stride);
                Vector256<ushort> c = TRows.Load(s[(reach + t0)..], stride), d = TRows.Load(s[(reach - t0)..], stride);
                Vector256<short> near = Constrain(a, x, strengthS, shiftS) + Constrain(b, x, strengthS, shiftS)
                    + Constrain(c, x, strengthS, shiftS) + Constrain(d, x, strengthS, shiftS);
                if (primary != 0)
                {
                    low = Vector256.Min(Vector256.Min(Vector256.Min(low, a), Vector256.Min(b, c)), d);
                    high = Max(Max(Max(high, a), Max(b, c)), d);
                }
                a = TRows.Load(s[(reach + s1)..], stride);
                b = TRows.Load(s[(reach - s1)..], stride);
                c = TRows.Load(s[(reach + t1)..], stride);
                d = TRows.Load(s[(reach - t1)..], stride);
                sum += (near << 1) + Constrain(a, x, strengthS, shiftS) + Constrain(b, x, strengthS, shiftS)
                    + Constrain(c, x, strengthS, shiftS) + Constrain(d, x, strengthS, shiftS);
                if (primary != 0)
                {
                    low = Vector256.Min(Vector256.Min(Vector256.Min(low, a), Vector256.Min(b, c)), d);
                    high = Max(Max(Max(high, a), Max(b, c)), d);
                }
            }
            Vector256<ushort> r = x + ((sum + (sum >> 15) + Vector256.Create((short)8)) >> 4).AsUInt16();
            if (primary != 0 && secondary != 0) r = Vector256.Min(Max(r, low), high);
            TRows.Store(r, target.AsSpan(at + y * stride), stride);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Max(Vector256<ushort> a, Vector256<ushort> b) => Vector256.Max(a.AsInt16(), b.AsInt16()).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Constrain(Vector256<ushort> p, Vector256<ushort> x, Vector256<ushort> strength, int shift)
    {
        Vector256<ushort> d = Vector256.Max(p, x) - Vector256.Min(p, x);
        Vector256<short> sign = Vector256.LessThan(p, x).AsInt16();
        Vector256<short> m = Vector256.Min(d, Vector256.SubtractSaturate(strength, d >>> shift)).AsInt16();
        return (m ^ sign) - sign;
    }

    /// <summary>The direction of an 8x8 block, and how much stronger it is than the one across.</summary>
    private static int Direction(ReadOnlySpan<ushort> s, int stride, int extra, out int variance)
    {
        Vector128<short> bias = Vector128.Create((short)128);
        s = s[..(7 * stride + 8)];
        Vector128<short> r0 = (Vector128.Create(s) >>> extra).AsInt16() - bias, r1 = (Vector128.Create(s[stride..]) >>> extra).AsInt16() - bias;
        Vector128<short> r2 = (Vector128.Create(s[(2 * stride)..]) >>> extra).AsInt16() - bias, r3 = (Vector128.Create(s[(3 * stride)..]) >>> extra).AsInt16() - bias;
        Vector128<short> r4 = (Vector128.Create(s[(4 * stride)..]) >>> extra).AsInt16() - bias, r5 = (Vector128.Create(s[(5 * stride)..]) >>> extra).AsInt16() - bias;
        Vector128<short> r6 = (Vector128.Create(s[(6 * stride)..]) >>> extra).AsInt16() - bias, r7 = (Vector128.Create(s[(7 * stride)..]) >>> extra).AsInt16() - bias;

        Span<int> cost = stackalloc int[8];
        (cost[0], cost[1], cost[7]) = Diagonals(r0, r1, r2, r3, r4, r5, r6, r7);
        (cost[4], cost[3], cost[5]) = Diagonals(r7, r6, r5, r4, r3, r2, r1, r0);
        Vector128<short> columns = r0 + r1 + r2 + r3 + r4 + r5 + r6 + r7;
        cost[6] = Vector128.Sum(Av1Vectors.MultiplyAddPairs(columns, columns)) * 105;
        Vector128<short> h = PairSums(PairSums(PairSums(r0, r1), PairSums(r2, r3)), PairSums(PairSums(r4, r5), PairSums(r6, r7)));
        cost[2] = Vector128.Sum(Av1Vectors.MultiplyAddPairs(h, h)) * 105;

        int best = 0;
        for (int i = 1; i < 8; i++)
            if (cost[i] > cost[best]) best = i;
        variance = (cost[best] - cost[best ^ 4]) >> 10;
        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PairSums(Vector128<short> a, Vector128<short> b)
    {
        if (Ssse3.IsSupported) return Ssse3.HorizontalAdd(a, b);
        Vector128<short> one = Vector128<short>.One;
        return Vector128.Narrow(Av1Vectors.MultiplyAddPairs(a, one), Av1Vectors.MultiplyAddPairs(b, one));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Up(Vector128<short> v, [System.Diagnostics.CodeAnalysis.ConstantExpected] byte bytes) => Sse2.IsSupported
        ? Sse2.ShiftLeftLogical128BitLane(v, bytes) : ShiftUp(v, bytes / 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Down(Vector128<short> v, [System.Diagnostics.CodeAnalysis.ConstantExpected] byte bytes) => Sse2.IsSupported
        ? Sse2.ShiftRightLogical128BitLane(v, bytes) : ShiftUp(v, -bytes / 2);

    private static Vector128<short> ShiftUp(Vector128<short> v, int lanes)
    {
        Vector128<short> r = default;
        for (int i = 0; i < 8; i++)
            if (i - lanes is >= 0 and < 8) r = r.WithElement(i, v.GetElement(i - lanes));
        return r;
    }

    /// <summary>Costs of the direction at 45 degrees and its two neighbours, for rows from the top or from the bottom.</summary>
    private static (int, int, int) Diagonals(Vector128<short> r0, Vector128<short> r1, Vector128<short> r2, Vector128<short> r3,
        Vector128<short> r4, Vector128<short> r5, Vector128<short> r6, Vector128<short> r7)
    {
        Vector128<short> low = r0 + Up(r1, 2) + Up(r2, 4) + Up(r3, 6) + Up(r4, 8) + Up(r5, 10) + Up(r6, 12) + Up(r7, 14);
        Vector128<short> high = Down(r1, 14) + Down(r2, 12) + Down(r3, 10) + Down(r4, 8) + Down(r5, 6) + Down(r6, 4) + Down(r7, 2);
        int diagonal = Weigh(low, high, Vector256.Create(840, 420, 280, 210, 168, 140, 120, 105), Vector256.Create(120, 140, 168, 210, 280, 420, 840, 0));

        Vector256<int> weightLow = Vector256.Create(420, 210, 140, 105, 105, 105, 105, 105), weightHigh = Vector256.Create(140, 210, 420, 0, 0, 0, 0, 0);
        Vector128<short> p0 = r0 + r1, p1 = r2 + r3, p2 = r4 + r5, p3 = r6 + r7;
        int steep = Weigh(p0 + Up(p1, 2) + Up(p2, 4) + Up(p3, 6), Down(p1, 14) + Down(p2, 12) + Down(p3, 10), weightLow, weightHigh);

        Vector128<short> h01 = PairSums(r0, r1), h23 = PairSums(r2, r3), h45 = PairSums(r4, r5), h67 = PairSums(r6, r7);
        Vector128<short> q0 = First(h01), q1 = Second(h01), q2 = First(h23), q3 = Second(h23), q4 = First(h45), q5 = Second(h45),
            q6 = First(h67), q7 = Second(h67);
        low = q0 + Up(q1, 2) + Up(q2, 4) + Up(q3, 6) + Up(q4, 8) + Up(q5, 10) + Up(q6, 12) + Up(q7, 14);
        high = Down(q5, 6) + Down(q6, 4) + Down(q7, 2);
        return (diagonal, Weigh(low, high, weightLow, weightHigh), steep);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> First(Vector128<short> v) => Vector128.Create(v.GetLower(), Vector64<short>.Zero);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Second(Vector128<short> v) => Vector128.Create(v.GetUpper(), Vector64<short>.Zero);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Weigh(Vector128<short> low, Vector128<short> high, Vector256<int> weightLow, Vector256<int> weightHigh)
        {
            Vector256<int> l = Widen(low), h = Widen(high);
            return Vector256.Sum(l * l * weightLow + h * h * weightHigh);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Widen(Vector128<short> v) => Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v)
            : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));
    }
}
