// Port of the lossless part of the encoder of LERC 4.0.0 (Copyright 2015-2022 Esri, Apache License 2.0), blob version 4.
// See licenses/lerc.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace MagickSharp.Coders.Lossy;

internal static partial class Lerc
{
    private const int HeaderBytes = 66, Block = 8;

    /// <summary>Room that an encoded blob can take.</summary>
    internal static long MaxBytes(long samples, int sampleBytes, int depth, long pixels)
        => 1024 + samples * sampleBytes + 2L * depth * sampleBytes + 2 * (pixels / 8 + 2) + 64;

    /// <summary>
    /// Encodes little-endian samples without loss. <paramref name="mask"/> has a bit for each pixel, most significant
    /// first, or is empty when all pixels are there; floating-point samples that are there must be numbers.
    /// </summary>
    internal static int Encode(ReadOnlySpan<byte> source, Span<byte> target, DataType type, int depth, int columns, int rows, ReadOnlySpan<byte> mask) => type switch
    {
        DataType.Char => EncodeWide<sbyte>(source, target, type, depth, columns, rows, mask),
        DataType.Short => EncodeWide<short>(source, target, type, depth, columns, rows, mask),
        DataType.Int => EncodeWide<int>(source, target, type, depth, columns, rows, mask),
        DataType.Byte => Encode<byte>(source, target, type, depth, columns, rows, mask),
        DataType.UShort => EncodeWide<ushort>(source, target, type, depth, columns, rows, mask),
        DataType.UInt => EncodeWide<uint>(source, target, type, depth, columns, rows, mask),
        DataType.Float => EncodeWide<float>(source, target, type, depth, columns, rows, mask),
        DataType.Double => EncodeWide<double>(source, target, type, depth, columns, rows, mask),
        _ => throw new MagickException("sample type not supported by LERC"),
    };

    private static int EncodeWide<T>(ReadOnlySpan<byte> source, Span<byte> target, DataType type, int depth, int columns, int rows, ReadOnlySpan<byte> mask)
        where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        int n = source.Length / SizeOf(type);
        T[] samples = ArrayPool<T>.Shared.Rent(n);
        try
        {
            FromBytes(source, samples.AsSpan(0, n));
            return Encode<T>(samples.AsSpan(0, n), target, type, depth, columns, rows, mask);
        }
        finally { ArrayPool<T>.Shared.Return(samples); }
    }

    private static int Encode<T>(ReadOnlySpan<T> s, Span<byte> d, DataType type, int depth, int columns, int rows, ReadOnlySpan<byte> mask)
        where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        int total = columns * rows, bytes = SizeOf(type), valid = mask.IsEmpty ? total : CountValid(mask, total);
        if (valid == total) mask = default;
        Header h = new() { Version = 4, Rows = rows, Columns = columns, Depth = depth, Valid = valid, Block = Block, Type = type, MaxError = type < DataType.Float ? 0.5 : 0 };
        int o = HeaderBytes;
        BinaryPrimitives.WriteInt32LittleEndian(d[o..], 0);
        o += 4;
        if (valid > 0 && valid < total)
        {
            int n = WriteMask(mask[..((total + 7) >> 3)], d[o..]);
            BinaryPrimitives.WriteInt32LittleEndian(d[(o - 4)..], n);
            o += n;
        }
        if (valid == 0) return Finish(d, h, o);

        T[] ranges = ArrayPool<T>.Shared.Rent(2 * depth);
        byte[]? tiles = null, large = null;
        try
        {
            Span<T> low = ranges.AsSpan(0, depth), high = ranges.AsSpan(depth, depth);
            Ranges(s, low, high, mask);
            (h.Min, h.Max) = (double.CreateTruncating(low[0]), double.CreateTruncating(high[0]));
            for (int z = 1; z < depth; z++) (h.Min, h.Max) = (Math.Min(h.Min, double.CreateTruncating(low[z])), Math.Max(h.Max, double.CreateTruncating(high[z])));
            if (h.Min == h.Max) return Finish(d, h, o);
            ToBytes<T>(low, d[o..]);
            ToBytes<T>(high, d[(o + depth * bytes)..]);
            o += 2 * depth * bytes;
            if (low.SequenceEqual(high)) return Finish(d, h, o);

            long room = (long)total * depth * bytes + (long)((columns + 7) / 8) * ((rows + 7) / 8) * depth + 64;
            tiles = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(room));
            int tiled = WriteTiles(s, tiles, h, mask), huffman = 0, best = tiled;
            byte mode = TileMode;
            byte[] chosen = tiles;
            Span<int> lengths = stackalloc int[256];
            Span<uint> codes = stackalloc uint[256];
            bool eight = h.TryHuffman;
            if (eight)
            {
                huffman = ChooseCodes(s, h, mask, lengths, codes, out mode);
                if (huffman > 0 && huffman < tiled) best = huffman; else mode = TileMode;
            }
            long sweep = (long)valid * depth * bytes;
            // Larger tiles have less overhead.
            if (tiled * 8L < (double)total * depth * 1.5 && tiled < 4 * sweep && (huffman == 0 || tiled < 2L * huffman) && (rows > Block || columns > Block))
            {
                h.Block = 2 * Block;
                large = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(room));
                int n = WriteTiles(s, large, h, mask);
                if (n <= best) (best, mode, chosen) = (n, TileMode, large);
                else h.Block = Block;
            }
            if (sweep <= best + (eight ? 1 : 0))
            {
                d[o++] = 1;
                if (mask.IsEmpty) { ToBytes(s, d[o..]); return Finish(d, h, o + (int)sweep); }
                for (int k = 0; s.Length >= depth; k++, s = s[depth..])
                    if (IsValid(mask, k)) { ToBytes(s[..depth], d[o..]); o += depth * bytes; }
                return Finish(d, h, o);
            }
            d[o++] = 0;
            if (eight) d[o++] = mode;
            if (mode != TileMode) return Finish(d, h, o + WriteHuffman(s, d[o..], h, mask, mode == DeltaHuffmanMode, lengths, codes));
            chosen.AsSpan(0, best).CopyTo(d[o..]);
            return Finish(d, h, o + best);
        }
        finally
        {
            ArrayPool<T>.Shared.Return(ranges);
            if (tiles is not null) ArrayPool<byte>.Shared.Return(tiles);
            if (large is not null) ArrayPool<byte>.Shared.Return(large);
        }
    }

    private static int Finish(Span<byte> d, in Header h, int length)
    {
        "Lerc2 "u8.CopyTo(d);
        ReadOnlySpan<int> fields = [h.Rows, h.Columns, h.Depth, h.Valid, h.Block, length, (int)h.Type];
        BinaryPrimitives.WriteInt32LittleEndian(d[6..], h.Version);
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(d[(14 + 4 * i)..], fields[i]);
        BinaryPrimitives.WriteDoubleLittleEndian(d[42..], h.MaxError);
        BinaryPrimitives.WriteDoubleLittleEndian(d[50..], h.Min);
        BinaryPrimitives.WriteDoubleLittleEndian(d[58..], h.Max);
        BinaryPrimitives.WriteUInt32LittleEndian(d[10..], Checksum(d[14..length]));
        return length;
    }

    /// <summary>Runs of five bytes or more and literals, each after a 16-bit count.</summary>
    private static int WriteMask(ReadOnlySpan<byte> s, Span<byte> d)
    {
        const int Shortest = 5;
        int o = 0, start = 0, i = 0;
        while (i < s.Length)
        {
            int run = 1;
            while (i + run < s.Length && s[i + run] == s[i]) run++;
            // The original looks for a run only where another byte follows it.
            if (run < Shortest || i + Shortest >= s.Length) { i++; continue; }
            Literal(s[start..i], d);
            for (int left = run; left > 0;)
            {
                int n = Math.Min(left, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(d[o..], (short)-n);
                d[o + 2] = s[i];
                o += 3;
                left -= n;
            }
            start = i += run;
        }
        Literal(s[start..], d);
        BinaryPrimitives.WriteInt16LittleEndian(d[o..], short.MinValue);
        return o + 2;

        void Literal(ReadOnlySpan<byte> part, Span<byte> d)
        {
            while (part.Length > 0)
            {
                int n = Math.Min(part.Length, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(d[o..], (short)n);
                part[..n].CopyTo(d[(o + 2)..]);
                o += 2 + n;
                part = part[n..];
            }
        }
    }

    private static void Ranges<T>(ReadOnlySpan<T> s, Span<T> low, Span<T> high, ReadOnlySpan<byte> mask) where T : unmanaged, INumber<T>
    {
        bool first = true;
        int depth = low.Length;
        if (mask.IsEmpty && depth == 1)
        {
            (low[0], high[0]) = (System.Numerics.Tensors.TensorPrimitives.Min(s), System.Numerics.Tensors.TensorPrimitives.Max(s));
            return;
        }
        for (int k = 0; s.Length >= depth; k++, s = s[depth..])
        {
            if (!mask.IsEmpty && !IsValid(mask, k)) continue;
            if (first) { s[..depth].CopyTo(low); s[..depth].CopyTo(high); first = false; continue; }
            for (int z = 0; z < depth; z++)
            {
                T v = s[z];
                if (v < low[z]) low[z] = v; else if (v > high[z]) high[z] = v;
            }
        }
    }

    // ---- Tiles ---------------------------------------------------------------------------------------------------

    private static int WriteTiles<T>(ReadOnlySpan<T> s, Span<byte> d, in Header h, ReadOnlySpan<byte> mask) where T : unmanaged, INumber<T>
    {
        int o = 0, block = h.Block;
        Span<T> tile = stackalloc T[block * block];
        Span<uint> levels = stackalloc uint[block * block], sorted = stackalloc uint[block * block];
        for (int y = 0; y < h.Rows; y += block)
            for (int x = 0; x < h.Columns; x += block)
                for (int z = 0; z < h.Depth; z++)
                    o += WriteTile(s, d[o..], h, mask, y, Math.Min(block, h.Rows - y), x, Math.Min(block, h.Columns - x), z, tile, levels, sorted);
        return o;
    }

    private static int WriteTile<T>(ReadOnlySpan<T> s, Span<byte> d, in Header h, ReadOnlySpan<byte> mask, int y, int rows, int x, int columns, int plane,
        Span<T> tile, Span<uint> levels, Span<uint> sorted) where T : unmanaged, INumber<T>
    {
        int n = 0, same = 0, bytes = SizeOf(h.Type), depth = h.Depth;
        T low = T.Zero, high = T.Zero, previous = T.Zero;
        for (int r = 0; r < rows; r++)
        {
            int k = (y + r) * h.Columns + x;
            ReadOnlySpan<T> row = s.Slice(k * depth, columns * depth);
            for (int m = plane; m < row.Length; m += depth, k++)
            {
                if (!mask.IsEmpty && !IsValid(mask, k)) continue;
                T v = row[m];
                if (n == 0)
                {
                    low = high = v;
                    if (mask.IsEmpty && v == previous) same++;
                }
                else
                {
                    if (v < low) low = v; else if (v > high) high = v;
                    if (v == previous) same++;
                }
                previous = v;
                tile[n++] = v;
            }
        }
        byte flag = (byte)((x >> 3 & 15) << 2);
        if (n == 0 || low == T.Zero && high == T.Zero) { d[0] = (byte)(flag | 2); return 1; }
        tile = tile[..n];
        double min = double.CreateTruncating(low), range = double.CreateTruncating(high) - min;
        bool raw = bytes >= 4 && h.Type >= DataType.Float ? low < high : range > (bytes < 4 ? (1 << 15) - 1 : (1 << 30) - 1);
        if (!raw)
        {
            DataType reduced = Reduce(min, h.Type, out int code);
            uint most = h.Type >= DataType.Float ? 0 : (uint)(range + 0.5);
            int size = 1 + SizeOf(reduced);
            bool table = false;
            int entries = 0;
            if (most > 0)
            {
                levels = levels[..n];
                // Differences of small signed samples wrap around.
                uint significant = bytes >= 4 ? uint.MaxValue : (1u << 8 * bytes) - 1;
                for (int i = 0; i < n; i++) levels[i] = uint.CreateTruncating(tile[i] - low) & significant;
                int bits = 32 - BitOperations.LeadingZeroCount(most), simple = 1 + CountBytes(n) + (n * bits + 7 >> 3), packed = simple;
                if (n > 4 && range > 1.5 && 2 * same > n)
                {
                    sorted = sorted[..n];
                    levels.CopyTo(sorted);
                    sorted.Sort();
                    for (int i = 1; i < n; i++) if (sorted[i] != sorted[entries]) sorted[++entries] = sorted[i];
                    int indexBits = 32 - BitOperations.LeadingZeroCount((uint)entries);
                    packed = 1 + CountBytes(n) + 1 + (entries * bits + 7 >> 3) + (n * indexBits + 7 >> 3);
                    table = packed < simple;
                    packed = Math.Min(packed, simple);
                }
                size += packed;
            }
            if (size < 1 + n * bytes)
            {
                d[0] = (byte)(flag | (most == 0 ? 3 : 1) | code << 6);
                WriteValue(d[1..], min, reduced);
                int o = 1 + SizeOf(reduced);
                if (most == 0) return o;
                if (!table) return o + WriteLevels(levels, d[o..], 0);
                for (int i = 0; i < n; i++) levels[i] = (uint)sorted[..(entries + 1)].BinarySearch(levels[i]);
                int bits = 32 - BitOperations.LeadingZeroCount(sorted[entries]);
                o += WriteCount(d[o..], n, bits | 32);
                d[o++] = (byte)(entries + 1);
                o += Pack(sorted.Slice(1, entries), d[o..], bits);
                return o + Pack(levels, d[o..], 32 - BitOperations.LeadingZeroCount((uint)entries));
            }
        }
        d[0] = flag;
        ToBytes<T>(tile, d[1..]);
        return 1 + n * bytes;
    }

    private static int CountBytes(int n) => n < 256 ? 1 : n < 65536 ? 2 : 4;

    private static int WriteCount(Span<byte> d, int n, int code)
    {
        int bytes = CountBytes(n);
        d[0] = (byte)(code | (bytes == 4 ? 0 : 3 - bytes) << 6);
        for (int i = 0; i < bytes; i++) d[1 + i] = (byte)(n >> (8 * i));
        return 1 + bytes;
    }

    private static int WriteLevels(ReadOnlySpan<uint> s, Span<byte> d, int code)
    {
        uint any = 0;
        foreach (uint v in s) any |= v;
        int bits = 32 - BitOperations.LeadingZeroCount(any), o = WriteCount(d, s.Length, bits | code);
        return bits == 0 ? o : o + Pack(s, d[o..], bits);
    }

    private static int Pack(ReadOnlySpan<uint> s, Span<byte> d, int bits)
    {
        ulong acc = 0;
        int have = 0, o = 0;
        foreach (uint v in s)
        {
            acc |= (ulong)v << have;
            have += bits;
            if (have < 32) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(d[o..], (uint)acc);
            (acc, have, o) = (acc >> 32, have - 32, o + 4);
        }
        for (; have > 0; have -= 8, acc >>= 8) d[o++] = (byte)acc;
        return o;
    }

    /// <summary>The smallest type that holds the value.</summary>
    private static DataType Reduce(double z, DataType type, out int code)
    {
        bool b = z is >= 0 and <= 255 && z == Math.Floor(z), s = z is >= short.MinValue and <= short.MaxValue && z == Math.Floor(z);
        switch (type)
        {
            case DataType.Short: code = z is >= sbyte.MinValue and <= sbyte.MaxValue ? 2 : b ? 1 : 0; return type - code;
            case DataType.Int: code = b ? 3 : s ? 2 : z is >= 0 and <= ushort.MaxValue ? 1 : 0; return type - code;
            case DataType.UShort: code = b ? 1 : 0; return type - 2 * code;
            case DataType.UInt: code = b ? 2 : z <= ushort.MaxValue ? 1 : 0; return type - 2 * code;
            case DataType.Float: code = b ? 2 : s ? 1 : 0; return code == 0 ? type : code == 1 ? DataType.Short : DataType.Byte;
            case DataType.Double:
                code = s ? 3 : z is >= int.MinValue and <= int.MaxValue && z == Math.Floor(z) ? 2 : (float)z == z ? 1 : 0;
                return code == 0 ? type : type - 2 * code + 1;
            default: code = 0; return type;
        }
    }

    private static void WriteValue(Span<byte> d, double z, DataType type)
    {
        switch (type)
        {
            case DataType.Char: d[0] = (byte)(sbyte)z; break;
            case DataType.Byte: d[0] = (byte)z; break;
            case DataType.Short: BinaryPrimitives.WriteInt16LittleEndian(d, (short)z); break;
            case DataType.UShort: BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)z); break;
            case DataType.Int: BinaryPrimitives.WriteInt32LittleEndian(d, (int)z); break;
            case DataType.UInt: BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)z); break;
            case DataType.Float: BinaryPrimitives.WriteSingleLittleEndian(d, (float)z); break;
            default: BinaryPrimitives.WriteDoubleLittleEndian(d, z); break;
        }
    }

    // ---- Huffman coding of 8-bit samples -------------------------------------------------------------------------

    private static int ChooseCodes<T>(ReadOnlySpan<T> s, in Header h, ReadOnlySpan<byte> mask, Span<int> lengths, Span<uint> codes, out byte mode) where T : unmanaged, INumber<T>
    {
        Span<int> plain = stackalloc int[256], delta = stackalloc int[256], other = stackalloc int[256];
        plain.Clear();
        delta.Clear();
        Count(s, h, mask, plain, delta);
        int direct = CodeSize(plain, lengths), differences = CodeSize(delta, other);
        mode = HuffmanMode;
        int size = direct;
        if (differences > 0 && (direct == 0 || differences < direct))
        {
            mode = DeltaHuffmanMode;
            other.CopyTo(lengths);
            size = differences;
        }
        if (size > 0) Canonical(lengths, codes);
        return size;
    }

    private static void Count<T>(ReadOnlySpan<T> s, in Header h, ReadOnlySpan<byte> mask, Span<int> plain, Span<int> delta) where T : unmanaged, INumber<T>
    {
        int depth = h.Depth, columns = h.Columns, stride = columns * depth, sign = h.Type == DataType.Char ? 128 : 0;
        for (int z = 0; z < depth; z++)
        {
            int previous = 0;
            for (int y = 0, k = 0; y < h.Rows; y++)
            {
                int m = y * stride + z;
                for (int x = 0; x < columns; x++, k++, m += depth)
                {
                    if (!mask.IsEmpty && !IsValid(mask, k)) continue;
                    int v = byte.CreateTruncating(s[m]);
                    int left = x > 0 && (mask.IsEmpty || IsValid(mask, k - 1)) || y == 0 || !mask.IsEmpty && !IsValid(mask, k - columns) ? previous : byte.CreateTruncating(s[m - stride]);
                    plain[v ^ sign]++;
                    delta[(v - left & 255) ^ sign]++;
                    previous = v;
                }
            }
        }
    }

    /// <summary>Code lengths for a histogram; returns the bytes that table and data take, or 0 when there is no code.</summary>
    private static int CodeSize(ReadOnlySpan<int> histogram, Span<int> lengths)
    {
        // Equal counts are taken in the order of the original's heap, so that the lengths are the same.
        Span<int> weights = stackalloc int[512], first = stackalloc int[512], second = stackalloc int[512], heap = stackalloc int[256];
        int count = 0, nodes = 256;
        first.Fill(-1);
        for (int i = 0; i < 256; i++)
            if (histogram[i] > 0) { weights[i] = -histogram[i]; heap[count++] = i; Up(heap, count - 1, 0, i, weights); }
        lengths.Clear();
        if (count < 2) return 0;
        while (count > 1)
        {
            int a = Pop(heap, ref count, weights), b = Pop(heap, ref count, weights);
            (weights[nodes], first[nodes], second[nodes]) = (weights[a] + weights[b], a, b);
            heap[count++] = nodes;
            Up(heap, count - 1, 0, nodes, weights);
            nodes++;
        }
        // Children come before their parents.
        Span<int> level = stackalloc int[512];
        level.Clear();
        for (int i = nodes - 1; i >= 256; i--) level[first[i]] = level[second[i]] = level[i] + 1;
        int bits = 0, longest = 0;
        for (int i = 0; i < 256; i++)
        {
            if (histogram[i] == 0) continue;
            if (level[i] > 32) return 0;
            lengths[i] = level[i];
            longest = Math.Max(longest, level[i]);
            bits += histogram[i] * level[i];
        }
        FindRange(lengths, out int from, out int to);
        int sum = 0;
        foreach (int n in lengths) sum += n;
        int table = 16 + 1 + CountBytes(to - from) + ((to - from) * (32 - BitOperations.LeadingZeroCount((uint)longest)) + 7 >> 3) + (sum + 31) / 32 * 4;
        return table + 4 * ((bits + 31) / 32 + 1);

        static void Up(Span<int> heap, int hole, int top, int node, ReadOnlySpan<int> weights)
        {
            while (hole > top && weights[heap[(hole - 1) / 2]] < weights[node])
            {
                heap[hole] = heap[(hole - 1) / 2];
                hole = (hole - 1) / 2;
            }
            heap[hole] = node;
        }

        static int Pop(Span<int> heap, ref int count, ReadOnlySpan<int> weights)
        {
            int top = heap[0], last = heap[--count], hole = 0, child = 0;
            while (child < (count - 1) / 2)
            {
                child = 2 * (child + 1);
                if (weights[heap[child]] < weights[heap[child - 1]]) child--;
                heap[hole] = heap[child];
                hole = child;
            }
            if ((count & 1) == 0 && count > 0 && child == (count - 2) / 2)
            {
                child = 2 * (child + 1);
                heap[hole] = heap[child - 1];
                hole = child - 1;
            }
            if (count > 0) Up(heap, hole, 0, last, weights);
            return top;
        }
    }

    /// <summary>The symbols that have codes; the range may wrap around at 256.</summary>
    private static void FindRange(ReadOnlySpan<int> lengths, out int from, out int to)
    {
        from = lengths.IndexOfAnyExcept(0);
        to = lengths.LastIndexOfAnyExcept(0) + 1;
        int gap = 0, gapStart = 0;
        for (int i = 0; i < 256;)
        {
            while (i < 256 && lengths[i] > 0) i++;
            int start = i;
            while (i < 256 && lengths[i] == 0) i++;
            if (i - start > gap) (gapStart, gap) = (start, i - start);
        }
        if (256 - gap < to - from) (from, to) = (gapStart + gap, gapStart + 256);
    }

    /// <summary>The longest codes come first and start at zero.</summary>
    private static void Canonical(ReadOnlySpan<int> lengths, Span<uint> codes)
    {
        codes.Clear();
        uint code = 0;
        int length = 0;
        for (int n = 32; n > 0; n--)
            for (int i = 0; i < 256; i++)
            {
                if (lengths[i] != n) continue;
                if (length != 0) code >>= length - n;
                length = n;
                codes[i] = code++;
            }
    }

    private static int WriteHuffman<T>(ReadOnlySpan<T> s, Span<byte> d, in Header h, ReadOnlySpan<byte> mask, bool delta, ReadOnlySpan<int> lengths, ReadOnlySpan<uint> codes)
        where T : unmanaged, INumber<T>
    {
        FindRange(lengths, out int from, out int to);
        ReadOnlySpan<int> head = [4, 256, from, to];
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteInt32LittleEndian(d[(4 * i)..], head[i]);
        Span<uint> list = stackalloc uint[256];
        for (int i = from; i < to; i++) list[i - from] = (uint)lengths[i & 255];
        int o = 16 + WriteLevels(list[..(to - from)], d[16..], 0);
        ulong acc = 0;
        int have = 0;
        for (int i = from; i < to; i++) if (lengths[i & 255] != 0) Put(d, i & 255, lengths, codes, ref acc, ref have, ref o);
        Flush(d, ref acc, ref have, ref o);
        int depth = h.Depth, columns = h.Columns, stride = columns * depth, sign = h.Type == DataType.Char ? 128 : 0;
        if (!delta)
        {
            for (int k = 0; s.Length >= depth; k++, s = s[depth..])
                if (mask.IsEmpty || IsValid(mask, k)) for (int z = 0; z < depth; z++) Put(d, byte.CreateTruncating(s[z]) ^ sign, lengths, codes, ref acc, ref have, ref o);
        }
        else
        {
            for (int z = 0; z < depth; z++)
            {
                int previous = 0;
                for (int y = 0, k = 0; y < h.Rows; y++)
                {
                    int m = y * stride + z;
                    for (int x = 0; x < columns; x++, k++, m += depth)
                    {
                        if (!mask.IsEmpty && !IsValid(mask, k)) continue;
                        int v = byte.CreateTruncating(s[m]);
                        int left = x > 0 && (mask.IsEmpty || IsValid(mask, k - 1)) || y == 0 || !mask.IsEmpty && !IsValid(mask, k - columns) ? previous : byte.CreateTruncating(s[m - stride]);
                        Put(d, (v - left & 255) ^ sign, lengths, codes, ref acc, ref have, ref o);
                        previous = v;
                    }
                }
            }
        }
        Flush(d, ref acc, ref have, ref o);
        // Decoders read ahead.
        BinaryPrimitives.WriteUInt32LittleEndian(d[o..], 0);
        return o + 4;

        static void Put(Span<byte> d, int symbol, ReadOnlySpan<int> lengths, ReadOnlySpan<uint> codes, ref ulong acc, ref int have, ref int o)
        {
            int n = lengths[symbol];
            acc = acc << n | codes[symbol];
            have += n;
            if (have < 32) return;
            have -= 32;
            BinaryPrimitives.WriteUInt32LittleEndian(d[o..], (uint)(acc >> have));
            o += 4;
        }

        static void Flush(Span<byte> d, ref ulong acc, ref int have, ref int o)
        {
            if (have > 0) { BinaryPrimitives.WriteUInt32LittleEndian(d[o..], (uint)(acc << (32 - have))); o += 4; }
            (acc, have) = (0, 0);
        }
    }
}
