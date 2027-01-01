using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace MagickSharp.Coders.Lossy;

/// <summary>Reads .xz streams with the LZMA2, delta and jump filters, as LZMA-compressed TIFF and MIFF files hold them.</summary>
internal static class LzmaDecoder
{
    internal static ReadOnlySpan<byte> Magic => [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0];

    /// <summary>The results of lzma_code() that matter, under the names that libtiff has for them.</summary>
    internal enum Status { Good, Ended, Truncated, Damaged, NotRecognized, Unsupported }

    private const int MaxFilters = 4;

    private struct Header
    {
        /// <summary>The sizes of the block, or -1: the header need not know them.</summary>
        internal long Packed, Size;
        /// <summary>The filters before LZMA2 with their distance or start, the last to be undone first.</summary>
        internal (int Id, uint Value) First, Second, Third;
        internal int Filters;
        internal bool HasJumps;

        internal void Add(int id, uint value)
        {
            (First, Second, Third) = ((id, value), First, Second);
            Filters++;
            HasJumps |= id != Delta;
        }

        internal readonly (int Id, uint Value) Filter(int i) => i == 0 ? First : i == 1 ? Second : Third;
    }

    private const int Delta = 3, Lzma2 = 0x21;

    /// <summary>Decodes until <paramref name="target"/> is full; false when the data are damaged or end earlier.</summary>
    internal static bool Decode(ReadOnlySpan<byte> source, Span<byte> target) => Decode(source, target, out _) == Status.Good;

    /// <param name="done">How many bytes there are. All of them can be there, and a check sum behind them wrong.</param>
    internal static Status Decode(ReadOnlySpan<byte> source, Span<byte> target, out int done)
    {
        done = 0;
        if (!source[..Math.Min(source.Length, 6)].SequenceEqual(Magic[..Math.Min(source.Length, 6)])) return Status.NotRecognized;
        if (source.Length < 12) return Status.Truncated;
        if (Crc32.HashToUInt32(source.Slice(6, 2)) != BinaryPrimitives.ReadUInt32LittleEndian(source[8..])) return Status.Damaged;
        if (source[6] != 0 || source[7] > 15) return Status.Unsupported;
        int kind = source[7], check = CheckSize(kind);
        ReadOnlySpan<byte> flags = source.Slice(6, 2);
        source = source[12..];
        ushort[] model = ArrayPool<ushort>.Shared.Rent(LzmaModel.Size);
        List<(long Packed, long Size)>? blocks = null;
        try
        {
            while (true)
            {
                // What liblzma does not get to when the target is full is not looked at, but it goes on while there is something.
                if (source.IsEmpty) return End(done, target);
                if (source[0] == 0) return !Index(source, blocks, flags) ? Status.Damaged : done == target.Length ? Status.Good : Status.Ended;
                int header = (source[0] + 1) * 4;
                if (source.Length < header) return End(done, target);
                Status status = ReadHeader(source[..header], out Header h);
                if (status != Status.Good) return status;
                if (done == target.Length) return Status.Good;
                source = source[header..];
                status = Block(source, h, target[done..], model, out int used, out int written, out bool ended);
                done += written;
                if (status != Status.Good) return status;
                // The target ends inside of the block.
                if (!ended) return Status.Good;
                if (h.Packed >= 0 && h.Packed != used || h.Size >= 0 && h.Size != written) return Status.Damaged;
                for (int i = used; i < (used + 3 & ~3) && i < source.Length; i++) if (source[i] != 0) return Status.Damaged;
                (blocks ??= []).Add((header + (long)used + check, written));
                used = used + 3 & ~3;
                if (source.Length < used + check) return End(done, target);
                if (!Agrees(kind, source.Slice(used, check), target.Slice(done - written, written))) return Status.Damaged;
                source = source[(used + check)..];
            }
        }
        finally { ArrayPool<ushort>.Shared.Return(model); }

        static Status End(int done, Span<byte> target) => done == target.Length ? Status.Good : Status.Truncated;
    }

    /// <summary>Compares a check sum; liblzma lets the kinds pass that it does not know.</summary>
    private static bool Agrees(int kind, ReadOnlySpan<byte> sum, ReadOnlySpan<byte> data)
    {
        switch (kind)
        {
            case 1: return Crc32.HashToUInt32(data) == BinaryPrimitives.ReadUInt32LittleEndian(sum);
            case 4: return LzmaCrc64.Of(data) == BinaryPrimitives.ReadUInt64LittleEndian(sum);
            case 10:
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(data, hash);
                return hash.SequenceEqual(sum);
            default: return true;
        }
    }

    /// <summary>The index and the footer behind it, as far as they are there.</summary>
    private static bool Index(ReadOnlySpan<byte> s, List<(long Packed, long Size)>? blocks, ReadOnlySpan<byte> flags)
    {
        int at = 1, count = blocks?.Count ?? 0;
        for (int i = -1; i < 2 * count; i++)
        {
            long wanted = i < 0 ? count : (i & 1) == 0 ? blocks![i / 2].Packed : blocks![i / 2].Size;
            if (!Number(s, ref at, out long value)) return at >= s.Length;
            if (value != wanted) return false;
        }
        for (; (at & 3) != 0; at++)
        {
            if (at >= s.Length) return true;
            if (s[at] != 0) return false;
        }
        if (at + 4 > s.Length) return true;
        if (Crc32.HashToUInt32(s[..at]) != BinaryPrimitives.ReadUInt32LittleEndian(s[at..])) return false;
        ReadOnlySpan<byte> footer = s[(at + 4)..];
        return footer.Length < 12 || footer[10] == 'Y' && footer[11] == 'Z' && Crc32.HashToUInt32(footer.Slice(4, 6)) == BinaryPrimitives.ReadUInt32LittleEndian(footer)
            && BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) == (uint)(at / 4) && footer.Slice(8, 2).SequenceEqual(flags);
    }

    /// <summary>Follows the parts of a stream that arrives in pieces.</summary>
    internal struct Extent
    {
        private int _at;
        private long _size;
        private bool _inBlock;

        /// <summary>Whether <paramref name="s"/>, which begins with what it was before, holds that many bytes when expanded, or is damaged.</summary>
        internal bool Covers(ReadOnlySpan<byte> s, long wanted)
        {
            if (_at == 0)
            {
                if (s.Length < 12) return false;
                _at = 12;
            }
            while (_size < wanted)
            {
                if (_at >= s.Length) return false;
                int first = s[_at], next;
                if (!_inBlock)
                {
                    if (first == 0) return true;
                    next = _at + (first + 1) * 4;
                }
                else if (first == 0) next = (_at + 4 & ~3) + CheckSize(s[7]);
                else if (_at + 6 > s.Length) return false;
                else if (first < 0x80)
                {
                    int n = BinaryPrimitives.ReadUInt16BigEndian(s[(_at + 1)..]) + 1;
                    next = _at + 3 + n;
                    if (next <= s.Length) _size += n;
                }
                else
                {
                    int n = ((first & 0x1F) << 16 | BinaryPrimitives.ReadUInt16BigEndian(s[(_at + 1)..])) + 1, packed = BinaryPrimitives.ReadUInt16BigEndian(s[(_at + 3)..]) + 1;
                    // The longest match takes a third of a bit at least.
                    if (n > 8192L * packed) return true;
                    next = _at + (first >= 0xC0 ? 6 : 5) + packed;
                    if (next <= s.Length) _size += n;
                }
                if (next > s.Length) return false;
                if (!_inBlock || first == 0) _inBlock = !_inBlock;
                _at = next;
            }
            return true;
        }

        /// <summary>Whether all is there: false after damage.</summary>
        internal readonly bool Holds(long wanted) => _size >= wanted;
    }

    private static int CheckSize(int kind) => kind switch { 0 => 0, <= 3 => 4, <= 6 => 8, <= 9 => 16, <= 12 => 32, _ => 64 };

    /// <summary>lzma_block_header_decode()</summary>
    private static Status ReadHeader(ReadOnlySpan<byte> h, out Header header)
    {
        header = new() { Packed = -1, Size = -1 };
        int flags = h[1], at = 2, filters = (flags & 3) + 1;
        if (Crc32.HashToUInt32(h[..^4]) != BinaryPrimitives.ReadUInt32LittleEndian(h[^4..])) return Status.Damaged;
        h = h[..^4];
        if ((flags & 0x3C) != 0) return Status.Unsupported;
        if ((flags & 0x40) != 0 && (!Number(h, ref at, out header.Packed) || header.Packed == 0) || (flags & 0x80) != 0 && !Number(h, ref at, out header.Size)) return Status.Damaged;
        for (int i = 0; i < filters; i++)
        {
            if (!Number(h, ref at, out long id) || id >= 1L << 62 || !Number(h, ref at, out long size) || size > h.Length - at) return Status.Damaged;
            ReadOnlySpan<byte> p = h.Slice(at, (int)size);
            at += (int)size;
            if (i == filters - 1)
            {
                if (id != Lzma2 || size != 1 || p[0] > 40) return Status.Unsupported;
            }
            else if (id == Delta && size == 1) header.Add(Delta, p[0] + 1u);
            else if (id <= LzmaFilters.Arm64 && LzmaFilters.IsKnown((int)id) && size is 0 or 4)
            {
                uint start = size == 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(p);
                if (start % (uint)LzmaFilters.Alignment((int)id) != 0) return Status.Unsupported;
                header.Add((int)id, start);
            }
            else return Status.Unsupported;
        }
        return h[at..].ContainsAnyExcept((byte)0) ? Status.Unsupported : Status.Good;
    }

    /// <summary>A number with seven bits in each byte.</summary>
    private static bool Number(ReadOnlySpan<byte> s, ref int at, out long value)
    {
        value = 0;
        for (int shift = 0; shift < 63; shift += 7)
        {
            if (at >= s.Length) return false;
            int b = s[at++];
            value |= (long)(b & 0x7F) << shift;
            if (b < 0x80) return b != 0 || shift == 0;
        }
        return false;
    }

    /// <summary>A block with all its filters. <paramref name="ended"/> tells whether all of it was decoded.</summary>
    private static Status Block(ReadOnlySpan<byte> s, in Header h, Span<byte> target, ushort[] model, out int used, out int written, out bool ended)
    {
        byte[]? rented = null;
        try
        {
            Span<byte> t = target;
            // The filters for jumps look at bytes behind the one that they change.
            if (h.HasJumps) t = (rented = ArrayPool<byte>.Shared.Rent(CoderSupport.Size((long)target.Length + LzmaFilters.Ahead * MaxFilters))).AsSpan(0, target.Length + LzmaFilters.Ahead * MaxFilters);
            Status status = Chunks(s, t, model, out used, out written, out ended);
            for (int i = 0; i < h.Filters; i++)
            {
                (int id, uint value) = h.Filter(i);
                if (id == Delta) TiffCodec.SumBytes(t[..written], (int)value);
                else LzmaFilters.Undo(id, value, t[..written]);
            }
            if (rented is null) return status;
            if (written > target.Length) (written, ended) = (target.Length, false);
            t[..written].CopyTo(target);
            return written == target.Length && !ended ? Status.Good : status;
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>The LZMA2 chunks of a block.</summary>
    private static Status Chunks(ReadOnlySpan<byte> s, Span<byte> target, ushort[] model, out int at, out int written, out bool ended)
    {
        at = written = 0;
        ended = false;
        int start = 0;
        Decoder d = new(model);
        bool dictionary = false, properties = false, state = false;
        while (true)
        {
            Cancellation.Check();
            if (at >= s.Length) return written == target.Length ? Status.Good : Status.Truncated;
            int control = s[at];
            if (control == 0)
            {
                at++;
                ended = true;
                return Status.Good;
            }
            if (written == target.Length) return control is > 2 and < 0x80 ? Status.Damaged : Status.Good;
            at++;
            if (control < 0x80)
            {
                // Stored bytes.
                if (control > 2 || control == 2 && !dictionary) return Status.Damaged;
                if (control == 1) (dictionary, start, properties) = (true, written, false);
                if (at + 2 > s.Length) return Status.Truncated;
                int n = BinaryPrimitives.ReadUInt16BigEndian(s[at..]) + 1, fits = Math.Min(n, target.Length - written);
                at += 2;
                bool cut = s.Length - at < fits;
                if (cut) fits = s.Length - at;
                s.Slice(at, fits).CopyTo(target[written..]);
                written += fits;
                if (cut) return Status.Truncated;
                if (fits < n) return Status.Good;
                at = Math.Min(at + n, s.Length);
                continue;
            }
            int reset = control >> 5 & 3;
            if (reset == 3) (dictionary, start) = (true, written);
            if (!dictionary || reset < 2 && !properties || reset == 0 && !state) return Status.Damaged;
            if (at + 4 > s.Length) return Status.Truncated;
            int size = ((control & 0x1F) << 16 | BinaryPrimitives.ReadUInt16BigEndian(s[at..])) + 1, packed = BinaryPrimitives.ReadUInt16BigEndian(s[(at + 2)..]) + 1;
            at += 4;
            if (reset >= 2)
            {
                if (at >= s.Length) return Status.Truncated;
                if (!d.SetProperties(s[at++])) return Status.Damaged;
                properties = true;
            }
            if (reset > 0) d.Reset();
            state = true;
            int end = Math.Min(written + size, target.Length), position = written - start, missing = packed - (s.Length - at);
            bool whole = written + size <= target.Length;
            Status status = d.Run(s.Slice(at, Math.Min(packed, s.Length - at)), target[start..end], ref position, whole, missing > 0);
            written = start + position;
            if (status != Status.Good || !whole) return status;
            at = Math.Min(at + packed, s.Length);
        }
    }

    private ref struct Decoder(ushort[] model)
    {
        private int _lc, _lp, _pb, _state;
        private uint _rep0, _rep1, _rep2, _rep3;

        internal bool SetProperties(int b)
        {
            if (b > (4 * 5 + 4) * 9 + 8) return false;
            (_pb, b) = (b / 45, b % 45);
            (_lp, _lc) = (b / 9, b % 9);
            return _lc + _lp <= 4;
        }

        internal void Reset()
        {
            model.AsSpan(0, LzmaModel.Literals + (0x300 << (_lc + _lp))).Fill(LzmaModel.Even);
            _state = 0;
            _rep0 = _rep1 = _rep2 = _rep3 = 0;
        }

        /// <summary>One chunk. <paramref name="window"/> starts at the dictionary's beginning and ends with the chunk.</summary>
        internal Status Run(ReadOnlySpan<byte> s, Span<byte> window, ref int place, bool whole, bool cut)
        {
            int position = place;
            if (s.Length > 0 && s[0] != 0) return Status.Damaged;
            if (s.Length < 5) return cut ? Status.Truncated : Status.Damaged;
            RangeDecoder rc = new(s);
            Span<ushort> p = model.AsSpan(0, LzmaModel.Size);
            int state = _state, lc = _lc, literalMask = (1 << _lp) - 1, positionMask = (1 << _pb) - 1;
            (uint rep0, uint rep1, uint rep2, uint rep3) = (_rep0, _rep1, _rep2, _rep3);
            (uint range, uint code) = rc.State;
            while (position < window.Length)
            {
                // All input is used up: this symbol was the last that was whole.
                if (cut && rc.IsBeyond) return Status.Truncated;
                place = position;
                int ps = position & positionMask;
                if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps]) == 0)
                {
                    int before = position > 0 ? window[position - 1] : 0;
                    Span<ushort> literal = p.Slice(LzmaModel.Literals + 0x300 * (((position & literalMask) << lc) + (before >> (8 - lc))), 0x300);
                    rc.Put(range, code);
                    window[position] = (byte)(state >= 7 ? rc.Literal(literal, window[position - (int)rep0 - 1]) : rc.Literal(literal));
                    (range, code) = rc.State;
                    position++;
                    state = LzmaModel.AfterLiteral(state);
                    continue;
                }
                int length;
                if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsRep + state]) == 0)
                {
                    (rep3, rep2, rep1) = (rep2, rep1, rep0);
                    rc.Put(range, code);
                    length = Length(ref rc, p.Slice(LzmaModel.MatchLength, LzmaModel.LengthSize), ps);
                    state = LzmaModel.AfterMatch(state);
                    int slot = rc.Tree(p.Slice(LzmaModel.Slots + 64 * Math.Min(length - LzmaModel.MinMatch, 3), 64), 6);
                    if (slot < 4) rep0 = (uint)slot;
                    else
                    {
                        int bits = (slot >> 1) - 1;
                        rep0 = (uint)(2 | slot & 1) << bits;
                        if (slot < 14) rep0 += (uint)rc.ReverseTree(p.Slice(LzmaModel.Special + (int)rep0 - slot, 1 << bits), bits);
                        else
                        {
                            rep0 += rc.Direct(bits - 4) << 4;
                            rep0 += (uint)rc.ReverseTree(p.Slice(LzmaModel.Align, 16), 4);
                        }
                    }
                    (range, code) = rc.State;
                }
                else
                {
                    if (position == 0) return cut && rc.IsBeyond ? Status.Truncated : Status.Damaged;
                    if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsRep0 + state]) == 0)
                    {
                        if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps]) == 0)
                        {
                            if (rep0 >= (uint)position) return cut && rc.IsBeyond ? Status.Truncated : Status.Damaged;
                            window[position] = window[position - (int)rep0 - 1];
                            position++;
                            state = LzmaModel.AfterShortRep(state);
                            continue;
                        }
                    }
                    else if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsRep1 + state]) == 0) (rep0, rep1) = (rep1, rep0);
                    else if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsRep2 + state]) == 0) (rep0, rep1, rep2) = (rep2, rep0, rep1);
                    else (rep0, rep1, rep2, rep3) = (rep3, rep0, rep1, rep2);
                    rc.Put(range, code);
                    length = Length(ref rc, p.Slice(LzmaModel.RepLength, LzmaModel.LengthSize), ps);
                    (range, code) = rc.State;
                    state = LzmaModel.AfterRep(state);
                }
                if (rep0 >= (uint)position) return cut && rc.IsBeyond ? Status.Truncated : Status.Damaged;
                bool over = length > window.Length - position;
                if (over) length = window.Length - position;
                int distance = (int)rep0 + 1;
                if (distance >= length) window.Slice(position - distance, length).CopyTo(window[position..]);
                else for (int i = 0; i < length; i++) window[position + i] = window[position + i - distance];
                position += length;
                if (!over || !whole) continue;
                // The match is longer than what is left of the chunk.
                place = position;
                return Status.Damaged;
            }
            rc.Put(range, code);
            (_state, _rep0, _rep1, _rep2, _rep3) = (state, rep0, rep1, rep2, rep3);
            if (cut && rc.IsBeyond) return Status.Truncated;
            place = position;
            return rc.Finish(whole && !cut) ? Status.Good : cut ? Status.Truncated : Status.Damaged;
        }

        /// <summary>A bit that decides what comes next.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Bit(ref RangeDecoder rc, ref uint range, ref uint code, ref ushort p)
        {
            if (range < 1u << 24) (range, code) = (range << 8, code << 8 | rc.Next());
            uint probability = p, bound = (range >> 11) * probability;
            if (code < bound)
            {
                range = bound;
                p = (ushort)(probability + ((2048 - probability) >> 5));
                return 0;
            }
            range -= bound;
            code -= bound;
            p = (ushort)(probability - (probability >> 5));
            return 1;
        }

        private static int Length(ref RangeDecoder rc, Span<ushort> p, int ps)
        {
            if (rc.Bit(ref p[0]) == 0) return LzmaModel.MinMatch + rc.Tree(p.Slice(LzmaModel.LengthLow + 8 * ps, 8), 3);
            if (rc.Bit(ref p[1]) == 0) return LzmaModel.MinMatch + 8 + rc.Tree(p.Slice(LzmaModel.LengthMiddle + 8 * ps, 8), 3);
            return LzmaModel.MinMatch + 16 + rc.Tree(p.Slice(LzmaModel.LengthHigh, 256), 8);
        }
    }

    private ref struct RangeDecoder(ReadOnlySpan<byte> s)
    {
        private readonly ReadOnlySpan<byte> _s = s;
        private uint _range = uint.MaxValue, _code = BinaryPrimitives.ReadUInt32BigEndian(s[1..]);
        private int _at = 5;

        /// <summary>Whether no more bytes were needed than there are and, for a <paramref name="whole"/> chunk, all of them were.</summary>
        internal bool Finish(bool whole)
        {
            if (whole) Normalize();
            return whole ? _code == 0 && _at == _s.Length : _at <= _s.Length;
        }

        /// <summary>Whether bytes were needed that are not there.</summary>
        internal readonly bool IsBeyond => _at > _s.Length;

        private void Normalize()
        {
            if (_range >= 1u << 24) return;
            _range <<= 8;
            _code = _code << 8 | ((uint)_at < (uint)_s.Length ? _s[_at] : 0u);
            _at++;
        }

        internal int Bit(ref ushort p)
        {
            Normalize();
            uint probability = p, bound = (_range >> 11) * probability;
            if (_code < bound)
            {
                _range = bound;
                p = (ushort)(probability + ((2048 - probability) >> 5));
                return 0;
            }
            _range -= bound;
            _code -= bound;
            p = (ushort)(probability - (probability >> 5));
            return 1;
        }

        /// <summary>A byte, without branches on its bits: they are hard to predict.</summary>
        internal int Literal(Span<ushort> p)
        {
            uint range = _range, code = _code;
            int symbol = 1;
            while (symbol < 0x100)
            {
                if (range < 1u << 24) (range, code) = (range << 8, code << 8 | Next());
                symbol = symbol << 1 | Step(ref p[symbol], ref range, ref code) + 1;
            }
            (_range, _code) = (range, code);
            return symbol;
        }

        /// <summary>A byte after a match, which is coded relative to the byte that would have continued it.</summary>
        internal int Literal(Span<ushort> p, int match)
        {
            uint range = _range, code = _code;
            int symbol = 1, offset = 0x100;
            while (symbol < 0x100)
            {
                if (range < 1u << 24) (range, code) = (range << 8, code << 8 | Next());
                match <<= 1;
                int expected = match & offset, zero = Step(ref p[offset + expected + symbol], ref range, ref code);
                symbol = symbol << 1 | zero + 1;
                offset &= expected ^ zero;
            }
            (_range, _code) = (range, code);
            return symbol;
        }

        internal readonly (uint Range, uint Code) State => (_range, _code);
        internal void Put(uint range, uint code) => (_range, _code) = (range, code);

        internal uint Next()
        {
            int at = _at++;
            return (uint)at < (uint)_s.Length ? _s[at] : 0u;
        }

        /// <summary>Decodes a bit: -1 for 0, 0 for 1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Step(ref ushort p, ref uint range, ref uint code)
        {
            int probability = p;
            uint bound = (range >> 11) * (uint)probability, rest = range - bound;
            ulong difference = (ulong)code - bound;
            uint zero = (uint)(difference >> 32);
            code = (uint)difference + (bound & zero);
            range = rest ^ ((rest ^ bound) & zero);
            p = (ushort)(probability - (probability + ((int)zero & 31 - 2048) >> 5));
            return (int)zero;
        }

        internal int Tree(Span<ushort> p, int bits)
        {
            uint range = _range, code = _code;
            int m = 1;
            for (int i = 0; i < bits; i++)
            {
                if (range < 1u << 24) (range, code) = (range << 8, code << 8 | Next());
                m = m << 1 | Step(ref p[m], ref range, ref code) + 1;
            }
            (_range, _code) = (range, code);
            return m - (1 << bits);
        }

        internal int ReverseTree(Span<ushort> p, int bits)
        {
            int m = 1, v = 0;
            for (int i = 0; i < bits; i++)
            {
                int b = Bit(ref p[m]);
                m = m << 1 | b;
                v |= b << i;
            }
            return v;
        }

        internal uint Direct(int bits)
        {
            uint v = 0;
            for (; bits > 0; bits--)
            {
                Normalize();
                _range >>= 1;
                uint t = _code >= _range ? 1u : 0u;
                if (t != 0) _code -= _range;
                v = v << 1 | t;
            }
            return v;
        }
    }
}
