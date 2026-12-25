// Prediction plus residual of AV1 intra blocks, after dav1d's recon_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Av1;

/// <summary>Turns parsed blocks into pixels. Holds working memory: one per thread.</summary>
internal sealed class Av1Reconstruct
{
    private readonly ushort[] _edges = new ushort[Av1Predict.EdgeLength], _scratch = new ushort[512 + 64 * 64 + 64];
    private readonly short[] _ac = new short[32 * 32];
    private readonly Av1Transform _transform = new();

    /// <summary>Limits of a tile in 4x4 units.</summary>
    internal readonly record struct Tile(int ColumnStart, int ColumnEnd, int RowStart, int RowEnd);

    /// <summary>Reconstructs one superblock of a row that was parsed.</summary>
    internal void Superblock(Av1Frame f, Av1Picture picture, in Tile tile, Av1BlockList list, int index)
    {
        int at = list.Starts[index].Stream;
        ReadOnlySpan<Av1Block> blocks = list.Blocks.AsSpan(list.Starts[index].Block, list.Starts[index + 1].Block - list.Starts[index].Block);
        ReadOnlySpan<uint> stream = list.Stream.AsSpan(0, list.StreamLength);
        foreach (ref readonly Av1Block b in blocks) Block(f, picture, in tile, in b, stream, ref at);
    }

    private void Block(Av1Frame f, Av1Picture picture, in Tile tile, in Av1Block b, ReadOnlySpan<uint> stream, ref int at)
    {
        int sx = f.Sx, sy = f.Sy, bw = Av1Tables.BlockDimensions[b.Size * 4], bh = Av1Tables.BlockDimensions[b.Size * 4 + 1];
        int w4 = Math.Min(bw, f.Width4 - b.X), h4 = Math.Min(bh, f.Height4 - b.Y);
        int cw4 = w4 + sx >> sx, ch4 = h4 + sy >> sy, cbw = bw + sx >> sx, cbh = bh + sy >> sy, depth = picture.BitDepth;
        int cx4 = b.X >> sx, cy4 = b.Y >> sy;
        ushort[] luma = picture.Planes[0];
        int stride = picture.Strides[0], origin = picture.Origins[0] + b.Y * 4 * stride + b.X * 4;

        ReadOnlySpan<uint> colors = stream[at..];
        if (b.PaletteY != 0) at += 8;
        if (b.PaletteUv != 0) at += 16;
        if (b.PaletteY != 0)
        {
            Palette(luma.AsSpan(origin), stride, colors, stream[at..], bw * 4, bh * 4);
            at += bw * bh * 4;
        }
        if (b.PaletteUv != 0)
        {
            for (int p = 1; p < 3; p++)
                Palette(picture.Planes[p].AsSpan(picture.Origins[p] + cy4 * 4 * picture.Strides[p] + cx4 * 4), picture.Strides[p],
                    colors[((b.PaletteY != 0 ? 8 : 0) + (p - 1) * 8)..], stream[at..], cbw * 4, cbh * 4);
            at += cbw * cbh * 4;
        }
        if (b.BlockCopy) Copy(f, picture, in b, bw, bh);

        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(b.Tx * 8, 2), u = Av1Tables.TransformInfo.Slice(b.UvTx * 8, 2);
        int tw = t[0], th = t[1], uw = u[0], uh = u[1];
        var place = new Av1Predict.Place { FilterEdges = f.Sequence.IntraEdgeFilter, BitDepth = depth };
        for (int cy = 0; cy < h4; cy += 16)
            for (int cx = 0; cx < w4; cx += 16)
            {
                int endX = Math.Min(w4, cx + 16), endY = Math.Min(h4, cy + 16);
                if (b.BlockCopy) CopyResidual(luma.AsSpan(origin), stride, in b, stream, ref at, depth, w4, h4, cx, cy);
                else
                {
                    bool chunkTopRight = cx + 16 < w4 || (cy == 0 && (b.Edges & EdgeFlags.Top444) != 0);
                    bool chunkBottomLeft = cx == 0 && (cy + 16 < h4 || (b.Edges & EdgeFlags.Left444) != 0);
                    place.Smooth = b.SmoothY;
                    for (int y = cy; y < endY; y += th)
                        for (int x = cx; x < endX; x += tw)
                        {
                            int to = origin + (y * stride + x) * 4;
                            if (b.PaletteY == 0)
                            {
                                place.HasLeft = b.X + x > tile.ColumnStart;
                                place.HasTop = b.Y + y > tile.RowStart;
                                place.HasTopRight = !((y > cy || !chunkTopRight) && x + tw >= endX);
                                place.HasBottomLeft = !(x > cx || (!chunkBottomLeft && y + th >= endY));
                                place.TileWidth = (tile.ColumnEnd - b.X - x) * 4;
                                place.TileHeight = (tile.RowEnd - b.Y - y) * 4;
                                place.FrameWidth = (f.Width4 - b.X - x) * 4;
                                place.FrameHeight = (f.Height4 - b.Y - y) * 4;
                                Av1Predict.Predict(luma, to, stride, tw * 4, th * 4, b.YMode, b.YAngle, in place, _edges, _scratch);
                            }
                            if (!b.Skip) Residual(luma.AsSpan(to), stride, stream, ref at, depth);
                        }
                }
                if (!b.HasChroma) continue;

                bool cfl = b.UvMode == PredictionMode.FromLuma;
                if (cfl)
                {
                    int right = ((cw4 << sx) + tw - 1 & -tw) >> sx, bottom = ((ch4 << sy) + th - 1 & -th) >> sy;
                    Av1Predict.LumaForChroma(_ac, luma.AsSpan(picture.Origins[0] + (b.Y & ~sy) * 4 * stride + (b.X & ~sx) * 4), stride, cbw * 4, cbh * 4,
                        Math.Min(right, cbw) * 4, Math.Min(bottom, cbh) * 4, sx, sy);
                }
                int cEndX = Math.Min(cw4, cx + 16 >> sx), cEndY = Math.Min(ch4, cy + 16 >> sy);
                int topRight = EdgeFlags.Top420 >> (f.Layout - 1), bottomLeft = EdgeFlags.Left420 >> (f.Layout - 1);
                bool cTopRight = (cx + 16 >> sx) < cw4 || (cy == 0 && (b.Edges & topRight) != 0);
                bool cBottomLeft = cx == 0 && ((cy + 16 >> sy) < ch4 || (b.Edges & bottomLeft) != 0);
                place.Smooth = b.SmoothUv;
                for (int p = 1; p < 3; p++)
                {
                    ushort[] plane = picture.Planes[p];
                    int cStride = picture.Strides[p], cOrigin = picture.Origins[p] + cy4 * 4 * cStride + cx4 * 4, alpha = p == 1 ? b.AlphaU : b.AlphaV;
                    for (int y = cy >> sy; y < cEndY; y += uh)
                        for (int x = cx >> sx; x < cEndX; x += uw)
                        {
                            int to = cOrigin + (y * cStride + x) * 4;
                            if (!b.BlockCopy && b.PaletteUv == 0)
                            {
                                place.HasLeft = cx4 + x > tile.ColumnStart >> sx;
                                place.HasTop = cy4 + y > tile.RowStart >> sy;
                                place.HasTopRight = !((y > cy >> sy || !cTopRight) && x + uw >= cEndX);
                                place.HasBottomLeft = !(x > cx >> sx || (!cBottomLeft && y + uh >= cEndY));
                                place.TileWidth = ((tile.ColumnEnd >> sx) - cx4 - x) * 4;
                                place.TileHeight = ((tile.RowEnd >> sy) - cy4 - y) * 4;
                                place.FrameWidth = ((4 * f.Width4 + sx) >> sx) - (cx4 + x) * 4;
                                place.FrameHeight = ((4 * f.Height4 + sy) >> sy) - (cy4 + y) * 4;
                                if (cfl && alpha != 0)
                                    Av1Predict.ChromaFromLuma(plane.AsSpan(to), cStride, _ac, uw * 4, uh * 4,
                                        Av1Predict.DcValue(plane, to, cStride, uw * 4, uh * 4, in place, _edges), alpha, (1 << depth) - 1);
                                else
                                    Av1Predict.Predict(plane, to, cStride, uw * 4, uh * 4, cfl ? PredictionMode.Dc : b.UvMode, b.UvAngle,
                                        in place, _edges, _scratch);
                            }
                            if (!b.Skip) Residual(plane.AsSpan(to), cStride, stream, ref at, depth);
                        }
                }
            }
    }

    private void Residual(Span<ushort> d, int stride, ReadOnlySpan<uint> stream, ref int at, int depth)
    {
        uint header = stream[at++];
        int count = (int)(header & 0x7FF);
        if (count == 0) return;
        _transform.Add(d, stride, (int)(header >> 16 & 31), (int)(header >> 11 & 31), stream.Slice(at, count), depth);
        at += count;
    }

    /// <summary>Luma residual of a copied block: the transform blocks of a 64x64 chunk have any sizes.</summary>
    private void CopyResidual(Span<ushort> d, int stride, in Av1Block b, ReadOnlySpan<uint> stream, ref int at, int depth, int w4, int h4,
        int cx, int cy)
    {
        if (b.Skip) return;
        int left = CoveredArea(w4, h4, cx, cy);
        while (left > 0)
        {
            uint header = stream[at];
            int x = (int)(header >> 21 & 31), y = (int)(header >> 26 & 31), tx = (int)(header >> 16 & 31);
            int tw = Av1Tables.TransformInfo[tx * 8], th = Av1Tables.TransformInfo[tx * 8 + 1];
            Residual(d[((y * stride + x) * 4)..], stride, stream, ref at, depth);
            left -= Math.Min(tw, w4 - x) * Math.Min(th, h4 - y);
        }

        static int CoveredArea(int w4, int h4, int cx, int cy) => Math.Min(16, w4 - cx) * Math.Min(16, h4 - cy);
    }

    private static void Palette(Span<ushort> d, int stride, ReadOnlySpan<uint> colors, ReadOnlySpan<uint> indices, int w, int h)
    {
        Span<ushort> table = stackalloc ushort[8];
        for (int i = 0; i < 8; i++) table[i] = (ushort)colors[i];
        for (int y = 0; y < h; y++)
        {
            Span<ushort> row = d.Slice(y * stride, w);
            for (; row.Length >= 4; row = row[4..], indices = indices[1..])
            {
                uint v = indices[0];
                (row[0], row[1], row[2], row[3]) = (table[(int)(v & 7)], table[(int)(v >> 8 & 7)], table[(int)(v >> 16 & 7)], table[(int)(v >> 24 & 7)]);
            }
        }
    }

    private static void Copy(Av1Frame f, Av1Picture picture, in Av1Block b, int bw, int bh)
    {
        CopyPlane(picture.Planes[0], picture.Origins[0], picture.Strides[0], b.X * 4, b.Y * 4, bw * 4, bh * 4, b.VectorX, b.VectorY, false, false);
        if (!b.HasChroma) return;
        int sx = f.Sx, sy = f.Sy, w = (bw == sx ? 2 * bw : bw) * 4 >> sx, h = (bh == sy ? 2 * bh : bh) * 4 >> sy;
        for (int p = 1; p < 3; p++)
            CopyPlane(picture.Planes[p], picture.Origins[p], picture.Strides[p], (b.X >> sx) * 4, (b.Y >> sy) * 4, w, h, b.VectorX >> sx, b.VectorY >> sy,
                (b.VectorX & sx) != 0, (b.VectorY & sy) != 0);
    }

    private static void CopyPlane(ushort[] plane, int origin, int stride, int x, int y, int w, int h, int vx, int vy, bool halfX, bool halfY)
    {
        int right = halfX ? 1 : 0, below = halfY ? stride : 0, both = halfX && halfY ? 2 : 1, shift = halfX && halfY ? 2 : 1;
        for (int i = 0; i < h; i++)
        {
            int from = origin + (y + vy + i) * stride + x + vx;
            Span<ushort> d = plane.AsSpan(origin + (y + i) * stride + x, w);
            if (!halfX && !halfY)
            {
                plane.AsSpan(from, w).CopyTo(d);
                continue;
            }
            if (both == 1)
                for (int k = 0; k < w; k++) d[k] = (ushort)((plane[from + k] + plane[from + k + right + below] + 1) >> 1);
            else
                for (int k = 0; k < w; k++)
                    d[k] = (ushort)((plane[from + k] + plane[from + k + 1] + plane[from + k + stride] + plane[from + k + stride + 1] + 2) >> shift);
        }
    }
}
