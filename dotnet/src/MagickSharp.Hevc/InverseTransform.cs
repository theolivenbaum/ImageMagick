using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Hevc;

/// <summary>Transformation of scaled coefficients (H.265 clauses 8.6.4 and 8.6.2), and adding residuals to a picture.</summary>
internal static class InverseTransform
{
    /// <summary>
    /// For each odd stage of 4, 8 and 16 outputs: per output, pairs of coefficients for inputs 1 and 3, 5 and 7 and so on,
    /// packed for multiply-add of 16-bit pairs. Stage of h outputs starts at (h * h - 16) / 6 and has h / 2 pairs per output.
    /// </summary>
    private static readonly int[] OddPairs = MakeOddPairs();

    private static int[] MakeOddPairs()
    {
        int[] pairs = new int[8 + 32 + 128];
        for (int half = 4, at = 0; half <= 16; half *= 2)
            for (int k = 0; k < half; k++)
                for (int j = 0; j < half; j += 2)
                    pairs[at++] = Pack(Coefficient(half, j, k), Coefficient(half, j + 1, k));
        return pairs;

        static int Coefficient(int half, int j, int k) => HevcTables.Transform32[(16 / half * (2 * j + 1)) * 16 + k];
    }

    private static int Pack(int a, int b) => (int)((uint)b << 16 | (uint)a & 0xFFFF);

    /// <summary>Inverse DCT, or DST for 4x4 luma, with the rounding shift to residual samples.</summary>
    /// <param name="coefficients">Raster order; not changed.</param>
    /// <param name="lastX">Largest column with a coefficient other than 0.</param>
    /// <param name="lastY">The same for rows.</param>
    /// <param name="residual">size * size samples, saturated to 16 bits.</param>
    public static void Run(ReadOnlySpan<short> coefficients, int log2, int lastX, int lastY, bool sine, int depth, Span<short> residual)
    {
        int size = 1 << log2, shift = 20 - depth;
        if ((lastX | lastY) == 0 && !sine)
        {
            int dc = (64 * coefficients[0] + 64 >> 7) * 64 + (1 << shift - 1) >> shift;
            residual[..(size * size)].Fill((short)Math.Clamp(dc, short.MinValue, short.MaxValue));
            return;
        }
        if (size == 4)
        {
            Run4(coefficients, sine, shift, residual);
            return;
        }
        Span<short> first = stackalloc short[32 * 32], second = stackalloc short[32 * 32];
        for (int x = 0; x <= lastX; x += 8) Columns(coefficients[x..], log2, lastY, 7, first[x..]);
        for (int x = 0; x <= lastX; x += 8)
            for (int y = 0; y < size; y += 8)
                Transposition.Block8(first[(y * size + x)..], size, second[(x * size + y)..], size);
        for (int y = 0; y < size; y += 8) Columns(second[y..], log2, lastX, shift, first[y..]);
        Transposition.Transpose<short>(first, size, residual, size, size);
    }

    private static void Run4(ReadOnlySpan<short> c, bool sine, int shift, Span<short> residual)
    {
        Vector256<int> all0 = Vector256.WidenLower(Vector128.Create(c[..8]).ToVector256()), all1 = Vector256.WidenLower(Vector128.Create(c.Slice(8, 8)).ToVector256());
        (Vector128<int> a, Vector128<int> b, Vector128<int> e, Vector128<int> d) = (all0.GetLower(), all0.GetUpper(), all1.GetLower(), all1.GetUpper());
        Vector128<int> low = Vector128.Create((int)short.MinValue), high = Vector128.Create((int)short.MaxValue);
        for (int pass = 0; pass < 2; pass++)
        {
            if (sine)
                (a, b, e, d) = (29 * a + 74 * b + 84 * e + 55 * d, 55 * a + 74 * b - 29 * e - 84 * d, 74 * (a - e + d), 84 * a - 74 * b + 55 * e - 29 * d);
            else
            {
                Vector128<int> e0 = a + e << 6, e1 = a - e << 6, o0 = 83 * b + 36 * d, o1 = 36 * b - 83 * d;
                (a, b, e, d) = (e0 + o0, e1 + o1, e1 - o1, e0 - o0);
            }
            int s = pass == 0 ? 7 : shift;
            Vector128<int> round = Vector128.Create(1 << s - 1);
            a = Vector128.Min(Vector128.Max(a + round >> s, low), high);
            b = Vector128.Min(Vector128.Max(b + round >> s, low), high);
            e = Vector128.Min(Vector128.Max(e + round >> s, low), high);
            d = Vector128.Min(Vector128.Max(d + round >> s, low), high);
            Transpose4(ref a, ref b, ref e, ref d);
        }
        Vector128.Narrow(a, b).CopyTo(residual);
        Vector128.Narrow(e, d).CopyTo(residual[8..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        Vector256<int> ab = Vector256.Create(a, b), cd = Vector256.Create(c, d);
        Vector256<int> even = Lossy.CodecSimd.UnpackLow(ab, cd), odd = Lossy.CodecSimd.UnpackHigh(ab, cd);
        // even: a0 c0 a1 c1 | b0 d0 b1 d1; odd: the same of elements 2 and 3.
        Vector256<int> order = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
        even = Vector256.Shuffle(even, order);
        odd = Vector256.Shuffle(odd, order);
        (a, b, c, d) = (even.GetLower(), even.GetUpper(), odd.GetLower(), odd.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        Vector256<uint> x = Vector256.WidenLower(Vector128.Create(a[..8]).AsUInt16().ToVector256());
        Vector256<uint> y = Vector256.WidenLower(Vector128.Create(b[..8]).AsUInt16().ToVector256());
        return (x | y << 16).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Multiply(Vector256<short> pairs, int coefficients)
        => Lossy.CodecSimd.MultiplyAddPairs(pairs, Vector256.Create(coefficients).AsInt16());

    /// <summary>One-dimensional transform (8.6.4.2) of eight columns of a block of 8x8 or more.</summary>
    /// <param name="last">Rows of the source after this one are zero.</param>
    private static void Columns(ReadOnlySpan<short> source, int log2, int last, int shift, Span<short> target)
    {
        int size = 1 << log2, step = size >> 2;
        Span<Vector256<int>> t = stackalloc Vector256<int>[32];
        Span<Vector256<short>> pairs = stackalloc Vector256<short>[8];
        // Rows of the four-point transform at the core: 0, size / 4, size / 2, 3 * size / 4.
        Vector256<short> even = Interleave(source, source[(2 * step * size)..]), odd = Interleave(source[(step * size)..], source[(3 * step * size)..]);
        Vector256<int> e0 = Multiply(even, Pack(64, 64)), e1 = Multiply(even, Pack(64, -64)), o0 = Multiply(odd, Pack(83, 36)), o1 = Multiply(odd, Pack(36, -83));
        t[0] = e0 + o0;
        t[1] = e1 + o1;
        t[2] = e1 - o1;
        t[3] = e0 - o0;
        ReadOnlySpan<int> table = OddPairs;
        for (int half = 4; half < size; half *= 2)
        {
            step = size / (2 * half);
            int used = 0;
            for (int row = step; row <= last && used < half / 2; row += 4 * step)
                pairs[used++] = Interleave(source[(row * size)..], source[((row + 2 * step) * size)..]);
            ReadOnlySpan<int> factors = table.Slice((half * half - 16) / 6, half * half / 2);
            for (int k = 0; k < half; k++)
            {
                Vector256<int> sum = Vector256<int>.Zero;
                ReadOnlySpan<int> f = factors.Slice(k * (half / 2), half / 2);
                for (int j = 0; j < used; j++) sum += Multiply(pairs[j], f[j]);
                Vector256<int> e = t[k];
                t[k] = e + sum;
                t[2 * half - 1 - k] = e - sum;
            }
        }
        Vector256<int> round = Vector256.Create(1 << shift - 1);
        for (int y = 0; y < size; y++)
        {
            Vector256<int> v = t[y] + round >> shift;
            Vector128.NarrowWithSaturation(v.GetLower(), v.GetUpper()).CopyTo(target.Slice(y * size, 8));
        }
    }

    /// <summary>Adds residual samples to a prediction, clipped to 0..max.</summary>
    public static void Add(Span<ushort> target, int stride, ReadOnlySpan<short> residual, int size, int max)
    {
        if (size == 4)
        {
            for (int y = 0; y < 4; y++)
            {
                Span<ushort> row = target.Slice(y * stride, 4);
                ReadOnlySpan<short> r = residual.Slice(y * 4, 4);
                for (int x = 0; x < 4; x++) row[x] = (ushort)Math.Clamp(row[x] + r[x], 0, max);
            }
            return;
        }
        if (size == 8)
        {
            Vector128<short> top = Vector128.Create((short)max);
            for (int y = 0; y < 8; y++)
            {
                Span<ushort> row = target.Slice(y * stride, 8);
                Vector128<short> v = Vector128.AddSaturate(Vector128.Create(row).AsInt16(), Vector128.Create(residual.Slice(y * 8, 8)));
                Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), top).AsUInt16().CopyTo(row);
            }
            return;
        }
        Vector256<short> limit = Vector256.Create((short)max);
        for (int y = 0; y < size; y++)
        {
            Span<ushort> row = target.Slice(y * stride, size);
            ReadOnlySpan<short> r = residual.Slice(y * size, size);
            for (int x = 0; x < size; x += 16)
            {
                Vector256<short> v = Vector256.AddSaturate(Vector256.Create(row.Slice(x, 16)).AsInt16(), Vector256.Create(r.Slice(x, 16)));
                Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), limit).AsUInt16().CopyTo(row.Slice(x, 16));
            }
        }
    }
}
