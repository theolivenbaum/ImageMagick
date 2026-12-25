using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>TIFF's LZW: codes of 9 to 12 bits that widen one entry early, plus the obsolete bit-reversed variant.</summary>
internal static class TiffLzw
{
    private const int Clear = 256, End = 257, First = 258, MaxBits = 12;
    /// <summary>libtiff lets damaged encoders run this far without a clear code.</summary>
    private const int TableSize = 4095 + 1024;

    /// <summary>
    /// Decodes until the target is full. A table entry is a stretch of earlier output: a string is always the previous
    /// string plus the byte that followed it there.
    /// </summary>
    internal static bool Decode(ReadOnlySpan<byte> source, Span<byte> target)
    {
        bool old = source.Length >= 2 && source[0] == 0 && (source[1] & 1) != 0;
        int[] table = ArrayPool<int>.Shared.Rent(TableSize * 2 + 2);
        try
        {
            return old ? DecodeOld(source, target, table) : DecodeNew(source, target, table);
        }
        finally { ArrayPool<int>.Shared.Return(table); }
    }

    private static bool DecodeNew(ReadOnlySpan<byte> source, Span<byte> target, int[] table)
    {
        Span<int> entries = table.AsSpan(0, TableSize * 2 + 2);
        ulong bits = 0;
        int have = 0, p = 0, width = 9, free = -1, limit = 510, last = 0, length = 0, o = 0;
        while (o < target.Length)
        {
            if (have < width)
            {
                if (p + 8 <= source.Length)
                {
                    ulong v = BinaryPrimitives.ReadUInt64BigEndian(source[p..]);
                    bits |= v >> have;
                    int bytes = (63 - have) >> 3;
                    p += bytes;
                    have += bytes * 8;
                }
                else while (have <= 56 && p < source.Length) { bits |= (ulong)source[p++] << (56 - have); have += 8; }
                if (have < width) return false;
            }
            int code = (int)(bits >> (64 - width));
            bits <<= width;
            have -= width;
            if (code < 256)
            {
                if (free < 0) return false;
                entries[2 * free] = last;
                entries[2 * free + 1] = length + 1;
                target[o] = (byte)code;
                last = o++;
                length = 1;
            }
            else if (code >= First)
            {
                if (code > free) return false;
                entries[2 * free] = last;
                entries[2 * free + 1] = length + 1;
                int from = entries[2 * code], n = entries[2 * code + 1];
                last = o;
                length = n;
                n = Math.Min(n, target.Length - o);
                Copy(target, from, o, n);
                o += n;
            }
            else if (code == Clear)
            {
                width = 9;
                limit = 510;
                free = First - 1;
                length = 0;
                // The first code after a clear is a plain byte that adds no entry; anything else is damage.
                do
                {
                    while (have <= 56 && p < source.Length) { bits |= (ulong)source[p++] << (56 - have); have += 8; }
                    if (have < 9) return false;
                    code = (int)(bits >> 55);
                    bits <<= 9;
                    have -= 9;
                } while (code == Clear);
                if (code > 255) return false;
                target[o] = (byte)code;
                last = o++;
                length = 1;
                free = First;
                continue;
            }
            else return false;
            if (++free > limit)
            {
                width = Math.Min(width + 1, MaxBits);
                limit = (1 << width) - 2;
                if (free >= TableSize) free = -1;
            }
        }
        return true;
    }

    private static bool DecodeOld(ReadOnlySpan<byte> source, Span<byte> target, int[] table)
    {
        Span<int> entries = table.AsSpan(0, TableSize * 2 + 2);
        ulong bits = 0;
        int have = 0, p = 0, width = 9, free = -1, limit = 511, last = 0, length = 0, o = 0;
        bool fresh = false;
        while (o < target.Length)
        {
            while (have <= 56 && p < source.Length) { bits |= (ulong)source[p++] << have; have += 8; }
            if (have < width) return false;
            int code = (int)(bits & (1u << width) - 1);
            bits >>= width;
            have -= width;
            if (code == End) return false;
            if (code == Clear) { width = 9; limit = 511; free = First; fresh = true; continue; }
            if (free < 0 || free >= TableSize) return false;
            if (fresh)
            {
                if (code > 255) return false;
                fresh = false;
                target[o] = (byte)code;
                (last, length) = (o++, 1);
                continue;
            }
            if (code >= First && code > free) return false;
            entries[2 * free] = last;
            entries[2 * free + 1] = length + 1;
            if (++free > limit)
            {
                width = Math.Min(width + 1, MaxBits);
                limit = (1 << width) - 1;
            }
            last = o;
            if (code < 256) { target[o++] = (byte)code; length = 1; continue; }
            int from = entries[2 * code], n = length = entries[2 * code + 1];
            n = Math.Min(n, target.Length - o);
            Copy(target, from, o, n);
            o += n;
        }
        return true;
    }

    private static void Copy(Span<byte> d, int from, int to, int n)
    {
        if (n <= 16 && to - from >= 16 && to + 16 <= d.Length)
        {
            Vector128.Create<byte>(d.Slice(from, 16)).CopyTo(d.Slice(to, 16));
            return;
        }
        if (to - from >= n) { d.Slice(from, n).CopyTo(d.Slice(to, n)); return; }
        for (int i = 0; i < n; i++) d[to + i] = d[from + i];
    }

    // ---- Encoder -------------------------------------------------------------------------------------------------

    internal static int MaxBytes(int length) => CoderSupport.Size((long)length * 3 / 2 + 64);

    private const int HashSize = 1 << 14;

    /// <summary>Encodes a strip; makes the same decisions as libtiff, including clearing the table when the ratio drops.</summary>
    internal static int Encode(ReadOnlySpan<byte> source, Span<byte> target)
    {
        // Keys are (byte << 12 | prefix) + 1; zero is free.
        uint[] keys = ArrayPool<uint>.Shared.Rent(HashSize);
        ushort[] codes = ArrayPool<ushort>.Shared.Rent(HashSize);
        try
        {
            Span<uint> k = keys.AsSpan(0, HashSize);
            Span<ushort> c = codes.AsSpan(0, HashSize);
            k.Clear();
            ulong bits = 0;
            int have = 0, o = 0, width = 9, free = First, max = 511;
            long inCount = 0, outCount = 0, ratio = 0, checkpoint = 10000;
            Put(ref bits, ref have, target, ref o, Clear, 9);
            outCount += 9;
            int prefix = -1, i = 0;
            if (source.Length > 0) { prefix = source[0]; i = 1; inCount = 1; }
            for (; i < source.Length; i++)
            {
                uint b = source[i];
                inCount++;
                uint key = (b << 12 | (uint)prefix) + 1;
                int h = (int)(key * 0x9E3779B1u >> 18);
                uint found;
                while ((found = k[h & HashSize - 1]) != key && found != 0) h++;
                h &= HashSize - 1;
                if (found == key) { prefix = c[h]; continue; }
                Put(ref bits, ref have, target, ref o, prefix, width);
                outCount += width;
                prefix = (int)b;
                c[h] = (ushort)free++;
                k[h] = key;
                bool reset = false;
                if (free == 4094) reset = true;
                else if (free > max) { width++; max = (1 << width) - 1; }
                else if (inCount >= checkpoint)
                {
                    checkpoint = inCount + 10000;
                    // 24.8 fixed point, as CALCRATIO.
                    long rat = inCount > 0x007fffff ? (outCount >> 8) == 0 ? 0x7fffffff : inCount / (outCount >> 8) : (inCount << 8) / outCount;
                    if (rat <= ratio) reset = true; else ratio = rat;
                }
                if (!reset) continue;
                k.Clear();
                ratio = inCount = outCount = 0;
                free = First;
                Put(ref bits, ref have, target, ref o, Clear, width);
                outCount += width;
                width = 9;
                max = 511;
            }
            if (prefix >= 0)
            {
                Put(ref bits, ref have, target, ref o, prefix, width);
                free++;
                if (free == 4094) { Put(ref bits, ref have, target, ref o, Clear, width); width = 9; }
                else if (free > max) width++;
            }
            Put(ref bits, ref have, target, ref o, End, width);
            while (have > 0) { target[o++] = (byte)(bits >> 56); bits <<= 8; have -= 8; }
            return o;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(keys);
            ArrayPool<ushort>.Shared.Return(codes);
        }
    }

    private static void Put(ref ulong bits, ref int have, Span<byte> target, ref int o, int code, int width)
    {
        bits |= (ulong)code << (64 - have - width);
        have += width;
        if (have < 48) return;
        BinaryPrimitives.WriteUInt64BigEndian(target[o..], bits);
        o += 6;
        bits <<= 48;
        have -= 48;
    }
}
