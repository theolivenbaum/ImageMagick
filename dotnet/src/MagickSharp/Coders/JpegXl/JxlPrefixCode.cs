// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Makes and stores prefix codes (enc_huffman.cc, huffman_tree.cc).</summary>
internal static class JxlPrefixCode
{
    private const int CodeLengths = 18;

    /// <summary>BuildAndStoreHuffmanTree().</summary>
    internal static void Store(ReadOnlySpan<int> histogram, Span<byte> depths, Span<ushort> codes, JxlBitWriter w)
    {
        Span<int> first = stackalloc int[4];
        first.Clear();
        int count = 0;
        for (int i = 0; i < histogram.Length && count <= 4; i++)
        {
            if (histogram[i] == 0) continue;
            if (count < 4) first[count] = i;
            count++;
        }
        int bits = BitOperations.Log2((uint)histogram.Length - 1) + 1;
        if (count <= 1)
        {
            w.Write(4, 1);
            w.Write(bits, (uint)first[0]);
            return;
        }
        MakeDepths(histogram, 15, depths);
        MakeCodes(depths, codes);
        if (count <= 4) StoreSimple(depths, first[..count], bits, w);
        else StoreDepths(depths, w);
    }

    /// <summary>CreateHuffmanTree(): lengths of the codes, none above the limit.</summary>
    private static void MakeDepths(ReadOnlySpan<int> histogram, int limit, Span<byte> depths)
    {
        int length = histogram.Length;
        (long Count, int Left, int Right)[] tree = new (long, int, int)[2 * length + 2];
        for (long least = 1; ; least *= 2)
        {
            int n = 0;
            for (int i = length - 1; i >= 0; i--) if (histogram[i] != 0) tree[n++] = (Math.Max(histogram[i], least - 1), -1, i);
            if (n == 1)
            {
                depths[tree[0].Right] = 1;
                return;
            }
            // Equal counts keep their order: the larger symbol comes first.
            tree.AsSpan(0, n).Sort(static (a, b) => a.Count != b.Count ? a.Count.CompareTo(b.Count) : b.Right.CompareTo(a.Right));
            tree.AsSpan(n).Fill((long.MaxValue, -1, -1));
            int leaf = 0, inner = n + 1, next = n + 1;
            for (int k = n - 1; k != 0; k--)
            {
                int left = Take(), right = Take();
                tree[next++] = (tree[left].Count + tree[right].Count, left, right);
            }
            if (SetDepths(tree, next - 1, depths) <= limit) return;

            int Take() => tree[leaf].Count <= tree[inner].Count ? leaf++ : inner++;
        }
    }

    private static int SetDepths((long Count, int Left, int Right)[] tree, int root, Span<byte> depths)
    {
        int max = 0;
        Stack<(int Node, int Level)> stack = [];
        stack.Push((root, 0));
        while (stack.TryPop(out var t))
        {
            (_, int left, int right) = tree[t.Node];
            if (left < 0)
            {
                depths[right] = (byte)Math.Min(t.Level, 255);
                max = Math.Max(max, t.Level);
                continue;
            }
            stack.Push((left, t.Level + 1));
            stack.Push((right, t.Level + 1));
        }
        return max;
    }

    /// <summary>ConvertBitDepthsToSymbols().</summary>
    private static void MakeCodes(ReadOnlySpan<byte> depths, Span<ushort> codes)
    {
        Span<int> next = stackalloc int[17], counts = stackalloc int[17];
        counts.Clear();
        foreach (byte d in depths) counts[d]++;
        counts[0] = 0;
        next[0] = 0;
        int code = 0;
        for (int i = 1; i < 17; i++) next[i] = code = code + counts[i - 1] << 1;
        for (int i = 0; i < depths.Length; i++)
        {
            int d = depths[i];
            if (d == 0) continue;
            int v = next[d]++, reversed = 0;
            for (int b = 0; b < d; b++) reversed |= (v >> b & 1) << d - 1 - b;
            codes[i] = (ushort)reversed;
        }
    }

    private static void StoreSimple(ReadOnlySpan<byte> depths, Span<int> symbols, int bits, JxlBitWriter w)
    {
        w.Write(2, 1);
        w.Write(2, (uint)symbols.Length - 1);
        for (int i = 0; i < symbols.Length; i++)
            for (int j = i + 1; j < symbols.Length; j++)
                if (depths[symbols[j]] < depths[symbols[i]]) (symbols[i], symbols[j]) = (symbols[j], symbols[i]);
        foreach (int s in symbols) w.Write(bits, (uint)s);
        if (symbols.Length == 4) w.Write(depths[symbols[0]] == 1);
    }

    private static ReadOnlySpan<byte> StorageOrder => [1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static ReadOnlySpan<byte> LengthCodes => [0, 7, 3, 2, 1, 15];
    private static ReadOnlySpan<byte> LengthBits => [2, 4, 3, 2, 2, 4];

    /// <summary>StoreHuffmanTree(): the lengths, run-length coded, with their own code.</summary>
    private static void StoreDepths(ReadOnlySpan<byte> depths, JxlBitWriter w)
    {
        List<(byte Symbol, byte Extra)> runs = [];
        MakeRuns(depths, runs);
        Span<int> histogram = stackalloc int[CodeLengths];
        histogram.Clear();
        foreach ((byte symbol, _) in runs) histogram[symbol]++;
        int used = 0, only = 0;
        for (int i = CodeLengths - 1; i >= 0; i--)
        {
            if (histogram[i] == 0) continue;
            used++;
            only = i;
        }
        Span<byte> lengths = stackalloc byte[CodeLengths];
        Span<ushort> codes = stackalloc ushort[CodeLengths];
        lengths.Clear();
        codes.Clear();
        MakeDepths(histogram, 5, lengths);
        MakeCodes(lengths, codes);

        int stored = CodeLengths;
        if (used > 1) while (stored > 0 && lengths[StorageOrder[stored - 1]] == 0) stored--;
        int skip = lengths[1] != 0 || lengths[2] != 0 ? 0 : lengths[3] != 0 ? 2 : 3;
        w.Write(2, (uint)skip);
        for (int i = skip; i < stored; i++)
        {
            int l = lengths[StorageOrder[i]];
            w.Write(LengthBits[l], LengthCodes[l]);
        }
        if (used == 1) lengths[only] = 0;
        foreach ((byte symbol, byte extra) in runs)
        {
            w.Write(lengths[symbol], codes[symbol]);
            if (symbol == 16) w.Write(2, extra);
            else if (symbol == 17) w.Write(3, extra);
        }
    }

    /// <summary>WriteHuffmanTree().</summary>
    private static void MakeRuns(ReadOnlySpan<byte> depths, List<(byte Symbol, byte Extra)> runs)
    {
        int length = depths.LastIndexOfAnyExcept((byte)0) + 1;
        bool zeros = false, others = false;
        if (depths.Length > 50)
        {
            int sumZeros = 0, sumOthers = 0, countZeros = 1, countOthers = 1;
            for (int i = 0; i < length;)
            {
                int reps = Repeats(depths[..length], i);
                if (depths[i] == 0 && reps >= 3) (sumZeros, countZeros) = (sumZeros + reps, countZeros + 1);
                if (depths[i] != 0 && reps >= 4) (sumOthers, countOthers) = (sumOthers + reps, countOthers + 1);
                i += reps;
            }
            (zeros, others) = (sumZeros > countZeros * 2, sumOthers > countOthers * 2);
        }
        byte previous = 8;
        for (int i = 0; i < length;)
        {
            byte value = depths[i];
            int reps = (value == 0 ? zeros : others) ? Repeats(depths[..length], i) : 1;
            i += reps;
            if (value == 0)
            {
                if (reps == 11) Plain(1);
                AddRuns(17, 3);
                continue;
            }
            if (previous != value) Plain(1);
            if (reps == 7) Plain(1);
            AddRuns(16, 2);
            previous = value;

            void Plain(int n)
            {
                reps -= n;
                for (; n > 0; n--) runs.Add((value, 0));
            }

            void AddRuns(byte code, int bits)
            {
                if (reps < 3)
                {
                    Plain(reps);
                    return;
                }
                int left = reps - 3, start = runs.Count;
                while (true)
                {
                    runs.Add((code, (byte)(left & (1 << bits) - 1)));
                    left >>= bits;
                    if (left == 0) break;
                    left--;
                }
                runs.Reverse(start, runs.Count - start);
            }
        }

        static int Repeats(ReadOnlySpan<byte> depths, int at)
        {
            int n = depths[at..].IndexOfAnyExcept(depths[at]);
            return n < 0 ? depths.Length - at : n;
        }
    }
}
