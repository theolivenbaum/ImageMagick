using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Av1;

/// <summary>Sums over blocks that an encoder needs. Widths are multiples of 8 unless said otherwise.</summary>
internal static class Av1BlockMath
{
    /// <summary>Differences of two blocks, rows of <paramref name="w"/>; w may be 4.</summary>
    internal static void Subtract(ReadOnlySpan<ushort> a, int aStride, ReadOnlySpan<ushort> b, int bStride, int w, int h, Span<short> d)
    {
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<ushort> ra = a.Slice(y * aStride, w), rb = b.Slice(y * bStride, w);
            Span<short> rd = d.Slice(y * w, w);
            if (w == 4) (Vector64.Create(ra).ToVector128() - Vector64.Create(rb).ToVector128()).AsInt16().GetLower().CopyTo(rd);
            else if (w == 8) (Vector128.Create(ra) - Vector128.Create(rb)).AsInt16().CopyTo(rd);
            else
                for (int x = 0; x < w; x += 16) (Vector256.Create(ra[x..]) - Vector256.Create(rb[x..])).AsInt16().CopyTo(rd[x..]);
        }
    }

    /// <summary>Sum of the squares of differences.</summary>
    internal static float Energy(ReadOnlySpan<short> d)
    {
        long total = 0;
        while (d.Length >= 16)
        {
            // 12-bit differences: 64 pairs of squares fit.
            ReadOnlySpan<short> part = d[..Math.Min(d.Length & ~15, 512)];
            Vector256<uint> sum = default;
            for (int i = 0; i < part.Length; i += 16)
            {
                Vector256<short> v = Vector256.Create(part[i..]);
                sum += CodecSimd.MultiplyAddPairs(v, v).AsUInt32();
            }
            (Vector256<ulong> l, Vector256<ulong> h) = Vector256.Widen(sum);
            total += (long)Vector256.Sum(l + h);
            d = d[part.Length..];
        }
        foreach (short v in d) total += v * v;
        return total;
    }

    /// <summary>
    /// Sum of the absolute values of the 8x8 Hadamard transforms of a difference, scaled like an orthonormal transform.
    /// </summary>
    internal static int Satd(ReadOnlySpan<ushort> a, int aStride, ReadOnlySpan<ushort> b, int bStride, int n, int depth)
    {
        int shift = depth - 8;
        long total = 0;
        Span<Vector256<short>> v = stackalloc Vector256<short>[8];
        for (int y = 0; y < n; y += 8)
            for (int x = 0; x < n; x += 16)
            {
                if (n == 8)
                    for (int i = 0; i < v.Length; i++)
                        v[i] = (Vector128.Create(a[(i * aStride)..]) - Vector128.Create(b[(i * bStride)..])).AsInt16().ToVector256();
                else
                    for (int i = 0; i < v.Length; i++)
                        v[i] = (Vector256.Create(a[((y + i) * aStride + x)..]) - Vector256.Create(b[((y + i) * bStride + x)..])).AsInt16();
                if (shift != 0)
                    for (int i = 0; i < v.Length; i++) v[i] >>= shift;
                total += Hadamard(v);
            }
        return (int)Math.Min(total << shift >> 3, int.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hadamard(Span<Vector256<short>> v)
    {
        v = v[..8];
        Vector256<short> a0 = v[0] + v[4], a4 = v[0] - v[4], a1 = v[1] + v[5], a5 = v[1] - v[5], a2 = v[2] + v[6], a6 = v[2] - v[6], a3 = v[3] + v[7], a7 = v[3] - v[7];
        Vector256<short> b0 = a0 + a2, b2 = a0 - a2, b1 = a1 + a3, b3 = a1 - a3, b4 = a4 + a6, b6 = a4 - a6, b5 = a5 + a7, b7 = a5 - a7;
        Vector256<short> c0 = b0 + b1, c1 = b0 - b1, c2 = b2 + b3, c3 = b2 - b3, c4 = b4 + b5, c5 = b4 - b5, c6 = b6 + b7, c7 = b6 - b7;
        // Transposed within the lanes: three rounds of interleaving.
        Vector256<short> d0 = CodecSimd.UnpackLow(c0, c4), d1 = CodecSimd.UnpackHigh(c0, c4), d2 = CodecSimd.UnpackLow(c1, c5), d3 = CodecSimd.UnpackHigh(c1, c5);
        Vector256<short> d4 = CodecSimd.UnpackLow(c2, c6), d5 = CodecSimd.UnpackHigh(c2, c6), d6 = CodecSimd.UnpackLow(c3, c7), d7 = CodecSimd.UnpackHigh(c3, c7);
        a0 = CodecSimd.UnpackLow(d0, d4);
        a1 = CodecSimd.UnpackHigh(d0, d4);
        a2 = CodecSimd.UnpackLow(d1, d5);
        a3 = CodecSimd.UnpackHigh(d1, d5);
        a4 = CodecSimd.UnpackLow(d2, d6);
        a5 = CodecSimd.UnpackHigh(d2, d6);
        a6 = CodecSimd.UnpackLow(d3, d7);
        a7 = CodecSimd.UnpackHigh(d3, d7);
        d0 = CodecSimd.UnpackLow(a0, a4);
        d1 = CodecSimd.UnpackHigh(a0, a4);
        d2 = CodecSimd.UnpackLow(a1, a5);
        d3 = CodecSimd.UnpackHigh(a1, a5);
        d4 = CodecSimd.UnpackLow(a2, a6);
        d5 = CodecSimd.UnpackHigh(a2, a6);
        d6 = CodecSimd.UnpackLow(a3, a7);
        d7 = CodecSimd.UnpackHigh(a3, a7);
        a0 = d0 + d4;
        a4 = d0 - d4;
        a1 = d1 + d5;
        a5 = d1 - d5;
        a2 = d2 + d6;
        a6 = d2 - d6;
        a3 = d3 + d7;
        a7 = d3 - d7;
        b0 = a0 + a2;
        b2 = a0 - a2;
        b1 = a1 + a3;
        b3 = a1 - a3;
        b4 = a4 + a6;
        b6 = a4 - a6;
        b5 = a5 + a7;
        b7 = a5 - a7;
        // |a + b| + |a - b| = 2 max(|a|, |b|) spares the last round.
        Vector256<ushort> sum = Vector256.Max(Vector256.Abs(b0), Vector256.Abs(b1)).AsUInt16() + Vector256.Max(Vector256.Abs(b2), Vector256.Abs(b3)).AsUInt16();
        Vector256<ushort> more = Vector256.Max(Vector256.Abs(b4), Vector256.Abs(b5)).AsUInt16() + Vector256.Max(Vector256.Abs(b6), Vector256.Abs(b7)).AsUInt16();
        (Vector256<uint> l, Vector256<uint> h) = Vector256.Widen(sum);
        (Vector256<uint> l2, Vector256<uint> h2) = Vector256.Widen(more);
        return (int)Vector256.Sum(l + h + l2 + h2) * 2;
    }

    internal static void Copy(ReadOnlySpan<ushort> s, int sStride, Span<ushort> d, int dStride, int w, int h)
    {
        for (int y = 0; y < h; y++) s.Slice(y * sStride, w).CopyTo(d.Slice(y * dStride, w));
    }
}
