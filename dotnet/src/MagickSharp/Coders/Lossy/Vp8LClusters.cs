using System.Buffers;

namespace MagickSharp.Coders.Lossy;

/// <summary>Groups the tiles of an image that can share Huffman codes: port of enc/histogram_enc.c.</summary>
internal static class Vp8LClusters
{
    private const int Partitions = 4, Bins = Partitions * Partitions * Partitions, MaxGreedy = 100;

    private struct Pair
    {
        internal int First, Second;
        internal float Gain, Cost;
    }

    /// <summary>Returns the histograms of the groups and sets the group of each tile.</summary>
    internal static List<Vp8LHistogram> Build(ReadOnlySpan<Vp8LToken> tokens, int width, int tileBits, int cacheBits, int quality, bool lowEffort, ushort[] symbols, int tiles)
    {
        int size = Vp8LHistogram.Size(cacheBits), tilesPerRow = (width + (1 << tileBits) - 1) >> tileBits;
        uint[] storage = ArrayPool<uint>.Shared.Rent(size * (2 * tiles + 1));
        storage.AsSpan(0, size * tiles).Clear();
        Vp8LHistogram[] original = new Vp8LHistogram[tiles];
        for (int i = 0; i < tiles; i++) original[i] = new Vp8LHistogram(cacheBits, storage, i * size);
        Vp8LHistogram spare = new(cacheBits, storage, 2 * tiles * size);

        int x = 0, y = 0;
        foreach (ref readonly Vp8LToken t in tokens)
        {
            original[(y >> tileBits) * tilesPerRow + (x >> tileBits)].Add(t);
            x += t.Pixels;
            while (x >= width)
            {
                x -= width;
                y++;
            }
        }
        Vp8LHistogram?[] set = new Vp8LHistogram?[tiles];
        RowParallel.For(tiles, 3000, i =>
        {
            original[i].Update();
            if (original[i].Used == 0) return;
            set[i] = new Vp8LHistogram(cacheBits, storage, (tiles + i) * size);
            set[i]!.CopyFrom(original[i]);
        });
        int used = set.Count(h => h != null), bins = lowEffort ? Partitions : Bins;
        bool byEntropy = used > bins * 2 && quality < 100;
        if (byEntropy) CombineBins(set, ref used, tiles, quality, lowEffort, bins, spare);
        if (!lowEffort || !byEntropy)
        {
            float q = quality / 100f;
            int enough = (int)(1 + q * q * q * (MaxGreedy - 1));
            if (CombineRandom(set, ref used, enough)) CombineGreedy(set);
        }
        List<Vp8LHistogram> groups = [.. set.OfType<Vp8LHistogram>()];
        Assign(original, groups, symbols);
        foreach (Vp8LHistogram h in groups) h.Clear();
        for (int i = 0; i < tiles; i++) if (original[i].Used != 0) groups[symbols[i]].AddFrom(original[i]);
        // The groups outlive the shared storage.
        List<Vp8LHistogram> result = new(groups.Count);
        foreach (Vp8LHistogram h in groups)
        {
            Vp8LHistogram copy = new(cacheBits);
            copy.CopyFrom(h);
            result.Add(copy);
        }
        ArrayPool<uint>.Shared.Return(storage);
        return result;
    }

    private static void CombineBins(Vp8LHistogram?[] set, ref int used, int tiles, int quality, bool lowEffort, int bins, Vp8LHistogram spare)
    {
        float factor = 0.16f;
        if (quality < 90)
        {
            if (tiles > 256) factor /= 2;
            if (tiles > 512) factor /= 2;
            if (tiles > 1024) factor /= 2;
            if (quality <= 50) factor /= 2;
        }
        (float Min, float Max) green = (float.MaxValue, 0), red = green, blue = green;
        foreach (Vp8LHistogram? h in set)
        {
            if (h == null) continue;
            green = (Math.Min(green.Min, h.GreenCost), Math.Max(green.Max, h.GreenCost));
            red = (Math.Min(red.Min, h.RedCost), Math.Max(red.Max, h.RedCost));
            blue = (Math.Min(blue.Min, h.BlueCost), Math.Max(blue.Max, h.BlueCost));
        }
        int[] first = new int[bins], failures = new int[bins];
        first.AsSpan().Fill(-1);
        for (int i = 0; i < set.Length; i++)
        {
            if (set[i] is not { } h) continue;
            int bin = Part(green, h.GreenCost);
            if (!lowEffort) bin = (bin * Partitions + Part(red, h.RedCost)) * Partitions + Part(blue, h.BlueCost);
            if (first[bin] < 0)
            {
                first[bin] = i;
                continue;
            }
            Vp8LHistogram f = set[first[bin]]!;
            if (lowEffort) f.AddFrom(h);
            else
            {
                float limit = -h.Cost * factor, cost = 0, sum = f.Cost + h.Cost;
                if (!Vp8LHistogram.CombinedCost(f, h, sum + limit, ref cost) || cost - sum >= limit) continue;
                spare.CopyFrom(f);
                spare.AddFrom(h);
                spare.Cost = cost;
                bool combine = spare.Trivial != uint.MaxValue || (h.Trivial == uint.MaxValue && f.Trivial == uint.MaxValue);
                if (!combine && failures[bin] < 32)
                {
                    failures[bin]++;
                    continue;
                }
                (set[first[bin]], spare) = (spare, f);
            }
            set[i] = null;
            used--;
        }
        if (lowEffort) foreach (int i in first) if (i >= 0) set[i]!.Update();

        static int Part((float Min, float Max) range, float value)
            => range.Max > range.Min ? (int)((Partitions - 1e-6) * (value - range.Min) / (range.Max - range.Min)) : 0;
    }

    private static Pair Evaluate(Vp8LHistogram?[] set, int a, int b, float limit)
    {
        if (a > b) (a, b) = (b, a);
        float sum = set[a]!.Cost + set[b]!.Cost, cost = 0;
        Vp8LHistogram.CombinedCost(set[a]!, set[b]!, sum + limit, ref cost);
        return new Pair { First = a, Second = b, Cost = cost, Gain = cost - sum };
    }

    /// <summary>Keeps the best pair in front.</summary>
    private static void RaiseToHead(List<Pair> queue, int i)
    {
        if (queue[i].Gain < queue[0].Gain) (queue[0], queue[i]) = (queue[i], queue[0]);
    }

    private static void Drop(List<Pair> queue, int i)
    {
        queue[i] = queue[^1];
        queue.RemoveAt(queue.Count - 1);
    }

    private static void Merge(Vp8LHistogram?[] set, Pair p)
    {
        set[p.First]!.AddFrom(set[p.Second]!);
        set[p.First]!.Cost = p.Cost;
        set[p.Second] = null;
    }

    /// <summary>Merges the best of random pairs. Returns whether few enough are left for the greedy search.</summary>
    private static bool CombineRandom(Vp8LHistogram?[] set, ref int used, int enough)
    {
        if (used < enough) return true;
        const int QueueSize = 9;
        List<int> live = [];
        for (int i = 0; i < set.Length; i++) if (set[i] != null) live.Add(i);
        List<Pair> queue = new(QueueSize);
        uint seed = 1;
        int rounds = used, failures = 0, maxFailures = rounds / 2;
        for (int round = 0; round < rounds && used >= enough && ++failures < maxFailures; round++)
        {
            float best = queue.Count == 0 ? 0 : queue[0].Gain;
            uint range = (uint)((used - 1) * used);
            for (int j = 0; used >= 2 && j < used / 2; j++)
            {
                seed = (uint)((ulong)seed * 48271 % 2147483647);
                uint pick = seed % range;
                int a = (int)(pick / (uint)(used - 1)), b = (int)(pick % (uint)(used - 1));
                if (b >= a) b++;
                Pair p = Evaluate(set, live[a], live[b], best);
                if (p.Gain >= best) continue;
                best = p.Gain;
                queue.Add(p);
                RaiseToHead(queue, queue.Count - 1);
                if (queue.Count == QueueSize) break;
            }
            if (queue.Count == 0) continue;
            Pair head = queue[0];
            live.Remove(head.Second);
            Merge(set, head);
            used--;
            for (int j = 0; j < queue.Count;)
            {
                Pair p = queue[j];
                bool first = p.First == head.First || p.First == head.Second, second = p.Second == head.First || p.Second == head.Second;
                if (first && second)
                {
                    Drop(queue, j);
                    continue;
                }
                if (first || second)
                {
                    p = Evaluate(set, first ? head.First : p.First, second ? head.First : p.Second, 0);
                    if (p.Gain >= 0)
                    {
                        Drop(queue, j);
                        continue;
                    }
                    queue[j] = p;
                }
                RaiseToHead(queue, j++);
            }
            failures = 0;
        }
        return used <= enough;
    }

    /// <summary>Merges the best pair of all until nothing is gained.</summary>
    private static void CombineGreedy(Vp8LHistogram?[] set)
    {
        List<int> live = [];
        for (int i = 0; i < set.Length; i++) if (set[i] != null) live.Add(i);
        List<Pair> queue = [];
        void AddPairs(int a, IEnumerable<int> others)
        {
            foreach (int b in others)
            {
                if (a == b) continue;
                Pair p = Evaluate(set, a, b, 0);
                if (p.Gain >= 0) continue;
                queue.Add(p);
                RaiseToHead(queue, queue.Count - 1);
            }
        }
        for (int i = 0; i < live.Count; i++) AddPairs(live[i], live.Skip(i + 1));
        while (queue.Count > 0)
        {
            Pair head = queue[0];
            Merge(set, head);
            live.Remove(head.Second);
            for (int j = 0; j < queue.Count;)
            {
                Pair p = queue[j];
                if (p.First == head.First || p.Second == head.First || p.First == head.Second || p.Second == head.Second) Drop(queue, j);
                else RaiseToHead(queue, j++);
            }
            AddPairs(head.First, live);
        }
    }

    /// <summary>Gives every tile the group that is cheapest for it.</summary>
    private static void Assign(Vp8LHistogram[] tiles, List<Vp8LHistogram> groups, ushort[] symbols)
    {
        RowParallel.For(tiles.Length, groups.Count * 1500L, i =>
        {
            if (groups.Count == 1 || tiles[i].Used == 0)
            {
                symbols[i] = 0;
                return;
            }
            float best = float.MaxValue;
            for (int k = 0; k < groups.Count; k++)
            {
                float cost = -groups[k].Cost;
                bool complete = Vp8LHistogram.CombinedCost(groups[k], tiles[i], best, ref cost);
                if (k > 0 && (!complete || cost >= best)) continue;
                best = cost;
                symbols[i] = (ushort)k;
            }
        });
        // Tiles without tokens cost nothing in any group; repeating the one before is cheapest.
        for (int i = 1; i < tiles.Length; i++) if (tiles[i].Used == 0) symbols[i] = symbols[i - 1];
    }
}
