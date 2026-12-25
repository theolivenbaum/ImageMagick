// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.JpegXl;

/// <summary>How numbers are split into an entropy coded token and raw bits (HybridUintConfig).</summary>
internal readonly struct JxlUintConfig(int splitExponent, int msb, int lsb)
{
    internal readonly byte SplitExponent = (byte)splitExponent, Msb = (byte)msb, Lsb = (byte)lsb;
    internal readonly uint SplitToken = 1u << splitExponent;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint Read(uint token, ref JxlBitReader br) => token < SplitToken ? token : ReadLarge(token, ref br);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadLarge(uint token, ref JxlBitReader br)
    {
        int inToken = Msb + Lsb;
        int bits = (int)((uint)(SplitExponent - inToken) + (token - SplitToken >> inToken)) & 31;
        uint low = token & (1u << Lsb) - 1;
        token >>= Lsb;
        ulong high = 1u << Msb | token & (1u << Msb) - 1;
        uint extra = br.Peek(bits);
        br.Consume(bits);
        return (uint)((high << bits | extra) << Lsb) | low;
    }

    internal void Encode(uint value, out uint token, out int bitCount, out uint bits)
    {
        if (value < SplitToken)
        {
            (token, bitCount, bits) = (value, 0, 0);
            return;
        }
        int n = BitOperations.Log2(value);
        uint m = value - (1u << n);
        token = SplitToken + (uint)(n - SplitExponent << Msb + Lsb) + (m >> n - Msb << Lsb) + (m & (1u << Lsb) - 1);
        bitCount = n - Msb - Lsb;
        bits = (uint)(value >> Lsb & (1ul << bitCount) - 1);
    }

    internal static JxlUintConfig Decode(int logAlphabetSize, ref JxlBitReader br)
    {
        int split = (int)br.Read(CeilLog2(logAlphabetSize + 1)), msb = 0, lsb = 0;
        if (split != logAlphabetSize)
        {
            msb = (int)br.Read(CeilLog2(split + 1));
            if (msb > split) throw CoderSupport.Corrupt("integer coding");
            lsb = (int)br.Read(CeilLog2(split - msb + 1));
        }
        if (lsb + msb > split || split > 31) throw CoderSupport.Corrupt("integer coding");
        return new JxlUintConfig(split, msb, lsb);
    }

    internal static int CeilLog2(int v) => v <= 1 ? 0 : BitOperations.Log2((uint)(v - 1)) + 1;
}

/// <summary>The histograms of one entropy coded stream (ANSCode), and its context map.</summary>
internal sealed class JxlHistograms
{
    internal const int LogTableSize = 12, TableSize = 1 << LogTableSize;
    internal const uint Signature = 0x13;
    internal const int HuffmanBits = 8;
    internal const int MaxPrefixBits = 15;
    private const int MaxClusters = 256;

    internal byte[] ContextMap = [];
    internal bool UsesPrefixCodes, UsesLz77;
    internal int LogAlphabetSize;
    internal JxlUintConfig[] Configs = [];
    /// <summary>cutoff | right value &lt;&lt; 8 | freq0 &lt;&lt; 16 | offsets1 &lt;&lt; 32 | (freq0 ^ freq1) &lt;&lt; 48, per histogram.</summary>
    internal ulong[] Alias = [];
    /// <summary>Prefix code tables: bits | value &lt;&lt; 8, and where the table of each histogram begins.</summary>
    internal uint[] Huffman = [];
    internal int[] HuffmanStart = [];
    internal uint MinSymbol, MinLength;
    internal JxlUintConfig LengthConfig;
    internal int DistanceContext;

    internal static JxlHistograms Decode(ref JxlBitReader br, int contexts, bool allowLz77 = true)
    {
        JxlHistograms h = new();
        h.UsesLz77 = br.Bool();
        if (h.UsesLz77)
        {
            h.MinSymbol = br.U32(224, 0, 512, 0, 4096, 0, 8, 15);
            h.MinLength = br.U32(3, 0, 4, 0, 5, 2, 9, 8);
            h.LengthConfig = JxlUintConfig.Decode(8, ref br);
            contexts++;
            if (!allowLz77) throw CoderSupport.Corrupt("unexpected LZ77");
        }
        h.ContextMap = new byte[contexts];
        int count = contexts > 1 ? DecodeContextMap(ref br, h.ContextMap) : 1;
        h.DistanceContext = h.ContextMap[^1];
        h.UsesPrefixCodes = br.Bool();
        h.LogAlphabetSize = h.UsesPrefixCodes ? MaxPrefixBits : (int)br.Read(2) + 5;
        h.Configs = new JxlUintConfig[count];
        for (int i = 0; i < count; i++) h.Configs[i] = JxlUintConfig.Decode(h.LogAlphabetSize, ref br);
        if (h.UsesPrefixCodes) h.DecodePrefixCodes(ref br, count);
        else h.DecodeAnsTables(ref br, count);
        br.Check();
        return h;
    }

    internal static int DecodeContextMap(ref JxlBitReader br, Span<byte> map)
    {
        if (br.Bool())
        {
            int bits = (int)br.Read(2);
            if (bits != 0) foreach (ref byte b in map) b = (byte)br.Read(bits);
        }
        else
        {
            bool moveToFront = br.Bool();
            JxlHistograms code = Decode(ref br, 1, map.Length > 2);
            JxlSymbolReader reader = new(code, ref br);
            foreach (ref byte b in map)
            {
                uint v = reader.Read(0, ref br);
                if (v >= MaxClusters) throw CoderSupport.Corrupt("context map");
                b = (byte)v;
            }
            reader.Finish();
            if (moveToFront)
            {
                Span<byte> order = stackalloc byte[256];
                for (int i = 0; i < 256; i++) order[i] = (byte)i;
                foreach (ref byte b in map)
                {
                    int index = b;
                    b = order[index];
                    order[..index].CopyTo(order[1..]);
                    order[0] = b;
                }
            }
        }
        br.Check();
        Span<bool> found = stackalloc bool[MaxClusters];
        found.Clear();
        int max = 0;
        foreach (byte b in map)
        {
            found[b] = true;
            max = Math.Max(max, b);
        }
        if (found[..(max + 1)].Contains(false)) throw CoderSupport.Corrupt("incomplete context map");
        return max + 1;
    }

    // ---- ANS ----

    private static int ReadVarLen8(ref JxlBitReader br)
    {
        if (!br.Bool()) return 0;
        int bits = (int)br.Read(3);
        return bits == 0 ? 1 : (int)br.Read(bits) + (1 << bits);
    }

    private static int ReadVarLen16(ref JxlBitReader br)
    {
        if (!br.Bool()) return 0;
        int bits = (int)br.Read(4);
        return bits == 0 ? 1 : (int)br.Read(bits) + (1 << bits);
    }

    private void DecodeAnsTables(ref JxlBitReader br, int count)
    {
        int size = 1 << LogAlphabetSize;
        Alias = new ulong[count << LogAlphabetSize];
        Span<int> counts = stackalloc int[264];
        for (int c = 0; c < count; c++)
        {
            counts.Clear();
            int length = ReadHistogram(ref br, counts);
            if (length > size) throw CoderSupport.Corrupt("alphabet size");
            br.Check();
            BuildAliasTable(counts[..size], Alias.AsSpan(c << LogAlphabetSize, size), LogAlphabetSize);
        }
    }

    /// <summary>Pairs of (length, value) for all 7-bit prefixes of the code for logarithms of counts.</summary>
    private static ReadOnlySpan<byte> LogCountCode =>
    [
        3, 10, 0, 0, 3, 7, 4, 3, 3, 6, 3, 8, 3, 9, 4, 5, 3, 10, 4, 4, 3, 7, 4, 1, 3, 6, 3, 8, 3, 9, 4, 2,
    ];

    /// <summary>Returns the number of counts.</summary>
    private static int ReadHistogram(ref JxlBitReader br, scoped Span<int> counts)
    {
        if (br.Bool())
        {
            bool two = br.Bool();
            int a = ReadVarLen8(ref br);
            if (!two)
            {
                counts[a] = TableSize;
                return a + 1;
            }
            int b = ReadVarLen8(ref br);
            if (a == b) throw CoderSupport.Corrupt("histogram");
            counts[a] = (int)br.Read(LogTableSize);
            counts[b] = TableSize - counts[a];
            return Math.Max(a, b) + 1;
        }
        if (br.Bool())
        {
            int n = ReadVarLen8(ref br) + 1;
            int each = TableSize / n, rest = TableSize % n;
            for (int i = 0; i < n; i++) counts[i] = each + (i < rest ? 1 : 0);
            return n;
        }
        int log = 0;
        while (log < 3 && br.Bool()) log++;
        int shift = (int)(br.Read(log) | 1u << log) - 1;
        if (shift > LogTableSize + 1) throw CoderSupport.Corrupt("histogram");
        int length = ReadVarLen8(ref br) + 3;
        Span<int> logs = stackalloc int[264], same = stackalloc int[264];
        logs.Clear();
        same.Clear();
        int omitLog = -1, omit = -1;
        for (int i = 0; i < length; i++)
        {
            br.Refill();
            uint index = br.Peek(7);
            (int bits, int value) = (index & 15) != 1 ? (LogCountCode[(int)(index & 15) * 2], LogCountCode[(int)(index & 15) * 2 + 1])
                : (index >> 4) switch { 0 => (7, 12), 2 => (6, 11), 4 => (7, 13), 6 => (6, 11), _ => (5, 0) };
            br.Consume(bits);
            logs[i] = value;
            if (value == LogTableSize + 1)
            {
                int run = ReadVarLen8(ref br);
                same[i] = run + 5;
                i += run + 3;
                continue;
            }
            if (value > omitLog) (omitLog, omit) = (value, i);
        }
        if (omit < 0) throw CoderSupport.Corrupt("histogram");
        int previous = 0, repeats = 0, total = 0;
        for (int i = 0; i < length; i++)
        {
            if (same[i] != 0)
            {
                repeats = same[i] - 1;
                previous = i > 0 ? counts[i - 1] : 0;
            }
            if (repeats > 0)
            {
                counts[i] = previous;
                repeats--;
            }
            else
            {
                int code = logs[i];
                if (i == omit || code == 0) continue;
                if (code == 1) counts[i] = 1;
                else
                {
                    int bits = PopulationPrecision(code - 1, shift);
                    counts[i] = (1 << code - 1) + (int)(br.Read(bits) << code - 1 - bits);
                }
            }
            total += counts[i];
        }
        counts[omit] = TableSize - total;
        if (counts[omit] <= 0) throw CoderSupport.Corrupt("histogram");
        return length;
    }

    internal static int PopulationPrecision(int logCount, int shift)
        => Math.Max(0, Math.Min(logCount, shift - (LogTableSize - logCount >> 1)));

    internal static void BuildAliasTable(ReadOnlySpan<int> counts, Span<ulong> table, int logAlphabetSize)
    {
        int size = 1 << logAlphabetSize, entry = TableSize >> logAlphabetSize;
        for (int s = 0; s < size; s++)
        {
            if (counts[s] != TableSize) continue;
            for (int i = 0; i < size; i++) table[i] = Pack(0, s, 0, entry * i, TableSize);
            return;
        }
        Span<int> under = stackalloc int[256], over = stackalloc int[256], cutoffs = stackalloc int[256];
        Span<int> right = stackalloc int[256], offsets = stackalloc int[256];
        int unders = 0, overs = 0;
        for (int i = 0; i < size; i++)
        {
            cutoffs[i] = counts[i];
            (right[i], offsets[i]) = (0, 0);
            if (cutoffs[i] > entry) over[overs++] = i;
            else if (cutoffs[i] < entry) under[unders++] = i;
        }
        while (overs > 0)
        {
            int o = over[--overs], u = under[--unders];
            cutoffs[o] -= entry - cutoffs[u];
            right[u] = o;
            offsets[u] = cutoffs[o];
            if (cutoffs[o] < entry) under[unders++] = o;
            else if (cutoffs[o] > entry) over[overs++] = o;
        }
        for (int i = 0; i < size; i++)
        {
            if (cutoffs[i] == entry) (right[i], offsets[i], cutoffs[i]) = (i, 0, 0);
            else offsets[i] -= cutoffs[i];
            table[i] = Pack(cutoffs[i], right[i], counts[i], offsets[i], counts[right[i]] ^ counts[i]);
        }

        static ulong Pack(int cutoff, int right, int freq0, int offsets1, int freqs)
            => (byte)cutoff | (ulong)(byte)right << 8 | (ulong)(ushort)freq0 << 16 | (ulong)(ushort)offsets1 << 32 | (ulong)(ushort)freqs << 48;
    }

    // ---- Prefix codes ----

    private void DecodePrefixCodes(ref JxlBitReader br, int count)
    {
        int[] sizes = new int[count];
        foreach (ref int s in sizes.AsSpan())
        {
            s = ReadVarLen16(ref br) + 1;
            if (s > 1 << MaxPrefixBits) throw CoderSupport.Corrupt("alphabet size");
        }
        br.Check();
        HuffmanStart = new int[count];
        ArrayBufferWriter<uint> tables = new();
        for (int c = 0; c < count; c++)
        {
            HuffmanStart[c] = tables.WrittenCount;
            if (sizes[c] == 1)
            {
                tables.GetSpan(1 << HuffmanBits)[..(1 << HuffmanBits)].Clear();
                tables.Advance(1 << HuffmanBits);
            }
            else ReadPrefixCode(ref br, sizes[c], tables);
            br.Check();
        }
        Huffman = tables.WrittenSpan.ToArray();
    }

    private static uint Code(int bits, int value) => (uint)bits | (uint)value << 8;

    private static ReadOnlySpan<byte> CodeLengthOrder => [1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    /// <summary>Pairs of (length, value).</summary>
    private static ReadOnlySpan<byte> CodeLengthCode => [2, 0, 2, 4, 2, 3, 3, 2, 2, 0, 2, 4, 2, 3, 4, 1, 2, 0, 2, 4, 2, 3, 3, 2, 2, 0, 2, 4, 2, 3, 4, 5];

    private static void ReadPrefixCode(ref JxlBitReader br, int alphabet, ArrayBufferWriter<uint> tables)
    {
        int skip = (int)br.Read(2);
        if (skip == 1)
        {
            Span<uint> table = tables.GetSpan(1 << HuffmanBits)[..(1 << HuffmanBits)];
            ReadSimpleCode(ref br, alphabet, table);
            tables.Advance(1 << HuffmanBits);
            return;
        }
        Span<byte> codeLengths = stackalloc byte[18];
        codeLengths.Clear();
        int space = 32, codes = 0;
        for (int i = skip; i < 18 && space > 0; i++)
        {
            br.Refill();
            int p = (int)br.Peek(4) * 2;
            br.Consume(CodeLengthCode[p]);
            byte v = CodeLengthCode[p + 1];
            codeLengths[CodeLengthOrder[i]] = v;
            if (v == 0) continue;
            space -= 32 >> v;
            codes++;
        }
        if (codes != 1 && space != 0) throw CoderSupport.Corrupt("prefix code");
        byte[] lengths = ArrayPool<byte>.Shared.Rent(alphabet);
        try
        {
            ReadCodeLengths(ref br, codeLengths, lengths.AsSpan(0, alphabet));
            int size = BuildTable(tables.GetSpan(alphabet + 376), HuffmanBits, lengths.AsSpan(0, alphabet));
            if (size == 0) throw CoderSupport.Corrupt("prefix code");
            tables.Advance(size);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(lengths);
        }
    }

    private static void ReadCodeLengths(ref JxlBitReader br, scoped ReadOnlySpan<byte> codeLengths, scoped Span<byte> lengths)
    {
        Span<uint> table = stackalloc uint[32];
        BuildTable(table, 5, codeLengths);
        lengths.Clear();
        int symbol = 0, repeat = 0, space = 32768;
        byte previous = 8, repeated = 0;
        while (symbol < lengths.Length && space > 0)
        {
            br.Refill();
            uint p = table[(int)br.Peek(5)];
            br.Consume((byte)p);
            int length = (int)(p >> 8);
            if (length < 16)
            {
                repeat = 0;
                lengths[symbol++] = (byte)length;
                if (length == 0) continue;
                previous = (byte)length;
                space -= 32768 >> length;
                continue;
            }
            int extra = length - 14;
            byte value = length == 16 ? previous : (byte)0;
            if (repeated != value) (repeat, repeated) = (0, value);
            int old = repeat;
            if (repeat > 0) repeat = repeat - 2 << extra;
            repeat += (int)br.Read(extra) + 3;
            int delta = repeat - old;
            if (symbol + delta > lengths.Length) throw CoderSupport.Corrupt("prefix code");
            lengths.Slice(symbol, delta).Fill(repeated);
            symbol += delta;
            if (repeated != 0) space -= delta << 15 - repeated;
        }
        if (space != 0) throw CoderSupport.Corrupt("prefix code");
    }

    private static void ReadSimpleCode(ref JxlBitReader br, int alphabet, Span<uint> table)
    {
        int bits = alphabet > 1 ? BitOperations.Log2((uint)alphabet - 1) + 1 : 0;
        int count = (int)br.Read(2) + 1;
        Span<int> s = stackalloc int[4];
        for (int i = 0; i < count; i++)
        {
            s[i] = (int)br.Read(bits);
            if (s[i] >= alphabet || s[..i].Contains(s[i])) throw CoderSupport.Corrupt("prefix code");
        }
        if (count == 4) count += (int)br.Read(1);
        int size;
        switch (count)
        {
            case 1:
                table[0] = Code(0, s[0]);
                size = 1;
                break;
            case 2:
                s[..2].Sort();
                (table[0], table[1]) = (Code(1, s[0]), Code(1, s[1]));
                size = 2;
                break;
            case 3:
                s[1..3].Sort();
                (table[0], table[1], table[2], table[3]) = (Code(1, s[0]), Code(2, s[1]), Code(1, s[0]), Code(2, s[2]));
                size = 4;
                break;
            case 4:
                s.Sort();
                (table[0], table[1], table[2], table[3]) = (Code(2, s[0]), Code(2, s[2]), Code(2, s[1]), Code(2, s[3]));
                size = 4;
                break;
            default:
                s[2..].Sort();
                table[0] = table[2] = table[4] = table[6] = Code(1, s[0]);
                table[1] = table[5] = Code(2, s[1]);
                (table[3], table[7]) = (Code(3, s[2]), Code(3, s[3]));
                size = 8;
                break;
        }
        for (; size < table.Length; size *= 2) table[..size].CopyTo(table[size..]);
    }

    /// <summary>Tables of two levels. Returns their size.</summary>
    private static int BuildTable(Span<uint> root, int rootBits, ReadOnlySpan<byte> lengths)
    {
        Span<int> count = stackalloc int[MaxPrefixBits + 1], offset = stackalloc int[MaxPrefixBits + 1];
        count.Clear();
        foreach (byte l in lengths) count[l]++;
        int sum = 0, maxLength = 1;
        for (int len = 1; len <= MaxPrefixBits; len++)
        {
            offset[len] = sum;
            if (count[len] == 0) continue;
            sum += count[len];
            maxLength = len;
        }
        ushort[] sorted = ArrayPool<ushort>.Shared.Rent(lengths.Length + 1);
        try
        {
            sorted[0] = 0;
            for (int s = 0; s < lengths.Length; s++) if (lengths[s] != 0) sorted[offset[lengths[s]]++] = (ushort)s;
            int total = 1 << rootBits;
            if (sum == 1)
            {
                root[..total].Fill(Code(0, sorted[0]));
                return total;
            }
            int tableBits = Math.Min(rootBits, maxLength), tableSize = 1 << tableBits;
            int key = 0, symbol = 0, step = 2;
            for (int bits = 1; bits <= tableBits; bits++, step <<= 1)
            {
                for (; count[bits] != 0; count[bits]--)
                {
                    Replicate(root, key, step, tableSize, Code(bits, sorted[symbol++]));
                    key = NextKey(key, bits);
                }
            }
            for (; tableSize != total; tableSize <<= 1) root[..tableSize].CopyTo(root[tableSize..]);
            int mask = total - 1, low = -1, table = 0;
            step = 2;
            for (int len = rootBits + 1; len <= maxLength; len++, step <<= 1)
            {
                for (; count[len] != 0; count[len]--)
                {
                    if ((key & mask) != low)
                    {
                        table += tableSize;
                        int left = 1 << len - rootBits, end = len;
                        for (; end < MaxPrefixBits && left > count[end]; end++) left = left - count[end] << 1;
                        tableBits = end - rootBits;
                        tableSize = 1 << tableBits;
                        total += tableSize;
                        if (total > root.Length) throw CoderSupport.Corrupt("prefix code");
                        low = key & mask;
                        root[low] = Code(tableBits + rootBits, table - low);
                    }
                    Replicate(root, table + (key >> rootBits), step, tableSize, Code(len - rootBits, sorted[symbol++]));
                    key = NextKey(key, len);
                }
            }
            return total;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(sorted);
        }

        static int NextKey(int key, int len)
        {
            int step = 1 << len - 1;
            while ((key & step) != 0) step >>= 1;
            return (key & step - 1) + step;
        }

        static void Replicate(Span<uint> table, int start, int step, int end, uint code)
        {
            do
            {
                end -= step;
                table[start + end] = code;
            }
            while (end > 0);
        }
    }
}

/// <summary>Decodes the numbers of one entropy coded stream (ANSSymbolReader).</summary>
internal ref struct JxlSymbolReader
{
    private const int MaxWindow = 1 << 20;

    private readonly ReadOnlySpan<ulong> _alias;
    private readonly ReadOnlySpan<uint> _huffman;
    private readonly ReadOnlySpan<int> _huffmanStart;
    private readonly ReadOnlySpan<JxlUintConfig> _configs;
    private readonly ReadOnlySpan<byte> _map;
    private readonly bool _prefix, _lz77;
    private readonly int _logAlphabet, _logEntry;
    private readonly uint _entryMask;
    private uint _state;

    private readonly JxlHistograms _code;
    private readonly int _distanceMultiplier;
    private uint[] _window = [];
    private uint _decoded, _toCopy, _copyFrom;

    internal JxlSymbolReader(JxlHistograms code, scoped ref JxlBitReader br, int distanceMultiplier = 0)
    {
        _code = code;
        _alias = code.Alias;
        _huffman = code.Huffman;
        _huffmanStart = code.HuffmanStart;
        _configs = code.Configs;
        _map = code.ContextMap;
        _prefix = code.UsesPrefixCodes;
        _lz77 = code.UsesLz77;
        _logAlphabet = code.LogAlphabetSize;
        _logEntry = JxlHistograms.LogTableSize - _logAlphabet;
        _entryMask = _prefix ? 0 : (1u << _logEntry) - 1;
        _state = _prefix ? JxlHistograms.Signature << 16 : br.Read(32);
        _distanceMultiplier = distanceMultiplier;
        if (_lz77) _window = ArrayPool<uint>.Shared.Rent(4096);
    }

    internal readonly ReadOnlySpan<byte> ContextMap => _map;
    internal readonly bool UsesLz77 => _lz77;

    /// <summary>Checks the final state, and returns pooled memory.</summary>
    internal void Finish()
    {
        Dispose();
        if (_state != JxlHistograms.Signature << 16) throw CoderSupport.Corrupt("entropy coder checksum");
    }

    internal void Dispose()
    {
        if (_window.Length > 0) ArrayPool<uint>.Shared.Return(_window);
        _window = [];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadToken(int histogram, ref JxlBitReader br)
    {
        if (_prefix) return ReadPrefix(histogram, ref br);
        uint low = _state & JxlHistograms.TableSize - 1;
        uint i = low >> _logEntry, pos = low & _entryMask;
        ulong entry = _alias[(histogram << _logAlphabet) + (int)i];
        bool greater = pos >= (byte)entry;
        ulong conditional = greater ? entry : 0;
        uint value = greater ? (byte)(entry >> 8) : i;
        uint frequency = (uint)(entry >> 16) & 0xFFFF ^ (uint)(conditional >> 48);
        uint state = frequency * (_state >> JxlHistograms.LogTableSize) + ((uint)(conditional >> 32) & 0xFFFF) + pos;
        if (state < 1u << 16)
        {
            state = state << 16 | br.Peek(16);
            br.Consume(16);
        }
        _state = state;
        return value;
    }

    private readonly uint ReadPrefix(int histogram, ref JxlBitReader br)
    {
        int at = _huffmanStart[histogram] + (int)br.Peek(JxlHistograms.HuffmanBits);
        uint e = _huffman[at];
        int bits = (byte)e;
        if (bits > JxlHistograms.HuffmanBits)
        {
            br.Consume(JxlHistograms.HuffmanBits);
            e = _huffman[at + (int)(e >> 8) + (int)br.Peek(bits - JxlHistograms.HuffmanBits)];
            bits = (byte)e;
        }
        br.Consume(bits);
        return e >> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint Read(int context, ref JxlBitReader br) => ReadClustered(_map[context], ref br);

    /// <summary>Reads a number by histogram instead of by context.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint ReadClustered(int histogram, ref JxlBitReader br)
    {
        if (_lz77) return ReadLz77(histogram, ref br);
        br.Refill();
        uint token = ReadToken(histogram, ref br);
        return _configs[histogram].Read(token, ref br);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint ReadLz77(int histogram, ref JxlBitReader br)
    {
        if (_toCopy == 0)
        {
            br.Refill();
            uint token = ReadToken(histogram, ref br);
            if (token < _code.MinSymbol)
            {
                uint value = _configs[histogram].Read(token, ref br);
                Append(value);
                return value;
            }
            _toCopy = _code.LengthConfig.Read(token - _code.MinSymbol, ref br) + _code.MinLength;
            br.Refill();
            int context = _code.DistanceContext;
            token = ReadToken(context, ref br);
            uint distance = _configs[context].Read(token, ref br);
            if (_distanceMultiplier == 0) distance++;
            else if (distance < 120) distance = (uint)Math.Max(1, (long)SpecialDistances[(int)distance * 2] + (long)_distanceMultiplier * SpecialDistances[(int)distance * 2 + 1]);
            else distance -= 119;
            distance = Math.Min(Math.Min(distance, _decoded), MaxWindow);
            _copyFrom = _decoded - distance;
            if (distance == 0)
            {
                // Nothing to copy from: zeros.
                _copyFrom = uint.MaxValue;
                _window[^1] = 0;
            }
            if (_toCopy < _code.MinLength)
            {
                // The length overflowed.
                return 0;
            }
        }
        _toCopy--;
        uint result = _window[(int)(_copyFrom++ & (uint)_window.Length - 1)];
        Append(result);
        return result;
    }

    private void Append(uint value)
    {
        if (_decoded == _window.Length && _window.Length < MaxWindow)
        {
            uint[] larger = ArrayPool<uint>.Shared.Rent(_window.Length * 4);
            _window.CopyTo(larger, 0);
            ArrayPool<uint>.Shared.Return(_window);
            _window = larger;
        }
        _window[(int)(_decoded++ & (uint)_window.Length - 1)] = value;
    }

    /// <summary>
    /// Whether the next <paramref name="count"/> numbers of a histogram are all the same and take no bits. They are then
    /// skipped.
    /// </summary>
    internal bool TryReadConstant(int histogram, out uint value, int count)
    {
        value = 0;
        if (_prefix || _lz77 && _toCopy > 0) return false;
        ulong entry = _alias[histogram << _logAlphabet];
        // A histogram of one symbol has cutoffs of 0 and a frequency of the whole table.
        if ((byte)entry != 0 || (uint)(entry >> 48) != JxlHistograms.TableSize) return false;
        value = (byte)(entry >> 8);
        if (value >= _configs[histogram].SplitToken || _lz77 && value >= _code.MinSymbol) return false;
        if (_lz77) for (int i = 0; i < count; i++) Append(value);
        return true;
    }

    /// <summary>Pairs of (dx, dy) in the order of their codes.</summary>
    internal static ReadOnlySpan<sbyte> SpecialDistances =>
    [
        0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3,
        3, 1, -3, 1, 2, 3, -2, 3, 3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4,
        4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0, 1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2,
        4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1, 2, 6, -2, 6, 6, 2, -6, 2,
        4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
        4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5,
        8, 0, 4, 7, -4, 7, 7, 4, -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7,
        -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
    ];
}
