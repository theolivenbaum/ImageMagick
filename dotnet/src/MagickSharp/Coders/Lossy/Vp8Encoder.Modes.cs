using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Choice of the prediction modes and levels of a macroblock; port of enc/quant_enc.c and enc/iterator_enc.c.</summary>
internal sealed partial class Vp8Encoder
{
    private const int Stride = Vp8Predict.Stride;
    /// <summary>Levels of a macroblock: the DC block, 16 blocks of luma, then 4 each of U and V.</summary>
    private const int LevelsPerMacroblock = 25 * 16, LumaLevels = 16, ChromaLevels = 17 * 16;
    // Where the predictions are: 16x16 luma, chroma, 4x4 luma.
    private const int ChromaPrediction = 32 * Stride, SubPrediction = 48 * Stride;
    private const long MaxScore = 0x7FFFFFFFFFFFFF;
    private const uint DcSet = 1 << 24;

    private static ReadOnlySpan<ushort> Costs16 => [663, 919, 872, 919];
    private static ReadOnlySpan<ushort> CostsUv => [302, 984, 439, 642];
    private static ReadOnlySpan<byte> TrellisWeights => [30, 27, 19, 11, 27, 24, 17, 10, 19, 17, 12, 8, 11, 10, 8, 6];
    /// <summary>Position of the block left of the upper edge in <see cref="Worker.Edge"/>, by block.</summary>
    private static ReadOnlySpan<byte> EdgeStart => [17, 21, 25, 29, 13, 17, 21, 25, 9, 13, 17, 21, 5, 9, 13, 17];

    /// <summary>What is known about the coded neighbours to the left, for each row of macroblocks.</summary>
    private struct LeftEdge
    {
        internal byte Dc;
        internal sbyte ErrorU0, ErrorU1, ErrorV0, ErrorV1;
    }

    /// <summary>A choice for the luma of a macroblock.</summary>
    private sealed class Candidate
    {
        internal readonly short[] Levels = new short[LevelsPerMacroblock];
        internal readonly uint[] Set = new uint[17];
        internal byte[] Pixels = new byte[16 * Stride];
        internal long Score, Distortion, Spectrum, Header, Rate;
        internal uint NonZero;
        internal int Mode;
    }

    /// <summary>Scratch space of a thread.</summary>
    private sealed class Worker
    {
        /// <summary>The source: luma, and from column 16 on U and V.</summary>
        internal readonly byte[] Input = new byte[16 * Stride];
        internal readonly byte[] Prediction = new byte[56 * Stride];
        /// <summary>Reconstructions, the final ones and one more.</summary>
        internal byte[] Luma = new byte[16 * Stride], OtherLuma = new byte[16 * Stride], Chroma = new byte[8 * Stride], OtherChroma = new byte[8 * Stride];
        internal Candidate Current = new(), Best = new();
        internal readonly short[] Coefficients = new short[256], SubLevels = new short[12 * 16], ChromaLevels = new short[128];
        internal readonly byte[] SubPixels = new byte[8 * Stride];
        internal readonly int[] SourceSpectrum = new int[16];
        internal readonly byte[] Left = new byte[17], ChromaLeft = new byte[18], Edge = new byte[48], SubModes = new byte[16];
        internal readonly int[] TopSet = new int[9], LeftSet = new int[9];
        internal readonly int[] MaxEdge = new int[4];
        internal bool Trellis;
    }

    private readonly ConcurrentBag<Worker> _workers = [];
    // The coded picture along the border to the next row, and what the left neighbour had there.
    private byte[] _lumaTop = [], _chromaTop = [], _lumaLeft = [], _chromaLeft = [];
    /// <summary>Which blocks have levels: 16 of luma, 8 of chroma, then the DC block. Starts with an entry for the left border.</summary>
    private uint[] _coded = [];
    private sbyte[] _errorTop = [];
    private LeftEdge[] _left = [];
    private int[] _progress = [];

    private void InitializeDecisions()
    {
        _lumaTop = new byte[_mbWidth * 16];
        _chromaTop = new byte[_mbWidth * 16];
        _lumaLeft = new byte[_mbHeight * 17];
        _chromaLeft = new byte[_mbHeight * 18];
        _coded = new uint[_mbWidth + 1];
        _errorTop = new sbyte[_mbWidth * 4];
        _left = new LeftEdge[_mbHeight];
        _progress = new int[_mbHeight];
        _codedTop = new byte[_mbWidth * 9];
    }

    private void StartPass()
    {
        _lumaTop.AsSpan().Fill(127);
        _chromaTop.AsSpan().Fill(127);
        _lumaLeft.AsSpan().Fill(129);
        _chromaLeft.AsSpan().Fill(129);
        _lumaLeft[0] = _chromaLeft[0] = _chromaLeft[9] = 127;
        Array.Clear(_coded);
        Array.Clear(_errorTop);
        Array.Clear(_left);
        Array.Clear(_progress);
        Array.Clear(_codedTop);
        Array.Clear(_codedLeft);
    }

    private int ModeIndex(int x, int y) => (4 * y + 1) * _predStride + 4 * x + 1;

    private void SetModes(int at, byte mode)
    {
        for (int i = 0; i < 4; i++) _modes.AsSpan(at + i * _predStride, 4).Fill(mode);
    }

    private void Import(Worker w, int x, int y)
    {
        int stride = _picture.Stride, chromaStride = _picture.ChromaStride, at = y * 16 * stride + x * 16, chroma = y * 8 * chromaStride + x * 8;
        for (int i = 0; i < 16; i++) Vector128.Create(_picture.Y.AsSpan(at + i * stride, 16)).CopyTo(w.Input.AsSpan(i * Stride, 16));
        for (int i = 0; i < 8; i++)
        {
            Span<byte> row = w.Input.AsSpan(i * Stride + 16, 16);
            _picture.U.AsSpan(chroma + i * chromaStride, 8).CopyTo(row);
            _picture.V.AsSpan(chroma + i * chromaStride, 8).CopyTo(row[8..]);
        }
    }

    /// <summary>VP8Decimate, with what VP8IteratorSaveBoundary and the residual coder do to the neighbours.</summary>
    private void DecideMacroblock(Worker w, int x, int y, int index, Search search, Span<short> levels, ref Totals totals)
    {
        ref Macroblock mb = ref _macroblocks[index];
        Segment segment = _segments[mb.Segment];
        Import(w, x, y);
        _lumaLeft.AsSpan(y * 17, 17).CopyTo(w.Left);
        _chromaLeft.AsSpan(y * 18, 18).CopyTo(w.ChromaLeft);
        ReadOnlySpan<byte> top = _lumaTop.AsSpan(x * 16, 16);
        bool hasLeft = x > 0, hasTop = y > 0;
        Vp8Blocks.PredictLuma16(w.Prediction, w.Left, top, hasLeft, hasTop);
        Vp8Blocks.PredictChroma(w.Prediction.AsSpan(ChromaPrediction), w.ChromaLeft, _chromaTop.AsSpan(x * 16, 16), hasLeft, hasTop);

        uint coded;
        if (search != Search.None)
        {
            w.Trellis = search == Search.TrellisAll;
            Pick16(w, x, y, ref mb, segment);
            if (_config.Method >= 2) Pick4(w, x, y, ref mb, segment);
            Candidate best = w.Best;
            // The levels in the candidate are followed by those of chroma.
            PickChroma(w, x, y, ref mb, segment, best);
            best.Levels.CopyTo(levels);
            coded = best.NonZero;
            if (search == Search.Trellis)
            {
                w.Trellis = true;
                coded = Requantize(w, x, y, ref mb, segment, levels);
            }
            totals.HeaderBits += best.Header;
            totals.Bits += best.Header + best.Rate;
            totals.Distortion += best.Distortion;
        }
        else coded = Refine(w, x, y, ref mb, segment, levels);
        mb.Skip = coded == 0;
        if (mb.Skip) totals.Skipped++;

        // A 4x4 macroblock passes on the state of the last DC block.
        if (mb.Is16) _left[y].Dc = (byte)(coded >> 24 & 1);
        _coded[x + 1] = mb.Is16 ? coded : coded & 0xFFFFFF | _coded[x + 1] & DcSet;
        SaveBoundary(w, x, y);
    }

    private void SaveBoundary(Worker w, int x, int y)
    {
        if (x < _mbWidth - 1)
        {
            Span<byte> left = _lumaLeft.AsSpan(y * 17, 17), chroma = _chromaLeft.AsSpan(y * 18, 18);
            left[0] = _lumaTop[x * 16 + 15];
            chroma[0] = _chromaTop[x * 16 + 7];
            chroma[9] = _chromaTop[x * 16 + 15];
            for (int i = 0; i < 16; i++) left[1 + i] = w.Luma[i * Stride + 15];
            for (int i = 0; i < 8; i++)
            {
                chroma[1 + i] = w.Chroma[i * Stride + 7];
                chroma[10 + i] = w.Chroma[i * Stride + 15];
            }
        }
        if (y < _mbHeight - 1)
        {
            w.Luma.AsSpan(15 * Stride, 16).CopyTo(_lumaTop.AsSpan(x * 16));
            w.Chroma.AsSpan(7 * Stride, 16).CopyTo(_chromaTop.AsSpan(x * 16));
        }
    }

    // ---- Contexts ----

    /// <summary>VP8IteratorNzToBytes.</summary>
    private void LoadContext(Worker w, int x, int y)
    {
        uint top = _coded[x + 1], left = _coded[x];
        int[] t = w.TopSet, l = w.LeftSet;
        for (int i = 0; i < 4; i++)
        {
            t[i] = (int)(top >> (12 + i) & 1);
            l[i] = (int)(left >> (3 + 4 * i) & 1);
        }
        (t[4], t[5], t[6], t[7], t[8]) = ((int)(top >> 18 & 1), (int)(top >> 19 & 1), (int)(top >> 22 & 1), (int)(top >> 23 & 1), (int)(top >> 24 & 1));
        (l[4], l[5], l[6], l[7], l[8]) = ((int)(left >> 17 & 1), (int)(left >> 19 & 1), (int)(left >> 21 & 1), (int)(left >> 23 & 1), _left[y].Dc);
    }

    // ---- 16x16 ----

    private static long Score(long rate, long distortion, int lambda) => rate * lambda + 256 * distortion;

    /// <summary>ReconstructIntra16: levels and pixels of a mode go to a candidate.</summary>
    private void Reconstruct16(Worker w, int x, int y, Segment s, int mode, Candidate c)
    {
        int prediction = (mode >> 1) * 16 * Stride + (mode & 1) * 16;
        Span<short> coefficients = w.Coefficients;
        Span<short> dc = stackalloc short[16], transformed = stackalloc short[16];
        for (int r = 0; r < 4; r++)
        {
            Span<short> row = coefficients.Slice(r * 64, 64);
            Vp8Blocks.Forward(Vp8Rows.Load(w.Input, r * 4 * Stride), Vp8Rows.Load(w.Prediction, prediction + r * 4 * Stride)).Store(row);
            for (int b = 0; b < 4; b++)
            {
                dc[r * 4 + b] = row[b * 4];
                row[b * 4] = 0;
            }
        }
        Vp8Blocks.ForwardDc(dc, transformed);
        c.Set[16] = Vp8Blocks.QuantizeOne(transformed, c.Levels.AsSpan(0, 16), s.Y2!);
        Vp8Blocks.InverseDc(transformed, dc);
        uint nonZero = c.Set[16] != 0 ? DcSet : 0;
        if (w.Trellis) LoadContext(w, x, y);
        for (int r = 0; r < 4; r++)
        {
            Vp8Rows rows = Vp8Rows.Load(coefficients.Slice(r * 64, 64));
            nonZero |= Quantize(w, ref rows, s.Y1!, 0, s.LambdaTrellisI16, r, c.Levels.AsSpan(LumaLevels + r * 64, 64), c.Set.AsSpan(r * 4, 4)) << (r * 4);
            Vector256<short> d = Vector256.Create(Vector128.Create(dc[r * 4], 0, 0, 0, dc[r * 4 + 1], 0, 0, 0), Vector128.Create(dc[r * 4 + 2], 0, 0, 0, dc[r * 4 + 3], 0, 0, 0));
            rows.R0 |= d;
            Vp8Blocks.WritePixels(Vp8Blocks.Inverse(rows, Vp8Rows.Load(w.Prediction, prediction + r * 4 * Stride)), c.Pixels, r * 4 * Stride);
        }
        c.NonZero = nonZero;
        c.Mode = mode;
    }

    /// <summary>Quantises the four blocks of a row, with contexts and the search for the best levels if wanted. Returns which ones have levels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Quantize(Worker w, ref Vp8Rows rows, Vp8Quantizer q, int type, int lambda, int row, Span<short> levels, Span<uint> set)
    {
        if (w.Trellis) return QuantizeSearching(w, ref rows, q, type, lambda, row, levels, set);
        Vp8Rows l = Vp8Blocks.Quantize(ref rows, q);
        l.Store(levels);
        set = set[..4];
        set[0] = Vp8Blocks.Set(l.R0);
        set[1] = Vp8Blocks.Set(l.R1);
        set[2] = Vp8Blocks.Set(l.R2);
        set[3] = Vp8Blocks.Set(l.R3);
        return (set[0] != 0 ? 1u : 0) | (set[1] != 0 ? 2u : 0) | (set[2] != 0 ? 4u : 0) | (set[3] != 0 ? 8u : 0);
    }

    private uint QuantizeSearching(Worker w, ref Vp8Rows rows, Vp8Quantizer q, int type, int lambda, int row, Span<short> levels, Span<uint> set)
    {
        Span<short> blocks = stackalloc short[64];
        rows.ToBlocks().Store(blocks);
        uint result = 0;
        for (int b = 0; b < 4; b++)
        {
            set[b] = SearchLevels(blocks.Slice(b * 16, 16), levels.Slice(b * 16, 16), w.TopSet[b] + w.LeftSet[row], type, q, lambda);
            w.TopSet[b] = w.LeftSet[row] = set[b] != 0 ? 1 : 0;
            if (set[b] != 0) result |= 1u << b;
        }
        rows = Vp8Rows.Load(blocks).FromBlocks();
        return result;
    }

    private void Pick16(Worker w, int x, int y, ref Macroblock mb, Segment s)
    {
        for (int r = 0; r < 4; r++) Vp8Blocks.Spectrum(Vp8Rows.Load(w.Input, r * 4 * Stride)).CopyTo(w.SourceSpectrum.AsSpan(r * 4, 4));
        bool flat = IsFlat(w.Input);
        for (int mode = 0; mode < 4; mode++)
        {
            Candidate c = w.Current;
            Reconstruct16(w, x, y, s, mode, c);
            Vector128<int> error = default, spectrum = default;
            for (int r = 0; r < 4; r++)
            {
                Vp8Rows pixels = Vp8Rows.Load(c.Pixels, r * 4 * Stride);
                error += Vp8Blocks.SquaredError(Vp8Rows.Load(w.Input, r * 4 * Stride), pixels);
                spectrum += Vector128.Abs(Vp8Blocks.Spectrum(pixels) - Vector128.Create(w.SourceSpectrum.AsSpan(r * 4, 4))) >> 5;
            }
            c.Distortion = Vector128.Sum(error);
            c.Spectrum = (s.LambdaSpectrum * Vector128.Sum(spectrum) + 128) >> 8;
            c.Header = Costs16[mode];
            if (flat)
            {
                // A flat source should come out flat.
                flat = (c.NonZero & 0xFFFF) == 0;
                if (flat)
                {
                    c.Distortion *= 2;
                    c.Spectrum *= 2;
                }
            }
            if (mode > 0 && Score(c.Header, c.Distortion + c.Spectrum, s.LambdaI16) >= w.Best.Score) continue;
            c.Rate = Cost16(w, x, y, c);
            c.Score = Score(c.Rate + c.Header, c.Distortion + c.Spectrum, s.LambdaI16);
            if (mode == 0 || c.Score < w.Best.Score) (w.Current, w.Best) = (w.Best, w.Current);
        }
        Candidate best = w.Best;
        best.Score = Score(best.Rate + best.Header, best.Distortion + best.Spectrum, s.LambdaMode);
        mb.Is16 = true;
        SetModes(ModeIndex(x, y), (byte)best.Mode);
        if ((best.NonZero & 0x100FFFF) == DcSet && best.Distortion > s.MinDistortion)
        {
            int edge = Math.Max(Math.Max(Math.Abs((int)best.Levels[1]), Math.Abs((int)best.Levels[2])), Math.Abs((int)best.Levels[4]));
            w.MaxEdge[mb.Segment] = Math.Max(w.MaxEdge[mb.Segment], edge);
        }
        (w.Luma, best.Pixels) = (best.Pixels, w.Luma);
    }

    private static bool IsFlat(ReadOnlySpan<byte> source)
    {
        Vector128<byte> first = Vector128.Create(source[0]), difference = default;
        for (int y = 0; y < 16; y++) difference |= Vector128.Create(source.Slice(y * Stride, 16)) ^ first;
        return difference == Vector128<byte>.Zero;
    }

    private int Cost16(Worker w, int x, int y, Candidate c)
    {
        LoadContext(w, x, y);
        int[] top = w.TopSet, left = w.LeftSet;
        int rate = _costs.Residual(1, 0, top[8] + left[8], c.Levels.AsSpan(0, 16), c.Set[16]);
        for (int b = 0; b < 16; b++)
        {
            ref int t = ref top[b & 3], l = ref left[b >> 2];
            rate += _costs.Residual(0, 1, t + l, c.Levels.AsSpan(LumaLevels + b * 16, 16), c.Set[b]);
            t = l = c.Set[b] != 0 ? 1 : 0;
        }
        return rate;
    }

    // ---- 4x4 ----

    /// <summary>VP8IteratorStartI4: collects the pixels around the macroblock.</summary>
    private void StartEdge(Worker w, int x, int y)
    {
        Span<byte> edge = w.Edge;
        for (int i = 0; i < 17; i++) edge[i] = w.Left[16 - i];
        _lumaTop.AsSpan(x * 16, 16).CopyTo(edge[17..]);
        if (x < _mbWidth - 1) _lumaTop.AsSpan(x * 16 + 16, 4).CopyTo(edge[33..]);
        else edge.Slice(33, 4).Fill(edge[32]);
        LoadContext(w, x, y);
    }

    /// <summary>VP8IteratorRotateI4: replaces the pixels around a block by its own ones.</summary>
    private static void AdvanceEdge(Worker w, int block, ReadOnlySpan<byte> pixels)
    {
        Span<byte> top = w.Edge.AsSpan(EdgeStart[block] - 4, 12);
        pixels = pixels.Slice((block >> 2) * 4 * Stride + (block & 3) * 4, 3 * Stride + 4);
        pixels.Slice(3 * Stride, 4).CopyTo(top);
        if ((block & 3) != 3)
            for (int i = 0; i < 3; i++) top[4 + i] = pixels[3 + (2 - i) * Stride];
        else top.Slice(8, 4).CopyTo(top[4..]);
    }

    private ReadOnlySpan<ushort> SubModeCosts(Worker w, int modes, int block)
    {
        int bx = block & 3, by = block >> 2;
        int left = bx == 0 ? _modes[modes + by * _predStride - 1] : w.SubModes[block - 1];
        int top = by == 0 ? _modes[modes - _predStride + bx] : w.SubModes[block - 4];
        return Vp8EncoderTables.SubModeCosts.Slice((top * 10 + left) * 10, 10);
    }

    private void StoreSubModes(Worker w, int modes, ref Macroblock mb)
    {
        for (int i = 0; i < 4; i++) w.SubModes.AsSpan(i * 4, 4).CopyTo(_modes.AsSpan(modes + i * _predStride));
        mb.Is16 = false;
    }

    /// <summary>The pixels of a source block four times side by side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vp8Rows Repeat(Worker w, int block)
    {
        ReadOnlySpan<byte> s = w.Input.AsSpan((block >> 2) * 4 * Stride + (block & 3) * 4, 3 * Stride + 4);
        return new(Row(s), Row(s[Stride..]), Row(s[(2 * Stride)..]), Row(s[(3 * Stride)..]));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Row(ReadOnlySpan<byte> s)
            => Vector256.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(s)).AsByte().ToVector256()).AsInt16();
    }

    /// <summary>Tries all modes of a 4x4 block: levels and pixels go to the scratch space.</summary>
    private void TryModes(Worker w, int block, Segment s, Span<uint> set, Span<int> errors, Span<int> spectra)
    {
        Vp8Rows source = Repeat(w, block);
        Vector128<int> sourceSpectrum = Vector128.Create(w.SourceSpectrum[block]);
        int context = w.TopSet[block & 3] + w.LeftSet[block >> 2];
        for (int group = 0; group < 3; group++)
        {
            int at = group == 2 ? 4 * Stride : group * 16;
            Vp8Rows prediction = Vp8Rows.Load(w.Prediction, SubPrediction + at);
            Vp8Rows rows = Vp8Blocks.Forward(source, prediction);
            Span<short> levels = w.SubLevels.AsSpan(group * 64, 64);
            Span<uint> groupSet = set.Slice(group * 4, 4);
            if (w.Trellis)
            {
                Span<short> blocks = w.Coefficients.AsSpan(0, 64);
                rows.ToBlocks().Store(blocks);
                for (int b = 0; b < (group == 2 ? 2 : 4); b++)
                    groupSet[b] = SearchLevels(blocks.Slice(b * 16, 16), levels.Slice(b * 16, 16), context, 3, s.Y1!, s.LambdaTrellisI4);
                rows = Vp8Rows.Load(blocks).FromBlocks();
            }
            else
            {
                Vp8Rows l = Vp8Blocks.Quantize(ref rows, s.Y1!);
                l.Store(levels);
                groupSet[0] = Vp8Blocks.Set(l.R0);
                groupSet[1] = Vp8Blocks.Set(l.R1);
                groupSet[2] = Vp8Blocks.Set(l.R2);
                groupSet[3] = Vp8Blocks.Set(l.R3);
            }
            Vp8Rows pixels = Vp8Blocks.Inverse(rows, prediction);
            Vp8Blocks.WritePixels(pixels, w.SubPixels, at);
            Vp8Blocks.SquaredError(source, pixels).CopyTo(errors.Slice(group * 4, 4));
            (Vector128.Abs(Vp8Blocks.Spectrum(pixels) - sourceSpectrum) >> 5).CopyTo(spectra.Slice(group * 4, 4));
        }
    }

    private static int SubPixelsAt(int mode) => mode < 8 ? mode * 4 : 4 * Stride + (mode - 8) * 4;

    private static void CopyBlock(ReadOnlySpan<byte> source, Span<byte> target)
    {
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt32LittleEndian(target[(i * Stride)..], BinaryPrimitives.ReadUInt32LittleEndian(source[(i * Stride)..]));
    }

    /// <summary>PickBestIntra4: replaces the best 16x16 choice if single modes for the blocks are better.</summary>
    private void Pick4(Worker w, int x, int y, ref Macroblock mb, Segment s)
    {
        if (_maxI4Bits == 0) return;
        Candidate best = w.Best, c = w.Current;
        long distortion = 0, spectrum = 0, header = 211, rate = 0, score = 211L * s.LambdaMode;
        int modes = ModeIndex(x, y), headerBits = 0;
        uint nonZero = 0;
        StartEdge(w, x, y);
        Span<uint> set = stackalloc uint[12];
        Span<int> errors = stackalloc int[12], spectra = stackalloc int[12];
        for (int block = 0; block < 16; block++)
        {
            Vp8Blocks.PredictLuma4(w.Prediction.AsSpan(SubPrediction), w.Edge.AsSpan(EdgeStart[block] - 5, 16));
            TryModes(w, block, s, set, errors, spectra);
            ReadOnlySpan<ushort> costs = SubModeCosts(w, modes, block);
            int context = w.TopSet[block & 3] + w.LeftSet[block >> 2], bestMode = -1, bestSpectrum = 0, bestRate = 0;
            long bestScore = 0;
            for (int mode = 0; mode < 10; mode++)
            {
                int d = (s.LambdaSpectrum * spectra[mode] + 128) >> 8;
                // Modes that predict nothing but still give flat blocks are held back.
                int r = mode > 0 && uint.PopCount(set[mode] & 0xFFFE) <= 3 ? 140 : 0;
                long blockScore = Score(r + costs[mode], errors[mode] + d, s.LambdaI4);
                if (bestMode >= 0 && blockScore >= bestScore) continue;
                int levels = _costs.Residual(3, 0, context, w.SubLevels.AsSpan(mode * 16, 16), set[mode]);
                r += levels;
                blockScore += (long)levels * s.LambdaI4;
                if (bestMode >= 0 && blockScore >= bestScore) continue;
                (bestMode, bestScore, bestSpectrum, bestRate) = (mode, blockScore, d, r);
            }
            distortion += errors[bestMode];
            spectrum += bestSpectrum;
            rate += bestRate;
            header += costs[bestMode];
            score += Score(bestRate + costs[bestMode], errors[bestMode] + bestSpectrum, s.LambdaMode);
            if (score >= best.Score) return;
            headerBits += costs[bestMode];
            if (headerBits > _maxI4Bits) return;
            w.SubLevels.AsSpan(bestMode * 16, 16).CopyTo(c.Levels.AsSpan(LumaLevels + block * 16));
            CopyBlock(w.SubPixels.AsSpan(SubPixelsAt(bestMode)), w.OtherLuma.AsSpan((block >> 2) * 4 * Stride + (block & 3) * 4));
            w.SubModes[block] = (byte)bestMode;
            bool any = set[bestMode] != 0;
            w.TopSet[block & 3] = w.LeftSet[block >> 2] = any ? 1 : 0;
            if (any) nonZero |= 1u << block;
            AdvanceEdge(w, block, w.OtherLuma);
        }
        (c.Distortion, c.Spectrum, c.Header, c.Rate, c.Score, c.NonZero) = (distortion, spectrum, header, rate, score, nonZero);
        (w.Best, w.Current) = (c, best);
        (w.Luma, w.OtherLuma) = (w.OtherLuma, w.Luma);
        StoreSubModes(w, modes, ref mb);
    }

    // ---- Chroma ----

    /// <summary>ReconstructUV: levels in the order U then V, pixels to <paramref name="pixels"/>.</summary>
    private uint ReconstructChroma(Worker w, int x, int y, Segment s, int mode, Span<short> levels, Span<uint> set, Span<sbyte> errors, byte[] pixels)
    {
        int prediction = ChromaPrediction + (mode >> 1) * 8 * Stride + (mode & 1) * 16;
        Vp8Rows upper = Vp8Rows.Load(w.Prediction, prediction), lower = Vp8Rows.Load(w.Prediction, prediction + 4 * Stride);
        Vp8Rows a = Vp8Blocks.Forward(Vp8Rows.Load(w.Input, 16), upper), b = Vp8Blocks.Forward(Vp8Rows.Load(w.Input, 16 + 4 * Stride), lower);
        if (_diffuse) DiffuseErrors(x, y, s.Uv!, ref a.R0, ref b.R0, errors);
        Vp8Rows la = Vp8Blocks.Quantize(ref a, s.Uv!), lb = Vp8Blocks.Quantize(ref b, s.Uv!);
        levels = levels[..128];
        la.R0.CopyTo(levels);
        la.R1.CopyTo(levels[16..]);
        lb.R0.CopyTo(levels[32..]);
        lb.R1.CopyTo(levels[48..]);
        la.R2.CopyTo(levels[64..]);
        la.R3.CopyTo(levels[80..]);
        lb.R2.CopyTo(levels[96..]);
        lb.R3.CopyTo(levels[112..]);
        set = set[..8];
        (set[0], set[1], set[2], set[3]) = (Vp8Blocks.Set(la.R0), Vp8Blocks.Set(la.R1), Vp8Blocks.Set(lb.R0), Vp8Blocks.Set(lb.R1));
        (set[4], set[5], set[6], set[7]) = (Vp8Blocks.Set(la.R2), Vp8Blocks.Set(la.R3), Vp8Blocks.Set(lb.R2), Vp8Blocks.Set(lb.R3));
        Vp8Blocks.WritePixels(Vp8Blocks.Inverse(a, upper), pixels, 0);
        Vp8Blocks.WritePixels(Vp8Blocks.Inverse(b, lower), pixels, 4 * Stride);
        uint nonZero = 0;
        for (int i = 0; i < 8; i++) if (set[i] != 0) nonZero |= 1u << (16 + i);
        return nonZero;
    }

    /// <summary>CorrectDCValues: passes the errors of the chroma DC on to the neighbours.</summary>
    private void DiffuseErrors(int x, int y, Vp8Quantizer q, ref Vector256<short> upper, ref Vector256<short> lower, Span<sbyte> errors)
    {
        ReadOnlySpan<sbyte> top = _errorTop.AsSpan(x * 4, 4);
        ref readonly LeftEdge left = ref _left[y];
        errors = errors[..6];
        for (int plane = 0; plane < 2; plane++)
        {
            int at = plane * 8, left0 = plane == 0 ? left.ErrorU0 : left.ErrorV0, left1 = plane == 0 ? left.ErrorU1 : left.ErrorV1;
            (int c0, int e0) = One(upper.GetElement(at) + ((7 * top[plane * 2] + 8 * left0) >> 3), q);
            (int c1, int e1) = One(upper.GetElement(at + 4) + ((7 * top[plane * 2 + 1] + 8 * e0) >> 3), q);
            (int c2, int e2) = One(lower.GetElement(at) + ((7 * e0 + 8 * left1) >> 3), q);
            (int c3, int e3) = One(lower.GetElement(at + 4) + ((7 * e1 + 8 * e2) >> 3), q);
            upper = upper.WithElement(at, (short)c0).WithElement(at + 4, (short)c1);
            lower = lower.WithElement(at, (short)c2).WithElement(at + 4, (short)c3);
            errors[plane * 3] = (sbyte)e1;
            errors[plane * 3 + 1] = (sbyte)e2;
            errors[plane * 3 + 2] = (sbyte)e3;
        }

        static (int Value, int Error) One(int value, Vp8Quantizer q)
        {
            value = (short)value;
            int v = Math.Abs(value), quantized = v > q.DcThreshold ? ((v * q.Inverse[0] + q.DcBias) >> Vp8Quantizer.Precision) * q.Step[0] : 0;
            int error = v - quantized;
            return value < 0 ? (-quantized, -error >> 1) : (quantized, error >> 1);
        }
    }

    private void StoreErrors(int x, int y, ReadOnlySpan<sbyte> errors)
    {
        Span<sbyte> top = _errorTop.AsSpan(x * 4, 4);
        ref LeftEdge left = ref _left[y];
        left.ErrorU0 = errors[0];
        left.ErrorU1 = (sbyte)(3 * errors[2] >> 2);
        top[0] = errors[1];
        top[1] = (sbyte)(errors[2] - left.ErrorU1);
        left.ErrorV0 = errors[3];
        left.ErrorV1 = (sbyte)(3 * errors[5] >> 2);
        top[2] = errors[4];
        top[3] = (sbyte)(errors[5] - left.ErrorV1);
    }

    private void PickChroma(Worker w, int x, int y, ref Macroblock mb, Segment s, Candidate c)
    {
        Span<uint> set = stackalloc uint[8];
        Span<sbyte> errors = stackalloc sbyte[6], bestErrors = stackalloc sbyte[6];
        Vp8Rows upper = Vp8Rows.Load(w.Input, 16), lower = Vp8Rows.Load(w.Input, 16 + 4 * Stride);
        long bestScore = MaxScore, bestDistortion = 0, bestRate = 0;
        uint bestSet = 0;
        for (int mode = 0; mode < 4; mode++)
        {
            uint nonZero = ReconstructChroma(w, x, y, s, mode, w.ChromaLevels, set, errors, w.OtherChroma);
            long distortion = Vector128.Sum(Vp8Blocks.SquaredError(upper, Vp8Rows.Load(w.OtherChroma, 0)) + Vp8Blocks.SquaredError(lower, Vp8Rows.Load(w.OtherChroma, 4 * Stride)));
            long rate = 0;
            if (mode > 0)
            {
                int others = 0;
                foreach (uint n in set) others += int.PopCount((int)n & 0xFFFE);
                if (others <= 2) rate = 140 * 8;
                if (Score(rate + CostsUv[mode], distortion, s.LambdaUv) >= bestScore) continue;
            }
            LoadContext(w, x, y);
            for (int b = 0; b < 8; b++)
            {
                int plane = 4 + (b >> 2) * 2;
                ref int t = ref w.TopSet[plane + (b & 1)], l = ref w.LeftSet[plane + (b >> 1 & 1)];
                rate += _costs.Residual(2, 0, t + l, w.ChromaLevels.AsSpan(b * 16, 16), set[b]);
                t = l = set[b] != 0 ? 1 : 0;
            }
            long score = Score(rate + CostsUv[mode], distortion, s.LambdaUv);
            if (mode > 0 && score >= bestScore) continue;
            (bestScore, bestDistortion, bestRate, bestSet) = (score, distortion, rate, nonZero);
            mb.UvMode = (byte)mode;
            w.ChromaLevels.CopyTo(c.Levels.AsSpan(ChromaLevels));
            errors.CopyTo(bestErrors);
            (w.Chroma, w.OtherChroma) = (w.OtherChroma, w.Chroma);
        }
        c.Distortion += bestDistortion;
        c.Rate += bestRate;
        c.Header += CostsUv[mb.UvMode];
        c.NonZero |= bestSet;
        if (_diffuse) StoreErrors(x, y, bestErrors);
    }

    // ---- Second look ----

    /// <summary>Levels and pixels of one 4x4 block in a given mode.</summary>
    private uint Reconstruct4(Worker w, int block, Segment s, int mode, Span<short> levels, byte[] pixels)
    {
        int group = mode >> 2, at = group == 2 ? 4 * Stride : group * 16, lane = mode & 3;
        Vp8Rows prediction = Vp8Rows.Load(w.Prediction, SubPrediction + at);
        Vp8Rows rows = Vp8Blocks.Forward(Repeat(w, block), prediction);
        uint set;
        Span<short> blocks = w.Coefficients.AsSpan(0, 64);
        if (w.Trellis)
        {
            rows.ToBlocks().Store(blocks);
            set = SearchLevels(blocks.Slice(lane * 16, 16), levels, w.TopSet[block & 3] + w.LeftSet[block >> 2], 3, s.Y1!, s.LambdaTrellisI4);
            rows = Vp8Rows.Load(blocks).FromBlocks();
        }
        else
        {
            Vp8Blocks.Quantize(ref rows, s.Y1!).Store(blocks);
            blocks.Slice(lane * 16, 16).CopyTo(levels);
            set = Vp8Blocks.Set(Vector256.Create(blocks.Slice(lane * 16, 16)));
        }
        Vp8Blocks.WritePixels(Vp8Blocks.Inverse(rows, prediction), w.SubPixels, 0);
        CopyBlock(w.SubPixels.AsSpan(lane * 4), pixels.AsSpan((block >> 2) * 4 * Stride + (block & 3) * 4));
        return set != 0 ? 1u : 0;
    }

    /// <summary>SimpleQuantize: codes the chosen modes again, looking for better levels.</summary>
    private uint Requantize(Worker w, int x, int y, ref Macroblock mb, Segment s, Span<short> levels)
    {
        uint nonZero = 0;
        int modes = ModeIndex(x, y);
        if (mb.Is16)
        {
            Candidate c = w.Current;
            Reconstruct16(w, x, y, s, _modes[modes], c);
            c.Levels.AsSpan(0, ChromaLevels).CopyTo(levels);
            (w.Luma, c.Pixels) = (c.Pixels, w.Luma);
            nonZero = c.NonZero;
        }
        else
        {
            StartEdge(w, x, y);
            for (int block = 0; block < 16; block++)
            {
                Vp8Blocks.PredictLuma4(w.Prediction.AsSpan(SubPrediction), w.Edge.AsSpan(EdgeStart[block] - 5, 16));
                nonZero |= Reconstruct4(w, block, s, _modes[modes + (block >> 2) * _predStride + (block & 3)], levels.Slice(LumaLevels + block * 16, 16), w.Luma) << block;
                AdvanceEdge(w, block, w.Luma);
            }
        }
        return nonZero | ReconstructChosenChroma(w, x, y, s, mb.UvMode, levels);
    }

    private uint ReconstructChosenChroma(Worker w, int x, int y, Segment s, int mode, Span<short> levels)
    {
        Span<uint> set = stackalloc uint[8];
        Span<sbyte> errors = stackalloc sbyte[6];
        return ReconstructChroma(w, x, y, s, mode, levels[ChromaLevels..], set, errors, w.Chroma);
    }

    /// <summary>RefineUsingDistortion: the quick choice, which only looks at the predictions.</summary>
    private uint Refine(Worker w, int x, int y, ref Macroblock mb, Segment s, Span<short> levels)
    {
        bool both = _config.Method >= 2, use16 = both || mb.Is16;
        long best = MaxScore, limit = both ? _headerLimit : MaxScore;
        uint nonZero = 0;
        int modes = ModeIndex(x, y);
        w.Trellis = false;
        if (use16)
        {
            int bestMode = -1;
            for (int mode = 0; mode < 4; mode++)
            {
                if (mode > 0 && Costs16[mode] > limit) continue;
                Vector128<int> error = default;
                for (int r = 0; r < 4; r++)
                    error += Vp8Blocks.SquaredError(Vp8Rows.Load(w.Input, r * 4 * Stride), Vp8Rows.Load(w.Prediction, ((mode >> 1) * 16 + r * 4) * Stride + (mode & 1) * 16));
                long score = Vector128.Sum(error) * 256L + Costs16[mode] * 106;
                if (score < best) (best, bestMode) = (score, mode);
            }
            if ((x == 0 || y == 0) && IsFlat(w.Input))
            {
                bestMode = x == 0 ? 0 : 2;
                both = false;
            }
            SetModes(modes, (byte)bestMode);
            mb.Is16 = true;
        }
        if (both || !use16)
        {
            use16 = false;
            StartEdge(w, x, y);
            long score4 = s.I4Penalty, bits = 0;
            Span<int> errors = stackalloc int[12];
            for (int block = 0; block < 16; block++)
            {
                ReadOnlySpan<ushort> costs = SubModeCosts(w, modes, block);
                Vp8Blocks.PredictLuma4(w.Prediction.AsSpan(SubPrediction), w.Edge.AsSpan(EdgeStart[block] - 5, 16));
                Vp8Rows source = Repeat(w, block);
                for (int group = 0; group < 3; group++)
                    Vp8Blocks.SquaredError(source, Vp8Rows.Load(w.Prediction, SubPrediction + (group == 2 ? 4 * Stride : group * 16))).CopyTo(errors.Slice(group * 4, 4));
                int bestMode = 0;
                long bestScore = MaxScore;
                for (int mode = 0; mode < 10; mode++)
                {
                    long score = errors[mode] * 256L + costs[mode] * 11;
                    if (score < bestScore) (bestScore, bestMode) = (score, mode);
                }
                bits += costs[bestMode];
                w.SubModes[block] = (byte)bestMode;
                score4 += bestScore;
                if (score4 >= best || bits > limit)
                {
                    use16 = true;
                    break;
                }
                nonZero |= Reconstruct4(w, block, s, bestMode, levels.Slice(LumaLevels + block * 16, 16), w.OtherLuma) << block;
                AdvanceEdge(w, block, w.OtherLuma);
            }
        }
        if (!use16)
        {
            StoreSubModes(w, modes, ref mb);
            (w.Luma, w.OtherLuma) = (w.OtherLuma, w.Luma);
        }
        else
        {
            Candidate c = w.Current;
            Reconstruct16(w, x, y, s, _modes[modes], c);
            c.Levels.AsSpan(0, ChromaLevels).CopyTo(levels);
            (w.Luma, c.Pixels) = (c.Pixels, w.Luma);
            nonZero = c.NonZero;
        }
        if (_config.Method >= 1)
        {
            long bestScore = MaxScore;
            for (int mode = 0; mode < 4; mode++)
            {
                int prediction = ChromaPrediction + (mode >> 1) * 8 * Stride + (mode & 1) * 16;
                Vector128<int> error = Vp8Blocks.SquaredError(Vp8Rows.Load(w.Input, 16), Vp8Rows.Load(w.Prediction, prediction))
                    + Vp8Blocks.SquaredError(Vp8Rows.Load(w.Input, 16 + 4 * Stride), Vp8Rows.Load(w.Prediction, prediction + 4 * Stride));
                long score = Vector128.Sum(error) * 256L + CostsUv[mode] * 120;
                if (score < bestScore) (bestScore, mb.UvMode) = (score, (byte)mode);
            }
        }
        return nonZero | ReconstructChosenChroma(w, x, y, s, mb.UvMode, levels);
    }

    // ---- Levels ----

    private struct Node
    {
        internal short Level;
        internal bool Negative;
        internal byte Previous;
    }

    /// <summary>
    /// TrellisQuantizeBlock: picks between rounding down and up for each coefficient, weighing error against size.
    /// </summary>
    /// <param name="c">Raster ordered coefficients; become what the decoder will see.</param>
    /// <param name="levels">Zigzag ordered result.</param>
    /// <param name="context">Neighbours with levels.</param>
    /// <param name="type">Coefficient type; type 0 has no DC.</param>
    /// <param name="q">Quantiser.</param>
    /// <param name="lambda">Weight of the size.</param>
    /// <returns>Bit mask of the levels that are not zero.</returns>
    private uint SearchLevels(Span<short> c, Span<short> levels, int context, int type, Vp8Quantizer q, int lambda)
    {
        int first = type == 0 ? 1 : 0;
        c = c[..16];
        levels = levels[..16];
        Span<Node> nodes = stackalloc Node[32];
        int threshold = q.Step[1] * q.Step[1] / 4, last = first - 1;
        for (int n = 15; n >= first; n--)
        {
            int v = c[Vp8Tables.Zigzag[n]];
            if (v * v <= threshold) continue;
            last = n;
            break;
        }
        if (last < 15) last++;

        long best = (long)_costs.End(type, first, context) * lambda;
        int bestAt = -1, bestNode = 0, bestPrevious = 0;
        long score0 = context == 0 ? (long)_costs.Start(type, first, context) * lambda : 0, score1 = score0;
        int row0 = Vp8Costs.Row(type, first, context), row1 = row0;
        for (int n = first; n <= last; n++)
        {
            int j = Vp8Tables.Zigzag[n], step = q.Step[j], inverse = q.Inverse[j];
            bool negative = c[j] < 0;
            int v = Math.Abs((int)c[j]) + q.Sharpen[j];
            int level0 = Math.Min(v * inverse >> Vp8Quantizer.Precision, Vp8Costs.MaxLevel);
            int most = Math.Min((v * inverse + (0x80 << (Vp8Quantizer.Precision - 8))) >> Vp8Quantizer.Precision, Vp8Costs.MaxLevel);
            long next0 = MaxScore, next1 = MaxScore;
            for (int m = 0; m < 2; m++)
            {
                int level = level0 + m;
                if (level > most) continue;
                int error = v - level * step;
                long gain = 256L * (TrellisWeights[j] * (error * error - v * v));
                long score = score0 + (long)_costs.Level(row0, level) * lambda, other = score1 + (long)_costs.Level(row1, level) * lambda;
                int previous = 0;
                if (other < score) (score, previous) = (other, 1);
                score += gain;
                nodes[n * 2 + m] = new Node { Level = (short)level, Negative = negative, Previous = (byte)previous };
                if (m == 0) next0 = score;
                else next1 = score;
                if (level == 0 || score >= best) continue;
                long whole = score + (n < 15 ? (long)_costs.End(type, n + 1, Math.Min(level, 2)) * lambda : 0);
                if (whole < best) (best, bestAt, bestNode, bestPrevious) = (whole, n, m, previous);
            }
            (score0, score1) = (next0, next1);
            row0 = Vp8Costs.Row(type, n + 1, Math.Min(level0, 2));
            row1 = Vp8Costs.Row(type, n + 1, Math.Min(level0 + 1, 2));
        }

        c[first..].Clear();
        levels[first..].Clear();
        if (type == 0) levels[0] = 0;
        if (bestAt < 0) return 0;
        nodes[bestAt * 2 + bestNode].Previous = (byte)bestPrevious;
        uint set = 0;
        for (int n = bestAt, m = bestNode; n >= first; n--)
        {
            ref readonly Node node = ref nodes[n * 2 + m];
            int level = node.Negative ? -node.Level : node.Level, j = Vp8Tables.Zigzag[n];
            levels[n] = (short)level;
            if (level != 0) set |= 1u << n;
            c[j] = (short)(level * q.Step[j]);
            m = node.Previous;
        }
        return set;
    }
}
