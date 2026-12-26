using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Bzip2;

/// <summary>
/// Compresses rows as libbzip2 does when it is flushed after each of them: every row is a block of its own (or several), which
/// makes them independent. The streams are the same to the last bit.
/// </summary>
internal static class Bzip2Encoder
{
    /// <summary>The blocks of a row, not yet aligned to bytes.</summary>
    private struct Row
    {
        public long Bits;
        public int Blocks, LastCode;
        public uint Checksum;
    }

    private const int LittleCost = 0, GreatCost = 15, MaxLength = 17;

    /// <summary>Writes the pieces, each with its length in front.</summary>
    /// <param name="data">Rows of <paramref name="rowBytes"/> bytes.</param>
    /// <param name="level">Block size in units of 100000 bytes.</param>
    public static void Compress(ReadOnlyMemory<byte> data, int rowBytes, int level, IBufferWriter<byte> output)
    {
        int count = data.Length / rowBytes;
        // Some rows at a time, so that the memory for the worst case stays small.
        int room = Block.MaxBytes(rowBytes, level), batch = (int)Math.Min(Math.Max((8L << 20) / room, 4 * RowParallel.MaxThreads), count);
        batch = Math.Min(batch, Math.Max(1, Array.MaxLength / room));
        Row[] rows = new Row[batch];
        byte[] packed = ArrayPool<byte>.Shared.Rent(batch * room);
        try
        {
            // Bits that do not fill a byte yet, at the top.
            ulong pending = 0;
            int live = 0;
            uint checksum = 0;
            for (int y = 0; y < count; y++)
            {
                if (y % batch == 0)
                {
                    int begin = y;
                    RowParallel.ForRange(Math.Min(batch, count - y), rowBytes * 200L, (from, to) =>
                    {
                        using Block block = new(level, rowBytes);
                        for (int i = from; i < to; i++)
                        {
                            Cancellation.Check();
                            rows[i] = block.Compress(data.Span.Slice((begin + i) * rowBytes, rowBytes), packed.AsSpan(i * room, room));
                        }
                    });
                }
                ref Row row = ref rows[y % batch];
                checksum = uint.RotateLeft(checksum, row.Blocks) ^ row.Checksum;
                // The original's bit writer holds the last code it was given back.
                long header = y == 0 ? 32 : 0, whole = (live + header + row.Bits - row.LastCode) / 8;
                Span<byte> t = output.GetSpan(CoderSupport.Size(whole + 4));
                BinaryPrimitives.WriteInt32BigEndian(t, (int)whole);
                Span<byte> body = t.Slice(4, (int)whole);
                if (header != 0)
                {
                    pending = 0x425a6830ul + (uint)level << 32;
                    live = 32;
                }
                for (; live >= 8 && !body.IsEmpty; body = body[1..], live -= 8, pending <<= 8) body[0] = (byte)(pending >> 56);
                ReadOnlySpan<byte> s = packed.AsSpan(y % batch * room, (int)((row.Bits + 7) / 8));
                while (body.Length >= 8 && s.Length > 8)
                {
                    ulong v = BinaryPrimitives.ReadUInt64BigEndian(s);
                    BinaryPrimitives.WriteUInt64BigEndian(body, pending | v >> live);
                    pending = live == 0 ? 0 : v << 64 - live;
                    s = s[8..];
                    body = body[8..];
                }
                long bits = row.Bits - 8L * ((row.Bits + 7) / 8 - s.Length);
                foreach (byte b in s)
                {
                    int n = (int)Math.Min(8, bits);
                    pending |= (ulong)(b >> 8 - n) << 64 - live - n;
                    live += n;
                    bits -= n;
                    for (; live >= 8 && !body.IsEmpty; body = body[1..], live -= 8, pending <<= 8) body[0] = (byte)(pending >> 56);
                }
                output.Advance((int)whole + 4);
            }
            Span<byte> end = stackalloc byte[24];
            end.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(end[4..], pending);
            // At most 24 bits are left, and the end takes 80.
            BitWriter tail = new(end[4..]);
            tail.Resume(live);
            tail.Write(24, (uint)(Bzip2Format.EndMagic >> 24));
            tail.Write(24, (uint)(Bzip2Format.EndMagic & 0xffffff));
            tail.Write(16, checksum >> 16);
            tail.Write(16, checksum & 0xffff);
            int length = (int)((tail.Finish() + 7) / 8);
            BinaryPrimitives.WriteInt32BigEndian(end, length);
            output.Write(end[..(length + 4)]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packed);
        }
    }

    /// <summary>Most significant bit first.</summary>
    private ref struct BitWriter(Span<byte> target)
    {
        private readonly Span<byte> _target = target;
        private ulong _buffer;
        private int _live, _at;

        public readonly long Position => 8L * _at + _live;

        /// <summary>Goes on after bits that are there already.</summary>
        public void Resume(int position)
        {
            _at = position / 8;
            _live = position % 8;
            _buffer = _live == 0 ? 0 : (ulong)(_target[_at] >> 8 - _live);
        }

        /// <param name="n">At most 32.</param>
        public void Write(int n, uint v)
        {
            _buffer = _buffer << n | v;
            _live += n;
            if (_live < 32) return;
            _live -= 32;
            BinaryPrimitives.WriteUInt32BigEndian(_target[_at..], (uint)(_buffer >> _live));
            _at += 4;
        }

        public long Finish()
        {
            long bits = Position;
            for (int left = _live; left > 0; left -= 8) _target[_at++] = left >= 8 ? (byte)(_buffer >> left - 8) : (byte)(_buffer << 8 - left);
            return bits;
        }
    }

    /// <summary>The working memory of one thread.</summary>
    private sealed class Block : IDisposable
    {
        private readonly int _level, _limit, _capacity;
        private readonly byte[] _data, _last;
        private readonly ushort[] _symbols;
        private readonly byte[] _selectors, _selectorRanks;
        private readonly bool[] _used = new bool[256];
        private readonly int[] _frequencies = new int[Bzip2Format.MaxAlphabet];
        private readonly byte[] _lengths = new byte[Bzip2Format.MaxGroups * Bzip2Format.MaxAlphabet];
        private readonly int[] _codes = new int[Bzip2Format.MaxGroups * Bzip2Format.MaxAlphabet];
        private readonly int[] _uses = new int[Bzip2Format.MaxGroups * Bzip2Format.MaxAlphabet];
        private readonly int[] _heap = new int[Bzip2Format.MaxAlphabet + 2], _weights = new int[2 * Bzip2Format.MaxAlphabet], _parents = new int[2 * Bzip2Format.MaxAlphabet];
        private int _count;

        public Block(int level, int rowBytes)
        {
            (_level, _limit) = (level, 100000 * level - 19);
            // Runs of four bytes grow by a quarter.
            _capacity = (int)Math.Min(rowBytes + rowBytes / 4L + 8, _limit + 8);
            _data = ArrayPool<byte>.Shared.Rent(_capacity);
            _last = ArrayPool<byte>.Shared.Rent(_capacity);
            _symbols = ArrayPool<ushort>.Shared.Rent(_capacity + 2);
            _selectors = ArrayPool<byte>.Shared.Rent(_capacity / Bzip2Format.GroupSize + 2);
            _selectorRanks = ArrayPool<byte>.Shared.Rent(_capacity / Bzip2Format.GroupSize + 2);
        }

        public void Dispose()
        {
            foreach (byte[] b in (ReadOnlySpan<byte[]>)[_data, _last, _selectors, _selectorRanks]) ArrayPool<byte>.Shared.Return(b);
            ArrayPool<ushort>.Shared.Return(_symbols);
        }

        /// <summary>Codes are 17 bits at most, but never take more than plain bytes on average; tables add less than 1300 bytes per block.</summary>
        public static int MaxBytes(int length, int level) => CoderSupport.Size(length + length / 4L + 1600L * (length / Math.Min(100000 * level - 19, 80000) + 2));

        public Row Compress(ReadOnlySpan<byte> s, Span<byte> target)
        {
            Row row = default;
            BitWriter w = new(target);
            _used.AsSpan().Clear();
            _count = 0;
            int begin = 0;
            for (int i = 0; i < s.Length;)
            {
                byte b = s[i];
                int n = 1;
                if (i + 1 < s.Length && s[i + 1] == b)
                {
                    n = s[i..Math.Min(i + 255, s.Length)].IndexOfAnyExcept(b);
                    if (n < 0) n = Math.Min(255, s.Length - i);
                }
                _used[b] = true;
                if (n == 1) _data[_count++] = b;
                else
                {
                    _data.AsSpan(_count, Math.Min(n, 4)).Fill(b);
                    _count += Math.Min(n, 4);
                    if (n >= 4)
                    {
                        _data[_count++] = (byte)(n - 4);
                        _used[n - 4] = true;
                    }
                }
                i += n;
                // The run that has just begun belongs to the next block; at the last byte the row ends the block first.
                if (_count >= _limit && i + 1 < s.Length)
                {
                    Finish(ref w, ref row, s[begin..i]);
                    begin = i;
                }
            }
            Finish(ref w, ref row, s[begin..]);
            row.Bits = w.Finish();
            return row;
        }

        private void Finish(ref BitWriter w, ref Row row, ReadOnlySpan<byte> s)
        {
            uint checksum = ~Bzip2Format.Checksum(uint.MaxValue, s);
            row.Checksum = uint.RotateLeft(row.Checksum, 1) ^ checksum;
            row.Blocks++;
            int rank = SuffixSorter.Transform(_data.AsSpan(0, _count), _last.AsSpan(0, _count));
            w.Write(24, (uint)(Bzip2Format.BlockMagic >> 24));
            w.Write(24, (uint)(Bzip2Format.BlockMagic & 0xffffff));
            w.Write(16, checksum >> 16);
            w.Write(16, checksum & 0xffff);
            w.Write(1, 0);
            w.Write(24, (uint)rank);
            int count = MoveToFront(out int alphabet);
            row.LastCode = WriteSymbols(ref w, _symbols.AsSpan(0, count), alphabet);
            _used.AsSpan().Clear();
            _count = 0;
        }

        /// <summary>generateMTFValues(): ranks of recently used bytes, with runs of zeros as numbers of two digits.</summary>
        private int MoveToFront(out int alphabet)
        {
            Span<byte> recent = stackalloc byte[256];
            int used = 0;
            for (int i = 0; i < 256; i++) if (_used[i]) recent[used++] = (byte)i;
            alphabet = used + 2;
            Span<int> frequencies = _frequencies.AsSpan(0, alphabet);
            frequencies.Clear();
            Span<ushort> t = _symbols;
            int count = 0, zeros = 0;
            byte first = recent[0];
            foreach (byte b in _last.AsSpan(0, _count))
            {
                if (b == first) { zeros++; continue; }
                if (zeros > 0) { WriteRun(zeros, t, ref count, frequencies); zeros = 0; }
                int rank = 1;
                byte previous = first;
                for (; ; rank++)
                {
                    byte v = recent[rank];
                    recent[rank] = previous;
                    if (v == b) break;
                    previous = v;
                }
                recent[0] = first = b;
                t[count++] = (ushort)(rank + 1);
                frequencies[rank + 1]++;
            }
            if (zeros > 0) WriteRun(zeros, t, ref count, frequencies);
            t[count++] = (ushort)(alphabet - 1);
            frequencies[alphabet - 1]++;
            return count;
        }

        private static void WriteRun(int zeros, Span<ushort> t, ref int count, Span<int> frequencies)
        {
            for (int z = zeros - 1; ; z = (z - 2) / 2)
            {
                t[count++] = (ushort)(z & 1);
                frequencies[z & 1]++;
                if (z < 2) break;
            }
        }

        /// <summary>sendMTFValues(): up to six Huffman tables, one for each 50 symbols. Returns the length of the last code.</summary>
        private int WriteSymbols(ref BitWriter w, ReadOnlySpan<ushort> symbols, int alphabet)
        {
            const int Stride = Bzip2Format.MaxAlphabet;
            int groups = symbols.Length < 200 ? 2 : symbols.Length < 600 ? 3 : symbols.Length < 1200 ? 4 : symbols.Length < 2400 ? 5 : 6;
            // First guess: each table is for symbols that together make up an equal part.
            for (int part = groups, left = symbols.Length, start = 0; part > 0; part--)
            {
                int target = left / part, end = start - 1, sum = 0;
                while (sum < target && end < alphabet - 1) sum += _frequencies[++end];
                if (end > start && part != groups && part != 1 && (groups - part) % 2 == 1) sum -= _frequencies[end--];
                Span<byte> l = _lengths.AsSpan((part - 1) * Stride, alphabet);
                for (int v = 0; v < alphabet; v++) l[v] = v >= start && v <= end ? (byte)LittleCost : (byte)GreatCost;
                start = end + 1;
                left -= sum;
            }

            int selectors = 0;
            Span<ulong> costs = stackalloc ulong[alphabet];
            for (int round = 0; round < 4; round++)
            {
                selectors = 0;
                _uses.AsSpan().Clear();
                // The costs of a symbol in all tables, 10 bits each: 50 symbols of at most 17 bits fit.
                costs.Clear();
                for (int g = 0; g < groups; g++)
                {
                    ReadOnlySpan<byte> l = _lengths.AsSpan(g * Stride, alphabet);
                    for (int v = 0; v < l.Length; v++) costs[v] |= (ulong)l[v] << 10 * g;
                }
                for (ReadOnlySpan<ushort> s = symbols; !s.IsEmpty;)
                {
                    ReadOnlySpan<ushort> group = s[..Math.Min(s.Length, Bzip2Format.GroupSize)];
                    ulong sum = 0;
                    foreach (ushort v in group) sum += costs[v];
                    int best = 0;
                    ulong least = ulong.MaxValue;
                    for (int g = 0; g < groups; g++, sum >>= 10)
                        if ((sum & 1023) < least) (best, least) = (g, sum & 1023);
                    _selectors[selectors++] = (byte)best;
                    Span<int> uses = _uses.AsSpan(best * Stride, alphabet);
                    foreach (ushort v in group) uses[v]++;
                    s = s[group.Length..];
                }
                for (int g = 0; g < groups; g++) MakeLengths(_lengths.AsSpan(g * Stride, alphabet), _uses.AsSpan(g * Stride, alphabet));
            }

            for (int g = 0; g < groups; g++)
            {
                Span<int> c = _codes.AsSpan(g * Stride, alphabet);
                ReadOnlySpan<byte> l = _lengths.AsSpan(g * Stride, alphabet);
                for (int n = 1, code = 0; n <= 20; n++, code <<= 1)
                    for (int v = 0; v < l.Length; v++) if (l[v] == n) c[v] = code++;
            }

            uint map = 0;
            for (int i = 0; i < 256; i++) if (_used[i]) map |= 0x8000u >> i / 16;
            w.Write(16, map);
            for (int i = 0; i < 16; i++)
            {
                if ((map & 0x8000 >> i) == 0) continue;
                uint m = 0;
                for (int j = 0; j < 16; j++) m = m << 1 | (_used[16 * i + j] ? 1u : 0u);
                w.Write(16, m);
            }
            w.Write(3, (uint)groups);
            w.Write(15, (uint)selectors);
            Span<byte> recent = stackalloc byte[Bzip2Format.MaxGroups];
            for (int g = 0; g < recent.Length; g++) recent[g] = (byte)g;
            foreach (byte g in _selectors.AsSpan(0, selectors))
            {
                int rank = recent.IndexOf(g);
                recent[..rank].CopyTo(recent[1..]);
                recent[0] = g;
                w.Write(rank + 1, (1u << rank + 1) - 2);
            }
            for (int g = 0; g < groups; g++)
            {
                ReadOnlySpan<byte> l = _lengths.AsSpan(g * Stride, alphabet);
                int current = l[0];
                w.Write(5, (uint)current);
                foreach (byte n in l)
                {
                    for (; current < n; current++) w.Write(2, 2);
                    for (; current > n; current--) w.Write(2, 3);
                    w.Write(1, 0);
                }
            }
            int last = 0;
            for (int i = 0; i < selectors; i++)
            {
                ReadOnlySpan<byte> l = _lengths.AsSpan(_selectors[i] * Stride, alphabet);
                ReadOnlySpan<int> c = _codes.AsSpan(_selectors[i] * Stride, alphabet);
                foreach (ushort v in symbols[(i * Bzip2Format.GroupSize)..Math.Min((i + 1) * Bzip2Format.GroupSize, symbols.Length)])
                    w.Write(last = l[v], (uint)c[v]);
            }
            return last;
        }

        /// <summary>BZ2_hbMakeCodeLengths(): Huffman's algorithm, repeated with flatter weights while codes are too long.</summary>
        private void MakeLengths(Span<byte> lengths, ReadOnlySpan<int> uses)
        {
            Span<int> heap = _heap, weights = _weights, parents = _parents;
            int alphabet = lengths.Length;
            for (int i = 0; i < alphabet; i++) weights[i + 1] = Math.Max(uses[i], 1) << 8;
            while (true)
            {
                int nodes = alphabet, size = 0;
                heap[0] = 0;
                weights[0] = 0;
                parents[0] = -2;
                for (int i = 1; i <= alphabet; i++)
                {
                    parents[i] = -1;
                    heap[++size] = i;
                    Up(heap, weights, size);
                }
                while (size > 1)
                {
                    int a = heap[1];
                    heap[1] = heap[size--];
                    Down(heap, weights, size);
                    int b = heap[1];
                    heap[1] = heap[size--];
                    Down(heap, weights, size);
                    nodes++;
                    parents[a] = parents[b] = nodes;
                    weights[nodes] = (weights[a] & ~0xff) + (weights[b] & ~0xff) | 1 + Math.Max(weights[a] & 0xff, weights[b] & 0xff);
                    parents[nodes] = -1;
                    heap[++size] = nodes;
                    Up(heap, weights, size);
                }
                bool tooLong = false;
                for (int i = 1; i <= alphabet; i++)
                {
                    int n = 0;
                    for (int k = i; parents[k] >= 0; k = parents[k]) n++;
                    lengths[i - 1] = (byte)n;
                    tooLong |= n > MaxLength;
                }
                if (!tooLong) return;
                for (int i = 1; i <= alphabet; i++) weights[i] = 1 + (weights[i] >> 8) / 2 << 8;
            }
        }

        private static void Up(Span<int> heap, ReadOnlySpan<int> weights, int at)
        {
            int moved = heap[at], w = weights[moved];
            for (; w < weights[heap[at >> 1]]; at >>= 1) heap[at] = heap[at >> 1];
            heap[at] = moved;
        }

        private static void Down(Span<int> heap, ReadOnlySpan<int> weights, int size)
        {
            int at = 1, moved = heap[1], w = weights[moved];
            for (int child = 2; child <= size; child = 2 * at)
            {
                if (child < size && weights[heap[child + 1]] < weights[heap[child]]) child++;
                if (w < weights[heap[child]]) break;
                heap[at] = heap[child];
                at = child;
            }
            heap[at] = moved;
        }
    }
}
