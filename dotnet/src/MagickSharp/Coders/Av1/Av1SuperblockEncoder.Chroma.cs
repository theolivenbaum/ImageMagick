using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>Chroma and lossless blocks.</summary>
internal sealed partial class Av1SuperblockEncoder
{
    /// <summary>Number of a block in its level of the partition tree.</summary>
    private static int NodeOf(int level, int x, int y)
    {
        int bx = (x & 15) >> (5 - level), by = (y & 15) >> (5 - level), node = 0;
        for (int i = 0; i < 4; i++) node |= (bx >> i & 1) << (2 * i) | (by >> i & 1) << (2 * i + 1);
        return node;
    }

    /// <summary>Which neighbours of a block are there, see <see cref="Av1Tables.Edges64"/>.</summary>
    private static int EdgesOf(int level, int x, int y)
    {
        int part = (x & 1) | (y & 1) << 1;
        if (level == 5) return part == 0 ? EdgeFlags.All : Av1Tables.Edges64[4][NodeOf(4, x, y) * Av1Tables.EdgeStride + 6 + part];
        return Av1Tables.Edges64[level][NodeOf(level, x, y) * Av1Tables.EdgeStride];
    }

    private Av1Predict.Place ChromaPlace(in Av1CodedBlock b, int k, int i, int cw, int ch, int uw, int uh)
    {
        Av1EncoderTile f = _f;
        int sx = f.Sx, sy = f.Sy, x = (b.X >> sx) + k, y = (b.Y >> sy) + i;
        int edges = EdgesOf(b.Level, b.X, b.Y);
        return new Av1Predict.Place
        {
            HasLeft = x > 0, HasTop = y > 0,
            HasTopRight = !((i > 0 || (edges & EdgeFlags.Top420 >> (f.Layout - 1)) == 0) && k + uw >= cw),
            HasBottomLeft = !(k > 0 || ((edges & EdgeFlags.Left420 >> (f.Layout - 1)) == 0 && i + uh >= ch)),
            TileWidth = ((f.Width4 >> sx) - x) * 4, TileHeight = ((f.Height4 >> sy) - y) * 4,
            FrameWidth = ((f.FrameWidth4 >> sx) - x) * 4, FrameHeight = ((f.FrameHeight4 >> sy) - y) * 4,
            FilterEdges = true, Smooth = Av1SyntaxContext.IsSmooth(f.Above.UvMode[b.X >> sx]) || Av1SyntaxContext.IsSmooth(_left.UvMode[(b.Y & 15) >> sy]),
            BitDepth = f.BitDepth,
        };
    }

    /// <summary>Decides and codes chroma of a block whose luma is settled.</summary>
    private void Chroma(ref Av1CodedBlock b)
    {
        Av1EncoderTile f = _f;
        int sx = f.Sx, sy = f.Sy, n4 = 32 >> b.Level, cw = n4 >> sx, ch = n4 >> sy, cx = b.X >> sx, cy = b.Y >> sy, lcy = (b.Y & 15) >> sy, w = cw * 4, h = ch * 4;
        int size = SquareSize(b.Level), tx = Av1Tables.MaxTransformForBlock[size * 4 + f.Layout];
        b.UvTx = (byte)tx;
        if (cw > Av1Tables.TransformInfo[tx * 8] || ch > Av1Tables.TransformInfo[tx * 8 + 1])
        {
            DividedChroma(ref b, tx, cw, ch);
            return;
        }
        Av1Predict.Place place = ChromaPlace(in b, 0, 0, cw, ch, cw, ch);
        bool mayCfl = (Av1Tables.CflAllowed >> size & 1) != 0;
        ReadOnlySpan<ushort> of = _costs.Of, modeCost = of.Slice(Av1Cdf.UvMode + ((mayCfl ? 13 : 0) + b.YMode) * 16, 16);
        ReadOnlySpan<ushort> alphaSigns = of.Slice(Av1Cdf.CflSign, 8);

        float best = float.MaxValue;
        int bestMode = 0, bestAngle = 0, bestU = 0, bestV = 0, countU = 0, countV = 0;
        Span<byte> order = stackalloc byte[4];
        int modes = 0;
        order[modes++] = b.YMode;
        if (mayCfl) order[modes++] = PredictionMode.FromLuma;
        if (b.YMode != PredictionMode.Dc) order[modes++] = PredictionMode.Dc;
        if (b.YMode != PredictionMode.Smooth) order[modes++] = PredictionMode.Smooth;
        foreach (byte mode in order[..modes])
        {
            int alphaU = 0, alphaV = 0, angle = mode == b.YMode ? b.YAngle : 0, bits = modeCost[mode];
            if (mode == PredictionMode.FromLuma)
            {
                PrepareLuma(f.Coded, in b, w, h);
                (alphaU, alphaV) = Alphas(cx, cy, w, h);
                if ((alphaU | alphaV) == 0) continue;
                bits += AlphaCost(of, alphaSigns, alphaU, alphaV);
            }
            else if (Av1SyntaxContext.IsDirectional(mode)) bits += of[Av1Cdf.AngleDelta + (mode - 1) * 8 + angle + 3];
            float cost = bits * _lambda;
            int type = ChromaType(mode, tx), counts = 0;
            for (int p = 1; p < 3; p++)
            {
                int at = f.At(f.Coded, p, cx, cy), stride = f.Coded.Strides[p];
                PredictChroma(f.Coded.Planes[p], at, stride, w, h, mode, angle, p == 1 ? alphaU : alphaV, in place);
                Av1BlockMath.Subtract(f.Source.Planes[p].AsSpan(f.At(f.Source, p, cx, cy)), f.Source.Strides[p], f.Coded.Planes[p].AsSpan(at), stride, w, h, _residual);
                ReadOnlySpan<byte> above = f.Above.Levels[p].AsSpan(cx, cw), left = _left.Levels[p].AsSpan(lcy, ch);
                cost += Av1BlockMath.Energy(_residual.AsSpan(0, w * h))
                    + Trial(tx, type, mode, p, Av1SyntaxContext.DcSign(above, left), Av1SyntaxContext.ChromaSkip(above, left, false), out int count);
                counts |= p == 1 ? count : count << 16;
                if (cost >= best) break;
                Keep(p);
            }
            if (cost >= best) continue;
            (best, bestMode, bestAngle, bestU, bestV, countU, countV) = (cost, mode, angle, alphaU, alphaV, counts & 0xFFFF, counts >> 16);
            (_trialChroma, _bestChroma) = (_bestChroma, _trialChroma);
        }

        if (f.Screen) ChromaPalette(ref b, tx, cx, cy, w, h, of, modeCost[PredictionMode.Dc], ref best, ref countU, ref countV);
        if (b.PaletteUv != 0) bestMode = PredictionMode.Dc;
        (b.UvMode, b.UvAngle, b.AlphaU, b.AlphaV) = ((byte)bestMode, (sbyte)bestAngle, (sbyte)bestU, (sbyte)bestV);
        b.ChromaStart = _blocks.StreamLength;
        int any = 0, chosenType = ChromaType(bestMode, tx), most = 2 * (Math.Min(w, 32) * Math.Min(h, 32) + 1);
        if (bestMode == PredictionMode.FromLuma) PrepareLuma(f.Coded, in b, w, h);
        if (f.Screen)
        {
            CommitPalette(ref b, 1, b.X, b.Y & 15, n4, w, h, _uvColors, _uvMap);
            b.ChromaStart = _blocks.StreamLength;
        }
        Span<int> stream = _blocks.Reserve(most);
        int before = stream.Length;
        for (int p = 1; p < 3; p++)
        {
            int at = f.At(f.Coded, p, cx, cy), stride = f.Coded.Strides[p];
            if (b.PaletteUv != 0) Av1Palette.Paint(_uvColors.AsSpan((p - 1) * 8), _uvMap, w, f.Coded.Planes[p].AsSpan(at), stride, w, h);
            else PredictChroma(f.Coded.Planes[p], at, stride, w, h, bestMode, bestAngle, p == 1 ? bestU : bestV, in place);
            Span<byte> above = f.Above.Levels[p].AsSpan(cx, cw), left = _left.Levels[p].AsSpan(lcy, ch);
            (_best, _bestChroma[p - 1]) = (_bestChroma[p - 1], _best);
            Finish(ref stream, tx, chosenType, bestMode, p, Av1SyntaxContext.DcSign(above, left), Av1SyntaxContext.ChromaSkip(above, left, false),
                p == 1 ? countU : countV, f.Coded.Planes[p].AsSpan(at), stride, above, left, above, left, out int coded);
            any |= coded;
        }
        _blocks.StreamLength += before - stream.Length;
        b.Skip = b.LumaSkip && any == 0;
        f.Above.UvMode.AsSpan(cx, cw).Fill(b.UvMode);
        _left.UvMode.AsSpan(lcy, ch).Fill(b.UvMode);
    }

    private readonly ushort[] _uvColors = new ushort[2 * Av1Palette.Most];
    private readonly byte[] _uvMap = new byte[64 * 64];

    /// <summary>Tries palettes for both chroma planes against the best cost so far.</summary>
    private void ChromaPalette(ref Av1CodedBlock b, int tx, int cx, int cy, int w, int h, ReadOnlySpan<ushort> of, int dcCost, ref float best, ref int countU, ref int countV)
    {
        Av1EncoderTile f = _f;
        ReadOnlySpan<ushort> u = f.Source.Planes[1].AsSpan(f.At(f.Source, 1, cx, cy)), v = f.Source.Planes[2].AsSpan(f.At(f.Source, 2, cx, cy));
        int sStride = f.Source.Strides[1], colors = _palette.Count(u, v, sStride, w, h), kind = 2 * (5 - b.Level) - 2, type = ChromaType(PredictionMode.Dc, tx);
        if (colors < 2) return;
        Span<ushort> cache = stackalloc ushort[16];
        cache = cache[..Av1Palette.Cache(f.Above, _left, b.X, b.Y & 15, 1, cache)];
        for (int k = Math.Min(colors, Av1Palette.Most); k >= 2; k--)
        {
            int size = _palette.Cluster(k, w * h);
            if (size < 2) break;
            float cost = (dcCost + of[Av1Cdf.PaletteUv + (b.PaletteY != 0 ? 2 : 0) + 1] + Av1Palette.ColorCost(_palette.Colors, size, 1, kind, cache, f.BitDepth, of)
                + _palette.MapCost(1, size, w, h, of)) * _lambda;
            int counts = 0;
            for (int p = 1; p < 3 && cost < best; p++)
            {
                int at = f.At(f.Coded, p, cx, cy), stride = f.Coded.Strides[p];
                Av1Palette.Paint(_palette.Colors.AsSpan((p - 1) * 8), _palette.Map, w, f.Coded.Planes[p].AsSpan(at), stride, w, h);
                Av1BlockMath.Subtract(p == 1 ? u : v, sStride, f.Coded.Planes[p].AsSpan(at), stride, w, h, _residual);
                ReadOnlySpan<byte> above = f.Above.Levels[p].AsSpan(cx, w / 4), left = _left.Levels[p].AsSpan((b.Y & 15) >> f.Sy, h / 4);
                cost += Av1BlockMath.Energy(_residual.AsSpan(0, w * h))
                    + Trial(tx, type, PredictionMode.Dc, p, Av1SyntaxContext.DcSign(above, left), Av1SyntaxContext.ChromaSkip(above, left, false), out int count);
                counts |= p == 1 ? count : count << 16;
                Keep(p);
            }
            if (cost >= best) continue;
            (best, b.PaletteUv, countU, countV) = (cost, (byte)size, counts & 0xFFFF, counts >> 16);
            (_trialChroma, _bestChroma) = (_bestChroma, _trialChroma);
            _palette.Colors.CopyTo(_uvColors);
            _palette.Map.AsSpan(0, w * h).CopyTo(_uvMap);
        }
    }

    /// <summary>
    /// Chroma of a block that is larger than any transform for chroma. Such blocks are smooth: they get the mode of luma.
    /// </summary>
    private void DividedChroma(ref Av1CodedBlock b, int tx, int cw, int ch)
    {
        Av1EncoderTile f = _f;
        int step = Av1Tables.TransformInfo[tx * 8], n = step * 4, any = 0, type = ChromaType(b.YMode, tx);
        if (f.Screen) CommitPalette(ref b, 1, b.X, b.Y & 15, 32 >> b.Level, 0, 0, default, default);
        (b.UvMode, b.UvAngle, b.ChromaStart) = (b.YMode, b.YAngle, _blocks.StreamLength);
        for (int p = 1; p < 3; p++)
            for (int i = 0; i < ch; i += step)
                for (int k = 0; k < cw; k += step)
                {
                    int cx = (b.X >> f.Sx) + k, cy = (b.Y >> f.Sy) + i, at = f.At(f.Coded, p, cx, cy), stride = f.Coded.Strides[p];
                    PredictChroma(f.Coded.Planes[p], at, stride, n, n, b.UvMode, b.UvAngle, 0, ChromaPlace(in b, k, i, cw, ch, step, step));
                    Av1BlockMath.Subtract(f.Source.Planes[p].AsSpan(f.At(f.Source, p, cx, cy)), f.Source.Strides[p], f.Coded.Planes[p].AsSpan(at), stride, n, n, _residual);
                    Span<byte> above = f.Above.Levels[p].AsSpan(cx, step), left = _left.Levels[p].AsSpan(((b.Y & 15) >> f.Sy) + i, step);
                    int sign = Av1SyntaxContext.DcSign(above, left), skip = Av1SyntaxContext.ChromaSkip(above, left, true);
                    Trial(tx, type, b.UvMode, p, sign, skip, out int count);
                    (_coefficients, _best) = (_best, _coefficients);
                    Span<int> stream = _blocks.Reserve(1025);
                    int before = stream.Length;
                    Finish(ref stream, tx, type, b.UvMode, p, sign, skip, count, f.Coded.Planes[p].AsSpan(at), stride, above, left, above, left, out int coded);
                    _blocks.StreamLength += before - stream.Length;
                    any |= coded;
                }
        b.Skip = b.LumaSkip && any == 0;
        f.Above.UvMode.AsSpan(b.X >> f.Sx, cw).Fill(b.UvMode);
        _left.UvMode.AsSpan((b.Y & 15) >> f.Sy, ch).Fill(b.UvMode);
    }

    private float[][] _trialChroma = [new float[1024 + 16], new float[1024 + 16]], _bestChroma = [new float[1024 + 16], new float[1024 + 16]];

    private void Keep(int p) => (_coefficients, _trialChroma[p - 1]) = (_trialChroma[p - 1], _coefficients);

    private static int ChromaType(int mode, int tx) => Av1Tables.TransformInfo[tx * 8 + 5] > 2 ? TxType.DctDct : Av1Tables.TxTypeFromUvMode[mode];

    private void PredictChroma(ushort[] plane, int at, int stride, int w, int h, int mode, int angle, int alpha, in Av1Predict.Place place)
    {
        if (alpha != 0)
            Av1Predict.ChromaFromLuma(plane.AsSpan(at), stride, _ac, w, h, Av1Predict.DcValue(plane, at, stride, w, h, in place, _edges), alpha, (1 << place.BitDepth) - 1);
        else Av1Predict.Predict(plane, at, stride, w, h, mode == PredictionMode.FromLuma ? PredictionMode.Dc : mode, angle, in place, _edges, _scratch);
    }

    private void PrepareLuma(Av1Picture picture, in Av1CodedBlock b, int w, int h)
        => Av1Predict.LumaForChroma(_ac, picture.Planes[0].AsSpan(_f.At(picture, 0, b.X, b.Y)), picture.Strides[0], w, h, w, h, _f.Sx, _f.Sy);

    /// <summary>The factors that predict chroma from luma best, in eighths.</summary>
    private (int U, int V) Alphas(int cx, int cy, int w, int h)
    {
        Av1EncoderTile f = _f;
        Span<int> alpha = stackalloc int[2];
        alpha.Clear();
        ReadOnlySpan<short> ac = _ac.AsSpan(0, w * h);
        long square = Product(ac, ac);
        if (square == 0) return (0, 0);
        for (int p = 1; p < 3; p++)
        {
            int sStride = f.Source.Strides[p];
            // The mean of ac is zero: a constant in the other factor does not matter.
            ReadOnlySpan<ushort> source = f.Source.Planes[p].AsSpan(f.At(f.Source, p, cx, cy));
            long product = 0;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<ushort> row = source.Slice(y * sStride, w);
                ReadOnlySpan<short> a = ac.Slice(y * w, w);
                Vector128<int> sum = default;
                int x = 0;
                for (; x <= w - 8; x += 8)
                {
                    Vector128<short> va = Vector128.Create(a[x..]), vs = Vector128.Create(row[x..]).AsInt16();
                    sum += Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(va, vs)
                        : Vector128.WidenLower(va) * Vector128.WidenLower(vs) + Vector128.WidenUpper(va) * Vector128.WidenUpper(vs);
                }
                product += Vector128.Sum(sum);
                for (; x < w; x++) product += a[x] * row[x];
            }
            alpha[p - 1] = (int)Math.Clamp(Math.Round(64.0 * product / square), -16, 16);
        }
        return (alpha[0], alpha[1]);

        static long Product(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
        {
            long sum = 0;
            for (int i = 0; i < a.Length && i < b.Length; i++) sum += a[i] * b[i];
            return sum;
        }
    }

    private static int AlphaCost(ReadOnlySpan<ushort> of, ReadOnlySpan<ushort> signs, int u, int v)
    {
        int su = u == 0 ? 0 : u < 0 ? 1 : 2, sv = v == 0 ? 0 : v < 0 ? 1 : 2, cost = signs[su * 3 + sv - 1];
        if (su != 0) cost += of[Av1Cdf.CflAlpha + ((su == 2 ? 3 : 0) + sv) * 16 + Math.Abs(u) - 1];
        if (sv != 0) cost += of[Av1Cdf.CflAlpha + ((sv == 2 ? 3 : 0) + su) * 16 + Math.Abs(v) - 1];
        return cost;
    }

    // ---- Lossless: 4x4 transforms only, predicted from the source itself ----

    /// <summary>[unit of the superblock * 13 + mode]: estimated 1/256 bits of the luma residual.</summary>
    private readonly int[] _modeBits = new int[256 * 13];
    /// <summary>For 4:4:4, the same for chroma with the best mode for luma, and with prediction from luma if that is better.</summary>
    private readonly int[] _chromaBits = new int[256], _chromaLeast = new int[256];

    private void LosslessSuperblock(int x4, int y4)
    {
        Av1EncoderTile f = _f;
        Av1Picture s = f.Source;
        int wide = Math.Min(16, f.Width4 - x4), high = Math.Min(16, f.Height4 - y4), stride = s.Strides[0];
        ushort[] plane = s.Planes[0];
        Span<ushort> saved = stackalloc ushort[16];
        for (int y = 0; y < high; y++)
            for (int x = 0; x < wide; x++)
            {
                int at = f.At(s, 0, x4 + x, y4 + y), best = 0;
                Av1Predict.Place place = PlaceOf(x4 + x, y4 + y, 0, 0, 1, 1, EdgesOf(5, x, y), false);
                Av1BlockMath.Copy(plane.AsSpan(at), stride, saved, 4, 4, 4);
                Span<int> bits = _modeBits.AsSpan((y * 16 + x) * 13, 13);
                for (int mode = 0; mode < 13; mode++)
                {
                    Av1Predict.Predict(plane, at, stride, 4, 4, mode, 0, in place, _edges, _scratch);
                    bits[mode] = ResidualBits(saved, plane.AsSpan(at), stride);
                    if (bits[mode] < bits[best]) best = mode;
                }
                Av1BlockMath.Copy(saved, 4, plane.AsSpan(at), stride, 4, 4);
                if (f.Layout != 3) continue;

                // Only blocks of 4x4 can predict chroma from luma here.
                var b = new Av1CodedBlock { X = (ushort)(x4 + x), Y = (ushort)(y4 + y), Level = 5 };
                PrepareLuma(s, in b, 4, 4);
                (int u, int v) = Alphas(b.X, b.Y, 4, 4);
                place = ChromaPlace(in b, 0, 0, 1, 1, 1, 1);
                int same = (int)(LosslessBits(1, b.X, b.Y, best, 0, 0, in place) + LosslessBits(2, b.X, b.Y, best, 0, 0, in place));
                int fromLuma = (u | v) == 0 ? same : (int)(LosslessBits(1, b.X, b.Y, PredictionMode.FromLuma, 0, u, in place)
                    + LosslessBits(2, b.X, b.Y, PredictionMode.FromLuma, 0, v, in place)) + 5 * Av1Costs.Bit;
                (_chromaBits[y * 16 + x], _chromaLeast[y * 16 + x]) = (same, Math.Min(same, fromLuma));
            }
        LosslessEstimate(1, 0, x4, y4);
        LosslessNode(1, 0, x4, y4);
    }

    private static readonly byte[] s_levelBits = [.. Enumerable.Range(0, 256).Select(static v => (byte)Math.Min(255, v == 0 ? 10 : 32 * (1.6 + 1.55 * Math.Log2(v))))];

    /// <summary>Bits of the transformed difference, estimated from the sizes of the levels.</summary>
    private static int ResidualBits(ReadOnlySpan<ushort> source, ReadOnlySpan<ushort> prediction, int stride)
    {
        Span<short> d = stackalloc short[16];
        Span<int> c = stackalloc int[16];
        Av1BlockMath.Subtract(source, 4, prediction, stride, 4, 4, d);
        Av1ForwardTransform.WalshHadamard(d, 4, c);
        ReadOnlySpan<byte> table = s_levelBits;
        ReadOnlySpan<ushort> scan = Av1Tables.Scans[TxSize.T4x4].AsSpan(0, 16);
        int last = 15;
        while (last >= 0 && c[scan[last]] == 0) last--;
        // The flag for an empty block; else that and where the coefficients end.
        if (last < 0) return Av1Costs.Bit / 4;
        int sum = 48;
        for (int i = 0; i <= last; i++) sum += table[Math.Min(Math.Abs(c[scan[i] & 15]), 255)];
        return sum * 8;
    }

    /// <summary>What the estimates say about a node of the partition tree, by level and number.</summary>
    private struct Estimate
    {
        public bool Split;
        /// <summary>Mode, or <see cref="PaletteMode"/>.</summary>
        public byte Mode;
    }

    private const int PaletteMode = 255;
    private readonly Estimate[][] _estimates = [[], new Estimate[1], new Estimate[4], new Estimate[16], new Estimate[64], new Estimate[256]];

    /// <summary>Best mode of a square by the estimates and its bits.</summary>
    private long LosslessBest(int level, int x, int y, out int mode)
    {
        int n4 = 32 >> level, ly = y & 15;
        Span<long> sums = stackalloc long[13];
        sums.Clear();
        for (int i = ly; i < ly + n4; i++)
            for (int k = x & 15; k < (x & 15) + n4; k++)
            {
                ReadOnlySpan<int> bits = _modeBits.AsSpan((i * 16 + k) * 13, 13);
                for (int m = 0; m < bits.Length; m++) sums[m] += bits[m];
            }
        mode = 0;
        for (int m = 1; m < 13; m++)
            if (sums[m] < sums[mode]) mode = m;
        long best = sums[mode] + 4 * Av1Costs.Bit;
        if (_f.Screen && level < 5)
        {
            int stride = _f.Source.Strides[0], n = n4 * 4;
            if (_palette.Count(_f.Source.Planes[0].AsSpan(_f.At(_f.Source, 0, x, y)), default, stride, n, n) >= 2)
            {
                int size = _palette.Cluster(Av1Palette.Most, n * n);
                Span<ushort> cache = stackalloc ushort[16];
                cache = cache[..Av1Palette.Cache(_f.Above, _left, x, ly, 0, cache)];
                long bits = Av1Palette.ColorCost(_palette.Colors, size, 0, 2 * (5 - level) - 2, cache, _f.BitDepth, _costs.Of) + _palette.MapCost(0, size, n, n, _costs.Of)
                    + 4 * Av1Costs.Bit + LosslessPaletteBits(0, x, y, n, n);
                if (bits < best) (best, mode) = (bits, PaletteMode);
            }
        }
        if (_f.Layout == 3)
        {
            ReadOnlySpan<int> chroma = level == 5 ? _chromaLeast : _chromaBits;
            long sum = 0;
            for (int i = ly; i < ly + n4; i++)
                foreach (int bits in chroma.Slice(i * 16 + (x & 15), n4)) sum += bits;
            if (_f.Screen && level < 5) sum = Math.Min(sum, LosslessChromaPalette(level, x, y, x, y, n4, n4, sum, out _));
            best += sum;
        }
        // Chroma mode, partition and flags.
        return best + (level == 5 ? 3 : 5) * Av1Costs.Bit;
    }

    private long LosslessEstimate(int level, int node, int x, int y)
    {
        int n4 = 32 >> level, half = n4 / 2;
        long whole = long.MaxValue, parts = 0;
        ref Estimate e = ref _estimates[level][node];
        if (x + n4 <= _f.Width4 && y + n4 <= _f.Height4)
        {
            whole = LosslessBest(level, x, y, out int mode);
            e.Mode = (byte)mode;
        }
        e.Split = false;
        // Blocks of 4x4 share chroma when that is subsampled, which is not supported here.
        if (level == (_f.Layout is 0 or 3 ? 5 : 4)) return whole;
        for (int i = 0; i < 4; i++)
        {
            int px = x + (i & 1) * half, py = y + (i >> 1) * half;
            if (px < _f.Width4 && py < _f.Height4) parts += LosslessEstimate(level + 1, node * 4 + i, px, py);
        }
        e.Split = parts < whole;
        return Math.Min(parts, whole);
    }

    private void LosslessNode(int level, int node, int x, int y)
    {
        Estimate e = _estimates[level][node];
        if (!e.Split)
        {
            LosslessBlock(level, x, y, e.Mode);
            return;
        }
        int half = 16 >> level;
        for (int i = 0; i < 4; i++)
        {
            int px = x + (i & 1) * half, py = y + (i >> 1) * half;
            if (px < _f.Width4 && py < _f.Height4) LosslessNode(level + 1, node * 4 + i, px, py);
        }
    }

    private void LosslessBlock(int level, int x, int y, int mode)
    {
        Av1EncoderTile f = _f;
        int n4 = 32 >> level, ly = y & 15;
        bool palette = mode == PaletteMode;
        if (palette) mode = PredictionMode.Dc;
        ref Av1CodedBlock b = ref _blocks.Add();
        b = new Av1CodedBlock { X = (ushort)x, Y = (ushort)y, Level = (byte)level, YMode = (byte)mode };
        if (f.Screen)
        {
            if (palette)
            {
                _palette.Count(f.Source.Planes[0].AsSpan(f.At(f.Source, 0, x, y)), default, f.Source.Strides[0], n4 * 4, n4 * 4);
                b.PaletteY = (byte)_palette.Cluster(Av1Palette.Most, n4 * n4 * 16);
            }
            CommitPalette(ref b, 0, x, ly, n4, n4 * 4, n4 * 4, _palette.Colors, _palette.Map);
        }
        ReadOnlySpan<ushort> colors = palette ? _palette.Colors : default;
        b.LumaStart = _blocks.StreamLength;
        bool smooth = Av1SyntaxContext.IsSmooth(f.Above.Mode[x]) || Av1SyntaxContext.IsSmooth(_left.Mode[ly]);
        int edges = EdgesOf(level, x, y), any = 0;
        if (level < 5 && Av1SyntaxContext.IsDirectional(mode)) b.YAngle = (sbyte)LosslessAngle(x, y, n4, edges, smooth, mode);
        for (int i = 0; i < n4; i++)
            for (int k = 0; k < n4; k++)
                any |= LosslessTransform(0, x + k, y + i, mode, b.YAngle, 0, PlaceOf(x, y, k, i, n4, 1, edges, smooth), colors, (i * n4 * 4 + k) * 4, n4 * 4);
        f.Above.Mode.AsSpan(x, n4).Fill((byte)mode);
        _left.Mode.AsSpan(ly, n4).Fill((byte)mode);
        if (f.Layout != 0)
        {
            int sx = f.Sx, sy = f.Sy, cw = n4 >> sx, ch = n4 >> sy;
            LosslessChromaMode(ref b, cw, ch);
            if (f.Screen) CommitPalette(ref b, 1, x, ly, n4, cw * 4, ch * 4, _palette.Colors, _palette.Map);
            b.ChromaStart = _blocks.StreamLength;
            if (b.UvMode == PredictionMode.FromLuma) PrepareLuma(f.Source, in b, 4, 4);
            for (int p = 1; p < 3; p++)
                for (int i = 0; i < ch; i++)
                    for (int k = 0; k < cw; k++)
                        any |= LosslessTransform(p, (x >> sx) + k, (y >> sy) + i, b.UvMode, b.UvAngle, p == 1 ? b.AlphaU : b.AlphaV, ChromaPlace(in b, k, i, cw, ch, 1, 1),
                            b.PaletteUv != 0 ? _palette.Colors.AsSpan((p - 1) * Av1Palette.Most) : default, (i * cw * 4 + k) * 4, cw * 4);
            f.Above.UvMode.AsSpan(x >> sx, cw).Fill(b.UvMode);
            _left.UvMode.AsSpan(ly >> sy, ch).Fill(b.UvMode);
        }
        b.Skip = b.LumaSkip = any == 0;
    }

    /// <summary>Tries the directions near a mode's own.</summary>
    private int LosslessAngle(int x, int y, int n4, int edges, bool smooth, int mode)
    {
        long best = long.MaxValue;
        int angle = 0;
        for (int a = -2; a <= 2; a += 2)
        {
            long bits = 0;
            for (int i = 0; i < n4; i++)
                for (int k = 0; k < n4; k++) bits += LosslessBits(0, x + k, y + i, mode, a, 0, PlaceOf(x, y, k, i, n4, 1, edges, smooth));
            if (bits < best) (best, angle) = (bits, a);
        }
        return angle;
    }

    private void LosslessChromaMode(ref Av1CodedBlock b, int cw, int ch)
    {
        Av1EncoderTile f = _f;
        int cx = b.X >> f.Sx, cy = b.Y >> f.Sy;
        long best = long.MaxValue;
        Span<byte> order = [b.YMode, PredictionMode.Dc, PredictionMode.Paeth, PredictionMode.Smooth, PredictionMode.FromLuma];
        (int bestU, int bestV) = (0, 0);
        foreach (byte mode in order[..(cw == 1 && ch == 1 ? 5 : 4)])
        {
            int u = 0, v = 0, angle = mode == b.YMode ? b.YAngle : 0;
            if (mode == PredictionMode.FromLuma)
            {
                PrepareLuma(f.Source, in b, 4, 4);
                (u, v) = Alphas(cx, cy, 4, 4);
                if ((u | v) == 0) continue;
            }
            long bits = mode == b.YMode ? 0 : 3 * Av1Costs.Bit;
            for (int p = 1; p < 3; p++)
                for (int i = 0; i < ch; i++)
                    for (int k = 0; k < cw; k++) bits += LosslessBits(p, cx + k, cy + i, mode, angle, p == 1 ? u : v, ChromaPlace(in b, k, i, cw, ch, 1, 1));
            if (bits >= best) continue;
            (best, b.UvMode, b.UvAngle, bestU, bestV) = (bits, mode, (sbyte)angle, u, v);
        }
        (b.AlphaU, b.AlphaV) = ((sbyte)bestU, (sbyte)bestV);
        if (!f.Screen || b.Level == 5 || LosslessChromaPalette(b.Level, b.X, b.Y, cx, cy, cw, ch, best, out int size) >= best) return;
        (b.UvMode, b.UvAngle, b.AlphaU, b.AlphaV, b.PaletteUv) = (PredictionMode.Dc, 0, 0, 0, (byte)size);
    }

    /// <summary>Bits of chroma with a palette, which is left in <see cref="_palette"/>; more than the limit if there is none.</summary>
    private long LosslessChromaPalette(int level, int x, int y, int cx, int cy, int cw, int ch, long limit, out int size)
    {
        Av1EncoderTile f = _f;
        int w = cw * 4, h = ch * 4;
        size = 0;
        if (_palette.Count(f.Source.Planes[1].AsSpan(f.At(f.Source, 1, cx, cy)), f.Source.Planes[2].AsSpan(f.At(f.Source, 2, cx, cy)), f.Source.Strides[1], w, h) < 2)
            return long.MaxValue;
        size = _palette.Cluster(Av1Palette.Most, w * h);
        Span<ushort> cache = stackalloc ushort[16];
        cache = cache[..Av1Palette.Cache(f.Above, _left, x, y & 15, 1, cache)];
        long bits = Av1Palette.ColorCost(_palette.Colors, size, 1, 2 * (5 - level) - 2, cache, f.BitDepth, _costs.Of);
        if (bits < limit) bits += _palette.MapCost(1, size, w, h, _costs.Of);
        if (bits < limit) bits += LosslessPaletteBits(1, cx, cy, w, h) + LosslessPaletteBits(2, cx, cy, w, h);
        return bits;
    }

    /// <summary>Estimate for the difference between a block and its palette.</summary>
    private long LosslessPaletteBits(int p, int x, int y, int w, int h)
    {
        if (_palette.Exact) return 0;
        ReadOnlySpan<ushort> source = _f.Source.Planes[p].AsSpan(_f.At(_f.Source, p, x, y)), colors = _palette.Colors.AsSpan(p == 2 ? Av1Palette.Most : 0);
        int stride = _f.Source.Strides[p];
        Span<ushort> painted = stackalloc ushort[16], pixels = stackalloc ushort[16];
        long bits = 0;
        for (int i = 0; i < h; i += 4)
            for (int k = 0; k < w; k += 4)
            {
                Av1Palette.Paint(colors, _palette.Map.AsSpan(i * w + k), w, painted, 4, 4, 4);
                Av1BlockMath.Copy(source[(i * stride + k)..], stride, pixels, 4, 4, 4);
                bits += ResidualBits(pixels, painted, 4);
            }
        return bits;
    }

    private void LosslessPredict(int p, int at, int stride, int mode, int angle, int alpha, in Av1Predict.Place place)
        => PredictChroma(_f.Source.Planes[p], at, stride, 4, 4, mode, angle, alpha, in place);

    private long LosslessBits(int p, int x, int y, int mode, int angle, int alpha, in Av1Predict.Place place)
    {
        ushort[] plane = _f.Source.Planes[p];
        int at = _f.At(_f.Source, p, x, y), stride = _f.Source.Strides[p];
        Span<ushort> saved = stackalloc ushort[16];
        Av1BlockMath.Copy(plane.AsSpan(at), stride, saved, 4, 4, 4);
        LosslessPredict(p, at, stride, mode, angle, alpha, in place);
        int bits = ResidualBits(saved, plane.AsSpan(at), stride);
        Av1BlockMath.Copy(saved, 4, plane.AsSpan(at), stride, 4, 4);
        return bits;
    }

    private int LosslessTransform(int p, int x, int y, int mode, int angle, int alpha, in Av1Predict.Place place, ReadOnlySpan<ushort> colors, int mapAt, int mapStride)
    {
        ushort[] plane = _f.Source.Planes[p];
        int at = _f.At(_f.Source, p, x, y), stride = _f.Source.Strides[p];
        Span<ushort> saved = stackalloc ushort[16];
        Span<short> d = stackalloc short[16];
        Span<int> c = stackalloc int[16];
        Av1BlockMath.Copy(plane.AsSpan(at), stride, saved, 4, 4, 4);
        if (colors.IsEmpty) LosslessPredict(p, at, stride, mode, angle, alpha, in place);
        else Av1Palette.Paint(colors, _palette.Map.AsSpan(mapAt), mapStride, plane.AsSpan(at), stride, 4, 4);
        Av1BlockMath.Subtract(saved, 4, plane.AsSpan(at), stride, 4, 4, d);
        Av1BlockMath.Copy(saved, 4, plane.AsSpan(at), stride, 4, 4);
        Av1ForwardTransform.WalshHadamard(d, 4, c);
        Span<int> stream = _blocks.Reserve(17);
        ReadOnlySpan<ushort> scan = Av1Tables.Scans[TxSize.T4x4];
        int count = 0;
        for (int i = 0; i < 16; i++)
            if ((stream[i + 1] = c[scan[i]]) != 0) count = i + 1;
        stream[0] = count;
        _blocks.StreamLength += count + 1;
        return count;
    }
}
