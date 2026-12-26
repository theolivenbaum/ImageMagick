using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Hevc;

/// <summary>Sample adaptive offset (H.265 clause 8.7.3).</summary>
internal static class SampleAdaptiveOffset
{
    // A CTB of up to 64x64 with a border of one sample, and slack for whole vectors.
    private const int BlockStride = 96, BlockLength = BlockStride * 66;

    public static void Run(HevcPicture picture, long cost)
    {
        // Each CTB row changes samples that its neighbours compare with, so these lines are kept: for each row the first
        // and the last one, of all components.
        int lumaWidth = picture.Stride(0), lineLength = lumaWidth + 2 * picture.Stride(1), rows = picture.HeightInCtbs;
        ushort[] lines = ArrayPool<ushort>.Shared.Rent(2 * rows * lineLength);
        try
        {
            for (int row = 0; row < rows; row++)
                for (int c = 0, offset = 0; c < picture.Components; offset += picture.Stride(c), c++)
                {
                    int shift = picture.CtbLog2 - (c == 0 ? 0 : picture.ShiftY), stride = picture.Stride(c), width = picture.PlaneWidth(c);
                    int top = row << shift, bottom = Math.Min(row + 1 << shift, picture.PlaneHeight(c)) - 1;
                    picture.Plane(c).AsSpan(top * stride, width).CopyTo(lines.AsSpan(2 * row * lineLength + offset));
                    picture.Plane(c).AsSpan(bottom * stride, width).CopyTo(lines.AsSpan((2 * row + 1) * lineLength + offset));
                }
            RowParallel.ForRange(rows, cost, (from, to) =>
            {
                ushort[] block = ArrayPool<ushort>.Shared.Rent(BlockLength);
                try
                {
                    for (int row = from; row < to; row++)
                        for (int c = 0, offset = 0; c < picture.Components; offset += picture.Stride(c), c++)
                            Row(picture, row, c, lines.AsSpan(offset), lineLength, block);
                }
                finally { ArrayPool<ushort>.Shared.Return(block); }
            });
        }
        finally { ArrayPool<ushort>.Shared.Return(lines); }
    }

    private static void Row(HevcPicture p, int row, int c, ReadOnlySpan<ushort> lines, int lineLength, ushort[] block)
    {
        int shiftX = p.CtbLog2 - (c == 0 ? 0 : p.ShiftX), shiftY = p.CtbLog2 - (c == 0 ? 0 : p.ShiftY), stride = p.Stride(c);
        int planeWidth = p.PlaneWidth(c), y0 = row << shiftY, height = Math.Min(1 << shiftY, p.PlaneHeight(c) - y0);
        ushort[] plane = p.Plane(c);
        Span<ushort> lastColumn = stackalloc ushort[64];
        bool previousChanged = false;
        for (int column = 0; column < p.WidthInCtbs; column++)
        {
            int address = row * p.WidthInCtbs + column, x0 = column << shiftX, width = Math.Min(1 << shiftX, planeWidth - x0);
            ref SaoComponent sao = ref p.Sao[address][c];
            SliceHeader slice = p.Slices[address]!;
            if (sao.Type == 0 || !(c == 0 ? slice.SaoLuma : slice.SaoChroma))
            {
                previousChanged = false;
                continue;
            }

            // The samples before this filter, with those around: block[(y + 1) * BlockStride + x + 1].
            for (int y = 0; y < height; y++) Copy(plane, (y0 + y) * stride + x0 - 1, block.AsSpan((y + 1) * BlockStride), x0 > 0, width, x0 + width < planeWidth);
            if (previousChanged) for (int y = 0; y < height; y++) block[(y + 1) * BlockStride] = lastColumn[y];
            if (sao.Type == 2)
            {
                if (row > 0) CopyLine(lines[((2 * row - 1) * lineLength)..], x0, block, width, planeWidth);
                if (row + 1 < p.HeightInCtbs) CopyLine(lines[((2 * row + 2) * lineLength)..], x0, block.AsSpan((height + 1) * BlockStride), width, planeWidth);
            }
            for (int y = 0; y < height; y++) lastColumn[y] = block[(y + 1) * BlockStride + width];
            previousChanged = true;

            Span<ushort> target = plane.AsSpan(y0 * stride + x0);
            if (sao.Type == 1) Band(block, target, stride, width, height, sao, p.Depth(c));
            else Edge(p, address, row, column, block, target, stride, width, height, sao, p.Depth(c));
            if (p.HasUnfiltered) Restore(p, c, row, column, block, target, stride, width, height);
        }
    }

    private static void Copy(ushort[] plane, int from, Span<ushort> to, bool left, int width, bool right)
        => plane.AsSpan(from + (left ? 0 : 1), width + (left ? 1 : 0) + (right ? 1 : 0)).CopyTo(to[(left ? 0 : 1)..]);

    private static void CopyLine(ReadOnlySpan<ushort> line, int x0, Span<ushort> to, int width, int planeWidth)
    {
        int first = Math.Max(x0 - 1, 0), end = Math.Min(x0 + width + 1, planeWidth);
        line[first..end].CopyTo(to[(first - x0 + 1)..]);
    }

    /// <summary>Lanes of the offset whose number is in <paramref name="index"/>, 0 for other numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pick(Vector256<short> index, Vector256<short> n0, Vector256<short> n1, Vector256<short> n2, Vector256<short> n3, in SaoComponent sao)
        => Vector256.Equals(index, n0) & Vector256.Create(sao.Offset1) | Vector256.Equals(index, n1) & Vector256.Create(sao.Offset2)
            | Vector256.Equals(index, n2) & Vector256.Create(sao.Offset3) | Vector256.Equals(index, n3) & Vector256.Create(sao.Offset4);

    private static void Band(ReadOnlySpan<ushort> block, Span<ushort> target, int stride, int width, int height, in SaoComponent sao, int depth)
    {
        Vector256<short> max = Vector256.Create((short)((1 << depth) - 1)), position = Vector256.Create((short)sao.Position), mask = Vector256.Create((short)31);
        Vector256<short> n0 = Vector256<short>.Zero, n1 = Vector256<short>.One, n2 = n1 + n1, n3 = n2 + n1;
        Span<ushort> tail = stackalloc ushort[16];
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<ushort> source = block.Slice((y + 1) * BlockStride + 1, 64 + 16);
            Span<ushort> row = target.Slice(y * stride, width);
            for (int x = 0; x < width; x += 16)
            {
                Vector256<short> v = Vector256.Create(source.Slice(x, 16)).AsInt16();
                Vector256<short> r = v + Pick((v >> depth - 5) - position & mask, n0, n1, n2, n3, sao);
                Store(Vector256.Min(Vector256.Max(r, n0), max).AsUInt16(), row, x, tail);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<ushort> v, Span<ushort> row, int x, Span<ushort> tail)
    {
        if (row.Length - x >= 16)
        {
            v.CopyTo(row[x..]);
            return;
        }
        v.CopyTo(tail);
        tail[..(row.Length - x)].CopyTo(row[x..]);
    }

    private static void Edge(HevcPicture p, int address, int rowIndex, int column, ReadOnlySpan<ushort> block, Span<ushort> target, int stride, int width, int height, in SaoComponent sao, int depth)
    {
        // Neighbours are at -delta and +delta; the first of them is above except for class 0 (table 8-13).
        int delta = sao.Position switch { 0 => 1, 1 => BlockStride, 2 => BlockStride + 1, _ => BlockStride - 1 };
        int dx = sao.Position switch { 0 or 2 => 1, 1 => 0, _ => -1 }, dy = sao.Position == 0 ? 0 : 1;
        Vector256<short> max = Vector256.Create((short)((1 << depth) - 1)), zero = Vector256<short>.Zero, one = Vector256<short>.One, two = one + one;
        Span<ushort> tail = stackalloc ushort[16];

        // Which CTBs around may be looked at, by (y + 1) * 3 + x + 1.
        Span<bool> allowed = stackalloc bool[9];
        for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                int cx = column + i, cy = rowIndex + j;
                allowed[(j + 1) * 3 + i + 1] = cx >= 0 && cy >= 0 && cx < p.WidthInCtbs && cy < p.HeightInCtbs
                    && (i == 0 && j == 0 || p.SaoAcross(address, address + j * p.WidthInCtbs + i));
            }

        for (int y = 0; y < height; y++)
        {
            int at = (y + 1) * BlockStride + 1, up = dy != 0 && y == 0 ? 0 : 3, down = dy != 0 && y == height - 1 ? 6 : 3;
            Span<ushort> row = target.Slice(y * stride, width);
            if (!allowed[up + 1] || !allowed[down + 1])
            {
                // Only the ends of the line can have both neighbours, in CTBs at the corners; a corner never comes without
                // one of the two next to it being the current or a disallowed one, except with tiles or slices.
                Ends(block, row, at, delta, dx, allowed, up, down, sao, depth, false);
                continue;
            }
            ReadOnlySpan<ushort> source = block.Slice(at, 80), a = block.Slice(at - delta, 80), b = block.Slice(at + delta, 80);
            for (int x = 0; x < width; x += 16)
            {
                Vector256<short> v = Vector256.Create(source.Slice(x, 16)).AsInt16(), va = Vector256.Create(a.Slice(x, 16)).AsInt16(), vb = Vector256.Create(b.Slice(x, 16)).AsInt16();
                // Masks are -1: the sum is sign(v - a) + sign(v - b).
                Vector256<short> index = Vector256.LessThan(v, va) - Vector256.GreaterThan(v, va) + Vector256.LessThan(v, vb) - Vector256.GreaterThan(v, vb);
                Vector256<short> r = v + Pick(index, -two, -one, one, two, sao);
                Store(Vector256.Min(Vector256.Max(r, zero), max).AsUInt16(), row, x, tail);
            }
            Ends(block, row, at, delta, dx, allowed, up, down, sao, depth, true);
        }
    }

    /// <summary>First and last sample of a line, whose neighbours may be in other CTBs than those of the samples between.</summary>
    private static void Ends(ReadOnlySpan<ushort> block, Span<ushort> row, int at, int delta, int dx, ReadOnlySpan<bool> allowed, int up, int down, in SaoComponent sao, int depth, bool done)
    {
        int last = row.Length - 1;
        // The neighbour at -delta is dx to the left, the other one dx to the right.
        for (int end = 0; end < 2; end++)
        {
            int x = end == 0 ? 0 : last;
            int first = x - dx, second = x + dx;
            bool ok = allowed[up + (first < 0 ? 0 : first > last ? 2 : 1)] && allowed[down + (second < 0 ? 0 : second > last ? 2 : 1)];
            if (ok == done) continue;
            int v = block[at + x];
            if (ok)
            {
                int index = Math.Sign(v - block[at + x - delta]) + Math.Sign(v - block[at + x + delta]);
                int offset = index switch { -2 => sao.Offset1, -1 => sao.Offset2, 1 => sao.Offset3, 2 => sao.Offset4, _ => 0 };
                v = Math.Clamp(v + offset, 0, (1 << depth) - 1);
            }
            row[x] = (ushort)v;
        }
    }

    /// <summary>Puts blocks back that no loop filter may change.</summary>
    private static void Restore(HevcPicture p, int c, int row, int column, ReadOnlySpan<ushort> block, Span<ushort> target, int stride, int width, int height)
    {
        int blocks = 1 << p.CtbLog2 - 3, w = 8 >> (c == 0 ? 0 : p.ShiftX), h = 8 >> (c == 0 ? 0 : p.ShiftY);
        int at = row * blocks * p.Stride8 + column * blocks;
        for (int j = 0; j * h < height; j++)
            for (int i = 0; i * w < width; i++)
            {
                if (!p.Unfiltered[at + j * p.Stride8 + i]) continue;
                for (int y = j * h; y < (j + 1) * h; y++) block.Slice((y + 1) * BlockStride + 1 + i * w, w).CopyTo(target.Slice(y * stride + i * w, w));
            }
    }
}
