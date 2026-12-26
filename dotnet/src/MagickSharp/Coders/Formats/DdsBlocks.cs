using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>Decodes 4x4 blocks: DXT1 (BC1), DXT3 (BC2), DXT5 (BC3), BC5 and BC7.</summary>
internal static class DdsBlocks
{
    private static byte Red(int c) => (byte)((c >> 11) << 3 | c >> 13);
    private static byte Green(int c) => (byte)((c >> 5 & 63) << 2 | (c >> 9 & 3));
    private static byte Blue(int c) => (byte)((c & 31) << 3 | (c >> 2 & 7));

    /// <summary>Whether a visible pixel of a DXT1 surface uses the transparent colour.</summary>
    public static bool HasTransparency(ReadOnlySpan<byte> s, int width, int height)
    {
        for (int y = 0; y < height; y += 4)
        {
            uint rows = height - y >= 4 ? uint.MaxValue : (1u << (8 * (height - y))) - 1;
            for (int x = 0; x < width; x += 4, s = s[8..])
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(s) > BinaryPrimitives.ReadUInt16LittleEndian(s[2..])) continue;
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]), three = bits & bits >> 1 & 0x55555555 & rows;
                if (width - x < 4) three &= 0x01010101u * ((1u << (2 * (width - x))) - 1);
                if (three != 0) return true;
            }
        }
        return false;
    }

    /// <param name="kind">1: DXT1, 3: DXT3, 4: DXT5, 5: BC5, 7: BC7</param>
    public static void Decode(Image image, ReadOnlyMemory<byte> source, int kind)
    {
        int size = kind == 1 ? 8 : 16, across = (image.Width + 3) / 4, down = (image.Height + 3) / 4;
        RowParallel.ForRange(down, across * 48L, (from, to) =>
        {
            Span<byte> pixels = stackalloc byte[64];
            for (int by = from; by < to; by++)
            {
                ReadOnlySpan<byte> s = source.Span.Slice(by * across * size, across * size);
                int rows = Math.Min(4, image.Height - 4 * by), n = image.Channels;
                for (int bx = 0; bx < across; bx++, s = s[size..])
                {
                    switch (kind)
                    {
                        case 1: Colors(s, pixels, false); break;
                        case 3:
                            Colors(s[8..], pixels, true);
                            for (int i = 0; i < 16; i++) pixels[4 * i + 3] = (byte)(17 * (s[i >> 1] >> (4 * (i & 1)) & 15));
                            break;
                        case 4:
                            Colors(s[8..], pixels, true);
                            Alphas(s, pixels);
                            break;
                        case 5: Bc5(s, pixels); break;
                        default: Bc7(s, pixels); break;
                    }
                    int columns = Math.Min(4, image.Width - 4 * bx);
                    for (int y = 0; y < rows; y++)
                    {
                        Span<float> t = image.MutableRow(4 * by + y).Slice(4 * bx * n, columns * n);
                        ReadOnlySpan<byte> p = pixels.Slice(16 * y, 16);
                        if (n == 4)
                        {
                            SampleConversion.FromBytes(p[..(4 * columns)], t);
                            continue;
                        }
                        for (; t.Length >= 3; t = t[3..], p = p[4..]) (t[0], t[1], t[2]) = (257f * p[0], 257f * p[1], 257f * p[2]);
                    }
                }
            }
        });
    }

    private static void Colors(ReadOnlySpan<byte> s, Span<byte> pixels, bool opaque)
    {
        int c0 = BinaryPrimitives.ReadUInt16LittleEndian(s), c1 = BinaryPrimitives.ReadUInt16LittleEndian(s[2..]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
        int r0 = Red(c0), g0 = Green(c0), b0 = Blue(c0), r1 = Red(c1), g1 = Green(c1), b1 = Blue(c1);
        Span<uint> c = stackalloc uint[4];
        c[0] = Pack(r0, g0, b0);
        c[1] = Pack(r1, g1, b1);
        if (opaque || c0 > c1)
        {
            c[2] = Pack((2 * r0 + r1) / 3, (2 * g0 + g1) / 3, (2 * b0 + b1) / 3);
            c[3] = Pack((r0 + 2 * r1) / 3, (g0 + 2 * g1) / 3, (b0 + 2 * b1) / 3);
        }
        else
        {
            c[2] = Pack((r0 + r1) / 2, (g0 + g1) / 2, (b0 + b1) / 2);
            c[3] = 0;
        }
        for (int i = 0; i < 16; i++, bits >>= 2) BinaryPrimitives.WriteUInt32LittleEndian(pixels[(4 * i)..], c[(int)(bits & 3)]);

        static uint Pack(int r, int g, int b) => (uint)(r | g << 8 | b << 16) | 0xff000000;
    }

    private static void Alphas(ReadOnlySpan<byte> s, Span<byte> pixels)
    {
        ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(s) >> 16;
        int a0 = s[0], a1 = s[1];
        Span<byte> a = stackalloc byte[8];
        (a[0], a[1]) = (s[0], s[1]);
        for (int i = 2; i < 8; i++)
            a[i] = (byte)(a0 > a1 ? ((8 - i) * a0 + (i - 1) * a1) / 7 : i == 6 ? 0 : i == 7 ? 255 : ((6 - i) * a0 + (i - 1) * a1) / 5);
        for (int i = 0; i < 16; i++, bits >>= 3) pixels[4 * i + 3] = a[(int)(bits & 7)];
    }

    private static void Bc5(ReadOnlySpan<byte> s, Span<byte> pixels)
    {
        pixels.Clear();
        Span<byte> v = stackalloc byte[8];
        for (int c = 0; c < 2; c++, s = s[8..])
        {
            ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(s) >> 16;
            (v[0], v[1]) = (s[0], s[1]);
            int mode = s[0] > s[1] ? 6 : 4;
            for (int i = 0; i < mode; i++) v[i + 2] = (byte)(int)(((mode - i) * (float)s[0] + (i + 1) * (float)s[1]) / (mode + 1));
            if (mode == 4) (v[6], v[7]) = (0, 255);
            for (int i = 0; i < 16; i++, bits >>= 3) pixels[4 * i + c] = v[(int)(bits & 7)];
        }
    }

    private readonly record struct Mode(int PartitionBits, int Subsets, int ColorBits, int AlphaBits, bool Shared, int IndexBits, int Index2Bits);

    private static readonly Mode[] Modes =
    [
        new(4, 3, 4, 0, true, 3, 0), new(6, 2, 6, 0, true, 3, 0), new(6, 3, 5, 0, false, 2, 0), new(6, 2, 7, 0, true, 2, 0),
        new(0, 1, 5, 6, false, 2, 3), new(0, 1, 7, 8, false, 2, 2), new(0, 1, 7, 7, true, 4, 0), new(6, 2, 5, 5, true, 2, 0),
    ];

    private static ReadOnlySpan<byte> Weights => [0, 21, 43, 64, 0, 9, 18, 27, 37, 46, 55, 64, 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static int Weight(int index, int bits) => Weights[(bits == 2 ? 0 : bits == 3 ? 4 : 12) + index];

    /// <summary>Takes bits from the low end of a block.</summary>
    private ref struct Bits(UInt128 value)
    {
        private UInt128 _value = value;

        public int Take(int count)
        {
            int v = (int)(ulong)_value & ((1 << count) - 1);
            _value >>= count;
            return v;
        }
    }

    private static void Bc7(ReadOnlySpan<byte> s, Span<byte> pixels)
    {
        if (s[0] == 0)
        {
            pixels.Clear();
            return;
        }
        int number = System.Numerics.BitOperations.TrailingZeroCount(s[0]);
        Mode mode = Modes[number];
        Bits bits = new(BinaryPrimitives.ReadUInt128LittleEndian(s));
        bits.Take(number + 1);
        int partition = bits.Take(mode.PartitionBits), rotation = number is 4 or 5 ? bits.Take(2) : 0, selector = number == 4 ? bits.Take(1) : 0;
        int ends = 2 * mode.Subsets;
        Span<int> e = stackalloc int[24];
        for (int c = 0; c < 4; c++)
        {
            int precision = c == 3 ? mode.AlphaBits : mode.ColorBits;
            for (int i = 0; i < ends; i++) e[4 * i + c] = precision == 0 ? 255 : bits.Take(precision);
        }
        int extra = mode.Shared ? 1 : 0;
        if (mode.Shared)
        {
            // Mode 1 has one bit for both ends of a subset.
            int shared = 0;
            for (int i = 0; i < ends; i++)
            {
                if (number != 1 || (i & 1) == 0) shared = bits.Take(1);
                for (int c = 0; c < 4; c++) e[4 * i + c] = e[4 * i + c] << 1 | shared;
            }
        }
        for (int i = 0; i < ends; i++)
        {
            for (int c = 0; c < 4; c++)
            {
                int precision = (c == 3 ? mode.AlphaBits : mode.ColorBits) + extra, v = e[4 * i + c] << (8 - precision) & 255;
                e[4 * i + c] = c == 3 && mode.AlphaBits == 0 ? 255 : v | v >> precision;
            }
        }
        Span<int> second = stackalloc int[16];
        second.Clear();
        int indexBits = mode.IndexBits;
        if (selector == 1)
        {
            indexBits = 3;
            for (int i = 0; i < 16; i++) second[i] = bits.Take(i == 0 ? 1 : 2);
        }
        uint subsets = mode.Subsets == 1 ? 0 : DdsTables.Partitions[(mode.Subsets - 2) * 64 + partition];
        Span<int> first = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            int subset = (int)(subsets >> (2 * i)) & 3, table = subset == 0 ? 0 : subset == 1 ? mode.Subsets - 1 : 3;
            first[i] = bits.Take(DdsTables.Anchors[table * 64 + partition] == i ? indexBits - 1 : indexBits);
        }
        if (number == 5 || number == 4 && selector == 0)
            for (int i = 0; i < 16; i++) second[i] = bits.Take(i == 0 ? mode.Index2Bits - 1 : mode.Index2Bits);
        for (int i = 0; i < 16; i++)
        {
            int at = 8 * ((int)(subsets >> (2 * i)) & 3), weight = Weight(first[i], indexBits);
            int alphaWeight = number is not (4 or 5) ? weight : Weight(second[i], number == 4 && selector == 0 ? 3 : 2);
            Span<byte> p = pixels.Slice(4 * i, 4);
            for (int c = 0; c < 4; c++)
            {
                int w = c == 3 ? alphaWeight : weight;
                p[c] = (byte)((64 - w) * e[at + c] + w * e[at + 4 + c] + 32 >> 6);
            }
            if (rotation != 0) (p[3], p[rotation - 1]) = (p[rotation - 1], p[3]);
        }
    }
}
