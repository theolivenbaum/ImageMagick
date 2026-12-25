// Film grain synthesis of AV1, after dav1d's filmgrain_tmpl.c and fg_apply_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

namespace MagickSharp.Coders.Av1;

/// <summary>Adds the grain that an encoder took out and described.</summary>
internal static class Av1FilmGrain
{
    private const int GrainWidth = 82, GrainHeight = 73, Block = 32;

    internal static void Apply(Av1Picture picture, Av1FilmGrainParameters g, Av1SequenceHeader s)
    {
        int depth = picture.BitDepth, sx = s.SubsamplingX, sy = s.SubsamplingY;
        var luma = new short[GrainWidth * GrainHeight];
        Generate(luma, null, g, g.Seed, GrainWidth, GrainHeight, g.ArLuma, 0, 0, depth);
        byte[]? lumaScale = g.LumaPoints != 0 || g.ChromaFromLuma ? Scaling(g.Luma, g.LumaPoints, depth) : null;
        var grains = new short[]?[3];
        var scales = new byte[]?[3];
        if (g.LumaPoints != 0) (grains[0], scales[0]) = (luma, lumaScale);
        for (int p = 1; p < picture.PlaneCount; p++)
        {
            if (g.ChromaPoints[p - 1] == 0 && !g.ChromaFromLuma) continue;
            grains[p] = new short[GrainWidth * GrainHeight];
            Generate(grains[p]!, luma, g, g.Seed ^ (p == 2 ? 0x49d8 : 0xb524), sx != 0 ? 44 : GrainWidth, sy != 0 ? 38 : GrainHeight,
                g.ArChroma[p - 1], sx, sy, depth);
            scales[p] = g.ChromaFromLuma ? lumaScale : Scaling(g.Chroma[p - 1], g.ChromaPoints[p - 1], depth);
        }

        int rows = (picture.Height + Block - 1) / Block;
        RowParallel.For(rows, (long)picture.Width * Block * 8, row =>
        {
            // Chroma first: its strength depends on the luma without grain.
            for (int p = picture.PlaneCount - 1; p >= 0; p--)
                if (grains[p] is { } grain) Row(picture, g, p, grain, scales[p]!, row, p != 0 && s.Matrix == 0);
        });
    }

    private static int Random(int bits, ref uint state)
    {
        uint r = state, bit = (r ^ r >> 1 ^ r >> 3 ^ r >> 12) & 1;
        state = r >> 1 | bit << 15;
        return (int)(state >> (16 - bits)) & ((1 << bits) - 1);
    }

    private static int Round(int x, int shift) => (x + (1 << shift >> 1)) >> shift;

    private static void Generate(short[] d, short[]? luma, Av1FilmGrainParameters g, int seed, int w, int h, sbyte[] coefficients, int sx, int sy, int depth)
    {
        uint state = (uint)seed;
        int shift = 12 - depth + g.GrainScaleShift, lag = g.ArLag, center = 128 << (depth - 8);
        ReadOnlySpan<short> gauss = Av1Tables.GaussianSequence;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) d[y * GrainWidth + x] = (short)Round(gauss[Random(11, ref state)], shift);
        int count = 2 * lag * (lag + 1);
        Span<int> offsets = stackalloc int[24];
        for (int i = 0; i < count; i++) offsets[i] = (i / (2 * lag + 1) - lag) * GrainWidth + i % (2 * lag + 1) - lag;
        offsets = offsets[..count];
        for (int y = 3; y < h; y++)
            for (int x = 3; x < w - 3; x++)
            {
                int at = y * GrainWidth + x, sum = 0;
                for (int i = 0; i < offsets.Length; i++) sum += coefficients[i] * d[at + offsets[i]];
                if (luma is not null && g.LumaPoints != 0)
                {
                    int v = 0, from = (((y - 3) << sy) + 3) * GrainWidth + ((x - 3) << sx) + 3;
                    for (int i = 0; i <= sy; i++)
                        for (int j = 0; j <= sx; j++) v += luma[from + i * GrainWidth + j];
                    sum += Round(v, sx + sy) * coefficients[count];
                }
                d[at] = (short)Math.Clamp(d[at] + Round(sum, g.ArShift), -center, center - 1);
            }
    }

    /// <summary>Strength of the grain for each sample value: straight lines between the points.</summary>
    private static byte[] Scaling(byte[] points, int count, int depth)
    {
        int shift = depth - 8, size = 1 << depth;
        var t = new byte[size + 1];
        if (count == 0) return t;
        t.AsSpan(0, points[0] << shift).Fill(points[1]);
        for (int i = 0; i < count - 1; i++)
        {
            int bx = points[i * 2], by = points[i * 2 + 1], dx = points[i * 2 + 2] - bx, dy = points[i * 2 + 3] - by;
            int delta = dy * ((0x10000 + (dx >> 1)) / dx);
            for (int x = 0, d = 0x8000; x < dx; x++, d += delta) t[(bx + x) << shift] = (byte)(by + (d >> 16));
        }
        int last = points[count * 2 - 2] << shift;
        t.AsSpan(last).Fill(points[count * 2 - 1]);
        if (shift == 0) return t;
        int pad = 1 << shift;
        for (int x = points[0] << shift; x < last; x += pad)
        {
            int range = t[x + pad] - t[x];
            for (int n = 1, r = pad >> 1; n < pad; n++)
            {
                r += range;
                t[x + n] = (byte)(t[x] + (r >> shift));
            }
        }
        return t;
    }

    private static uint RowSeed(int seed, int row) => (uint)(seed ^ (row * 37 + 178 & 255) << 8 ^ (row * 173 + 105 & 255));

    private static int Index(int random, int sx, int sy)
        => (3 + (2 >> sy) * (3 + (random & 15))) * GrainWidth + 3 + (2 >> sx) * (3 + (random >> 4));

    private static void Row(Av1Picture picture, Av1FilmGrainParameters g, int p, short[] grain, byte[] scaling, int row, bool identity)
    {
        int sx = p == 0 ? 0 : picture.SubsamplingX, sy = p == 0 ? 0 : picture.SubsamplingY, extra = picture.BitDepth - 8;
        int blockW = Block >> sx, blockH = Block >> sy, width = picture.PlaneWidth(p), top = row * blockH;
        int height = Math.Min(blockH, picture.PlaneHeight(p) - top), center = 128 << extra, most = (1 << picture.BitDepth) - 1;
        int low = g.ClipToRestricted ? 16 << extra : 0, high = g.ClipToRestricted ? (p == 0 || identity ? 235 : 240) << extra : most;
        uint seed = RowSeed(g.Seed, row), seedAbove = RowSeed(g.Seed, row - 1);
        bool above = g.Overlap && row > 0;
        int current = 0, before = 0, currentAbove = 0, beforeAbove = 0;
        Span<int> block = stackalloc int[Block * Block], over = stackalloc int[2 * Block];
        for (int bx = 0; bx < width; bx += blockW)
        {
            int w = Math.Min(blockW, width - bx);
            (before, beforeAbove) = (current, currentAbove);
            current = Index(Random(8, ref seed), sx, sy);
            if (above) currentAbove = Index(Random(8, ref seedAbove), sx, sy) + blockH * GrainWidth;
            bool left = g.Overlap && bx > 0;

            Fetch(block, current, before + blockW, left, height);
            if (above)
            {
                int n = Math.Min(2 >> sy, height);
                Fetch(over, currentAbove, beforeAbove + blockW, left, n);
                for (int y = 0; y < n; y++)
                {
                    (int a, int b) = Weights(sy, y);
                    for (int x = 0; x < w; x++)
                        block[y * Block + x] = Math.Clamp(Round(over[y * Block + x] * a + block[y * Block + x] * b, 5), -center, center - 1);
                }
            }

            for (int y = 0; y < height; y++)
            {
                Span<ushort> d = picture.Row(p, top + y).Slice(bx, w);
                Span<int> n = block.Slice(y * Block, w);
                if (p == 0)
                {
                    for (int x = 0; x < d.Length; x++)
                        d[x] = (ushort)Math.Clamp(d[x] + Round(scaling[d[x]] * n[x], g.ScalingShift), low, high);
                    continue;
                }
                Span<ushort> luma = picture.Row(0, (top + y) << sy);
                for (int x = 0; x < d.Length; x++)
                {
                    int at = (bx + x) << sx, v = luma[at];
                    if (sx != 0) v = (v + luma[Math.Min(at + 1, luma.Length - 1)] + 1) >> 1;
                    if (!g.ChromaFromLuma)
                        v = Math.Clamp(((v * g.ChromaLumaMultiplier[p - 1] + d[x] * g.ChromaMultiplier[p - 1]) >> 6)
                            + g.ChromaOffset[p - 1] * (1 << extra), 0, most);
                    d[x] = (ushort)Math.Clamp(d[x] + Round(scaling[v] * n[x], g.ScalingShift), low, high);
                }
            }

            void Fetch(Span<int> to, int from, int old, bool blend, int rows)
            {
                for (int y = 0; y < rows; y++)
                {
                    ReadOnlySpan<short> s = grain.AsSpan(from + y * GrainWidth, w);
                    Span<int> t = to.Slice(y * Block, w);
                    for (int x = 0; x < t.Length; x++) t[x] = s[x];
                    if (!blend) continue;
                    for (int x = 0; x < Math.Min(2 >> sx, w); x++)
                    {
                        (int a, int b) = Weights(sx, x);
                        t[x] = Math.Clamp(Round(grain[old + y * GrainWidth + x] * a + t[x] * b, 5), -center, center - 1);
                    }
                }
            }
        }

        static (int, int) Weights(int subsampled, int i) => subsampled != 0 ? (23, 22) : i == 0 ? (27, 17) : (17, 27);
    }
}
