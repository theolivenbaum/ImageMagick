// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>From pixels to coefficients (enc_transforms-inl.h). Each step undoes one of the decoder.</summary>
internal static partial class JxlDct
{
    // ---- Kernels of 8 columns ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Forward4(ref Vector256<float> a, ref Vector256<float> b, ref Vector256<float> c, ref Vector256<float> d)
    {
        Vector256<float> s0 = a + d, s1 = b + c, d0 = (a - d) * 0.541196100146197f, d1 = (b - c) * 1.3065629648763764f, o1 = d0 - d1;
        a = s0 + s1;
        c = s0 - s1;
        b = Fma(d0 + d1, Vector256.Create(Sqrt2), o1);
        d = o1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Forward8(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3,
        ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        Vector256<float> a0 = v0 + v7, a1 = v1 + v6, a2 = v2 + v5, a3 = v3 + v4;
        Vector256<float> b0 = (v0 - v7) * 0.5097955791041592f, b1 = (v1 - v6) * 0.6013448869350453f, b2 = (v2 - v5) * 0.8999762231364156f, b3 = (v3 - v4) * 2.5629154477415055f;
        Forward4(ref a0, ref a1, ref a2, ref a3);
        Forward4(ref b0, ref b1, ref b2, ref b3);
        v0 = a0;
        v1 = Fma(b0, Vector256.Create(Sqrt2), b1);
        v2 = a1;
        v3 = b1 + b2;
        v4 = a2;
        v5 = b2 + b3;
        v6 = a3;
        v7 = b3;
    }

    private static void Forward8X8(ReadOnlySpan<float> f, int stride, Span<float> to)
    {
        Vector256<float> v0 = Next(ref f, stride), v1 = Next(ref f, stride), v2 = Next(ref f, stride), v3 = Next(ref f, stride);
        Vector256<float> v4 = Next(ref f, stride), v5 = Next(ref f, stride), v6 = Next(ref f, stride), v7 = Vector256.Create(f);
        Forward8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Forward8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        StoreScaled(to[..64], 1f / 64, v0, v1, v2, v3, v4, v5, v6, v7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Next(ref ReadOnlySpan<float> f, int stride)
    {
        Vector256<float> v = Vector256.Create(f);
        f = f[stride..];
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreScaled(Span<float> to, float scale, Vector256<float> v0, Vector256<float> v1, Vector256<float> v2, Vector256<float> v3,
        Vector256<float> v4, Vector256<float> v5, Vector256<float> v6, Vector256<float> v7)
    {
        Vector512<float> s = Vector512.Create(scale);
        (Vector512.Create(v0, v1) * s).CopyTo(to);
        (Vector512.Create(v2, v3) * s).CopyTo(to[16..]);
        (Vector512.Create(v4, v5) * s).CopyTo(to[32..]);
        (Vector512.Create(v6, v7) * s).CopyTo(to[48..]);
    }

    /// <summary>4 rows of 8, to as many coefficients.</summary>
    private static void Forward4X8(ReadOnlySpan<float> f, int stride, Span<float> to)
    {
        Vector256<float> v0 = Next(ref f, stride), v1 = Next(ref f, stride), v2 = Next(ref f, stride), v3 = Vector256.Create(f);
        Vector256<float> v4 = default, v5 = default, v6 = default, v7 = default;
        Forward4(ref v0, ref v1, ref v2, ref v3);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Forward8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Vector512<float> s = Vector512.Create(1f / 32);
        (Vector512.Create(v0, v1) * s).CopyTo(to);
        (Vector512.Create(v2, v3) * s).CopyTo(to[16..]);
    }

    /// <summary>Two blocks of 8 rows of 4, side by side. The coefficients are 4 rows of 8 for each.</summary>
    private static void Forward8X4Pair(ReadOnlySpan<float> f, int stride, Span<float> to)
    {
        Vector256<float> v0 = Next(ref f, stride), v1 = Next(ref f, stride), v2 = Next(ref f, stride), v3 = Next(ref f, stride);
        Vector256<float> v4 = Next(ref f, stride), v5 = Next(ref f, stride), v6 = Next(ref f, stride), v7 = Vector256.Create(f);
        Forward8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Forward4(ref v0, ref v1, ref v2, ref v3);
        Forward4(ref v4, ref v5, ref v6, ref v7);
        StoreScaled(to[..64], 1f / 32, v0, v1, v2, v3, v4, v5, v6, v7);
    }

    /// <summary>Two blocks of 4 x 4, side by side in input and output.</summary>
    private static void Forward4X4Pair(ReadOnlySpan<float> f, int stride, Span<float> to)
    {
        Vector256<float> v0 = Next(ref f, stride), v1 = Next(ref f, stride), v2 = Next(ref f, stride), v3 = Vector256.Create(f);
        Forward4(ref v0, ref v1, ref v2, ref v3);
        TransposePair(ref v0, ref v1, ref v2, ref v3);
        Forward4(ref v0, ref v1, ref v2, ref v3);
        Vector512<float> s = Vector512.Create(1f / 16);
        (Vector512.Create(v0, v1) * s).CopyTo(to);
        (Vector512.Create(v2, v3) * s).CopyTo(to[16..]);
    }

    // ---- Any length, 16 columns ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Forward4(ref Vector512<float> a, ref Vector512<float> b, ref Vector512<float> c, ref Vector512<float> d)
    {
        Vector512<float> s0 = a + d, s1 = b + c, d0 = (a - d) * 0.541196100146197f, d1 = (b - c) * 1.3065629648763764f, o1 = d0 - d1;
        a = s0 + s1;
        c = s0 - s1;
        b = Fma(d0 + d1, Vector512.Create(Sqrt2), o1);
        d = o1;
    }

    private static void Forward8(Span<Vector512<float>> v)
    {
        v = v[..8];
        Vector512<float> v0 = v[0], v1 = v[1], v2 = v[2], v3 = v[3], v4 = v[4], v5 = v[5], v6 = v[6], v7 = v[7];
        Vector512<float> a0 = v0 + v7, a1 = v1 + v6, a2 = v2 + v5, a3 = v3 + v4;
        Vector512<float> b0 = (v0 - v7) * 0.5097955791041592f, b1 = (v1 - v6) * 0.6013448869350453f, b2 = (v2 - v5) * 0.8999762231364156f, b3 = (v3 - v4) * 2.5629154477415055f;
        Forward4(ref a0, ref a1, ref a2, ref a3);
        Forward4(ref b0, ref b1, ref b2, ref b3);
        v[0] = a0;
        v[1] = Fma(b0, Vector512.Create(Sqrt2), b1);
        v[2] = a1;
        v[3] = b1 + b2;
        v[4] = a2;
        v[5] = b2 + b3;
        v[6] = a3;
        v[7] = b3;
    }

    private static void Forward(Span<Vector512<float>> v, Span<Vector512<float>> tmp)
    {
        if (v.Length == 8)
        {
            Forward8(v);
            return;
        }
        int n = v.Length, half = n / 2;
        Span<Vector512<float>> even = tmp[..half], odd = tmp.Slice(half, half);
        ReadOnlySpan<float> multipliers = MultipliersOf(n)[..half];
        for (int i = 0; i < half; i++)
        {
            Vector512<float> a = v[i], b = v[n - 1 - i];
            even[i] = a + b;
            odd[i] = (a - b) * multipliers[i];
        }
        Forward(even, tmp[n..]);
        Forward(odd, tmp[n..]);
        odd[0] = Fma(odd[0], Vector512.Create(Sqrt2), odd[1]);
        for (int i = 1; i + 1 < half; i++) odd[i] += odd[i + 1];
        for (int i = 0; i < half; i++)
        {
            v[2 * i] = even[i];
            v[2 * i + 1] = odd[i];
        }
    }

    /// <summary>DCT1D: n rows (at least 8) of m columns.</summary>
    private static void ForwardColumns(int n, int m, ReadOnlySpan<float> from, int fromStride, Span<float> to, int toStride, JxlDctScratch scratch)
    {
        Span<Vector512<float>> all = scratch.Lines, lines = all[..n];
        Vector512<float> scale = Vector512.Create(1f / n);
        for (int x = 0; x < m; x += 16)
        {
            ReadOnlySpan<float> f = from[x..];
            bool narrow = m < 16;
            for (int i = 0; i < n; i++)
            {
                lines[i] = narrow ? Vector256.Create(f).ToVector512() : Vector512.Create(f);
                if (i + 1 < n) f = f[fromStride..];
            }
            Forward(lines, all[n..]);
            Span<float> t = to[x..];
            for (int i = 0; i < n; i++)
            {
                Vector512<float> v = lines[i] * scale;
                if (narrow) v.GetLower().CopyTo(t);
                else v.CopyTo(t);
                if (i + 1 < n) t = t[toStride..];
            }
        }
    }

    /// <summary>ComputeScaledDCT for sides of 8 and more.</summary>
    private static void Forward(int rows, int columns, ReadOnlySpan<float> from, int stride, Span<float> to, JxlDctScratch scratch)
    {
        if (rows == 8 && columns == 8)
        {
            Forward8X8(from, stride, to);
            return;
        }
        Span<float> block = scratch.Block;
        ForwardColumns(rows, columns, from, stride, block, columns, scratch);
        Transpose(block, columns, rows, columns, to, rows);
        if (rows < columns)
        {
            ForwardColumns(columns, rows, to, rows, block, rows, scratch);
            Transpose(block, rows, columns, rows, to, columns);
        }
        else ForwardColumns(columns, rows, to, rows, to, rows, scratch);
    }

    // ---- The other transforms of 8 x 8 ----

    /// <summary>DCT2TopBlock().</summary>
    private static void Forward2(int size, ReadOnlySpan<float> from, int stride, Span<float> to, Span<float> temp)
    {
        int half = size / 2;
        for (int y = 0; y < half; y++)
        {
            ReadOnlySpan<float> r0 = from.Slice(y * 2 * stride, size), r1 = from.Slice((y * 2 + 1) * stride, size);
            Span<float> t0 = temp.Slice(y * 8, size), t1 = temp.Slice((y + half) * 8, size);
            for (int x = 0; x < half; x++)
            {
                float c00 = r0[x * 2], c01 = r0[x * 2 + 1], c10 = r1[x * 2], c11 = r1[x * 2 + 1];
                t0[x] = (c00 + c01 + c10 + c11) * 0.25f;
                t0[half + x] = (c00 + c01 - c10 - c11) * 0.25f;
                t1[x] = (c00 - c01 + c10 - c11) * 0.25f;
                t1[half + x] = (c00 - c01 - c10 + c11) * 0.25f;
            }
        }
        for (int y = 0; y < size; y++) temp.Slice(y * 8, size).CopyTo(to[(y * 8)..]);
    }

    private static void ForwardIdentity(ReadOnlySpan<float> p, int stride, Span<float> c)
    {
        c = c[..64];
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
            {
                ReadOnlySpan<float> from = p[(4 * y * stride + 4 * x)..];
                float middle = from[stride + 1], sum = 0;
                for (int iy = 0; iy < 4; iy++)
                {
                    ReadOnlySpan<float> row = from.Slice(iy * stride, 4);
                    for (int ix = 0; ix < 4; ix++)
                    {
                        sum += row[ix];
                        if (ix != 1 || iy != 1) c[(y + iy * 2) * 8 + x + ix * 2] = row[ix] - middle;
                    }
                }
                c[(y + 2) * 8 + x + 2] = c[y * 8 + x];
                c[y * 8 + x] = sum * (1f / 16);
            }
        Average4(c);
    }

    private static void Average4(Span<float> c)
    {
        float b00 = c[0], b01 = c[1], b10 = c[8], b11 = c[9];
        c[0] = (b00 + b01 + b10 + b11) * 0.25f;
        c[1] = (b00 + b01 - b10 - b11) * 0.25f;
        c[8] = (b00 - b01 + b10 - b11) * 0.25f;
        c[9] = (b00 - b01 - b10 + b11) * 0.25f;
    }

    /// <summary>k4x4AFVBasis, by pixel.</summary>
    private static readonly float[] s_afvByPixel = TransposeBasis();

    private static float[] TransposeBasis()
    {
        float[] t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = AfvBasis[(i & 15) * 16 + (i >> 4)];
        return t;
    }

    private static void ForwardAfv(int kind, ReadOnlySpan<float> p, int stride, Span<float> c, Span<float> block)
    {
        c = c[..64];
        int afvX = kind & 1, afvY = kind / 2;
        Vector512<float> corner = Vector512<float>.Zero;
        ReadOnlySpan<float> basis = s_afvByPixel;
        for (int y = 0; y < 4; y++)
        {
            ReadOnlySpan<float> row = p.Slice((y + 4 * afvY) * stride + 4 * afvX, 4);
            int to = (afvY == 1 ? 3 - y : y) * 4;
            for (int x = 0; x < 4; x++) corner = Fma(Vector512.Create(row[x]), Vector512.Create(basis.Slice((to + (afvX == 1 ? 3 - x : x)) * 16, 16)), corner);
        }
        corner.CopyTo(block);
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++) c[y * 16 + x * 2] = block[y * 4 + x];
        Forward4X4Pair(p[(afvY * 4 * stride)..], stride, block);
        int other = afvX == 1 ? 0 : 4;
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++) c[y * 16 + x * 2 + 1] = block[y * 8 + other + x];
        Forward4X8(p[((afvY == 1 ? 0 : 4) * stride)..], stride, block);
        for (int y = 0; y < 4; y++) block.Slice(y * 8, 8).CopyTo(c[((1 + y * 2) * 8)..]);
        float b00 = c[0] * 0.25f, b01 = c[1], b10 = c[8];
        c[0] = (b00 + b01 + 2 * b10) * 0.25f;
        c[1] = (b00 - b01) * 0.5f;
        c[8] = (b00 + b01 - 2 * b10) * 0.25f;
    }

    /// <summary>TransformFromPixels().</summary>
    internal static void FromPixels(int strategy, ReadOnlySpan<float> p, int stride, Span<float> c, JxlDctScratch scratch)
    {
        Span<float> block = stackalloc float[64];
        switch (strategy)
        {
            case JxlStrategy.Identity:
                ForwardIdentity(p, stride, c);
                break;
            case JxlStrategy.Dct2X2:
                Forward2(8, p, stride, c, block);
                Forward2(4, c, 8, c, block);
                Forward2(2, c, 8, c, block);
                break;
            case JxlStrategy.Dct4X4:
                c = c[..64];
                for (int y = 0; y < 2; y++)
                {
                    Forward4X4Pair(p[(y * 4 * stride)..], stride, block);
                    for (int iy = 0; iy < 4; iy++)
                    {
                        Span<float> row = c.Slice((y + iy * 2) * 8, 8), b = block.Slice(iy * 8, 8);
                        for (int ix = 0; ix < 4; ix++) (row[ix * 2], row[ix * 2 + 1]) = (b[ix], b[4 + ix]);
                    }
                }
                Average4(c);
                break;
            case JxlStrategy.Dct4X8 or JxlStrategy.Dct8X4:
                c = c[..64];
                if (strategy == JxlStrategy.Dct8X4) Forward8X4Pair(p, stride, block);
                else
                {
                    Forward4X8(p, stride, block);
                    Forward4X8(p[(4 * stride)..], stride, block[32..]);
                }
                for (int i = 0; i < 2; i++)
                    for (int y = 0; y < 4; y++) block.Slice(i * 32 + y * 8, 8).CopyTo(c[((i + y * 2) * 8)..]);
                (c[0], c[8]) = ((c[0] + c[8]) * 0.5f, (c[0] - c[8]) * 0.5f);
                break;
            case >= JxlStrategy.Afv0 and < JxlStrategy.Afv0 + 4:
                ForwardAfv(strategy - JxlStrategy.Afv0, p, stride, c, block);
                break;
            default:
                Forward(JxlStrategy.BlocksY(strategy) * 8, JxlStrategy.BlocksX(strategy) * 8, p, stride, c, scratch);
                break;
        }
    }

    /// <summary>For lengths of 2, 4 and 8, at n * n: what each frequency adds to each average.</summary>
    private static readonly float[] s_averages = MakeAverages();

    private static float[] MakeAverages()
    {
        float[] t = new float[128];
        for (int n = 1; n <= 8; n *= 2)
            for (int y = 0; y < n; y++)
                for (int k = 0; k < n; k++)
                    t[n * n - 1 + y * n + k] = (float)((k == 0 ? 1 : Math.Sqrt(2)) * Math.Cos((y + 0.5) * k * Math.PI / n) * ScaleDown(n)[k]);
        return t;
    }

    /// <summary>DCFromLowestFrequencies(): the averages of the blocks of 8 x 8, for up to 8 x 8 of them.</summary>
    internal static void Averages(int strategy, ReadOnlySpan<float> c, Span<float> dc, int stride)
    {
        int rows = JxlStrategy.BlocksY(strategy), columns = JxlStrategy.BlocksX(strategy);
        if (rows == 1 && columns == 1)
        {
            dc[0] = c[0];
            return;
        }
        Span<float> temp = stackalloc float[64];
        int from = Math.Max(rows, columns) * 8;
        ReadOnlySpan<float> vertical = s_averages.AsSpan(rows * rows - 1, rows * rows), horizontal = s_averages.AsSpan(columns * columns - 1, columns * columns);
        for (int y = 0; y < rows; y++)
            for (int k = 0; k < columns; k++)
            {
                float sum = 0;
                for (int i = 0; i < rows; i++) sum += vertical[y * rows + i] * (rows < columns ? c[i * from + k] : c[k * from + i]);
                temp[y * 8 + k] = sum;
            }
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                float sum = 0;
                for (int k = 0; k < columns; k++) sum += horizontal[x * columns + k] * temp[y * 8 + k];
                dc[y * stride + x] = sum;
            }
    }
}
