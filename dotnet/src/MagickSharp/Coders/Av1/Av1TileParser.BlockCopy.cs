// Intra block copy of AV1, after dav1d's decode.c, recon_tmpl.c and refmvs.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Av1;

internal sealed partial class Av1TileParser
{
    /// <summary>Stored for blocks without a motion vector.</summary>
    private const uint NoVector = 0x80008000;

    private void StoreVector(int x, int y, int w4, int h4, uint vector, int size)
    {
        for (int i = y; i < y + h4; i++)
        {
            _frame.Vectors.AsSpan(i * _frame.Stride4 + x, w4).Fill(vector);
            _frame.VectorSizes.AsSpan(i * _frame.Stride4 + x, w4).Fill((byte)size);
        }
    }

    private static uint Pack(int row, int column) => (uint)(ushort)(short)row << 16 | (ushort)(short)column;
    private static int RowOf(uint v) => (short)(v >> 16);
    private static int ColumnOf(uint v) => (short)v;

    private void ParseBlockCopy(ref Av1Block b, int segment)
    {
        Av1Frame f = _frame;
        ReadOnlySpan<byte> d = Av1Tables.BlockDimensions.Slice(b.Size * 4, 4);
        int bw = d[0], bh = d[1], x = b.X, y = b.Y, ax = x - _columnStart, ly = y & 31;
        int w4 = Math.Min(bw, f.Width4 - x), h4 = Math.Min(bh, f.Height4 - y);
        b.BlockCopy = true;

        uint predicted = PredictVector(x, y, b.Size, (b.Edges & EdgeFlags.Top444) != 0);
        int row = RowOf(predicted), column = ColumnOf(predicted), sb = 1 << f.SbLog2;
        if (predicted == 0)
        {
            if (y - f.Sb4 < _rowStart) column = -8 * sb - 2048;
            else row = -8 * sb;
        }
        int joint = Symbol4(Av1Cdf.MvJoint, 3);
        if (joint >= 2) row += ReadVectorPart(0);
        if ((joint & 1) != 0) column += ReadVectorPart(1);

        // Move the source into the part of the tile that is decoded.
        int left = _columnStart * 4, top = _rowStart * 4, right = ((_columnEnd + bw - 1) & ~(bw - 1)) * 4;
        if (b.HasChroma)
        {
            if (bw < 2 && f.Sx != 0) left += 4;
            if (bh < 2 && f.Sy != 0) top += 4;
        }
        int sx = x * 4 + (column >> 3), sy = y * 4 + (row >> 3), w = bw * 4, h = bh * 4;
        if (sx < left) sx = left;
        else if (sx + w > right) sx = right - w;
        sy = Math.Max(sy, top);
        int sbx = x * 4 & -sb, sby = y * 4 & -sb;
        if (sy + h > sby && sx + w > sbx)
        {
            if (sy - top >= sy + h - sby) sy = sby - h;
            else if (sx - left >= sx + w - sbx) sx = sbx - w;
        }
        sy = Math.Min(sy, sby + sb - h);
        if ((sy + h > sby && sx + w > sbx) || sx < left || sy < top)
            throw new MagickException("AV1: block copy from an area that is not decoded");
        (b.VectorX, b.VectorY) = ((short)(sx - x * 4), (short)(sy - y * 4));

        ParseCopyResidual(ref b, segment, x, y, w4, h4);

        StoreVector(x, y, w4, h4, Pack((sy - y * 4) * 8, (sx - x * 4) * 8), b.Size);
        _above.TxIntra.AsSpan(ax, bw).Fill((byte)(d[2] + 1));
        _left.TxIntra.AsSpan(ly, bh).Fill((byte)(d[3] + 1));
        Remember(_above, ax, bw, PredictionMode.Dc, b.Skip, 0, 0, 0);
        Remember(_left, ly, bh, PredictionMode.Dc, b.Skip, 0, 0, 0);
        if (!b.HasChroma) return;
        _above.UvMode.AsSpan(ax >> f.Sx, bw + f.Sx >> f.Sx).Clear();
        _left.UvMode.AsSpan(ly >> f.Sy, bh + f.Sy >> f.Sy).Clear();
    }

    /// <summary>One component of a vector difference; block copies have whole pixels only.</summary>
    private int ReadVectorPart(int part)
    {
        bool negative = Flag(Av1Cdf.MvSign + part * 2);
        int c = Symbol16(Av1Cdf.MvClasses + part * 16, 10), up;
        if (c == 0) up = Flag(Av1Cdf.MvClass0 + part * 2) ? 1 : 0;
        else
        {
            up = 1 << c;
            for (int i = 0; i < c; i++)
                if (Flag(Av1Cdf.MvClassN + part * 20 + i * 2)) up |= 1 << i;
        }
        int d = (up + 1) * 8;
        return negative ? -d : d;
    }

    [InlineArray(8)]
    private struct Eight<T> { private T _first; }

    private struct Candidates
    {
        public int Count;
        public Eight<uint> Vectors;
        public Eight<int> Weights;

        public void Add(uint vector, int weight)
        {
            if (vector == NoVector) return;
            for (int i = 0; i < Count; i++)
                if (Vectors[i] == vector)
                {
                    Weights[i] += weight;
                    return;
                }
            if (Count == 8) return;
            Vectors[Count] = vector;
            Weights[Count++] = weight;
        }

        /// <summary>Stable sort of a range by falling weight.</summary>
        public void Sort(int from, int to)
        {
            for (int i = from + 1; i < to; i++)
                for (int k = i; k > from && Weights[k - 1] < Weights[k]; k--)
                {
                    (Weights[k], Weights[k - 1]) = (Weights[k - 1], Weights[k]);
                    (Vectors[k], Vectors[k - 1]) = (Vectors[k - 1], Vectors[k]);
                }
        }
    }

    /// <summary>The first vector that is not zero among the two most used around the block, else zero.</summary>
    private uint PredictVector(int x, int y, int size, bool topRight)
    {
        Av1Frame f = _frame;
        int stride = f.Stride4, at = y * stride + x;
        uint[] vectors = f.Vectors!;
        ReadOnlySpan<byte> dims = Av1Tables.BlockDimensions;
        int bw = dims[size * 4], bh = dims[size * 4 + 1];
        int w4 = Math.Min(Math.Min(bw, 16), _columnEnd - x), h4 = Math.Min(Math.Min(bh, 16), _rowEnd - y);
        var c = new Candidates();
        const int None = 1 << 20;
        int maxRows = 0, maxColumns = 0, rows = None, columns = None;
        if (y > _rowStart)
        {
            maxRows = Math.Min((y - _rowStart + 1) >> 1, 2 + (bh > 1 ? 1 : 0));
            rows = Scan(ref c, at - stride, 1, 0, bw, w4, maxRows, bw >= 16 ? 4 : 1);
        }
        if (x > _columnStart)
        {
            maxColumns = Math.Min((x - _columnStart + 1) >> 1, 2 + (bw > 1 ? 1 : 0));
            columns = Scan(ref c, at - 1, stride, 1, bh, h4, maxColumns, bh >= 16 ? 4 : 1);
        }
        if (rows != None && topRight && Math.Max(bw, bh) <= 16 && bw + x < _columnEnd) c.Add(vectors[at - stride + bw], 4);
        int nearest = c.Count;
        for (int i = 0; i < nearest; i++) c.Weights[i] += 640;
        if (rows != None && columns != None) c.Add(vectors[at - stride - 1], 4);
        for (int n = 2; n <= 3; n++)
        {
            if (n > rows && n <= maxRows)
                rows += Scan(ref c, ((y - 2 * n + 1) | 1) * stride + (x | 1), 1, 0, bw, w4, 1 + maxRows - n, bw >= 16 ? 4 : 2);
            if (n > columns && n <= maxColumns)
                columns += Scan(ref c, (y | 1) * stride + ((x - n * 2 + 1) | 1), stride, 1, bh, h4, 1 + maxColumns - n, bh >= 16 ? 4 : 2);
        }
        c.Sort(0, nearest);
        c.Sort(nearest, c.Count);
        for (int i = 0; i < Math.Min(c.Count, 2); i++)
        {
            int row = Math.Clamp(RowOf(c.Vectors[i]), -(y + bh + 4) * 32, (f.Height4 - y + 4) * 32);
            int column = Math.Clamp(ColumnOf(c.Vectors[i]), -(x + bw + 4) * 32, (f.Width4 - x + 4) * 32);
            if ((row | column) != 0) return Pack(row, column);
        }
        return 0;
    }

    /// <summary>
    /// Collects the vectors along an edge. <paramref name="axis"/> is 0 for a row, 1 for a column. Returns how many further
    /// rows or columns the neighbour covers as well.
    /// </summary>
    private int Scan(ref Candidates c, int at, int stride, int axis, int length, int visible, int maxLines, int step)
    {
        uint[] vectors = _frame.Vectors!;
        byte[] sizes = _frame.VectorSizes!;
        ReadOnlySpan<byte> dims = Av1Tables.BlockDimensions;
        int first = dims[sizes[at] * 4 + axis], run = Math.Max(step, Math.Min(length, first));
        if (length <= first)
        {
            int weight = length == 1 ? 2 : Math.Max(2, Math.Min(2 * maxLines, dims[sizes[at] * 4 + 1 - axis]));
            c.Add(vectors[at], run * weight);
            return weight >> 1;
        }
        for (int i = 0; ;)
        {
            c.Add(vectors[at + i * stride], run * 2);
            i += run;
            if (i >= visible) return 1;
            run = Math.Max(step, dims[sizes[at + i * stride] * 4 + axis]);
        }
    }

    // Transform tree of a copied block: which nodes of the two levels are split.
    private int _split0, _split1;

    private void ParseCopyResidual(ref Av1Block b, int segment, int x, int y, int w4, int h4)
    {
        Av1Frame f = _frame;
        ReadOnlySpan<byte> d = Av1Tables.BlockDimensions.Slice(b.Size * 4, 4);
        int bw = d[0], bh = d[1], ax = x - _columnStart, ly = y & 31;
        int tx = Av1Tables.MaxTransformForBlock[b.Size * 4];
        b.UvTx = Av1Tables.MaxTransformForBlock[b.Size * 4 + f.Layout];
        _split0 = _split1 = 0;
        if (!b.Skip && (_header.SegmentLossless[segment] || tx == TxSize.T4x4))
        {
            tx = b.UvTx = TxSize.T4x4;
            _above.Tx.AsSpan(ax, bw).Clear();
            _left.Tx.AsSpan(ly, bh).Clear();
        }
        else if (!_header.SwitchableTransform || b.Skip)
        {
            _above.Tx.AsSpan(ax, bw).Fill(d[2]);
            _left.Tx.AsSpan(ly, bh).Fill(d[3]);
        }
        else
        {
            int tw = Av1Tables.TransformInfo[tx * 8], th = Av1Tables.TransformInfo[tx * 8 + 1];
            for (int i = 0; i < bh; i += th)
                for (int k = 0; k < bw; k += tw) ReadSplits(tx, 0, k / tw, i / th, x + k, y + i);
        }
        b.Tx = (byte)tx;
        if (b.Skip)
            ClearLevels(ax, ly, bw, bh, b.HasChroma, ax >> f.Sx, ly >> f.Sy, bw + f.Sx >> f.Sx, bh + f.Sy >> f.Sy);
        else ParseResidual(ref b, segment, x, y, w4, h4, 0);
    }

    private void ReadSplits(int tx, int depth, int nx, int ny, int x, int y)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int lw = t[2], lh = t[3], max = t[5], ax = x - _columnStart, ly = y & 31;
        bool split = false;
        if (depth < 2 && tx > TxSize.T4x4)
        {
            int category = 2 * (4 - max) - depth, context = (_above.Tx[ax] < lw ? 1 : 0) + (_left.Tx[ly] < lh ? 1 : 0);
            split = Flag(Av1Cdf.TxPartition + (category * 3 + context) * 2);
            if (split)
            {
                if (depth == 0) _split0 |= 1 << (ny * 4 + nx);
                else _split1 |= 1 << (ny * 4 + nx);
            }
        }
        if (split && max > 1)
        {
            int sub = t[6], sw = Av1Tables.TransformInfo[sub * 8], sh = Av1Tables.TransformInfo[sub * 8 + 1];
            bool right = lw >= lh && x + sw < _frame.Width4, below = lh >= lw && y + sh < _frame.Height4;
            ReadSplits(sub, depth + 1, nx * 2, ny * 2, x, y);
            if (right) ReadSplits(sub, depth + 1, nx * 2 + 1, ny * 2, x + sw, y);
            if (!below) return;
            ReadSplits(sub, depth + 1, nx * 2, ny * 2 + 1, x, y + sh);
            if (right) ReadSplits(sub, depth + 1, nx * 2 + 1, ny * 2 + 1, x + sw, y + sh);
            return;
        }
        _above.Tx.AsSpan(ax, t[0]).Fill(split ? (byte)0 : (byte)lw);
        _left.Tx.AsSpan(ly, t[1]).Fill(split ? (byte)0 : (byte)lh);
    }
}
