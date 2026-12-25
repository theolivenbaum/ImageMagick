using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Receives finished rows: first row, number of rows and their ARGB pixels (0xAARRGGBB), one row after another.</summary>
internal delegate void ArgbRowSink(int y, int rows, ReadOnlySpan<uint> argb);

/// <summary>Decoder for the VP8L bit stream (lossless WebP and compressed alpha planes); port of dec/vp8l_dec.c.</summary>
internal sealed partial class Vp8LDecoder : IDisposable
{
    private const int LiteralCodes = 256, LengthCodes = 24, DistanceCodes = 40, LengthLimit = LiteralCodes + LengthCodes;
    private const int RootBits = 8, MaxCodeLength = 15, BatchRows = 16;

    private static ReadOnlySpan<byte> CodeLengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>Short distance codes: high nibble rows up, low nibble 8 minus columns left.</summary>
    private static ReadOnlySpan<byte> CodeToPlane =>
    [
        0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a, 0x26, 0x2a, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a,
        0x25, 0x2b, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b, 0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45, 0x4b, 0x34, 0x3c, 0x03,
        0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d, 0x44, 0x4c, 0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
        0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b, 0x32, 0x3e, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f,
        0x64, 0x6c, 0x42, 0x4e, 0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b, 0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e, 0x00, 0x74, 0x7c, 0x41,
        0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d, 0x51, 0x5f, 0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70,
    ];

    /// <summary>
    /// Bit position in the data. Bits past the end read as zero; <see cref="PastEnd"/> tells whether any were consumed.
    /// </summary>
    private struct BitState
    {
        public ulong Bits;
        public int Count, Position;
    }

    /// <summary>Five prefix codes, as offsets into the table array, and shortcuts for literals.</summary>
    private struct Group
    {
        public int Green, Red, Blue, Alpha, Distance;
        /// <summary>Offset of a table that decodes a whole pixel from 6 bits, or -1.</summary>
        public int Packed;
        public bool TrivialLiteral, TrivialCode;
        public uint Literal;
    }

    private sealed class Codes : IDisposable
    {
        public Group[] Groups = [];
        /// <summary>Entries hold value &lt;&lt; 16 | bits.</summary>
        public uint[] Tables = ArrayPool<uint>.Shared.Rent(8192);
        public int Used;
        public uint[]? Image;
        public int ImageBits, ImageWidth;

        public Span<uint> Reserve(int count)
        {
            if (Used + count > Tables.Length)
            {
                uint[] larger = ArrayPool<uint>.Shared.Rent(Math.Max(Used + count, Tables.Length * 2));
                Tables.AsSpan(0, Used).CopyTo(larger);
                ArrayPool<uint>.Shared.Return(Tables);
                Tables = larger;
            }
            return Tables.AsSpan(Used, count);
        }

        public void Dispose()
        {
            ArrayPool<uint>.Shared.Return(Tables);
            Tables = [];
            if (Image != null) ArrayPool<uint>.Shared.Return(Image);
            Image = null;
        }
    }

    private readonly ReadOnlyMemory<byte> _data;
    private readonly bool _alphaOnly;
    private readonly List<Transform> _transforms = new(4);
    private BitState _state;
    private Codes? _codes;
    private int _cacheBits;
    /// <summary>Width of the entropy coded image; smaller than <see cref="Width"/> when pixels are bundled.</summary>
    private int _codedWidth;
    /// <summary>libwebp decodes such alpha planes with bytes, and then tolerates an end of data at the last symbol.</summary>
    private bool _tolerantEnd;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasAlpha { get; private set; }

    private static MagickException Bad() => new("corrupt image: VP8L data");

    /// <summary>A lossless image with its own header.</summary>
    public Vp8LDecoder(ReadOnlyMemory<byte> data) => _data = data;

    /// <summary>An alpha plane: a stream without header, whose green channel is the result.</summary>
    public Vp8LDecoder(ReadOnlyMemory<byte> data, int width, int height)
    {
        _data = data;
        _alphaOnly = true;
        (Width, Height) = (width, height);
    }

    /// <summary>Reads size and alpha flag of a lossless image.</summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> d, out int width, out int height, out bool alpha)
    {
        (width, height, alpha) = (0, 0, false);
        if (d.Length < 5 || d[0] != 0x2F || d[4] >> 5 != 0) return false;
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(d[1..]);
        (width, height, alpha) = ((int)(bits & 0x3FFF) + 1, (int)(bits >> 14 & 0x3FFF) + 1, (bits >> 28 & 1) != 0);
        return true;
    }

    /// <summary>Reads everything up to the pixels: transforms, colour cache size and prefix codes.</summary>
    public void ReadHeader()
    {
        ReadOnlySpan<byte> data = _data.Span;
        if (!_alphaOnly)
        {
            if (!TryReadInfo(data, out int w, out int h, out bool alpha)) throw Bad();
            (Width, Height, HasAlpha) = (w, h, alpha);
            Read(data, 20);
            Read(data, 20);
        }
        int width = Width, seen = 0;
        while (Read(data, 1) != 0) ReadTransform(data, ref width, ref seen);
        _codedWidth = width;
        _cacheBits = ReadCacheBits(data);
        _codes = new Codes();
        ReadCodes(data, _codes, width, Height, _cacheBits, true);
        if (PastEnd(data, _state)) throw Bad();
        _tolerantEnd = _alphaOnly && _transforms is [{ Kind: TransformKind.ColorIndexing }] && _cacheBits == 0
            && Array.TrueForAll(_codes.Groups, g => g.TrivialLiteral);
    }

    public void Dispose()
    {
        _codes?.Dispose();
        _codes = null;
        foreach (Transform t in _transforms)
            if (t.Data != null) ArrayPool<uint>.Shared.Return(t.Data);
        _transforms.Clear();
    }

    // ---- Bits ----

    private static bool PastEnd(ReadOnlySpan<byte> data, in BitState s)
        => (long)s.Position * 8 - s.Count > Math.Max(data.Length, 8) * 8L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Refill(ReadOnlySpan<byte> data, ref ulong bits, ref int count, ref int position)
    {
        if (BinaryPrimitives.TryReadUInt64LittleEndian(data[Math.Min(position, data.Length)..], out ulong next))
        {
            bits |= next << count;
            position += (63 - count) >> 3;
            count |= 56;
        }
        else RefillSlow(data, ref bits, ref count, ref position);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RefillSlow(ReadOnlySpan<byte> data, ref ulong bits, ref int count, ref int position)
    {
        while (count <= 56)
        {
            if (position < data.Length) bits |= (ulong)data[position] << count;
            position++;
            count += 8;
        }
    }

    private int Read(ReadOnlySpan<byte> data, int n)
    {
        Refill(data, ref _state.Bits, ref _state.Count, ref _state.Position);
        int v = (int)(_state.Bits & ((1ul << n) - 1));
        _state.Bits >>= n;
        _state.Count -= n;
        return v;
    }

    // ---- Prefix codes ----

    private int ReadCacheBits(ReadOnlySpan<byte> data)
    {
        if (Read(data, 1) == 0) return 0;
        int bits = Read(data, 4);
        return bits is >= 1 and <= 11 ? bits : throw Bad();
    }

    private static int SubSample(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    private void ReadCodes(ReadOnlySpan<byte> data, Codes codes, int width, int height, int cacheBits, bool allowMeta)
    {
        int groups = 1, groupsInStream = 1;
        int[]? mapping = null;
        if (allowMeta && Read(data, 1) != 0)
        {
            int bits = Read(data, 3) + 2;
            int w = SubSample(width, bits), h = SubSample(height, bits);
            codes.Image = DecodeSubImage(data, w, h);
            (codes.ImageBits, codes.ImageWidth) = (bits, w);
            Span<uint> image = codes.Image.AsSpan(0, w * h);
            foreach (ref uint p in image)
            {
                p = p >> 8 & 0xFFFF;
                groupsInStream = Math.Max(groupsInStream, (int)p + 1);
            }
            groups = groupsInStream;
            if (groupsInStream > 1000 || groupsInStream > (long)width * height)
            {
                // Sparse group numbers: keep only those in use.
                mapping = new int[groupsInStream];
                mapping.AsSpan().Fill(-1);
                groups = 0;
                foreach (ref uint p in image)
                {
                    ref int m = ref mapping[p];
                    if (m < 0) m = groups++;
                    p = (uint)m;
                }
            }
        }
        if (PastEnd(data, _state)) throw Bad();
        codes.Groups = new Group[groups];
        int greenSize = LengthLimit + (cacheBits > 0 ? 1 << cacheBits : 0);
        Span<byte> lengths = stackalloc byte[LengthLimit + 2048];
        for (int i = 0; i < groupsInStream; i++)
        {
            int index = mapping == null ? i : mapping[i], start = codes.Used;
            Group g = default;
            int longest = 0;
            g.Green = ReadCode(data, codes, lengths[..greenSize], ref longest);
            g.Red = ReadCode(data, codes, lengths[..LiteralCodes], ref longest);
            g.Blue = ReadCode(data, codes, lengths[..LiteralCodes], ref longest);
            g.Alpha = ReadCode(data, codes, lengths[..LiteralCodes], ref longest);
            int unused = 0;
            g.Distance = ReadCode(data, codes, lengths[..DistanceCodes], ref unused);
            if (index < 0)
            {
                codes.Used = start;
                continue;
            }
            uint[] t = codes.Tables;
            g.Packed = -1;
            g.TrivialLiteral = ((t[g.Red] | t[g.Blue] | t[g.Alpha]) & 0xFFFF) == 0;
            if (g.TrivialLiteral)
            {
                g.Literal = t[g.Alpha] >> 16 << 24 | t[g.Red] >> 16 << 16 | t[g.Blue] >> 16;
                if (((t[g.Green] | t[g.Distance]) & 0xFFFF) == 0 && t[g.Green] >> 16 < LiteralCodes)
                {
                    g.TrivialCode = true;
                    g.Literal |= t[g.Green] >> 16 << 8;
                }
            }
            if (!g.TrivialCode && longest < PackedBits) g.Packed = BuildPacked(codes, g);
            codes.Groups[index] = g;
        }
    }

    private const int PackedBits = 6;

    /// <summary>
    /// Table that decodes four short literals at once: pairs of (bits, pixel), or (bits | 256, symbol) for other symbols.
    /// </summary>
    private static int BuildPacked(Codes codes, in Group g)
    {
        Span<uint> packed = codes.Reserve(2 << PackedBits);
        uint[] t = codes.Tables;
        for (uint code = 0; code < 1 << PackedBits; code++)
        {
            uint green = t[g.Green + code];
            if (green >> 16 >= LiteralCodes)
            {
                packed[(int)code * 2] = (green & 0xFF) + 256;
                packed[(int)code * 2 + 1] = green >> 16;
                continue;
            }
            uint bits = code >> (int)(green & 0xFF), used = green & 0xFF, pixel = green >> 16 << 8;
            uint red = t[g.Red + bits];
            (bits, used, pixel) = (bits >> (int)(red & 0xFF), used + (red & 0xFF), pixel | red >> 16 << 16);
            uint blue = t[g.Blue + bits];
            (bits, used, pixel) = (bits >> (int)(blue & 0xFF), used + (blue & 0xFF), pixel | blue >> 16);
            uint alpha = t[g.Alpha + bits];
            packed[(int)code * 2] = used + (alpha & 0xFF);
            packed[(int)code * 2 + 1] = pixel | alpha >> 16 << 24;
        }
        int at = codes.Used;
        codes.Used += packed.Length;
        return at;
    }

    private int ReadCode(ReadOnlySpan<byte> data, Codes codes, Span<byte> lengths, ref int longest)
    {
        lengths.Clear();
        if (Read(data, 1) != 0)
        {
            int symbols = Read(data, 1) + 1;
            int first = Read(data, Read(data, 1) == 0 ? 1 : 8), second = symbols == 2 ? Read(data, 8) : first;
            // Only the distance alphabet is smaller than 256; the original then writes into spare room.
            if (first < lengths.Length) lengths[first] = 1;
            if (second < lengths.Length) lengths[second] = 1;
        }
        else ReadCodeLengths(data, lengths);
        if (PastEnd(data, _state)) throw Bad();
        int max = 0;
        foreach (byte l in lengths) max = Math.Max(max, l);
        longest += max;
        // 2704 entries is the largest complete table for 2328 symbols and 8 root bits.
        int size = BuildTable(codes.Reserve(4096), RootBits, lengths);
        int at = codes.Used;
        codes.Used += size;
        return at;
    }

    private void ReadCodeLengths(ReadOnlySpan<byte> data, Span<byte> lengths)
    {
        Span<byte> codeLengths = stackalloc byte[19];
        codeLengths.Clear();
        int codes = Read(data, 4) + 4;
        for (int i = 0; i < codes; i++) codeLengths[CodeLengthOrder[i]] = (byte)Read(data, 3);
        Span<uint> table = stackalloc uint[128];
        BuildTable(table, 7, codeLengths);
        int limit = lengths.Length;
        if (Read(data, 1) != 0)
        {
            limit = 2 + Read(data, 2 + 2 * Read(data, 3));
            if (limit > lengths.Length) throw Bad();
        }
        byte previous = 8;
        for (int symbol = 0; symbol < lengths.Length && limit-- != 0;)
        {
            Refill(data, ref _state.Bits, ref _state.Count, ref _state.Position);
            uint entry = table[(int)(_state.Bits & 127)];
            int used = (int)(entry & 0xFF), code = (int)(entry >> 16);
            _state.Bits >>= used;
            _state.Count -= used;
            if (code < 16)
            {
                lengths[symbol++] = (byte)code;
                if (code != 0) previous = (byte)code;
                continue;
            }
            int repeat = code switch { 16 => 3 + Read(data, 2), 17 => 3 + Read(data, 3), _ => 11 + Read(data, 7) };
            if (symbol + repeat > lengths.Length) throw Bad();
            lengths.Slice(symbol, repeat).Fill(code == 16 ? previous : (byte)0);
            symbol += repeat;
        }
    }

    /// <summary>
    /// Two level decoding table for bit-reversed canonical codes. Returns its size. An entry whose bits exceed the root
    /// bits leads to a second table at the given relative offset.
    /// </summary>
    private static int BuildTable(Span<uint> table, int rootBits, ReadOnlySpan<byte> lengths)
    {
        Span<int> count = stackalloc int[MaxCodeLength + 1], offset = stackalloc int[MaxCodeLength + 2];
        count.Clear();
        foreach (byte l in lengths) count[l]++;
        int symbols = lengths.Length - count[0], space = 0;
        for (int l = 1; l <= MaxCodeLength; l++) space += count[l] << (MaxCodeLength - l);
        if (symbols == 0 || (symbols > 1 && space != 1 << MaxCodeLength)) throw Bad();
        offset[1] = 0;
        for (int l = 1; l <= MaxCodeLength; l++) offset[l + 1] = offset[l] + count[l];
        Span<ushort> sorted = stackalloc ushort[LengthLimit + 2048];
        for (int s = 0; s < lengths.Length; s++)
            if (lengths[s] != 0) sorted[offset[lengths[s]]++] = (ushort)s;
        int size = 1 << rootBits;
        if (symbols == 1)
        {
            table[..size].Fill((uint)sorted[0] << 16);
            return size;
        }
        uint key = 0, mask = (uint)size - 1, low = uint.MaxValue;
        int next = 0, start = 0, tableSize = size, total = size;
        for (int l = 1; l <= rootBits; l++)
            for (; count[l] > 0; count[l]--)
            {
                Replicate(table[..size], (int)key, 1 << l, (uint)sorted[next++] << 16 | (uint)l);
                key = NextKey(key, l);
            }
        for (int l = rootBits + 1; l <= MaxCodeLength; l++)
            for (; count[l] > 0; count[l]--)
            {
                if ((key & mask) != low)
                {
                    start += tableSize;
                    int bits = l - rootBits, left = 1 << bits;
                    for (int n = l; n < MaxCodeLength; left <<= 1)
                    {
                        left -= count[n];
                        if (left <= 0) break;
                        n++;
                        bits = n - rootBits;
                    }
                    tableSize = 1 << bits;
                    total += tableSize;
                    low = key & mask;
                    table[(int)low] = (uint)(start - (int)low) << 16 | (uint)(bits + rootBits);
                }
                Replicate(table.Slice(start, tableSize), (int)(key >> rootBits), 1 << (l - rootBits),
                    (uint)sorted[next++] << 16 | (uint)(l - rootBits));
                key = NextKey(key, l);
            }
        return total;

        static void Replicate(Span<uint> t, int first, int step, uint entry)
        {
            for (int i = first; i < t.Length; i += step) t[i] = entry;
        }

        // Increments a bit-reversed code.
        static uint NextKey(uint key, int length)
        {
            uint step = 1u << (length - 1);
            while ((key & step) != 0) step >>= 1;
            return step != 0 ? (key & (step - 1)) + step : key;
        }
    }

    // ---- Pixels ----

    /// <summary>Decodes a helper image (predictor modes, colour multipliers, palette, meta codes).</summary>
    private uint[] DecodeSubImage(ReadOnlySpan<byte> data, int width, int height)
    {
        int cacheBits = ReadCacheBits(data);
        using Codes codes = new();
        ReadCodes(data, codes, width, height, cacheBits, false);
        if (PastEnd(data, _state)) throw Bad();
        uint[] pixels = ArrayPool<uint>.Shared.Rent(width * height);
        try
        {
            DecodePixels(data, codes, pixels.AsSpan(0, width * height), width, cacheBits, false, null);
            return pixels;
        }
        catch
        {
            ArrayPool<uint>.Shared.Return(pixels);
            throw;
        }
    }

    /// <summary>Decodes the image and hands finished rows to the sink, on this thread and in order.</summary>
    public void Decode(ArgbRowSink sink)
    {
        if (_codes == null) throw new InvalidOperationException();
        int total = _codedWidth * Height;
        uint[] pixels = ArrayPool<uint>.Shared.Rent(total);
        try
        {
            using RowPipeline rows = new(this, pixels, sink, RowParallel.ThreadCount(Height, (long)Width * 16) > 1);
            DecodePixels(_data.Span, _codes, pixels.AsSpan(0, total), _codedWidth, _cacheBits, _tolerantEnd, rows);
            rows.Complete();
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(pixels);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Symbol(uint[] tables, int table, ref ulong bits, ref int count)
    {
        uint e = tables[table + (int)(bits & 0xFF)];
        int extra = (int)(e & 0xFF) - RootBits;
        if (extra > 0)
        {
            int at = table + (int)(bits & 0xFF) + (int)(e >> 16);
            bits >>= RootBits;
            count -= RootBits;
            e = tables[at + (int)(bits & ((1u << extra) - 1))];
        }
        bits >>= (int)(e & 0xFF);
        count -= (int)(e & 0xFF);
        return e >> 16;
    }

    /// <summary>Length or distance: a prefix symbol and extra bits. Needs up to 18 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrefixValue(uint symbol, ref ulong bits, ref int count)
    {
        if (symbol < 4) return (int)symbol + 1;
        int extra = (int)(symbol - 2) >> 1;
        int v = (int)((2 + (symbol & 1)) << extra) + (int)(bits & ((1u << extra) - 1)) + 1;
        bits >>= extra;
        count -= extra;
        return v;
    }

    private void DecodePixels(ReadOnlySpan<byte> data, Codes codes, Span<uint> pixels, int width, int cacheBits,
        bool tolerantEnd, RowPipeline? rows)
    {
        ulong bits = _state.Bits;
        int count = _state.Count, position = _state.Position;
        long limitBits = Math.Max(data.Length, 8) * 8L;
        uint[] tables = codes.Tables;
        Group[] groups = codes.Groups;
        uint[] cache = cacheBits > 0 ? ArrayPool<uint>.Shared.Rent(1 << cacheBits) : [];
        if (cacheBits > 0) Array.Clear(cache, 0, 1 << cacheBits);
        int cacheShift = 32 - cacheBits, cached = 0, cacheLimit = LengthLimit + (cacheBits > 0 ? 1 << cacheBits : 0);
        int mask = codes.ImageBits == 0 ? -1 : (1 << codes.ImageBits) - 1;
        int at = 0, column = 0, row = 0;
        Group g = groups[0];
        try
        {
            while (at < pixels.Length)
            {
                if ((column & mask) == 0 && codes.Image != null)
                    g = groups[codes.Image[(row >> codes.ImageBits) * codes.ImageWidth + (column >> codes.ImageBits)]];
                uint code;
                if (g.TrivialCode)
                {
                    pixels[at] = g.Literal;
                    goto one;
                }
                Refill(data, ref bits, ref count, ref position);
                if (g.Packed >= 0)
                {
                    int e = g.Packed + 2 * (int)(bits & ((1 << PackedBits) - 1));
                    uint used = tables[e];
                    code = tables[e + 1];
                    bits >>= (int)(used & 0xFF);
                    count -= (int)(used & 0xFF);
                    if (used < 256)
                    {
                        pixels[at] = code;
                        goto one;
                    }
                }
                else code = Symbol(tables, g.Green, ref bits, ref count);
                if (code < LiteralCodes)
                {
                    if (g.TrivialLiteral) pixels[at] = g.Literal | code << 8;
                    else
                    {
                        uint red = Symbol(tables, g.Red, ref bits, ref count);
                        uint blue = Symbol(tables, g.Blue, ref bits, ref count);
                        if (count < MaxCodeLength) Refill(data, ref bits, ref count, ref position);
                        uint alpha = Symbol(tables, g.Alpha, ref bits, ref count);
                        pixels[at] = alpha << 24 | red << 16 | code << 8 | blue;
                    }
                }
                else if (code < LengthLimit)
                {
                    int length = PrefixValue(code - LiteralCodes, ref bits, ref count);
                    uint symbol = Symbol(tables, g.Distance, ref bits, ref count);
                    if (count < 18) Refill(data, ref bits, ref count, ref position);
                    int distance = PrefixValue(symbol, ref bits, ref count);
                    if (distance > 120) distance -= 120;
                    else
                    {
                        int plane = CodeToPlane[distance - 1];
                        distance = Math.Max((plane >> 4) * width + 8 - (plane & 15), 1);
                    }
                    if (distance > at || length > pixels.Length - at) throw Bad();
                    CopyBlock(pixels, at, distance, length);
                    at += length;
                    column += length;
                    if (column >= width)
                    {
                        do
                        {
                            column -= width;
                            row++;
                        } while (column >= width);
                        if (position * 8L - count > limitBits && !(tolerantEnd && at == pixels.Length)) throw Bad();
                        rows?.Advance(row);
                    }
                    if ((column & mask) != 0 && codes.Image != null && at < pixels.Length)
                        g = groups[codes.Image[(row >> codes.ImageBits) * codes.ImageWidth + (column >> codes.ImageBits)]];
                    if (cacheBits > 0)
                        for (; cached < at; cached++) cache[(0x1E35A7BDu * pixels[cached]) >> cacheShift] = pixels[cached];
                    if (tolerantEnd && at < pixels.Length && position * 8L - count > limitBits) throw Bad();
                    continue;
                }
                else if (code < cacheLimit)
                {
                    for (; cached < at; cached++) cache[(0x1E35A7BDu * pixels[cached]) >> cacheShift] = pixels[cached];
                    pixels[at] = cache[code - LengthLimit];
                }
                else throw Bad();
            one:
                at++;
                if (++column == width)
                {
                    column = 0;
                    row++;
                    if (position * 8L - count > limitBits && !(tolerantEnd && at == pixels.Length)) throw Bad();
                    if (cacheBits > 0)
                        for (; cached < at; cached++) cache[(0x1E35A7BDu * pixels[cached]) >> cacheShift] = pixels[cached];
                    rows?.Advance(row);
                }
                if (tolerantEnd && at < pixels.Length && position * 8L - count > limitBits) throw Bad();
            }
        }
        finally
        {
            if (cacheBits > 0) ArrayPool<uint>.Shared.Return(cache);
        }
        (_state.Bits, _state.Count, _state.Position) = (bits, count, position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBlock(Span<uint> pixels, int at, int distance, int length)
    {
        Span<uint> target = pixels.Slice(at, length);
        if (distance >= length) pixels.Slice(at - distance, length).CopyTo(target);
        else if (distance == 1) target.Fill(pixels[at - 1]);
        else
        {
            ReadOnlySpan<uint> source = pixels.Slice(at - distance, length);
            for (int i = 0; i < target.Length; i++) target[i] = source[i];
        }
    }
}
