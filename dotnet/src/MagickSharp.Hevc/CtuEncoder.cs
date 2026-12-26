using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Heif;
using static MagickSharp.Coders.Lossy.CodecSimd;

namespace MagickSharp.Coders.Hevc;

/// <summary>What the threads that encode a picture share: planes after coding, and what later blocks look up in earlier ones.</summary>
internal sealed class EncoderPicture : IDisposable
{
    /// <summary>Coding tree blocks of 32x32: with a largest transform of that size, 64 would only save a flag.</summary>
    public const int CtbLog2 = 5, CtbSize = 32;

    public readonly YuvPicture Source;
    /// <summary>Size in the bitstream: a multiple of 8.</summary>
    public readonly int Width, Height, WidthInCtbs, HeightInCtbs, Stride4, Stride8;
    public readonly int Components, ShiftX, ShiftY, Depth, BaseQp;
    /// <summary>For both chroma components. The original's encoder has this offset when chroma is as large as luma.</summary>
    public readonly int ChromaQpOffset;
    public readonly bool Lossless, Adaptive, Sao;
    /// <summary>Luma mode of each 4x4 block, quadtree depth of each 8x8 block.</summary>
    public readonly byte[] Modes, Depths;
    public readonly SaoParameters[] SaoOf;
    private readonly ushort[][] _planes = new ushort[3][];
    private readonly int[] _strides = new int[3];

    public EncoderPicture(YuvPicture source, int qp, bool lossless, bool adaptive)
    {
        (Source, BaseQp, Lossless, Adaptive, Sao) = (source, qp, lossless, adaptive, !lossless);
        ChromaQpOffset = !lossless && source.Chroma == ChromaFormat.Yuv444 ? 6 : 0;
        Width = source.Width + 7 & ~7;
        Height = source.Height + 7 & ~7;
        WidthInCtbs = Width + CtbSize - 1 >> CtbLog2;
        HeightInCtbs = Height + CtbSize - 1 >> CtbLog2;
        (Stride4, Stride8) = (WidthInCtbs * 8, WidthInCtbs * 4);
        (Components, ShiftX, ShiftY, Depth) = (source.IsMonochrome ? 1 : 3, source.ShiftX, source.ShiftY, source.LumaDepth);
        for (int c = 0; c < Components; c++)
        {
            _strides[c] = WidthInCtbs * CtbSize >> (c == 0 ? 0 : ShiftX);
            _planes[c] = ArrayPool<ushort>.Shared.Rent(_strides[c] * (HeightInCtbs * CtbSize >> (c == 0 ? 0 : ShiftY)));
        }
        Modes = ArrayPool<byte>.Shared.Rent(Stride4 * HeightInCtbs * 8);
        Depths = ArrayPool<byte>.Shared.Rent(Stride8 * HeightInCtbs * 4);
        SaoOf = ArrayPool<SaoParameters>.Shared.Rent(WidthInCtbs * HeightInCtbs);
        SaoOf.AsSpan(0, WidthInCtbs * HeightInCtbs).Clear();
    }

    public ushort[] Plane(int c) => _planes[c];
    public int Stride(int c) => _strides[c];

    public void Dispose()
    {
        for (int c = 0; c < Components; c++) ArrayPool<ushort>.Shared.Return(_planes[c]);
        ArrayPool<byte>.Shared.Return(Modes);
        ArrayPool<byte>.Shared.Return(Depths);
        ArrayPool<SaoParameters>.Shared.Return(SaoOf);
    }
}

/// <summary>Decides how to code each coding tree unit, and codes it. One per thread.</summary>
internal sealed class CtuEncoder
{
    private const int Size = EncoderPicture.CtbSize, CtbLog2 = EncoderPicture.CtbLog2;

    private readonly EncoderPicture _picture;
    private readonly ChromaFormat _chroma;
    private readonly int _depth;
    private readonly bool _lossless;
    private readonly Quantizer _quantizer = new();

    /// <summary>State of the arithmetic coder's contexts, and the copy that the decisions work with.</summary>
    public readonly byte[] Contexts = new byte[HevcTables.ContextCount];
    private readonly byte[] _trial = new byte[HevcTables.ContextCount], _kept = new byte[HevcTables.ContextCount];

    // The current CTU.
    private readonly ushort[][] _source = [new ushort[Size * Size], new ushort[Size * Size], new ushort[Size * Size]];
    private int _ctbX, _ctbY, _qp, _qpC;
    private bool _hasLeft, _hasAbove, _hasAboveRight;
    private float _lambda, _lambdaC, _rootLambda;

    /// <summary>How a CTU is coded. Blocks are found by their number in z-order: units of 4x4 luma samples, or 8x8 ones.</summary>
    private sealed class Choice
    {
        public readonly byte[] LumaModes = new byte[64], ChromaCodes = new byte[64], Coded = new byte[64];
        public readonly byte[] Depths = new byte[16];
        public readonly bool[] Split = new bool[16];
        // The levels of a block are together, from its number on.
        public readonly short[][] Levels = [new short[Size * Size], new short[Size * Size], new short[Size * Size]];
    }

    /// <summary>What an undivided block was, while its division is tried.</summary>
    private sealed class Saved
    {
        public readonly Choice Choice = new();
        public readonly byte[] Contexts = new byte[HevcTables.ContextCount], Start = new byte[HevcTables.ContextCount];
        public readonly ushort[][] Samples = [new ushort[Size * Size], new ushort[Size * Size], new ushort[Size * Size]];
    }

    private readonly Choice _choice = new();
    private readonly Saved[] _saved = [new(), new(), new()];

    private readonly ushort[] _above = new ushort[IntraPrediction.BorderLength], _left = new ushort[IntraPrediction.BorderLength];
    private readonly ushort[] _smoothAbove = new ushort[IntraPrediction.BorderLength], _smoothLeft = new ushort[IntraPrediction.BorderLength];
    private readonly ushort[] _prediction = new ushort[Size * Size], _sourceBlock = new ushort[Size * Size], _bestSamples = new ushort[Size * Size];
    private readonly short[] _residual = new short[Size * Size], _coefficients = new short[Size * Size], _levels = new short[Size * Size], _scratch = new short[Size * Size];
    private readonly short[] _bestLevels = new short[Size * Size];
    private readonly byte[] _bestContexts = new byte[HevcTables.ContextCount];

    public CtuEncoder(EncoderPicture picture)
    {
        _picture = picture;
        (_chroma, _depth, _lossless) = (picture.Source.Chroma, picture.Depth, picture.Lossless);
    }

    /// <summary>The QP of the current CTU without the offset for the bit depth.</summary>
    public int Qp => _qp - 6 * (_depth - 8);

    /// <summary>Loads a CTU, chooses its QP and decides about it.</summary>
    public void Decide(int column, int row)
    {
        EncoderPicture p = _picture;
        (_ctbX, _ctbY) = (column << CtbLog2, row << CtbLog2);
        (_hasLeft, _hasAbove, _hasAboveRight) = (column > 0, row > 0, row > 0 && column + 1 < p.WidthInCtbs);
        for (int c = 0; c < p.Components; c++) LoadSource(c);
        int qp = p.BaseQp + (p.Adaptive ? QpOffset() : 0), depthOffset = 6 * (_depth - 8);
        qp = Math.Clamp(qp, 0, 51);
        _qp = qp + depthOffset;
        _qpC = HevcTables.ChromaQp(Math.Min(qp + p.ChromaQpOffset, 57), _chroma == ChromaFormat.Yuv420) + depthOffset;
        _lambda = _lossless ? 1 : Lambda(_qp);
        _lambdaC = _lossless ? 1 : Lambda(_qpC);
        _rootLambda = MathF.Sqrt(_lambda);
        Contexts.CopyTo(_trial, 0);
        DecideTree(_ctbX, _ctbY, CtbLog2, 0);
        if (p.Sao) SaoCoder.Decide(p, _source, column, row, _lambda, _lambdaC);
    }

    private static float Lambda(int qp) => (float)(0.57 * Math.Pow(2, (qp - 12) / 3.0));

    private void LoadSource(int c)
    {
        YuvPicture s = _picture.Source;
        int shiftX = c == 0 ? 0 : _picture.ShiftX, shiftY = c == 0 ? 0 : _picture.ShiftY, width = Size >> shiftX, height = Size >> shiftY;
        int x0 = _ctbX >> shiftX, y0 = _ctbY >> shiftY, inside = Math.Clamp(s.PlaneWidth(c) - x0, 0, width);
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<ushort> from = s.Row(c, Math.Min(y0 + y, s.PlaneHeight(c) - 1));
            Span<ushort> to = _source[c].AsSpan(y * Size, width);
            if (inside > 0) from.Slice(x0, inside).CopyTo(to);
            to[inside..].Fill(from[^1]);
        }
    }

    /// <summary>
    /// Flat areas get a lower QP and busy ones a higher one. The line was fitted to what the original's encoder does: the
    /// offset against the mean logarithm of the variances of the 16x16 blocks.
    /// </summary>
    private int QpOffset()
    {
        ReadOnlySpan<ushort> s = _source[0];
        double sum = 0;
        for (int y = 0; y < Size; y += 16)
            for (int x = 0; x < Size; x += 16)
            {
                long total = 0, squares = 0;
                for (int j = 0; j < 16; j++)
                    foreach (ushort v in s.Slice((y + j) * Size + x, 16)) { total += v; squares += v * v; }
                double energy = squares - total * total / 256.0;
                sum += Math.Log2(energy / (1 << 2 * (_depth - 8)) + 1);
            }
        return (int)Math.Round(Math.Min(sum / 4 * 1.05 - 17.8, 4));
    }

    // ---- Decisions

    /// <summary>Position in z-order of a 4x4 unit of the CTB.</summary>
    private int Order(int x, int y) => HevcTables.ZOrder[(y - _ctbY >> 2) * 16 + (x - _ctbX >> 2)];

    /// <summary>What a part may cost at most when the whole may cost <paramref name="limit"/>, with room for rounding.</summary>
    private static float Rest(float limit, float used) => limit - used + limit * 1e-5f;

    /// <summary>Decides about a node of the quadtree. The contexts for trials are left as after coding it.</summary>
    /// <param name="limit">With a cost above this the node is of no use: the decision may then be left unfinished.</param>
    private float DecideTree(int x, int y, int log2, int depth, float limit = float.PositiveInfinity)
    {
        EncoderPicture p = _picture;
        if (x >= p.Width || y >= p.Height) return 0;
        int size = 1 << log2, half = size >> 1;
        if (x + size > p.Width || y + size > p.Height)
        {
            float sum = 0;
            for (int i = 0; i < 4 && sum <= limit; i++) sum += DecideTree(x + (i & 1) * half, y + (i >> 1) * half, log2 - 1, depth + 1, Rest(limit, sum));
            return sum;
        }

        BitCounter bits = default;
        if (log2 == 3) return DecideSmallest(x, y, depth, limit);

        Saved saved = _saved[depth];
        ref byte flag = ref _trial[HevcTables.SplitCu + SplitContext(x, y, depth)];
        _trial.CopyTo(saved.Start, 0);
        bits.Bit(ref flag, 0);
        float whole = bits.Total * _lambda / BitCounter.One + DecideUnit(x, y, log2, depth, false, out bool coded, limit);
        // Nothing left to win where nothing but the prediction is needed.
        if (!coded && !_lossless) return whole;
        float bound = Math.Min(whole, limit);
        if (whole <= limit) Save(saved, x, y, log2);
        saved.Start.CopyTo(_trial, 0);
        bits = default;
        bits.Bit(ref flag, 1);
        float parts = bits.Total * _lambda / BitCounter.One;
        for (int i = 0; i < 4 && parts < bound; i++) parts += DecideTree(x + (i & 1) * half, y + (i >> 1) * half, log2 - 1, depth + 1, Rest(bound, parts));
        if (parts < bound) return parts;
        if (whole <= limit) Restore(saved, x, y, log2, depth);
        return whole;
    }

    /// <summary>A block of 8x8: one prediction, or four of 4x4.</summary>
    private float DecideSmallest(int x, int y, int depth, float limit)
    {
        Saved saved = _saved[2];
        _trial.CopyTo(saved.Start, 0);
        float whole = DecideUnit(x, y, 3, depth, false, out bool coded, limit);
        if (!coded && !_lossless) return whole;
        float bound = Math.Min(whole, limit);
        if (whole <= limit) Save(saved, x, y, 3);
        saved.Start.CopyTo(_trial, 0);
        float parts = DecideUnit(x, y, 3, depth, true, out _, bound);
        if (parts < bound) return parts;
        if (whole <= limit) Restore(saved, x, y, 3, depth);
        return whole;
    }

    private void Save(Saved to, int x, int y, int log2)
    {
        _trial.CopyTo(to.Contexts, 0);
        Copy(_choice, to.Choice, Order(x, y), log2);
        for (int c = 0; c < _picture.Components; c++) CopySamples(_picture.Plane(c), to.Samples[c], c, x, y, log2, true);
    }

    private void Restore(Saved from, int x, int y, int log2, int depth)
    {
        from.Contexts.CopyTo(_trial, 0);
        Copy(from.Choice, _choice, Order(x, y), log2);
        for (int c = 0; c < _picture.Components; c++) CopySamples(from.Samples[c], _picture.Plane(c), c, x, y, log2, false);
        FillModes(x, y, log2, _choice.LumaModes[Order(x, y)]);
        FillDepths(x, y, log2, depth);
    }

    private void Copy(Choice from, Choice to, int order, int log2)
    {
        int units = 1 << 2 * (log2 - 2), eighths = units >> 2;
        from.LumaModes.AsSpan(order, units).CopyTo(to.LumaModes.AsSpan(order));
        from.ChromaCodes.AsSpan(order, units).CopyTo(to.ChromaCodes.AsSpan(order));
        from.Coded.AsSpan(order, units).CopyTo(to.Coded.AsSpan(order));
        from.Depths.AsSpan(order >> 2, eighths).CopyTo(to.Depths.AsSpan(order >> 2));
        from.Split.AsSpan(order >> 2, eighths).CopyTo(to.Split.AsSpan(order >> 2));
        for (int c = 0; c < _picture.Components; c++)
        {
            int perUnit = PerUnit(c);
            from.Levels[c].AsSpan(order * perUnit, units * perUnit).CopyTo(to.Levels[c].AsSpan(order * perUnit));
        }
    }

    /// <summary>Samples of a component for 4x4 of luma.</summary>
    private int PerUnit(int c) => c == 0 ? 16 : 16 >> _picture.ShiftX + _picture.ShiftY;

    private void CopySamples(ushort[] from, ushort[] to, int c, int x, int y, int log2, bool save)
    {
        int shiftX = c == 0 ? 0 : _picture.ShiftX, shiftY = c == 0 ? 0 : _picture.ShiftY, stride = _picture.Stride(c), width = 1 << log2 >> shiftX;
        int at = (y >> shiftY) * stride + (x >> shiftX);
        for (int j = 0; j < 1 << log2 >> shiftY; j++, at += stride)
            from.AsSpan(save ? at : j * Size, width).CopyTo(to.AsSpan(save ? j * Size : at));
    }

    private void FillModes(int x, int y, int log2, int mode)
    {
        int n = 1 << log2 - 2, at = (y >> 2) * _picture.Stride4 + (x >> 2);
        for (int i = 0; i < n; i++, at += _picture.Stride4) _picture.Modes.AsSpan(at, n).Fill((byte)mode);
    }

    private void FillDepths(int x, int y, int log2, int depth)
    {
        int n = 1 << log2 - 3, at = (y >> 3) * _picture.Stride8 + (x >> 3);
        for (int i = 0; i < n; i++, at += _picture.Stride8) _picture.Depths.AsSpan(at, n).Fill((byte)depth);
    }

    private int SplitContext(int x, int y, int depth)
    {
        byte[] depths = _picture.Depths;
        int at = (y >> 3) * _picture.Stride8 + (x >> 3);
        return ((x > 0 && depths[at - 1] > depth) ? 1 : 0) + ((y > 0 && depths[at - _picture.Stride8] > depth) ? 1 : 0);
    }

    /// <summary>The three most probable modes at a position (8.4.2).</summary>
    private (int, int, int) Candidates(int x, int y)
    {
        int at = (y >> 2) * _picture.Stride4 + (x >> 2);
        return SubstreamDecoder.Candidates(x > 0 ? _picture.Modes[at - 1] : 1, y > _ctbY ? _picture.Modes[at - _picture.Stride4] : 1);
    }

    /// <summary>Codes a coding unit for trial and leaves it in the picture and in _choice.</summary>
    /// <param name="coded">Whether it has any coefficients.</param>
    /// <param name="limit">Costs above this do not have to be exact, but <paramref name="coded"/> of a whole unit always is.</param>
    private float DecideUnit(int x, int y, int log2, int depth, bool split, out bool coded, float limit = float.MaxValue)
    {
        int order = Order(x, y), partLog2 = split ? log2 - 1 : log2, parts = split ? 4 : 1, transformDepth = split ? 1 : 0;
        BitCounter bits = default;
        if (_lossless) bits.Bit(ref _trial[HevcTables.TransquantBypass], 1);
        if (log2 == 3) bits.Bit(ref _trial[HevcTables.PartMode], split ? 0 : 1);
        _choice.Split.AsSpan(order >> 2, 1 << 2 * (log2 - 3)).Fill(split);
        _choice.Depths.AsSpan(order >> 2, 1 << 2 * (log2 - 3)).Fill((byte)depth);
        FillDepths(x, y, log2, depth);
        float cost = bits.Total * _lambda / BitCounter.One;
        coded = false;
        for (int i = 0; i < parts; i++)
        {
            int px = x + ((i & 1) << partLog2), py = y + ((i >> 1) << partLog2);
            cost += DecideLuma(px, py, partLog2, transformDepth, out bool any);
            coded |= any;
            if (cost > limit && (split || coded)) return cost;
        }
        if (_picture.Components == 1) return cost;
        int chromaParts = _chroma == ChromaFormat.Yuv444 ? parts : 1, chromaLog2 = _chroma == ChromaFormat.Yuv444 ? partLog2 : log2 - 1;
        for (int i = 0; i < chromaParts; i++)
        {
            int px = x + ((i & 1) << partLog2), py = y + ((i >> 1) << partLog2);
            cost += DecideChroma(px, py, chromaLog2, order + i * (chromaParts == 4 ? 1 : 0), chromaParts == 4 ? 1 : 0, chromaParts == 4 ? 1 : 1 << 2 * (log2 - 2), out bool any);
            coded |= any;
        }
        return cost;
    }

    private float DecideLuma(int x, int y, int log2, int transformDepth, out bool coded)
    {
        int size = 1 << log2, order = Order(x, y), stride = _picture.Stride(0), at = y * stride + x;
        ushort[] plane = _picture.Plane(0);
        Gather(0, x, y, log2, x, y);
        LoadBlock(0, x, y, size);
        (int c0, int c1, int c2) = Candidates(x, y);

        // First by the size of the transformed difference, then the best of them by coding.
        Span<float> bestCosts = stackalloc float[4];
        Span<int> bestModes = stackalloc int[4];
        bestCosts.Fill(float.MaxValue);
        int keep = log2 <= 3 ? 3 : 2;
        ulong seen = 0;
        int flag = _trial[HevcTables.PrevIntraPred];
        float probable = _rootLambda * (BitCounter.Costs[flag ^ 1] / (float)BitCounter.One), other = _rootLambda * (BitCounter.Costs[flag] / (float)BitCounter.One + 5);

        void Try(int mode, Span<float> costs, Span<int> modes)
        {
            if (mode < 0 || mode > 34 || (seen >> mode & 1) != 0) return;
            seen |= 1UL << mode;
            PredictLuma(mode, log2);
            float cost = Satd(_sourceBlock, _prediction, size) + (mode == c0 ? probable + _rootLambda : mode == c1 || mode == c2 ? probable + 2 * _rootLambda : other);
            for (int i = 0; i < 4; i++)
            {
                if (cost >= costs[i]) continue;
                for (int k = 3; k > i; k--) (costs[k], modes[k]) = (costs[k - 1], modes[k - 1]);
                (costs[i], modes[i]) = (cost, mode);
                break;
            }
        }

        Try(0, bestCosts, bestModes);
        Try(1, bestCosts, bestModes);
        for (int mode = 2; mode <= 34; mode += 4) Try(mode, bestCosts, bestModes);
        for (int step = 2; step > 0; step--)
        {
            int first = bestModes[0] > 1 ? bestModes[0] : bestModes[1], second = bestModes[0] > 1 && bestModes[1] > 1 ? bestModes[1] : 0;
            if (first > 1) { Try(Math.Max(first - step, 2), bestCosts, bestModes); Try(first + step, bestCosts, bestModes); }
            if (second > 1) { Try(Math.Max(second - step, 2), bestCosts, bestModes); Try(second + step, bestCosts, bestModes); }
        }
        Try(c0, bestCosts, bestModes);
        Try(c1, bestCosts, bestModes);
        Try(c2, bestCosts, bestModes);

        _trial.CopyTo(_kept, 0);
        float best = float.MaxValue;
        int bestMode = 0;
        coded = false;
        for (int i = 0; i < keep; i++)
        {
            int mode = bestModes[i];
            if (i > 0)
            {
                if (bestCosts[i] > bestCosts[0] * 1.25f) break;
                _kept.CopyTo(_trial, 0);
            }
            PredictLuma(mode, log2);
            BitCounter bits = default;
            int rank = mode == c0 ? 0 : mode == c1 ? 1 : mode == c2 ? 2 : -1;
            bits.Bit(ref _trial[HevcTables.PrevIntraPred], rank >= 0 ? 1 : 0);
            bits.Bypass(0, rank < 0 ? 5 : rank == 0 ? 1 : 2);
            bool any = CodeBlock(0, log2, mode, transformDepth, ref bits, out float error, best);
            float cost = error + bits.Total * _lambda / BitCounter.One;
            if (cost >= best) continue;
            (best, bestMode, coded) = (cost, mode, any);
            _trial.CopyTo(_bestContexts, 0);
            _levels.AsSpan(0, size * size).CopyTo(_bestLevels);
            _prediction.AsSpan(0, size * size).CopyTo(_bestSamples);
        }
        _bestContexts.CopyTo(_trial, 0);
        for (int j = 0; j < size; j++) _bestSamples.AsSpan(j * size, size).CopyTo(plane.AsSpan(at + j * stride));
        if (coded) _bestLevels.AsSpan(0, size * size).CopyTo(_choice.Levels[0].AsSpan(order * 16));
        int units = 1 << 2 * (log2 - 2);
        _choice.LumaModes.AsSpan(order, units).Fill((byte)bestMode);
        _choice.Coded.AsSpan(order, units).Fill((byte)(coded ? 1 : 0));
        FillModes(x, y, log2, bestMode);
        return best;
    }

    private void PredictLuma(int mode, int log2)
    {
        bool smooth = Smoothed(mode, log2);
        IntraPrediction.Predict(_prediction, 1 << log2, smooth ? _smoothAbove : _above, smooth ? _smoothLeft : _left, log2, mode, log2 < 5, true, _depth);
    }

    private static bool Smoothed(int mode, int log2)
        => log2 > 2 && mode != 1 && Math.Min(Math.Abs(mode - 26), Math.Abs(mode - 10)) > (log2 == 3 ? 7 : log2 == 4 ? 1 : 0);

    /// <param name="x">Position in luma samples.</param>
    /// <param name="units">4x4 luma blocks that this decision is for.</param>
    private float DecideChroma(int x, int y, int log2, int order, int transformDepth, int units, out bool coded)
    {
        int size = 1 << log2, blocks = _chroma == ChromaFormat.Yuv422 ? 2 : 1, luma = _choice.LumaModes[order];
        bool is422 = _chroma == ChromaFormat.Yuv422;
        // By the size of the transformed difference of the first blocks: the two best of the five ways.
        Span<float> rough = stackalloc float[5];
        rough.Clear();
        for (int c = 1; c < 3; c++)
        {
            int cx = x >> _picture.ShiftX, cy = y >> _picture.ShiftY;
            Gather(c, cx, cy, log2, x, y);
            LoadBlock(c, cx, cy, size);
            for (int code = 0; code < 5; code++)
            {
                PredictChroma(SubstreamDecoder.ChromaMode(code, luma, is422), log2);
                rough[code] += Satd(_sourceBlock, _prediction, size);
            }
        }
        float rootC = MathF.Sqrt(_lambdaC);
        int second = 0;
        for (int code = 0; code < 4; code++)
        {
            rough[code] += 2 * rootC;
            if (rough[code] < rough[second]) second = code;
        }

        _trial.CopyTo(_kept, 0);
        float best = float.MaxValue;
        coded = false;
        int perUnit = PerUnit(1);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int code = attempt == 0 == rough[4] <= rough[second] ? 4 : second;
            if (attempt == 1)
            {
                if (rough[code] > rough[code == 4 ? second : 4] * 1.2f) break;
                _kept.CopyTo(_trial, 0);
            }
            int mode = SubstreamDecoder.ChromaMode(code, luma, is422), flags = 0;
            BitCounter bits = default;
            bits.Bit(ref _trial[HevcTables.ChromaPredMode], code == 4 ? 0 : 1);
            if (code != 4) bits.Bypass(0, 2);
            float cost = 0;
            for (int c = 1; c < 3; c++)
                for (int i = 0; i < blocks; i++)
                {
                    int cx = x >> _picture.ShiftX, cy = (y >> _picture.ShiftY) + (i << log2);
                    Gather(c, cx, cy, log2, x, y + (i << log2 + _picture.ShiftY));
                    LoadBlock(c, cx, cy, size);
                    PredictChroma(mode, log2);
                    bool any = CodeBlock(c, log2, mode, transformDepth, ref bits, out float error);
                    cost += error;
                    if (any) flags |= 2 << 2 * (c - 1) + i;
                    int stride = _picture.Stride(c), at = cy * stride + cx;
                    for (int j = 0; j < size; j++) _prediction.AsSpan(j * size, size).CopyTo(_picture.Plane(c).AsSpan(at + j * stride));
                    if (any) _levels.AsSpan(0, size * size).CopyTo(_choice.Levels[c].AsSpan(order * perUnit + (i << 2 * log2)));
                }
            // Chroma errors count by its own QP, and all is measured by the lambda of luma.
            cost = cost * (_lambda / _lambdaC) + bits.Total * _lambda / BitCounter.One;
            if (cost < best)
            {
                (best, coded) = (cost, flags != 0);
                _choice.ChromaCodes.AsSpan(order, units).Fill((byte)code);
                foreach (ref byte b in _choice.Coded.AsSpan(order, units)) b = (byte)(b & 1 | flags);
                _trial.CopyTo(_bestContexts, 0);
                if (attempt == 1) return best;
                // Kept in case the second way is worse.
                Stash(x, y, log2, order, blocks, true);
            }
            else
            {
                Stash(x, y, log2, order, blocks, false);
                _bestContexts.CopyTo(_trial, 0);
                return best;
            }
        }
        return best;
    }

    private readonly ushort[] _stashSamples = new ushort[2 * Size * Size];
    private readonly short[] _stashLevels = new short[2 * Size * Size];

    private void Stash(int x, int y, int log2, int order, int blocks, bool save)
    {
        int size = 1 << log2, area = blocks << 2 * log2, perUnit = PerUnit(1);
        for (int c = 1; c < 3; c++)
        {
            int stride = _picture.Stride(c), at = (y >> _picture.ShiftY) * stride + (x >> _picture.ShiftX), base0 = (c - 1) * Size * Size;
            Span<short> levels = _choice.Levels[c].AsSpan(order * perUnit, area), stashed = _stashLevels.AsSpan(base0, area);
            if (save) levels.CopyTo(stashed);
            else stashed.CopyTo(levels);
            for (int j = 0; j < size * blocks; j++)
            {
                Span<ushort> row = _picture.Plane(c).AsSpan(at + j * stride, size), kept = _stashSamples.AsSpan(base0 + j * size, size);
                if (save) row.CopyTo(kept);
                else kept.CopyTo(row);
            }
        }
    }

    private void PredictChroma(int mode, int log2)
    {
        bool smooth = _chroma == ChromaFormat.Yuv444 && Smoothed(mode, log2);
        IntraPrediction.Predict(_prediction, 1 << log2, smooth ? _smoothAbove : _above, smooth ? _smoothLeft : _left, log2, mode, false, true, _depth);
    }

    private void LoadBlock(int c, int x, int y, int size)
    {
        int at = ((y - (_ctbY >> (c == 0 ? 0 : _picture.ShiftY))) * Size) + x - (_ctbX >> (c == 0 ? 0 : _picture.ShiftX));
        for (int j = 0; j < size; j++) _source[c].AsSpan(at + j * Size, size).CopyTo(_sourceBlock.AsSpan(j * size));
    }

    /// <summary>
    /// Transforms, quantises and reconstructs the difference of _sourceBlock and _prediction. The levels are left in
    /// _levels, the samples in _prediction, and the cost of the flag and the coefficients is counted.
    /// </summary>
    /// <param name="limit">When the cost comes to at least this without the coefficients, their bits are not counted.</param>
    private bool CodeBlock(int c, int log2, int mode, int transformDepth, ref BitCounter bits, out float error, float limit = float.PositiveInfinity)
    {
        int count = 1 << 2 * log2, size = 1 << log2;
        ReadOnlySpan<ushort> source = _sourceBlock.AsSpan(0, count);
        Span<ushort> prediction = _prediction.AsSpan(0, count);
        Span<short> residual = _residual.AsSpan(0, count), levels = _levels.AsSpan(0, count);
        for (int i = 0; i < count; i += 16) (Vector256.Create(source.Slice(i, 16)) - Vector256.Create(prediction.Slice(i, 16))).AsInt16().CopyTo(residual.Slice(i, 16));
        ref byte flag = ref _trial[c == 0 ? HevcTables.CbfLuma + (transformDepth == 0 ? 1 : 0) : HevcTables.CbfChroma + transformDepth];
        int scan = ScanIndex(log2, c, mode);
        if (_lossless)
        {
            error = 0;
            bool some = residual.ContainsAnyExcept((short)0);
            bits.Bit(ref flag, some ? 1 : 0);
            if (!some) return false;
            residual.CopyTo(levels);
            source.CopyTo(prediction);
            ResidualWriter.Write(ref bits, _trial, levels, log2, c, scan, false);
            return true;
        }

        bool sine = c == 0 && log2 == 2;
        int qp = c == 0 ? _qp : _qpC;
        ForwardTransform.Run(residual, log2, sine, _depth, _coefficients, _scratch);
        int zero = BitCounter.Costs[flag], one = BitCounter.Costs[flag ^ 1];
        bool any = _quantizer.Run(_coefficients, levels, log2, c, scan, qp, _depth, c == 0 ? _lambda : _lambdaC, one - zero, _trial);
        bits.Bit(ref flag, any ? 1 : 0);
        if (any)
        {
            (int lastX, int lastY) = Dequantize(levels, log2, qp);
            InverseTransform.Run(_coefficients, log2, lastX, lastY, sine, _depth, residual);
            InverseTransform.Add(prediction, size, residual, size, (1 << _depth) - 1);
        }
        error = SquaredError(source, prediction);
        if (any && error + bits.Total * _lambda / BitCounter.One < limit) ResidualWriter.Write(ref bits, _trial, levels, log2, c, scan, true);
        return any;
    }

    /// <summary>Scaling (8.6.3) into _coefficients. Returns the last column and row in use.</summary>
    private (int, int) Dequantize(ReadOnlySpan<short> levels, int log2, int qp)
    {
        int size = 1 << log2, count = size * size, shift = _depth + log2 - 9, lastX = 0, lastY = 0;
        // factor * 16 >> depth + log2 - 5; for small shifts that is a multiplication.
        int factor = HevcTables.LevelScale[qp % 6] << qp / 6;
        Span<short> to = _coefficients.AsSpan(0, count);
        Vector256<int> f = Vector256.Create(factor), round = Vector256.Create(1 << shift - 1);
        Vector256<int> high = Vector256.Create((int)short.MaxValue), low = Vector256.Create((int)short.MinValue);
        for (int i = 0; i < count; i += 16)
        {
            Vector256<short> v = Vector256.Create(levels.Slice(i, 16));
            if (v == Vector256<short>.Zero) { v.CopyTo(to.Slice(i, 16)); continue; }
            (Vector256<int> a, Vector256<int> b) = Vector256.Widen(v);
            // Levels are at most 2^15 / step, so the product fits, except for levels raised at the very end of the range.
            a = Vector256.Min(Vector256.Max(a * f + round >> shift, low), high);
            b = Vector256.Min(Vector256.Max(b * f + round >> shift, low), high);
            Vector256.Narrow(a, b).CopyTo(to.Slice(i, 16));
        }
        for (int y = 0; y < size; y++)
        {
            int last = levels.Slice(y * size, size).LastIndexOfAnyExcept((short)0);
            if (last < 0) continue;
            lastY = y;
            if (last > lastX) lastX = last;
        }
        return (lastX, lastY);
    }

    private static float SquaredError(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b)
    {
        Vector256<long> total = default;
        for (int i = 0; i < a.Length; i += 16)
        {
            Vector256<short> d = (Vector256.Create(a.Slice(i, 16)) - Vector256.Create(b.Slice(i, 16))).AsInt16();
            (Vector256<uint> l, Vector256<uint> h) = (MultiplyAddPairs(d, d).AsUInt32(), default);
            (Vector256<ulong> x, Vector256<ulong> y) = Vector256.Widen(l);
            total += (x + y).AsInt64();
        }
        return Vector256.Sum(total);
    }

    /// <summary>Sum of absolute values after a Hadamard transform, in the scale of a plain sum of absolute differences.</summary>
    private float Satd(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, int size)
    {
        int shift = _depth - 8;
        if (size == 4)
        {
            Vector256<short> d = (Vector256.Create(a[..16]) - Vector256.Create(b[..16])).AsInt16();
            Vector128<short> r01 = d.GetLower(), r23 = d.GetUpper();
            for (int pass = 0; pass < 2; pass++)
            {
                Vector128<short> s = r01 + r23, t = r01 - r23;
                // Rows 0+2 | 1+3, 0-2 | 1-3.
                Vector128<short> e = Vector128.Create(s.GetLower(), t.GetLower()), o = Vector128.Create(s.GetUpper(), t.GetUpper());
                (r01, r23) = (e + o, e - o);
                // Transposed, whatever the order of the frequencies.
                Vector128<short> l = Vector128.Shuffle(r01, Vector128.Create((short)0, 4, 1, 5, 2, 6, 3, 7)), h = Vector128.Shuffle(r23, Vector128.Create((short)0, 4, 1, 5, 2, 6, 3, 7));
                Vector128<int> li = l.AsInt32(), hi = h.AsInt32();
                r01 = Vector128.Create(li[0], hi[0], li[1], hi[1]).AsInt16();
                r23 = Vector128.Create(li[2], hi[2], li[3], hi[3]).AsInt16();
            }
            (Vector128<int> x, Vector128<int> y) = Vector128.Widen(Vector128.Abs(r01) + Vector128.Abs(r23));
            return Vector128.Sum(x + y) * 0.5f;
        }
        Vector256<int> total = default;
        // Two blocks of 8x8 at a time, one in each half of the vectors; a single one twice.
        int step = size == 8 ? 8 : 16;
        float scale = size == 8 ? 0.125f : 0.25f;
        for (int y = 0; y < size; y += 8)
            for (int x = 0; x < size; x += step)
            {
                ReadOnlySpan<ushort> p = a[(y * size + x)..], q = b[(y * size + x)..];
                Vector256<short> v0 = Load(p, q, 0, size, shift), v1 = Load(p, q, 1, size, shift), v2 = Load(p, q, 2, size, shift), v3 = Load(p, q, 3, size, shift);
                Vector256<short> v4 = Load(p, q, 4, size, shift), v5 = Load(p, q, 5, size, shift), v6 = Load(p, q, 6, size, shift), v7 = Load(p, q, 7, size, shift);
                Hadamard(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Hadamard(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Vector256<ushort> s = (Vector256.Abs(v0) + Vector256.Abs(v1)).AsUInt16(), t = (Vector256.Abs(v2) + Vector256.Abs(v3)).AsUInt16();
                Vector256<ushort> u = (Vector256.Abs(v4) + Vector256.Abs(v5)).AsUInt16(), w = (Vector256.Abs(v6) + Vector256.Abs(v7)).AsUInt16();
                total += Pairs(s) + Pairs(t) + Pairs(u) + Pairs(w);
            }
        return Vector256.Sum(total) * scale * (1 << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pairs(Vector256<ushort> v) => (v.AsUInt32() >> 16).AsInt32() + (v.AsUInt32() & Vector256.Create(0xFFFFu)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, int row, int size, int shift)
    {
        if (size > 8) return (Vector256.Create(a.Slice(row * size, 16)) - Vector256.Create(b.Slice(row * size, 16))).AsInt16() >> shift;
        Vector128<short> d = (Vector128.Create(a.Slice(row * size, 8)) - Vector128.Create(b.Slice(row * size, 8))).AsInt16() >> shift;
        return Vector256.Create(d, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hadamard(ref Vector256<short> a, ref Vector256<short> b, ref Vector256<short> c, ref Vector256<short> d, ref Vector256<short> e, ref Vector256<short> f, ref Vector256<short> g, ref Vector256<short> h)
    {
        (a, e) = (a + e, a - e); (b, f) = (b + f, b - f); (c, g) = (c + g, c - g); (d, h) = (d + h, d - h);
        (a, c) = (a + c, a - c); (b, d) = (b + d, b - d); (e, g) = (e + g, e - g); (f, h) = (f + h, f - h);
        (a, b) = (a + b, a - b); (c, d) = (c + d, c - d); (e, f) = (e + f, e - f); (g, h) = (g + h, g - h);
    }

    /// <summary>Transposes the 8x8 block in each half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> a, ref Vector256<short> b, ref Vector256<short> c, ref Vector256<short> d, ref Vector256<short> e, ref Vector256<short> f, ref Vector256<short> g, ref Vector256<short> h)
    {
        Vector256<int> a0 = UnpackLow(a, b).AsInt32(), a1 = UnpackHigh(a, b).AsInt32(), c0 = UnpackLow(c, d).AsInt32(), c1 = UnpackHigh(c, d).AsInt32();
        Vector256<int> e0 = UnpackLow(e, f).AsInt32(), e1 = UnpackHigh(e, f).AsInt32(), g0 = UnpackLow(g, h).AsInt32(), g1 = UnpackHigh(g, h).AsInt32();
        Vector256<int> p0 = UnpackLow(a0, c0), p1 = UnpackHigh(a0, c0), p2 = UnpackLow(a1, c1), p3 = UnpackHigh(a1, c1);
        Vector256<int> q0 = UnpackLow(e0, g0), q1 = UnpackHigh(e0, g0), q2 = UnpackLow(e1, g1), q3 = UnpackHigh(e1, g1);
        a = UnpackLow64(p0, q0).AsInt16(); b = UnpackHigh64(p0, q0).AsInt16(); c = UnpackLow64(p1, q1).AsInt16(); d = UnpackHigh64(p1, q1).AsInt16();
        e = UnpackLow64(p2, q2).AsInt16(); f = UnpackHigh64(p2, q2).AsInt16(); g = UnpackLow64(p3, q3).AsInt16(); h = UnpackHigh64(p3, q3).AsInt16();
    }

    private int ScanIndex(int log2, int c, int mode)
    {
        if (log2 != 2 && !(log2 == 3 && (c == 0 || _chroma == ChromaFormat.Yuv444))) return 0;
        return mode is >= 6 and <= 14 ? 2 : mode is >= 22 and <= 30 ? 1 : 0;
    }

    private bool AvailableAt(int x, int y, int currentX, int currentY)
    {
        if (x < 0 || y < 0 || x >= _picture.Width || y >= _picture.Height) return false;
        int dx = x - _ctbX, dy = y - _ctbY;
        if (dy < 0) return dx < 0 ? _hasAbove && _hasLeft : dx < Size ? _hasAbove : _hasAboveRight;
        if (dx < 0) return dy < Size && _hasLeft;
        if (dx >= Size || dy >= Size) return false;
        return Order(x, y) <= Order(currentX, currentY);
    }

    /// <summary>The neighbours of a block (8.4.4.2.2), plain and smoothed.</summary>
    private void Gather(int c, int x, int y, int log2, int lumaX, int lumaY)
    {
        int size = 1 << log2, stride = _picture.Stride(c), shiftX = c == 0 ? 0 : _picture.ShiftX, shiftY = c == 0 ? 0 : _picture.ShiftY, at = y * stride + x;
        ushort[] plane = _picture.Plane(c);
        Span<ushort> above = _above, left = _left;
        bool hasLeft = lumaX > 0, hasAbove = lumaY > 0;
        int right = hasAbove && AvailableAt(lumaX + (size << shiftX), lumaY - 1, lumaX, lumaY) ? Math.Min(size, (_picture.Width >> shiftX) - x - size) : 0;
        int below = hasLeft && AvailableAt(lumaX - 1, lumaY + (size << shiftY), lumaX, lumaY) ? Math.Min(size, (_picture.Height >> shiftY) - y - size) : 0;
        int leftCount = hasLeft ? size + below : 0;
        for (int i = 0, k = at - 1; i < leftCount; i++, k += stride) left[1 + i] = plane[k];
        if (hasAbove) plane.AsSpan(at - stride, size + right).CopyTo(above[1..]);
        int corner = hasLeft && hasAbove ? plane[at - stride - 1] : hasLeft ? left[1] : hasAbove ? above[1] : 1 << _depth - 1;
        above[0] = left[0] = (ushort)corner;
        if (leftCount < 2 * size) left.Slice(1 + leftCount, 2 * size - leftCount).Fill(left[leftCount]);
        if (!hasAbove) above.Slice(1, 2 * size).Fill((ushort)corner);
        else if (right < size) above.Slice(1 + size + right, size - right).Fill(above[size + right]);
        if (log2 == 2 || c > 0 && _chroma != ChromaFormat.Yuv444) return;
        above[..(1 + 2 * size)].CopyTo(_smoothAbove);
        left[..(1 + 2 * size)].CopyTo(_smoothLeft);
        IntraPrediction.Smooth(_smoothAbove, _smoothLeft, size, c == 0, _depth);
    }

    // ---- Writing

    private int _qpDelta;
    private bool _qpDeltaPending;

    /// <summary>Codes the CTU as it was decided.</summary>
    /// <param name="qpDelta">Difference to the QP of the CTU before.</param>
    /// <returns>Whether the QP could be sent; without coefficients the decoder keeps the one before.</returns>
    public bool Write(ref CabacEncoder cabac, int qpDelta)
    {
        (_qpDelta, _qpDeltaPending) = (qpDelta, true);
        if (_picture.Sao) SaoCoder.Write(ref cabac, Contexts, _picture, _ctbX >> CtbLog2, _ctbY >> CtbLog2);
        WriteTree(ref cabac, _ctbX, _ctbY, CtbLog2, 0);
        return !_qpDeltaPending;
    }

    private void WriteTree(ref CabacEncoder cabac, int x, int y, int log2, int depth)
    {
        EncoderPicture p = _picture;
        if (x >= p.Width || y >= p.Height) return;
        int size = 1 << log2, half = size >> 1, order = Order(x, y);
        bool split = _choice.Depths[order >> 2] > depth;
        if (x + size > p.Width || y + size > p.Height) split = true;
        else if (log2 > 3) cabac.Bit(ref Contexts[HevcTables.SplitCu + SplitContext(x, y, depth)], split ? 1 : 0);
        if (split)
        {
            for (int i = 0; i < 4; i++) WriteTree(ref cabac, x + (i & 1) * half, y + (i >> 1) * half, log2 - 1, depth + 1);
            return;
        }
        WriteUnit(ref cabac, x, y, log2, order);
    }

    private void WriteUnit(ref CabacEncoder cabac, int x, int y, int log2, int order)
    {
        bool split = _choice.Split[order >> 2], full = _chroma == ChromaFormat.Yuv444;
        if (_lossless) cabac.Bit(ref Contexts[HevcTables.TransquantBypass], 1);
        if (log2 == 3) cabac.Bit(ref Contexts[HevcTables.PartMode], split ? 0 : 1);
        int parts = split ? 4 : 1, partLog2 = split ? log2 - 1 : log2;
        Span<int> ranks = stackalloc int[4], rests = stackalloc int[4];
        for (int i = 0; i < parts; i++)
        {
            int mode = _choice.LumaModes[order + i];
            (int c0, int c1, int c2) = Candidates(x + ((i & 1) << partLog2), y + ((i >> 1) << partLog2));
            ranks[i] = mode == c0 ? 0 : mode == c1 ? 1 : mode == c2 ? 2 : -1;
            rests[i] = mode - (c0 < mode ? 1 : 0) - (c1 < mode ? 1 : 0) - (c2 < mode ? 1 : 0);
            cabac.Bit(ref Contexts[HevcTables.PrevIntraPred], ranks[i] >= 0 ? 1 : 0);
        }
        for (int i = 0; i < parts; i++)
        {
            if (ranks[i] < 0) cabac.Bypass((uint)rests[i], 5);
            else if (ranks[i] == 0) cabac.Bypass(0, 1);
            else cabac.Bypass((uint)(1 + ranks[i]), 2);
        }
        int chromaParts = _picture.Components == 1 ? 0 : full ? parts : 1;
        for (int i = 0; i < chromaParts; i++)
        {
            int code = _choice.ChromaCodes[order + i];
            cabac.Bit(ref Contexts[HevcTables.ChromaPredMode], code == 4 ? 0 : 1);
            if (code != 4) cabac.Bypass((uint)code, 2);
        }

        // The transform tree: one block, or four where there are four predictions.
        int flags = 0;
        for (int i = 0; i < parts; i++) flags |= _choice.Coded[order + i];
        if (_picture.Components > 1) WriteChromaFlags(ref cabac, flags, 0, split && full);
        if (!split)
        {
            cabac.Bit(ref Contexts[HevcTables.CbfLuma + 1], flags & 1);
            if (flags != 0) WriteQpDelta(ref cabac);
            WriteBlocks(ref cabac, order, log2, flags, true);
            return;
        }
        for (int i = 0; i < 4; i++)
        {
            int own = _choice.Coded[order + i];
            if (full) WriteChromaFlags(ref cabac, own, 1, false, flags);
            else own = own & 1 | flags & ~1;
            cabac.Bit(ref Contexts[HevcTables.CbfLuma], own & 1);
            // For 4x4 blocks of luma the flags of the shared chroma count in each of the four.
            if (own != 0) WriteQpDelta(ref cabac);
            WriteBlocks(ref cabac, order + i, 2, own, full || i == 3, full ? order + i : order);
        }
    }

    /// <summary>cbf_cb and cbf_cr of a node.</summary>
    /// <param name="any">One flag stands for the blocks below, not two for the halves of 4:2:2.</param>
    /// <param name="parent">Flags above; what is zero there is not repeated.</param>
    private void WriteChromaFlags(ref CabacEncoder cabac, int flags, int depth, bool any, int parent = -1)
    {
        for (int c = 0; c < 2; c++)
        {
            int own = flags >> 1 + 2 * c & 3;
            if ((parent >> 1 + 2 * c & 3) == 0) continue;
            ref byte context = ref Contexts[HevcTables.CbfChroma + depth];
            if (_chroma == ChromaFormat.Yuv422 && !any)
            {
                cabac.Bit(ref context, own & 1);
                cabac.Bit(ref context, own >> 1);
            }
            else cabac.Bit(ref context, own != 0 ? 1 : 0);
        }
    }

    private void WriteBlocks(ref CabacEncoder cabac, int order, int log2, int flags, bool chroma, int chromaOrder = -1)
    {
        if (chromaOrder < 0) chromaOrder = order;
        if ((flags & 1) != 0) WriteBlock(ref cabac, 0, order, 0, log2, _choice.LumaModes[order]);
        if (!chroma || flags < 2) return;
        int log2C = _chroma == ChromaFormat.Yuv444 ? log2 : Math.Max(log2 - 1, 2);
        int mode = SubstreamDecoder.ChromaMode(_choice.ChromaCodes[chromaOrder], _choice.LumaModes[chromaOrder], _chroma == ChromaFormat.Yuv422);
        for (int c = 1; c < 3; c++)
            for (int i = 0; i < 2; i++)
                if ((flags >> 2 * c - 1 + i & 1) != 0) WriteBlock(ref cabac, c, chromaOrder, i << 2 * log2C, log2C, mode);
    }

    private void WriteBlock(ref CabacEncoder cabac, int c, int order, int offset, int log2, int mode)
        => ResidualWriter.Write(ref cabac, Contexts, _choice.Levels[c].AsSpan(order * PerUnit(c) + offset, 1 << 2 * log2), log2, c, ScanIndex(log2, c, mode), !_lossless);

    private void WriteQpDelta(ref CabacEncoder cabac)
    {
        if (!_qpDeltaPending) return;
        _qpDeltaPending = false;
        if (!_picture.Adaptive) return;
        int magnitude = Math.Abs(_qpDelta), prefix = Math.Min(magnitude, 5);
        for (int i = 0; i < prefix; i++) cabac.Bit(ref Contexts[HevcTables.QpDelta + (i == 0 ? 0 : 1)], 1);
        if (prefix < 5) cabac.Bit(ref Contexts[HevcTables.QpDelta + (prefix == 0 ? 0 : 1)], 0);
        else
        {
            // Exponential Golomb code of order 0.
            int rest = magnitude - 5 + 1, bits = BitOperations.Log2((uint)rest);
            cabac.Bypass(((1u << bits) - 1) << 1, bits + 1);
            cabac.Bypass((uint)rest & (1u << bits) - 1, bits);
        }
        if (magnitude > 0) cabac.Bypass(_qpDelta < 0 ? 1u : 0, 1);
    }
}
