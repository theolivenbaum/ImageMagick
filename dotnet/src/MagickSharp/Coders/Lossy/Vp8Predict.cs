using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Intra prediction and inverse transforms of VP8 on a work area with a stride of 32 bytes, whose row above and column
/// left of a block hold the neighbours. Shared by decoder and encoder.
/// </summary>
internal static class Vp8Predict
{
    internal const int Stride = 32;
    internal const int DC = 0, TM = 1, V = 2, H = 3, RD = 4, VR = 5, LD = 6, VL = 7, HD = 8, HU = 9;

    private const ulong LowBits = 0x0101010101010101, HighBits = ~LowBits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Load(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> s, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(s[at..], v);

    /// <summary>Per byte (a + b + 1) / 2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average2(ulong a, ulong b) => (a | b) - (((a ^ b) & HighBits) >> 1);

    /// <summary>Per byte (a + 2 b + c + 2) / 4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average3(ulong a, ulong b, ulong c) => Average2((a & c) + (((a ^ c) & HighBits) >> 1), b);

    /// <summary>Predicts a 4x4 block; needs four pixels above right.</summary>
    internal static void Luma4(int mode, Span<byte> work, int at)
    {
        Span<byte> d = work.Slice(at - Stride - 1, 4 * Stride + 5);
        const int Row0 = Stride + 1, Row1 = Row0 + Stride, Row2 = Row1 + Stride, Row3 = Row2 + Stride;
        uint row0, row1, row2, row3;
        // X A B C D E F G in memory order, then H.
        ulong top = BinaryPrimitives.ReadUInt64LittleEndian(d);
        switch (mode)
        {
            case DC:
            {
                int sum = 4 + d[1] + d[2] + d[3] + d[4] + d[Row0 - 1] + d[Row1 - 1] + d[Row2 - 1] + d[Row3 - 1];
                row0 = row1 = row2 = row3 = (uint)(sum >> 3) * 0x01010101u;
                break;
            }
            case TM:
                TrueMotion4(d);
                return;
            case V:
                row0 = row1 = row2 = row3 = (uint)Average3(top, top >> 8, top >> 16);
                break;
            case H:
            {
                int a = d[0], b = d[Row0 - 1], c = d[Row1 - 1], e = d[Row2 - 1], f = d[Row3 - 1];
                row0 = (uint)(a + 2 * b + c + 2 >> 2) * 0x01010101u;
                row1 = (uint)(b + 2 * c + e + 2 >> 2) * 0x01010101u;
                row2 = (uint)(c + 2 * e + f + 2 >> 2) * 0x01010101u;
                row3 = (uint)(e + 3 * f + 2 >> 2) * 0x01010101u;
                break;
            }
            case LD:
            {
                ulong s = top >> 8 | (ulong)d[8] << 56;
                ulong v = Average3(s, s >> 8 | (ulong)d[8] << 56, s >> 16 | (ulong)(d[8] * 0x0101u) << 48);
                (row0, row1, row2, row3) = ((uint)v, (uint)(v >> 8), (uint)(v >> 16), (uint)(v >> 24));
                break;
            }
            case VL:
            {
                ulong s = top >> 8 | (ulong)d[8] << 56;
                ulong two = Average2(s, s >> 8), three = Average3(s, s >> 8, s >> 16);
                row0 = (uint)two;
                row1 = (uint)three;
                row2 = (uint)(two >> 8) & 0xFFFFFF | (uint)(three >> 32 & 0xFF) << 24;
                row3 = (uint)(three >> 8) & 0xFFFFFF | (uint)(three >> 40 & 0xFF) << 24;
                break;
            }
            default:
            {
                // L K J I X A B C, from bottom left to top right.
                ulong s = top << 32 | (uint)(d[Row3 - 1] | d[Row2 - 1] << 8 | d[Row1 - 1] << 16 | d[Row0 - 1] << 24);
                if (mode == RD)
                {
                    ulong v = Average3(s, s >> 8 | (ulong)d[4] << 56, s >> 16 | (ulong)(d[4] * 0x0101u) << 48);
                    (row3, row2, row1, row0) = ((uint)v, (uint)(v >> 8), (uint)(v >> 16), (uint)(v >> 24));
                }
                else if (mode == VR)
                {
                    ulong three = Average3(s, s >> 8, s >> 16 | (ulong)d[4] << 48);
                    row0 = (uint)Average2(top, top >> 8);
                    row1 = (uint)(three >> 24);
                    row2 = row0 << 8 | (uint)(three >> 16) & 0xFF;
                    row3 = row1 << 8 | (uint)(three >> 8) & 0xFF;
                }
                else if (mode == HD)
                {
                    ulong two = Average2(s, s >> 8), three = Average3(s, s >> 8, s >> 16);
                    uint a = (uint)(two & 0xFF | (three & 0xFF) << 8), b = (uint)(two >> 8 & 0xFF | (three >> 8 & 0xFF) << 8);
                    uint c = (uint)(two >> 16 & 0xFF | (three >> 16 & 0xFF) << 8), e = (uint)(two >> 24 & 0xFF | (three >> 24 & 0xFF) << 8);
                    row3 = a | b << 16;
                    row2 = b | c << 16;
                    row1 = c | e << 16;
                    row0 = e | (uint)(three >> 32 & 0xFFFF) << 16;
                }
                else
                {
                    int i = d[Row0 - 1], j = d[Row1 - 1], k = d[Row2 - 1], l = d[Row3 - 1];
                    uint a = (uint)(i + j + 1 >> 1 | i + 2 * j + k + 2 >> 2 << 8);
                    uint b = (uint)(j + k + 1 >> 1 | j + 2 * k + l + 2 >> 2 << 8);
                    uint c = (uint)(k + l + 1 >> 1 | k + 3 * l + 2 >> 2 << 8);
                    row3 = (uint)l * 0x01010101u;
                    row0 = a | b << 16;
                    row1 = b | c << 16;
                    row2 = c | row3 << 16;
                }
                break;
            }
        }
        Store(d, Row0, row0);
        Store(d, Row1, row1);
        Store(d, Row2, row2);
        Store(d, Row3, row3);
    }

    private static void TrueMotion4(Span<byte> d)
    {
        Vector128<short> top = Vector128.WidenLower(Vector128.CreateScalar(Load(d, 1)).AsByte()).AsInt16() - Vector128.Create((short)d[0]);
        for (int y = Stride; y <= 4 * Stride; y += Stride)
            Store(d, y + 1, Pack(top + Vector128.Create((short)d[y]), default).AsUInt32().ToScalar());
    }

    /// <summary>16x16 luma prediction. DC leaves out missing neighbours.</summary>
    internal static void Luma16(int mode, Span<byte> work, int at, bool hasTop, bool hasLeft)
    {
        Span<byte> d = work.Slice(at - Stride - 1, 16 * Stride + 17);
        Vector128<byte> top = Vector128.Create<byte>(d.Slice(1, 16));
        switch (mode)
        {
            case V: break;
            case H:
                for (int y = 1; y <= 16; y++) Vector128.Create(d[y * Stride]).CopyTo(d.Slice(y * Stride + 1, 16));
                return;
            case TM:
            {
                Vector128<short> corner = Vector128.Create((short)d[0]);
                Vector128<short> low = Vector128.WidenLower(top).AsInt16() - corner, high = Vector128.WidenUpper(top).AsInt16() - corner;
                for (int y = 1; y <= 16; y++)
                {
                    Vector128<short> left = Vector128.Create((short)d[y * Stride]);
                    Pack(low + left, high + left).CopyTo(d.Slice(y * Stride + 1, 16));
                }
                return;
            }
            default:
            {
                int sum = 0, value = 0x80;
                if (hasTop) sum += Vector128.Sum(Vector128.WidenLower(top) + Vector128.WidenUpper(top));
                if (hasLeft) for (int y = 1; y <= 16; y++) sum += d[y * Stride];
                if (hasTop && hasLeft) value = sum + 16 >> 5;
                else if (hasTop || hasLeft) value = sum + 8 >> 4;
                top = Vector128.Create((byte)value);
                break;
            }
        }
        for (int y = 1; y <= 16; y++) top.CopyTo(d.Slice(y * Stride + 1, 16));
    }

    /// <summary>8x8 chroma prediction.</summary>
    internal static void Chroma8(int mode, Span<byte> work, int at, bool hasTop, bool hasLeft)
    {
        Span<byte> d = work.Slice(at - Stride - 1, 8 * Stride + 9);
        ulong row = BinaryPrimitives.ReadUInt64LittleEndian(d[1..]);
        switch (mode)
        {
            case V: break;
            case H:
                for (int y = 1; y <= 8; y++) BinaryPrimitives.WriteUInt64LittleEndian(d[(y * Stride + 1)..], d[y * Stride] * LowBits);
                return;
            case TM:
            {
                Vector128<short> top = Vector128.WidenLower(Vector128.CreateScalar(row).AsByte()).AsInt16() - Vector128.Create((short)d[0]);
                for (int y = 1; y <= 8; y++)
                    BinaryPrimitives.WriteUInt64LittleEndian(d[(y * Stride + 1)..],
                        Pack(top + Vector128.Create((short)d[y * Stride]), default).AsUInt64().ToScalar());
                return;
            }
            default:
            {
                int sum = 0, value = 0x80;
                if (hasTop) sum += Vector128.Sum(Vector128.WidenLower(Vector128.CreateScalar(row).AsByte()));
                if (hasLeft) for (int y = 1; y <= 8; y++) sum += d[y * Stride];
                if (hasTop && hasLeft) value = sum + 8 >> 4;
                else if (hasTop || hasLeft) value = sum + 4 >> 3;
                row = (ulong)value * LowBits;
                break;
            }
        }
        for (int y = 1; y <= 8; y++) BinaryPrimitives.WriteUInt64LittleEndian(d[(y * Stride + 1)..], row);
    }

    // ---- Transforms ----

    /// <summary>packuswb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Pack(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(a, b);
        Vector128<short> zero = Vector128<short>.Zero, max = Vector128.Create((short)255);
        return Vector128.Narrow(Vector128.Min(Vector128.Max(a, zero), max), Vector128.Min(Vector128.Max(b, zero), max)).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> MultiplyHigh(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, b);
        Vector128<int> ai = a.AsInt32(), bi = b.AsInt32();
        Vector128<int> even = ((ai << 16) >> 16) * ((bi << 16) >> 16), odd = (ai >> 16) * (bi >> 16);
        return ((even >>> 16) | (odd & Vector128.Create(unchecked((int)0xFFFF0000)))).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> ZipLow(Vector128<short> a, Vector128<short> b) => Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : (Vector128.WidenLower(a.AsUInt16()) | (Vector128.WidenLower(b.AsUInt16()) << 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> ZipHigh(Vector128<short> a, Vector128<short> b) => Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : (Vector128.WidenUpper(a.AsUInt16()) | (Vector128.WidenUpper(b.AsUInt16()) << 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> ZipLow(Vector128<int> a, Vector128<int> b) => Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : (Vector128.WidenLower(a.AsUInt32()) | (Vector128.WidenLower(b.AsUInt32()) << 32)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> ZipHigh(Vector128<int> a, Vector128<int> b) => Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : (Vector128.WidenUpper(a.AsUInt32()) | (Vector128.WidenUpper(b.AsUInt32()) << 32)).AsInt32();

    /// <summary>Transposes two 4x4 blocks held side by side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        // a0 b0 a1 b1 a2 b2 a3 b3 | c0 d0 ... for the first block (low halves), then the second one.
        Vector128<int> a = ZipLow(r0, r1).AsInt32(), b = ZipLow(r2, r3).AsInt32();
        Vector128<int> c = ZipHigh(r0, r1).AsInt32(), d = ZipHigh(r2, r3).AsInt32();
        Vector128<long> e = ZipLow(a, b).AsInt64(), f = ZipHigh(a, b).AsInt64(), g = ZipLow(c, d).AsInt64(), h = ZipHigh(c, d).AsInt64();
        r0 = Vector128.Create(e.GetLower(), g.GetLower()).AsInt16();
        r1 = Vector128.Create(e.GetUpper(), g.GetUpper()).AsInt16();
        r2 = Vector128.Create(f.GetLower(), h.GetLower()).AsInt16();
        r3 = Vector128.Create(f.GetUpper(), h.GetUpper()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        Vector128<short> k1 = Vector128.Create((short)20091), k2 = Vector128.Create((short)-30068);
        Vector128<short> a = r0 + r2, b = r0 - r2;
        Vector128<short> c = r1 - r3 + (MultiplyHigh(r1, k2) - MultiplyHigh(r3, k1));
        Vector128<short> d = r1 + r3 + (MultiplyHigh(r1, k1) + MultiplyHigh(r3, k2));
        (r0, r1, r2, r3) = (a + d, b + c, b - c, a - d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        Butterfly(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        r0 += Vector128.Create((short)4);
        Butterfly(ref r0, ref r1, ref r2, ref r3);
        (r0, r1, r2, r3) = (r0 >> 3, r1 >> 3, r2 >> 3, r3 >> 3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
    }

    /// <summary>Adds the inverse transform of 16 coefficients to a block.</summary>
    internal static void AddTransform(ReadOnlySpan<short> c, Span<byte> work, int at)
    {
        Vector128<short> low = Vector128.Create(c[..8]), high = Vector128.Create(c.Slice(8, 8));
        Vector128<short> r0 = low, r1 = Vector128.Create(low.GetUpper(), low.GetUpper()), r2 = high, r3 = Vector128.Create(high.GetUpper(), high.GetUpper());
        Inverse(ref r0, ref r1, ref r2, ref r3);
        Span<byte> d = work.Slice(at, 3 * Stride + 4);
        AddRow(d, 0, r0);
        AddRow(d, Stride, r1);
        AddRow(d, 2 * Stride, r2);
        AddRow(d, 3 * Stride, r3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddRow(Span<byte> d, int at, Vector128<short> v)
        {
            Vector128<short> p = Vector128.WidenLower(Vector128.CreateScalar(Load(d, at)).AsByte()).AsInt16() + v;
            Store(d, at, Pack(p, p).AsUInt32().ToScalar());
        }
    }

    /// <summary>Adds the inverse transforms of 2 * 16 coefficients to two blocks side by side.</summary>
    internal static void AddTransform2(ReadOnlySpan<short> c, Span<byte> work, int at)
    {
        Vector128<short> a = Vector128.Create(c[..8]), b = Vector128.Create(c.Slice(8, 8));
        Vector128<short> e = Vector128.Create(c.Slice(16, 8)), f = Vector128.Create(c.Slice(24, 8));
        Vector128<short> r0 = Vector128.Create(a.GetLower(), e.GetLower()), r1 = Vector128.Create(a.GetUpper(), e.GetUpper());
        Vector128<short> r2 = Vector128.Create(b.GetLower(), f.GetLower()), r3 = Vector128.Create(b.GetUpper(), f.GetUpper());
        Inverse(ref r0, ref r1, ref r2, ref r3);
        Span<byte> d = work.Slice(at, 3 * Stride + 8);
        AddRow(d, 0, r0);
        AddRow(d, Stride, r1);
        AddRow(d, 2 * Stride, r2);
        AddRow(d, 3 * Stride, r3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddRow(Span<byte> d, int at, Vector128<short> v)
        {
            Span<byte> s = d.Slice(at, 8);
            Vector128<short> p = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte()).AsInt16() + v;
            BinaryPrimitives.WriteUInt64LittleEndian(s, Pack(p, p).AsUInt64().ToScalar());
        }
    }

    /// <summary>Adds the inverse transform of a lone DC coefficient.</summary>
    internal static void AddDc(int dc, Span<byte> work, int at)
    {
        Span<byte> d = work.Slice(at, 3 * Stride + 4);
        Vector128<short> v = Vector128.Create((short)(dc + 4 >> 3));
        for (int y = 0; y <= 3 * Stride; y += Stride)
        {
            Vector128<short> p = Vector128.WidenLower(Vector128.CreateScalar(Load(d, y)).AsByte()).AsInt16() + v;
            Store(d, y, Pack(p, p).AsUInt32().ToScalar());
        }
    }

    /// <summary>Inverse Walsh-Hadamard transform; the results are the DC coefficients of 16 blocks.</summary>
    internal static void InverseWht(ReadOnlySpan<short> c, Span<short> blocks)
    {
        Span<int> t = stackalloc int[16];
        c = c[..16];
        for (int i = 0; i < 4; i++)
        {
            int a0 = c[i] + c[12 + i], a1 = c[4 + i] + c[8 + i], a2 = c[4 + i] - c[8 + i], a3 = c[i] - c[12 + i];
            t[i] = a0 + a1;
            t[8 + i] = a0 - a1;
            t[4 + i] = a3 + a2;
            t[12 + i] = a3 - a2;
        }
        for (int i = 0; i < 4; i++)
        {
            int dc = t[i * 4] + 3, a0 = dc + t[3 + i * 4], a1 = t[1 + i * 4] + t[2 + i * 4], a2 = t[1 + i * 4] - t[2 + i * 4], a3 = dc - t[3 + i * 4];
            Span<short> row = blocks.Slice(i * 64, 49);
            row[0] = (short)(a0 + a1 >> 3);
            row[16] = (short)(a3 + a2 >> 3);
            row[32] = (short)(a0 - a1 >> 3);
            row[48] = (short)(a3 - a2 >> 3);
        }
    }
}
