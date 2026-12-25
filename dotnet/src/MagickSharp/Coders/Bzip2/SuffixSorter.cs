using System.Buffers;

namespace MagickSharp.Coders.Bzip2;

/// <summary>Sorts the rotations of a block in linear time, by induced sorting of suffixes (SA-IS).</summary>
internal static class SuffixSorter
{
    /// <summary>Where the least rotation begins.</summary>
    private static int LeastRotation(ReadOnlySpan<byte> s)
    {
        int n = s.Length, i = 0, j = 1, k = 0;
        while (i < n && j < n && k < n)
        {
            int a = i + k, b = j + k;
            if (a >= n) a -= n;
            if (b >= n) b -= n;
            if (s[a] == s[b]) { k++; continue; }
            if (s[a] > s[b]) i += k + 1; else j += k + 1;
            if (i == j) j++;
            k = 0;
        }
        return Math.Min(i, j);
    }

    /// <summary>
    /// The Burrows-Wheeler transform. Written from its least rotation on, a block is a Lyndon word or a power of one; the order
    /// of the suffixes of such words is that of the rotations, so that no terminator or doubling is needed.
    /// </summary>
    /// <returns>The rank of the unrotated block.</returns>
    public static int Transform(ReadOnlySpan<byte> block, Span<byte> last)
    {
        int n = block.Length;
        if (n == 1) { last[0] = block[0]; return 0; }
        int[] rented = ArrayPool<int>.Shared.Rent(2 * n);
        try
        {
            Span<int> s = rented.AsSpan(0, n), sorted = rented.AsSpan(n, n);
            int start = LeastRotation(block), k = 0;
            foreach (byte b in block[start..]) s[k++] = b;
            foreach (byte b in block[..start]) s[k++] = b;
            Sort(s, 255, sorted);
            int first = start == 0 ? 0 : n - start, rank = 0;
            last = last[..sorted.Length];
            for (int i = 0; i < sorted.Length; i++)
            {
                int p = sorted[i];
                if (p == first) rank = i;
                last[i] = (byte)s[p == 0 ? n - 1 : p - 1];
            }
            return rank;
        }
        finally { ArrayPool<int>.Shared.Return(rented); }
    }

    private static void Sort(ReadOnlySpan<int> s, int upper, Span<int> sorted)
    {
        int n = s.Length;
        if (n == 1) { sorted[0] = 0; return; }
        if (n == 2)
        {
            (sorted[0], sorted[1]) = s[0] < s[1] ? (0, 1) : (1, 0);
            return;
        }
        System.Buffers.ArrayPool<int> pool = ArrayPool<int>.Shared;
        byte[] kinds = ArrayPool<byte>.Shared.Rent(n);
        int[] counts = pool.Rent(3 * (upper + 2));
        int[] marks = pool.Rent(n + 1);
        try
        {
            // 1 for suffixes less than the one after them.
            Span<byte> less = kinds.AsSpan(0, n);
            Span<int> startL = counts.AsSpan(0, upper + 2), startS = counts.AsSpan(upper + 2, upper + 2), next = counts.AsSpan(2 * (upper + 2), upper + 2);
            startL.Clear();
            startS.Clear();
            less[^1] = 0;
            startS[s[n - 1]]++;
            int count = 0;
            for (int i = n - 2; i >= 0; i--)
            {
                byte kind = s[i] == s[i + 1] ? less[i + 1] : s[i] < s[i + 1] ? (byte)1 : (byte)0;
                less[i] = kind;
                if (kind == 0) { startS[s[i]]++; count += less[i + 1]; } else startL[s[i] + 1]++;
            }
            for (int i = 0; i <= upper; i++)
            {
                startS[i] += startL[i];
                startL[i + 1] += startS[i];
            }
            if (count == 0) { Induce(s, less, startL, startS, next, default, sorted); return; }

            int[] lists = pool.Rent(4 * count);
            try
            {
                Span<int> leftmost = lists.AsSpan(0, count), order = lists.AsSpan(count, count), names = lists.AsSpan(2 * count, count), inner = lists.AsSpan(3 * count, count);
                Span<int> index = marks.AsSpan(0, n + 1);
                index.Fill(-1);
                for (int i = 1, m = 0; i < n; i++)
                    if (less[i - 1] == 0 && less[i] != 0) { index[i] = m; leftmost[m++] = i; }
                Induce(s, less, startL, startS, next, leftmost, sorted);
                int found = 0;
                foreach (int v in sorted) if (index[v] >= 0) order[found++] = v;
                int name = 0;
                names[index[order[0]]] = 0;
                for (int i = 1; i < count; i++)
                {
                    int l = order[i - 1], r = order[i], il = index[l] + 1, ir = index[r] + 1;
                    int endL = il < count ? leftmost[il] : n, endR = ir < count ? leftmost[ir] : n;
                    bool same = endL - l == endR - r && endL < n && endR < n && s.Slice(l, endL - l + 1).SequenceEqual(s.Slice(r, endR - r + 1));
                    if (!same) name++;
                    names[index[r]] = name;
                }
                if (name + 1 < count)
                {
                    Sort(names, name, inner);
                    for (int i = 0; i < count; i++) order[i] = leftmost[inner[i]];
                }
                Induce(s, less, startL, startS, next, order, sorted);
            }
            finally { pool.Return(lists); }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(kinds);
            pool.Return(counts);
            pool.Return(marks);
        }
    }

    private static void Induce(ReadOnlySpan<int> s, ReadOnlySpan<byte> less, ReadOnlySpan<int> startL, ReadOnlySpan<int> startS, Span<int> next,
        ReadOnlySpan<int> leftmost, Span<int> sorted)
    {
        sorted.Fill(-1);
        startS.CopyTo(next);
        foreach (int d in leftmost) sorted[next[s[d]]++] = d;
        startL.CopyTo(next);
        sorted[next[s[^1]]++] = s.Length - 1;
        for (int i = 0; i < sorted.Length; i++)
        {
            int v = sorted[i] - 1;
            if (v >= 0 && less[v] == 0) sorted[next[s[v]]++] = v;
        }
        startL.CopyTo(next);
        for (int i = sorted.Length - 1; i >= 0; i--)
        {
            int v = sorted[i] - 1;
            if (v >= 0 && less[v] != 0) sorted[--next[s[v] + 1]] = v;
        }
    }
}
