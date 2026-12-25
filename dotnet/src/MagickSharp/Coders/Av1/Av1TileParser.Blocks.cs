// Block syntax of AV1 intra frames, after dav1d's decode.c, recon_tmpl.c and refmvs.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Numerics;

namespace MagickSharp.Coders.Av1;

internal sealed partial class Av1TileParser
{
    /// <summary>What the syntax remembers of the blocks above (one entry per 4x4 unit of the tile's width) or left.</summary>
    private sealed class Context(int units)
    {
        public readonly byte[] Partition = new byte[units], Skip = new byte[units], TxIntra = new byte[units], Tx = new byte[units],
            Mode = new byte[units], UvMode = new byte[units], Palette = new byte[units], PaletteUv = new byte[units],
            Intra = new byte[units];
        /// <summary>Per plane: sum of the levels of a transform block up to 63, and the sign of its DC (64 none, 128 plus).</summary>
        public readonly byte[][] Levels = [new byte[units], new byte[units], new byte[units]];
        /// <summary>[unit * 24 + plane * 8 + colour].</summary>
        public ushort[] Colors = [];

        public void Reset()
        {
            Partition.AsSpan().Clear();
            Skip.AsSpan().Clear();
            TxIntra.AsSpan().Clear(); // holds the logarithm plus one, zero being smaller than anything
            Tx.AsSpan().Fill(4);
            Mode.AsSpan().Clear();
            UvMode.AsSpan().Clear();
            Palette.AsSpan().Clear();
            PaletteUv.AsSpan().Clear();
            Intra.AsSpan().Fill(1);
            foreach (byte[] l in Levels) l.AsSpan().Fill(0x40);
        }
    }

    private readonly Av1Frame _frame;
    private readonly Av1FrameHeader _header;
    private readonly int _columnStart, _columnEnd, _rowStart, _rowEnd;
    private readonly Context _above, _left = new(32 + 16);
    private Av1BlockList _list = null!;

    private int _q;
    private readonly int[] _filterDelta = new int[4];
    private readonly ushort[] _dequant = new ushort[48];
    private readonly uint[] _levels = new uint[8];
    private readonly Av1RestorationUnit[] _restorationReference =
        [Av1RestorationUnit.Default, Av1RestorationUnit.Default, Av1RestorationUnit.Default];

    private readonly ushort[] _colors = new ushort[24];
    private readonly byte[] _colorIndex, _colorOrder, _colorContext;
    private readonly byte[] _txTypes = new byte[32 * 32];

    public Av1TileParser(Av1Frame frame, byte[] data, int start, int length, int tileColumn, int tileRow)
    {
        (_frame, _header, _data, _position, _end) = (frame, frame.Header, data, start, start + length);
        _columnStart = _header.TileColumnStart[tileColumn] * frame.Sb4;
        _columnEnd = Math.Min(_header.TileColumnStart[tileColumn + 1] * frame.Sb4, frame.Width4);
        _rowStart = _header.TileRowStart[tileRow] * frame.Sb4;
        _rowEnd = Math.Min(_header.TileRowStart[tileRow + 1] * frame.Sb4, frame.Height4);
        _above = new Context(_columnEnd - _columnStart + 48);
        _above.Reset();
        if (_header.ScreenContentTools)
        {
            _above.Colors = new ushort[_above.Skip.Length * 24];
            _left.Colors = new ushort[_left.Skip.Length * 24];
            _colorIndex = new byte[64 * 65];
            _colorOrder = new byte[64 * 8];
            _colorContext = new byte[64];
        }
        else _colorIndex = _colorOrder = _colorContext = [];
        _adapt = !_header.DisableCdfUpdate;
        Av1Cdf.DefaultModes.CopyTo(_cdf);
        (_header.BaseQ switch
        {
            <= 20 => Av1Cdf.DefaultCoefficients0,
            <= 60 => Av1Cdf.DefaultCoefficients1,
            <= 120 => Av1Cdf.DefaultCoefficients2,
            _ => Av1Cdf.DefaultCoefficients3,
        }).CopyTo(_cdf.AsSpan(Av1Cdf.CoefficientStart));
        _q = _header.BaseQ;
        frame.Dequant.CopyTo(_dequant, 0);
        frame.SegmentLevels.CopyTo(_levels, 0);
        StartSymbols();
    }

    public int ColumnStart => _columnStart;
    public int ColumnEnd => _columnEnd;
    public int RowStart => _rowStart;
    public int RowEnd => _rowEnd;

    /// <summary>Parses the superblock row at a vertical position in 4x4 units.</summary>
    public void ParseRow(int y4, Av1BlockList list)
    {
        _list = list;
        int step = _frame.Sb4, n = 0;
        list.Reset((_columnEnd - _columnStart + step - 1) / step);
        _left.Reset();
        for (int x4 = _columnStart; x4 < _columnEnd; x4 += step)
        {
            list.Starts[n++] = (list.BlockCount, list.StreamLength);
            for (int p = 0; p < 3; p++)
                if (_frame.Restoration[p] is not null) ReadRestoration(p, x4, y4);
            ParsePartition(_frame.Sequence.Superblock128 ? 0 : 1, 0, x4, y4);
        }
        list.Starts[n] = (list.BlockCount, list.StreamLength);
        if (Overrun) throw new MagickException("AV1: tile data ends early");
    }

    /// <summary>Reads the filters of the restoration units whose top left corner belongs to this superblock.</summary>
    private void ReadRestoration(int plane, int x4, int y4)
    {
        int sx = plane == 0 ? 0 : _frame.Sx, sy = plane == 0 ? 0 : _frame.Sy;
        int log2 = _header.RestorationUnitLog2[plane == 0 ? 0 : 1], mask = (1 << log2) - 1;
        int y = y4 * 4 >> sy;
        if ((y & mask) != 0 || y >> log2 >= _frame.RestorationRows[plane]) return;
        int first, last;
        if (_header.SuperResolution)
        {
            int d = _header.ScaleDenominator, round = (8 << log2) - 1;
            first = ((4 * x4 * d >> sx) + round) >> (log2 + 3);
            last = ((4 * (x4 + _frame.Sb4) * d >> sx) + round) >> (log2 + 3);
        }
        else
        {
            int x = 4 * x4 >> sx;
            if ((x & mask) != 0) return;
            first = x >> log2;
            last = first + 1;
        }
        last = Math.Min(last, _frame.RestorationColumns[plane]);
        for (int i = first; i < last; i++)
            _frame.Restoration[plane]![(y >> log2) * _frame.RestorationColumns[plane] + i] = ReadRestorationUnit(plane);
    }

    private Av1RestorationUnit ReadRestorationUnit(int plane)
    {
        ref Av1RestorationUnit r = ref _restorationReference[plane];
        int frameType = _header.RestorationType[plane], type;
        if (frameType == 1)
        {
            type = Symbol4(Av1Cdf.RestoreSwitchable, 2);
            if (type != 0) type++;
        }
        else type = Flag(frameType == 2 ? Av1Cdf.RestoreWiener : Av1Cdf.RestoreSgr) ? frameType : 0;
        if (type == 0) return default;
        Av1RestorationUnit u = r;
        u.Type = (byte)type;
        if (type == 2)
        {
            u.V0 = plane != 0 ? (sbyte)0 : (sbyte)(Subexponential(r.V0 + 5, 16, 1) - 5);
            u.V1 = (sbyte)(Subexponential(r.V1 + 23, 32, 2) - 23);
            u.V2 = (sbyte)(Subexponential(r.V2 + 17, 64, 3) - 17);
            u.H0 = plane != 0 ? (sbyte)0 : (sbyte)(Subexponential(r.H0 + 5, 16, 1) - 5);
            u.H1 = (sbyte)(Subexponential(r.H1 + 23, 32, 2) - 23);
            u.H2 = (sbyte)(Subexponential(r.H2 + 17, 64, 3) - 17);
        }
        else
        {
            u.Set = (byte)Literal(4);
            u.W0 = Av1Tables.SgrParams[u.Set * 2] != 0 ? (sbyte)(Subexponential(r.W0 + 96, 128, 4) - 96) : (sbyte)0;
            u.W1 = Av1Tables.SgrParams[u.Set * 2 + 1] != 0 ? (sbyte)(Subexponential(r.W1 + 32, 128, 4) - 32) : (sbyte)95;
        }
        r = u;
        return u;
    }

    private const int PartitionNone = 0, PartitionH = 1, PartitionV = 2, PartitionSplit = 3, PartitionTopSplit = 4,
        PartitionBottomSplit = 5, PartitionLeftSplit = 6, PartitionRightSplit = 7, PartitionH4 = 8, PartitionV4 = 9;

    private void ParsePartition(int level, int node, int x, int y)
    {
        int half = 16 >> level;
        bool hasRight = _frame.Width4 > x + half, hasBottom = _frame.Height4 > y + half;
        if (!hasRight && !hasBottom)
        {
            ParsePartition(level + 1, node * 4, x, y);
            return;
        }
        int ax = x - _columnStart, ly = y & 31;
        int context = (_above.Partition[ax >> 1] >> (4 - level) & 1) + ((_left.Partition[ly >> 1] >> (4 - level) & 1) << 1);
        int cdf = Av1Cdf.Partition + (level * 4 + context) * 16;
        ReadOnlySpan<byte> e = (_frame.Sequence.Superblock128 ? Av1Tables.Edges128 : Av1Tables.Edges64)[level]
            .AsSpan(node * Av1Tables.EdgeStride, Av1Tables.EdgeStride);
        int partition;
        if (hasRight && hasBottom)
        {
            int n = Av1Tables.PartitionTypeCount[level];
            partition = level == 4 ? Symbol4(cdf, n) : level == 0 ? Symbol8(cdf, n) : Symbol16(cdf, n);
            if (_frame.Layout == 2 && partition is (PartitionV or PartitionV4 or PartitionLeftSplit or PartitionRightSplit))
                throw new MagickException("AV1: invalid partition for 4:2:2");
        }
        else
        {
            uint p = hasRight ? TopHalfProbability(_cdf.AsSpan(cdf, 16), level) : LeftHalfProbability(_cdf.AsSpan(cdf, 16), level);
            partition = Chance(p) ? PartitionSplit : hasRight ? PartitionH : PartitionV;
            if (_frame.Layout == 2 && partition == PartitionV) throw new MagickException("AV1: invalid partition for 4:2:2");
        }
        ReadOnlySpan<byte> sizes = Av1Tables.BlockSizes.Slice((level * 10 + partition) * 2, 2);
        int b = sizes[0], c = sizes[1];
        switch (partition)
        {
            case PartitionNone:
                ParseBlock(b, x, y, e[0]);
                break;
            case PartitionH:
                ParseBlock(b, x, y, e[1]);
                if (hasBottom) ParseBlock(b, x, y + half, e[2]);
                break;
            case PartitionV:
                ParseBlock(b, x, y, e[3]);
                if (hasRight) ParseBlock(b, x + half, y, e[4]);
                break;
            case PartitionSplit:
                if (level == 4)
                {
                    ParseBlock(BlockSize.B4x4, x, y, EdgeFlags.All);
                    ParseBlock(BlockSize.B4x4, x + 1, y, e[7]);
                    ParseBlock(BlockSize.B4x4, x, y + 1, e[8]);
                    ParseBlock(BlockSize.B4x4, x + 1, y + 1, e[9]);
                }
                else
                {
                    ParsePartition(level + 1, node * 4, x, y);
                    if (hasRight) ParsePartition(level + 1, node * 4 + 1, x + half, y);
                    if (hasBottom) ParsePartition(level + 1, node * 4 + 2, x, y + half);
                    if (hasRight && hasBottom) ParsePartition(level + 1, node * 4 + 3, x + half, y + half);
                }
                break;
            case PartitionTopSplit:
                ParseBlock(b, x, y, EdgeFlags.All);
                ParseBlock(b, x + half, y, e[4]);
                ParseBlock(c, x, y + half, e[2]);
                break;
            case PartitionBottomSplit:
                ParseBlock(b, x, y, e[1]);
                ParseBlock(c, x, y + half, e[3]);
                ParseBlock(c, x + half, y + half, 0);
                break;
            case PartitionLeftSplit:
                ParseBlock(b, x, y, EdgeFlags.All);
                ParseBlock(b, x, y + half, e[2]);
                ParseBlock(c, x + half, y, e[4]);
                break;
            case PartitionRightSplit:
                ParseBlock(b, x, y, e[3]);
                ParseBlock(c, x + half, y, e[1]);
                ParseBlock(c, x + half, y + half, 0);
                break;
            case PartitionH4:
            {
                int quarter = half >> 1;
                ParseBlock(b, x, y, e[1]);
                ParseBlock(b, x, y + quarter, e[5]);
                ParseBlock(b, x, y + half, EdgeFlags.Left);
                if (y + half + quarter < _frame.Height4) ParseBlock(b, x, y + half + quarter, e[2]);
                break;
            }
            default:
            {
                int quarter = half >> 1;
                ParseBlock(b, x, y, e[3]);
                ParseBlock(b, x + quarter, y, e[6]);
                ParseBlock(b, x + half, y, EdgeFlags.Top);
                if (x + half + quarter < _frame.Width4) ParseBlock(b, x + half + quarter, y, e[4]);
                break;
            }
        }
        if (partition != PartitionSplit || level == 4)
        {
            _above.Partition.AsSpan(ax >> 1, half).Fill(Av1Tables.PartitionContexts[level * 10 + partition]);
            _left.Partition.AsSpan(ly >> 1, half).Fill(Av1Tables.PartitionContexts[50 + level * 10 + partition]);
        }
    }

    /// <summary>A flag with a given probability that does not adapt.</summary>
    private bool Chance(uint p)
    {
        uint r = _range, v = ((r >> 8) * (p >> 6) >> 1) + 4;
        ulong edge = (ulong)v << 48;
        bool bit = _window < edge;
        if (bit) Normalize(_window, v);
        else Normalize(_window - edge, r - v);
        return bit;
    }

    /// <summary>Probability of a split when the lower half is outside, from the kinds that divide the block vertically.</summary>
    internal static uint TopHalfProbability(ReadOnlySpan<ushort> c, int level)
    {
        int p = c[PartitionV - 1] - c[PartitionTopSplit] + c[PartitionLeftSplit - 1];
        if (level != 0) p += c[PartitionV4 - 1] - c[PartitionRightSplit];
        return (uint)p;
    }

    /// <summary>Probability of a split when the right half is outside.</summary>
    internal static uint LeftHalfProbability(ReadOnlySpan<ushort> c, int level)
    {
        int p = c[PartitionH - 1] - c[PartitionH] + c[PartitionSplit - 1] - c[PartitionLeftSplit];
        if (level != 0) p += c[PartitionH4 - 1] - c[PartitionH4];
        return (uint)p;
    }

    private int ReadSegment(int x, int y, bool skip)
    {
        byte[] map = _frame.SegmentMap!;
        int at = y * _frame.Stride4 + x, stride = _frame.Stride4, predicted, context = 0;
        bool top = y > _rowStart, left = x > _columnStart;
        if (top && left)
        {
            int l = map[at - 1], a = map[at - stride], al = map[at - stride - 1];
            context = l == a && al == l ? 2 : l == a || al == l || a == al ? 1 : 0;
            predicted = a == al ? a : l;
        }
        else predicted = left ? map[at - 1] : top ? map[at - stride] : 0;
        if (skip) return predicted;
        int diff = Symbol8(Av1Cdf.SegmentId + context * 8, 7), max = _header.LastActiveSegment + 1;
        int id = Deinterleave(diff, predicted, max);
        return id > _header.LastActiveSegment || id < 0 ? 0 : id;
    }

    private static int Deinterleave(int diff, int reference, int max)
    {
        if (reference == 0) return diff;
        if (reference >= max - 1) return max - diff - 1;
        bool low = 2 * reference < max;
        if (diff <= 2 * (low ? reference : max - reference - 1))
            return (diff & 1) != 0 ? reference + ((diff + 1) >> 1) : reference - (diff >> 1);
        return low ? diff : max - (diff + 1);
    }

    private void ReadSuperblockDeltas(int size, bool skip)
    {
        if (!_header.DeltaQ || (skip && size == (_frame.Sequence.Superblock128 ? BlockSize.B128x128 : BlockSize.B64x64))) return;
        int delta = ReadDelta(Av1Cdf.DeltaQ);
        if (delta != 0)
        {
            int before = _q;
            _q = Math.Clamp(_q + delta * (1 << _header.DeltaQShift), 1, 255);
            if (_q != before) _frame.FillDequant(_q, _dequant);
        }
        if (!_header.DeltaLf) return;
        int count = _header.DeltaLfMulti ? _frame.HasChroma ? 4 : 2 : 1;
        bool changed = false;
        for (int i = 0; i < count; i++)
        {
            delta = ReadDelta(Av1Cdf.DeltaLf + (i + (_header.DeltaLfMulti ? 1 : 0)) * 4);
            if (delta == 0) continue;
            _filterDelta[i] = Math.Clamp(_filterDelta[i] + delta * (1 << _header.DeltaLfShift), -63, 63);
            changed = true;
        }
        if (changed) _frame.FillLevels(_filterDelta, _levels);
    }

    private int ReadDelta(int cdf)
    {
        int d = Symbol4(cdf, 3);
        if (d == 3)
        {
            int bits = 1 + Literal(3);
            d = Literal(bits) + 1 + (1 << bits);
        }
        return d != 0 && Bit() != 0 ? -d : d;
    }

    private static bool IsSmooth(int mode) => mode is PredictionMode.Smooth or PredictionMode.SmoothV or PredictionMode.SmoothH;
    private static bool IsDirectional(int mode) => mode is >= PredictionMode.Vertical and <= PredictionMode.VerticalLeft;

    private void ParseBlock(int size, int x, int y, int edges)
    {
        Av1Frame f = _frame;
        ReadOnlySpan<byte> d = Av1Tables.BlockDimensions.Slice(size * 4, 4);
        int bw = d[0], bh = d[1], lw = d[2], lh = d[3], sx = f.Sx, sy = f.Sy;
        int ax = x - _columnStart, ly = y & 31;
        bool hasChroma = f.HasChroma && (bw > sx || (x & 1) != 0) && (bh > sy || (y & 1) != 0);
        int cw = (bw + sx) >> sx, ch = (bh + sy) >> sy, acx = ax >> sx, lcy = ly >> sy;
        int w4 = Math.Min(bw, f.Width4 - x), h4 = Math.Min(bh, f.Height4 - y);
        Context above = _above, left = _left;

        ref Av1Block b = ref _list.Add();
        (b.X, b.Y, b.Size, b.Edges, b.HasChroma) = ((ushort)x, (ushort)y, (byte)size, (byte)edges, hasChroma);

        int segment = 0;
        if (_header is { Segmentation: true, SegmentIdPreSkip: true }) segment = ReadSegment(x, y, false);
        bool skip = _header.SegmentSkip[segment] || Flag(Av1Cdf.Skip + (above.Skip[ax] + left.Skip[ly]) * 2);
        if (_header is { Segmentation: true, SegmentIdPreSkip: false }) segment = ReadSegment(x, y, skip);
        b.Skip = skip;
        if (f.SegmentMap is not null)
            for (int i = 0; i < h4; i++) f.SegmentMap.AsSpan((y + i) * f.Stride4 + x, w4).Fill((byte)segment);
        if (!skip)
        {
            int index = (y >> 4) * f.CdefColumns + (x >> 4);
            if (f.CdefIndex[index] == 255)
            {
                byte v = (byte)Literal(_header.CdefBits);
                f.CdefIndex[index] = v;
                if (bw > 16) f.CdefIndex[index + 1] = v;
                if (bh > 16) f.CdefIndex[index + f.CdefColumns] = v;
                if (bw > 16 && bh > 16) f.CdefIndex[index + f.CdefColumns + 1] = v;
            }
            for (int i = y >> 1; i < (y + h4 + 1) >> 1; i++)
                f.Coded.AsSpan(i * (f.Stride4 >> 1) + (x >> 1), ((x + w4 + 1) >> 1) - (x >> 1)).Fill(1);
        }
        if ((x & (f.Sb4 - 1)) == 0 && (y & (f.Sb4 - 1)) == 0) ReadSuperblockDeltas(size, skip);

        if (_header.IntraBlockCopy && Flag(Av1Cdf.IntraBc))
        {
            ParseBlockCopy(ref b, segment);
            return;
        }

        int mode = Symbol16(Av1Cdf.YMode + (Av1Tables.IntraModeContext[above.Mode[ax]] * 5
            + Av1Tables.IntraModeContext[left.Mode[ly]]) * 16, 12);
        int shape = lw + lh;
        if (shape >= 2 && IsDirectional(mode)) b.YAngle = (sbyte)(Symbol8(Av1Cdf.AngleDelta + (mode - 1) * 8, 6) - 3);
        b.SmoothY = above.Intra[ax] != 0 && IsSmooth(above.Mode[ax]) || left.Intra[ly] != 0 && IsSmooth(left.Mode[ly]);
        bool lossless = _header.SegmentLossless[segment];
        if (hasChroma)
        {
            b.SmoothUv = IsSmooth(above.UvMode[acx]) || IsSmooth(left.UvMode[lcy]);
            bool cfl = lossless ? cw == 1 && ch == 1 : (Av1Tables.CflAllowed >> size & 1) != 0;
            int uv = Symbol16(Av1Cdf.UvMode + ((cfl ? 13 : 0) + mode) * 16, cfl ? 13 : 12);
            b.UvMode = (byte)uv;
            if (uv == PredictionMode.FromLuma) ReadAlphas(ref b);
            else if (shape >= 2 && IsDirectional(uv)) b.UvAngle = (sbyte)(Symbol8(Av1Cdf.AngleDelta + (uv - 1) * 8, 6) - 3);
        }

        if (_header.ScreenContentTools && Math.Max(bw, bh) <= 16 && bw + bh >= 4)
        {
            int kind = shape - 2;
            if (mode == PredictionMode.Dc)
            {
                int context = (above.Palette[ax] != 0 ? 1 : 0) + (left.Palette[ly] != 0 ? 1 : 0);
                if (Flag(Av1Cdf.PaletteY + (kind * 3 + context) * 2)) b.PaletteY = (byte)ReadPalette(0, kind, ax, ly);
            }
            if (hasChroma && b.UvMode == PredictionMode.Dc && Flag(Av1Cdf.PaletteUv + (b.PaletteY != 0 ? 2 : 0)))
            {
                b.PaletteUv = (byte)ReadPalette(1, kind, ax, ly);
                ReadPaletteV(b.PaletteUv);
            }
        }
        b.YMode = (byte)mode;
        if (mode == PredictionMode.Dc && b.PaletteY == 0 && Math.Max(lw, lh) <= 3 && f.Sequence.FilterIntra
            && Flag(Av1Cdf.UseFilterIntra + size * 2))
        {
            b.YMode = PredictionMode.Filter;
            b.YAngle = (sbyte)Symbol8(Av1Cdf.FilterIntra, 4);
        }
        if ((b.PaletteY | b.PaletteUv) != 0) EmitPalettes(in b, w4, h4, bw, bh, cw, ch);

        int tx = 0;
        b.UvTx = 0;
        if (!lossless)
        {
            tx = Av1Tables.MaxTransformForBlock[size * 4];
            b.UvTx = Av1Tables.MaxTransformForBlock[size * 4 + f.Layout];
            int max = Av1Tables.TransformInfo[tx * 8 + 5];
            if (_header.SwitchableTransform && max > 0)
            {
                int context = (left.TxIntra[ly] > lh2(tx) ? 1 : 0) + (above.TxIntra[ax] > lw2(tx) ? 1 : 0);
                int depth = Symbol4(Av1Cdf.TxSize + ((max - 1) * 3 + context) * 4, Math.Min(max, 2));
                while (depth-- > 0) tx = Av1Tables.TransformInfo[tx * 8 + 6];
            }
        }
        b.Tx = (byte)tx;
        int modeIfFiltered = mode;

        if (skip) ClearLevels(ax, ly, bw, bh, hasChroma, acx, lcy, cw, ch);
        else ParseResidual(ref b, segment, x, y, w4, h4, b.YMode == PredictionMode.Filter
            ? Av1Tables.FilterModeToYMode[b.YAngle] : modeIfFiltered);
        if (f.LoopFilter) MarkEdges(in b, _levels[segment], w4, h4);

        above.TxIntra.AsSpan(ax, bw).Fill((byte)(lw2(tx) + 1));
        left.TxIntra.AsSpan(ly, bh).Fill((byte)(lh2(tx) + 1));
        above.Tx.AsSpan(ax, bw).Fill((byte)lw2(tx));
        left.Tx.AsSpan(ly, bh).Fill((byte)lh2(tx));
        Remember(above, ax, bw, mode, skip, b.PaletteY, b.PaletteUv, 1);
        Remember(left, ly, bh, mode, skip, b.PaletteY, b.PaletteUv, 1);
        if (hasChroma)
        {
            above.UvMode.AsSpan(acx, cw).Fill(b.UvMode);
            left.UvMode.AsSpan(lcy, ch).Fill(b.UvMode);
        }
        if (b.PaletteY != 0) RememberColors(0, 0, ax, ly, bw, bh);
        if (b.PaletteUv != 0) RememberColors(1, 2, ax, ly, bw, bh);
        if (f.Vectors is not null) StoreVector(x, y, w4, h4, NoVector, size);

        static int lw2(int t) => Av1Tables.TransformInfo[t * 8 + 2];
        static int lh2(int t) => Av1Tables.TransformInfo[t * 8 + 3];
    }

    private static void Remember(Context c, int at, int n, int mode, bool skip, int palette, int paletteUv, int intra)
    {
        c.Mode.AsSpan(at, n).Fill((byte)mode);
        c.Skip.AsSpan(at, n).Fill(skip ? (byte)1 : (byte)0);
        c.Palette.AsSpan(at, n).Fill((byte)palette);
        c.PaletteUv.AsSpan(at, n).Fill((byte)paletteUv);
        c.Intra.AsSpan(at, n).Fill((byte)intra);
    }

    private void ReadAlphas(ref Av1Block b)
    {
        int sign = Symbol8(Av1Cdf.CflSign, 7) + 1, u = sign / 3, v = sign % 3;
        if (u != 0)
        {
            int a = Symbol16(Av1Cdf.CflAlpha + ((u == 2 ? 3 : 0) + v) * 16, 15) + 1;
            b.AlphaU = (sbyte)(u == 1 ? -a : a);
        }
        if (v != 0)
        {
            int a = Symbol16(Av1Cdf.CflAlpha + ((v == 2 ? 3 : 0) + u) * 16, 15) + 1;
            b.AlphaV = (sbyte)(v == 1 ? -a : a);
        }
    }

    /// <summary>Reads the colours of a luma palette or of the U part of a chroma palette, returns their number.</summary>
    private int ReadPalette(int plane, int kind, int ax, int ly)
    {
        int size = Symbol8(Av1Cdf.PaletteSize + (plane * 7 + kind) * 8, 6) + 2, bits = _frame.Sequence.BitDepth;
        Span<ushort> cache = stackalloc ushort[16], used = stackalloc ushort[8];
        // The palette above is not used across rows of 64x64 blocks.
        int nl = plane == 0 ? _left.Palette[ly] : _left.PaletteUv[ly];
        int na = (ly & 15) == 0 ? 0 : plane == 0 ? _above.Palette[ax] : _above.PaletteUv[ax];
        ReadOnlySpan<ushort> l = _left.Colors.AsSpan(ly * 24 + plane * 8, nl), a = _above.Colors.AsSpan(ax * 24 + plane * 8, na);
        int cached = 0, il = 0, ia = 0;
        while (il < nl || ia < na)
        {
            ushort v;
            if (ia == na || (il < nl && l[il] < a[ia])) v = l[il++];
            else
            {
                v = a[ia++];
                if (il < nl && l[il] == v) il++;
            }
            if (cached == 0 || cache[cached - 1] != v) cache[cached++] = v;
        }
        int reused = 0;
        for (int i = 0; i < cached && reused < size; i++)
            if (Bit() != 0) used[reused++] = cache[i];

        Span<ushort> colors = _colors.AsSpan(plane * 8, 8);
        int n = reused, step = plane == 0 ? 1 : 0, max = (1 << bits) - 1;
        if (n < size)
        {
            int value = Literal(bits);
            colors[n++] = (ushort)value;
            if (n < size)
            {
                int length = bits - 3 + Literal(2);
                do
                {
                    value = Math.Min(value + Literal(length) + step, max);
                    colors[n++] = (ushort)value;
                    if (value + step >= max)
                    {
                        while (n < size) colors[n++] = (ushort)max;
                        break;
                    }
                    length = Math.Min(length, 1 + BitOperations.Log2((uint)(max - value - step)));
                }
                while (n < size);
            }
            int k = 0, m = reused;
            for (int i = 0; i < size; i++)
                colors[i] = k < reused && (m >= size || used[k] <= colors[m]) ? used[k++] : colors[m++];
        }
        else used[..size].CopyTo(colors);
        return size;
    }

    private void ReadPaletteV(int size)
    {
        int bits = _frame.Sequence.BitDepth;
        Span<ushort> colors = _colors.AsSpan(16, 8);
        if (Bit() == 0)
        {
            for (int i = 0; i < size; i++) colors[i] = (ushort)Literal(bits);
            return;
        }
        int length = bits - 4 + Literal(2), value = Literal(bits), max = (1 << bits) - 1;
        colors[0] = (ushort)value;
        for (int i = 1; i < size; i++)
        {
            int delta = Literal(length);
            if (delta != 0 && Bit() != 0) delta = -delta;
            value = (value + delta) & max;
            colors[i] = (ushort)value;
        }
    }

    private void RememberColors(int first, int last, int ax, int ly, int bw, int bh)
    {
        for (int p = first; p <= last; p++)
        {
            ReadOnlySpan<ushort> c = _colors.AsSpan(p * 8, 8);
            for (int i = 0; i < bw; i++) c.CopyTo(_above.Colors.AsSpan((ax + i) * 24 + p * 8));
            for (int i = 0; i < bh; i++) c.CopyTo(_left.Colors.AsSpan((ly + i) * 24 + p * 8));
        }
    }

    private void EmitPalettes(in Av1Block b, int w4, int h4, int bw, int bh, int cw, int ch)
    {
        _list.Reserve(24 + 1024 * 2);
        Span<uint> s = _list.Stream.AsSpan(_list.StreamLength);
        int n = 0;
        if (b.PaletteY != 0)
            for (int i = 0; i < 8; i++) s[n++] = _colors[i];
        if (b.PaletteUv != 0)
            for (int i = 8; i < 24; i++) s[n++] = _colors[i];
        _list.StreamLength += n;
        if (b.PaletteY != 0) ReadIndices(0, b.PaletteY, w4 * 4, h4 * 4, bw * 4, bh * 4);
        if (b.PaletteUv != 0)
            ReadIndices(1, b.PaletteUv, (w4 + _frame.Sx >> _frame.Sx) * 4, (h4 + _frame.Sy >> _frame.Sy) * 4, cw * 4, ch * 4);
    }

    /// <summary>Reads the index map in diagonals; only the part inside the frame is coded, its edge is repeated.</summary>
    private void ReadIndices(int plane, int size, int w, int h, int bw, int bh)
    {
        byte[] map = _colorIndex;
        const int Stride = 64;
        int cdf = Av1Cdf.ColorMap + (plane * 7 + size - 2) * 40;
        map[0] = (byte)Uniform(size);
        for (int i = 1; i < w + h - 1; i++)
        {
            int first = Math.Min(i, w - 1), last = Math.Max(0, i - h + 1);
            // The contexts of a diagonal depend on earlier diagonals only.
            for (int x = first; x >= last; x--)
            {
                int at = (i - x) * Stride + x, context;
                Span<byte> order = _colorOrder.AsSpan((first - x) * 8, 8);
                int seen = 0, n = 0;
                if (x == 0 || i == x)
                {
                    context = 0;
                    order[n++] = map[x == 0 ? at - Stride : at - 1];
                }
                else
                {
                    byte l = map[at - 1], t = map[at - Stride], tl = map[at - Stride - 1];
                    if (t == l)
                    {
                        order[n++] = t;
                        context = 4;
                        if (tl != t)
                        {
                            order[n++] = tl;
                            context = 3;
                        }
                    }
                    else if (t == tl || l == tl)
                    {
                        context = 2;
                        order[n++] = tl;
                        order[n++] = t == tl ? l : t;
                    }
                    else
                    {
                        context = 1;
                        order[n++] = Math.Min(t, l);
                        order[n++] = Math.Max(t, l);
                        order[n++] = tl;
                    }
                }
                for (int k = 0; k < n; k++) seen |= 1 << order[k];
                for (int c = 0; n < 8; c++)
                    if ((seen >> c & 1) == 0) order[n++] = (byte)c;
                _colorContext[first - x] = (byte)context;
            }
            for (int x = first; x >= last; x--)
            {
                int k = first - x;
                map[(i - x) * Stride + x] = _colorOrder[k * 8 + Symbol8(cdf + _colorContext[k] * 8, size - 1)];
            }
        }
        for (int y = 0; y < h && w < bw; y++) map.AsSpan(y * Stride + w, bw - w).Fill(map[y * Stride + w - 1]);
        for (int y = h; y < bh; y++) map.AsSpan((h - 1) * Stride, bw).CopyTo(map.AsSpan(y * Stride));

        Span<uint> s = _list.Stream.AsSpan(_list.StreamLength, bw * bh / 4);
        for (int y = 0, n = 0; y < bh; y++)
        {
            ReadOnlySpan<byte> row = map.AsSpan(y * Stride, bw);
            for (int x = 0; x < bw; x += 4) s[n++] = row[x] | (uint)row[x + 1] << 8 | (uint)row[x + 2] << 16 | (uint)row[x + 3] << 24;
        }
        _list.StreamLength += bw * bh / 4;
    }

    private void ClearLevels(int ax, int ly, int bw, int bh, bool hasChroma, int acx, int lcy, int cw, int ch)
    {
        _above.Levels[0].AsSpan(ax, bw).Fill(0x40);
        _left.Levels[0].AsSpan(ly, bh).Fill(0x40);
        if (!hasChroma) return;
        for (int p = 1; p < 3; p++)
        {
            _above.Levels[p].AsSpan(acx, cw).Fill(0x40);
            _left.Levels[p].AsSpan(lcy, ch).Fill(0x40);
        }
    }

    /// <summary>Notes the transform edges and filter levels of a block for the loop filter.</summary>
    private void MarkEdges(in Av1Block b, uint level, int w4, int h4)
    {
        Av1Frame f = _frame;
        Mark(f.LumaEdges, f.Stride4, b.X, b.Y, w4, h4, b.Tx, 2);
        if (f.LumaLevels is not null)
            for (int i = 0; i < h4; i++) f.LumaLevels.AsSpan((b.Y + i) * f.Stride4 + b.X, w4).Fill((ushort)level);
        if (!b.HasChroma) return;
        int cx = b.X >> f.Sx, cy = b.Y >> f.Sy, cw = w4 + f.Sx >> f.Sx, ch = h4 + f.Sy >> f.Sy;
        Mark(f.ChromaEdges, f.Stride4, cx, cy, cw, ch, b.UvTx, 1);
        if (f.ChromaLevels is not null)
            for (int i = 0; i < ch; i++) f.ChromaLevels.AsSpan((cy + i) * f.Stride4 + cx, cw).Fill((ushort)(level >> 16));

        static void Mark(byte[] map, int stride, int x, int y, int w, int h, int tx, int cap)
        {
            ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 4);
            int tw = t[0], th = t[1];
            byte value = (byte)(Math.Min(t[2], (byte)cap) | Math.Min(t[3], (byte)cap) << 2);
            for (int i = 0; i < h; i++)
            {
                Span<byte> row = map.AsSpan((y + i) * stride + x, w);
                row.Fill((i & (th - 1)) == 0 ? (byte)(value | 32) : value);
                for (int k = 0; k < w; k += tw) row[k] |= 16;
            }
        }
    }
}
