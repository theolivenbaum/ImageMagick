using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Writes .xz streams with one block of LZMA2, byte for byte as liblzma 5.4 does for the presets 0 to 9. This is a port of its
/// encoder (lz_encoder_mf.c, lzma_encoder*.c, lzma2_encoder.c), which Igor Pavlov and Lasse Collin put into the public domain.
/// </summary>
internal sealed class LzmaEncoder
{
    /// <summary>Most symbols that are chosen at once; bytes in a chunk; and what is read beyond the end of the data.</summary>
    private const int Options = 1 << 12, MaxChunk = 1 << 16, MaxChunkSource = 1 << 21, Slack = 8;
    private const int Literal = -1, Reps = 4, Hash2 = 1 << 10, Hash3 = 1 << 16;
    private const uint Infinite = 1u << 30;

    private static readonly uint[] s_crc = CrcTable();
    private static readonly byte[] s_prices = PriceTable();
    private static LzmaEncoder? s_cached;

    /// <summary>Enough for data that cannot be compressed.</summary>
    internal static long MaxBytes(int length) => length + 3L * (length / 32768 + 1) + 192 + MaxChunk;

    /// <param name="level">The preset, 0 to 9.</param>
    /// <param name="delta">The distance of the delta filter; 0 to leave it out.</param>
    /// <param name="sha">Ends the block with a SHA-256 of the contents.</param>
    internal static int Encode(ReadOnlySpan<byte> source, Span<byte> target, int level, int delta, bool sha = false)
    {
        LzmaEncoder encoder = Interlocked.Exchange(ref s_cached, null) ?? new();
        byte[] filtered = ArrayPool<byte>.Shared.Rent(source.Length + Slack);
        try
        {
            if (delta > 0) TiffCodec.DifferenceBytes(source, filtered, delta);
            else source.CopyTo(filtered);
            filtered.AsSpan(source.Length, Slack).Clear();
            return encoder.Stream(source, filtered, target, level, delta, sha);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(filtered);
            s_cached = encoder;
        }
    }

    private int Stream(ReadOnlySpan<byte> source, byte[] data, Span<byte> target, int level, int delta, bool sha)
    {
        level = Math.Clamp(level, 0, 9);
        LzmaDecoder.Magic.CopyTo(target);
        target[6] = 0;
        target[7] = (byte)(sha ? 10 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(target[8..], Crc32.HashToUInt32(target.Slice(6, 2)));
        // Block header: one or two filters, the delta filter with its distance and LZMA2 with the size of its dictionary.
        ReadOnlySpan<byte> powers = [18, 20, 21, 22, 22, 23, 23, 24, 25, 26];
        byte size = (byte)((powers[level] - 12) * 2);
        ReadOnlySpan<byte> fields = delta > 0 ? [2, 1, 3, 1, (byte)(delta - 1), 0x21, 1, size] : [2, 0, 0x21, 1, size, 0, 0, 0];
        fields.CopyTo(target[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(target[20..], Crc32.HashToUInt32(target.Slice(12, 8)));
        int length = source.Length, at = 24 + Block(data, length, target[24..], level, 1 << powers[level]), unpadded = at - 12;
        while ((at & 3) != 0) target[at++] = 0;
        if (sha)
        {
            SHA256.HashData(source, target[at..]);
            at += 32;
            unpadded += 32;
        }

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
        footer[8] = target[6];
        footer[9] = target[7];
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32.HashToUInt32(footer.Slice(4, 6)));
        (footer[10], footer[11]) = ((byte)'Y', (byte)'Z');
        return at + 12;

        static void Number(Span<byte> t, ref int at, int v)
        {
            for (; v >= 0x80; v >>= 7) t[at++] = (byte)(v | 0x80);
            t[at++] = (byte)v;
        }
    }

    /// <summary>The LZMA2 chunks: lzma2_encode()</summary>
    private int Block(byte[] data, int length, Span<byte> target, int level, int dictionary)
    {
        ReadOnlySpan<byte> depths = [4, 8, 24, 48];
        _data = data;
        _length = length;
        _read = _ahead = 0;
        _fast = level < 4;
        _tree = !_fast;
        _three = level == 0;
        _nice = level switch { 0 or 1 => 128, 2 or 3 => 273, 4 => 16, 5 => 32, _ => 64 };
        _depth = _fast ? depths[level] : 16 + _nice / 2;
        _cycle = (uint)dictionary + 1;
        _slots = 2 * BitOperations.Log2((uint)dictionary);
        _lengths = _nice + 1 - LzmaModel.MinMatch;
        // The original's masks, so that the same strings share a list.
        _mask = Math.Max((uint)dictionary / 2 - 1, 0xFFFF);
        if (_mask > 1 << 24) _mask = _three ? (1u << 24) - 1 : _mask >> 1;
        int entries = Math.Min(length, dictionary + 1);
        // A short text gets a table of its own size, with keys: clearing one of megabytes takes longer than the rest.
        int bits = Math.Max(BitOperations.Log2((uint)Math.Max(length, 1)) + 2, 8);
        _keyShift = bits < 31 && 1L << bits < _mask + 1L ? 32 - bits : 0;
        int heads = _keyShift != 0 ? 1 << bits : (int)_mask + 1;
        _heads = ArrayPool<uint>.Shared.Rent(heads);
        _keys = _keyShift != 0 ? ArrayPool<uint>.Shared.Rent(heads) : [];
        _links = ArrayPool<uint>.Shared.Rent(Math.Max(_tree ? 2 * entries : entries, 1));
        byte[] packed = ArrayPool<byte>.Shared.Rent(MaxChunk + 16);
        try
        {
            _heads.AsSpan(0, heads).Clear();
            if (_keyShift != 0) _keys.AsSpan(0, heads).Clear();
            _short.AsSpan().Clear();
            int at = 0;
            bool started = false, properties = true, reset = true;
            while (_read - _ahead < length)
            {
                if (reset) Reset();
                RangeEncoder rc = new(packed);
                int from = _read - _ahead;
                Chunk(ref rc, from);
                int n = rc.Finish(), size = _read - _ahead - from;
                if (n < size)
                {
                    target[at] = (byte)(0x80 | (!started ? 3 : properties ? 2 : reset ? 1 : 0) << 5 | (size - 1) >> 16);
                    BinaryPrimitives.WriteUInt16BigEndian(target[(at + 1)..], (ushort)(size - 1));
                    BinaryPrimitives.WriteUInt16BigEndian(target[(at + 3)..], (ushort)(n - 1));
                    at += 5;
                    if (properties) target[at++] = 2 * 45 + 3;
                    packed.AsSpan(0, n).CopyTo(target[at..]);
                    at += n;
                    properties = reset = false;
                }
                else
                {
                    // Not smaller: stored, together with what has been looked at, and the state starts anew after it.
                    size += _ahead;
                    _ahead = 0;
                    target[at] = (byte)(started ? 2 : 1);
                    BinaryPrimitives.WriteUInt16BigEndian(target[(at + 1)..], (ushort)(size - 1));
                    data.AsSpan(from, size).CopyTo(target[(at + 3)..]);
                    at += 3 + size;
                    reset = true;
                }
                started = true;
            }
            target[at++] = 0;
            return at;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(_heads);
            if (_keyShift != 0) ArrayPool<uint>.Shared.Return(_keys);
            ArrayPool<uint>.Shared.Return(_links);
            ArrayPool<byte>.Shared.Return(packed);
            _heads = _keys = _links = [];
            _data = [];
        }
    }

    // The match finders: lz_encoder_mf.c

    private byte[] _data = [];
    private int _length, _read, _ahead, _nice, _depth, _keyShift;
    private bool _fast, _tree, _three;
    private uint _mask, _cycle;
    private uint[] _heads = [], _keys = [], _links = [];
    private readonly uint[] _short = new uint[Hash2 + Hash3];

    /// <summary>A match, shorter than the next one in a list. Distances start at 0.</summary>
    private struct Match { internal int Length, Distance; }

    private static uint[] CrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1;
            table[i] = c;
        }
        return table;
    }

    /// <summary>The bytes from <paramref name="length"/> on that are the same at both places.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Extend(ReadOnlySpan<byte> data, int a, int b, int length, int limit)
    {
        while (length < limit)
        {
            ulong x = BinaryPrimitives.ReadUInt64LittleEndian(data[(a + length)..]) ^ BinaryPrimitives.ReadUInt64LittleEndian(data[(b + length)..]);
            if (x != 0) return Math.Min(length + (BitOperations.TrailingZeroCount(x) >> 3), limit);
            length += 8;
        }
        return limit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref uint Head(uint hash)
    {
        if (_keyShift == 0) return ref _heads[hash];
        uint[] keys = _keys;
        uint i = hash * 2654435761u >> _keyShift;
        while (keys[i] != hash + 1)
        {
            if (keys[i] == 0)
            {
                keys[i] = hash + 1;
                break;
            }
            if (++i >= 1u << 32 - _keyShift) i = 0;
        }
        return ref _heads[i];
    }

    /// <summary>lzma_mf_find() of HC3, HC4 and BT4: enters the next position. Returns the longest length.</summary>
    private int Find(Span<Match> found, out int count)
    {
        ReadOnlySpan<byte> data = _data;
        int at = _read++, rest = _length - at, limit = Math.Min(rest, _nice);
        _ahead++;
        count = 0;
        if (limit < (_three ? 3 : 4)) return 0;
        uint pos = (uint)at + _cycle, four = BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
        uint temp = s_crc[(byte)four] ^ (byte)(four >> 8), delta2, head;
        uint[] small = _short;
        int best;
        ref uint two = ref small[temp & Hash2 - 1];
        delta2 = pos - two;
        two = pos;
        temp ^= (four >> 16 & 0xFF) << 8;
        if (_three)
        {
            ref uint first = ref Head(temp & _mask);
            head = first;
            first = pos;
            best = 2;
            if (delta2 < _cycle && data[at - (int)delta2] == (byte)four)
            {
                best = Extend(data, at, at - (int)delta2, 2, limit);
                found[0] = new() { Length = best, Distance = (int)delta2 - 1 };
                count = 1;
            }
        }
        else
        {
            ref uint three = ref small[Hash2 + (temp & Hash3 - 1)];
            uint delta3 = pos - three;
            three = pos;
            ref uint first = ref Head((temp ^ s_crc[four >> 24] << 5) & _mask);
            head = first;
            first = pos;
            best = 1;
            if (delta2 < _cycle && data[at - (int)delta2] == (byte)four)
            {
                best = 2;
                found[0] = new() { Length = 2, Distance = (int)delta2 - 1 };
                count = 1;
            }
            if (delta2 != delta3 && delta3 < _cycle && data[at - (int)delta3] == (byte)four)
            {
                best = 3;
                found[count++].Distance = (int)delta3 - 1;
                delta2 = delta3;
            }
            if (count != 0) found[count - 1].Length = best = Extend(data, at, at - (int)delta2, best, limit);
        }
        if (count != 0 && best == limit)
        {
            if (_tree) Insert(at, limit, pos, head, default, 0, 0);
            else _links[Cyclic(at)] = head;
        }
        else
        {
            if (!_three && best < 3) best = 3;
            count = _tree ? Insert(at, limit, pos, head, found, count, best) : Chain(at, limit, pos, head, found, count, best);
        }
        if (count == 0) return 0;
        best = found[count - 1].Length;
        return best == _nice ? Extend(data, at, at - found[count - 1].Distance - 1, best, Math.Min(rest, LzmaModel.MaxMatch)) : best;
    }

    private uint Cyclic(int at) => (uint)at < _cycle ? (uint)at : (uint)at % _cycle;

    /// <summary>mf_skip(): enters positions without asking for matches.</summary>
    private void Skip(int amount)
    {
        ReadOnlySpan<byte> data = _data;
        uint[] small = _short;
        _ahead += amount;
        for (int end = _read + amount; _read < end;)
        {
            int at = _read++, limit = Math.Min(_length - at, _nice);
            if (limit < (_three ? 3 : 4)) continue;
            uint pos = (uint)at + _cycle, four = BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
            uint temp = s_crc[(byte)four] ^ (byte)(four >> 8);
            small[temp & Hash2 - 1] = pos;
            temp ^= (four >> 16 & 0xFF) << 8;
            if (!_three)
            {
                small[Hash2 + (temp & Hash3 - 1)] = pos;
                temp ^= s_crc[four >> 24] << 5;
            }
            ref uint first = ref Head(temp & _mask);
            uint head = first;
            first = pos;
            if (_tree) Insert(at, limit, pos, head, default, 0, 0);
            else _links[Cyclic(at)] = head;
        }
    }

    /// <summary>hc_find_func()</summary>
    private int Chain(int at, int limit, uint pos, uint candidate, Span<Match> found, int count, int best)
    {
        ReadOnlySpan<byte> data = _data;
        uint[] links = _links;
        uint cycle = _cycle, cyclic = Cyclic(at);
        links[cyclic] = candidate;
        for (int depth = _depth; ;)
        {
            uint delta = pos - candidate;
            if (depth-- == 0 || delta >= cycle) return count;
            int p = at - (int)delta;
            candidate = links[cyclic - delta + (delta > cyclic ? cycle : 0)];
            if (data[p + best] != data[at + best] || data[p] != data[at]) continue;
            int length = Extend(data, p, at, 1, limit);
            if (length <= best) continue;
            best = length;
            found[count++] = new() { Length = length, Distance = (int)delta - 1 };
            if (length == limit) return count;
        }
    }

    /// <summary>bt_find_func(), and bt_skip_func() when there is no room for matches.</summary>
    private int Insert(int at, int limit, uint pos, uint candidate, Span<Match> found, int count, int best)
    {
        ReadOnlySpan<byte> data = _data;
        uint[] links = _links;
        uint cycle = _cycle, cyclic = Cyclic(at), less = 2 * cyclic, more = less + 1;
        int lengthLess = 0, lengthMore = 0, depth = _depth;
        while (true)
        {
            uint delta = pos - candidate;
            if (depth-- == 0 || delta >= cycle)
            {
                links[more] = links[less] = 0;
                return count;
            }
            uint pair = 2 * (cyclic - delta + (delta > cyclic ? cycle : 0));
            int p = at - (int)delta, length = Math.Min(lengthLess, lengthMore);
            // This also compares the byte that the original looks at first.
            length = Extend(data, p, at, length, limit);
            if (length > best || length == limit)
            {
                if (!found.IsEmpty && length > best)
                {
                    best = length;
                    found[count++] = new() { Length = length, Distance = (int)delta - 1 };
                }
                if (length == limit)
                {
                    links[less] = links[pair];
                    links[more] = links[pair + 1];
                    return count;
                }
            }
            if (data[p + length] < data[at + length])
            {
                links[less] = candidate;
                less = pair + 1;
                candidate = links[less];
                lengthLess = length;
            }
            else
            {
                links[more] = candidate;
                more = pair;
                candidate = links[more];
                lengthMore = length;
            }
        }
    }

    // Coding of symbols: lzma_encoder.c

    [InlineArray(Reps)]
    private struct Distances { private int _first; }

    private readonly ushort[] _model = new ushort[LzmaModel.Size];
    private readonly Match[] _matches = new Match[LzmaModel.MaxMatch + 1];
    private int _matchCount, _longest;
    private Distances _reps;
    private int _state;

    // Prices of lengths, for matches and repeated ones and each of four positions.
    private const int LengthPrices = 272;
    private readonly uint[] _lengthPrices = new uint[2 * 4 * LengthPrices], _slotPrices = new uint[4 * 64], _distancePrices = new uint[4 * 128], _alignPrices = new uint[16];
    private readonly int[] _lengthCounters = new int[2 * 4];
    private int _matchPriceCount, _alignPriceCount, _lengths, _slots, _optionEnd, _option;

    private void Reset()
    {
        _model.AsSpan().Fill(LzmaModel.Even);
        _state = 0;
        _reps = default;
        if (!_fast) for (int i = 0; i < 8; i++) PriceLengths(i);
        _matchPriceCount = _alignPriceCount = int.MaxValue / 2;
        _optionEnd = _option = 0;
    }

    /// <summary>lzma_lzma_encode(): codes until a limit of LZMA2 chunks comes near.</summary>
    private void Chunk(ref RangeEncoder rc, int from)
    {
        Cancellation.Check();
        Span<ushort> p = _model;
        ReadOnlySpan<byte> data = _data;
        long end = (long)from + MaxChunkSource - LzmaModel.MaxMatch;
        if (from == 0)
        {
            // The first symbol is always a literal.
            Skip(1);
            _ahead = 0;
            rc.Bit(ref p[LzmaModel.IsMatch], 0);
            rc.Tree(p.Slice(LzmaModel.Literals, 0x100), 8, data[0]);
        }
        while (true)
        {
            int at = _read - _ahead;
            if (at >= end || rc.Pending >= MaxChunk - Options - 1 || _read >= _length && _ahead == 0) return;
            int back, length;
            if (_fast) ChooseFast(out back, out length);
            else ChooseNormal(at, out back, out length);
            int ps = at & 3, state = _state;
            ref ushort isMatch = ref p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps];
            _ahead -= length;
            if (back == Literal)
            {
                rc.Bit(ref isMatch, 0);
                CodeLiteral(ref rc, p, data, at, state);
                _state = LzmaModel.AfterLiteral(state);
                continue;
            }
            rc.Bit(ref isMatch, 1);
            if (back >= Reps)
            {
                rc.Bit(ref p[LzmaModel.IsRep + state], 0);
                CodeLength(ref rc, p, 0, ps, length);
                CodeDistance(ref rc, p, length, (uint)(back - Reps));
                _reps[3] = _reps[2];
                _reps[2] = _reps[1];
                _reps[1] = _reps[0];
                _reps[0] = back - Reps;
                _matchPriceCount++;
                _state = LzmaModel.AfterMatch(state);
                continue;
            }
            rc.Bit(ref p[LzmaModel.IsRep + state], 1);
            rc.Bit(ref p[LzmaModel.IsRep0 + state], back > 0 ? 1 : 0);
            if (back == 0) rc.Bit(ref p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps], length != 1 ? 1 : 0);
            else
            {
                rc.Bit(ref p[LzmaModel.IsRep1 + state], back > 1 ? 1 : 0);
                if (back > 1) rc.Bit(ref p[LzmaModel.IsRep2 + state], back - 2);
                int distance = _reps[back];
                for (int i = back; i > 0; i--) _reps[i] = _reps[i - 1];
                _reps[0] = distance;
            }
            if (length == 1) _state = LzmaModel.AfterShortRep(state);
            else
            {
                CodeLength(ref rc, p, 1, ps, length);
                _state = LzmaModel.AfterRep(state);
            }
        }
    }

    private void CodeLiteral(ref RangeEncoder rc, Span<ushort> p, ReadOnlySpan<byte> data, int at, int state)
    {
        Span<ushort> literal = p.Slice(LzmaModel.Literals + 0x300 * (data[at - 1] >> 5), 0x300);
        int symbol = data[at];
        if (state < 7)
        {
            rc.Tree(literal[..0x100], 8, symbol);
            return;
        }
        // The byte after the last match tells what this one is not.
        int match = data[at - _reps[0] - 1], offset = 0x100;
        symbol |= 0x100;
        do
        {
            match <<= 1;
            rc.Bit(ref literal[offset + (match & offset) + (symbol >> 8)], symbol >> 7 & 1);
            symbol <<= 1;
            offset &= ~(match ^ symbol);
        } while (symbol < 1 << 16);
    }

    private void CodeLength(ref RangeEncoder rc, Span<ushort> model, int kind, int ps, int length)
    {
        // The original stores the symbol before it changes the probabilities.
        if (!_fast && --_lengthCounters[kind * 4 + ps] == 0) PriceLengths(kind * 4 + ps);
        Span<ushort> p = model.Slice(LzmaModel.MatchLength + kind * LzmaModel.LengthSize, LzmaModel.LengthSize);
        length -= LzmaModel.MinMatch;
        rc.Bit(ref p[0], length < 8 ? 0 : 1);
        if (length < 8) { rc.Tree(p.Slice(LzmaModel.LengthLow + 8 * ps, 8), 3, length); return; }
        rc.Bit(ref p[1], length < 16 ? 0 : 1);
        if (length < 16) rc.Tree(p.Slice(LzmaModel.LengthMiddle + 8 * ps, 8), 3, length - 8);
        else rc.Tree(p.Slice(LzmaModel.LengthHigh, 256), 8, length - 16);
    }

    private static int SlotOf(uint distance)
    {
        if (distance < 4) return (int)distance;
        int top = BitOperations.Log2(distance);
        return 2 * top + (int)(distance >> top - 1 & 1);
    }

    private void CodeDistance(ref RangeEncoder rc, Span<ushort> p, int length, uint distance)
    {
        int slot = SlotOf(distance);
        rc.Tree(p.Slice(LzmaModel.Slots + 64 * Math.Min(length - LzmaModel.MinMatch, 3), 64), 6, slot);
        if (slot < 4) return;
        int bits = (slot >> 1) - 1;
        uint start = (uint)(2 | slot & 1) << bits, rest = distance - start;
        if (slot < 14) rc.ReverseTree(p.Slice(LzmaModel.Special + (int)start - slot, 1 << bits), bits, rest);
        else
        {
            rc.Direct(rest >> 4, bits - 4);
            rc.ReverseTree(p.Slice(LzmaModel.Align, 16), 4, rest & 15);
            _alignPriceCount++;
        }
    }

    // lzma_encoder_optimum_fast.c

    private bool TwoDiffer(ReadOnlySpan<byte> data, int a, int b)
        => BinaryPrimitives.ReadUInt16LittleEndian(data[a..]) != BinaryPrimitives.ReadUInt16LittleEndian(data[b..]);

    private void ChooseFast(out int back, out int length)
    {
        Span<Match> matches = _matches;
        int nice = _nice, main = _longest, count = _matchCount;
        if (_ahead == 0) main = Find(matches, out count);
        ReadOnlySpan<byte> data = _data;
        int at = _read - 1, available = Math.Min(_length - at, LzmaModel.MaxMatch), repeated = 0, rep = 0;
        (back, length) = (Literal, 1);
        if (available < 2) return;
        for (int i = 0; i < Reps; i++)
        {
            int from = at - _reps[i] - 1;
            if (TwoDiffer(data, at, from)) continue;
            int n = Extend(data, at, from, 2, available);
            if (n >= nice)
            {
                (back, length) = (i, n);
                Skip(n - 1);
                return;
            }
            if (n > repeated) (repeated, rep) = (n, i);
        }
        int distance = 0;
        if (main >= nice)
        {
            (back, length) = (matches[count - 1].Distance + Reps, main);
            Skip(main - 1);
            return;
        }
        if (main >= 2)
        {
            distance = matches[count - 1].Distance;
            while (count > 1 && main == matches[count - 2].Length + 1 && MuchNearer(matches[count - 2].Distance, distance))
            {
                count--;
                (main, distance) = (matches[count - 1].Length, matches[count - 1].Distance);
            }
            if (main == 2 && distance >= 0x80) main = 1;
        }
        if (repeated >= 2 && (repeated + 1 >= main || repeated + 2 >= main && distance > 1 << 9 || repeated + 3 >= main && distance > 1 << 15))
        {
            (back, length) = (rep, repeated);
            Skip(repeated - 1);
            return;
        }
        if (main < 2 || available <= 2) return;

        // A literal first may give something better.
        _longest = Find(matches, out _matchCount);
        if (_longest >= 2)
        {
            int next = matches[_matchCount - 1].Distance;
            if (_longest >= main && next < distance || _longest == main + 1 && !MuchNearer(distance, next) || _longest > main + 1
                || _longest + 1 >= main && main >= 3 && MuchNearer(next, distance)) return;
        }
        int least = Math.Max(2, main - 1);
        for (int i = 0; i < Reps; i++) if (Extend(data, at + 1, at - _reps[i], 0, least) == least) return;
        (back, length) = (distance + Reps, main);
        if (main > 2) Skip(main - 2);

        static bool MuchNearer(int near, int far) => far >> 7 > near;
    }

    // lzma_encoder_optimum_normal.c

    private struct Option
    {
        internal uint Price;
        internal int State, Previous, Back, Previous2, Back2;
        internal Distances Backs;
        /// <summary>A literal precedes; and another match before that.</summary>
        internal bool Literal, Match;
    }

    private readonly Option[] _options = new Option[Options + 1];

    private static byte[] PriceTable()
    {
        byte[] table = new byte[128];
        for (uint i = 8; i < 2048; i += 16)
        {
            uint w = i, bits = 0;
            for (int j = 0; j < 4; j++)
            {
                w *= w;
                bits <<= 1;
                for (; w >= 1 << 16; w >>= 1) bits++;
            }
            table[i >> 4] = (byte)((11 << 4) - 15 - bits);
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Zero(int p) => s_prices[p >> 4 & 127];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint One(int p) => s_prices[(p ^ 2047) >> 4 & 127];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bit(int p, int bit) => s_prices[(p ^ -bit & 2047) >> 4 & 127];

    private static uint PriceTree(ReadOnlySpan<ushort> p, int bits, int symbol)
    {
        uint price = 0;
        symbol += 1 << bits;
        do
        {
            int bit = symbol & 1;
            symbol >>= 1;
            price += Bit(p[symbol], bit);
        } while (symbol != 1);
        return price;
    }

    private static uint PriceReverse(ReadOnlySpan<ushort> p, int bits, int symbol)
    {
        uint price = 0;
        for (int m = 1; bits > 0; bits--, symbol >>= 1)
        {
            price += Bit(p[m], symbol & 1);
            m = m << 1 | symbol & 1;
        }
        return price;
    }

    private static uint PriceLiteral(ReadOnlySpan<ushort> model, int before, bool plain, int match, int symbol)
    {
        ReadOnlySpan<ushort> p = model.Slice(LzmaModel.Literals + 0x300 * (before >> 5), 0x300);
        uint price = 0;
        symbol |= 0x100;
        if (plain)
        {
            do
            {
                int bit = symbol & 1;
                symbol >>= 1;
                price += Bit(p[symbol], bit);
            } while (symbol != 1);
            return price;
        }
        int offset = 0x100;
        do
        {
            match <<= 1;
            price += Bit(p[offset + (match & offset) + (symbol >> 8)], symbol >> 7 & 1);
            symbol <<= 1;
            offset &= ~(match ^ symbol);
        } while (symbol < 1 << 16);
        return price;
    }

    /// <summary>length_update_prices()</summary>
    private void PriceLengths(int which)
    {
        ReadOnlySpan<ushort> p = _model.AsSpan(LzmaModel.MatchLength + (which >> 2) * LzmaModel.LengthSize, LzmaModel.LengthSize);
        Span<uint> prices = _lengthPrices.AsSpan(which * LengthPrices, _lengths);
        _lengthCounters[which] = _lengths;
        uint one = One(p[0]), low = Zero(p[0]), middle = one + Zero(p[1]), high = one + One(p[1]);
        int ps = which & 3;
        for (int i = 0; i < prices.Length; i++)
            prices[i] = i < 8 ? low + PriceTree(p.Slice(LzmaModel.LengthLow + 8 * ps, 8), 3, i)
                : i < 16 ? middle + PriceTree(p.Slice(LzmaModel.LengthMiddle + 8 * ps, 8), 3, i - 8)
                : high + PriceTree(p.Slice(LzmaModel.LengthHigh, 256), 8, i - 16);
    }

    private void PriceDistances()
    {
        ReadOnlySpan<ushort> p = _model;
        Span<uint> slots = _slotPrices, distances = _distancePrices;
        for (int s = 0; s < 4; s++)
        {
            for (int slot = 0; slot < _slots; slot++)
                slots[s * 64 + slot] = PriceTree(p.Slice(LzmaModel.Slots + 64 * s, 64), 6, slot) + (slot >= 14 ? (uint)((slot >> 1) - 1 - 4) << 4 : 0);
            slots.Slice(s * 64, 4).CopyTo(distances[(s * 128)..]);
        }
        for (int i = 4; i < 128; i++)
        {
            int slot = SlotOf((uint)i), bits = (slot >> 1) - 1, start = (2 | slot & 1) << bits;
            uint price = PriceReverse(p.Slice(LzmaModel.Special + start - slot, 1 << bits), bits, i - start);
            for (int s = 0; s < 4; s++) distances[s * 128 + i] = price + slots[s * 64 + slot];
        }
        _matchPriceCount = 0;
    }

    private void PriceAlign()
    {
        for (int i = 0; i < 16; i++) _alignPrices[i] = PriceReverse(_model.AsSpan(LzmaModel.Align, 16), 4, i);
        _alignPriceCount = 0;
    }

    private static uint PriceRep(ReadOnlySpan<ushort> p, int rep, int state, int ps)
    {
        if (rep == 0) return Zero(p[LzmaModel.IsRep0 + state]) + One(p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps]);
        uint price = One(p[LzmaModel.IsRep0 + state]);
        return rep == 1 ? price + Zero(p[LzmaModel.IsRep1 + state]) : price + One(p[LzmaModel.IsRep1 + state]) + Bit(p[LzmaModel.IsRep2 + state], rep - 2);
    }

    /// <summary>Price of a distance; that of the length is not in it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint PriceDistance(int distance, int length)
    {
        int s = Math.Min(length - LzmaModel.MinMatch, 3);
        return distance < 128 ? _distancePrices[s * 128 + distance] : _slotPrices[s * 64 + SlotOf((uint)distance)] + _alignPrices[distance & 15];
    }

    private void ChooseNormal(int position, out int back, out int length)
    {
        Span<Option> o = _options;
        if (_optionEnd != _option)
        {
            ref Option next = ref o[_option];
            (length, back) = (next.Previous - _option, next.Back);
            _option = next.Previous;
            return;
        }
        if (_ahead == 0)
        {
            if (_matchPriceCount >= 1 << 7) PriceDistances();
            if (_alignPriceCount >= 16) PriceAlign();
        }
        int end = Begin(position, out back, out length);
        if (end < 0) return;
        Distances reps = _reps;
        int current = 1;
        for (; current < end; current++)
        {
            _longest = Find(_matches, out _matchCount);
            if (_longest >= _nice) break;
            end = Continue(ref reps, end, current);
        }

        // backward()
        _optionEnd = current;
        int previous = o[current].Previous, memory = o[current].Back;
        do
        {
            if (o[current].Literal)
            {
                o[previous].Back = Literal;
                o[previous].Literal = false;
                o[previous].Previous = previous - 1;
                if (o[current].Match)
                {
                    o[previous - 1].Literal = false;
                    o[previous - 1].Previous = o[current].Previous2;
                    o[previous - 1].Back = o[current].Back2;
                }
            }
            (int at, int was) = (previous, memory);
            (memory, previous) = (o[at].Back, o[at].Previous);
            (o[at].Back, o[at].Previous) = (was, current);
            current = at;
        } while (current != 0);
        length = _option = o[0].Previous;
        back = o[0].Back;
    }

    /// <summary>helper1(): the choices at the first position. Negative when there is only one.</summary>
    private int Begin(int position, out int back, out int length)
    {
        Span<Option> o = _options;
        Span<Match> matches = _matches;
        ReadOnlySpan<ushort> p = _model;
        int main = _longest, count = _matchCount, nice = _nice;
        if (_ahead == 0) main = Find(matches, out count);
        ReadOnlySpan<byte> data = _data;
        int at = _read - 1, available = Math.Min(_length - at, LzmaModel.MaxMatch), rep = 0, state = _state, ps = position & 3;
        (back, length) = (Literal, 1);
        if (available < 2) return -1;
        Distances lengths = default;
        for (int i = 0; i < Reps; i++)
        {
            int from = at - _reps[i] - 1;
            if (TwoDiffer(data, at, from)) continue;
            lengths[i] = Extend(data, at, from, 2, available);
            if (lengths[i] > lengths[rep]) rep = i;
        }
        if (lengths[rep] >= nice)
        {
            (back, length) = (rep, lengths[rep]);
            Skip(length - 1);
            return -1;
        }
        if (main >= nice)
        {
            (back, length) = (matches[count - 1].Distance + Reps, main);
            Skip(main - 1);
            return -1;
        }
        int symbol = data[at], match = data[at - _reps[0] - 1];
        if (main < 2 && symbol != match && lengths[rep] < 2) return -1;
        o[0].State = state;
        int isMatch = p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps];
        ref Option one = ref o[1];
        one.Price = Zero(isMatch) + PriceLiteral(p, data[at - 1], state < 7, match, symbol);
        one.Back = Literal;
        one.Literal = false;
        uint matchPrice = One(isMatch), repPrice = matchPrice + One(p[LzmaModel.IsRep + state]);
        if (match == symbol)
        {
            uint price = repPrice + Zero(p[LzmaModel.IsRep0 + state]) + Zero(p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps]);
            if (price < one.Price) (one.Price, one.Back) = (price, 0);
        }
        int end = Math.Max(main, lengths[rep]);
        if (end < 2)
        {
            back = one.Back;
            return -1;
        }
        one.Previous = 0;
        o[0].Backs = _reps;
        for (int i = 2; i <= end; i++) o[i].Price = Infinite;
        ReadOnlySpan<uint> lengthPrices = _lengthPrices.AsSpan((4 + ps) * LengthPrices, LengthPrices);
        for (int i = 0; i < Reps; i++)
        {
            if (lengths[i] < 2) continue;
            uint price = repPrice + PriceRep(p, i, state, ps);
            for (int n = lengths[i]; n >= 2; n--) Offer(ref o[n], price + lengthPrices[n - 2], 0, i);
        }
        int from2 = lengths[0] >= 2 ? lengths[0] + 1 : 2;
        if (from2 <= main)
        {
            uint normal = matchPrice + Zero(p[LzmaModel.IsRep + state]);
            lengthPrices = _lengthPrices.AsSpan(ps * LengthPrices, LengthPrices);
            int i = 0;
            while (from2 > matches[i].Length) i++;
            for (int n = from2; ; n++)
            {
                int distance = matches[i].Distance;
                Offer(ref o[n], normal + PriceDistance(distance, n) + lengthPrices[n - 2], 0, distance + Reps);
                if (n == matches[i].Length && ++i == count) break;
            }
        }
        return end;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Offer(ref Option o, uint price, int previous, int back)
    {
        if (price >= o.Price) return;
        o.Price = price;
        o.Previous = previous;
        o.Back = back;
        o.Literal = false;
    }

    private static int Raise(Span<Option> o, int end, int to)
    {
        while (end < to) o[++end].Price = Infinite;
        return end;
    }

    /// <summary>helper2(): the choices at one of the next positions.</summary>
    private int Continue(ref Distances reps, int end, int current)
    {
        Span<Option> o = _options;
        ReadOnlySpan<ushort> p = _model;
        ReadOnlySpan<byte> data = _data;
        ReadOnlySpan<uint> repLengths = _lengthPrices.AsSpan(4 * LengthPrices, 4 * LengthPrices);
        int at = _read - 1, full = Math.Min(_length - at, Options - 1 - current), nice = _nice;
        ref Option here = ref o[current];
        int previous = here.Previous, state;
        if (here.Literal)
        {
            previous--;
            if (here.Match)
            {
                state = o[here.Previous2].State;
                state = here.Back2 < Reps ? LzmaModel.AfterRep(state) : LzmaModel.AfterMatch(state);
            }
            else state = o[previous].State;
            state = LzmaModel.AfterLiteral(state);
        }
        else state = o[previous].State;
        if (previous == current - 1) state = here.Back == 0 ? LzmaModel.AfterShortRep(state) : LzmaModel.AfterLiteral(state);
        else
        {
            int back;
            if (here.Literal && here.Match)
            {
                (previous, back) = (here.Previous2, here.Back2);
                state = LzmaModel.AfterRep(state);
            }
            else
            {
                back = here.Back;
                state = back < Reps ? LzmaModel.AfterRep(state) : LzmaModel.AfterMatch(state);
            }
            ref Distances before = ref o[previous].Backs;
            int used = Math.Min(back, Reps - 1);
            int first = back < Reps ? before[back] : back - Reps;
            reps = before;
            for (int i = used; i > 0; i--) reps[i] = before[i - 1];
            reps[0] = first;
        }
        here.State = state;
        here.Backs = reps;

        uint price = here.Price;
        int symbol = data[at], match = data[at - reps[0] - 1], ps = at & 3;
        int isMatch = p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps], isRep = p[LzmaModel.IsRep + state];
        uint literalPrice = price + Zero(isMatch) + PriceLiteral(p, data[at - 1], state < 7, match, symbol);
        bool literalNext = false;
        ref Option next = ref o[current + 1];
        if (literalPrice < next.Price)
        {
            next.Price = literalPrice;
            next.Previous = current;
            next.Back = Literal;
            next.Literal = false;
            literalNext = true;
        }
        uint matchPrice = price + One(isMatch), repPrice = matchPrice + One(isRep);
        if (match == symbol && !(next.Previous < current && next.Back == 0))
        {
            uint n = repPrice + Zero(p[LzmaModel.IsRep0 + state]) + Zero(p[LzmaModel.IsLongRep + state * LzmaModel.PositionStates + ps]);
            if (n <= next.Price)
            {
                next.Price = n;
                next.Previous = current;
                next.Back = 0;
                next.Literal = false;
                literalNext = true;
            }
        }
        if (full < 2) return end;
        int available = Math.Min(full, nice);

        if (!literalNext && match != symbol)
        {
            // A literal and the last distance again.
            int n = Extend(data, at, at - reps[0] - 1, 1, Math.Min(full, nice + 1)) - 1;
            if (n >= 2)
            {
                int state2 = LzmaModel.AfterLiteral(state), ps2 = at + 1 & 3, to = current + 1 + n;
                uint cost = literalPrice + One(p[LzmaModel.IsMatch + state2 * LzmaModel.PositionStates + ps2]) + One(p[LzmaModel.IsRep + state2])
                    + repLengths[ps2 * LengthPrices + n - 2] + PriceRep(p, 0, state2, ps2);
                end = Raise(o, end, to);
                ref Option t = ref o[to];
                if (cost < t.Price)
                {
                    t.Price = cost;
                    t.Previous = current + 1;
                    t.Back = 0;
                    t.Literal = true;
                    t.Match = false;
                }
            }
        }

        int start = 2;
        for (int rep = 0; rep < Reps; rep++)
        {
            int from = at - reps[rep] - 1;
            if (TwoDiffer(data, at, from)) continue;
            int n = Extend(data, at, from, 2, available);
            end = Raise(o, end, current + n);
            uint cost = repPrice + PriceRep(p, rep, state, ps);
            ReadOnlySpan<uint> prices = repLengths.Slice(ps * LengthPrices, n - 1);
            for (int i = n; i >= 2; i--) Offer(ref o[current + i], cost + prices[i - 2], current, rep);
            if (rep == 0) start = n + 1;
            end = ThenLiteral(o, p, data, at, from, n, full, end, current, LzmaModel.AfterRep(state), cost + prices[n - 2], rep);
        }

        int longest = _longest, count = _matchCount;
        Span<Match> matches = _matches;
        if (longest > available)
        {
            longest = available;
            count = 0;
            while (longest > matches[count].Length) count++;
            matches[count++].Length = longest;
        }
        if (longest < start) return end;
        uint normal = matchPrice + Zero(isRep);
        end = Raise(o, end, current + longest);
        ReadOnlySpan<uint> matchLengths = _lengthPrices.AsSpan(ps * LengthPrices, LengthPrices);
        int m = 0;
        while (start > matches[m].Length) m++;
        for (int n = start; ; n++)
        {
            int distance = matches[m].Distance;
            uint cost = normal + PriceDistance(distance, n) + matchLengths[n - 2];
            Offer(ref o[current + n], cost, current, distance + Reps);
            if (n != matches[m].Length) continue;
            end = ThenLiteral(o, p, data, at, at - distance - 1, n, full, end, current, LzmaModel.AfterMatch(state), cost, distance + Reps);
            if (++m == count) return end;
        }
    }

    /// <summary>Tries a match, a literal and the same distance again.</summary>
    private int ThenLiteral(Span<Option> o, ReadOnlySpan<ushort> p, ReadOnlySpan<byte> data, int at, int from, int n, int full, int end, int current, int state, uint cost, int back)
    {
        int more = Extend(data, at, from, n + 1, Math.Min(full, n + 1 + _nice)) - n - 1;
        if (more < 2) return end;
        int ps = at + n & 3;
        cost += Zero(p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps]) + PriceLiteral(p, data[at + n - 1], false, data[from + n], data[at + n]);
        state = LzmaModel.AfterLiteral(state);
        ps = ps + 1 & 3;
        cost += One(p[LzmaModel.IsMatch + state * LzmaModel.PositionStates + ps]) + One(p[LzmaModel.IsRep + state])
            + _lengthPrices[(4 + ps) * LengthPrices + more - 2] + PriceRep(p, 0, state, ps);
        int to = current + n + 1 + more;
        end = Raise(o, end, to);
        ref Option t = ref o[to];
        if (cost >= t.Price) return end;
        t.Price = cost;
        t.Previous = current + n + 1;
        t.Back = 0;
        t.Literal = t.Match = true;
        t.Previous2 = current;
        t.Back2 = back;
        return end;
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Bit(ref ushort p, int bit)
        {
            Normalize();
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
        }

        /// <summary>Only when the next bit comes, because the length of a chunk depends on it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Normalize()
        {
            if (_range >= 1u << 24) return;
            _range <<= 8;
            Shift();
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
                Normalize();
                _range >>= 1;
                if ((value >> i & 1) != 0) _low += _range;
            }
        }

        internal int Finish()
        {
            Normalize();
            for (int i = 0; i < 5; i++) Shift();
            return _at;
        }
    }
}
