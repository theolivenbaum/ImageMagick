using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace MagickSharp.Coders.Bzip2;

/// <summary>Decompresses a stream that comes in pieces with a length in front of each, or in one piece.</summary>
internal static class Bzip2Decoder
{
    private const int FastBits = 10, MaxBits = 20, MaxSelectors = 18002;

    private static MagickException Damaged() => CoderSupport.Corrupt("damaged bzip2 stream");

    /// <summary>
    /// Produces the wanted number of bytes, and reads no piece that is not needed for them: like the original, which leaves the
    /// end of the stream behind if it is a piece of its own.
    /// </summary>
    public static void Decompress(ref ByteReader r, int wanted, bool inPieces, PooledBufferWriter output)
    {
        BitReader bits = new(r, inPieces);
        if (bits.Read(8) != 'B' || bits.Read(8) != 'Z' || bits.Read(8) != 'h' || bits.Read(8) - '0' is not (>= 1 and <= 9 and int level)) throw Damaged();
        int limit = 100000 * level;
        uint[]? links = null;
        Tables tables = new();
        int left = wanted;
        try
        {
            while (left > 0)
            {
                Cancellation.Check();
                ulong magic = (ulong)bits.Read(24) << 24 | (uint)bits.Read(24);
                if (magic != Bzip2Format.BlockMagic) throw magic == Bzip2Format.EndMagic ? CoderSupport.Truncated() : Damaged();
                uint checksum = (uint)bits.Read(16) << 16 | (uint)bits.Read(16);
                bool randomized = bits.Read(1) != 0;
                int origin = bits.Read(24);
                if (origin > 10 + limit || randomized) throw Damaged();
                int count = tables.ReadBlock(ref bits, ref links, limit);
                if (origin >= count) throw Damaged();
                left -= Restore(links.AsSpan(0, count), origin, output, left, checksum);
            }
            r = bits.Rest();
        }
        finally { if (links is not null) ArrayPool<uint>.Shared.Return(links); }
    }

    /// <summary>Undoes the sort and the first run-length coding. Entries have the byte below the position of the next.</summary>
    private static int Restore(ReadOnlySpan<uint> links, int origin, PooledBufferWriter output, int left, uint expected)
    {
        int produced = 0, run = 0, used = 0, previous = -1;
        uint at = links[origin] >> 8, checksum = uint.MaxValue;
        while (used < links.Length && left > 0)
        {
            // A byte of the block expands to 255 at most, but that is rare.
            Span<byte> t = output.GetSpan(Math.Min(left, 1 << 16));
            t = t[..Math.Min(t.Length, left)];
            int o = 0;
            while (used < links.Length && o < t.Length)
            {
                uint v = links[(int)at];
                byte b = (byte)v;
                at = v >> 8;
                used++;
                if (run == 4)
                {
                    int n = b;
                    run = 0;
                    byte repeated = (byte)previous;
                    previous = -1;
                    if (n <= t.Length - o) { t.Slice(o, n).Fill(repeated); o += n; continue; }
                    // The run goes on in the next piece of memory, or the caller has all it wants.
                    t[o..].Fill(repeated);
                    n -= t.Length - o;
                    checksum = Bzip2Format.Checksum(checksum, t);
                    output.Advance(t.Length);
                    (produced, left, o) = (produced + t.Length, left - t.Length, 0);
                    n = Math.Min(n, left);
                    t = output.GetSpan(Math.Max(Math.Min(left, 1 << 16), 1));
                    t = t[..Math.Min(t.Length, left)];
                    t[..n].Fill(repeated);
                    o = n;
                    continue;
                }
                run = b == previous ? run + 1 : 1;
                previous = b;
                t[o++] = b;
            }
            checksum = Bzip2Format.Checksum(checksum, t[..o]);
            output.Advance(o);
            produced += o;
            left -= o;
        }
        if (used == links.Length && left > 0 && ~checksum != expected) throw CoderSupport.Corrupt("bzip2 checksum error");
        return produced;
    }

    private ref struct BitReader(ByteReader source, bool inPieces)
    {
        private ByteReader _source = source;
        private ReadOnlySpan<byte> _piece;
        private bool _started;
        private ulong _buffer;
        private int _live;

        public readonly int Live => _live;

        /// <summary>The source after everything that was needed.</summary>
        public readonly ByteReader Rest()
        {
            ByteReader r = _source;
            if (!inPieces) r.Position -= _piece.Length + _live / 8;
            return r;
        }

        private void Next()
        {
            if (_started && !inPieces) throw CoderSupport.Truncated();
            _started = true;
            uint length = inPieces ? _source.U32BE() : (uint)_source.Remaining;
            if (length == 0 || length > _source.Remaining) throw CoderSupport.Truncated();
            _piece = _source.Take((int)length);
        }

        /// <summary>Takes what is there of the current piece.</summary>
        public void Fill()
        {
            while (_live <= 56 && !_piece.IsEmpty)
            {
                if (_piece.Length >= 4 && _live <= 32)
                {
                    _buffer = _buffer << 32 | System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_piece);
                    _piece = _piece[4..];
                    _live += 32;
                }
                else
                {
                    _buffer = _buffer << 8 | _piece[0];
                    _piece = _piece[1..];
                    _live += 8;
                }
            }
        }

        public int Read(int n)
        {
            if (_live < n) Fill();
            while (_live < n) { Next(); Fill(); }
            _live -= n;
            return (int)(_buffer >> _live & (1u << n) - 1);
        }

        public readonly int Peek(int n) => (int)(_buffer >> _live - n & (1u << n) - 1);
        public void Skip(int n) => _live -= n;
    }

    private sealed class Tables
    {
        private readonly byte[] _selectors = new byte[MaxSelectors];
        private readonly byte[] _lengths = new byte[Bzip2Format.MaxAlphabet];
        // Of each table: the symbols by code (length in the low 5 bits), the symbols in order, the last code of each length, and where it is.
        private readonly ushort[] _fast = new ushort[Bzip2Format.MaxGroups << FastBits];
        private readonly ushort[] _ordered = new ushort[Bzip2Format.MaxGroups * Bzip2Format.MaxAlphabet];
        private readonly int[] _limits = new int[Bzip2Format.MaxGroups * (MaxBits + 2)], _bases = new int[Bzip2Format.MaxGroups * (MaxBits + 2)];
        private readonly int[] _counts = new int[256];

        public int ReadBlock(ref BitReader bits, ref uint[]? links, int limit)
        {
            Span<byte> recent = stackalloc byte[256];
            int used = 0, map = bits.Read(16);
            for (int i = 0; i < 16; i++)
            {
                if ((map & 0x8000 >> i) == 0) continue;
                int m = bits.Read(16);
                for (int j = 0; j < 16; j++) if ((m & 0x8000 >> j) != 0) recent[used++] = (byte)(16 * i + j);
            }
            if (used == 0) throw Damaged();
            int alphabet = used + 2, groups = bits.Read(3), selectors = bits.Read(15);
            if (groups is < 2 or > 6 || selectors < 1) throw Damaged();
            Span<byte> order = [0, 1, 2, 3, 4, 5];
            for (int i = 0; i < selectors; i++)
            {
                int rank = 0;
                while (bits.Read(1) != 0) if (++rank >= groups) throw Damaged();
                byte g = order[rank];
                order[..rank].CopyTo(order[1..]);
                order[0] = g;
                if (i < MaxSelectors) _selectors[i] = g;
            }
            selectors = Math.Min(selectors, MaxSelectors);
            for (int g = 0; g < groups; g++) ReadTable(ref bits, g, alphabet);

            Span<int> counts = _counts;
            counts.Clear();
            int count = 0, selector = 0, left = 0, table = 0, run = 0, digit = 1, end = alphabet - 1;
            Span<uint> t = links;
            ReadOnlySpan<ushort> fast = default;
            while (true)
            {
                if (left == 0)
                {
                    if (selector >= selectors) throw Damaged();
                    table = _selectors[selector++];
                    fast = _fast.AsSpan(table << FastBits, 1 << FastBits);
                    left = Bzip2Format.GroupSize;
                }
                left--;
                int symbol;
                if (bits.Live < MaxBits) bits.Fill();
                if (bits.Live >= FastBits && fast[bits.Peek(FastBits)] is not 0 and ushort hit)
                {
                    bits.Skip(hit & 31);
                    symbol = hit >> 5;
                }
                else symbol = ReadSlowly(ref bits, table);

                if (symbol <= 1)
                {
                    // Digits 1 and 2 of a number, the lowest first.
                    if (digit > limit) throw Damaged();
                    run += digit << symbol;
                    digit <<= 1;
                    continue;
                }
                if (run > 0)
                {
                    if (run > limit - count) throw Damaged();
                    if (count + run > t.Length)
                    {
                        Grow(ref links, count, count + run, limit);
                        t = links;
                    }
                    byte repeated = recent[0];
                    t.Slice(count, run).Fill(repeated);
                    counts[repeated] += run;
                    count += run;
                    (run, digit) = (0, 1);
                }
                if (symbol == end) break;
                if (count >= limit) throw Damaged();
                if (count >= t.Length)
                {
                    Grow(ref links, count, count + 1, limit);
                    t = links;
                }
                int position = symbol - 1;
                byte b = recent[position];
                if (position < 16) for (int k = position; k > 0; k--) recent[k] = recent[k - 1];
                else recent[..position].CopyTo(recent[1..]);
                recent[0] = b;
                counts[b]++;
                t[count++] = b;
            }
            if (count == 0) throw Damaged();
            for (int i = 0, sum = 0; i < 256; i++) (counts[i], sum) = (sum, sum + counts[i]);
            t = t[..count];
            for (int i = 0; i < t.Length; i++)
            {
                byte b = (byte)t[i];
                t[counts[b]++] |= (uint)i << 8;
            }
            return count;
        }

        /// <summary>Memory follows the data, not the block size that the header claims.</summary>
        private static void Grow([NotNull] ref uint[]? links, int count, int needed, int limit)
        {
            uint[] larger = ArrayPool<uint>.Shared.Rent(Math.Max(needed, Math.Min(limit, Math.Max(16384, 2 * count))));
            links.AsSpan(0, count).CopyTo(larger);
            if (links is not null) ArrayPool<uint>.Shared.Return(links);
            links = larger;
        }

        private void ReadTable(ref BitReader bits, int g, int alphabet)
        {
            Span<byte> lengths = _lengths.AsSpan(0, alphabet);
            int current = bits.Read(5), shortest = 32, longest = 0;
            for (int i = 0; i < lengths.Length; i++)
            {
                while (true)
                {
                    if (current is < 1 or > MaxBits) throw Damaged();
                    if (bits.Read(1) == 0) break;
                    current += bits.Read(1) == 0 ? 1 : -1;
                }
                lengths[i] = (byte)current;
                shortest = Math.Min(shortest, current);
                longest = Math.Max(longest, current);
            }
            Span<ushort> fast = _fast.AsSpan(g << FastBits, 1 << FastBits), ordered = _ordered.AsSpan(g * Bzip2Format.MaxAlphabet, alphabet);
            Span<int> limits = _limits.AsSpan(g * (MaxBits + 2), MaxBits + 2), bases = _bases.AsSpan(g * (MaxBits + 2), MaxBits + 2);
            fast.Clear();
            int code = 0, index = 0;
            for (int n = 1; n <= MaxBits; n++, code <<= 1)
            {
                bases[n] = index - code;
                if (n >= shortest && n <= longest)
                    for (int v = 0; v < lengths.Length; v++)
                    {
                        if (lengths[v] != n) continue;
                        ordered[index++] = (ushort)v;
                        // Damaged tables may have more codes than there is room for.
                        if (n <= FastBits && code < 1 << n) fast.Slice(code << FastBits - n, 1 << FastBits - n).Fill((ushort)(v << 5 | n));
                        code++;
                    }
                limits[n] = code;
            }
        }

        private int ReadSlowly(ref BitReader bits, int g)
        {
            ReadOnlySpan<int> limits = _limits.AsSpan(g * (MaxBits + 2), MaxBits + 2), bases = _bases.AsSpan(g * (MaxBits + 2), MaxBits + 2);
            int code = 0;
            for (int n = 1; n <= MaxBits; n++)
            {
                code = code << 1 | bits.Read(1);
                if (code >= limits[n]) continue;
                int index = code + bases[n];
                if ((uint)index >= Bzip2Format.MaxAlphabet) break;
                return _ordered[g * Bzip2Format.MaxAlphabet + index];
            }
            throw Damaged();
        }
    }
}
