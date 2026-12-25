// Derived from OpenEXR 3.1.5 (internal_piz.c, internal_huf.c, ImfPizCompressor.cpp). SPDX-License-Identifier: BSD-3-Clause.
// Copyright Contributors to the OpenEXR Project. See licenses/openexr.txt.
using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Exr;

/// <summary>PIZ: the values that occur are numbered, transformed with a Haar wavelet and Huffman-coded.</summary>
internal static partial class ExrCodecs
{
    private const int BitmapSize = 1 << 13;

    private static bool DecodePiz(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> packed, Span<byte> output)
    {
        if (packed.Length < 4) return false;
        int first = BinaryPrimitives.ReadUInt16LittleEndian(packed), last = BinaryPrimitives.ReadUInt16LittleEndian(packed[2..]);
        packed = packed[4..];
        if (last >= BitmapSize) return false;
        int total = 0;
        foreach (ExrPlane p in planes) total += p.Bytes / 2;
        ushort[] lut = ArrayPool<ushort>.Shared.Rent(1 << 16), scratch = ArrayPool<ushort>.Shared.Rent(Math.Max(total, output.Length / 2));
        try
        {
            int values = 1;
            lut[0] = 0;
            if (first <= last)
            {
                if (packed.Length < last - first + 1) return false;
                for (int i = first; i <= last; i++)
                    for (int bits = packed[i - first]; bits != 0; bits &= bits - 1)
                    {
                        int value = 8 * i + System.Numerics.BitOperations.TrailingZeroCount(bits);
                        if (value != 0) lut[values++] = (ushort)value;
                    }
                packed = packed[(last - first + 1)..];
            }
            lut.AsSpan(values, (1 << 16) - values).Clear();
            if (packed.Length < 4) return false;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(packed);
            packed = packed[4..];
            if (size > (uint)packed.Length) return false;
            Span<ushort> s = scratch.AsSpan(0, total);
            if (total != output.Length / 2 || !ExrHuffman.Decode(packed[..(int)size], s)) return false;
            foreach (ExrPlane p in planes)
            {
                int words = p.Channel.Bytes / 2;
                Span<ushort> plane = s[..(p.Bytes / 2)];
                s = s[plane.Length..];
                for (int j = 0; j < words && plane.Length > 0; j++) Wavelet.Decode(plane[j..], p.Width, words, p.Height, words * p.Width, values - 1);
            }
            // The numbers become values again, in the order of lines.
            int written = 0;
            for (int row = 0; row < lines; row++)
            {
                int start = 0;
                foreach (ExrPlane p in planes)
                {
                    int n = p.RowBytes / 2, index = row / p.Channel.YSampling, at = start + index * n;
                    start += p.Bytes / 2;
                    if (n == 0 || !p.HasLine(y + row)) continue;
                    if (index >= p.Height || 2 * n > output.Length) return false;
                    ReadOnlySpan<ushort> line = scratch.AsSpan(at, n);
                    Span<byte> o = output[..(2 * n)];
                    for (int x = 0; x < line.Length; x++) BinaryPrimitives.WriteUInt16LittleEndian(o[(2 * x)..], lut[line[x]]);
                    output = output[o.Length..];
                    written += n;
                }
            }
            return output.Length == 0;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(lut);
            ArrayPool<ushort>.Shared.Return(scratch);
        }
    }

    private static void EncodePiz(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, PooledBufferWriter output)
    {
        int total = input.Length / 2;
        byte[] bytes = ArrayPool<byte>.Shared.Rent(input.Length);
        ushort[] scratch = ArrayPool<ushort>.Shared.Rent(total), lut = ArrayPool<ushort>.Shared.Rent(1 << 16);
        try
        {
            ToPlanes(planes, y, lines, input, bytes.AsSpan(0, input.Length));
            Span<ushort> s = scratch.AsSpan(0, total);
            ReadOnlySpan<byte> b = bytes.AsSpan(0, input.Length);
            Span<byte> bitmap = stackalloc byte[BitmapSize];
            bitmap.Clear();
            for (int i = 0; i < s.Length; i++)
            {
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(b[(2 * i)..]);
                s[i] = v;
                bitmap[v >> 3] |= (byte)(1 << (v & 7));
            }
            bitmap[0] &= 0xfe;
            int first = bitmap.IndexOfAnyExcept((byte)0), last = bitmap.LastIndexOfAnyExcept((byte)0);
            if (first < 0) (first, last) = (BitmapSize - 1, 0);
            Span<byte> header = output.GetSpan(4);
            BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)first);
            BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)last);
            output.Advance(4);
            if (first <= last)
            {
                bitmap[first..(last + 1)].CopyTo(output.GetSpan(last - first + 1));
                output.Advance(last - first + 1);
            }
            int values = 0;
            for (int i = 0; i < 1 << 16; i++) lut[i] = i == 0 || (bitmap[i >> 3] & 1 << (i & 7)) != 0 ? (ushort)values++ : (ushort)0;
            for (int i = 0; i < s.Length; i++) s[i] = lut[s[i]];
            Span<ushort> rest = s;
            foreach (ExrPlane p in planes)
            {
                int words = p.Channel.Bytes / 2;
                Span<ushort> plane = rest[..(p.Bytes / 2)];
                rest = rest[plane.Length..];
                for (int j = 0; j < words && plane.Length > 0; j++) Wavelet.Encode(plane[j..], p.Width, words, p.Height, words * p.Width, values - 1);
            }
            int at = output.WrittenCount;
            output.GetSpan(4);
            output.Advance(4);
            ExrHuffman.Encode(s, output);
            BinaryPrimitives.WriteInt32LittleEndian(output.MutableWrittenSpan[at..], output.WrittenCount - at - 4);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<ushort>.Shared.Return(scratch);
            ArrayPool<ushort>.Shared.Return(lut);
        }
    }

    private interface IBasis
    {
        static abstract (ushort Low, ushort High) Encode(ushort a, ushort b);
        static abstract (ushort A, ushort B) Decode(ushort low, ushort high);
    }

    /// <summary>For numbers below 1 &lt;&lt; 14.</summary>
    private readonly struct Basis14 : IBasis
    {
        public static (ushort Low, ushort High) Encode(ushort a, ushort b) => ((ushort)((short)a + (short)b >> 1), (ushort)(a - b));

        public static (ushort A, ushort B) Decode(ushort low, ushort high)
        {
            int h = (short)high, a = (short)low + (h & 1) + (h >> 1);
            return ((ushort)a, (ushort)(a - h));
        }
    }

    /// <summary>With modulo arithmetic, for all numbers.</summary>
    private readonly struct Basis16 : IBasis
    {
        public static (ushort Low, ushort High) Encode(ushort a, ushort b)
        {
            int shifted = a + 0x8000 & 0xffff, m = shifted + b >> 1, d = shifted - b;
            if (d < 0) m = m + 0x8000 & 0xffff;
            return ((ushort)m, (ushort)d);
        }

        public static (ushort A, ushort B) Decode(ushort low, ushort high)
        {
            int b = low - (high >> 1) & 0xffff;
            return ((ushort)(high + b - 0x8000), (ushort)b);
        }
    }

    /// <summary>The two-dimensional transform: each step halves the grid of samples it works on.</summary>
    private static class Wavelet
    {
        public static void Decode(Span<ushort> s, int nx, int ox, int ny, int oy, int max)
        {
            if (max < 1 << 14) Decode<Basis14>(s, nx, ox, ny, oy);
            else Decode<Basis16>(s, nx, ox, ny, oy);
        }

        public static void Encode(Span<ushort> s, int nx, int ox, int ny, int oy, int max)
        {
            if (max < 1 << 14) Encode<Basis14>(s, nx, ox, ny, oy);
            else Encode<Basis16>(s, nx, ox, ny, oy);
        }

        private static void Decode<T>(Span<ushort> s, int nx, int ox, int ny, int oy) where T : IBasis
        {
            int n = Math.Min(nx, ny), p = 1;
            while (p <= n) p <<= 1;
            p >>= 1;
            int p2 = p;
            for (p >>= 1; p >= 1; p2 = p, p >>= 1)
            {
                int y = 0, ox1 = ox * p, ox2 = ox * p2, count = (nx - p2) / p2 + 1;
                for (; y <= ny - p2; y += p2)
                {
                    Span<ushort> top = s[(y * oy)..], bottom = s[((y + p) * oy)..];
                    int x = 0;
                    for (int i = 0; i < count; i++, x += ox2)
                    {
                        ref ushort r00 = ref top[x], r01 = ref top[x + ox1], r10 = ref bottom[x], r11 = ref bottom[x + ox1];
                        (ushort i00, ushort i10) = T.Decode(r00, r10);
                        (ushort i01, ushort i11) = T.Decode(r01, r11);
                        (r00, r01) = T.Decode(i00, i01);
                        (r10, r11) = T.Decode(i10, i11);
                    }
                    if ((nx & p) != 0) (top[x], bottom[x]) = T.Decode(top[x], bottom[x]);
                }
                if ((ny & p) == 0) continue;
                Span<ushort> line = s[(y * oy)..];
                for (int i = 0, x = 0; i < count; i++, x += ox2) (line[x], line[x + ox1]) = T.Decode(line[x], line[x + ox1]);
            }
        }

        private static void Encode<T>(Span<ushort> s, int nx, int ox, int ny, int oy) where T : IBasis
        {
            int n = Math.Min(nx, ny);
            for (int p = 1, p2 = 2; p2 <= n; p = p2, p2 <<= 1)
            {
                int y = 0, ox1 = ox * p, ox2 = ox * p2, count = (nx - p2) / p2 + 1;
                for (; y <= ny - p2; y += p2)
                {
                    Span<ushort> top = s[(y * oy)..], bottom = s[((y + p) * oy)..];
                    int x = 0;
                    for (int i = 0; i < count; i++, x += ox2)
                    {
                        ref ushort r00 = ref top[x], r01 = ref top[x + ox1], r10 = ref bottom[x], r11 = ref bottom[x + ox1];
                        (ushort i00, ushort i01) = T.Encode(r00, r01);
                        (ushort i10, ushort i11) = T.Encode(r10, r11);
                        (r00, r10) = T.Encode(i00, i10);
                        (r01, r11) = T.Encode(i01, i11);
                    }
                    if ((nx & p) != 0) (top[x], bottom[x]) = T.Encode(top[x], bottom[x]);
                }
                if ((ny & p) == 0) continue;
                Span<ushort> line = s[(y * oy)..];
                for (int i = 0, x = 0; i < count; i++, x += ox2) (line[x], line[x + ox1]) = T.Encode(line[x], line[x + ox1]);
            }
        }
    }
}

/// <summary>The Huffman coder of PIZ and DWA: canonical codes of up to 58 bits for 16-bit numbers, with runs.</summary>
internal static class ExrHuffman
{
    private const int Symbols = (1 << 16) + 1, TableBits = 14, HeaderSize = 20, LongestCode = 58;
    private const int ShortZeroRun = 59, LongZeroRun = 63, ShortestLongRun = 2 + LongZeroRun - ShortZeroRun, LongestLongRun = 255 + ShortestLongRun;

    /// <summary>Lengths become codes: the length in the low 6 bits, the code above.</summary>
    private static void AssignCodes(Span<ulong> codes)
    {
        Span<ulong> next = stackalloc ulong[LongestCode + 1];
        next.Clear();
        foreach (ulong length in codes) next[(int)length]++;
        ulong c = 0;
        for (int i = LongestCode; i > 0; i--)
        {
            ulong following = c + next[i] >> 1;
            next[i] = c;
            c = following;
        }
        foreach (ref ulong code in codes)
            if (code > 0) code |= next[(int)code]++ << 6;
    }

    // ---- Decoding ----------------------------------------------------------------------------------------------------

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public int Position, Count;
        public ulong Bits;

        public bool TryRead(int bits, out int value)
        {
            value = 0;
            if (Count < bits && Position >= Data.Length) return false;
            while (Count < bits)
            {
                Bits = Bits << 8 | (Position < Data.Length ? Data[Position] : (byte)0);
                Position++;
                Count += 8;
            }
            Count -= bits;
            value = (int)(Bits >> Count) & (1 << bits) - 1;
            return true;
        }
    }

    /// <summary>Fills <paramref name="output"/> exactly, or returns false.</summary>
    public static bool Decode(ReadOnlySpan<byte> packed, Span<ushort> output)
    {
        if (packed.Length < HeaderSize) return output.Length == 0;
        uint min = BinaryPrimitives.ReadUInt32LittleEndian(packed), max = BinaryPrimitives.ReadUInt32LittleEndian(packed[4..]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(packed[12..]);
        if (min >= Symbols || max >= Symbols) return false;
        packed = packed[HeaderSize..];
        if ((bits + 7ul) / 8 > (ulong)packed.Length) return false;
        ulong[] codeArray = ArrayPool<ulong>.Shared.Rent(Symbols);
        // An entry is a symbol and the length of its code, or minus the first of a chain of long codes.
        int[] table = ArrayPool<int>.Shared.Rent(1 << TableBits), chain = ArrayPool<int>.Shared.Rent(Symbols + 1);
        try
        {
            Span<ulong> codes = codeArray.AsSpan(0, Symbols);
            codes.Clear();
            BitReader r = new(packed);
            int left = packed.Length, used = 0;
            if (ReadLengths(ref r, codes, (int)min, (int)max))
            {
                used = Math.Min(r.Position, left);
                AssignCodes(codes);
            }
            if (bits > 8ul * (ulong)(left - used)) return false;
            Span<int> t = table.AsSpan(0, 1 << TableBits);
            t.Clear();
            return BuildTable(codes, (int)min, (int)max, t, chain) && Decode(packed[used..], (int)bits, codes, (int)max, t, chain, output);
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(codeArray);
            ArrayPool<int>.Shared.Return(table);
            ArrayPool<int>.Shared.Return(chain);
        }
    }

    private static bool ReadLengths(ref BitReader r, Span<ulong> codes, int min, int max)
    {
        for (int i = min; i <= max; i++)
        {
            if (!r.TryRead(6, out int length)) return false;
            codes[i] = (ulong)length;
            if (length < ShortZeroRun) continue;
            int run = length - ShortZeroRun + 2;
            if (length == LongZeroRun)
            {
                if (!r.TryRead(8, out run)) return false;
                run += ShortestLongRun;
            }
            if (i + run > max + 1) return false;
            codes.Slice(i, run).Clear();
            i += run - 1;
        }
        return true;
    }

    private static bool BuildTable(ReadOnlySpan<ulong> codes, int min, int max, Span<int> table, Span<int> chain)
    {
        for (int i = min; i <= max; i++)
        {
            ulong code = codes[i] >> 6;
            int length = (int)(codes[i] & 63);
            if (code >> length != 0) return false;
            if (length > TableBits)
            {
                ref int entry = ref table[(int)(code >> length - TableBits)];
                if (entry > 0) return false;
                // Later codes come first in the chain; as no two are the same, the order does not matter.
                chain[i + 1] = -entry;
                entry = -(i + 1);
            }
            else if (length != 0)
            {
                Span<int> entries = table.Slice((int)code << TableBits - length, 1 << TableBits - length);
                if (entries.IndexOfAnyExcept(0) >= 0) return false;
                entries.Fill(i << 6 | length);
            }
        }
        return true;
    }

    private static bool Decode(ReadOnlySpan<byte> data, int bitCount, ReadOnlySpan<ulong> codes, int runSymbol, ReadOnlySpan<int> table, ReadOnlySpan<int> chain, Span<ushort> output)
    {
        ReadOnlySpan<byte> s = data[..(int)((bitCount + 7L) / 8)];
        table = table[..(1 << TableBits)];
        ulong c = 0;
        int count = 0, at = 0, o = 0;
        while (at < s.Length)
        {
            if (count <= 32 && s.Length - at >= 4)
            {
                c = c << 32 | BinaryPrimitives.ReadUInt32BigEndian(s[at..]);
                count += 32;
                at += 4;
            }
            else
            {
                c = c << 8 | s[at++];
                count += 8;
            }
            while (count >= TableBits)
            {
                int entry = table[(int)(c >> count - TableBits) & (1 << TableBits) - 1], symbol;
                if (entry > 0)
                {
                    count -= entry & 63;
                    symbol = entry >> 6;
                }
                else
                {
                    symbol = -1;
                    for (int link = -entry; link != 0 && symbol < 0; link = chain[link])
                    {
                        ulong code = codes[link - 1];
                        int length = (int)(code & 63);
                        while (count < length && at < s.Length)
                        {
                            c = c << 8 | s[at++];
                            count += 8;
                        }
                        if (count < length || code >> 6 != (c >> count - length & (1ul << length) - 1)) continue;
                        count -= length;
                        symbol = link - 1;
                    }
                    if (symbol < 0) return false;
                }
                if (symbol != runSymbol)
                {
                    if ((uint)o >= (uint)output.Length) return false;
                    output[o++] = (ushort)symbol;
                }
                else if (!Repeat(s, ref c, ref count, ref at, output, ref o)) return false;
            }
        }
        int unused = 8 - bitCount & 7;
        c >>= unused;
        count -= unused;
        while (count > 0)
        {
            int entry = table[(int)(c << TableBits - count) & (1 << TableBits) - 1];
            if (entry <= 0 || (entry & 63) > count) return false;
            count -= entry & 63;
            if (entry >> 6 == runSymbol)
            {
                if (!Repeat(s, ref c, ref count, ref at, output, ref o)) return false;
            }
            else if (o < output.Length) output[o++] = (ushort)(entry >> 6);
            else return false;
        }
        return o == output.Length;
    }

    private static bool Repeat(ReadOnlySpan<byte> s, ref ulong c, ref int count, ref int at, Span<ushort> output, ref int o)
    {
        if (count < 8)
        {
            if (at >= s.Length) return false;
            c = c << 8 | s[at++];
            count += 8;
        }
        count -= 8;
        int run = (byte)(c >> count);
        if (o == 0 || o + run > output.Length) return false;
        output.Slice(o, run).Fill(output[o - 1]);
        o += run;
        return true;
    }

    // ---- Encoding ----------------------------------------------------------------------------------------------------

    private ref struct BitWriter(Span<byte> data)
    {
        private readonly Span<byte> _data = data;
        private ulong _bits;
        private int _count;
        public int Position;

        /// <summary>Up to 58 bits.</summary>
        public void Write(int count, ulong bits)
        {
            if (count > 32)
            {
                Write(count - 32, bits >> 32);
                bits &= uint.MaxValue;
                count = 32;
            }
            _bits = _bits << count | bits;
            _count += count;
            if (_count < 32) return;
            _count -= 32;
            BinaryPrimitives.WriteUInt32BigEndian(_data[Position..], (uint)(_bits >> _count));
            Position += 4;
        }

        public void Write(ulong code) => Write((int)(code & 63), code >> 6);

        /// <summary>Completes the last byte and returns the number of bits before that.</summary>
        public long Finish()
        {
            long total = 8L * Position + _count;
            for (; _count > 0; _count -= 8) _data[Position++] = (byte)(_count >= 8 ? _bits >> _count - 8 : _bits << 8 - _count);
            return total;
        }
    }

    public static void Encode(ReadOnlySpan<ushort> input, PooledBufferWriter output)
    {
        if (input.Length == 0) return;
        ulong[] codeArray = ArrayPool<ulong>.Shared.Rent(Symbols);
        try
        {
            Span<ulong> codes = codeArray.AsSpan(0, Symbols);
            codes.Clear();
            foreach (ushort v in input) codes[v]++;
            (int min, int max) = BuildCodes(codes);
            // The code of a symbol is at most about as long as the logarithm of one over its frequency.
            long bitBound = 0;
            foreach (ushort v in input) bitBound += (int)(codes[v] & 63);
            int start = output.WrittenCount;
            BitWriter table = new(output.GetSpan(HeaderSize + Symbols)[HeaderSize..]);
            WriteLengths(codes, min, max, ref table);
            table.Finish();
            output.Advance(HeaderSize + table.Position);
            BitWriter data = new(output.GetSpan((int)(bitBound / 8) + 64));
            ulong runCode = codes[max];
            int run = 0;
            ushort s = input[0];
            foreach (ushort v in input[1..])
            {
                if (s == v && run < 255) run++;
                else
                {
                    Send(ref data, codes[s], run, runCode);
                    run = 0;
                }
                s = v;
            }
            Send(ref data, codes[s], run, runCode);
            long bits = data.Finish();
            output.Advance(data.Position);
            Span<byte> header = output.MutableWrittenSpan[start..];
            BinaryPrimitives.WriteInt32LittleEndian(header, min);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], max);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], table.Position);
            BinaryPrimitives.WriteUInt32LittleEndian(header[12..], (uint)bits);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], 0);
        }
        finally { ArrayPool<ulong>.Shared.Return(codeArray); }

        static void Send(ref BitWriter w, ulong code, int run, ulong runCode)
        {
            int length = (int)(code & 63);
            if (length + (int)(runCode & 63) + 8 < length * run)
            {
                w.Write(code);
                w.Write(runCode);
                w.Write(8, (ulong)run);
            }
            else for (; run >= 0; run--) w.Write(code);
        }
    }

    private static void WriteLengths(ReadOnlySpan<ulong> codes, int min, int max, ref BitWriter w)
    {
        for (int i = min; i <= max; i++)
        {
            int length = (int)(codes[i] & 63);
            if (length == 0)
            {
                int run = 1;
                while (i < max && run < LongestLongRun && (codes[i + 1] & 63) == 0) (i, run) = (i + 1, run + 1);
                if (run >= ShortestLongRun)
                {
                    w.Write(6, LongZeroRun);
                    w.Write(8, (ulong)(run - ShortestLongRun));
                    continue;
                }
                if (run >= 2)
                {
                    w.Write(6, (ulong)(ShortZeroRun + run - 2));
                    continue;
                }
            }
            w.Write(6, (ulong)length);
        }
    }

    /// <summary>
    /// Frequencies become codes. A further symbol after the last is added, for runs. Of equal frequencies the lower symbol comes
    /// first, which the order in the heap makes sure of.
    /// </summary>
    private static (int Min, int Max) BuildCodes(Span<ulong> codes)
    {
        const int IndexBits = 17;
        int min = codes.IndexOfAnyExcept(0ul), max = codes.LastIndexOfAnyExcept(0ul) + 1, count = 0;
        codes[max] = 1;
        ulong[] heapArray = ArrayPool<ulong>.Shared.Rent(max - min + 1);
        int[] linkArray = ArrayPool<int>.Shared.Rent(Symbols);
        try
        {
            Span<ulong> heap = heapArray;
            Span<int> link = linkArray.AsSpan(0, Symbols);
            for (int i = min; i <= max; i++)
            {
                link[i] = i;
                if (codes[i] != 0) heap[count++] = codes[i] << IndexBits | (uint)i;
            }
            heap = heap[..count];
            for (int i = count / 2 - 1; i >= 0; i--) Sink(heap, i);
            codes.Clear();
            while (count > 1)
            {
                ulong least = heap[0];
                heap[0] = heap[--count];
                Sink(heap[..count], 0);
                int a = (int)least & (1 << IndexBits) - 1, b = (int)heap[0] & (1 << IndexBits) - 1;
                heap[0] += least >> IndexBits << IndexBits;
                Sink(heap[..count], 0);
                int j = b;
                for (codes[j]++; link[j] != j; codes[j]++) j = link[j];
                link[j] = a;
                j = a;
                for (codes[j]++; link[j] != j; codes[j]++) j = link[j];
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(heapArray);
            ArrayPool<int>.Shared.Return(linkArray);
        }
        AssignCodes(codes);
        return (min, max);

        static void Sink(Span<ulong> heap, int i)
        {
            if ((uint)i >= (uint)heap.Length) return;
            ulong v = heap[i];
            while (true)
            {
                int child = 2 * i + 1;
                if (child >= heap.Length) break;
                if (child + 1 < heap.Length && heap[child + 1] < heap[child]) child++;
                if (heap[child] >= v) break;
                heap[i] = heap[child];
                i = child;
            }
            heap[i] = v;
        }
    }
}
