using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Av1;

/// <summary>Integer vector primitives of the AV1 codec that the vector API lacks.</summary>
internal static class Av1Vectors
{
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> Low64(Vector128<int> a, Vector128<int> b) => Vector128.Create(a.GetLower(), b.GetLower()).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> High64(Vector128<int> a, Vector128<int> b) => Sse2.IsSupported
        ? Sse2.UnpackHigh(a.AsInt64(), b.AsInt64()).AsInt16() : Vector128.Create(a.GetUpper(), b.GetUpper()).AsInt16();

    /// <summary>pmaddwd: a0*b0+a1*b1 per 32-bit element.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> MultiplyAddPairs(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(a, b);
        Vector128<int> ai = a.AsInt32(), bi = b.AsInt32();
        return ((ai << 16) >> 16) * ((bi << 16) >> 16) + (ai >> 16) * (bi >> 16);
    }

    /// <summary>(a * b + 0x4000) >> 15.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<short> MultiplyRound(Vector128<short> a, Vector128<short> b)
    {
        if (Ssse3.IsSupported) return Ssse3.MultiplyHighRoundScale(a, b);
        (Vector128<int> al, Vector128<int> ah) = Vector128.Widen(a);
        (Vector128<int> bl, Vector128<int> bh) = Vector128.Widen(b);
        Vector128<int> round = Vector128.Create(1 << 14);
        return Vector128.Narrow((al * bl + round) >> 15, (ah * bh + round) >> 15);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> MultiplyRound(Vector256<short> a, Vector256<short> b)
        => Avx2.IsSupported ? Avx2.MultiplyHighRoundScale(a, b)
            : Vector256.Create(MultiplyRound(a.GetLower(), b.GetLower()), MultiplyRound(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (Vector128<short>, Vector128<short>, Vector128<short>, Vector128<short>, Vector128<short>, Vector128<short>,
        Vector128<short>, Vector128<short>) Transpose(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d,
        Vector128<short> e, Vector128<short> f, Vector128<short> g, Vector128<short> h)
    {
        Vector128<int> ab0 = ZipLow(a, b).AsInt32(), ab1 = ZipHigh(a, b).AsInt32(), cd0 = ZipLow(c, d).AsInt32(), cd1 = ZipHigh(c, d).AsInt32();
        Vector128<int> ef0 = ZipLow(e, f).AsInt32(), ef1 = ZipHigh(e, f).AsInt32(), gh0 = ZipLow(g, h).AsInt32(), gh1 = ZipHigh(g, h).AsInt32();
        Vector128<int> p0 = ZipLow(ab0, cd0), p1 = ZipHigh(ab0, cd0), p2 = ZipLow(ab1, cd1), p3 = ZipHigh(ab1, cd1);
        Vector128<int> q0 = ZipLow(ef0, gh0), q1 = ZipHigh(ef0, gh0), q2 = ZipLow(ef1, gh1), q3 = ZipHigh(ef1, gh1);
        return (Low64(p0, q0), High64(p0, q0), Low64(p1, q1), High64(p1, q1), Low64(p2, q2), High64(p2, q2), Low64(p3, q3), High64(p3, q3));
    }

    /// <summary>Transposes 8 x 8 values in place.</summary>
    internal static void Transpose8(Span<Vector128<short>> s)
    {
        s = s[..8];
        (s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7]) = Transpose(s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7]);
    }

    /// <summary>Transposes 16 x 16 values in place.</summary>
    internal static void Transpose16(Span<Vector256<short>> s)
    {
        s = s[..16];
        // The upper half goes next to the lower one first; then every lane is an 8 x 8 block of its own.
        for (int i = 0; i < 8; i++)
        {
            Vector256<short> a = s[i], b = s[i + 8];
            s[i] = Vector256.Create(a.GetLower(), b.GetLower());
            s[i + 8] = Vector256.Create(a.GetUpper(), b.GetUpper());
        }
        Lanes(s[..8]);
        Lanes(s[8..]);

        static void Lanes(Span<Vector256<short>> s)
        {
            s = s[..8];
            Vector256<int> ab0 = CodecSimd.UnpackLow(s[0], s[1]).AsInt32(), ab1 = CodecSimd.UnpackHigh(s[0], s[1]).AsInt32();
            Vector256<int> cd0 = CodecSimd.UnpackLow(s[2], s[3]).AsInt32(), cd1 = CodecSimd.UnpackHigh(s[2], s[3]).AsInt32();
            Vector256<int> ef0 = CodecSimd.UnpackLow(s[4], s[5]).AsInt32(), ef1 = CodecSimd.UnpackHigh(s[4], s[5]).AsInt32();
            Vector256<int> gh0 = CodecSimd.UnpackLow(s[6], s[7]).AsInt32(), gh1 = CodecSimd.UnpackHigh(s[6], s[7]).AsInt32();
            Vector256<int> p0 = CodecSimd.UnpackLow(ab0, cd0), p1 = CodecSimd.UnpackHigh(ab0, cd0);
            Vector256<int> p2 = CodecSimd.UnpackLow(ab1, cd1), p3 = CodecSimd.UnpackHigh(ab1, cd1);
            Vector256<int> q0 = CodecSimd.UnpackLow(ef0, gh0), q1 = CodecSimd.UnpackHigh(ef0, gh0);
            Vector256<int> q2 = CodecSimd.UnpackLow(ef1, gh1), q3 = CodecSimd.UnpackHigh(ef1, gh1);
            s[0] = CodecSimd.UnpackLow64(p0, q0);
            s[1] = CodecSimd.UnpackHigh64(p0, q0);
            s[2] = CodecSimd.UnpackLow64(p1, q1);
            s[3] = CodecSimd.UnpackHigh64(p1, q1);
            s[4] = CodecSimd.UnpackLow64(p2, q2);
            s[5] = CodecSimd.UnpackHigh64(p2, q2);
            s[6] = CodecSimd.UnpackLow64(p3, q3);
            s[7] = CodecSimd.UnpackHigh64(p3, q3);
        }
    }

    internal static void Transpose8(Span<Vector256<int>> s)
    {
        s = s[..8];
        for (int i = 0; i < 4; i++)
        {
            Vector256<int> a = s[i], b = s[i + 4];
            s[i] = Vector256.Create(a.GetLower(), b.GetLower());
            s[i + 4] = Vector256.Create(a.GetUpper(), b.GetUpper());
        }
        for (; s.Length >= 4; s = s[4..])
        {
            Vector256<int> p0 = CodecSimd.UnpackLow(s[0], s[1]), p1 = CodecSimd.UnpackHigh(s[0], s[1]);
            Vector256<int> q0 = CodecSimd.UnpackLow(s[2], s[3]), q1 = CodecSimd.UnpackHigh(s[2], s[3]);
            s[0] = CodecSimd.UnpackLow64(p0, q0).AsInt32();
            s[1] = CodecSimd.UnpackHigh64(p0, q0).AsInt32();
            s[2] = CodecSimd.UnpackLow64(p1, q1).AsInt32();
            s[3] = CodecSimd.UnpackHigh64(p1, q1).AsInt32();
        }
    }

    /// <summary>Transposes 16 x 16 values in place; needs AVX-512.</summary>
    internal static void Transpose16(Span<Vector512<int>> s)
    {
        s = s[..16];
        for (int i = 0; i < 16; i += 4)
        {
            Vector512<int> a = s[i], b = s[i + 1], c = s[i + 2], d = s[i + 3];
            Vector512<long> p0 = Avx512F.UnpackLow(a, b).AsInt64(), p1 = Avx512F.UnpackHigh(a, b).AsInt64();
            Vector512<long> q0 = Avx512F.UnpackLow(c, d).AsInt64(), q1 = Avx512F.UnpackHigh(c, d).AsInt64();
            s[i] = Avx512F.UnpackLow(p0, q0).AsInt32();
            s[i + 1] = Avx512F.UnpackHigh(p0, q0).AsInt32();
            s[i + 2] = Avx512F.UnpackLow(p1, q1).AsInt32();
            s[i + 3] = Avx512F.UnpackHigh(p1, q1).AsInt32();
        }
        for (int i = 0; i < 4; i++)
        {
            // Lanes 0..3 of rows i, i+4, i+8, i+12 are a 4 x 4 matrix of lanes.
            Vector512<int> a = s[i], b = s[i + 4], c = s[i + 8], d = s[i + 12];
            Vector512<int> ab0 = Avx512F.Shuffle4x128(a, b, 0x88), ab1 = Avx512F.Shuffle4x128(a, b, 0xDD);
            Vector512<int> cd0 = Avx512F.Shuffle4x128(c, d, 0x88), cd1 = Avx512F.Shuffle4x128(c, d, 0xDD);
            s[i] = Avx512F.Shuffle4x128(ab0, cd0, 0x88);
            s[i + 4] = Avx512F.Shuffle4x128(ab1, cd1, 0x88);
            s[i + 8] = Avx512F.Shuffle4x128(ab0, cd0, 0xDD);
            s[i + 12] = Avx512F.Shuffle4x128(ab1, cd1, 0xDD);
        }
    }
}
