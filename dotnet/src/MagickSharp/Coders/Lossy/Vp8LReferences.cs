using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>A literal pixel, a colour cache index, or a copy of earlier pixels.</summary>
internal readonly struct Vp8LToken
{
    /// <summary>ARGB, cache index or distance.</summary>
    internal readonly uint Value;
    /// <summary>Length of a copy, 0 for a literal, -1 for a cache index.</summary>
    private readonly int _length;

    private Vp8LToken(uint value, int length) => (Value, _length) = (value, length);
    internal static Vp8LToken Literal(uint argb) => new(argb, 0);
    internal static Vp8LToken Cached(uint index) => new(index, -1);
    internal static Vp8LToken Copy(int distance, int length) => new((uint)distance, length);

    internal bool IsLiteral => _length == 0;
    internal bool IsCache => _length < 0;
    internal bool IsCopy => _length > 0;
    internal int Length => _length;
    /// <summary>Pixels this stands for.</summary>
    internal int Pixels => Math.Max(_length, 1);

    /// <summary>Symbol of a length or distance.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PrefixCode(int value)
    {
        if (value <= 2) return value - 1;
        int v = value - 1, high = BitOperations.Log2((uint)v);
        return 2 * high + (v >> (high - 1) & 1);
    }

    internal static int PrefixCode(int value, out int extraBits, out int extra)
    {
        if (value <= 2)
        {
            (extraBits, extra) = (0, 0);
            return value - 1;
        }
        int v = value - 1, high = BitOperations.Log2((uint)v);
        extraBits = high - 1;
        extra = v & (1 << extraBits) - 1;
        return 2 * high + (v >> extraBits & 1);
    }

    private static ReadOnlySpan<byte> PlaneCodes =>
    [
        96, 73, 55, 39, 23, 13, 5, 1, 255, 255, 255, 255, 255, 255, 255, 255,
        101, 78, 58, 42, 26, 16, 8, 2, 0, 3, 9, 17, 27, 43, 59, 79,
        102, 86, 62, 46, 32, 20, 10, 6, 4, 7, 11, 21, 33, 47, 63, 87,
        105, 90, 70, 52, 37, 28, 18, 14, 12, 15, 19, 29, 38, 53, 71, 91,
        110, 99, 82, 66, 48, 35, 30, 24, 22, 25, 31, 36, 49, 67, 83, 100,
        115, 108, 94, 76, 64, 50, 44, 40, 34, 41, 45, 51, 65, 77, 95, 109,
        118, 113, 103, 92, 80, 68, 60, 56, 54, 57, 61, 69, 81, 93, 104, 114,
        119, 116, 111, 106, 97, 88, 84, 74, 72, 75, 85, 89, 98, 107, 112, 117,
    ];

    /// <summary>Code of a distance in pixels: near neighbours in two dimensions get the small ones.</summary>
    internal static int PlaneCode(int width, int distance)
    {
        (int y, int x) = Math.DivRem(distance, width);
        if (x <= 8 && y < 8) return PlaneCodes[y * 16 + 8 - x] + 1;
        if (x > width - 8 && y < 7) return PlaneCodes[(y + 1) * 16 + 8 + width - x] + 1;
        return distance + 120;
    }
}

/// <summary>Growing pooled list of tokens.</summary>
internal sealed class Vp8LTokens(int capacity) : IDisposable
{
    private Vp8LToken[] _items = ArrayPool<Vp8LToken>.Shared.Rent(Math.Max(capacity, 256));
    internal int Count;

    internal Span<Vp8LToken> Items => _items.AsSpan(0, Count);

    internal void Add(Vp8LToken token)
    {
        if (Count == _items.Length)
        {
            Vp8LToken[] larger = ArrayPool<Vp8LToken>.Shared.Rent(2 * Count);
            _items.CopyTo(larger, 0);
            ArrayPool<Vp8LToken>.Shared.Return(_items);
            _items = larger;
        }
        _items[Count++] = token;
    }

    public void Dispose()
    {
        ArrayPool<Vp8LToken>.Shared.Return(_items);
        _items = [];
        Count = 0;
    }
}

/// <summary>Search for repeated pixels: port of enc/backward_references_enc.c and backward_references_cost_enc.c.</summary>
internal static class Vp8LReferences
{
    private const int MaxLength = 4095, MinLength = 4, Window = (1 << 20) - 120, HashBits = 18, MaxCacheBits = 10;

    private static uint CacheKey(uint argb, int bits) => argb * 0x1e35a7bdu >> (32 - bits);

    /// <summary>Marks where the next occurrence of nothing is; also the end of a chain.</summary>
    private const int None = -1;

    /// <summary>For each pixel the best earlier match as distance &lt;&lt; 12 | length. The result is pooled.</summary>
    internal static uint[] FindMatches(ReadOnlyMemory<uint> image, int width, int quality, bool lowEffort)
    {
        ReadOnlySpan<uint> argb = image.Span;
        int size = argb.Length;
        uint[] matches = ArrayPool<uint>.Shared.Rent(size);
        matches[0] = matches[size - 1] = 0;
        if (size <= 2) return matches;

        int[] chain = ArrayPool<int>.Shared.Rent(size), heads = ArrayPool<int>.Shared.Rent(1 << HashBits);
        heads.AsSpan().Fill(None);
        bool same = argb[0] == argb[1];
        int pos = 0;
        while (pos < size - 2)
        {
            bool sameNext = argb[pos + 1] == argb[pos + 2];
            if (same && sameNext)
            {
                // Inside a run the hash is of the colour and the length that is left.
                uint colour = argb[pos];
                ReadOnlySpan<uint> rest = argb[(pos + 2)..];
                int length = rest.IndexOfAnyExcept(colour);
                if (length < 0) length = rest.Length;
                if (length > MaxLength)
                {
                    chain.AsSpan(pos, length - MaxLength).Fill(None);
                    pos += length - MaxLength;
                    length = MaxLength;
                }
                for (; length > 0; length--, pos++) Link(Hash(colour, (uint)length));
                same = false;
            }
            else
            {
                Link(Hash(argb[pos], argb[pos + 1]));
                pos++;
                same = sameNext;
            }
        }
        chain[pos] = heads[Hash(argb[pos], argb[pos + 1])];
        ArrayPool<int>.Shared.Return(heads);

        int tries = 8 + quality * quality / 128;
        int window = quality > 75 ? Window : Math.Min(Window, (int)Math.Min((long)width << (quality > 50 ? 8 : quality > 25 ? 6 : 4), Window));
        // From the end to the start. A match grows to the left, so where it stops decides where the next search starts: blocks are
        // done on their own first, and then from the end of the one behind, until a search starts where one started before.
        const int Block = 1 << 16;
        int blocks = (size - 2) / Block + 1;
        ulong[] starts = ArrayPool<ulong>.Shared.Rent(size / 64 + 1);
        starts.AsSpan(0, size / 64 + 1).Clear();
        Growth[] ends = new Growth[blocks];
        RowParallel.For(blocks, Block * 20L, b =>
        {
            Growth g = new() { At = Math.Min(size - 1, (b + 1) * Block) - 1 };
            MatchBlock(image.Span, width, chain, matches, ref g, Math.Max(b * Block, 1), starts, true, tries, window, lowEffort);
            ends[b] = g;
        });
        Growth state = ends[blocks - 1];
        for (int b = blocks - 2; b >= 0; b--)
            if (MatchBlock(image.Span, width, chain, matches, ref state, Math.Max(b * Block, 1), starts, false, tries, window, lowEffort)) state = ends[b];
        ArrayPool<ulong>.Shared.Return(starts);
        ArrayPool<int>.Shared.Return(chain);
        return matches;

        void Link(int hash)
        {
            chain[pos] = heads[hash];
            heads[hash] = pos;
        }

        static int Hash(uint first, uint second) => (int)(second * 0xc6a4a793u + first * 0x5bd1e996u >> (32 - HashBits));
    }

    /// <summary>Length of the match, or 0 when it can not be longer than best.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(ReadOnlySpan<uint> argb, int a, int b, int best, int max)
        => argb[a + best] != argb[b + best] ? 0 : argb.Slice(a, max).CommonPrefixLength(argb.Slice(b, max));

    /// <summary>A match that may cover the pixel at <see cref="At"/>, too; without a distance a new search starts there.</summary>
    private struct Growth { internal int At, Start, Best, Distance; }

    /// <summary>
    /// Fills in the matches down to <paramref name="from"/>. Either notes where searches start, or stops at the first that is
    /// noted, and returns true.
    /// </summary>
    private static bool MatchBlock(ReadOnlySpan<uint> argb, int width, int[] chain, uint[] matches, ref Growth state, int from, ulong[] starts, bool note, int tries, int window, bool lowEffort)
    {
        int size = argb.Length;
        (int at, int start, int best, int distance) = (state.At, state.Start, state.Best, state.Distance);
        while (at >= from)
        {
            if (distance != 0)
            {
                // Does the match go on to the left?
                bool grows = at >= distance && argb[at - distance] == argb[at];
                // At full length a closer match may exist: look again now and then.
                if (grows && best == MaxLength && distance != 1 && at + MaxLength < start) grows = false;
                if (grows)
                {
                    if (best < MaxLength)
                    {
                        best++;
                        start = at;
                    }
                    matches[at--] = (uint)(distance << 12 | best);
                    continue;
                }
            }
            if (note) starts[at >> 6] |= 1UL << at;
            else if ((starts[at >> 6] >> at & 1) != 0) return true;
            int max = Math.Min(size - 1 - at, MaxLength), left = tries;
            int min = Math.Max(at - window, 0), enough = Math.Min(max, 256), candidate = chain[at];
            (best, distance) = (0, 0);
            if (!lowEffort)
            {
                if (at >= width)
                {
                    int length = MatchLength(argb, at - width, at, 0, max);
                    if (length > 0) (best, distance) = (length, width);
                    left--;
                }
                int run = MatchLength(argb, at - 1, at, best, max);
                if (run > best) (best, distance) = (run, 1);
                left--;
                if (best == MaxLength) candidate = None;
            }
            uint wanted = argb[at + best];
            for (; candidate >= min && --left != 0; candidate = chain[candidate])
            {
                if (argb[candidate + best] != wanted) continue;
                int length = argb.Slice(candidate, max).CommonPrefixLength(argb.Slice(at, max));
                if (length > best)
                {
                    (best, distance) = (length, at - candidate);
                    wanted = argb[at + best];
                    if (best >= enough) break;
                }
            }
            start = at;
            matches[at--] = (uint)(distance << 12 | best);
        }
        state = new() { At = at, Start = start, Best = best, Distance = distance };
        return false;
    }

    private static void AddPixel(uint argb, uint[]? cache, int bits, Vp8LTokens tokens)
    {
        if (cache != null)
        {
            uint key = CacheKey(argb, bits);
            if (cache[key] == argb)
            {
                tokens.Add(Vp8LToken.Cached(key));
                return;
            }
            cache[key] = argb;
        }
        tokens.Add(Vp8LToken.Literal(argb));
    }

    private static void RunLengths(ReadOnlySpan<uint> argb, int width, Vp8LTokens tokens)
    {
        tokens.Count = 0;
        tokens.Add(Vp8LToken.Literal(argb[0]));
        for (int i = 1; i < argb.Length;)
        {
            int max = Math.Min(argb.Length - i, MaxLength);
            int run = MatchLength(argb, i, i - 1, 0, max), above = i < width ? 0 : MatchLength(argb, i, i - width, 0, max);
            if (run >= above && run >= MinLength)
            {
                tokens.Add(Vp8LToken.Copy(1, run));
                i += run;
            }
            else if (above >= MinLength)
            {
                tokens.Add(Vp8LToken.Copy(width, above));
                i += above;
            }
            else tokens.Add(Vp8LToken.Literal(argb[i++]));
        }
    }

    private static void Lz77(ReadOnlySpan<uint> argb, ReadOnlySpan<uint> matches, Vp8LTokens tokens)
    {
        tokens.Count = 0;
        int lastCheck = -1;
        for (int i = 0; i < argb.Length;)
        {
            int length = (int)(matches[i] & MaxLength), distance = (int)(matches[i] >> 12);
            if (length >= MinLength)
            {
                // Cut the copy where the next one reaches furthest.
                int reach = 0, last = Math.Min(i + length, argb.Length - 1), start = i;
                lastCheck = Math.Max(i, lastCheck);
                for (int j = lastCheck + 1; j <= last; j++)
                {
                    int next = (int)(matches[j] & MaxLength), end = j + (next >= MinLength ? next : 1);
                    if (end <= reach) continue;
                    length = j - start;
                    reach = end;
                    if (reach >= argb.Length) break;
                }
            }
            else length = 1;
            tokens.Add(length == 1 ? Vp8LToken.Literal(argb[i]) : Vp8LToken.Copy(distance, length));
            i += length;
        }
    }

    /// <summary>Matches limited to the close neighbourhood, good for images with few colours.</summary>
    private static uint[] BoxMatches(ReadOnlySpan<uint> argb, int width, ReadOnlySpan<uint> best)
    {
        int size = argb.Length;
        uint[] matches = ArrayPool<uint>.Shared.Rent(size);
        ushort[] runs = ArrayPool<ushort>.Shared.Rent(size);
        runs[size - 1] = 1;
        for (int i = size - 2; i >= 0; i--) runs[i] = argb[i] != argb[i + 1] ? (ushort)1 : (ushort)Math.Min(runs[i + 1] + 1, MaxLength);

        Span<int> byCode = stackalloc int[32], offsets = stackalloc int[32], fresh = stackalloc int[32];
        byCode.Clear();
        for (int y = 0; y <= 6; y++)
            for (int x = -6; x <= 6; x++)
            {
                int offset = y * width + x;
                if (offset <= 0) continue;
                int code = Vp8LToken.PlaneCode(width, offset) - 1;
                if (code < 32) byCode[code] = offset;
            }
        int count = 0, freshCount = 0;
        foreach (int o in byCode) if (o != 0) offsets[count++] = o;
        // Those that the match of the pixel before did not cover.
        for (int i = 0; i < count; i++) if (!offsets[..count].Contains(offsets[i] - 1)) fresh[freshCount++] = offsets[i];

        matches[0] = 0;
        int lastOffset = -1, lastLength = -1;
        for (int i = 1; i < size; i++)
        {
            if (i % 4096 == 0) Cancellation.Check();
            int length = (int)(best[i] & MaxLength), offset = (int)(best[i] >> 12);
            if (length < MaxLength || !offsets[..count].Contains(offset))
            {
                bool extend = lastLength is > 1 and < MaxLength;
                (length, offset) = extend ? (lastLength - 1, lastOffset) : (0, 0);
                foreach (int o in extend ? fresh[..freshCount] : offsets[..count])
                {
                    int from = i - o, to = i, current = 0;
                    if (from < 0 || argb[from] != argb[i]) continue;
                    do
                    {
                        int a = runs[from], b = runs[to];
                        if (a != b)
                        {
                            current += Math.Min(a, b);
                            break;
                        }
                        current += a;
                        from += a;
                        to += a;
                    }
                    while (current <= MaxLength && to < size && argb[from] == argb[to]);
                    if (current <= length) continue;
                    offset = o;
                    length = Math.Min(current, MaxLength);
                    if (length == MaxLength) break;
                }
            }
            if (length <= MinLength) (length, offset) = (0, 0);
            matches[i] = (uint)(offset << 12 | length);
            (lastOffset, lastLength) = (offset, length);
        }
        ArrayPool<ushort>.Shared.Return(runs);
        return matches;
    }

    /// <summary>Size of the colour cache that makes the tokens cheapest.</summary>
    private static int BestCacheBits(ReadOnlyMemory<uint> image, int quality, Vp8LTokens tokens, int maxBits)
    {
        if (quality <= 25 || maxBits == 0) return 0;
        float[] costs = new float[maxBits + 1];
        RowParallel.For(maxBits + 1, image.Length * 4L, bits =>
        {
            ReadOnlySpan<uint> argb = image.Span;
            using Vp8LHistogram h = new(bits);
            uint[] cache = ArrayPool<uint>.Shared.Rent(1 << bits);
            cache.AsSpan(0, 1 << bits).Clear();
            Span<uint> green = h.Alphabet(0);
            int at = 0;
            foreach (ref readonly Vp8LToken t in tokens.Items)
            {
                if (t.IsLiteral)
                {
                    uint argbValue = argb[at++];
                    if (bits > 0)
                    {
                        uint key = CacheKey(argbValue, bits);
                        if (cache[key] == argbValue)
                        {
                            green[Vp8LHistogram.Cache + (int)key]++;
                            continue;
                        }
                        cache[key] = argbValue;
                    }
                    h.AddLiteral(argbValue);
                }
                else
                {
                    green[Vp8LHistogram.Lengths + Vp8LToken.PrefixCode(t.Length)]++;
                    if (bits > 0) CachePixels(argb.Slice(at, t.Length), cache, bits);
                    at += t.Length;
                }
            }
            ArrayPool<uint>.Shared.Return(cache);
            costs[bits] = h.Estimate();
        });
        return Array.IndexOf(costs, costs.Min());
    }

    private static void CachePixels(ReadOnlySpan<uint> argb, uint[] cache, int bits)
    {
        uint previous = ~argb[0];
        foreach (uint v in argb)
        {
            if (v == previous) continue;
            cache[CacheKey(v, bits)] = previous = v;
        }
    }

    private static uint[]? RentCache(int bits)
    {
        if (bits == 0) return null;
        uint[] cache = ArrayPool<uint>.Shared.Rent(1 << bits);
        cache.AsSpan(0, 1 << bits).Clear();
        return cache;
    }

    private static void ReturnCache(uint[]? cache)
    {
        if (cache != null) ArrayPool<uint>.Shared.Return(cache);
    }

    private static void UseCache(ReadOnlySpan<uint> argb, int bits, Vp8LTokens tokens)
    {
        uint[] cache = RentCache(bits)!;
        int at = 0;
        foreach (ref Vp8LToken t in tokens.Items)
        {
            if (t.IsLiteral)
            {
                uint key = CacheKey(t.Value, bits);
                if (cache[key] == t.Value) t = Vp8LToken.Cached(key);
                else cache[key] = t.Value;
                at++;
            }
            else
            {
                CachePixels(argb.Slice(at, t.Length), cache, bits);
                at += t.Length;
            }
        }
        ReturnCache(cache);
    }

    private static float EstimateBits(Vp8LTokens tokens, int cacheBits)
    {
        using Vp8LHistogram h = new(cacheBits);
        h.Add(tokens.Items);
        return h.Estimate();
    }

    /// <summary>One way to code the image; the distances of the tokens are plane codes.</summary>
    internal readonly record struct Choice(Vp8LTokens Tokens, int CacheBits);

    /// <summary>
    /// The cheapest token list. With alsoWithoutCache a second list without a colour cache is returned when the first has one.
    /// </summary>
    internal static List<Choice> Find(ReadOnlyMemory<uint> image, int width, int quality, bool lowEffort, bool box, int maxCacheBits, bool alsoWithoutCache, uint[] matches)
    {
        ReadOnlySpan<uint> argb = image.Span;
        if (lowEffort)
        {
            Vp8LTokens tokens = new(argb.Length / 4);
            Lz77(argb, matches, tokens);
            ToPlaneCodes(tokens, width);
            return [new Choice(tokens, 0)];
        }
        // Best for: 0 with the cache size of choice, 1 without cache.
        Vp8LTokens?[] best = [null, null];
        float[] costs = [float.MaxValue, float.MaxValue];
        bool[] optimise = [false, false];
        int cacheBits = 0;
        uint[] used = box ? BoxMatches(argb, width, matches) : matches;
        // The first of two that are as good is kept: only matches are improved below.
        for (int method = 0; method < (box ? 1 : 2); method++)
        {
            Vp8LTokens tokens = new(argb.Length / 4);
            if (method == 1) RunLengths(argb, width, tokens);
            else Lz77(argb, used, tokens);
            if (alsoWithoutCache) Offer(1, Clone(tokens), 0);
            int bits = BestCacheBits(image, quality, tokens, maxCacheBits);
            if (bits > 0) UseCache(argb, bits, tokens);
            Offer(0, tokens, bits);

            void Offer(int slot, Vp8LTokens t, int b)
            {
                float cost = EstimateBits(t, b);
                if (cost < costs[slot])
                {
                    best[slot]?.Dispose();
                    (best[slot], costs[slot], optimise[slot]) = (t, cost, method == 0);
                    if (slot == 0) cacheBits = b;
                }
                else t.Dispose();
            }
        }
        List<Choice> result = [];
        for (int slot = 0; slot < 2; slot++)
        {
            if (best[slot] is not { } tokens) continue;
            int bits = slot == 0 ? cacheBits : 0;
            if (slot == 1 && cacheBits == 0)
            {
                tokens.Dispose();
                continue;
            }
            if (optimise[slot] && quality >= 25)
            {
                Vp8LTokens traced = Vp8LCostModel.Trace(argb, width, bits, used, tokens);
                if (EstimateBits(traced, bits) < costs[slot]) (tokens, traced) = (traced, tokens);
                traced.Dispose();
            }
            ToPlaneCodes(tokens, width);
            result.Add(new Choice(tokens, bits));
        }
        if (box) ArrayPool<uint>.Shared.Return(used);
        return result;
    }

    private static Vp8LTokens Clone(Vp8LTokens tokens)
    {
        Vp8LTokens copy = new(tokens.Count) { Count = tokens.Count };
        tokens.Items.CopyTo(copy.Items);
        return copy;
    }

    private static void ToPlaneCodes(Vp8LTokens tokens, int width)
    {
        foreach (ref Vp8LToken t in tokens.Items)
            if (t.IsCopy) t = Vp8LToken.Copy(Vp8LToken.PlaneCode(width, (int)t.Value), t.Length);
    }

    /// <summary>Dynamic programming over the estimated cost of each way to reach a pixel.</summary>
    private sealed class Vp8LCostModel : IDisposable
    {
        private const int MaxIntervals = 500;

        private struct Interval
        {
            internal float Cost;
            internal int Start, End, Origin, Previous, Next;
        }

        private readonly float[] _green, _red = Floats(256), _blue = Floats(256), _alpha = Floats(256), _distance = Floats(Vp8LHistogram.Distances);
        private readonly float[] _lengthCosts;
        private readonly List<(int Start, int End, float Cost)> _lengthRanges = [];
        private readonly Interval[] _intervals = ArrayPool<Interval>.Shared.Rent(MaxIntervals + 1);
        private readonly float[] _costs;
        private readonly ushort[] _steps;
        private int _head = -1, _free, _count;

        internal static Vp8LTokens Trace(ReadOnlySpan<uint> argb, int width, int cacheBits, ReadOnlySpan<uint> matches, Vp8LTokens source)
        {
            ushort[] steps = ArrayPool<ushort>.Shared.Rent(argb.Length);
            float[] costs = ArrayPool<float>.Shared.Rent(argb.Length);
            costs.AsSpan(0, argb.Length).Fill(float.MaxValue);
            using (Vp8LCostModel model = new(argb.Length, width, cacheBits, source, costs, steps)) model.Fill(argb, width, cacheBits, matches);
            ArrayPool<float>.Shared.Return(costs);

            // Turn the back pointers into a list of steps at the end of the same array.
            int first = argb.Length;
            for (int at = argb.Length - 1; at >= 0;)
            {
                int step = steps[at];
                steps[--first] = (ushort)step;
                at -= step;
            }
            Vp8LTokens tokens = new(source.Count);
            uint[]? cache = RentCache(cacheBits);
            int i = 0;
            foreach (int step in steps.AsSpan(first, argb.Length - first))
            {
                if (step == 1) AddPixel(argb[i], cache, cacheBits, tokens);
                else
                {
                    tokens.Add(Vp8LToken.Copy((int)(matches[i] >> 12), step));
                    if (cache != null) CachePixels(argb.Slice(i, step), cache, cacheBits);
                }
                i += step;
            }
            ReturnCache(cache);
            ArrayPool<ushort>.Shared.Return(steps);
            return tokens;
        }

        private Vp8LCostModel(int size, int width, int cacheBits, Vp8LTokens source, float[] costs, ushort[] steps)
        {
            (_costs, _steps) = (costs, steps);
            using Vp8LHistogram h = new(cacheBits);
            h.Add(source.Items, width);
            _green = Floats(h.GreenSize);
            ToBits(h.Alphabet(0), _green);
            ToBits(h.Alphabet(1), _red);
            ToBits(h.Alphabet(2), _blue);
            ToBits(h.Alphabet(3), _alpha);
            ToBits(h.Alphabet(4), _distance);
            int lengths = Math.Min(size, MaxLength);
            _lengthCosts = Floats(lengths);
            for (int i = 0; i < lengths; i++)
            {
                // Indexed by length - 1, but priced one short, as in the original.
                int code = Vp8LToken.PrefixCode(Math.Max(i, 1), out int extra, out _);
                float cost = _lengthCosts[i] = _green[Vp8LHistogram.Lengths + code] + extra;
                if (_lengthRanges.Count > 0 && _lengthRanges[^1].Cost == cost) _lengthRanges[^1] = (_lengthRanges[^1].Start, i + 1, cost);
                else _lengthRanges.Add((i, i + 1, cost));
            }
            for (int i = 0; i <= MaxIntervals; i++) _intervals[i].Next = i < MaxIntervals ? i + 1 : -1;
        }

        private static float[] Floats(int count) => ArrayPool<float>.Shared.Rent(count);

        public void Dispose()
        {
            foreach (float[] a in (ReadOnlySpan<float[]>)[_green, _red, _blue, _alpha, _distance, _lengthCosts]) ArrayPool<float>.Shared.Return(a);
            ArrayPool<Interval>.Shared.Return(_intervals);
        }

        private static void ToBits(ReadOnlySpan<uint> counts, Span<float> bits)
        {
            uint sum = 0;
            int used = 0;
            foreach (uint c in counts)
            {
                sum += c;
                if (c > 0) used++;
            }
            bits.Clear();
            if (used <= 1) return;
            float all = Vp8LEntropy.Log2(sum);
            for (int i = 0; i < counts.Length; i++) bits[i] = all - Vp8LEntropy.Log2(counts[i]);
        }

        private void Fill(ReadOnlySpan<uint> argb, int width, int cacheBits, ReadOnlySpan<uint> matches)
        {
            uint[]? cache = RentCache(cacheBits);
            _steps[0] = 0;
            AddLiteral(argb[0], 0, 0, cache, cacheBits);
            int lastOffset = -1, lastLength = -1, reach = 0;
            float offsetCost = -1;
            bool firstWithOffset = false;
            for (int i = 1; i < argb.Length; i++)
            {
                if (i % 4096 == 0) Cancellation.Check();
                float before = _costs[i - 1];
                int offset = (int)(matches[i] >> 12), length = (int)(matches[i] & MaxLength);
                AddLiteral(argb[i], i, before, cache, cacheBits);
                if (length >= 2)
                {
                    if (offset != lastOffset)
                    {
                        int code = Vp8LToken.PrefixCode(Vp8LToken.PlaneCode(width, offset), out int extra, out _);
                        offsetCost = _distance[code] + extra;
                        firstWithOffset = true;
                        Push(before + offsetCost, i, length);
                    }
                    else
                    {
                        // The match before continues: only look at the end of its reach.
                        if (firstWithOffset)
                        {
                            reach = i - 1 + lastLength - 1;
                            firstWithOffset = false;
                        }
                        if (i + length - 1 > reach)
                        {
                            int j = i, lengthAtJ = 0;
                            for (; j <= reach; j++)
                            {
                                lengthAtJ = (int)(matches[j + 1] & MaxLength);
                                if ((int)(matches[j + 1] >> 12) == offset) continue;
                                lengthAtJ = (int)(matches[j] & MaxLength);
                                break;
                            }
                            Settle(j - 1, false);
                            Settle(j, false);
                            Push(_costs[j - 1] + offsetCost, j, lengthAtJ);
                            reach = j + lengthAtJ - 1;
                        }
                    }
                }
                Settle(i, true);
                (lastOffset, lastLength) = (offset, length);
            }
            ReturnCache(cache);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddLiteral(uint argb, int at, float cost, uint[]? cache, int cacheBits)
        {
            uint key = 0;
            if (cache != null && cache[key = CacheKey(argb, cacheBits)] == argb) cost += _green[Vp8LHistogram.Cache + (int)key] * 0.68f;
            else
            {
                if (cache != null) cache[key] = argb;
                cost += (_alpha[argb >> 24] + _red[argb >> 16 & 255] + _green[argb >> 8 & 255] + _blue[argb & 255]) * 0.82f;
            }
            Offer(at, cost, 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Offer(int at, float cost, int step)
        {
            if (_costs[at] <= cost) return;
            _costs[at] = cost;
            _steps[at] = (ushort)step;
        }

        /// <summary>Applies the intervals that cover a pixel, and drops those that end.</summary>
        private void Settle(int at, bool drop)
        {
            for (int k = _head; k >= 0;)
            {
                ref Interval v = ref _intervals[k];
                if (v.Start > at) break;
                int next = v.Next;
                if (v.End > at) Offer(at, v.Cost, at - v.Origin + 1);
                else if (drop) Remove(k);
                k = next;
            }
        }

        private void Connect(int previous, int next)
        {
            if (previous >= 0) _intervals[previous].Next = next;
            else _head = next;
            if (next >= 0) _intervals[next].Previous = previous;
        }

        private void Remove(int k)
        {
            Connect(_intervals[k].Previous, _intervals[k].Next);
            _intervals[k].Next = _free;
            _free = k;
            _count--;
        }

        private void Insert(int near, float cost, int origin, int start, int end)
        {
            if (start >= end) return;
            if (_count >= MaxIntervals)
            {
                for (int i = start; i < end; i++) Offer(i, cost, i - origin + 1);
                return;
            }
            int k = _free;
            _free = _intervals[k].Next;
            _intervals[k] = new Interval { Cost = cost, Origin = origin, Start = start, End = end };
            int previous = near >= 0 ? near : _head;
            while (previous >= 0 && start < _intervals[previous].Start) previous = _intervals[previous].Previous;
            while (previous >= 0 && _intervals[previous].Next >= 0 && _intervals[_intervals[previous].Next].Start < start) previous = _intervals[previous].Next;
            Connect(k, previous >= 0 ? _intervals[previous].Next : _head);
            Connect(previous, k);
            _count++;
        }

        private void Push(float distanceCost, int position, int length)
        {
            if (length < 10)
            {
                for (int k = 0; k < length; k++) Offer(position + k, distanceCost + _lengthCosts[k], k + 1);
                return;
            }
            int interval = _head;
            foreach ((int from, int to, float lengthCost) in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_lengthRanges))
            {
                if (from >= length) break;
                int start = position + from, end = position + Math.Min(to, length);
                float cost = distanceCost + lengthCost;
                while (interval >= 0 && _intervals[interval].Start < end)
                {
                    ref Interval v = ref _intervals[interval];
                    int next = v.Next;
                    if (start >= v.End)
                    {
                        interval = next;
                        continue;
                    }
                    if (cost >= v.Cost)
                    {
                        // What is there is better: keep only the part before it.
                        int after = v.End;
                        Insert(interval, cost, position, start, v.Start);
                        start = after;
                        if (start >= end) break;
                    }
                    else if (start <= v.Start)
                    {
                        if (v.End > end)
                        {
                            v.Start = end;
                            break;
                        }
                        Remove(interval);
                    }
                    else if (end < v.End)
                    {
                        int oldEnd = v.End;
                        v.End = start;
                        Insert(interval, v.Cost, v.Origin, end, oldEnd);
                        interval = v.Next;
                        break;
                    }
                    else v.End = start;
                    interval = next;
                }
                Insert(interval, cost, position, start, end);
            }
        }
    }
}
