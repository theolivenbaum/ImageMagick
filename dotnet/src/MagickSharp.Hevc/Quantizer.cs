using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Quantisation that weighs the error of each coefficient against the bits it costs with the present state of the contexts,
/// chooses the last position and drops 4x4 blocks in the same way, and then hides one sign per block. One per thread.
/// </summary>
internal sealed class Quantizer
{
    /// <summary>2^20 / LevelScale.</summary>
    private static ReadOnlySpan<int> Scale => [26214, 23302, 20560, 18396, 16384, 14564];

    /// <summary>Square of the step size by QP with the offset for the bit depth.</summary>
    private static readonly double[] SquaredSteps = [.. Enumerable.Range(0, 128).Select(qp => Math.Pow(2, (qp - 4) / 3.0))];

    private readonly int[] _scaled = new int[1024];
    private readonly short[] _nearest = new short[1024];
    private readonly byte[] _coded = new byte[81];
    // By scan position in the whole block: cost of the coefficient as chosen, and the part of it that is the significance flag.
    private readonly float[] _costs = new float[1024], _flagCosts = new float[1024], _blockCosts = new float[64];

    /// <summary>Quantises raster-order coefficients to levels.</summary>
    /// <param name="qp">With the offset for the bit depth.</param>
    /// <param name="lambda">Squared error per bit.</param>
    /// <param name="zeroCost">Bits saved when nothing remains: coded block flag of 1 instead of 0.</param>
    /// <returns>Whether any level is not 0.</returns>
    public bool Run(ReadOnlySpan<short> coefficients, Span<short> levels, int log2, int c, int scan, int qp, int depth, float lambda, float zeroCost, ReadOnlySpan<byte> contexts)
    {
        int count = 1 << 2 * log2, size = 1 << log2, shift = 14 + qp / 6 + 15 - depth - log2, scale = Scale[qp % 6];
        coefficients = coefficients[..count];
        levels = levels[..count];
        Span<int> scaled = _scaled.AsSpan(0, count);
        Span<short> nearest = _nearest.AsSpan(0, count);
        levels.Clear();
        Vector256<int> any = default, factor = Vector256.Create(scale), half = Vector256.Create(1 << shift - 1);
        for (int i = 0; i < count; i += 16)
        {
            (Vector256<int> a, Vector256<int> b) = Vector256.Widen(Vector256.Create(coefficients.Slice(i, 16)));
            a = Vector256.Abs(a) * factor;
            b = Vector256.Abs(b) * factor;
            a.CopyTo(scaled.Slice(i, 8));
            b.CopyTo(scaled.Slice(i + 8, 8));
            a = a + half >>> shift;
            b = b + half >>> shift;
            any |= a | b;
            Vector256.Narrow(a, b).CopyTo(nearest.Slice(i, 16));
        }
        if (any == Vector256<int>.Zero) return false;

        // Squared error in samples of 1 in "scaled": the step size of the QP is 2^((qp - 4) / 6).
        float weight = (float)(SquaredSteps[qp] / ((double)(1L << shift) * (1L << shift)));
        float bit = lambda / BitCounter.One;
        ReadOnlySpan<int> price = BitCounter.Costs;
        ReadOnlySpan<byte> blockScan = HevcTables.Scan(log2 - 2, scan), order = HevcTables.Scan(2, scan);
        ReadOnlySpan<byte> contextMap = HevcTables.SigContext.AsSpan(scan * 80, 80);
        int blockMask = (1 << log2 - 2) - 1, sigBase = HevcTables.SigCoeff + (c == 0 ? 0 : 27), greater1Base = HevcTables.Greater1 + (c == 0 ? 0 : 16);
        Span<byte> coded = _coded;
        coded.Clear();
        Span<float> costs = _costs, flagCosts = _flagCosts, blockCosts = _blockCosts;
        Span<short> block = stackalloc short[16];
        int greater1State = 1, firstBlock = -1;
        bool started = false;
        double total = 0;
        for (int i = blockScan.Length - 1; i >= 0; i--)
        {
            int position = blockScan[i], blockX = position & blockMask, blockY = position >> log2 - 2, codedAt = blockY * 9 + blockX;
            int origin = (blockY << 2 + log2) + (blockX << 2);
            uint mask = ResidualWriter.Load(nearest, origin, size, order, block);
            blockCosts[i] = 0;
            if (mask == 0 && !started) continue;
            if (firstBlock < 0) firstBlock = i;
            int right = coded[codedAt + 1], below = coded[codedAt + 9];
            int blockContext = contexts[HevcTables.CodedSubBlock + (c == 0 ? 0 : 2) + (right | below)];
            Span<float> cost = costs.Slice(i * 16, 16), flagCost = flagCosts.Slice(i * 16, 16);
            if (mask == 0 && i > 0)
            {
                blockCosts[i] = price[blockContext] * bit;
                total += blockCosts[i];
                cost.Clear();
                flagCost.Clear();
                continue;
            }

            int offset = sigBase;
            ReadOnlySpan<byte> map;
            if (log2 == 2) map = contextMap[64..];
            else
            {
                map = contextMap.Slice((right + 2 * below) * 16, 16);
                if (c == 0) offset += (i > 0 ? 3 : 0) + (log2 == 3 ? scan == 0 ? 9 : 15 : 21);
                else offset += log2 == 3 ? 9 : 12;
            }
            int set = (i == 0 || c > 0 ? 0 : 2) + (started && greater1State == 0 ? 1 : 0), previousState = greater1State;
            greater1State = 1;
            int n = 15;
            if (!started)
            {
                n = BitOperations.Log2(mask);
                cost[(n + 1)..].Clear();
                flagCost[(n + 1)..].Clear();
            }
            bool isFirst = !started;
            int numbered = 0, rice = 0;
            bool hasGreater = false;
            float sum = 0;
            uint chosen = 0;
            int greater2 = contexts[HevcTables.Greater2 + (c == 0 ? 0 : 4) + set];
            for (; n >= 0; n--)
            {
                int flagContext = contexts[n == 0 && i == 0 ? sigBase : offset + map[n]];
                float zero = price[flagContext] * bit;
                int max = block[n];
                if (max == 0)
                {
                    cost[n] = flagCost[n] = zero;
                    sum += zero;
                    continue;
                }
                int at = order[n], raster = origin + ((at >> 2) << log2) + (at & 3);
                float value = scaled[raster], step = 1 << shift;
                // The first coefficient of all has no flag, but which that is comes out later.
                float one = price[flagContext ^ 1] * bit, none = value * value * weight;
                float best = zero;
                int level = 0;
                for (int candidate = max; candidate >= Math.Max(max - 1, 1); candidate--)
                {
                    int bits = BitCounter.One, covered = 1;
                    if (numbered < 8)
                    {
                        int g = contexts[greater1Base + set * 4 + greater1State];
                        bits += price[g ^ (candidate > 1 ? 1 : 0)];
                        covered = 2;
                        if (candidate > 1 && !hasGreater)
                        {
                            bits += price[greater2 ^ (candidate > 2 ? 1 : 0)];
                            covered = 3;
                        }
                    }
                    if (candidate >= covered) bits += ResidualWriter.RemainingLength(candidate - covered, rice) * BitCounter.One;
                    float error = value - candidate * step, j = error * error * weight - none + one + bits * bit;
                    if (j < best) (best, level) = (j, candidate);
                }
                cost[n] = best;
                sum += best;
                if (level == 0) { flagCost[n] = zero; continue; }
                flagCost[n] = one;
                levels[raster] = (short)level;
                chosen |= 1u << n;
                int coveredTo = numbered >= 8 ? 1 : level > 1 && !hasGreater ? 3 : 2;
                if (numbered++ < 8)
                {
                    if (level > 1) (greater1State, hasGreater) = (0, true);
                    else if (greater1State is > 0 and < 3) greater1State++;
                }
                if (level >= coveredTo && level > 3 << rice) rice = Math.Min(rice + 1, 4);
            }

            if (isFirst && chosen == 0)
            {
                // As if there had been nothing at all.
                firstBlock = -1;
                greater1State = previousState;
                continue;
            }
            if (i > 0 && !isFirst)
            {
                float empty = price[blockContext] * bit, full = price[blockContext ^ 1] * bit;
                if (chosen == 0 || empty <= full + sum)
                {
                    for (n = 0; n < 16; n++) levels[origin + ((order[n] >> 2) << log2) + (order[n] & 3)] = 0;
                    cost.Clear();
                    flagCost.Clear();
                    blockCosts[i] = empty;
                    total += empty;
                    greater1State = previousState;
                    continue;
                }
                blockCosts[i] = full;
                sum += full;
            }
            if (chosen == 0) greater1State = previousState;
            started = true;
            coded[codedAt] = 1;
            total += sum;
        }
        if (firstBlock < 0) return false;

        // The last position: from the end, see what is won when everything behind a coefficient is dropped.
        double bestTotal = -zeroCost * bit;
        int last = -1;
        Span<int> lastX = stackalloc int[10], lastY = stackalloc int[10];
        LastPrices(contexts, log2, c, lastX, lastY);
        bool stop = false;
        for (int i = firstBlock; i >= 0 && !stop; i--)
        {
            int position = blockScan[i], blockX = position & blockMask, blockY = position >> log2 - 2, origin = (blockY << 2 + log2) + (blockX << 2);
            if (coded[blockY * 9 + blockX] == 0) { total -= blockCosts[i]; continue; }
            // The flag of the block with the last position is not sent.
            double flag = blockCosts[i];
            for (int n = 15; n >= 0; n--)
            {
                int at = order[n], x = (blockX << 2) + (at & 3), y = (blockY << 2) + (at >> 2), level = levels[(y << log2) + x];
                if (level != 0)
                {
                    (int px, int py) = scan == 2 ? (y, x) : (x, y);
                    double j = total - flag - flagCosts[i * 16 + n] + (lastX[ResidualWriter.PrefixOf(px)] + lastY[ResidualWriter.PrefixOf(py)]) * bit;
                    if (j < bestTotal) (bestTotal, last) = (j, i * 16 + n);
                    if (level > 1) { stop = true; break; }
                }
                total -= costs[i * 16 + n];
            }
            total -= flag;
        }
        if (last < 0)
        {
            levels.Clear();
            return false;
        }
        for (int i = firstBlock; i >= last >> 4; i--)
        {
            int position = blockScan[i], origin = (position >> log2 - 2 << 2 + log2) + ((position & blockMask) << 2);
            for (int n = 15; n >= 0 && i * 16 + n > last; n--) levels[origin + ((order[n] >> 2) << log2) + (order[n] & 3)] = 0;
        }
        FinishSigns(coefficients, levels, log2, last, shift, weight, lambda, blockScan, order);
        return true;
    }

    /// <summary>Cost of the two last position prefixes, with the bits of their suffixes.</summary>
    private static void LastPrices(ReadOnlySpan<byte> contexts, int log2, int c, Span<int> x, Span<int> y)
    {
        ReadOnlySpan<int> price = BitCounter.Costs;
        int offset = c == 0 ? 3 * (log2 - 2) + (log2 - 1 >> 2) : 15, shift = c == 0 ? log2 + 1 >> 2 : log2 - 2, max = 2 * log2 - 1;
        int sumX = 0, sumY = 0;
        for (int p = 0; p <= max; p++)
        {
            int suffix = p > 3 ? ((p >> 1) - 1) * BitCounter.One : 0;
            int cx = p < max ? contexts[HevcTables.LastX + offset + (p >> shift)] : 0, cy = p < max ? contexts[HevcTables.LastY + offset + (p >> shift)] : 0;
            x[p] = sumX + suffix + (p < max ? price[cx] : 0);
            y[p] = sumY + suffix + (p < max ? price[cy] : 0);
            sumX += price[cx ^ 1];
            sumY += price[cy ^ 1];
        }
    }

    /// <summary>
    /// Gives levels their signs, and changes one level by 1 in each block of 4x4 where the sign that is not sent would come
    /// out wrong (9.3.4.3 with sign_data_hiding_enabled_flag): the one that costs least.
    /// </summary>
    private void FinishSigns(ReadOnlySpan<short> coefficients, Span<short> levels, int log2, int last, int shift, float weight, float lambda, ReadOnlySpan<byte> blockScan, ReadOnlySpan<byte> order)
    {
        int size = 1 << log2, blockMask = (1 << log2 - 2) - 1;
        Span<short> block = stackalloc short[16];
        float step = 1 << shift;
        for (int i = last >> 4; i >= 0; i--)
        {
            int position = blockScan[i], origin = (position >> log2 - 2 << 2 + log2) + ((position & blockMask) << 2);
            uint mask = ResidualWriter.Load(levels, origin, size, order, block);
            if (mask == 0) continue;
            int high = BitOperations.Log2(mask), low = BitOperations.TrailingZeroCount(mask);
            if (high - low > 3)
            {
                int sum = Vector256.Sum(Vector256.Create<short>(block));
                int at = origin + ((order[low] >> 2) << log2) + (order[low] & 3);
                if ((sum & 1) != (coefficients[at] < 0 ? 1 : 0))
                {
                    float best = float.MaxValue;
                    int bestAt = 0, bestLevel = 0;
                    for (int n = i == last >> 4 ? last & 15 : 15; n >= low; n--)
                    {
                        at = origin + ((order[n] >> 2) << log2) + (order[n] & 3);
                        int level = block[n];
                        float error = _scaled[at] - level * step;
                        bool up = error > 0;
                        if (up && level >= short.MaxValue || !up && level == 0) continue;
                        // The ends of the run have to stay, or the decoder looks for the sign elsewhere.
                        if (!up && level == 1 && (n == low || n == high)) continue;
                        float changed = up ? error - step : error + step;
                        float bits = up ? level == 0 ? 4.5f : level == 1 ? 1.5f : 0.6f : level == 1 ? -4 : level == 2 ? -1.5f : -0.6f;
                        float j = (changed * changed - error * error) * weight + bits * lambda;
                        if (j < best) (best, bestAt, bestLevel) = (j, at, up ? level + 1 : level - 1);
                    }
                    // There is always the option to raise the lowest one.
                    if (best == float.MaxValue)
                    {
                        bestAt = origin + ((order[low] >> 2) << log2) + (order[low] & 3);
                        bestLevel = block[low] + 1;
                    }
                    levels[bestAt] = (short)bestLevel;
                }
            }
        }
        for (int i = 0; i < levels.Length; i += 16)
        {
            Vector256<short> sign = Vector256.Create(coefficients.Slice(i, 16)) >> 15;
            ((Vector256.Create<short>(levels.Slice(i, 16)) ^ sign) - sign).CopyTo(levels.Slice(i, 16));
        }
    }
}
