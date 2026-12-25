// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>From blocks to coefficients (enc_group.cc), their order (enc_coeff_order.cc), and tokens (enc_entropy_coder.cc).</summary>
internal sealed partial class JxlVarDctEncoder
{
    /// <summary>For each group the coefficients of its transforms, in turn X, Y and B.</summary>
    private readonly int[][] _coefficients;
    private readonly JxlTokens[] _tokens;
    private JxlBlockContexts _contexts = new();
    private JxlEntropyCode? _code;

    /// <summary>Orders that differ from the natural ones, as bits, and all orders, by 3 * order + channel.</summary>
    private int _codedOrders;
    private readonly int[]?[] _orders = new int[]?[3 * JxlStrategy.Orders];

    private void ReleaseCoefficients()
    {
        foreach (ref int[] c in _coefficients.AsSpan())
        {
            if (c is { Length: > 0 }) ArrayPool<int>.Shared.Return(c);
            c = [];
        }
    }

    private (int X, int Y, int Width, int Height) Group(int group)
    {
        int x = group % _size.GroupsX * GroupBlocks, y = group / _size.GroupsX * GroupBlocks;
        return (x, y, Math.Min(GroupBlocks, _blocksX - x), Math.Min(GroupBlocks, _blocksY - y));
    }

    // ---- Quantisation ----

    /// <summary>ComputeCoefficients(), for all groups.</summary>
    private void Quantise() => RowParallel.For(_size.Groups, 1L << 20, group =>
    {
        (int x0, int y0, int width, int height) = Group(group);
        int[] output = _coefficients[group] = ArrayPool<int>.Shared.Rent(3 * 64 * width * height);
        JxlVarDctScratch scratch = JxlVarDctScratch.Take();
        Span<float> block = scratch.Block;
        ReadOnlySpan<float> biases = [1.0f - 0.05465007330715401f, 1.0f - 0.07005449891748593f, 1.0f - 0.049935103337343655f, 0.145f];
        int offset = 0;
        for (int by = y0; by < y0 + height; by++)
            for (int bx = x0; bx < x0 + width; bx++)
            {
                int at = by * _blocksX + bx, s = _strategies[at];
                if ((s & 1) == 0) continue;
                s >>= 1;
                int size = 64 << JxlStrategy.LogBlocks(s), tile = by / TileBlocks * _tilesX + bx / TileBlocks;
                Span<int> q = output.AsSpan(offset, 3 * size);
                Span<float> luma = block.Slice(size, size);
                float quant = _scale * _quants[at];
                Transform(1, luma, scratch);
                Average(1, luma);
                Quantise(s, 1, quant, luma, q.Slice(size, size), scratch);
                Restore(q.Slice(size, size), JxlQuantEncoding.LibrarySteps(JxlStrategy.Table(s)).AsSpan(size, size), _inverseScale / _quants[at], biases, luma);
                for (int c = 0; c < 3; c += 2)
                {
                    Span<float> channel = block.Slice(c * size, size);
                    Transform(c, channel, scratch);
                    float factor = c == 0 ? _correlation.X(_factorsX[tile]) : _correlation.B(_factorsB[tile]);
                    Vector512<float> f = Vector512.Create(-factor);
                    ReadOnlySpan<float> y = luma;
                    for (Span<float> v = channel; v.Length >= 16 && y.Length >= 16; v = v[16..], y = y[16..]) Fma(f, Vector512.Create(y), Vector512.Create<float>(v)).CopyTo(v);
                    Quantise(s, c, quant * (c == 0 ? _multiplierX : _multiplierB), channel, q.Slice(c * size, size), scratch);
                    Average(c, channel);
                }
                offset += 3 * size;

                void Transform(int c, Span<float> to, JxlVarDctScratch scratch) => JxlDct.FromPixels(s, Pixels(c, bx, by), _planes[c].Stride, to, scratch.Transform);
                void Average(int c, Span<float> from) => JxlDct.Averages(s, from, _dc[c].Samples[(by * _dc[c].Stride + bx)..], _dc[c].Stride);
            }
        JxlVarDctScratch.Return(scratch);
    });

    /// <summary>What the decoder makes of quantised luma. The lowest frequencies, which it gets by other means, become zero.</summary>
    private static void Restore(ReadOnlySpan<int> q, ReadOnlySpan<float> steps, float scale, ReadOnlySpan<float> biases, Span<float> output)
    {
        float one = biases[1], other = biases[3];
        for (; q.Length >= 16 && steps.Length >= 16 && output.Length >= 16; q = q[16..], steps = steps[16..], output = output[16..])
            (JxlGroupDecoder.Unbias(Vector512.Create(q), one, other) * Vector512.Create(steps) * scale).CopyTo(output);
    }

    /// <summary>
    /// QuantizeBlockAC(). Small values become zero, more readily at high frequencies; but luma whose detail would vanish keeps
    /// some of it (from effort 7).
    /// </summary>
    private void Quantise(int strategy, int c, float quant, ReadOnlySpan<float> input, Span<int> output, JxlVarDctScratch scratch)
    {
        int w = JxlStrategy.BlocksX(strategy), h = JxlStrategy.BlocksY(strategy), blocks = w * h, cx = Math.Max(w, h), cy = Math.Min(w, h), size = 64 * blocks;
        Span<float> thresholds = c == 1 ? [0.58f, 0.635f, 0.66f, 0.7f] : c == 0 ? [0.58f, 0.635f + 0.08f, 0.66f + 0.08f, 0.7f + 0.08f] : [0.58f, 0.75f, 0.75f, 0.75f];
        if (blocks > 1) foreach (ref float t in thresholds) t -= Math.Min(0.003f * blocks, c > 0 ? 0.08f : 0.12f);
        ReadOnlySpan<float> matrix = Weights(strategy).AsSpan(c * size, size);
        bool keeps = c == 1 && _effort >= 7 && (strategy == 0 || strategy is >= JxlStrategy.Dct16X16 and < JxlStrategy.Dct4X8 or >= JxlStrategy.Dct64X64);
        Span<float> values = scratch.Correlation.AsSpan(0, size);
        Vector512<float> q = Vector512.Create(quant);
        // Halves of rows of 16 are not whole vectors.
        int half = 4 * cx, stride = 8 * cx;
        Vector512<float> leftHalf = (cx == 1 ? Vector512.Create(-1, -1, -1, -1, 0, 0, 0, 0, -1, -1, -1, -1, 0, 0, 0, 0) : Vector512.Create(Vector256.Create(-1), default)).AsSingle();
        for (int part = 0; part < 2; part++)
        {
            Vector512<float> left = Vector512.Create(thresholds[2 * part]), right = Vector512.Create(thresholds[2 * part + 1]);
            int from = part * size / 2;
            for (int i = from; i < from + size / 2; i += 16)
            {
                Vector512<float> v = Vector512.Create(input[i..]) * (Vector512.Create(matrix[i..]) * q);
                Vector512<float> threshold = cx <= 2 ? Vector512.ConditionalSelect(leftHalf, left, right) : (i & stride - 1) < half ? left : right;
                v.CopyTo(values[i..]);
                Vector512<float> kept = Vector512.GreaterThanOrEqual(Vector512.Abs(v), threshold) & Vector512.Round(v);
                Vector512.ConvertToInt32Native(kept).CopyTo(output[i..]);
            }
        }
        for (int y = 0; y < cy; y++) output.Slice(y * stride, cx).Clear();
        if (!keeps) return;

        float limit = 0.029f * blocks * 64 * 0.25f;
        for (int i = 1; i < 4; i++)
        {
            int from = (i >> 1) * size / 2 + (i & 1) * half;
            float threshold = thresholds[i];
            (float error, int count) = Measure(values[from..], threshold, stride, half, 4 * cy);
            bool retried = false;
            while (error >= limit && count <= (cx + cy) * 0.25f && threshold >= 0.4f)
            {
                threshold -= 0.01f;
                retried = true;
                (error, count) = Measure(values[from..], threshold, stride, half, 4 * cy);
            }
            if (retried)
                for (int y = 0; y < 4 * cy; y++)
                    for (int x = from + y * stride; x < from + y * stride + half; x++) output[x] = MathF.Abs(values[x]) < threshold ? 0 : (int)MathF.Round(values[x]);
            if (error < limit || count != 0) continue;
            // Nothing is left; so at least the largest.
            float max = 0;
            int best = 0;
            for (int y = 0; y < 4 * cy; y++)
                for (int x = from + y * stride; x < from + y * stride + half; x++)
                    if (MathF.Abs(values[x]) > max)
                        (max, best) = (MathF.Abs(values[x]), x);
            if (max >= 0.4f) output[best] = values[best] > 0 ? 1 : -1;
        }
    }

    /// <summary>The squared error of a quarter of a block, and the sum of what is kept.</summary>
    private static (float Error, int Count) Measure(ReadOnlySpan<float> values, float threshold, int stride, int width, int height)
    {
        Vector128<float> error = default, count = default, t = Vector128.Create(threshold);
        for (int y = 0; y < height; y++)
        {
            for (ReadOnlySpan<float> v = values.Slice(y * stride, width); v.Length >= 4; v = v[4..])
            {
                Vector128<float> a = Vector128.Abs(Vector128.Create(v)), kept = Vector128.GreaterThanOrEqual(a, t) & Vector128.Round(a), e = a - kept;
                error += e * e;
                count += kept;
            }
        }
        return (Vector128.Sum(error), (int)Vector128.Sum(count));
    }

    // ---- Contexts of blocks ----

    /// <summary>FindBestBlockEntropyModel().</summary>
    private JxlBlockContexts ChooseContexts()
    {
        const int Orders = JxlStrategy.Orders;
        JxlBlockContexts result = new();
        if (_speed >= 1)
        {
            result.Map = new byte[3 * Orders];
            result.Map.AsSpan(Orders).Fill(1);
            result.Count = 2;
            return result;
        }
        long total = (long)_blocksX * _blocksY, unit = (long)(1024 * _distance);
        if (_effort <= 3 || total < unit) return result;
        unit = Math.Max(unit, 1);
        long[] byQuant = new long[256];
        long[] byOrder = new long[Orders * 256];
        for (int i = 0; i < total; i++)
        {
            int q = _quants[i] - 1;
            byQuant[q]++;
            byOrder[JxlStrategy.Order(_strategies[i] >> 1) * 256 + q]++;
        }
        int segments = total < (long)(8192 * _distance) ? 1 : 2;
        List<uint> thresholds = [];
        long sum = 0, next = 1, cut = total / segments;
        int lastCut = 256;
        for (int j = 0; j < 256; j++)
        {
            sum += byQuant[j];
            if (sum > cut)
            {
                if (j != 0) thresholds.Add((uint)j);
                lastCut = j;
                while (sum > cut) cut = total * ++next / segments;
            }
            else if (next > thresholds.Count + 1 && j - 1 == lastCut && j != 0) thresholds.Add((uint)j);
        }
        int parts = thresholds.Count + 1;
        long[] counts = new long[Orders * parts];
        for (int j = 0, part = 0; j < 256; j++)
        {
            if (part < thresholds.Count && j == thresholds[part]) part++;
            for (int i = 0; i < Orders; i++) counts[part + i * parts] += byOrder[i * 256 + j];
        }
        int[] remap = new int[counts.Length];
        List<int> clusters = [];
        for (int i = 0; i < remap.Length; i++)
        {
            remap[i] = i;
            clusters.Add(i);
        }
        int lumaClusters = (int)Math.Clamp(total / unit / 2, 2, 9), chromaClusters = (int)Math.Clamp(total / unit / 3, 1, 5);
        while (clusters.Count > lumaClusters)
        {
            clusters.Sort((a, b) => counts[a] != counts[b] ? counts[b].CompareTo(counts[a]) : a - b);
            int last = clusters[^1], other = clusters[^2];
            counts[other] += counts[last];
            counts[last] = 0;
            remap[last] = other;
            clusters.RemoveAt(clusters.Count - 1);
        }
        for (int i = 0; i < remap.Length; i++) while (remap[remap[i]] != remap[i]) remap[i] = remap[remap[i]];
        int[] numbers = new int[remap.Length];
        numbers.AsSpan().Fill(-1);
        int num = 0;
        result.Map = new byte[3 * remap.Length];
        for (int i = 0; i < remap.Length; i++)
        {
            ref int number = ref numbers[remap[i]];
            if (number < 0) number = num++;
            result.Map[i] = (byte)number;
        }
        for (int i = remap.Length; i < result.Map.Length; i++) result.Map[i] = (byte)(num + Math.Min((int)result.Map[i % remap.Length], chromaClusters - 1));
        result.QuantThresholds = thresholds.ToArray();
        result.Count = 0;
        foreach (byte b in result.Map) result.Count = Math.Max(result.Count, b + 1);
        return result;
    }

    // ---- Orders ----

    /// <summary>ComputeUsedOrders() and ComputeCoeffOrder(): coefficients that are zero most often come last.</summary>
    private void ChooseOrders()
    {
        int used = 0;
        foreach (byte s in _strategies.AsSpan(0, _blocksX * _blocksY)) used |= 1 << JxlStrategy.Order(s >> 1);
        for (int order = 0; order < JxlStrategy.Orders; order++)
            if ((used >> order & 1) != 0)
                for (int c = 0; c < 3; c++) _orders[3 * order + c] = JxlStrategy.NaturalOrder(order);
        int custom = used & 0x7F;
        if (_effort <= 3 || custom == 0 || _blocksX < 5 && _blocksY < 5) return;

        int[][] zeros = new int[3 * JxlStrategy.Orders][];
        for (int order = 0; order < 7; order++)
            if ((custom >> order & 1) != 0)
                for (int c = 0; c < 3; c++) zeros[3 * order + c] = new int[JxlStrategy.NaturalOrder(order).Length];
        for (int group = 0; group < _coefficients.Length; group++) CountZeros(group, custom, zeros);
        for (int order = 0; order < 7; order++)
        {
            if ((custom >> order & 1) == 0) continue;
            int[] natural = JxlStrategy.NaturalOrder(order);
            int size = natural.Length, lowest = size / 64;
            float scale = 1f / MathF.Sqrt(size);
            bool differs = false;
            for (int c = 0; c < 3; c++)
            {
                long[] keys = new long[size];
                // The lowest frequencies are first, and stay so. The rank makes the order stable.
                for (int i = 0; i < size; i++) keys[i] = (i < lowest ? 0 : (long)(uint)(zeros[3 * order + c][natural[i]] * scale + 0.1f) << 16) | (uint)i;
                Array.Sort(keys);
                int[] o = new int[size];
                for (int i = 0; i < size; i++)
                {
                    int rank = (int)(keys[i] & 0xFFFF);
                    differs |= rank != i;
                    o[i] = natural[rank];
                }
                _orders[3 * order + c] = o;
            }
            if (differs) _codedOrders |= 1 << order;
        }
    }

    private void CountZeros(int group, int custom, int[][] zeros)
    {
        (int x0, int y0, int width, int height) = Group(group);
        ReadOnlySpan<int> all = _coefficients[group];
        int offset = 0;
        for (int by = y0; by < y0 + height; by++)
            foreach (byte s in _strategies.AsSpan(by * _blocksX + x0, width))
            {
                if ((s & 1) == 0) continue;
                int size = 64 << JxlStrategy.LogBlocks(s >> 1), order = JxlStrategy.Order(s >> 1);
                if ((custom >> order & 1) != 0)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        ReadOnlySpan<int> q = all.Slice(offset + c * size, size);
                        for (Span<int> z = zeros[3 * order + c]; z.Length >= 16 && q.Length >= 16; z = z[16..], q = q[16..])
                            (Vector512.Create<int>(z) - Vector512.Equals(Vector512.Create(q), Vector512<int>.Zero)).CopyTo(z);
                    }
                }
                offset += 3 * size;
            }
    }

    /// <summary>EncodeCoeffOrders().</summary>
    private void WriteOrders(JxlBitWriter w)
    {
        w.U32((uint)_codedOrders, 0x5F, 0, 0x13, 0, 0, 0, 0, 13);
        if (_codedOrders == 0) return;
        using JxlTokens tokens = new();
        for (int order = 0; order < JxlStrategy.Orders; order++)
        {
            if ((_codedOrders >> order & 1) == 0) continue;
            int[] natural = JxlStrategy.NaturalOrder(order), ranks = new int[natural.Length], lehmer = new int[natural.Length], tree = new int[natural.Length + 1];
            for (int i = 0; i < natural.Length; i++) ranks[natural[i]] = i;
            for (int c = 0; c < 3; c++)
            {
                int[] o = _orders[3 * order + c]!;
                // How many of the ranks that are still to come are lower: by counts of the past ones in a Fenwick tree.
                tree.AsSpan().Clear();
                int skip = o.Length / 64, end = skip;
                for (int i = 0; i < o.Length; i++)
                {
                    int rank = ranks[o[i]], past = 0;
                    for (int k = rank; k > 0; k -= k & -k) past += tree[k];
                    for (int k = rank + 1; k < tree.Length; k += k & -k) tree[k]++;
                    lehmer[i] = rank - past;
                    if (lehmer[i] != 0 && i >= skip) end = i + 1;
                }
                tokens.Add(JxlFrame.OrderContext((uint)o.Length), (uint)(end - skip));
                uint last = 0;
                for (int i = skip; i < end; i++)
                {
                    tokens.Add(JxlFrame.OrderContext(last), (uint)lehmer[i]);
                    last = (uint)lehmer[i];
                }
            }
        }
        using JxlEntropyCode code = JxlEntropyCode.Build(new(), 8, [tokens], w, out _);
        code.Write(tokens.Span, w);
    }

    // ---- Tokens ----

    private void Tokenize()
    {
        _contexts = ChooseContexts();
        ChooseOrders();
        RowParallel.For(_size.Groups, 1L << 20, Tokenize);
        ReleaseCoefficients();
    }

    /// <summary>TokenizeCoefficients().</summary>
    private void Tokenize(int group)
    {
        (int x0, int y0, int width, int height) = Group(group);
        ReadOnlySpan<int> all = _coefficients[group];
        JxlTokens tokens = _tokens[group];
        Span<byte> nonZeros = stackalloc byte[3 * GroupBlocks * GroupBlocks];
        int offset = 0;
        for (int by = 0; by < height; by++)
            for (int bx = 0; bx < width; bx++)
            {
                int at = (y0 + by) * _blocksX + x0 + bx, s = _strategies[at];
                if ((s & 1) == 0) continue;
                s >>= 1;
                int size = 64 << JxlStrategy.LogBlocks(s);
                foreach (int c in (ReadOnlySpan<int>)[1, 0, 2])
                    Tokenize(all.Slice(offset + c * size, size), s, c, _quants[at], bx, by, nonZeros.Slice(c * GroupBlocks * GroupBlocks, GroupBlocks * GroupBlocks), tokens);
                offset += 3 * size;
            }
    }

    private void Tokenize(ReadOnlySpan<int> block, int strategy, int c, int quant, int bx, int by, Span<byte> nonZeros, JxlTokens tokens)
    {
        int log = JxlStrategy.LogBlocks(strategy), covered = 1 << log, order = JxlStrategy.Order(strategy), at = by * GroupBlocks + bx;
        Vector512<int> zeros = default;
        for (ReadOnlySpan<int> q = block; q.Length >= 16; q = q[16..]) zeros -= Vector512.Equals(Vector512.Create(q), Vector512<int>.Zero);
        int left = block.Length - Vector512.Sum(zeros);
        int predicted = bx == 0 ? by == 0 ? 32 : nonZeros[at - GroupBlocks] : by == 0 ? nonZeros[at - 1] : nonZeros[at - GroupBlocks] + nonZeros[at - 1] + 1 >> 1;
        for (int y = 0; y < JxlStrategy.BlocksY(strategy); y++) nonZeros.Slice(at + y * GroupBlocks, JxlStrategy.BlocksX(strategy)).Fill((byte)(left + covered - 1 >> log));
        int context = _contexts.Context(0, quant, order, c);
        tokens.Add(_contexts.NonZeros(predicted, context), (uint)left);
        if (left == 0) return;
        int histograms = _contexts.ZeroDensity(context), previous = left > block.Length / 16 ? 0 : 1;
        ReadOnlySpan<ushort> counts = JxlBlockContexts.CountContext, frequencies = JxlBlockContexts.FrequencyContext;
        ReadOnlySpan<int> positions = _orders[3 * order + c].AsSpan(0, block.Length);
        tokens.Reserve(block.Length);
        Span<JxlToken> output = tokens.Items.AsSpan(tokens.Count);
        int count = 0;
        for (int k = covered; k < positions.Length && count < output.Length; k++)
        {
            int v = block[positions[k]];
            output[count++] = new(histograms + (counts[left + covered - 1 >> log & 63] + frequencies[k >> log & 63]) * 2 + previous, JxlBitWriter.PackSigned(v));
            if (v == 0)
            {
                previous = 0;
                continue;
            }
            previous = 1;
            if (--left == 0) break;
        }
        tokens.Count += count;
    }
}
