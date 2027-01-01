// Port of the parts of LERC 4.0.0 (https://github.com/Esri/lerc, Copyright 2015-2022 Esri, Apache License 2.0) that TIFF
// files use: blobs of version 2 to 5, and an encoder for lossless blobs of version 4. See licenses/lerc.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Limited Error Raster Compression, one band.</summary>
internal static partial class Lerc
{
    internal enum DataType { Char, Byte, Short, UShort, Int, UInt, Float, Double, Undefined }

    private const int TileMode = 0, DeltaHuffmanMode = 1, HuffmanMode = 2;

    private struct Header
    {
        internal int Version, Rows, Columns, Depth, Valid, Block, BlobSize;
        internal DataType Type;
        internal double MaxError, Min, Max;
        /// <summary>Position of the first byte after the header.</summary>
        internal int Length;

        internal readonly bool TryHuffman => Version >= 2 && Type is DataType.Byte or DataType.Char && MaxError == 0.5;
        internal readonly bool AllValid => Valid == Rows * Columns;
    }

    private static MagickException Damaged() => new("damaged LERC data");

    private static int SizeOf(DataType t) => t switch
    {
        DataType.Char or DataType.Byte => 1,
        DataType.Short or DataType.UShort => 2,
        DataType.Double => 8,
        _ => 4,
    };

    private static bool IsValid(ReadOnlySpan<byte> mask, int k) => (mask[k >> 3] & 0x80 >> (k & 7)) != 0;

    /// <summary>
    /// Decodes a blob into little-endian samples. <paramref name="mask"/> receives a bit per pixel, most significant
    /// first, that says whether it is there; <paramref name="target"/> must be zeroed.
    /// </summary>
    internal static void Decode(ReadOnlySpan<byte> blob, Span<byte> target, DataType type, int depth, int columns, int rows, Span<byte> mask)
    {
        Header h = ReadHeader(blob);
        if (h.Type != type || h.Depth != depth || h.Columns != columns || h.Rows != rows || h.BlobSize != blob.Length) throw Damaged();
        if (h.Version >= 3 && Checksum(blob[14..]) != BinaryPrimitives.ReadUInt32LittleEndian(blob[10..])) throw Damaged();
        ReadOnlySpan<byte> s = blob[h.Length..];
        ReadMask(ref s, h, mask);
        if (h.Valid == 0) return;
        switch (type)
        {
            case DataType.Byte: Decode(s, target, h, mask); break;
            case DataType.Char: DecodeWide<sbyte>(s, target, h, mask); break;
            case DataType.Short: DecodeWide<short>(s, target, h, mask); break;
            case DataType.UShort: DecodeWide<ushort>(s, target, h, mask); break;
            case DataType.Int: DecodeWide<int>(s, target, h, mask); break;
            case DataType.UInt: DecodeWide<uint>(s, target, h, mask); break;
            case DataType.Float: DecodeWide<float>(s, target, h, mask); break;
            case DataType.Double: DecodeWide<double>(s, target, h, mask); break;
            default: throw Damaged();
        }
    }

    internal readonly record struct Info(int Version, DataType Type, int Depth, int Columns, int Rows, int BlobSize);

    /// <summary>lerc_getBlobInfo().</summary>
    internal static bool TryReadInfo(ReadOnlySpan<byte> blob, out Info info)
    {
        info = default;
        try
        {
            Header h = ReadHeader(blob);
            if (h.BlobSize > blob.Length) return false;
            info = new(h.Version, h.Type, h.Depth, h.Columns, h.Rows, h.BlobSize);
            return true;
        }
        catch (MagickException) { return false; }
    }

    private static void DecodeWide<T>(ReadOnlySpan<byte> s, Span<byte> target, in Header h, ReadOnlySpan<byte> mask) where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        int n = target.Length / SizeOf(h.Type);
        T[] samples = ArrayPool<T>.Shared.Rent(n);
        try
        {
            samples.AsSpan(0, n).Clear();
            Decode<T>(s, samples.AsSpan(0, n), h, mask);
            ToBytes<T>(samples.AsSpan(0, n), target);
        }
        finally { ArrayPool<T>.Shared.Return(samples); }
    }

    /// <summary>The memory of samples; every platform .NET runs on is little-endian or keeps this order in vectors.</summary>
    private static void ToBytes<T>(ReadOnlySpan<T> s, Span<byte> d) where T : unmanaged, INumber<T>
    {
        for (; s.Length >= Vector256<T>.Count; s = s[Vector256<T>.Count..], d = d[32..]) Vector256.Create(s).AsByte().CopyTo(d);
        if (s.Length == 0) return;
        Span<T> last = stackalloc T[Vector256<T>.Count];
        Span<byte> bytes = stackalloc byte[32];
        s.CopyTo(last);
        Vector256.Create<T>(last).AsByte().CopyTo(bytes);
        bytes[..(s.Length * (32 / Vector256<T>.Count))].CopyTo(d);
    }

    private static void FromBytes<T>(ReadOnlySpan<byte> s, Span<T> d) where T : unmanaged, INumber<T>
    {
        for (; d.Length >= Vector256<T>.Count; d = d[Vector256<T>.Count..], s = s[32..]) Vector256.Create(s).As<byte, T>().CopyTo(d);
        if (d.Length == 0) return;
        Span<T> last = stackalloc T[Vector256<T>.Count];
        Span<byte> bytes = stackalloc byte[32];
        s[..(d.Length * (32 / Vector256<T>.Count))].CopyTo(bytes);
        Vector256.Create<byte>(bytes).As<byte, T>().CopyTo(last);
        last[..d.Length].CopyTo(d);
    }

    // ---- Header and mask -----------------------------------------------------------------------------------------

    private static Header ReadHeader(ReadOnlySpan<byte> s)
    {
        if (s.Length < 10 || !s.StartsWith("Lerc2 "u8)) throw Damaged();
        Header h = new() { Version = BinaryPrimitives.ReadInt32LittleEndian(s[6..]) };
        // Version 6 adds coding of floats that libtiff 4.5 never asks for.
        if (h.Version is < 1 or > 5) throw new MagickException("this version of LERC is not supported");
        int o = h.Version >= 3 ? 14 : 10;
        h.Length = o + (h.Version >= 4 ? 28 : 24) + 24;
        if (s.Length < h.Length) throw Damaged();
        h.Rows = Next(s, ref o);
        h.Columns = Next(s, ref o);
        h.Depth = h.Version >= 4 ? Next(s, ref o) : 1;
        h.Valid = Next(s, ref o);
        h.Block = Next(s, ref o);
        h.BlobSize = Next(s, ref o);
        h.Type = (DataType)Next(s, ref o);
        h.MaxError = BinaryPrimitives.ReadDoubleLittleEndian(s[o..]);
        h.Min = BinaryPrimitives.ReadDoubleLittleEndian(s[(o + 8)..]);
        h.Max = BinaryPrimitives.ReadDoubleLittleEndian(s[(o + 16)..]);
        if (h.Type is < DataType.Char or > DataType.Double || h.Rows <= 0 || h.Columns <= 0 || h.Depth <= 0 || h.Valid < 0 || h.Block <= 0
            || h.BlobSize <= 0 || h.Valid > (long)h.Rows * h.Columns || h.Valid > unchecked(h.Rows * h.Columns)) throw Damaged();
        return h;

        static int Next(ReadOnlySpan<byte> s, ref int o)
        {
            o += 4;
            return BinaryPrimitives.ReadInt32LittleEndian(s[(o - 4)..]);
        }
    }

    private static void ReadMask(ref ReadOnlySpan<byte> s, in Header h, Span<byte> mask)
    {
        if (s.Length < 4) throw Damaged();
        int size = BinaryPrimitives.ReadInt32LittleEndian(s), total = h.Rows * h.Columns;
        s = s[4..];
        if (size < 0 || size > s.Length || (h.Valid == 0 || h.AllValid) && size != 0) throw Damaged();
        mask.Clear();
        if (h.Valid == 0) return;
        if (h.AllValid) { mask[..((total + 7) >> 3)].Fill(255); return; }
        if (size == 0) return;
        ReadOnlySpan<byte> r = s;
        while (true)
        {
            if (r.Length < 2) throw Damaged();
            int n = BinaryPrimitives.ReadInt16LittleEndian(r);
            r = r[2..];
            if (n == short.MinValue) break;
            int bytes = n <= 0 ? 1 : n, count = Math.Abs(n);
            if (r.Length < bytes || mask.Length < count) throw Damaged();
            if (n > 0) r[..n].CopyTo(mask); else mask[..count].Fill(r[0]);
            mask = mask[count..];
            r = r[bytes..];
        }
        s = s[size..];
    }

    private static int CountValid(ReadOnlySpan<byte> mask, int total)
    {
        int n = 0;
        for (int i = 0; i < total >> 3; i++) n += BitOperations.PopCount(mask[i]);
        for (int k = total & ~7; k < total; k++) if (IsValid(mask, k)) n++;
        return n;
    }

    /// <summary>Fletcher's checksum over big-endian words.</summary>
    internal static uint Checksum(ReadOnlySpan<byte> s)
    {
        uint a = 0xFFFF, b = 0xFFFF;
        while (s.Length >= 2)
        {
            ReadOnlySpan<byte> part = s[..(Math.Min(s.Length / 2, 359) * 2)];
            s = s[part.Length..];
            for (; part.Length >= 2; part = part[2..])
            {
                a += BinaryPrimitives.ReadUInt16BigEndian(part);
                b += a;
            }
            a = (a & 0xFFFF) + (a >> 16);
            b = (b & 0xFFFF) + (b >> 16);
        }
        if (s.Length == 1) b += a += (uint)s[0] << 8;
        a = (a & 0xFFFF) + (a >> 16);
        b = (b & 0xFFFF) + (b >> 16);
        return b << 16 | a;
    }

    // ---- Decoder -------------------------------------------------------------------------------------------------

    private static void Decode<T>(ReadOnlySpan<byte> s, Span<T> d, in Header h, ReadOnlySpan<byte> mask) where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        int depth = h.Depth, bytes = SizeOf(h.Type);
        T[]? ranges = null;
        try
        {
            ranges = ArrayPool<T>.Shared.Rent(2 * depth);
            Span<T> low = ranges.AsSpan(0, depth), high = ranges.AsSpan(depth, depth);
            low.Fill(T.CreateTruncating(h.Min));
            high.Fill(T.CreateTruncating(h.Max));
            bool constant = h.Min == h.Max;
            if (!constant && h.Version >= 4)
            {
                if (s.Length < 2 * depth * bytes) throw Damaged();
                FromBytes(s, low);
                FromBytes(s[(depth * bytes)..], high);
                s = s[(2 * depth * bytes)..];
                constant = low.SequenceEqual(high);
            }
            if (constant)
            {
                for (int k = 0; d.Length >= depth; k++, d = d[depth..]) if (IsValid(mask, k)) low.CopyTo(d);
                return;
            }
            if (s.Length < 1) throw Damaged();
            bool oneSweep = s[0] != 0;
            s = s[1..];
            if (oneSweep)
            {
                int valid = h.AllValid ? h.Valid : CountValid(mask, h.Rows * h.Columns);
                if (s.Length < (long)valid * depth * bytes) throw Damaged();
                if (h.AllValid) { FromBytes(s, d); return; }
                for (int k = 0; d.Length >= depth; k++, d = d[depth..])
                    if (IsValid(mask, k)) { FromBytes(s, d[..depth]); s = s[(depth * bytes)..]; }
                return;
            }
            if (h.TryHuffman)
            {
                if (s.Length < 1) throw Damaged();
                int mode = s[0];
                s = s[1..];
                if (mode > 2 || mode == HuffmanMode && h.Version < 4) throw Damaged();
                if (mode != TileMode) { DecodeHuffman(s, d, h, mask, mode == DeltaHuffmanMode); return; }
            }
            ReadTiles(s, d, h, mask, high);
        }
        finally { if (ranges is not null) ArrayPool<T>.Shared.Return(ranges); }
    }

    private static void ReadTiles<T>(ReadOnlySpan<byte> s, Span<T> d, in Header h, ReadOnlySpan<byte> mask, ReadOnlySpan<T> high) where T : unmanaged, INumber<T>
    {
        if (h.Block > 32) throw Damaged();
        uint[] levels = ArrayPool<uint>.Shared.Rent(h.Block * h.Block + 1);
        T[] raw = ArrayPool<T>.Shared.Rent(h.Block * h.Block);
        try
        {
            for (int y = 0; y < h.Rows; y += h.Block)
                for (int x = 0; x < h.Columns; x += h.Block)
                    for (int z = 0; z < h.Depth; z++)
                        ReadTile(ref s, d, h, mask, y, Math.Min(h.Rows, y + h.Block), x, Math.Min(h.Columns, x + h.Block), z,
                            h.Version >= 4 && h.Depth > 1 ? double.CreateTruncating(high[z]) : h.Max, levels, raw);
        }
        finally { ArrayPool<uint>.Shared.Return(levels); ArrayPool<T>.Shared.Return(raw); }
    }

    private static void ReadTile<T>(ref ReadOnlySpan<byte> s, Span<T> d, in Header h, ReadOnlySpan<byte> mask, int top, int bottom, int left, int right,
        int plane, double max, uint[] levels, T[] raw) where T : unmanaged, INumber<T>
    {
        if (s.Length < 1) throw Damaged();
        int flag = s[0], pattern = h.Version >= 5 ? 14 : 15, depth = h.Depth, width = right - left;
        s = s[1..];
        bool difference = h.Version >= 5 && (flag & 4) != 0, all = h.AllValid;
        if ((flag >> 2 & pattern) != (left >> 3 & pattern) || difference && plane == 0) throw Damaged();
        int kind = flag & 3, total = (bottom - top) * width, valid = total;
        if (!all)
        {
            valid = 0;
            for (int y = top; y < bottom; y++) for (int k = y * h.Columns + left, end = k + width; k < end; k++) if (IsValid(mask, k)) valid++;
        }
        double offset = 0, scale = 2 * h.MaxError;
        ReadOnlySpan<uint> steps = levels;
        switch (kind)
        {
            case 2:
                if (!difference) return;
                break;
            case 0:
            {
                int bytes = valid * SizeOf(h.Type);
                if (difference || s.Length < bytes) throw Damaged();
                FromBytes(s, raw.AsSpan(0, valid));
                s = s[bytes..];
                break;
            }
            default:
            {
                DataType used = Used(difference && h.Type < DataType.Float ? DataType.Int : h.Type, flag >> 6);
                if (used == DataType.Undefined || s.Length < SizeOf(used)) throw Damaged();
                offset = ReadValue(s, used);
                s = s[SizeOf(used)..];
                if (kind == 1 && ReadLevels(ref s, levels, total, h.Version) < valid) throw Damaged();
                break;
            }
        }
        // libtiff and LERC let constant tiles exceed the range.
        T constant = T.CreateTruncating(offset);
        for (int y = top, i = 0; y < bottom; y++)
        {
            int k = y * h.Columns + left;
            Span<T> row = d.Slice(k * depth, width * depth);
            if (kind == 0 && all && depth == 1) { raw.AsSpan(i, width).CopyTo(row); i += width; continue; }
            for (int x = plane; x < row.Length; x += depth, k++)
            {
                if (!all && !IsValid(mask, k)) continue;
                if (kind == 0) row[x] = raw[i++];
                else if (difference)
                {
                    double v = kind == 2 ? 0.0 : kind == 3 ? offset : offset + steps[i++] * scale;
                    row[x] = kind == 2 ? row[x - 1] : T.CreateTruncating(Math.Min(v + double.CreateTruncating(row[x - 1]), max));
                }
                else row[x] = kind == 3 ? constant : T.CreateTruncating(Math.Min(offset + steps[i++] * scale, max));
            }
        }
    }

    /// <summary>Types that hold the minimum of a tile in fewer bytes.</summary>
    private static DataType Used(DataType type, int code)
    {
        int t = type switch
        {
            DataType.Short or DataType.Int => (int)type - code,
            DataType.UShort or DataType.UInt => (int)type - 2 * code,
            DataType.Float => code == 0 ? (int)type : code == 1 ? (int)DataType.Short : (int)DataType.Byte,
            DataType.Double => code == 0 ? (int)type : (int)type - 2 * code + 1,
            _ => (int)type,
        };
        return t is >= 0 and <= (int)DataType.Double ? (DataType)t : DataType.Undefined;
    }

    private static double ReadValue(ReadOnlySpan<byte> s, DataType type) => type switch
    {
        DataType.Char => (sbyte)s[0],
        DataType.Byte => s[0],
        DataType.Short => BinaryPrimitives.ReadInt16LittleEndian(s),
        DataType.UShort => BinaryPrimitives.ReadUInt16LittleEndian(s),
        DataType.Int => BinaryPrimitives.ReadInt32LittleEndian(s),
        DataType.UInt => BinaryPrimitives.ReadUInt32LittleEndian(s),
        DataType.Float => BinaryPrimitives.ReadSingleLittleEndian(s),
        _ => BinaryPrimitives.ReadDoubleLittleEndian(s),
    };

    // ---- Packed integers -----------------------------------------------------------------------------------------

    /// <summary>Reads an array of small numbers, stored directly or as indexes into a table; returns how many there are.</summary>
    private static int ReadLevels(ref ReadOnlySpan<byte> s, scoped Span<uint> d, int most, int version)
    {
        if (s.Length < 1) throw Damaged();
        int code = s[0], bits = code & 31, size = code >> 6 == 0 ? 4 : 3 - (code >> 6);
        if (size == 0 || s.Length < 1 + size) throw Damaged();
        uint count = size == 1 ? s[1] : size == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(s[1..]) : BinaryPrimitives.ReadUInt32LittleEndian(s[1..]);
        s = s[(1 + size)..];
        if (count > (uint)most) throw Damaged();
        int n = (int)count;
        if ((code & 32) == 0)
        {
            if (bits == 0) d[..n].Clear(); else Unpack(ref s, d[..n], bits, version);
            return n;
        }
        if (bits == 0 || s.Length < 1) throw Damaged();
        int entries = s[0] - 1, indexBits = 0;
        s = s[1..];
        if (entries <= 0) throw Damaged();
        Span<uint> table = stackalloc uint[256];
        table.Clear();
        Unpack(ref s, table.Slice(1, entries), bits, version);
        while (entries >> indexBits != 0) indexBits++;
        Unpack(ref s, d[..n], indexBits, version);
        for (int i = 0; i < n; i++) d[i] = d[i] <= (uint)entries ? table[(int)d[i]] : throw Damaged();
        return n;
    }

    private static void Unpack(ref ReadOnlySpan<byte> s, scoped Span<uint> d, int bits, int version)
    {
        long bytes = ((long)d.Length * bits + 7) >> 3;
        if (d.Length == 0 || bits >= 32 || s.Length < bytes) throw Damaged();
        ReadOnlySpan<byte> r = s[..(int)bytes];
        s = s[(int)bytes..];
        ulong acc = 0;
        int have = 0, p = 0;
        if (version >= 3)
        {
            uint mask = (1u << bits) - 1;
            for (int i = 0; i < d.Length; i++)
            {
                if (have < bits)
                {
                    if (p + 4 <= r.Length) { acc |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(r[p..]) << have; p += 4; have += 32; }
                    else while (p < r.Length) { acc |= (ulong)r[p++] << have; have += 8; }
                }
                d[i] = (uint)acc & mask;
                acc >>= bits;
                have -= bits;
            }
            return;
        }
        // Most significant bits first, in little-endian words of which the last is cut short.
        for (int i = 0; i < d.Length; i++)
        {
            if (have < bits)
            {
                uint word = 0;
                int n = Math.Min(4, r.Length - p);
                for (int k = 0; k < n; k++) word |= (uint)r[p + k] << (8 * (k + 4 - n));
                p += n;
                acc = acc << 32 | word;
                have += 32;
            }
            have -= bits;
            d[i] = (uint)(acc >> have) & (1u << bits) - 1;
        }
    }

    // ---- Huffman coding of 8-bit samples -------------------------------------------------------------------------

    /// <summary>Code lengths and codes of the 256 symbols.</summary>
    private static void ReadCodes(ref ReadOnlySpan<byte> s, scoped Span<int> lengths, scoped Span<uint> codes, int version, out int from, out int to)
    {
        if (s.Length < 16) throw Damaged();
        int tableVersion = BinaryPrimitives.ReadInt32LittleEndian(s), size = BinaryPrimitives.ReadInt32LittleEndian(s[4..]);
        from = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
        to = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
        s = s[16..];
        if (tableVersion < 2 || size != 256 || from >= to || from < 0 || to > 2 * size || to - from > size || from >= size) throw Damaged();
        Span<uint> read = stackalloc uint[256];
        read.Clear();
        if (ReadLevels(ref s, read, to - from, version) != to - from) throw Damaged();
        lengths.Clear();
        codes.Clear();
        long total = 0;
        for (int i = from; i < to; i++)
        {
            uint n = read[i - from];
            if (n > 32) throw Damaged();
            lengths[i & 255] = (int)n;
            total += n;
        }
        int bytes = (int)((total + 31) / 32 * 4);
        if (s.Length < bytes || total == 0) throw Damaged();
        ulong acc = 0;
        int have = 0, p = 0;
        for (int i = from; i < to; i++)
        {
            int n = lengths[i & 255];
            if (n == 0) continue;
            if (have < n) { acc = acc << 32 | BinaryPrimitives.ReadUInt32LittleEndian(s[p..]); p += 4; have += 32; }
            have -= n;
            codes[i & 255] = (uint)(acc >> have & (1UL << n) - 1);
        }
        s = s[bytes..];
    }

    private const int LutBits = 12;

    private static void DecodeHuffman<T>(ReadOnlySpan<byte> s, Span<T> d, in Header h, ReadOnlySpan<byte> mask, bool delta) where T : unmanaged, INumber<T>
    {
        Span<int> lengths = stackalloc int[256];
        Span<uint> codes = stackalloc uint[256];
        ReadCodes(ref s, lengths, codes, h.Version, out _, out _);
        ushort[] lut = ArrayPool<ushort>.Shared.Rent(1 << LutBits);
        // Codes too long for the table, as a list sorted by symbol.
        Span<byte> longs = stackalloc byte[256];
        int longCount = 0;
        try
        {
            lut.AsSpan(0, 1 << LutBits).Clear();
            for (int i = 0; i < 256; i++)
            {
                int n = lengths[i];
                if (n == 0) continue;
                if (codes[i] >> 1 >> (n - 1) != 0) throw Damaged();
                if (n > LutBits) longs[longCount++] = (byte)i;
                else lut.AsSpan((int)(codes[i] << (LutBits - n)), 1 << (LutBits - n)).Fill((ushort)(n << 8 | i));
            }
            int columns = h.Columns, depth = h.Depth, stride = columns * depth, offset = h.Type == DataType.Char ? 128 : 0;
            bool all = h.AllValid;
            ulong acc = 0;
            int have = 0, p = 0;
            if (!delta)
            {
                for (int k = 0; d.Length >= depth; k++, d = d[depth..])
                {
                    if (!all && !IsValid(mask, k)) continue;
                    for (int z = 0; z < depth; z++)
                    {
                        int v = Next(s, ref acc, ref have, ref p, lut, lengths, codes, longs[..longCount]);
                        d[z] = T.CreateTruncating(v - offset);
                    }
                }
                return;
            }
            for (int z = 0; z < depth; z++)
            {
                T previous = T.Zero;
                for (int y = 0, k = 0; y < h.Rows; y++)
                {
                    int m = y * stride + z;
                    for (int x = 0; x < columns; x++, k++, m += depth)
                    {
                        if (!all && !IsValid(mask, k)) continue;
                        int v = Next(s, ref acc, ref have, ref p, lut, lengths, codes, longs[..longCount]);
                        T left = x > 0 && (all || IsValid(mask, k - 1)) || y == 0 || !all && !IsValid(mask, k - columns) ? previous : d[m - stride];
                        d[m] = previous = T.CreateTruncating(v - offset + int.CreateTruncating(left));
                    }
                }
            }
        }
        finally { ArrayPool<ushort>.Shared.Return(lut); }

        static int Next(ReadOnlySpan<byte> s, ref ulong acc, ref int have, ref int p, ushort[] lut, ReadOnlySpan<int> lengths, ReadOnlySpan<uint> codes, ReadOnlySpan<byte> longs)
        {
            if (have < 32)
            {
                // The encoder pads with a word, so that this one is there; past the end there are zeros.
                uint word = p + 4 <= s.Length ? BinaryPrimitives.ReadUInt32LittleEndian(s[p..]) : 0;
                if (p > s.Length + 8) throw Damaged();
                p += 4;
                acc = acc << 32 | word;
                have += 32;
            }
            int entry = lut[(int)(acc >> (have - LutBits)) & (1 << LutBits) - 1];
            if (entry != 0) { have -= entry >> 8; return entry & 255; }
            foreach (byte i in longs)
            {
                int n = lengths[i];
                if ((acc >> (have - n) & (1UL << n) - 1) == codes[i]) { have -= n; return i; }
            }
            throw Damaged();
        }
    }
}
