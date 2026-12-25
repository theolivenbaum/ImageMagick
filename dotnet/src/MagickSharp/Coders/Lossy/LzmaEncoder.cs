using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Writes .xz streams with one block of LZMA2. Matches are chosen as in the fast mode of liblzma, not by optimal parsing, so
/// the result is a little larger than that of its higher presets and is there much sooner.
/// </summary>
internal static class LzmaEncoder
{
    private const int HashBits = 16, NoPosition = -1, MaxChunk = 1 << 21, Slack = 64;

    /// <summary>Enough for data that cannot be compressed.</summary>
    internal static long MaxBytes(int length) => length + 3L * (length / 65536 + 1) + 128 + (1 << 16);

    /// <param name="level">0 to 9: how long to look for matches.</param>
    /// <param name="delta">The delta filter's distance.</param>
    internal static int Encode(ReadOnlySpan<byte> source, Span<byte> target, int level, int delta)
    {
        byte[] filtered = ArrayPool<byte>.Shared.Rent(Math.Max(source.Length, 1));
        try
        {
            TiffCodec.DifferenceBytes(source, filtered, delta);
            return Encode(filtered.AsSpan(0, source.Length), source.Length, target, level, delta);
        }
        finally { ArrayPool<byte>.Shared.Return(filtered); }
    }

    private static int Encode(ReadOnlySpan<byte> data, int length, Span<byte> target, int level, int delta)
    {
        LzmaDecoder.Magic.CopyTo(target);
        target[6] = target[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(target[8..], Crc32.HashToUInt32(target.Slice(6, 2)));
        // Block header: two filters, the delta filter with its distance and LZMA2 with the size of its dictionary.
        Span<byte> header = target.Slice(12, 12);
        int bits = Math.Clamp(BitOperations.Log2((uint)Math.Max(length - 1, 1)) + 1, 12, 31);
        ReadOnlySpan<byte> fields = [2, 1, 3, 1, (byte)(delta - 1), 0x21, 1, (byte)((bits - 12) * 2)];
        fields.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], Crc32.HashToUInt32(header[..8]));
        int at = 24;

        int[] head = ArrayPool<int>.Shared.Rent(1 << HashBits), short2 = ArrayPool<int>.Shared.Rent(1 << 16), chain = ArrayPool<int>.Shared.Rent(Math.Max(length, 1));
        ushort[] model = ArrayPool<ushort>.Shared.Rent(LzmaModel.Size);
        byte[] packed = ArrayPool<byte>.Shared.Rent((1 << 16) + Slack);
        try
        {
            head.AsSpan(0, 1 << HashBits).Fill(NoPosition);
            short2.AsSpan(0, 1 << 16).Fill(NoPosition);
            Finder finder = new(data, head, short2, chain, 8 << Math.Clamp(level, 0, 9) / 2, level < 4 ? 32 : level < 7 ? 64 : 128);
            State state = new(model);
            bool dictionary = true, properties = true, reset = true;
            for (int from = 0; from < length;)
            {
                if (reset) state.Reset();
                RangeEncoder rc = new(packed);
                int to = state.Chunk(ref rc, ref finder, data, from), n = rc.Finish(), size = to - from;
                if (n < size)
                {
                    int control = 0x80 | (dictionary ? 3 : properties ? 2 : reset ? 1 : 0) << 5 | (size - 1) >> 16;
                    target[at] = (byte)control;
                    BinaryPrimitives.WriteUInt16BigEndian(target[(at + 1)..], (ushort)(size - 1));
                    BinaryPrimitives.WriteUInt16BigEndian(target[(at + 3)..], (ushort)(n - 1));
                    at += 5;
                    if (dictionary || properties) target[at++] = 2 * 45 + 3;
                    packed.AsSpan(0, n).CopyTo(target[at..]);
                    at += n;
                    dictionary = properties = reset = false;
                }
                else
                {
                    // Not smaller: stored, and the state starts anew after it.
                    for (int p = from; p < to;)
                    {
                        int part = Math.Min(to - p, 1 << 16);
                        target[at] = (byte)(dictionary ? 1 : 2);
                        BinaryPrimitives.WriteUInt16BigEndian(target[(at + 1)..], (ushort)(part - 1));
                        data.Slice(p, part).CopyTo(target[(at + 3)..]);
                        at += 3 + part;
                        p += part;
                        dictionary = false;
                    }
                    reset = true;
                }
                from = to;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(head);
            ArrayPool<int>.Shared.Return(short2);
            ArrayPool<int>.Shared.Return(chain);
            ArrayPool<ushort>.Shared.Return(model);
            ArrayPool<byte>.Shared.Return(packed);
        }
        target[at++] = 0;
        int unpadded = at - 12;
        while ((at & 3) != 0) target[at++] = 0;

        int index = at;
        target[at++] = 0;
        target[at++] = 1;
        Number(target, ref at, unpadded);
        Number(target, ref at, length);
        while ((at - index & 3) != 0) target[at++] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(target[at..], Crc32.HashToUInt32(target[index..at]));
        at += 4;
        Span<byte> footer = target.Slice(at, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..], (uint)((at - index) / 4 - 1));
        footer[8] = footer[9] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32.HashToUInt32(footer.Slice(4, 6)));
        (footer[10], footer[11]) = ((byte)'Y', (byte)'Z');
        return at + 12;

        static void Number(Span<byte> t, ref int at, int v)
        {
            for (; v >= 0x80; v >>= 7) t[at++] = (byte)(v | 0x80);
            t[at++] = (byte)v;
        }
    }

    /// <summary>A match, shorter by one than the next one in a list, or none when Length is 0. Distances start at 0.</summary>
    private readonly record struct Match(int Length, int Distance);

    /// <summary>Hash chains over the whole input.</summary>
    private ref struct Finder(ReadOnlySpan<byte> data, int[] head, int[] pairs, int[] chain, int depth, int nice)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        internal readonly int Nice => nice;

        private static uint Hash(uint four) => four * 2654435761u >> (32 - HashBits);

        /// <summary>
        /// Enters the position and finds ever longer matches, each with its shortest distance. All positions must be entered in order.
        /// </summary>
        internal int Find(int at, Span<Match> found)
        {
            ReadOnlySpan<byte> s = _data[at..];
            if (s.Length < 4) return 0;
            int n = 0, best = 1, limit = Math.Min(s.Length, LzmaModel.MaxMatch);
            uint four = BinaryPrimitives.ReadUInt32LittleEndian(s);
            ref int pair = ref pairs[(ushort)four];
            int last = pair;
            pair = at;
            ref int first = ref head[Hash(four)];
            int p = first;
            chain[at] = p;
            first = at;
            if (last < 0) return 0;
            if (last != p)
            {
                best = s[..limit].CommonPrefixLength(_data.Slice(last, limit));
                found[n++] = new(best, at - last - 1);
            }
            for (int tries = depth; p >= 0 && tries > 0 && best < limit; tries--, p = chain[p])
            {
                if (_data[p + best] != s[best] || BinaryPrimitives.ReadUInt32LittleEndian(_data[p..]) != four) continue;
                int length = 4 + s[4..limit].CommonPrefixLength(_data.Slice(p + 4, limit - 4));
                if (length <= best) continue;
                best = length;
                found[n++] = new(best, at - p - 1);
                if (best >= nice || n == found.Length) break;
            }
            return n;
        }

        internal readonly void Enter(int at)
        {
            if (_data.Length - at < 4) return;
            uint four = BinaryPrimitives.ReadUInt32LittleEndian(_data[at..]);
            pairs[(ushort)four] = at;
            ref int first = ref head[Hash(four)];
            chain[at] = first;
            first = at;
        }
    }

    private ref struct State(ushort[] model)
    {
        private int _state, _pending;
        private readonly int[] _reps = new int[4];
        private readonly Match[] _now = new Match[64], _next = new Match[64];
        /// <summary>_next holds the matches of the next position.</summary>
        private bool _known;

        internal void Reset()
        {
            model.AsSpan(0, LzmaModel.Size).Fill(LzmaModel.Even);
            _state = 0;
            _reps.AsSpan().Clear();
        }

        /// <summary>Codes from a position until a limit of LZMA2 chunks comes near. Returns where the next chunk starts.</summary>
        internal int Chunk(ref RangeEncoder rc, ref Finder finder, ReadOnlySpan<byte> data, int at)
        {
            Span<ushort> p = model.AsSpan(0, LzmaModel.Size);
            Span<int> reps = _reps;
            Span<Match> now = _now, next = _next;
            int end = (int)Math.Min(data.Length, at + (long)MaxChunk - LzmaModel.MaxMatch);
            while (at < end && rc.Pending < (1 << 16) - Slack)
            {
                int count = _pending;
                if (_known) next[..count].CopyTo(now);
                else count = finder.Find(at, now);
                _known = false;
                ReadOnlySpan<byte> s = data[at..];
                int longest = Math.Min(s.Length, LzmaModel.MaxMatch), rep = -1, length = Choose(ref finder, data, at, now[..count], reps, ref rep, out int distance);
                int ps = at & 3, state = _state;
                ref ushort isMatch = ref p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps];
                if (length < LzmaModel.MinMatch)
                {
                    rc.Bit(ref isMatch, 0);
                    Literal(ref rc, p, data, at, state, reps[0]);
                    _state = LzmaModel.AfterLiteral(state);
                    if (!_known) (_pending, _known) = at + 1 < data.Length ? (finder.Find(at + 1, next), true) : (0, false);
                    at++;
                    continue;
                }
                rc.Bit(ref isMatch, 1);
                if (rep >= 0)
                {
                    rc.Bit(ref p[LzmaModel.IsRep + state], 1);
                    rc.Bit(ref p[LzmaModel.IsRep0 + state], rep > 0 ? 1 : 0);
                    if (rep == 0) rc.Bit(ref p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps], 1);
                    else
                    {
                        rc.Bit(ref p[LzmaModel.IsRep1 + state], rep > 1 ? 1 : 0);
                        if (rep > 1) rc.Bit(ref p[LzmaModel.IsRep2 + state], rep - 2);
                        int used = reps[rep];
                        reps[..rep].CopyTo(reps[1..]);
                        reps[0] = used;
                    }
                    Length(ref rc, p.Slice(LzmaModel.RepLength, LzmaModel.LengthSize), ps, length);
                    _state = LzmaModel.AfterRep(state);
                }
                else
                {
                    rc.Bit(ref p[LzmaModel.IsRep + state], 0);
                    Length(ref rc, p.Slice(LzmaModel.MatchLength, LzmaModel.LengthSize), ps, length);
                    Distance(ref rc, p, length, (uint)distance);
                    reps[..3].CopyTo(reps[1..]);
                    reps[0] = distance;
                    _state = LzmaModel.AfterMatch(state);
                }
                // Looking ahead has entered one position more.
                for (int i = _known ? 2 : 1; i < length; i++) finder.Enter(at + i);
                _known = false;
                at += length;
            }
            return at;
        }

        /// <summary>lzma_lzma_optimum_fast(): the length to code, below 2 for a literal, and a repeated or a new distance.</summary>
        private int Choose(ref Finder finder, ReadOnlySpan<byte> data, int at, ReadOnlySpan<Match> matches, ReadOnlySpan<int> reps, ref int rep, out int distance)
        {
            distance = 0;
            ReadOnlySpan<byte> s = data[at..];
            int limit = Math.Min(s.Length, LzmaModel.MaxMatch), nice = finder.Nice, repeated = 0;
            if (limit < 2) return 1;
            s = s[..limit];
            for (int i = 0; i < reps.Length; i++)
            {
                int from = at - reps[i] - 1;
                if (from < 0 || data[from] != s[0] || data[from + 1] != s[1]) continue;
                int n = s.CommonPrefixLength(data.Slice(from, limit));
                if (n >= nice) { rep = i; return n; }
                if (n > repeated) (repeated, rep) = (n, i);
            }
            int length = 0;
            if (matches.Length > 0)
            {
                (length, distance) = matches[^1];
                if (length >= nice) { rep = -1; return length; }
                while (matches.Length > 1 && length == matches[^2].Length + 1 && MuchNearer(matches[^2].Distance, distance))
                {
                    matches = matches[..^1];
                    (length, distance) = matches[^1];
                }
                if (length == 2 && distance >= 0x80) length = 1;
            }
            if (repeated >= 2 && (repeated + 1 >= length || repeated + 2 >= length && distance > 1 << 9 || repeated + 3 >= length && distance > 1 << 15)) return repeated;
            rep = -1;
            if (length < 2 || limit <= 2) return 1;

            // A literal first may give something better.
            _pending = finder.Find(at + 1, _next);
            _known = true;
            if (_pending > 0)
            {
                Match m = _next[_pending - 1];
                if (m.Length >= length && m.Distance < distance || m.Length == length + 1 && !MuchNearer(distance, m.Distance) || m.Length > length + 1
                    || m.Length + 1 >= length && length >= 3 && MuchNearer(m.Distance, distance)) return 1;
            }
            int least = Math.Min(Math.Max(2, length - 1), limit - 1);
            foreach (int r in reps)
                if (at - r >= 0 && s.Slice(1, least).SequenceEqual(data.Slice(at - r, least))) return 1;
            return length;
        }

        private static bool MuchNearer(int near, int far) => far >> 7 > near;

        private static void Literal(ref RangeEncoder rc, Span<ushort> p, ReadOnlySpan<byte> data, int at, int state, int rep)
        {
            int before = at > 0 ? data[at - 1] : 0, symbol = data[at] | 0x100;
            Span<ushort> literal = p.Slice(LzmaModel.Literals + 0x300 * (before >> 5), 0x300);
            int m = 1;
            if (state >= 7)
            {
                // The byte after the last match tells what this one is not.
                int match = data[at - rep - 1], offset = 0x100;
                for (int i = 7; i >= 0; i--)
                {
                    match <<= 1;
                    int bit = symbol >> i & 1, expected = match & offset;
                    rc.Bit(ref literal[offset + expected + m], bit);
                    m = m << 1 | bit;
                    if (expected >> 8 != bit) offset = 0;
                    if (offset != 0) continue;
                    for (i--; i >= 0; i--)
                    {
                        bit = symbol >> i & 1;
                        rc.Bit(ref literal[m], bit);
                        m = m << 1 | bit;
                    }
                }
                return;
            }
            for (int i = 7; i >= 0; i--)
            {
                int bit = symbol >> i & 1;
                rc.Bit(ref literal[m], bit);
                m = m << 1 | bit;
            }
        }

        private static void Length(ref RangeEncoder rc, Span<ushort> p, int ps, int length)
        {
            length -= LzmaModel.MinMatch;
            rc.Bit(ref p[0], length < 8 ? 0 : 1);
            if (length < 8) { rc.Tree(p.Slice(LzmaModel.LengthLow + 8 * ps, 8), 3, length); return; }
            rc.Bit(ref p[1], length < 16 ? 0 : 1);
            if (length < 16) rc.Tree(p.Slice(LzmaModel.LengthMiddle + 8 * ps, 8), 3, length - 8);
            else rc.Tree(p.Slice(LzmaModel.LengthHigh, 256), 8, length - 16);
        }

        private static void Distance(ref RangeEncoder rc, Span<ushort> p, int length, uint distance)
        {
            int top = distance < 4 ? 0 : BitOperations.Log2(distance), slot = distance < 4 ? (int)distance : 2 * top + (int)(distance >> (top - 1) & 1);
            rc.Tree(p.Slice(LzmaModel.Slots + 64 * Math.Min(length - LzmaModel.MinMatch, 3), 64), 6, slot);
            if (slot < 4) return;
            int bits = (slot >> 1) - 1;
            uint start = (uint)(2 | slot & 1) << bits, rest = distance - start;
            if (slot < 14) rc.ReverseTree(p.Slice(LzmaModel.Special + (int)start - slot, 1 << bits), bits, rest);
            else
            {
                rc.Direct(rest >> 4, bits - 4);
                rc.ReverseTree(p.Slice(LzmaModel.Align, 16), 4, rest & 15);
            }
        }
    }

    private ref struct RangeEncoder(Span<byte> target)
    {
        private readonly Span<byte> _target = target;
        private ulong _low;
        private uint _range = uint.MaxValue;
        private int _at, _waiting = 1;
        private byte _cache;

        /// <summary>Bytes needed if the chunk ended here.</summary>
        internal readonly int Pending => _at + _waiting + 4;

        private void Shift()
        {
            if ((uint)_low < 0xFF000000 || _low >> 32 != 0)
            {
                byte carry = (byte)(_low >> 32);
                do
                {
                    _target[_at++] = (byte)(_cache + carry);
                    _cache = 0xFF;
                } while (--_waiting != 0);
                _cache = (byte)(_low >> 24);
            }
            _waiting++;
            _low = (_low & 0x00FFFFFF) << 8;
        }

        internal void Bit(ref ushort p, int bit)
        {
            uint probability = p, bound = (_range >> 11) * probability;
            if (bit == 0)
            {
                _range = bound;
                p = (ushort)(probability + ((2048 - probability) >> 5));
            }
            else
            {
                _low += bound;
                _range -= bound;
                p = (ushort)(probability - (probability >> 5));
            }
            if (_range < 1u << 24)
            {
                _range <<= 8;
                Shift();
            }
        }

        internal void Tree(Span<ushort> p, int bits, int value)
        {
            int m = 1;
            for (int i = bits - 1; i >= 0; i--)
            {
                int bit = value >> i & 1;
                Bit(ref p[m], bit);
                m = m << 1 | bit;
            }
        }

        internal void ReverseTree(Span<ushort> p, int bits, uint value)
        {
            int m = 1;
            for (int i = 0; i < bits; i++)
            {
                int bit = (int)(value >> i & 1);
                Bit(ref p[m], bit);
                m = m << 1 | bit;
            }
        }

        internal void Direct(uint value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                _range >>= 1;
                if ((value >> i & 1) != 0) _low += _range;
                if (_range >= 1u << 24) continue;
                _range <<= 8;
                Shift();
            }
        }

        internal int Finish()
        {
            for (int i = 0; i < 5; i++) Shift();
            return _at;
        }
    }
}
