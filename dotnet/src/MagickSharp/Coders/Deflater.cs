// Ported from zlib 1.3 (deflate.c, trees.c), copyright 1995-2022 Jean-loup Gailly and Mark Adler; an altered version.
// See licenses/zlib.txt.
using System.Buffers.Binary;
using System.Numerics;

namespace MagickSharp.Coders;

/// <summary>
/// zlib's compress2() for the levels 4 to 9, byte for byte. The runtime has another compressor (zlib-ng), whose output differs;
/// this one serves formats where our files are to be the same as those of the original.
/// </summary>
internal sealed class Deflater
{
    private const int WindowSize = 1 << 15, WindowMask = WindowSize - 1, HashMask = (1 << 15) - 1, HashShift = 5;
    private const int MinMatch = 3, MaxMatch = 258, MinLookahead = MaxMatch + MinMatch + 1, MaxDistance = WindowSize - MinLookahead, TooFar = 4096;
    private const int MaxSymbols = (1 << 14) - 1;
    private const int Literals = 256, EndBlock = 256, LiteralCodes = Literals + 1 + 29, DistanceCodes = 30, LengthCodes = 19;

    private static ReadOnlySpan<byte> ExtraLengthBits => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static ReadOnlySpan<byte> ExtraDistanceBits => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static ReadOnlySpan<byte> ExtraRepeatBits => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7];
    private static ReadOnlySpan<byte> LengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    private static readonly byte[] s_lengthCode = new byte[MaxMatch - MinMatch + 1], s_distanceCode = new byte[512];
    private static readonly ushort[] s_baseLength = new ushort[29], s_baseDistance = new ushort[DistanceCodes];
    private static readonly Tree s_literals = new(LiteralCodes + 2), s_distances = new(DistanceCodes);

    [ThreadStatic]
    private static Deflater? s_shared;

    /// <summary>A Huffman tree: codes (frequencies before) and lengths (parents before), as in ct_data.</summary>
    private sealed class Tree(int size)
    {
        public readonly ushort[] Code = new ushort[size], Length = new ushort[size];
        public int MaxCode;
    }

    private readonly int[] _head = new int[HashMask + 1], _previous = new int[WindowSize];
    private readonly uint[] _symbols = new uint[MaxSymbols];
    private readonly Tree _literalTree = new(2 * LiteralCodes + 1), _distanceTree = new(2 * DistanceCodes + 1), _lengthTree = new(2 * LengthCodes + 1);
    private readonly int[] _heap = new int[2 * LiteralCodes + 1];
    private readonly byte[] _depth = new byte[2 * LiteralCodes + 1];
    private int _symbolCount, _heapLength, _heapMax, _written, _bitCount;
    private long _optimalLength, _staticLength;
    private ulong _bits;

    static Deflater()
    {
        int length = 0;
        for (int code = 0; code < 28; code++)
        {
            s_baseLength[code] = (ushort)length;
            for (int n = 0; n < 1 << ExtraLengthBits[code]; n++) s_lengthCode[length++] = (byte)code;
        }
        s_lengthCode[length - 1] = 28;
        s_baseLength[28] = MaxMatch - MinMatch;
        int distance = 0;
        for (int code = 0; code < 16; code++)
        {
            s_baseDistance[code] = (ushort)distance;
            for (int n = 0; n < 1 << ExtraDistanceBits[code]; n++) s_distanceCode[distance++] = (byte)code;
        }
        distance >>= 7;
        for (int code = 16; code < DistanceCodes; code++)
        {
            s_baseDistance[code] = (ushort)(distance << 7);
            for (int n = 0; n < 1 << ExtraDistanceBits[code] - 7; n++) s_distanceCode[256 + distance++] = (byte)code;
        }
        Span<ushort> counts = stackalloc ushort[16];
        for (int n = 0; n < LiteralCodes + 2; n++) counts[s_literals.Length[n] = (ushort)(n is < 144 or >= 280 ? 8 : n < 256 ? 9 : 7)]++;
        Number(s_literals, LiteralCodes + 1, counts);
        for (int n = 0; n < DistanceCodes; n++) (s_distances.Length[n], s_distances.Code[n]) = (5, (ushort)Reverse((uint)n, 5));
    }

    /// <summary>Appends a zlib stream.</summary>
    public static void Compress(ReadOnlySpan<byte> input, int level, PooledBufferWriter output)
        => (s_shared ??= new()).Run(input, Math.Clamp(level, 4, 9), output);

    private static int DistanceCode(int distance) => distance < 256 ? s_distanceCode[distance] : s_distanceCode[256 + (distance >> 7)];

    private void Run(ReadOnlySpan<byte> input, int level, PooledBufferWriter output)
    {
        // The worst case of a block is the fixed tree, with nine bits for a literal.
        long size = input.Length + input.Length / 8L + (input.Length / MaxSymbols + 1) * 8L + 32;
        Span<byte> o = output.GetSpan(CoderSupport.Size(size));
        BinaryPrimitives.WriteUInt16BigEndian(o, level switch { < 6 => 0x785e, 6 => 0x789c, _ => 0x78da });
        (_written, _bits, _bitCount) = (2, 0, 0);
        Array.Clear(_head);
        StartBlock();
        Compress(input, level, o);
        BinaryPrimitives.WriteUInt32BigEndian(o[_written..], Adler32(input));
        output.Advance(_written + 4);
    }

    private static uint Adler32(ReadOnlySpan<byte> s)
    {
        const uint Base = 65521;
        uint a = 1, b = 0;
        while (s.Length > 0)
        {
            ReadOnlySpan<byte> part = s[..Math.Min(s.Length, 5552)];
            foreach (byte v in part) b += a += v;
            (a, b) = (a % Base, b % Base);
            s = s[part.Length..];
        }
        return b << 16 | a;
    }

    // ---- Matches (deflate.c) -----------------------------------------------------------------------------------------

    /// <summary>
    /// deflate_slow(). All input is in memory, but the borders of zlib's window of 64 KB are followed, as no match reaches back
    /// to the first byte of a window or beyond.
    /// </summary>
    private void Compress(ReadOnlySpan<byte> s, int level, Span<byte> o)
    {
        (int good, int lazy, int nice, int chain) = level switch
        {
            4 => (4, 4, 16, 16),
            5 => (8, 16, 32, 32),
            6 => (8, 16, 128, 128),
            7 => (8, 32, 128, 256),
            8 => (32, 128, 258, 1024),
            _ => (32, 258, 258, 4096),
        };
        int[] head = _head, previous = _previous;
        int at = 0, blockStart = 0, window = 0, filled = 0, length = MinMatch - 1, start = 0;
        bool isPending = false;
        while (true)
        {
            if (filled - at < MinLookahead)
            {
                do
                {
                    if (at - window >= WindowSize + MaxDistance) window += WindowSize;
                    if (filled == s.Length) break;
                    filled = (int)Math.Min(s.Length, window + 2L * WindowSize);
                }
                while (filled - at < MinLookahead);
                if (at == s.Length) break;
            }
            int candidate = 0;
            if (s.Length - at >= MinMatch) candidate = Insert(s, at, head, previous);
            int lastLength = length, lastStart = start;
            length = MinMatch - 1;
            if (candidate > window && lastLength < lazy && at - candidate <= MaxDistance)
            {
                length = LongestMatch(s, at, candidate, lastLength, Math.Max(at - MaxDistance, window), lastLength >= good ? chain >> 2 : chain, nice, previous, ref start);
                if (length == MinMatch && at - start > TooFar) length = MinMatch - 1;
            }
            if (lastLength >= MinMatch && length <= lastLength)
            {
                bool isFull = AddMatch(at - 1 - lastStart, lastLength - MinMatch);
                for (int end = at + lastLength - 1; ++at < end;)
                    if (at <= s.Length - MinMatch) Insert(s, at, head, previous);
                isPending = false;
                length = MinMatch - 1;
                if (isFull) blockStart = FlushBlock(s[blockStart..at], blockStart >= window, false, o, at);
            }
            else if (isPending)
            {
                if (AddLiteral(s[at - 1])) blockStart = FlushBlock(s[blockStart..at], blockStart >= window, false, o, at);
                at++;
            }
            else
            {
                isPending = true;
                at++;
            }
        }
        if (isPending) AddLiteral(s[at - 1]);
        FlushBlock(s[blockStart..at], blockStart >= window, true, o, at);
    }

    private static int Insert(ReadOnlySpan<byte> s, int at, int[] head, int[] previous)
    {
        ReadOnlySpan<byte> t = s.Slice(at, 3);
        int hash = (t[0] << 2 * HashShift ^ t[1] << HashShift ^ t[2]) & HashMask, first = head[hash];
        previous[at & WindowMask] = first;
        head[hash] = at;
        return first;
    }

    private static int LongestMatch(ReadOnlySpan<byte> s, int at, int candidate, int best, int limit, int chain, int nice, int[] previous, ref int start)
    {
        ReadOnlySpan<byte> scan = s[at..];
        if (scan.Length > MaxMatch) scan = scan[..MaxMatch];
        if (best >= scan.Length) return scan.Length;
        nice = Math.Min(nice, scan.Length);
        ushort end = BinaryPrimitives.ReadUInt16LittleEndian(scan[(best - 1)..]);
        do
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(s[(candidate + best - 1)..]) != end) continue;
            int length = Common(scan, s.Slice(candidate, scan.Length));
            if (length <= best) continue;
            start = candidate;
            best = length;
            if (length >= nice) break;
            end = BinaryPrimitives.ReadUInt16LittleEndian(scan[(best - 1)..]);
        }
        while ((candidate = previous[candidate & WindowMask]) > limit && --chain != 0);
        return best;
    }

    private static int Common(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = 0;
        while (a.Length >= 8 && b.Length >= 8)
        {
            ulong difference = BinaryPrimitives.ReadUInt64LittleEndian(a) ^ BinaryPrimitives.ReadUInt64LittleEndian(b);
            if (difference != 0) return n + (BitOperations.TrailingZeroCount(difference) >> 3);
            a = a[8..];
            b = b[8..];
            n += 8;
        }
        for (int i = 0; i < a.Length && i < b.Length && a[i] == b[i]; i++) n++;
        return n;
    }

    private bool AddLiteral(byte value)
    {
        _symbols[_symbolCount++] = value;
        _literalTree.Code[value]++;
        return _symbolCount == MaxSymbols;
    }

    private bool AddMatch(int distance, int length)
    {
        _symbols[_symbolCount++] = (uint)(distance << 8 | length);
        _literalTree.Code[s_lengthCode[length] + Literals + 1]++;
        _distanceTree.Code[DistanceCode(distance - 1)]++;
        return _symbolCount == MaxSymbols;
    }

    // ---- Codes (trees.c) ---------------------------------------------------------------------------------------------

    private void StartBlock()
    {
        Cancellation.Check();
        Array.Clear(_literalTree.Code, 0, LiteralCodes);
        Array.Clear(_distanceTree.Code, 0, DistanceCodes);
        Array.Clear(_lengthTree.Code, 0, LengthCodes);
        _literalTree.Code[EndBlock] = 1;
        _optimalLength = _staticLength = 0;
        _symbolCount = 0;
    }

    /// <summary>_tr_flush_block(). Returns where the next block starts.</summary>
    private int FlushBlock(ReadOnlySpan<byte> stored, bool canStore, bool isLast, Span<byte> o, int at)
    {
        Build(_literalTree, s_literals, ExtraLengthBits, Literals + 1, LiteralCodes, 15);
        Build(_distanceTree, s_distances, ExtraDistanceBits, 0, DistanceCodes, 15);
        Repeat(_literalTree, Span<byte>.Empty);
        Repeat(_distanceTree, Span<byte>.Empty);
        Build(_lengthTree, null, ExtraRepeatBits, 0, LengthCodes, 7);
        int last = LengthCodes - 1;
        while (last >= 3 && _lengthTree.Length[LengthOrder[last]] == 0) last--;
        _optimalLength += 3 * (last + 1L) + 14;
        long best = _optimalLength + 10 >> 3, fixedSize = _staticLength + 10 >> 3;
        if (fixedSize <= best) best = fixedSize;
        uint final = isLast ? 1u : 0;
        if (stored.Length + 4 <= best && canStore)
        {
            Send(final, 3, o);
            Align(o);
            BinaryPrimitives.WriteUInt16LittleEndian(o[_written..], (ushort)stored.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(o[(_written + 2)..], (ushort)~stored.Length);
            stored.CopyTo(o[(_written + 4)..]);
            _written += 4 + stored.Length;
        }
        else if (fixedSize == best)
        {
            Send(1 << 1 | final, 3, o);
            SendSymbols(s_literals, s_distances, o);
        }
        else
        {
            Send(2 << 1 | final, 3, o);
            Send((uint)_literalTree.MaxCode - 256, 5, o);
            Send((uint)_distanceTree.MaxCode, 5, o);
            Send((uint)last - 3, 4, o);
            for (int i = 0; i <= last; i++) Send(_lengthTree.Length[LengthOrder[i]], 3, o);
            Repeat(_literalTree, o);
            Repeat(_distanceTree, o);
            SendSymbols(_literalTree, _distanceTree, o);
        }
        StartBlock();
        if (isLast) Align(o);
        return at;
    }

    private bool IsSmaller(ushort[] frequency, int n, int m) => frequency[n] < frequency[m] || frequency[n] == frequency[m] && _depth[n] <= _depth[m];

    private void Sink(ushort[] frequency, int k)
    {
        int[] heap = _heap;
        int v = heap[k];
        for (int j = k << 1; j <= _heapLength; j <<= 1)
        {
            if (j < _heapLength && IsSmaller(frequency, heap[j + 1], heap[j])) j++;
            if (IsSmaller(frequency, v, heap[j])) break;
            heap[k] = heap[j];
            k = j;
        }
        heap[k] = v;
    }

    /// <summary>build_tree() and gen_bitlen().</summary>
    private void Build(Tree tree, Tree? fixedTree, ReadOnlySpan<byte> extra, int extraBase, int count, int maxLength)
    {
        ushort[] frequency = tree.Code, lengths = tree.Length;
        int[] heap = _heap;
        int max = -1;
        (_heapLength, _heapMax) = (0, heap.Length);
        for (int n = 0; n < count; n++)
        {
            if (frequency[n] == 0)
            {
                lengths[n] = 0;
                continue;
            }
            heap[++_heapLength] = max = n;
            _depth[n] = 0;
        }
        while (_heapLength < 2)
        {
            int added = heap[++_heapLength] = max < 2 ? ++max : 0;
            frequency[added] = 1;
            _depth[added] = 0;
            _optimalLength--;
            if (fixedTree is not null) _staticLength -= fixedTree.Length[added];
        }
        tree.MaxCode = max;
        for (int n = _heapLength / 2; n >= 1; n--) Sink(frequency, n);
        int node = count;
        do
        {
            int n = heap[1];
            heap[1] = heap[_heapLength--];
            Sink(frequency, 1);
            int m = heap[1];
            heap[--_heapMax] = n;
            heap[--_heapMax] = m;
            frequency[node] = (ushort)(frequency[n] + frequency[m]);
            _depth[node] = (byte)(Math.Max(_depth[n], _depth[m]) + 1);
            lengths[n] = lengths[m] = (ushort)node;
            heap[1] = node++;
            Sink(frequency, 1);
        }
        while (_heapLength >= 2);
        heap[--_heapMax] = heap[1];

        Span<ushort> counts = stackalloc ushort[16];
        counts.Clear();
        lengths[heap[_heapMax]] = 0;
        int overflow = 0, h = _heapMax + 1;
        for (; h < heap.Length; h++)
        {
            int n = heap[h], bits = lengths[lengths[n]] + 1;
            if (bits > maxLength) (bits, overflow) = (maxLength, overflow + 1);
            lengths[n] = (ushort)bits;
            if (n > max) continue;
            counts[bits]++;
            int more = n >= extraBase ? extra[n - extraBase] : 0;
            _optimalLength += (long)frequency[n] * (bits + more);
            if (fixedTree is not null) _staticLength += (long)frequency[n] * (fixedTree.Length[n] + more);
        }
        if (overflow > 0)
        {
            do
            {
                int bits = maxLength - 1;
                while (counts[bits] == 0) bits--;
                counts[bits]--;
                counts[bits + 1] += 2;
                counts[maxLength]--;
                overflow -= 2;
            }
            while (overflow > 0);
            for (int bits = maxLength; bits != 0; bits--)
                for (int n = counts[bits]; n != 0;)
                {
                    int m = heap[--h];
                    if (m > max) continue;
                    _optimalLength += ((long)bits - lengths[m]) * frequency[m];
                    lengths[m] = (ushort)bits;
                    n--;
                }
        }
        Number(tree, max, counts);
    }

    /// <summary>gen_codes().</summary>
    private static void Number(Tree tree, int max, ReadOnlySpan<ushort> counts)
    {
        Span<ushort> next = stackalloc ushort[16];
        next[0] = 0;
        uint code = 0;
        for (int bits = 1; bits < 16; bits++) next[bits] = (ushort)(code = code + (bits > 1 ? counts[bits - 1] : 0u) << 1);
        for (int n = 0; n <= max; n++)
            if (tree.Length[n] is > 0 and { } length) tree.Code[n] = (ushort)Reverse(next[length]++, length);
    }

    private static uint Reverse(uint code, int length)
    {
        uint v = 0;
        for (int i = 0; i < length; i++, code >>= 1) v = v << 1 | code & 1;
        return v;
    }

    /// <summary>scan_tree() without output, which counts, and send_tree().</summary>
    private void Repeat(Tree tree, Span<byte> o)
    {
        ushort[] lengths = tree.Length;
        int previous = -1, next = lengths[0], count = 0;
        (int most, int least) = next == 0 ? (138, 3) : (7, 4);
        if (o.IsEmpty) lengths[tree.MaxCode + 1] = 0xffff;
        for (int n = 0; n <= tree.MaxCode; n++)
        {
            int current = next;
            next = lengths[n + 1];
            if (++count < most && current == next) continue;
            if (count < least) for (; count > 0; count--) Put(current, 0, 0, o);
            else if (current != 0)
            {
                if (current != previous)
                {
                    Put(current, 0, 0, o);
                    count--;
                }
                Put(16, count - 3, 2, o);
            }
            else if (count <= 10) Put(17, count - 3, 3, o);
            else Put(18, count - 11, 7, o);
            (count, previous) = (0, current);
            (most, least) = next == 0 ? (138, 3) : current == next ? (6, 3) : (7, 4);
        }

        void Put(int code, int extra, int bits, Span<byte> o)
        {
            if (o.IsEmpty) _lengthTree.Code[code]++;
            else Send((uint)(extra << _lengthTree.Length[code] | _lengthTree.Code[code]), _lengthTree.Length[code] + bits, o);
        }
    }

    private void SendSymbols(Tree literals, Tree distances, Span<byte> o)
    {
        ushort[] codes = literals.Code, lengths = literals.Length;
        foreach (uint symbol in _symbols.AsSpan(0, _symbolCount))
        {
            int value = (int)(symbol & 255), distance = (int)(symbol >> 8) - 1;
            if (distance < 0)
            {
                Send(codes[value], lengths[value], o);
                continue;
            }
            int code = s_lengthCode[value], n = lengths[code + Literals + 1];
            Send(codes[code + Literals + 1] | (uint)(value - s_baseLength[code]) << n, n + ExtraLengthBits[code], o);
            code = DistanceCode(distance);
            n = distances.Length[code];
            Send(distances.Code[code] | (uint)(distance - s_baseDistance[code]) << n, n + ExtraDistanceBits[code], o);
        }
        Send(codes[EndBlock], lengths[EndBlock], o);
    }

    private void Send(uint value, int bits, Span<byte> o)
    {
        _bits |= (ulong)value << _bitCount;
        _bitCount += bits;
        if (_bitCount < 32) return;
        BinaryPrimitives.WriteUInt32LittleEndian(o[_written..], (uint)_bits);
        _written += 4;
        _bits >>= 32;
        _bitCount -= 32;
    }

    private void Align(Span<byte> o)
    {
        for (; _bitCount > 0; _bitCount -= 8, _bits >>= 8) o[_written++] = (byte)_bits;
        (_bitCount, _bits) = (0, 0);
    }
}
