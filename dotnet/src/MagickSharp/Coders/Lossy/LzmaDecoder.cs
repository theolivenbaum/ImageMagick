using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Reads .xz streams with the LZMA2 and delta filters, as LZMA-compressed TIFF and MIFF files hold them.</summary>
internal static class LzmaDecoder
{
    internal static ReadOnlySpan<byte> Magic => [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0];

    /// <summary>
    /// Decodes until <paramref name="target"/> is full; false when the data are damaged or end earlier. Check sums of the
    /// contents are not looked at.
    /// </summary>
    internal static bool Decode(ReadOnlySpan<byte> source, Span<byte> target)
    {
        if (source.Length < 12 || !source.StartsWith(Magic) || source[6] != 0 || source[7] > 15) return false;
        int check = CheckSize(source[7]), done = 0;
        source = source[12..];
        ushort[] model = ArrayPool<ushort>.Shared.Rent(LzmaModel.Size);
        try
        {
            while (done < target.Length)
            {
                // A zero is the index, which comes after the last block.
                if (source.Length < 8 || source[0] == 0) return false;
                int header = (source[0] + 1) * 4, delta = 0;
                if (source.Length < header || !ReadHeader(source[..header], ref delta)) return false;
                int used = Block(source[header..], target[done..], model, out int written);
                if (used < 0) return false;
                Span<byte> block = target.Slice(done, written);
                if (delta > 0) TiffCodec.SumBytes(block, delta);
                done += written;
                used = (used + 3 & ~3) + check;
                if (done == target.Length) break;
                if (source.Length - header < used) return false;
                source = source[(header + used)..];
            }
            return true;
        }
        finally { ArrayPool<ushort>.Shared.Return(model); }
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

    private static bool ReadHeader(ReadOnlySpan<byte> h, ref int delta)
    {
        int flags = h[1], at = 2, filters = (flags & 3) + 1;
        if ((flags & 0x3C) != 0 || filters > 2) return false;
        if ((flags & 0x40) != 0 && !Skip(h, ref at) || (flags & 0x80) != 0 && !Skip(h, ref at)) return false;
        for (int i = 0; i < filters; i++)
        {
            // Every filter that matters has an identifier of one byte and one byte of properties.
            if (at + 3 > h.Length - 4 || h[at + 1] != 1) return false;
            if (i == filters - 1) { if (h[at] != 0x21 || h[at + 2] > 40) return false; }
            else if (h[at] == 3) delta = h[at + 2] + 1;
            else return false;
            at += 3;
        }
        return true;

        static bool Skip(ReadOnlySpan<byte> h, ref int at)
        {
            for (int n = 0; n < 9 && at < h.Length; n++) if (h[at++] < 0x80) return true;
            return false;
        }
    }

    /// <summary>The LZMA2 chunks of a block. Returns the bytes read, or -1.</summary>
    private static int Block(ReadOnlySpan<byte> s, Span<byte> target, ushort[] model, out int written)
    {
        written = 0;
        int at = 0, start = 0;
        Decoder d = new(model);
        bool dictionary = false, properties = false, state = false;
        while (true)
        {
            Cancellation.Check();
            if (at >= s.Length) return written == target.Length ? at : -1;
            int control = s[at++];
            if (control == 0) return at;
            if (written == target.Length) return at;
            if (control < 0x80)
            {
                // Stored bytes.
                if (control > 2 || at + 2 > s.Length) return -1;
                if (control == 1) (dictionary, start, properties) = (true, written, false);
                if (!dictionary) return -1;
                int n = BinaryPrimitives.ReadUInt16BigEndian(s[at..]) + 1, fits = Math.Min(n, target.Length - written);
                at += 2;
                if (s.Length - at < fits) return -1;
                s.Slice(at, fits).CopyTo(target[written..]);
                written += fits;
                at = Math.Min(at + n, s.Length);
                continue;
            }
            if (at + 4 > s.Length) return -1;
            int size = ((control & 0x1F) << 16 | BinaryPrimitives.ReadUInt16BigEndian(s[at..])) + 1, packed = BinaryPrimitives.ReadUInt16BigEndian(s[(at + 2)..]) + 1;
            int reset = control >> 5 & 3;
            at += 4;
            if (reset == 3) (dictionary, start) = (true, written);
            if (!dictionary) return -1;
            if (reset >= 2)
            {
                if (at >= s.Length || !d.SetProperties(s[at++])) return -1;
                properties = true;
            }
            if (!properties || reset == 0 && !state) return -1;
            if (reset > 0) d.Reset();
            state = true;
            int end = Math.Min(written + size, target.Length);
            if (!d.Run(s.Slice(at, Math.Min(packed, s.Length - at)), target[start..end], written - start, written + size <= target.Length)) return -1;
            written = end;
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
        internal bool Run(ReadOnlySpan<byte> s, Span<byte> window, int position, bool whole)
        {
            if (s.Length < 5 || s[0] != 0) return false;
            RangeDecoder rc = new(s);
            Span<ushort> p = model.AsSpan(0, LzmaModel.Size);
            int state = _state, lc = _lc, literalMask = (1 << _lp) - 1, positionMask = (1 << _pb) - 1;
            (uint rep0, uint rep1, uint rep2, uint rep3) = (_rep0, _rep1, _rep2, _rep3);
            (uint range, uint code) = rc.State;
            while (position < window.Length)
            {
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
                    if (position == 0) return false;
                    if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsRep0 + state]) == 0)
                    {
                        if (Bit(ref rc, ref range, ref code, ref p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps]) == 0)
                        {
                            if (rep0 >= (uint)position) return false;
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
                if (rep0 >= (uint)position) return false;
                if (length > window.Length - position)
                {
                    if (whole) return false;
                    length = window.Length - position;
                }
                int distance = (int)rep0 + 1;
                if (distance >= length) window.Slice(position - distance, length).CopyTo(window[position..]);
                else for (int i = 0; i < length; i++) window[position + i] = window[position + i - distance];
                position += length;
            }
            rc.Put(range, code);
            (_state, _rep0, _rep1, _rep2, _rep3) = (state, rep0, rep1, rep2, rep3);
            return rc.Finish(whole);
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
