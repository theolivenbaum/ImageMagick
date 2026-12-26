using System.Buffers.Binary;
using System.Numerics;

namespace MagickSharp.Coders.Av1;

/// <summary>Writes decided blocks as symbols: the counterpart of <see cref="Av1TileParser"/>.</summary>
internal sealed class Av1TileWriter : IDisposable
{
    private readonly int _width4, _height4, _sx, _sy, _layout, _depth;
    private readonly byte[] _map = new byte[64 * 64];
    private readonly bool _lossless, _screen;
    private readonly Av1SyntaxContext _above, _left;
    private Av1CodedBlocks _blocks = null!;
    private int _next;

    internal readonly Av1SymbolWriter Symbols = new();

    /// <param name="layout">0 monochrome, 1 4:2:0, 2 4:2:2, 3 4:4:4.</param>
    internal Av1TileWriter(int width4, int height4, int layout, int baseQ, int depth, bool screen)
    {
        (_width4, _height4, _layout, _lossless, _depth, _screen) = (width4, height4, layout, baseQ == 0, depth, screen);
        (_sx, _sy) = (layout is 1 or 2 ? 1 : 0, layout == 1 ? 1 : 0);
        _above = new Av1SyntaxContext(width4 + 48, screen);
        _left = new Av1SyntaxContext(48, screen);
        _above.Reset();
        InitialDistributions(baseQ, Symbols.Cdf);
    }

    internal static void InitialDistributions(int baseQ, Span<ushort> cdf)
    {
        Av1Cdf.DefaultModes.CopyTo(cdf);
        (baseQ switch
        {
            <= 20 => Av1Cdf.DefaultCoefficients0,
            <= 60 => Av1Cdf.DefaultCoefficients1,
            <= 120 => Av1Cdf.DefaultCoefficients2,
            _ => Av1Cdf.DefaultCoefficients3,
        }).CopyTo(cdf[Av1Cdf.CoefficientStart..]);
    }

    public void Dispose() => Symbols.Dispose();

    /// <summary>Writes the blocks of the superblock row at a position in 4x4 units.</summary>
    internal void Row(int y4, Av1CodedBlocks blocks)
    {
        (_blocks, _next) = (blocks, 0);
        _left.Reset();
        for (int x4 = 0; x4 < _width4; x4 += 16) Partition(1, x4, y4);
    }

    private void Partition(int level, int x, int y)
    {
        int half = 16 >> level;
        bool hasRight = _width4 > x + half, hasBottom = _height4 > y + half;
        if (!hasRight && !hasBottom)
        {
            Partition(level + 1, x, y);
            return;
        }
        int ly = y & 15, context = (_above.Partition[x >> 1] >> (4 - level) & 1) + ((_left.Partition[ly >> 1] >> (4 - level) & 1) << 1);
        int cdf = Av1Cdf.Partition + (level * 4 + context) * 16;
        bool split = _blocks.Blocks[_next].Level != level;
        if (hasRight && hasBottom)
        {
            int n = Av1Tables.PartitionTypeCount[level], symbol = split ? 3 : 0;
            if (level == 4) Symbols.Symbol4(cdf, n, symbol);
            else Symbols.Symbol16(cdf, n, symbol);
        }
        else
        {
            // Blocks never reach beyond the picture here.
            ReadOnlySpan<ushort> c = Symbols.Cdf.AsSpan(cdf, 16);
            Symbols.Chance(split, hasRight ? Av1TileParser.TopHalfProbability(c, level) : Av1TileParser.LeftHalfProbability(c, level));
        }
        if (split && level == 4)
        {
            for (int i = 0; i < 4; i++) Block(in _blocks.Blocks[_next++], 1, 0);
            _above.Partition[x >> 1] = Av1Tables.PartitionContexts[level * 10 + 3];
            _left.Partition[ly >> 1] = Av1Tables.PartitionContexts[50 + level * 10 + 3];
            return;
        }
        if (split)
        {
            Partition(level + 1, x, y);
            if (hasRight) Partition(level + 1, x + half, y);
            if (hasBottom) Partition(level + 1, x, y + half);
            if (hasRight && hasBottom) Partition(level + 1, x + half, y + half);
            return;
        }
        Block(in _blocks.Blocks[_next++], half * 2, 4 - level + 1);
        _above.Partition.AsSpan(x >> 1, half).Fill(Av1Tables.PartitionContexts[level * 10]);
        _left.Partition.AsSpan(ly >> 1, half).Fill(Av1Tables.PartitionContexts[50 + level * 10]);
    }

    /// <summary>A square block of <paramref name="n4"/> units, 1 &lt;&lt; <paramref name="log2"/>.</summary>
    private void Block(in Av1CodedBlock b, int n4, int log2)
    {
        Av1SymbolWriter w = Symbols;
        Av1SyntaxContext above = _above, left = _left;
        int x = b.X, ly = b.Y & 15, cx = x >> _sx, cy = ly >> _sy, cw = n4 >> _sx, ch = n4 >> _sy, size = Av1SuperblockEncoder.SquareSize(b.Level);
        w.Flag(Av1Cdf.Skip + (above.Skip[x] + left.Skip[ly]) * 2, b.Skip);
        w.Symbol16(Av1Cdf.YMode + (Av1Tables.IntraModeContext[above.Mode[x]] * 5 + Av1Tables.IntraModeContext[left.Mode[ly]]) * 16, 12, b.YMode);
        if (log2 > 0 && Av1SyntaxContext.IsDirectional(b.YMode)) w.Symbol8(Av1Cdf.AngleDelta + (b.YMode - 1) * 8, 6, b.YAngle + 3);
        if (_layout != 0)
        {
            bool cfl = _lossless ? cw == 1 && ch == 1 : (Av1Tables.CflAllowed >> size & 1) != 0;
            w.Symbol16(Av1Cdf.UvMode + ((cfl ? 13 : 0) + b.YMode) * 16, cfl ? 13 : 12, b.UvMode);
            if (b.UvMode == PredictionMode.FromLuma) Alphas(b.AlphaU, b.AlphaV);
            else if (log2 > 0 && Av1SyntaxContext.IsDirectional(b.UvMode)) w.Symbol8(Av1Cdf.AngleDelta + (b.UvMode - 1) * 8, 6, b.UvAngle + 3);
        }

        if (_screen) Palettes(in b, n4, log2);

        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(b.Tx * 8, 8);
        if (!_lossless)
        {
            int largest = Av1Tables.MaxTransformForBlock[size * 4], max = Av1Tables.TransformInfo[largest * 8 + 5], depth = 0;
            for (int i = largest; i != b.Tx; i = Av1Tables.TransformInfo[i * 8 + 6]) depth++;
            int l = Av1Tables.TransformInfo[largest * 8 + 2], context = (left.TxIntra[ly] > l ? 1 : 0) + (above.TxIntra[x] > l ? 1 : 0);
            w.Symbol4(Av1Cdf.TxSize + ((max - 1) * 3 + context) * 4, Math.Min(max, 2), depth);
        }
        above.TxIntra.AsSpan(x, n4).Fill((byte)(t[2] + 1));
        left.TxIntra.AsSpan(ly, n4).Fill((byte)(t[3] + 1));

        if (b.Skip)
        {
            above.Levels[0].AsSpan(x, n4).Fill(0x40);
            left.Levels[0].AsSpan(ly, n4).Fill(0x40);
            for (int p = 1; p < 3 && _layout != 0; p++)
            {
                above.Levels[p].AsSpan(cx, cw).Fill(0x40);
                left.Levels[p].AsSpan(cy, ch).Fill(0x40);
            }
        }
        else
        {
            int at = b.LumaStart, step = t[0];
            for (int y = 0; y < n4; y += step)
                for (int k = 0; k < n4; k += step) Transform(ref at, 0, b.Tx, b.YMode, x + k, ly + y, step != n4);
            at = b.ChromaStart;
            t = Av1Tables.TransformInfo.Slice(b.UvTx * 8, 2);
            for (int p = 1; p < 3 && _layout != 0; p++)
                for (int y = 0; y < ch; y += t[1])
                    for (int k = 0; k < cw; k += t[0]) Transform(ref at, p, b.UvTx, b.UvMode, cx + k, cy + y, t[0] != cw || t[1] != ch);
        }
        above.Mode.AsSpan(x, n4).Fill(b.YMode);
        left.Mode.AsSpan(ly, n4).Fill(b.YMode);
        above.Skip.AsSpan(x, n4).Fill(b.Skip ? (byte)1 : (byte)0);
        left.Skip.AsSpan(ly, n4).Fill(b.Skip ? (byte)1 : (byte)0);
    }

    private void Palettes(in Av1CodedBlock b, int n4, int log2)
    {
        Av1SymbolWriter w = Symbols;
        int x = b.X, ly = b.Y & 15, kind = 2 * log2 - 2;
        ReadOnlySpan<int> stream = _blocks.Stream;
        ReadOnlySpan<int> luma = b.PaletteY != 0 ? stream.Slice(b.PaletteYStart, 8 + n4 * n4 * 4) : default;
        ReadOnlySpan<int> chroma = b.PaletteUv != 0 ? stream.Slice(b.PaletteUvStart, 16 + (n4 >> _sx) * (n4 >> _sy) * 4) : default;
        Span<ushort> cache = stackalloc ushort[16];
        if (b.YMode == PredictionMode.Dc && n4 > 1)
        {
            int context = (_above.Palette[x] != 0 ? 1 : 0) + (_left.Palette[ly] != 0 ? 1 : 0);
            w.Flag(Av1Cdf.PaletteY + (kind * 3 + context) * 2, b.PaletteY != 0);
            if (b.PaletteY != 0) Av1Palette.WriteColors(w, luma, b.PaletteY, 0, kind, cache[..Av1Palette.Cache(_above, _left, x, ly, 0, cache)], _depth);
        }
        if (_layout != 0 && b.UvMode == PredictionMode.Dc && n4 > 1)
        {
            w.Flag(Av1Cdf.PaletteUv + (b.PaletteY != 0 ? 2 : 0), b.PaletteUv != 0);
            if (b.PaletteUv != 0) Av1Palette.WriteColors(w, chroma, b.PaletteUv, 1, kind, cache[..Av1Palette.Cache(_above, _left, x, ly, 1, cache)], _depth);
        }
        if (b.PaletteY != 0) Map(luma[8..], b.PaletteY, 0, n4 * 4, n4 * 4);
        if (b.PaletteUv != 0) Map(chroma[16..], b.PaletteUv, 1, (n4 >> _sx) * 4, (n4 >> _sy) * 4);
        _above.SetPalette(x, n4, 0, b.PaletteY, luma);
        _left.SetPalette(ly, n4, 0, b.PaletteY, luma);
        _above.SetPalette(x, n4, 1, b.PaletteUv, chroma);
        _left.SetPalette(ly, n4, 1, b.PaletteUv, chroma);
    }

    private void Map(ReadOnlySpan<int> packed, int size, int plane, int w, int h)
    {
        Span<byte> map = _map.AsSpan(0, w * h);
        for (int i = 0; i < map.Length; i += 4) BinaryPrimitives.WriteInt32LittleEndian(map[i..], packed[i >> 2]);
        Av1Palette.WriteMap(Symbols, map, size, plane, w, h);
    }

    private void Alphas(int u, int v)
    {
        int su = u == 0 ? 0 : u < 0 ? 1 : 2, sv = v == 0 ? 0 : v < 0 ? 1 : 2;
        Symbols.Symbol8(Av1Cdf.CflSign, 7, su * 3 + sv - 1);
        if (su != 0) Symbols.Symbol16(Av1Cdf.CflAlpha + ((su == 2 ? 3 : 0) + sv) * 16, 15, Math.Abs(u) - 1);
        if (sv != 0) Symbols.Symbol16(Av1Cdf.CflAlpha + ((sv == 2 ? 3 : 0) + su) * 16, 15, Math.Abs(v) - 1);
    }

    private void Transform(ref int at, int plane, int tx, int mode, int x, int ly, bool split)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        Span<byte> above = _above.Levels[plane].AsSpan(x, t[0]), left = _left.Levels[plane].AsSpan(ly, t[1]);
        int header = _blocks.Stream[at++], count = header & 0xFFF, type = header >> 12, size = t[7], chroma = plane == 0 ? 0 : 1;
        ReadOnlySpan<int> levels = _blocks.Stream.AsSpan(at, count);
        at += count;
        int context = plane != 0 ? Av1SyntaxContext.ChromaSkip(above, left, split) : split ? Av1SyntaxContext.LumaSkip(above, left) : 0;
        Av1SymbolWriter w = Symbols;
        w.Flag(Av1Cdf.CoefSkip + (size * 13 + context) * 2, count == 0);
        if (count == 0)
        {
            above.Fill(0x40);
            left.Fill(0x40);
            return;
        }
        if (plane == 0 && !_lossless && t[5] + 1 < 4)
        {
            // The sets of intra blocks: five types for 16x16, seven for smaller ones.
            int min = t[4];
            if (min == 2) w.Symbol8(Av1Cdf.TxTypeIntra2 + (min * 13 + mode) * 8, 4, Av1Tables.TxTypesPerSet[..5].IndexOf((byte)type));
            else w.Symbol8(Av1Cdf.TxTypeIntra1 + (min * 13 + mode) * 8, 6, Av1Tables.TxTypesPerSet.Slice(5, 7).IndexOf((byte)type));
        }
        int kind = Av1Tables.TxTypeClass[type], oneD = kind != 0 ? 1 : 0, last = count - 1, bin = last == 0 ? 0 : BitOperations.Log2((uint)last) + 1;
        switch (Math.Min((int)t[2], 3) + Math.Min((int)t[3], 3))
        {
            case 0: w.Symbol8(Av1Cdf.EobBin16 + (chroma * 2 + oneD) * 8, 4, bin); break;
            case 1: w.Symbol8(Av1Cdf.EobBin32 + (chroma * 2 + oneD) * 8, 5, bin); break;
            case 2: w.Symbol8(Av1Cdf.EobBin64 + (chroma * 2 + oneD) * 8, 6, bin); break;
            case 3: w.Symbol8(Av1Cdf.EobBin128 + (chroma * 2 + oneD) * 8, 7, bin); break;
            case 4: w.Symbol16(Av1Cdf.EobBin256 + (chroma * 2 + oneD) * 16, 8, bin); break;
            case 5: w.Symbol16(Av1Cdf.EobBin512 + chroma * 16, 9, bin); break;
            default: w.Symbol16(Av1Cdf.EobBin1024 + chroma * 16, 10, bin); break;
        }
        if (bin > 1)
        {
            w.Flag(Av1Cdf.EobHighBit + ((size * 2 + chroma) * 11 + bin) * 2, (last >> (bin - 2) & 1) != 0);
            w.Literal(last & ((1 << (bin - 2)) - 1), bin - 2);
        }
        Magnitudes(tx, t, kind, levels, chroma);

        int sum = 0;
        for (int i = 0; i < levels.Length; i++)
        {
            int v = levels[i];
            if (v == 0) continue;
            if (i == 0) w.Flag(Av1Cdf.DcSign + (chroma * 3 + Av1SyntaxContext.DcSign(above, left)) * 2, v < 0);
            else w.Bit(v < 0 ? 1 : 0);
            v = Math.Abs(v);
            if (v > 14) w.Golomb(v);
            sum = Math.Min(sum + v, 63);
        }
        byte level = Av1SyntaxContext.Level(sum, levels[0]);
        above.Fill(level);
        left.Fill(level);
    }

    private void Magnitudes(int tx, ReadOnlySpan<byte> t, int kind, ReadOnlySpan<int> levels, int chroma)
    {
        Av1SymbolWriter w = Symbols;
        Av1Quantizer.Layout l = Av1Quantizer.For(tx, kind);
        int size = t[7], last = levels.Length - 1, n = l.Scan.Length;
        int endCdf = Av1Cdf.EobBaseToken + (size * 2 + chroma) * 16, highCdf = Av1Cdf.BrToken + (Math.Min(size, 3) * 2 + chroma) * 84;
        int lowCdf = Av1Cdf.BaseToken + (size * 2 + chroma) * 164;
        Span<byte> m = _padded.AsSpan(0, l.Length + 64);
        m.Clear();
        int n0 = l.N0, n1 = l.N1, n2 = l.N2, n3 = l.N3, n4 = l.N4;
        ReadOnlySpan<ushort> place = l.Place;
        ReadOnlySpan<byte> lowOffset = l.LowOffset, highOffset = l.HighOffset;
        for (int i = last; i >= 0; i--)
        {
            int at = place[i], v = Math.Min(Math.Abs(levels[i]), 15), m0 = m[at + n0], m1 = m[at + n1], m2 = m[at + n2];
            if (i == last)
            {
                int context = i == 0 ? 0 : 1 + (i > n >> 3 ? 1 : 0) + (i > n >> 2 ? 1 : 0);
                w.Symbol4(endCdf + context * 4, 2, Math.Min(v, 3) - 1);
            }
            else
            {
                int near = Math.Min(m0, 3) + Math.Min(m1, 3) + Math.Min(m2, 3) + Math.Min((int)m[at + n3], 3) + Math.Min((int)m[at + n4], 3);
                int context = i == 0 && kind == 0 ? 0 : Math.Min((near + 1) >> 1, 4) + lowOffset[at];
                w.Symbol4(lowCdf + context * 4, 3, Math.Min(v, 3));
            }
            if (v == 0) continue;
            m[at] = (byte)v;
            if (v < 3) continue;
            int cdf = highCdf + (Math.Min((m0 + m1 + m2 + 1) >> 1, 6) + highOffset[at]) * 4, rest = v - 3;
            for (int k = 0; k < 4; k++)
            {
                int s = Math.Min(rest, 3);
                w.Symbol4(cdf, 3, s);
                rest -= s;
                if (s < 3) break;
            }
        }
    }

    private readonly byte[] _padded = new byte[1536];
}
