// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

internal enum JxlClustering { Fastest, Fast, Best }

/// <summary>How often each token of a context occurs. The number of counts is a multiple of 16.</summary>
internal sealed class JxlHistogram
{
    internal int[] Counts = [];
    internal int Total;
    internal float Entropy;

    internal void Add(uint token, int count = 1)
    {
        if (token >= (uint)Counts.Length) Array.Resize(ref Counts, (int)(token / 16 + 1) * 16);
        Counts[token] += count;
        Total += count;
    }

    internal void Clear()
    {
        Counts.AsSpan().Clear();
        Total = 0;
    }

    internal JxlHistogram Copy() => new() { Counts = Counts.AsSpan().ToArray(), Total = Total, Entropy = Entropy };

    internal void Add(JxlHistogram other)
    {
        if (other.Counts.Length > Counts.Length) Array.Resize(ref Counts, other.Counts.Length);
        for (int i = 0; i < other.Counts.Length; i++) Counts[i] += other.Counts[i];
        Total += other.Total;
    }

    /// <summary>The number of tokens up to the last one that occurs, at least 1.</summary>
    internal int AlphabetSize => Math.Max(1, Counts.AsSpan().LastIndexOfAnyExcept(0) + 1);

    private static Vector512<float> Bits(Vector512<int> counts, Vector512<float> inverse, Vector512<float> total)
    {
        Vector512<float> c = Vector512.ConvertToSingle(counts);
        Vector512<float> bits = c * JxlColor.Log2(c * inverse);
        // Neither an absent symbol nor one that is alone costs bits.
        return Vector512.ConditionalSelect(Vector512.Equals(c, Vector512<float>.Zero) | Vector512.Equals(c, total), Vector512<float>.Zero, bits);
    }

    /// <summary>Computes the Shannon entropy, in bits, of all symbols.</summary>
    internal float UpdateEntropy()
    {
        Entropy = 0;
        if (Total == 0) return 0;
        Vector512<float> inverse = Vector512.Create(1f / Total), total = Vector512.Create((float)Total), sum = Vector512<float>.Zero;
        for (ReadOnlySpan<int> a = Counts; a.Length >= 16; a = a[16..]) sum -= Bits(Vector512.Create(a), inverse, total);
        return Entropy = Vector512.Sum(sum);
    }

    /// <summary>How many bits it costs to use one distribution for both.</summary>
    private static float Distance(JxlHistogram x, JxlHistogram y)
    {
        if (x.Total == 0 || y.Total == 0) return 0;
        int all = x.Total + y.Total;
        Vector512<float> inverse = Vector512.Create(1f / all), total = Vector512.Create((float)all), sum = Vector512<float>.Zero;
        ReadOnlySpan<int> a = x.Counts, b = y.Counts;
        if (a.Length < b.Length)
        {
            ReadOnlySpan<int> t = a;
            a = b;
            b = t;
        }
        for (; b.Length >= 16; a = a[16..], b = b[16..]) sum -= Bits(Vector512.Create(a) + Vector512.Create(b), inverse, total);
        for (; a.Length >= 16; a = a[16..]) sum -= Bits(Vector512.Create(a), inverse, total);
        return Vector512.Sum(sum) - x.Entropy - y.Entropy;
    }

    /// <summary>ClusterHistograms(): joins contexts with similar statistics.</summary>
    internal static List<JxlHistogram> Cluster(ReadOnlySpan<JxlHistogram> input, JxlClustering kind, int max, Span<byte> map)
    {
        const float MinDistance = 48;
        max = Math.Min(max, input.Length);
        if (kind == JxlClustering.Fastest) max = Math.Min(max, 4);
        List<JxlHistogram> output = [];
        int[] symbols = new int[input.Length];
        symbols.AsSpan().Fill(max);
        float[] distances = new float[input.Length];
        distances.AsSpan().Fill(float.MaxValue);
        int largest = 0;
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i].Total == 0)
            {
                (symbols[i], distances[i]) = (0, 0);
                continue;
            }
            input[i].UpdateEntropy();
            if (input[i].Total > input[largest].Total) largest = i;
        }
        while (output.Count < max)
        {
            symbols[largest] = output.Count;
            JxlHistogram center = input[largest].Copy();
            output.Add(center);
            distances[largest] = 0;
            largest = 0;
            for (int i = 0; i < input.Length; i++)
            {
                if (distances[i] == 0) continue;
                distances[i] = Math.Min(Distance(input[i], center), distances[i]);
                if (distances[i] > distances[largest]) largest = i;
            }
            if (distances[largest] < MinDistance) break;
        }
        for (int i = 0; i < input.Length; i++)
        {
            if (symbols[i] != max) continue;
            int best = 0;
            float bestDistance = Distance(input[i], output[0]);
            for (int j = 1; j < output.Count; j++)
            {
                float d = Distance(input[i], output[j]);
                if (d < bestDistance) (best, bestDistance) = (j, d);
            }
            output[best].Add(input[i]);
            output[best].UpdateEntropy();
            symbols[i] = best;
        }
        if (kind == JxlClustering.Best) MergePairs(output, symbols);

        // Number them in the order of their first use.
        int[] renumbered = new int[output.Count];
        renumbered.AsSpan().Fill(-1);
        List<JxlHistogram> ordered = [];
        for (int i = 0; i < symbols.Length; i++)
        {
            ref int next = ref renumbered[symbols[i]];
            if (next < 0)
            {
                next = ordered.Count;
                ordered.Add(output[symbols[i]]);
            }
            map[i] = (byte)next;
        }
        return ordered;
    }

    /// <summary>Joins pairs as long as that saves bits, the best pair first.</summary>
    private static void MergePairs(List<JxlHistogram> all, int[] symbols)
    {
        foreach (JxlHistogram h in all) h.Entropy = JxlAnsHistogram.PopulationCost(h.Counts);
        int nextVersion = 2;
        int[] version = new int[all.Count], renumbered = new int[all.Count];
        version.AsSpan().Fill(1);
        for (int i = 0; i < renumbered.Length; i++) renumbered[i] = i;
        PriorityQueue<(int First, int Second, int Version), (float Cost, int First, int Second)> pairs = new();
        JxlHistogram both = new();
        for (int i = 0; i < all.Count; i++) for (int j = i + 1; j < all.Count; j++) Try(i, j);
        while (pairs.TryDequeue(out var p, out _))
        {
            (int first, int second, int v) = p;
            if (version[first] == 0 || version[second] == 0 || v != Math.Max(version[first], version[second])) continue;
            all[first].Add(all[second]);
            all[first].Entropy = JxlAnsHistogram.PopulationCost(all[first].Counts);
            foreach (ref int r in renumbered.AsSpan()) if (r == second) r = first;
            version[second] = 0;
            version[first] = nextVersion++;
            for (int j = 0; j < all.Count; j++) if (j != first && version[j] != 0) Try(Math.Min(first, j), Math.Max(first, j));
        }
        foreach (ref int s in symbols.AsSpan()) s = renumbered[s];

        void Try(int i, int j)
        {
            both.Clear();
            both.Add(all[i]);
            both.Add(all[j]);
            float cost = JxlAnsHistogram.PopulationCost(both.Counts) - all[i].Entropy - all[j].Entropy;
            if (cost < 0) pairs.Enqueue((i, j, Math.Max(version[i], version[j])), (cost, i, j));
        }
    }
}

internal enum JxlHistogramSearch { Fast, Approximate, Precise }

/// <summary>Stores distributions in the form that suits the asymmetric numeral system.</summary>
internal static class JxlAnsHistogram
{
    private const int LogSize = JxlHistograms.LogTableSize, Size = JxlHistograms.TableSize;
    private static readonly float[] Log2s = MakeLogs();

    private static float[] MakeLogs()
    {
        float[] logs = new float[Size + 1];
        for (int i = 1; i <= Size; i++) logs[i] = MathF.Log2(i);
        return logs;
    }

    /// <summary>Writes, or only counts, bits.</summary>
    private static void Put(JxlBitWriter? w, ref int size, int bits, uint value)
    {
        size += bits;
        w?.Write(bits, value);
    }

    private static void PutLength(JxlBitWriter? w, ref int size, int n)
    {
        Put(w, ref size, 1, n == 0 ? 0u : 1u);
        if (n == 0) return;
        int bits = BitOperations.Log2((uint)n);
        Put(w, ref size, 3, (uint)bits);
        Put(w, ref size, bits, (uint)(n - (1 << bits)));
    }

    /// <summary>ANSPopulationCost(): bits for the distribution and for its symbols, approximately.</summary>
    internal static float PopulationCost(ReadOnlySpan<int> histogram)
    {
        BestMethod(histogram[..Math.Min(histogram.Length, 256)], JxlHistogramSearch.Fast, out float cost);
        return cost;
    }

    private static int BestMethod(ReadOnlySpan<int> histogram, JxlHistogramSearch search, out float cost)
    {
        int method = 0;
        cost = Cost(histogram, 0);
        int step = search switch { JxlHistogramSearch.Precise => 1, JxlHistogramSearch.Approximate => 2, _ => LogSize / 2 };
        for (int shift = 0; shift <= LogSize; shift += step)
        {
            float c = Cost(histogram, shift + 1);
            if (c < cost) (method, cost) = (shift + 1, c);
        }
        return method;
    }

    private static float Cost(ReadOnlySpan<int> histogram, int method)
    {
        if (method == 0)
        {
            float total = 0;
            foreach (int c in histogram) total += c;
            return LogSize + 2 + total * Math.Max(0, MathF.Log2(histogram.Length));
        }
        Span<int> counts = stackalloc int[256], symbols = stackalloc int[4];
        counts = counts[..histogram.Length];
        histogram.CopyTo(counts);
        symbols.Clear();
        int used = Normalize(counts, method - 1, symbols, out int omit);
        float bits = Encode(null, counts, omit, used, method - 1, symbols);
        for (int i = 0; i < counts.Length; i++)
            if (histogram[i] > 0) bits += histogram[i] * (LogSize - Log2s[counts[i]]);
        return bits;
    }

    private static int SmallestIncrement(int count, int shift)
    {
        int bits = count == 0 ? -1 : BitOperations.Log2((uint)count);
        int drop = bits - JxlHistograms.PopulationPrecision(bits, shift);
        return drop < 0 ? 1 : 1 << drop;
    }

    /// <summary>Scales the counts to a sum of 4096. Returns the number of symbols that occur.</summary>
    private static int Normalize(Span<int> counts, int shift, Span<int> symbols, out int omit)
    {
        omit = 0;
        long total = 0;
        int max = 0, used = 0;
        for (int n = 0; n < counts.Length; n++)
        {
            total += counts[n];
            if (counts[n] <= 0) continue;
            if (used < symbols.Length) symbols[used] = n;
            used++;
            max = n + 1;
        }
        if (used == 0) return 0;
        if (used == 1)
        {
            counts[symbols[0]] = Size;
            return 1;
        }
        Span<float> targets = stackalloc float[256];
        targets = targets[..max];
        float norm = (float)Size / total;
        for (int n = 0; n < max; n++) targets[n] = norm * counts[n];
        if (!Rebalance(targets, shift, false, out omit, counts) && !Rebalance(targets, shift, true, out omit, counts))
            throw new MagickException("JPEG XL: a histogram can not be stored");
        return used;
    }

    private static bool Rebalance(ReadOnlySpan<float> targets, int shift, bool minimizeSum, out int omit, Span<int> counts)
    {
        int sum = 0, remainder = -1, remainderLog = -1;
        float sumTargets = 0;
        for (int n = 0; n < targets.Length; n++)
        {
            if (targets[n] is <= 0 or >= 1) continue;
            counts[n] = 1;
            sumTargets += targets[n];
            sum++;
        }
        float discount = (Size - sum) / (Size - sumTargets);
        for (int n = 0; n < targets.Length; n++)
        {
            if (targets[n] < 1) continue;
            sumTargets += targets[n];
            int c = Math.Clamp((int)(targets[n] * discount), 1, Size - 1);
            int increment = SmallestIncrement(c, shift);
            c -= c & increment - 1;
            float target = minimizeSum ? sumTargets - sum : targets[n];
            if (c == 0 || target > c + increment / 2 && c + increment < Size) c += increment;
            sum += c;
            counts[n] = c;
            int log = BitOperations.Log2((uint)c);
            if (log > remainderLog) (remainder, remainderLog) = (n, log);
        }
        omit = Math.Max(remainder, 0);
        if (remainder < 0) return false;
        counts[remainder] -= sum - Size;
        return counts[remainder] > 0;
    }

    private static ReadOnlySpan<byte> LogBits => [5, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 6, 7, 7];
    private static ReadOnlySpan<byte> LogSymbols => [17, 11, 15, 3, 9, 7, 4, 2, 5, 6, 0, 33, 1, 65];

    /// <summary>EncodeCounts(). Returns the number of bits.</summary>
    private static int Encode(JxlBitWriter? w, ReadOnlySpan<int> counts, int omit, int used, int shift, ReadOnlySpan<int> symbols)
    {
        const int MinRepeats = 4;
        int size = 0;
        if (used <= 2)
        {
            Put(w, ref size, 1, 1);
            Put(w, ref size, 1, used == 2 ? 1u : 0u);
            PutLength(w, ref size, used == 0 ? 0 : symbols[0]);
            if (used == 2)
            {
                PutLength(w, ref size, symbols[1]);
                Put(w, ref size, LogSize, (uint)counts[symbols[0]]);
            }
            return size;
        }
        Put(w, ref size, 2, 0);
        // Runs of equal counts.
        Span<int> same = stackalloc int[256], logs = stackalloc int[256];
        same.Clear();
        logs.Clear();
        int last = 0;
        for (int i = 1; i < counts.Length; i++)
        {
            if (counts[i] == counts[last] && i + 1 != counts.Length && i - last < 255 && i != omit && i != omit + 1) continue;
            same[last] = i - last;
            last = i + 1;
        }
        int length = 0, omitLog = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (i == omit) length = i + 1;
            else if (counts[i] > 0)
            {
                logs[i] = BitOperations.Log2((uint)counts[i]) + 1;
                length = i + 1;
                omitLog = Math.Max(omitLog, i < omit ? logs[i] + 1 : logs[i]);
            }
        }
        logs[omit] = omitLog;
        int log = BitOperations.Log2((uint)shift + 1);
        Put(w, ref size, log, (1u << log) - 1);
        if (log != 3) Put(w, ref size, 1, 0);
        Put(w, ref size, log, (1u << log) - 1 & (uint)(shift + 1));
        PutLength(w, ref size, length - 3);
        for (int i = 0; i < length; i++)
        {
            if (i > 0 && same[i - 1] > MinRepeats)
            {
                Put(w, ref size, LogBits[LogSize + 1], LogSymbols[LogSize + 1]);
                PutLength(w, ref size, same[i - 1] - MinRepeats - 1);
                i += same[i - 1] - 2;
                continue;
            }
            Put(w, ref size, LogBits[logs[i]], LogSymbols[logs[i]]);
        }
        for (int i = 0; i < length; i++)
        {
            if (i > 0 && same[i - 1] > MinRepeats)
            {
                i += same[i - 1] - 2;
                continue;
            }
            if (logs[i] <= 1 || i == omit) continue;
            int bits = JxlHistograms.PopulationPrecision(logs[i] - 1, shift);
            Put(w, ref size, bits, (uint)((counts[i] >> logs[i] - 1 - bits) - (1 << bits)));
        }
        return size;
    }

    /// <summary>Stores the best form of a distribution, and returns its counts, with a sum of 4096. Returns the cost with the symbols.</summary>
    internal static float Store(JxlBitWriter? w, ReadOnlySpan<int> histogram, JxlHistogramSearch search, Span<int> counts)
    {
        int length = Math.Max(1, histogram.LastIndexOfAnyExcept(0) + 1);
        histogram = histogram[..length];
        int method = BestMethod(histogram, search, out float cost);
        counts.Clear();
        if (method == 0)
        {
            for (int i = 0; i < length; i++) counts[i] = Size / length + (i < Size % length ? 1 : 0);
            int size = 0;
            Put(w, ref size, 2, 2);
            PutLength(w, ref size, length - 1);
            return cost;
        }
        histogram.CopyTo(counts);
        if (!histogram.ContainsAnyExcept(0)) counts[0] = Size;
        Span<int> symbols = stackalloc int[4];
        symbols.Clear();
        int used = Normalize(counts[..length], method - 1, symbols, out int omit);
        Encode(w, counts[..length], omit, used, method - 1, symbols);
        return cost;
    }
}
