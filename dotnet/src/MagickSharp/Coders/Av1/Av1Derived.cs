// Tables of the AV1 standard that follow from a rule, after dav1d's scan.c, qm.c and intra_edge.c (BSD 2-Clause),
// see licenses/dav1d.txt.

namespace MagickSharp.Coders.Av1;

/// <summary>Block sizes in the order of the tables.</summary>
internal static class BlockSize
{
    internal const int B128x128 = 0, B128x64 = 1, B64x128 = 2, B64x64 = 3, B64x32 = 4, B64x16 = 5, B32x64 = 6, B32x32 = 7,
        B32x16 = 8, B32x8 = 9, B16x64 = 10, B16x32 = 11, B16x16 = 12, B16x8 = 13, B16x4 = 14, B8x32 = 15, B8x16 = 16,
        B8x8 = 17, B8x4 = 18, B4x16 = 19, B4x8 = 20, B4x4 = 21, Count = 22;
}

/// <summary>Transform sizes: squares, then width x height.</summary>
internal static class TxSize
{
    internal const int T4x4 = 0, T8x8 = 1, T16x16 = 2, T32x32 = 3, T64x64 = 4, T4x8 = 5, T8x4 = 6, T8x16 = 7, T16x8 = 8,
        T16x32 = 9, T32x16 = 10, T32x64 = 11, T64x32 = 12, T4x16 = 13, T16x4 = 14, T8x32 = 15, T32x8 = 16, T16x64 = 17,
        T64x16 = 18, Count = 19;
}

/// <summary>Transform types; the first name is the vertical transform.</summary>
internal static class TxType
{
    internal const int DctDct = 0, AdstDct = 1, DctAdst = 2, AdstAdst = 3, FlipAdstDct = 4, DctFlipAdst = 5,
        FlipAdstFlipAdst = 6, AdstFlipAdst = 7, FlipAdstAdst = 8, Identity = 9, VDct = 10, HDct = 11, VAdst = 12, HAdst = 13,
        VFlipAdst = 14, HFlipAdst = 15, WalshHadamard = 16, Count = 17;
}

/// <summary>Prediction modes as coded. Chroma knows <see cref="FromLuma"/>, luma <see cref="Filter"/>.</summary>
internal static class PredictionMode
{
    internal const int Dc = 0, Vertical = 1, Horizontal = 2, DownLeft = 3, DownRight = 4, VerticalRight = 5, HorizontalDown = 6,
        HorizontalUp = 7, VerticalLeft = 8, Smooth = 9, SmoothV = 10, SmoothH = 11, Paeth = 12, FromLuma = 13, Filter = 13;
}

/// <summary>Which pixels beyond the corner of a block are already decoded.</summary>
internal static class EdgeFlags
{
    internal const int Top444 = 1, Top422 = 2, Top420 = 4, Left444 = 8, Left422 = 16, Left420 = 32;
    internal const int Top = 7, Left = 56, All = 63;
}

internal static partial class Av1Tables
{
    /// <summary>
    /// Coefficient order per transform size. A position is x * height + y with both limited to 32: the coefficients of a
    /// column are neighbours, which suits a row transform that works on several rows at once.
    /// </summary>
    internal static readonly ushort[][] Scans = BuildScans();

    /// <summary>[transform size][position]: offset of the context of a coefficient in a two-dimensional transform.</summary>
    internal static readonly byte[][] LoOffsets = BuildLoOffsets();

    /// <summary>[level * 2 + chroma][transform size], in the order of the coefficients.</summary>
    internal static readonly byte[][][] QuantizerMatrices = BuildQuantizerMatrices();

    /// <summary>
    /// Edge availability of the nodes of the partition tree. Nodes of level l (0 for 128x128) start at NodeStart(l);
    /// child n of node i of a level is node 4 i + n of the next. Five flags: whole, top half, bottom half, left half,
    /// right half; then the second quarter of a horizontal and of a vertical split in four, then for 8x8 the 4x4 blocks 1..3.
    /// </summary>
    internal static readonly byte[][] Edges128 = BuildEdges(0), Edges64 = BuildEdges(1);

    internal const int EdgeStride = 10;

    /// <summary>Transform size from the logarithms of its sides in 4x4 units, [w * 5 + h].</summary>
    internal static readonly byte[] TransformFromLog2 = BuildTransformFromLog2();

    /// <summary>Blocks that can predict chroma from luma, one bit per block size.</summary>
    internal const uint CflAllowed = 1u << BlockSize.B32x32 | 1u << BlockSize.B32x16 | 1u << BlockSize.B32x8 |
        1u << BlockSize.B16x32 | 1u << BlockSize.B16x16 | 1u << BlockSize.B16x8 | 1u << BlockSize.B16x4 |
        1u << BlockSize.B8x32 | 1u << BlockSize.B8x16 | 1u << BlockSize.B8x8 | 1u << BlockSize.B8x4 |
        1u << BlockSize.B4x16 | 1u << BlockSize.B4x8 | 1u << BlockSize.B4x4;

    private static ushort[][] BuildScans()
    {
        var scans = new ushort[TxSize.Count][];
        for (int t = 0; t < scans.Length; t++)
        {
            int w = Math.Min(TransformInfo[t * 8] * 4, 32), h = Math.Min(TransformInfo[t * 8 + 1] * 4, 32);
            var scan = scans[t] = new ushort[w * h];
            int n = 0;
            for (int d = 0; d < w + h - 1; d++)
            {
                // Squares alternate the direction; others always start at the longer side.
                bool fromLeft = w == h ? (d & 1) == 0 : w > h;
                int first = Math.Max(0, d - h + 1), last = Math.Min(d, w - 1);
                for (int k = 0; k <= last - first; k++)
                {
                    int x = fromLeft ? first + k : last - k;
                    scan[n++] = (ushort)(x * h + d - x);
                }
            }
        }
        return scans;
    }

    private static byte[][] BuildLoOffsets()
    {
        var all = new byte[TxSize.Count][];
        for (int t = 0; t < all.Length; t++)
        {
            int w = Math.Min(TransformInfo[t * 8] * 4, 32), h = Math.Min(TransformInfo[t * 8 + 1] * 4, 32);
            int kind = TransformInfo[t * 8] == TransformInfo[t * 8 + 1] ? 0 : TransformInfo[t * 8] > TransformInfo[t * 8 + 1] ? 1 : 2;
            all[t] = new byte[w * h];
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    all[t][x * h + y] = LoContextOffsets[kind * 25 + Math.Min(y, 4) * 5 + Math.Min(x, 4)];
        }
        return all;
    }

    private static byte[] BuildTransformFromLog2()
    {
        var table = new byte[25];
        for (int t = 0; t < TxSize.Count; t++) table[TransformInfo[t * 8 + 2] * 5 + TransformInfo[t * 8 + 3]] = (byte)t;
        return table;
    }

    private static byte[][][] BuildQuantizerMatrices()
    {
        var result = new byte[30][][];
        for (int i = 0; i < 30; i++)
        {
            ReadOnlySpan<byte> wide = QuantizerMatrix32x16.Slice(i * 512, 512);
            ReadOnlySpan<byte> triangle = QuantizerMatrix32x32Triangle.Slice(i * 528, 528);
            var square = new byte[1024];
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                {
                    int a = Math.Max(x, y), b = Math.Min(x, y);
                    square[y * 32 + x] = triangle[a * (a + 1) / 2 + b];
                }
            byte[] q32x16 = wide.ToArray();
            byte[] q8x4 = Subsample(wide, 33, 16, 4, 4), q16x4 = Subsample(wide, 32, 16, 2, 4);
            byte[] q16x8 = Subsample(wide, 0, 16, 2, 2), q32x8 = Subsample(wide, 0, 16, 1, 2);
            byte[] q16x32 = Transpose(q32x16, 32, 16);
            var m = result[i] = new byte[TxSize.Count][];
            m[TxSize.T4x4] = Subsample(square, 99, 32, 8, 8);
            m[TxSize.T8x8] = Subsample(square, 33, 32, 4, 4);
            m[TxSize.T16x16] = Subsample(square, 0, 32, 2, 2);
            m[TxSize.T32x32] = m[TxSize.T64x64] = m[TxSize.T64x32] = m[TxSize.T32x64] = square;
            // The stored tables are transposed, like the coefficients.
            m[TxSize.T4x8] = q8x4;
            m[TxSize.T8x4] = Transpose(q8x4, 8, 4);
            m[TxSize.T4x16] = q16x4;
            m[TxSize.T16x4] = Transpose(q16x4, 16, 4);
            m[TxSize.T8x16] = q16x8;
            m[TxSize.T16x8] = Transpose(q16x8, 16, 8);
            m[TxSize.T8x32] = q32x8;
            m[TxSize.T32x8] = Transpose(q32x8, 32, 8);
            m[TxSize.T16x32] = m[TxSize.T16x64] = q32x16;
            m[TxSize.T32x16] = m[TxSize.T64x16] = q16x32;
        }
        return result;
    }

    private static byte[] Subsample(ReadOnlySpan<byte> source, int start, int height, int stepX, int stepY)
    {
        var result = new byte[(32 / stepX) * (height / stepY)];
        int n = 0;
        for (int y = 0; y < height; y += stepY)
            for (int x = 0; x < 32; x += stepX) result[n++] = source[start + y * 32 + x];
        return result;
    }

    private static byte[] Transpose(byte[] source, int w, int h)
    {
        var result = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) result[x * h + y] = source[y * w + x];
        return result;
    }

    private static byte[][] BuildEdges(int root)
    {
        var levels = new byte[5][];
        for (int l = root; l < 5; l++) levels[l] = new byte[(1 << (2 * (l - root))) * EdgeStride];
        FillEdges(levels, root, 0, true, false);
        return levels;
    }

    private static void FillEdges(byte[][] levels, int level, int node, bool topRight, bool leftBottom)
    {
        int flags = (topRight ? EdgeFlags.Top : 0) | (leftBottom ? EdgeFlags.Left : 0);
        Span<byte> e = levels[level].AsSpan(node * EdgeStride, EdgeStride);
        e[0] = (byte)flags;
        e[1] = (byte)(flags | EdgeFlags.Left);
        e[3] = (byte)(flags | EdgeFlags.Top);
        if (level == 4)
        {
            e[2] = (byte)(flags & (EdgeFlags.Left | EdgeFlags.Top420));
            e[4] = (byte)(flags & (EdgeFlags.Top | EdgeFlags.Left420 | EdgeFlags.Left422));
            e[7] = (byte)(flags & EdgeFlags.Top | EdgeFlags.Left422);
            e[8] = (byte)(flags | EdgeFlags.Top444);
            e[9] = (byte)(flags & (EdgeFlags.Top420 | EdgeFlags.Left420 | EdgeFlags.Left422));
            return;
        }
        e[2] = (byte)(flags & EdgeFlags.Left);
        e[4] = (byte)(flags & EdgeFlags.Top);
        e[5] = EdgeFlags.Left;
        e[6] = EdgeFlags.Top;
        if (level == 3)
        {
            e[5] |= (byte)(flags & EdgeFlags.Top420);
            e[6] |= (byte)(flags & (EdgeFlags.Left420 | EdgeFlags.Left422));
        }
        for (int n = 0; n < 4; n++)
            FillEdges(levels, level + 1, node * 4 + n, !(n == 3 || (n == 1 && !topRight)), n == 0 || (n == 2 && leftBottom));
    }
}
