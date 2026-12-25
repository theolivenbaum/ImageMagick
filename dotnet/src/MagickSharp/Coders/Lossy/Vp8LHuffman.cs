using System.Buffers;

namespace MagickSharp.Coders.Lossy;

/// <summary>Length-limited Huffman codes and their description in the stream: port of utils/huffman_encode_utils.c.</summary>
internal sealed class Vp8LHuffman : IDisposable
{
    private readonly int _count;
    /// <summary>Rented, like the codes: only the first are used.</summary>
    internal readonly byte[] Lengths;
    /// <summary>Codes with the bits in stream order.</summary>
    internal readonly ushort[] Codes;

    internal Vp8LHuffman(ReadOnlySpan<uint> histogram, int limit)
    {
        _count = histogram.Length;
        Lengths = ArrayPool<byte>.Shared.Rent(_count);
        Codes = ArrayPool<ushort>.Shared.Rent(_count);
        Used.Clear();
        Codes.AsSpan(0, _count).Clear();
        uint[] rented = ArrayPool<uint>.Shared.Rent(_count);
        Span<uint> counts = rented.AsSpan(0, _count);
        histogram.CopyTo(counts);
        SmoothForRuns(counts);
        Generate(counts, limit, Used);
        AssignCodes();
        ArrayPool<uint>.Shared.Return(rented);
    }

    private Span<byte> Used => Lengths.AsSpan(0, _count);

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(Lengths);
        ArrayPool<ushort>.Shared.Return(Codes);
    }

    /// <summary>Evens out nearby counts so that the code lengths compress better.</summary>
    private static void SmoothForRuns(Span<uint> counts)
    {
        int length = counts.Length;
        while (length > 0 && counts[length - 1] == 0) length--;
        if (length == 0) return;
        bool[] keep = ArrayPool<bool>.Shared.Rent(length + 1);
        keep.AsSpan(0, length + 1).Clear();
        uint symbol = counts[0];
        int stride = 0;
        for (int i = 0; i <= length; i++)
        {
            if (i != length && counts[i] == symbol)
            {
                stride++;
                continue;
            }
            if (stride >= (symbol == 0 ? 5 : 7)) keep.AsSpan(i - stride, stride).Fill(true);
            stride = 1;
            if (i != length) symbol = counts[i];
        }
        uint limit = counts[0], sum = 0;
        stride = 0;
        for (int i = 0; i <= length; i++)
        {
            if (i == length || keep[i] || (i != 0 && keep[i - 1]) || Math.Abs((int)(counts[i] - limit)) >= 4)
            {
                if (stride >= 4 || (stride >= 3 && sum == 0))
                    counts.Slice(i - stride, stride).Fill(sum == 0 ? 0 : Math.Max(1, (sum + (uint)stride / 2) / (uint)stride));
                stride = 0;
                sum = 0;
                limit = i < length - 3 ? (counts[i] + counts[i + 1] + counts[i + 2] + counts[i + 3] + 2) / 4 : i < length ? counts[i] : 0;
            }
            stride++;
            if (i == length) break;
            sum += counts[i];
            if (stride >= 4) limit = (sum + (uint)stride / 2) / (uint)stride;
        }
        ArrayPool<bool>.Shared.Return(keep);
    }

    private static void Generate(ReadOnlySpan<uint> counts, int limit, Span<byte> lengths)
    {
        int leaves = 0;
        foreach (uint c in counts) if (c != 0) leaves++;
        if (leaves == 0) return;
        ulong[] numbers = ArrayPool<ulong>.Shared.Rent(2 * leaves);
        int[] parents = ArrayPool<int>.Shared.Rent(2 * leaves);
        Generate(counts, limit, lengths, numbers.AsSpan(0, leaves), numbers.AsSpan(leaves, leaves), parents);
        ArrayPool<ulong>.Shared.Return(numbers);
        ArrayPool<int>.Shared.Return(parents);
    }

    private static void Generate(ReadOnlySpan<uint> counts, int limit, Span<byte> lengths, Span<ulong> sorted, Span<ulong> weights, Span<int> parents)
    {
        int leaves = sorted.Length;
        for (uint min = 1; ; min *= 2)
        {
            // Ascending by count, then descending by symbol.
            int n = 0;
            for (int i = 0; i < counts.Length; i++) if (counts[i] != 0) sorted[n++] = (ulong)Math.Max(counts[i], min) << 16 | (uint)(0xFFFF - i);
            sorted.Sort();
            if (leaves == 1)
            {
                lengths[0xFFFF - (int)(sorted[0] & 0xFFFF)] = 1;
                return;
            }
            // Two queues: the leaves, and the inner nodes in order of creation, which is ascending too.
            int leaf = 0, inner = 0, nodes = 0;
            for (; nodes < leaves - 1; nodes++)
            {
                ulong sum = 0;
                for (int k = 0; k < 2; k++)
                {
                    if (leaf < leaves && (inner >= nodes || sorted[leaf] >> 16 <= weights[inner]))
                    {
                        parents[leaf] = leaves + nodes;
                        sum += sorted[leaf++] >> 16;
                    }
                    else
                    {
                        parents[leaves + inner] = leaves + nodes;
                        sum += weights[inner++];
                    }
                }
                weights[nodes] = sum;
            }
            // Depths from the root down; reuses the weights.
            weights[nodes - 1] = 0;
            for (int i = nodes - 2; i >= 0; i--) weights[i] = weights[parents[leaves + i] - leaves] + 1;
            ulong deepest = 0;
            for (int i = 0; i < leaves; i++) deepest = Math.Max(deepest, weights[parents[i] - leaves] + 1);
            if (deepest > (ulong)limit) continue;
            for (int i = 0; i < leaves; i++) lengths[0xFFFF - (int)(sorted[i] & 0xFFFF)] = (byte)(weights[parents[i] - leaves] + 1);
            return;
        }
    }

    private void AssignCodes()
    {
        Span<int> next = stackalloc int[17];
        next.Clear();
        foreach (byte l in Used) if (l != 0) next[l + 1]++;
        for (int i = 1, code = 0; i <= 15; i++) next[i] = code = code + next[i] << 1;
        for (int i = 0; i < _count; i++)
        {
            int length = Lengths[i];
            if (length == 0) continue;
            uint code = (uint)next[length]++, reversed = 0;
            for (int b = 0; b < length; b++, code >>= 1) reversed = reversed << 1 | code & 1;
            Codes[i] = (ushort)reversed;
        }
    }

    private static ReadOnlySpan<byte> StorageOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>Writes the description. A code with a single symbol takes no bits afterwards.</summary>
    internal void Store(Vp8LBitWriter writer)
    {
        int count = 0, first = 0, second = 0;
        for (int i = 0; i < _count && count < 3; i++)
        {
            if (Lengths[i] == 0) continue;
            if (count == 0) first = i;
            else if (count == 1) second = i;
            count++;
        }
        if (count == 0) writer.Put(1, 4);
        else if (count <= 2 && first < 256 && second < 256)
        {
            writer.Put(1, 1);
            writer.Put((uint)count - 1, 1);
            writer.Put(first <= 1 ? 0u : 1, 1);
            writer.Put((uint)first, first <= 1 ? 1 : 8);
            if (count == 2) writer.Put((uint)second, 8);
        }
        else StoreLengths(writer);
        ForgetSingle();
    }

    private void ForgetSingle()
    {
        if (Used.Count((byte)0) < _count - 1) return;
        Used.Clear();
        Codes.AsSpan(0, _count).Clear();
    }

    private void StoreLengths(Vp8LBitWriter writer)
    {
        writer.Put(0, 1);
        (byte Code, byte Extra)[] rented = ArrayPool<(byte, byte)>.Shared.Rent(_count);
        ReadOnlySpan<(byte Code, byte Extra)> tokens = rented.AsSpan(0, Compress(rented));
        Span<uint> histogram = stackalloc uint[19];
        histogram.Clear();
        foreach ((byte code, _) in tokens) histogram[code]++;
        using Vp8LHuffman lengths = new(histogram, 7);
        int stored = 19;
        while (stored > 4 && lengths.Lengths[StorageOrder[stored - 1]] == 0) stored--;
        writer.Put((uint)stored - 4, 4);
        for (int i = 0; i < stored; i++) writer.Put(lengths.Lengths[StorageOrder[i]], 3);
        lengths.ForgetSingle();

        int trimmed = tokens.Length, saved = 0;
        while (trimmed > 0 && tokens[trimmed - 1].Code is 0 or 17 or 18)
        {
            int code = tokens[--trimmed].Code;
            saved += lengths.Lengths[code] + (code == 17 ? 3 : code == 18 ? 7 : 0);
        }
        bool trim = trimmed > 1 && saved > 12;
        writer.Put(trim ? 1u : 0, 1);
        if (trim)
        {
            int bits = trimmed == 2 ? 2 : (System.Numerics.BitOperations.Log2((uint)trimmed - 2) / 2 + 1) * 2;
            writer.Put((uint)(bits / 2 - 1), 3);
            writer.Put((uint)trimmed - 2, bits);
        }
        for (int i = 0; i < (trim ? trimmed : tokens.Length); i++)
        {
            (int code, int extra) = tokens[i];
            writer.Put(lengths.Codes[code], lengths.Lengths[code]);
            if (code >= 16) writer.Put((uint)extra, code == 16 ? 2 : code == 17 ? 3 : 7);
        }
        ArrayPool<(byte, byte)>.Shared.Return(rented);
    }

    /// <summary>Run-length codes the code lengths.</summary>
    private int Compress(Span<(byte Code, byte Extra)> tokens)
    {
        int previous = 8, n = 0;
        for (int i = 0; i < _count;)
        {
            int value = Lengths[i], run = Used[i..].IndexOfAnyExcept((byte)value);
            if (run < 0) run = _count - i;
            i += run;
            if (value != 0 && value != previous)
            {
                tokens[n++] = ((byte)value, 0);
                run--;
                previous = value;
            }
            while (run > 0)
            {
                if (run < 3)
                {
                    for (; run > 0; run--) tokens[n++] = ((byte)value, 0);
                }
                else if (value != 0)
                {
                    int part = Math.Min(run, 6);
                    tokens[n++] = (16, (byte)(part - 3));
                    run -= part;
                }
                else if (run < 11)
                {
                    tokens[n++] = (17, (byte)(run - 3));
                    run = 0;
                }
                else
                {
                    int part = Math.Min(run, 138);
                    tokens[n++] = (18, (byte)(part - 11));
                    run -= part;
                }
            }
        }
        return n;
    }
}
