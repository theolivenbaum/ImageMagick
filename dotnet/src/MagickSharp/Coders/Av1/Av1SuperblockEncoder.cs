using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Av1;

/// <summary>What all superblocks of a tile have in common.</summary>
internal sealed class Av1EncoderTile
{
    public required Av1Picture Source { get; init; }
    public required Av1Picture Coded { get; init; }
    /// <summary>Place of the tile in the picture, and size, in 4x4 units.</summary>
    public required int X4 { get; init; }
    public required int Y4 { get; init; }
    public required int Width4 { get; init; }
    public required int Height4 { get; init; }
    /// <summary>What is left of the picture from the start of the tile on.</summary>
    public required int FrameWidth4 { get; init; }
    public required int FrameHeight4 { get; init; }
    /// <summary>0 monochrome, 1 4:2:0, 2 4:2:2, 3 4:4:4.</summary>
    public required int Layout { get; init; }
    public required int BaseQ { get; init; }
    public required int Dc { get; init; }
    public required int Ac { get; init; }
    public required int Effort { get; init; }
    /// <summary>Palettes are possible.</summary>
    public required bool Screen { get; init; }
    /// <summary>What the syntax remembers along the last row of blocks, for the whole width.</summary>
    public required Av1SyntaxContext Above { get; init; }

    public int BitDepth => Source.BitDepth;
    public int Sx => Layout is 1 or 2 ? 1 : 0;
    public int Sy => Layout == 1 ? 1 : 0;
    public bool Lossless => BaseQ == 0;

    /// <summary>Index of a pixel of the tile in a plane, given in 4x4 units of that plane.</summary>
    public int At(Av1Picture picture, int plane, int x, int y)
    {
        int sx = plane == 0 ? 0 : Sx, sy = plane == 0 ? 0 : Sy;
        return picture.Origins[plane] + (((Y4 >> sy) + y) * picture.Strides[plane] + (X4 >> sx) + x) * 4;
    }
}

/// <summary>
/// Decides how superblocks are coded and reconstructs them: the partition by comparing a block with its four parts, the luma
/// mode by a Hadamard transform for all and the real one for the best. Holds working memory: one per thread.
/// </summary>
internal sealed partial class Av1SuperblockEncoder
{
    internal static int SquareSize(int level) => level switch { 1 => BlockSize.B64x64, 2 => BlockSize.B32x32, 3 => BlockSize.B16x16, 4 => BlockSize.B8x8, _ => BlockSize.B4x4 };

    /// <summary>A way to code a block that is kept until the alternatives are known.</summary>
    private sealed class Candidate(int n)
    {
        public readonly ushort[] Pixels = new ushort[n * n];
        public readonly int[] Stream = new int[n * n + n * n / 16];
        public int StreamLength;
        public Av1CodedBlock Block;
        public readonly byte[] Above = new byte[n / 4], Left = new byte[n / 4];
        /// <summary>Colours and pixels if the block has a palette.</summary>
        public readonly ushort[] Colors = new ushort[2 * Av1Palette.Most];
        public readonly byte[] Map = new byte[n * n];
    }

    private Av1EncoderTile _f = null!;
    private Av1Costs _costs = null!;
    private readonly Av1Quantizer _quantizer = new();
    private readonly Av1ForwardTransform _forward = new();
    private readonly Av1Transform _inverse = new();
    private readonly ushort[] _edges = new ushort[Av1Predict.EdgeLength], _scratch = new ushort[512 + 64 * 64 + 64];
    private readonly short[] _residual = new short[64 * 64], _ac = new short[32 * 32];
    private readonly uint[] _dequantized = new uint[1024];
    private float[] _coefficients = new float[1024 + 16], _best = new float[1024 + 16];
    private readonly Candidate[] _none = [null!, new(64), new(32), new(16), new(8)], _split = [null!, new(64), new(32), new(16), new(8)];
    private readonly Av1SyntaxContext _left = new(48, true);
    // What the contexts were before the parts of a block were tried.
    private readonly Av1SyntaxContext[] _savedAbove = [null!, new(16, true), new(8, true), new(4, true)], _savedLeft = [null!, new(16, true), new(8, true), new(4, true)];
    private readonly Av1Palette _palette = new();
    private Av1CodedBlocks _blocks = null!;
    private float _lambda, _modeLambda;

    /// <summary>Prepares for a row of superblocks.</summary>
    internal void StartRow(Av1EncoderTile f, Av1Costs costs, Av1LevelCosts levelCosts, Av1CodedBlocks blocks)
    {
        (_f, _costs, _blocks) = (f, costs, blocks);
        float q = f.Dc / (float)(1 << (f.BitDepth - 8)), scale = 1 << (f.BitDepth - 8);
        // The trade-off of libaom for key frames, per 1/256 bit.
        _lambda = q * q * (3.3f + 0.0015f * q) / (128 * 16) / Av1Costs.Bit * scale * scale;
        _modeLambda = f.Ac / 8f * 0.75f / Av1Costs.Bit;
        (_quantizer.Costs, _quantizer.LevelCosts, _quantizer.Dc, _quantizer.Ac, _quantizer.Lambda, _quantizer.BitDepth) =
            (costs, levelCosts, f.Dc, f.Ac, _lambda, f.BitDepth);
        _left.Reset();
    }

    /// <summary>Forgets the picture; the working memory stays for the next one.</summary>
    internal void Release()
    {
        (_f, _costs, _blocks) = (null!, null!, null!);
        (_quantizer.Costs, _quantizer.LevelCosts) = (null!, null!);
    }

    /// <summary>Codes the superblock at a position in 4x4 units.</summary>
    internal void Superblock(int x4, int y4)
    {
        int first = _blocks.Count;
        if (_f.Lossless)
        {
            LosslessSuperblock(x4, y4);
            return;
        }
        Node(1, 0, x4, y4, float.MaxValue);
        if (_f.Layout == 0)
        {
            foreach (ref Av1CodedBlock b in _blocks.Blocks.AsSpan(first, _blocks.Count - first)) b.Skip = b.LumaSkip;
            return;
        }
        // Chroma costs few bits and its errors spread over four pixels: it gets better quality.
        float luma = _lambda;
        _lambda = _quantizer.Lambda = luma * 0.45f;
        for (int i = first; i < _blocks.Count; i++) Chroma(ref _blocks.Blocks[i]);
        _lambda = _quantizer.Lambda = luma;
    }

    /// <summary>Codes a square of the partition tree; returns the cost, or anything above the limit if that is exceeded.</summary>
    private float Node(int level, int node, int x, int y, float limit)
    {
        Av1EncoderTile f = _f;
        int half = 16 >> level, n4 = 2 * half, ly = y & 15;
        bool hasRight = f.Width4 > x + half, hasBottom = f.Height4 > y + half;
        if (!hasRight && !hasBottom) return Node(level + 1, node * 4, x, y, limit);
        bool fits = x + n4 <= f.Width4 && y + n4 <= f.Height4;
        int context = (f.Above.Partition[x >> 1] >> (4 - level) & 1) + ((_left.Partition[ly >> 1] >> (4 - level) & 1) << 1);
        ReadOnlySpan<ushort> cost = _costs.Of.AsSpan(Av1Cdf.Partition + (level * 4 + context) * 16, 16);

        float whole = float.MaxValue;
        // The hasty search looks at the source to rule out the largest blocks, and does not try smaller ones once a block is good.
        bool hasty = IsHasty(level);
        if (fits && hasty && level == 1 && IsVaried(x, y, n4 * 4)) fits = false;
        if (fits)
        {
            Whole(level, node, x, y);
            whole = _wholeCost + cost[0] * _lambda;
        }
        if (level == 4 || (hasty && fits && whole < float.PositiveInfinity) || (fits && whole < float.PositiveInfinity && _none[level].Block.LumaSkip && level > 1))
        {
            Commit(level, x, y);
            return whole;
        }

        Av1SyntaxContext above = _savedAbove[level], left = _savedLeft[level];
        f.Above.CopyTo(x, above, 0, n4);
        _left.CopyTo(ly, left, 0, n4);
        int count = _blocks.Count, length = _blocks.StreamLength;
        float parts = cost[3] * _lambda, most = Math.Min(whole, limit);
        parts += Node(level + 1, node * 4, x, y, most - parts);
        if (parts < most && hasRight) parts += Node(level + 1, node * 4 + 1, x + half, y, most - parts);
        if (parts < most && hasBottom) parts += Node(level + 1, node * 4 + 2, x, y + half, most - parts);
        if (parts < most && hasRight && hasBottom) parts += Node(level + 1, node * 4 + 3, x + half, y + half, most - parts);
        if (parts < whole || !fits) return parts;
        (_blocks.Count, _blocks.StreamLength) = (count, length);
        above.CopyTo(0, f.Above, x, n4);
        left.CopyTo(0, _left, ly, n4);
        Commit(level, x, y);
        return whole;
    }

    /// <summary>Whether the means of 8x8 blocks differ by more than the quantiser hides.</summary>
    private bool IsVaried(int x, int y, int n)
    {
        Av1Picture s = _f.Source;
        int stride = s.Strides[0], least = int.MaxValue, most = 0;
        ReadOnlySpan<ushort> pixels = s.Planes[0].AsSpan(_f.At(s, 0, x, y));
        for (int i = 0; i < n; i += 8)
            for (int k = 0; k < n; k += 8)
            {
                // Every other row will do.
                Vector128<ushort> sum = Vector128.Create(pixels[(i * stride + k)..]) + Vector128.Create(pixels[((i + 2) * stride + k)..])
                    + Vector128.Create(pixels[((i + 4) * stride + k)..]) + Vector128.Create(pixels[((i + 6) * stride + k)..]);
                int total = (int)Vector128.Sum(Vector128.WidenLower(sum) + Vector128.WidenUpper(sum));
                least = Math.Min(least, total);
                most = Math.Max(most, total);
            }
        return most - least > 32 * 1.5f * _f.Ac / 8f;
    }

    private bool IsHasty(int level) => _f.Effort == 0 || (_f.Effort == 1 && level < 3);

    private float _wholeCost;

    /// <summary>Makes the undivided block of a level the decision.</summary>
    private void Commit(int level, int x, int y)
    {
        Av1EncoderTile f = _f;
        Candidate c = _none[level];
        int n4 = 32 >> level, ly = y & 15, stride = f.Coded.Strides[0];
        Av1BlockMath.Copy(c.Pixels, n4 * 4, f.Coded.Planes[0].AsSpan(f.At(f.Coded, 0, x, y)), stride, n4 * 4, n4 * 4);
        ref Av1CodedBlock b = ref _blocks.Add();
        b = c.Block;
        b.LumaStart = _blocks.StreamLength;
        c.Stream.AsSpan(0, c.StreamLength).CopyTo(_blocks.Reserve(c.StreamLength));
        _blocks.StreamLength += c.StreamLength;

        if (f.Screen) CommitPalette(ref b, 0, x, ly, n4, n4 * 4, n4 * 4, c.Colors, c.Map);

        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(b.Tx * 8, 8);
        Remember(f.Above, x, t[2]);
        Remember(_left, ly, t[3]);
        c.Above.CopyTo(f.Above.Levels[0].AsSpan(x));
        c.Left.CopyTo(_left.Levels[0].AsSpan(ly));
        f.Above.Partition.AsSpan(x >> 1, n4 >> 1).Fill(Av1Tables.PartitionContexts[level * 10]);
        _left.Partition.AsSpan(ly >> 1, n4 >> 1).Fill(Av1Tables.PartitionContexts[50 + level * 10]);

        void Remember(Av1SyntaxContext s, int at, int log2)
        {
            s.Mode.AsSpan(at, n4).Fill(c.Block.YMode);
            s.Skip.AsSpan(at, n4).Fill(c.Block.LumaSkip ? (byte)1 : (byte)0);
            s.TxIntra.AsSpan(at, n4).Fill((byte)(log2 + 1));
        }
    }

    /// <summary>Puts a palette into the stream and notes it for the blocks that follow.</summary>
    private void CommitPalette(ref Av1CodedBlock b, int plane, int x, int ly, int n4, int w, int h, ReadOnlySpan<ushort> colors, ReadOnlySpan<byte> map)
    {
        int size = plane == 0 ? b.PaletteY : b.PaletteUv, head = plane == 0 ? 8 : 16;
        Span<int> d = default;
        if (size != 0)
        {
            (plane == 0 ? ref b.PaletteYStart : ref b.PaletteUvStart) = _blocks.StreamLength;
            d = _blocks.Reserve(head + w * h / 4);
            for (int i = 0; i < head; i++) d[i] = colors[i];
            for (int i = 0; i < w * h; i += 4) d[head + (i >> 2)] = BinaryPrimitives.ReadInt32LittleEndian(map[i..]);
            _blocks.StreamLength += head + w * h / 4;
        }
        _f.Above.SetPalette(x, n4, plane, size, d);
        _left.SetPalette(ly, n4, plane, size, d);
    }

    // ---- Luma of one block ----

    private struct Choice
    {
        public int Mode, Angle, Bits;
        public float Cost;
    }

    private readonly Choice[] _choices = new Choice[5];

    private Av1Predict.Place PlaceOf(int x, int y, int k, int i, int n4, int step, int edges, bool smooth)
    {
        Av1EncoderTile f = _f;
        return new Av1Predict.Place
        {
            HasLeft = x + k > 0, HasTop = y + i > 0,
            HasTopRight = !((i > 0 || (edges & EdgeFlags.Top444) == 0) && k + step >= n4),
            HasBottomLeft = !(k > 0 || ((edges & EdgeFlags.Left444) == 0 && i + step >= n4)),
            TileWidth = (f.Width4 - x - k) * 4, TileHeight = (f.Height4 - y - i) * 4,
            FrameWidth = (f.FrameWidth4 - x - k) * 4, FrameHeight = (f.FrameHeight4 - y - i) * 4,
            FilterEdges = true, Smooth = smooth, BitDepth = f.BitDepth,
        };
    }

    private static readonly byte[] s_modeOrder =
    [
        PredictionMode.Dc, PredictionMode.Smooth, PredictionMode.Paeth, PredictionMode.Vertical, PredictionMode.Horizontal,
        PredictionMode.SmoothV, PredictionMode.SmoothH, PredictionMode.DownLeft, PredictionMode.DownRight, PredictionMode.VerticalRight,
        PredictionMode.HorizontalDown, PredictionMode.HorizontalUp, PredictionMode.VerticalLeft,
    ];

    /// <summary>Finds the best way to code a block undivided; leaves it in <see cref="_none"/>.</summary>
    private void Whole(int level, int node, int x, int y)
    {
        Av1EncoderTile f = _f;
        Av1Picture coded = f.Coded, source = f.Source;
        int n4 = 32 >> level, n = n4 * 4, ly = y & 15, size = SquareSize(level), depth = f.BitDepth;
        int stride = coded.Strides[0], at = f.At(coded, 0, x, y), sStride = source.Strides[0], sAt = f.At(source, 0, x, y);
        ushort[] plane = coded.Planes[0];
        ReadOnlySpan<ushort> pixels = source.Planes[0].AsSpan(sAt);
        int edges = Av1Tables.Edges64[level][node * Av1Tables.EdgeStride];
        int aboveMode = f.Above.Mode[x], leftMode = _left.Mode[ly];
        bool smooth = Av1SyntaxContext.IsSmooth(aboveMode) || Av1SyntaxContext.IsSmooth(leftMode);
        Av1Predict.Place place = PlaceOf(x, y, 0, 0, n4, n4, edges, smooth);
        ReadOnlySpan<ushort> of = _costs.Of;
        ReadOnlySpan<ushort> modeCost = of.Slice(Av1Cdf.YMode + (Av1Tables.IntraModeContext[aboveMode] * 5 + Av1Tables.IntraModeContext[leftMode]) * 16, 16);

        // All modes by the Hadamard transform.
        bool thorough = f.Effort >= 6;
        int keep = f.Effort switch { >= 6 => 5, >= 2 => 3, 1 => 2, _ => 1 };
        Span<Choice> choices = _choices.AsSpan(0, keep);
        choices.Fill(new Choice { Cost = float.MaxValue });
        var search = new Search { Place = place, ModeCost = modeCost, Plane = plane, Pixels = pixels, At = at, Stride = stride, SourceStride = sStride, N = n };
        int bestDirection = 0;
        float bestDirectionCost = float.MaxValue;
        foreach (byte mode in s_modeOrder.AsSpan(0, f.Effort == 0 ? 5 : 13))
        {
            float c = Try(in search, mode, 0, choices);
            if (Av1SyntaxContext.IsDirectional(mode) && c < bestDirectionCost) (bestDirection, bestDirectionCost) = (mode, c);
        }
        if (f.Effort > 0 && bestDirectionCost < choices[keep - 1].Cost * 1.1f)
        {
            float down = Try(in search, bestDirection, -2, choices), up = Try(in search, bestDirection, 2, choices);
            if (Math.Min(down, up) > bestDirectionCost)
            {
                Try(in search, bestDirection, -1, choices);
                Try(in search, bestDirection, 1, choices);
            }
            else
            {
                int side = down < up ? -1 : 1;
                Try(in search, bestDirection, side, choices);
                Try(in search, bestDirection, 3 * side, choices);
            }
        }

        // The best ones by the real transform.
        int tx = Av1Tables.MaxTransformForBlock[size * 4], max = Av1Tables.TransformInfo[tx * 8 + 5], logTx = Av1Tables.TransformInfo[tx * 8 + 2];
        int sizeContext = (_left.TxIntra[ly] > logTx ? 1 : 0) + (f.Above.TxIntra[x] > logTx ? 1 : 0);
        ReadOnlySpan<ushort> sizeCost = of.Slice(Av1Cdf.TxSize + ((max - 1) * 3 + sizeContext) * 4, 4);
        ReadOnlySpan<ushort> skipCost = of.Slice(Av1Cdf.Skip + (f.Above.Skip[x] + _left.Skip[ly]) * 2, 2);
        Span<byte> above = f.Above.Levels[0].AsSpan(x, n4), left = _left.Levels[0].AsSpan(ly, n4);
        int dcSign = Av1SyntaxContext.DcSign(above, left);
        float best = float.MaxValue, bestEnergy = 0;
        int bestType = 0, bestCount = 0, bestChoice = 0, firstType = 0;
        for (int i = 0; i < choices.Length; i++)
        {
            ref Choice c = ref choices[i];
            if (c.Cost == float.MaxValue || c.Cost > choices[0].Cost * (thorough ? 1.25f : 1.1f)) break;
            Av1Predict.Predict(plane, at, stride, n, n, c.Mode, c.Angle, in place, _edges, _scratch);
            Difference(pixels, sStride, plane.AsSpan(at), stride, n, n);
            float energy = Av1BlockMath.Energy(_residual.AsSpan(0, n * n)), modeBits = (c.Bits + sizeCost[0]) * _lambda;
            ReadOnlySpan<byte> types = i == 0 || thorough ? Types(max, c.Mode) : firstType == 0 ? [TxType.DctDct] : [TxType.DctDct, (byte)firstType];
            foreach (byte type in types)
            {
                float cost = Trial(tx, type, c.Mode, 0, dcSign, 0, out int count) + modeBits;
                if (count == 0) cost += skipCost[1] * _lambda;
                else cost += skipCost[0] * _lambda;
                if (cost + energy >= best)
                {
                    if (count == 0 && type == TxType.DctDct && !thorough) break;
                    continue;
                }
                (best, bestType, bestCount, bestChoice, bestEnergy, _bestRate) = (cost + energy, type, count, i, energy, _lastRate);
                (_coefficients, _best) = (_best, _coefficients);
                if (count == 0 && type == TxType.DctDct && !thorough) break;
            }
            if (i == 0) firstType = bestType;
        }

        // The hasty search does not compare: blocks that need many bits are divided.
        if (level < 4 && IsHasty(level) && !f.Screen && bestCount != 0 && _bestRate > (level == 3 ? 1 : 0.6f) * n * n * Av1Costs.Bit)
        {
            _wholeCost = float.PositiveInfinity;
            return;
        }

        Candidate none = _none[level];
        int colors = 0;
        Choice chosen = choices[bestChoice];
        if (f.Screen)
        {
            int kind = 2 * (5 - level) - 2;
            ReadOnlySpan<ushort> use = of.Slice(Av1Cdf.PaletteY + (kind * 3 + (f.Above.Palette[x] != 0 ? 1 : 0) + (_left.Palette[ly] != 0 ? 1 : 0)) * 2, 2);
            if (chosen.Mode == PredictionMode.Dc)
            {
                best += use[0] * _lambda;
                chosen.Bits += use[0];
            }
            colors = _palette.Count(pixels, default, sStride, n, n);
            if (colors > 1)
            {
                Span<ushort> cache = stackalloc ushort[16];
                cache = cache[..Av1Palette.Cache(f.Above, _left, x, ly, 0, cache)];
                int limit = Math.Min(colors, Av1Palette.Most);
                colors = 0;
                for (int k = limit; k >= 2; k--)
                {
                    int found = _palette.Cluster(k, n * n);
                    if (found < 2) break;
                    int spent = modeCost[PredictionMode.Dc] + use[1] + Av1Palette.ColorCost(_palette.Colors, found, 0, kind, cache, depth, of) + _palette.MapCost(0, found, n, n, of);
                    float fixedCost = (spent + sizeCost[0]) * _lambda;
                    if (fixedCost + skipCost[1] * _lambda >= best) continue;
                    Av1Palette.Paint(_palette.Colors, _palette.Map, n, plane.AsSpan(at), stride, n, n);
                    Difference(pixels, sStride, plane.AsSpan(at), stride, n, n);
                    float energy = Av1BlockMath.Energy(_residual.AsSpan(0, n * n));
                    bool better = false;
                    foreach (byte type in Types(max, PredictionMode.Dc))
                    {
                        float cost = Trial(tx, type, PredictionMode.Dc, 0, dcSign, 0, out int count) + fixedCost + skipCost[count == 0 ? 1 : 0] * _lambda;
                        if (cost + energy >= best) continue;
                        (best, bestType, bestCount, bestEnergy) = (cost + energy, type, count, energy);
                        (_coefficients, _best) = (_best, _coefficients);
                        better = true;
                    }
                    if (!better) continue;
                    colors = found;
                    chosen = new Choice { Mode = PredictionMode.Dc, Bits = spent };
                    _palette.Colors.CopyTo(none.Colors);
                    _palette.Map.AsSpan(0, n * n).CopyTo(none.Map);
                }
            }
            else colors = 0;
        }

        ref Av1CodedBlock b = ref none.Block;
        b = new Av1CodedBlock { X = (ushort)x, Y = (ushort)y, Level = (byte)level, YMode = (byte)chosen.Mode, YAngle = (sbyte)chosen.Angle, Tx = (byte)tx, PaletteY = (byte)colors };
        Span<int> stream = none.Stream;
        // The final levels of the chosen one.
        if (colors != 0) Av1Palette.Paint(none.Colors, none.Map, n, plane.AsSpan(at), stride, n, n);
        else Av1Predict.Predict(plane, at, stride, n, n, chosen.Mode, chosen.Angle, in place, _edges, _scratch);
        float finalCost = Finish(ref stream, tx, bestType, chosen.Mode, 0, dcSign, 0, bestCount, plane.AsSpan(at), stride, above, left, none.Above, none.Left, out int used);
        float bits = (chosen.Bits + sizeCost[0] + (used == 0 ? skipCost[1] - of[Av1Cdf.CoefSkip + Av1Tables.TransformInfo[tx * 8 + 7] * 26 + 1] : skipCost[0])) * _lambda;
        none.StreamLength = none.Stream.Length - stream.Length;
        _wholeCost = finalCost + bestEnergy + bits;
        b.LumaSkip = used == 0;
        Av1BlockMath.Copy(plane.AsSpan(at), stride, none.Pixels, n, n, n);

        if (used == 0 || level == 1 || f.Effort == 0) return;
        // Below blocks of 8x8 nothing else offers smaller transforms.
        if (!thorough && level < 4) return;
        Divided(level, x, y, in chosen, tx, edges, smooth, pixels, sizeCost, skipCost);
    }

    /// <summary>The chosen mode with transforms of half the size, each predicted from the ones before.</summary>
    private void Divided(int level, int x, int y, in Choice chosen, int tx, int edges, bool smooth, ReadOnlySpan<ushort> pixels, ReadOnlySpan<ushort> sizeCost,
        ReadOnlySpan<ushort> skipCost)
    {
        Av1EncoderTile f = _f;
        Candidate c = _split[level];
        bool thorough = _f.Effort >= 6;
        int n4 = 32 >> level, n = n4 * 4, ly = y & 15, stride = f.Coded.Strides[0], at = f.At(f.Coded, 0, x, y), sStride = f.Source.Strides[0];
        ushort[] plane = f.Coded.Planes[0];
        int sub = Av1Tables.TransformInfo[tx * 8 + 6], step = Av1Tables.TransformInfo[sub * 8], w = step * 4;
        f.Above.Levels[0].AsSpan(x, n4).CopyTo(c.Above);
        _left.Levels[0].AsSpan(ly, n4).CopyTo(c.Left);
        Span<int> stream = c.Stream;
        float cost = (chosen.Bits + sizeCost[1] + skipCost[0]) * _lambda;
        int any = 0;
        for (int i = 0; i < n4; i += step)
            for (int k = 0; k < n4; k += step)
            {
                Av1Predict.Place place = PlaceOf(x, y, k, i, n4, step, edges, smooth);
                int to = at + (i * stride + k) * 4;
                Candidate whole = _none[level];
                if (whole.Block.PaletteY != 0) Av1Palette.Paint(whole.Colors, whole.Map.AsSpan((i * n + k) * 4), n, plane.AsSpan(to), stride, w, w);
                else Av1Predict.Predict(plane, to, stride, w, w, chosen.Mode, chosen.Angle, in place, _edges, _scratch);
                Difference(pixels[((i * sStride + k) * 4)..], sStride, plane.AsSpan(to), stride, w, w);
                float energy = Av1BlockMath.Energy(_residual.AsSpan(0, w * w));
                Span<byte> above = c.Above.AsSpan(k, step), left = c.Left.AsSpan(i, step);
                int dcSign = Av1SyntaxContext.DcSign(above, left), skip = Av1SyntaxContext.LumaSkip(above, left);
                float best = float.MaxValue;
                int bestType = 0, bestCount = 0;
                foreach (byte type in Types(Av1Tables.TransformInfo[sub * 8 + 5], chosen.Mode))
                {
                    float one = Trial(sub, type, chosen.Mode, 0, dcSign, skip, out int count);
                    if (one >= best) continue;
                    (best, bestType, bestCount) = (one, type, count);
                    (_coefficients, _best) = (_best, _coefficients);
                    if (count == 0 && type == TxType.DctDct && !thorough) break;
                }
                cost += energy + Finish(ref stream, sub, bestType, chosen.Mode, 0, dcSign, skip, bestCount, plane.AsSpan(to), stride, above, left, above, left, out int coded);
                any |= coded;
                if (cost >= _wholeCost) return;
            }
        if (any == 0) return;
        c.StreamLength = c.Stream.Length - stream.Length;
        Candidate none = _none[level];
        if (none.Block.PaletteY != 0)
        {
            none.Colors.CopyTo(c.Colors);
            none.Map.CopyTo(c.Map);
        }
        c.Block = none.Block with { Tx = (byte)sub, LumaSkip = false };
        _wholeCost = cost;
        Av1BlockMath.Copy(plane.AsSpan(at), stride, c.Pixels, n, n, n);
        (_none[level], _split[level]) = (c, none);
    }

    private ref struct Search
    {
        public Av1Predict.Place Place;
        public ReadOnlySpan<ushort> ModeCost, Pixels;
        public ushort[] Plane;
        public int At, Stride, SourceStride, N;
    }

    /// <summary>Cost of a mode by the Hadamard transform; keeps the best ones sorted.</summary>
    private float Try(in Search s, int mode, int angle, Span<Choice> choices)
    {
        Av1Predict.Predict(s.Plane, s.At, s.Stride, s.N, s.N, mode, angle, in s.Place, _edges, _scratch);
        int bits = s.ModeCost[mode];
        if (Av1SyntaxContext.IsDirectional(mode)) bits += _costs.Of[Av1Cdf.AngleDelta + (mode - 1) * 8 + angle + 3];
        float cost = Av1BlockMath.Satd(s.Pixels, s.SourceStride, s.Plane.AsSpan(s.At), s.Stride, s.N, _f.BitDepth) + bits * _modeLambda;
        int at = choices.Length;
        while (at > 0 && cost < choices[at - 1].Cost) at--;
        if (at == choices.Length) return cost;
        for (int i = choices.Length - 1; i > at; i--) choices[i] = choices[i - 1];
        choices[at] = new Choice { Mode = mode, Angle = angle, Bits = bits, Cost = cost };
        return cost;
    }

    private void Difference(ReadOnlySpan<ushort> source, int sourceStride, ReadOnlySpan<ushort> prediction, int stride, int w, int h)
    {
        Av1BlockMath.Subtract(source, sourceStride, prediction, stride, w, h, _residual);
        _forward.Reset();
    }

    /// <summary>
    /// Transforms <see cref="_residual"/> and estimates the change of the cost, coefficients included, against no coefficients
    /// at no cost. The coefficients are left in <see cref="_coefficients"/>.
    /// </summary>
    private float Trial(int tx, int type, int mode, int plane, int dcSign, int skipContext, out int count)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int kind = Av1Tables.TxTypeClass[type], chroma = plane == 0 ? 0 : 1;
        (int horizontal, int vertical) = Directions(type);
        _forward.Run(_residual, t[0] * 4, t[0] * 4, t[1] * 4, horizontal, vertical, _coefficients);
        Av1Quantizer.Layout l = Av1Quantizer.For(tx, kind);
        count = _quantizer.Quantize(_coefficients, tx, l, 0.4f, out float gain);
        ReadOnlySpan<ushort> skip = _costs.Of.AsSpan(Av1Cdf.CoefSkip + (t[7] * 13 + skipContext) * 2, 2);
        if (count == 0) return skip[1] * _lambda;
        _lastRate = _quantizer.Rate(tx, l, kind, chroma, count, dcSign, _coefficients[0] < 0);
        int rate = _lastRate + skip[0] + (plane == 0 ? TypeCost(t, type, mode) : 0);
        return gain + rate * _lambda;
    }

    /// <summary>Transform types worth trying.</summary>
    private ReadOnlySpan<byte> Types(int max, int mode)
    {
        ReadOnlySpan<byte> all = [TxType.DctDct, TxType.AdstAdst, TxType.AdstDct, TxType.DctAdst, TxType.Identity, TxType.VDct, TxType.HDct];
        if (max > 2) return all[..1];
        if (_f.Effort >= 2) return all[..(max == 2 ? 5 : 7)];
        // The type that belongs to the mode; the levels of the only trial can be kept then.
        if (_f.Effort == 0) return Av1Tables.TxTypeFromUvMode.Slice(mode, 1);
        return Av1Tables.TxTypeFromUvMode[mode] switch
        {
            TxType.DctDct => all[..1],
            TxType.AdstAdst => all[..2],
            TxType.AdstDct => [TxType.DctDct, TxType.AdstDct],
            _ => [TxType.DctDct, TxType.DctAdst],
        };
    }

    /// <summary>Rate of the coefficients in the last trial.</summary>
    private int _lastRate, _bestRate;

    private int TypeCost(ReadOnlySpan<byte> t, int type, int mode)
    {
        if (t[5] + 1 >= 4) return 0;
        int min = t[4];
        ReadOnlySpan<ushort> of = _costs.Of;
        return min == 2 ? of[Av1Cdf.TxTypeIntra2 + (min * 13 + mode) * 8 + Av1Tables.TxTypesPerSet[..5].IndexOf((byte)type)]
            : of[Av1Cdf.TxTypeIntra1 + (min * 13 + mode) * 8 + Av1Tables.TxTypesPerSet.Slice(5, 7).IndexOf((byte)type)];
    }

    private static (int Horizontal, int Vertical) Directions(int type) => type switch
    {
        TxType.DctDct => (0, 0), TxType.AdstDct => (0, 1), TxType.DctAdst => (1, 0), TxType.AdstAdst => (1, 1), TxType.Identity => (3, 3),
        TxType.VDct => (3, 0), _ => (0, 3),
    };

    /// <summary>
    /// Settles the levels of the coefficients in <see cref="_best"/>, appends them to the candidate's stream and adds their
    /// transform to the prediction. Returns the change of the cost like <see cref="Trial"/>.
    /// </summary>
    private float Finish(ref Span<int> output, int tx, int type, int mode, int plane, int dcSign, int skipContext, int count, Span<ushort> d, int stride,
        ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, Span<byte> aboveAfter, Span<byte> leftAfter, out int coded)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        ReadOnlySpan<ushort> skip = _costs.Of.AsSpan(Av1Cdf.CoefSkip + (t[7] * 13 + skipContext) * 2, 2);
        int kind = Av1Tables.TxTypeClass[type];
        Av1Quantizer.Layout l = Av1Quantizer.For(tx, kind);
        coded = 0;
        float gain = 0;
        int rate = 0;
        if (count != 0)
        {
            if (_f.Effort == 0)
            {
                coded = _quantizer.Quantize(_best, tx, l, 0.4f, out gain);
                if (coded != 0) rate = plane == 0 ? _lastRate : _quantizer.Rate(tx, l, kind, 1, coded, dcSign, _best[0] < 0);
            }
            else
            {
                coded = _quantizer.Quantize(_best, tx, l, 0.5f, out _);
                coded = _quantizer.Optimize(_best, tx, l, kind, plane == 0 ? 0 : 1, coded, dcSign, out gain, out rate);
            }
            rate += skip[0] + (plane == 0 ? TypeCost(t, type, mode) : 0);
            if (coded != 0 && gain + rate * _lambda >= skip[1] * _lambda) coded = 0;
        }
        Span<int> stream = output;
        stream[0] = coded | (coded != 0 ? type : 0) << 12;
        output = output[(1 + coded)..];
        if (coded == 0)
        {
            aboveAfter[..t[0]].Fill(0x40);
            leftAfter[..t[1]].Fill(0x40);
            return skip[1] * _lambda;
        }
        ReadOnlySpan<ushort> levels = _quantizer.Levels, scan = l.Scan;
        ReadOnlySpan<float> c = _best;
        stream = stream.Slice(1, coded);
        int sum = 0;
        for (int i = 0; i < stream.Length; i++)
        {
            int rc = scan[i], v = levels[rc];
            sum += v;
            stream[i] = c[rc] < 0 ? -v : v;
        }
        byte level = Av1SyntaxContext.Level(sum, stream[0]);
        aboveAfter[..t[0]].Fill(level);
        leftAfter[..t[1]].Fill(level);
        int n = _quantizer.Dequantize(_best, tx, l, coded, _dequantized);
        _inverse.Add(d, stride, tx, type, _dequantized.AsSpan(0, n), _f.BitDepth);
        return gain + rate * _lambda;
    }
}
