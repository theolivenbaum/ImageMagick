using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Intra sample prediction (H.265 clause 8.4.4.2). The neighbours are held in two arrays that both start with the corner
/// sample, p[-1][-1]: <c>above[1 + x]</c> is p[x][-1] and <c>left[1 + y]</c> is p[-1][y]. Both have slack at the end for
/// whole vectors.
/// </summary>
internal static class IntraPrediction
{
    /// <summary>Length of the arrays of neighbours.</summary>
    public const int BorderLength = 1 + 64 + 32;

    /// <summary>8.4.4.2.3, in place.</summary>
    public static void Smooth(Span<ushort> above, Span<ushort> left, int size, bool strong, int depth)
    {
        int last = size * 2;
        if (strong && size == 32)
        {
            int corner = above[0], right = above[64], bottom = left[64], limit = 1 << depth - 5;
            if (Math.Abs(corner + right - 2 * above[32]) < limit && Math.Abs(corner + bottom - 2 * left[32]) < limit)
            {
                for (int i = 1; i < 64; i++)
                {
                    above[i] = (ushort)((64 - i) * corner + i * right + 32 >> 6);
                    left[i] = (ushort)((64 - i) * corner + i * bottom + 32 >> 6);
                }
                return;
            }
        }
        int newCorner = left[1] + 2 * above[0] + above[1] + 2 >> 2;
        Smooth(above, last);
        Smooth(left, last);
        above[0] = left[0] = (ushort)newCorner;
    }

    private static void Smooth(Span<ushort> line, int last)
    {
        // Entries 1 to last - 1. The sums fit 16 bits up to a depth of 14.
        Span<ushort> filtered = stackalloc ushort[80];
        for (int i = 0; i < last; i += 16)
        {
            Vector256<ushort> a = Vector256.Create(line.Slice(i, 16)), b = Vector256.Create(line.Slice(i + 1, 16)), c = Vector256.Create(line.Slice(i + 2, 16));
            (a + b + b + c + Vector256.Create((ushort)2) >>> 2).CopyTo(filtered.Slice(i, 16));
        }
        filtered[..(last - 1)].CopyTo(line[1..]);
    }

    /// <param name="mode">0 planar, 1 DC, 2 to 34 angular.</param>
    /// <param name="edgeFilter">Luma of less than 32x32: DC, horizontal and vertical prediction smooth the block's edge.</param>
    public static void Predict(Span<ushort> target, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int log2, int mode,
        bool edgeFilter, bool angularEdgeFilter, int depth)
    {
        if (mode == 0) Planar(target, stride, above, left, log2);
        else if (mode == 1) Dc(target, stride, above, left, log2, edgeFilter);
        else Angular(target, stride, above, left, log2, mode, edgeFilter && angularEdgeFilter, depth);
    }

    private static readonly Vector256<int> Ramp = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);

    private static void Planar(Span<ushort> target, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int log2)
    {
        int size = 1 << log2, right = above[size + 1], bottom = left[size + 1];
        if (size == 4)
        {
            for (int y = 0; y < 4; y++)
            {
                Span<ushort> row = target.Slice(y * stride, 4);
                for (int x = 0; x < 4; x++)
                    row[x] = (ushort)((3 - x) * left[1 + y] + (x + 1) * right + (3 - y) * above[1 + x] + (y + 1) * bottom + 4 >> 3);
            }
            return;
        }
        // For each column: the sum is a + y * b with a and b fixed, apart from the term of the left sample.
        Span<int> columns = stackalloc int[32], steps = stackalloc int[32];
        for (int x = 0; x < size; x += 8)
        {
            Vector256<int> top = Vector256.WidenLower(Vector128.Create(above.Slice(1 + x, 8)).ToVector256()).AsInt32();
            Vector256<int> weight = Ramp + Vector256.Create(x);
            ((size - 1) * top + weight * right + Vector256.Create(bottom + size)).CopyTo(columns[x..]);
            (Vector256.Create(bottom) - top).CopyTo(steps[x..]);
        }
        for (int y = 0; y < size; y++)
        {
            Span<ushort> row = target.Slice(y * stride, size);
            Vector256<int> l = Vector256.Create((int)left[1 + y]);
            for (int x = 0; x < size; x += 8)
            {
                Span<int> column = columns.Slice(x, 8);
                Vector256<int> sum = Vector256.Create(column), weight = Vector256.Create(size - x) - Ramp;
                Vector256<int> value = sum + weight * l >> log2 + 1;
                Vector128.Narrow(value.GetLower(), value.GetUpper()).AsUInt16().CopyTo(row.Slice(x, 8));
                (sum + Vector256.Create(steps.Slice(x, 8))).CopyTo(column);
            }
        }
    }

    private static void Dc(Span<ushort> target, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int log2, bool edgeFilter)
    {
        int size = 1 << log2, sum = size;
        foreach (ushort v in above.Slice(1, size)) sum += v;
        foreach (ushort v in left.Slice(1, size)) sum += v;
        int dc = sum >> log2 + 1;
        for (int y = 0; y < size; y++) target.Slice(y * stride, size).Fill((ushort)dc);
        if (!edgeFilter) return;
        target[0] = (ushort)(left[1] + 2 * dc + above[1] + 2 >> 2);
        for (int x = 1; x < size; x++) target[x] = (ushort)(above[1 + x] + 3 * dc + 2 >> 2);
        for (int y = 1; y < size; y++) target[y * stride] = (ushort)(left[1 + y] + 3 * dc + 2 >> 2);
    }

    private static void Angular(Span<ushort> target, int stride, ReadOnlySpan<ushort> above, ReadOnlySpan<ushort> left, int log2, int mode,
        bool edgeFilter, int depth)
    {
        int size = 1 << log2, angle = HevcTables.IntraAngle[mode];
        bool vertical = mode >= 18;
        ReadOnlySpan<ushort> main = vertical ? above : left, side = vertical ? left : above;
        // Reference samples from index -size on, so that ref[i] is reference[32 + i].
        Span<ushort> reference = stackalloc ushort[32 + BorderLength];
        if (angle < 0)
        {
            int lowest = size * angle >> 5;
            main[..(size + 1)].CopyTo(reference[32..]);
            if (lowest < -1)
            {
                int inverse = HevcTables.InverseAngle[mode - 11];
                for (int i = -1; i >= lowest; i--) reference[32 + i] = side[-i * inverse + 128 >> 8];
            }
        }
        else main[..(2 * size + 1)].CopyTo(reference[32..]);

        if (vertical)
        {
            Interpolate(target, stride, reference, size, angle, depth);
            if (angle == 0 && edgeFilter) SmoothEdge(target, stride, above[1], left, size, depth);
            return;
        }
        Span<ushort> transposed = stackalloc ushort[32 * 32];
        if (angle == 0)
        {
            for (int y = 0; y < size; y++) target.Slice(y * stride, size).Fill(left[1 + y]);
            if (!edgeFilter) return;
            int max = (1 << depth) - 1;
            for (int x = 0; x < size; x++) target[x] = (ushort)Math.Clamp(left[1] + (above[1 + x] - above[0] >> 1), 0, max);
            return;
        }
        Interpolate(transposed, size, reference, size, angle, depth);
        Transposition.Transpose(transposed, size, target, stride, size);
    }

    private static void SmoothEdge(Span<ushort> target, int stride, int first, ReadOnlySpan<ushort> left, int size, int depth)
    {
        int max = (1 << depth) - 1;
        for (int y = 0; y < size; y++) target[y * stride] = (ushort)Math.Clamp(first + (left[1 + y] - left[0] >> 1), 0, max);
    }

    /// <summary>8-56 to 8-59 for a vertical direction.</summary>
    private static void Interpolate(Span<ushort> target, int stride, ReadOnlySpan<ushort> reference, int size, int angle, int depth)
    {
        for (int y = 0; y < size; y++)
        {
            int position = (y + 1) * angle, fraction = position & 31;
            ReadOnlySpan<ushort> source = reference[(32 + (position >> 5) + 1)..];
            Span<ushort> row = target.Slice(y * stride, size);
            if (fraction == 0)
            {
                source[..size].CopyTo(row);
                continue;
            }
            if (size == 4)
            {
                for (int x = 0; x < 4; x++) row[x] = (ushort)((32 - fraction) * source[x] + fraction * source[x + 1] + 16 >> 5);
                continue;
            }
            if (depth <= 11)
            {
                // The sum stays below 2^16.
                if (size == 8)
                {
                    Vector128<ushort> v = Vector128.Create(source[..8]) * (ushort)(32 - fraction) + Vector128.Create(source.Slice(1, 8)) * (ushort)fraction;
                    (v + Vector128.Create((ushort)16) >>> 5).CopyTo(row);
                    continue;
                }
                Vector256<ushort> a = Vector256.Create((ushort)(32 - fraction)), b = Vector256.Create((ushort)fraction);
                for (int x = 0; x < size; x += 16)
                    (Vector256.Create(source.Slice(x, 16)) * a + Vector256.Create(source.Slice(x + 1, 16)) * b + Vector256.Create((ushort)16) >>> 5).CopyTo(row.Slice(x, 16));
                continue;
            }
            for (int x = 0; x < size; x += 8)
            {
                Vector256<uint> p = Vector256.WidenLower(Vector128.Create(source.Slice(x, 8)).ToVector256()), q = Vector256.WidenLower(Vector128.Create(source.Slice(x + 1, 8)).ToVector256());
                Vector256<uint> v = p * (uint)(32 - fraction) + q * (uint)fraction + Vector256.Create(16u) >>> 5;
                Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(row.Slice(x, 8));
            }
        }
    }
}
