// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Working memory of the transforms, one per task.</summary>
internal sealed class JxlDctScratch(int size = 256)
{
    internal readonly Vector512<float>[] Lines = new Vector512<float>[3 * 256];
    internal readonly float[] Block = new float[size * size];
}

/// <summary>
/// The scaled transforms of dct-inl.h and what dec_transforms-inl.h builds from them. The order of the operations is that of
/// the original, as it decides the last bits of the result.
/// </summary>
internal static partial class JxlDct
{
    private const float Sqrt2 = 1.41421356237f;

    private static ReadOnlySpan<float> MultipliersOf(int n) => Multipliers.Slice(n / 2 - 2, n / 2);
    internal static ReadOnlySpan<float> ScaleDown(int n) => ScalesDown.Slice(n - 1, n);
    internal static ReadOnlySpan<float> ScaleUp(int n) => ScalesUp.Slice(n - 1, n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Fma(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Vector256.FusedMultiplyAdd(a, b, c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Fma(Vector512<float> a, Vector512<float> b, Vector512<float> c) => Vector512.FusedMultiplyAdd(a, b, c);

    // ---- Kernels of 8 columns ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse4(ref Vector256<float> a, ref Vector256<float> b, ref Vector256<float> c, ref Vector256<float> d)
    {
        InverseTail4(ref a, ref b, ref c, ref d, a + c, a - c);
    }

    /// <summary>
    /// The transform of 4, after its first step. The compiler of the original joins multiplications with the additions that
    /// follow (GCC does so by default), and so the same is done here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InverseTail4(ref Vector256<float> a, ref Vector256<float> b, ref Vector256<float> c, ref Vector256<float> d, Vector256<float> e0, Vector256<float> e1)
    {
        Vector256<float> o1 = d + b, sqrt2 = Vector256.Create(Sqrt2);
        Vector256<float> f0 = Fma(b, sqrt2, o1), f1 = Fma(b, sqrt2, -o1), m0 = Vector256.Create(0.541196100146197f), m1 = Vector256.Create(1.3065629648763764f);
        a = Fma(m0, f0, e0);
        d = Fma(-m0, f0, e0);
        b = Fma(m1, f1, e1);
        c = Fma(-m1, f1, e1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse8(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3,
        ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        Vector256<float> e0 = v0, e1 = v2, e2 = v4, e3 = v6;
        Inverse4(ref e0, ref e1, ref e2, ref e3);
        Vector256<float> o3 = v7 + v5, o2 = v5 + v3, o1 = v3 + v1, o0 = default, root = Vector256.Create(Sqrt2);
        InverseTail4(ref o0, ref o1, ref o2, ref o3, Fma(v1, root, o2), Fma(v1, root, -o2));
        Vector256<float> m = Vector256.Create(0.5097955791041592f);
        v0 = Fma(m, o0, e0);
        v7 = Fma(-m, o0, e0);
        m = Vector256.Create(0.6013448869350453f);
        v1 = Fma(m, o1, e1);
        v6 = Fma(-m, o1, e1);
        m = Vector256.Create(0.8999762231364156f);
        v2 = Fma(m, o2, e2);
        v5 = Fma(-m, o2, e2);
        m = Vector256.Create(2.5629154477415055f);
        v3 = Fma(m, o3, e3);
        v4 = Fma(-m, o3, e3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3,
        ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        if (!Avx.IsSupported)
        {
            TransposePortable(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
            return;
        }
        Vector256<float> p0 = Avx.UnpackLow(v0, v2), p1 = Avx.UnpackLow(v1, v3), p2 = Avx.UnpackHigh(v0, v2), p3 = Avx.UnpackHigh(v1, v3);
        Vector256<float> p4 = Avx.UnpackLow(v4, v6), p5 = Avx.UnpackLow(v5, v7), p6 = Avx.UnpackHigh(v4, v6), p7 = Avx.UnpackHigh(v5, v7);
        Vector256<float> q0 = Avx.UnpackLow(p0, p1), q1 = Avx.UnpackHigh(p0, p1), q2 = Avx.UnpackLow(p2, p3), q3 = Avx.UnpackHigh(p2, p3);
        Vector256<float> q4 = Avx.UnpackLow(p4, p5), q5 = Avx.UnpackHigh(p4, p5), q6 = Avx.UnpackLow(p6, p7), q7 = Avx.UnpackHigh(p6, p7);
        v0 = Avx.Permute2x128(q0, q4, 0x20);
        v1 = Avx.Permute2x128(q1, q5, 0x20);
        v2 = Avx.Permute2x128(q2, q6, 0x20);
        v3 = Avx.Permute2x128(q3, q7, 0x20);
        v4 = Avx.Permute2x128(q0, q4, 0x31);
        v5 = Avx.Permute2x128(q1, q5, 0x31);
        v6 = Avx.Permute2x128(q2, q6, 0x31);
        v7 = Avx.Permute2x128(q3, q7, 0x31);
    }

    private static void TransposePortable(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3,
        ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        Vector256<float> a0 = v0, a1 = v1, a2 = v2, a3 = v3, a4 = v4, a5 = v5, a6 = v6, a7 = v7;
        v0 = Column(0);
        v1 = Column(1);
        v2 = Column(2);
        v3 = Column(3);
        v4 = Column(4);
        v5 = Column(5);
        v6 = Column(6);
        v7 = Column(7);

        Vector256<float> Column(int i) => Vector256.Create(a0[i], a1[i], a2[i], a3[i], a4[i], a5[i], a6[i], a7[i]);
    }

    /// <summary>Transposes a block with sides that are multiples of 8.</summary>
    internal static void Transpose(ReadOnlySpan<float> from, int fromStride, int rows, int columns, Span<float> to, int toStride)
    {
        for (int y = 0; y < rows; y += 8)
            for (int x = 0; x < columns; x += 8)
            {
                ReadOnlySpan<float> f = from[(y * fromStride + x)..];
                Vector256<float> v0 = Vector256.Create(f), v1 = Vector256.Create(f[fromStride..]), v2 = Vector256.Create(f[(2 * fromStride)..]), v3 = Vector256.Create(f[(3 * fromStride)..]);
                Vector256<float> v4 = Vector256.Create(f[(4 * fromStride)..]), v5 = Vector256.Create(f[(5 * fromStride)..]), v6 = Vector256.Create(f[(6 * fromStride)..]), v7 = Vector256.Create(f[(7 * fromStride)..]);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Span<float> t = to[(x * toStride + y)..];
                v0.CopyTo(t);
                v1.CopyTo(t[toStride..]);
                v2.CopyTo(t[(2 * toStride)..]);
                v3.CopyTo(t[(3 * toStride)..]);
                v4.CopyTo(t[(4 * toStride)..]);
                v5.CopyTo(t[(5 * toStride)..]);
                v6.CopyTo(t[(6 * toStride)..]);
                v7.CopyTo(t[(7 * toStride)..]);
            }
    }

    private static void Inverse8X8(ReadOnlySpan<float> f, Span<float> to, int stride)
    {
        f = f[..64];
        Vector256<float> v0 = Vector256.Create(f), v1 = Vector256.Create(f[8..]), v2 = Vector256.Create(f[16..]), v3 = Vector256.Create(f[24..]);
        Vector256<float> v4 = Vector256.Create(f[32..]), v5 = Vector256.Create(f[40..]), v6 = Vector256.Create(f[48..]), v7 = Vector256.Create(f[56..]);
        Inverse8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Inverse8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Store(to, stride, v0, v1, v2, v3, v4, v5, v6, v7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<float> to, int stride, Vector256<float> v0, Vector256<float> v1, Vector256<float> v2, Vector256<float> v3,
        Vector256<float> v4, Vector256<float> v5, Vector256<float> v6, Vector256<float> v7)
    {
        v0.CopyTo(to);
        to = to[stride..];
        v1.CopyTo(to);
        to = to[stride..];
        v2.CopyTo(to);
        to = to[stride..];
        v3.CopyTo(to);
        to = to[stride..];
        v4.CopyTo(to);
        to = to[stride..];
        v5.CopyTo(to);
        to = to[stride..];
        v6.CopyTo(to);
        to = to[stride..];
        v7.CopyTo(to);
    }

    /// <summary>4 rows of 8.</summary>
    private static void Inverse4X8(ReadOnlySpan<float> f, Span<float> to, int stride)
    {
        f = f[..32];
        Vector256<float> v0 = Vector256.Create(f), v1 = Vector256.Create(f[8..]), v2 = Vector256.Create(f[16..]), v3 = Vector256.Create(f[24..]);
        Vector256<float> v4 = default, v5 = default, v6 = default, v7 = default;
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Inverse8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Inverse4(ref v0, ref v1, ref v2, ref v3);
        v0.CopyTo(to);
        v1.CopyTo(to[stride..]);
        v2.CopyTo(to[(2 * stride)..]);
        v3.CopyTo(to[(3 * stride)..]);
    }

    /// <summary>Two blocks of 8 rows of 4, side by side. The coefficients are 4 rows of 8 for each.</summary>
    private static void Inverse8X4Pair(ReadOnlySpan<float> f, Span<float> to, int stride)
    {
        f = f[..64];
        Vector256<float> v0 = Vector256.Create(f), v1 = Vector256.Create(f[8..]), v2 = Vector256.Create(f[16..]), v3 = Vector256.Create(f[24..]);
        Vector256<float> v4 = Vector256.Create(f[32..]), v5 = Vector256.Create(f[40..]), v6 = Vector256.Create(f[48..]), v7 = Vector256.Create(f[56..]);
        Inverse4(ref v0, ref v1, ref v2, ref v3);
        Inverse4(ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Inverse8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Store(to, stride, v0, v1, v2, v3, v4, v5, v6, v7);
    }

    /// <summary>Two blocks of 4 x 4, side by side in input and output.</summary>
    private static void Inverse4X4Pair(ReadOnlySpan<float> f, Span<float> to, int stride)
    {
        f = f[..32];
        Vector256<float> v0 = Vector256.Create(f), v1 = Vector256.Create(f[8..]), v2 = Vector256.Create(f[16..]), v3 = Vector256.Create(f[24..]);
        Inverse4(ref v0, ref v1, ref v2, ref v3);
        TransposePair(ref v0, ref v1, ref v2, ref v3);
        Inverse4(ref v0, ref v1, ref v2, ref v3);
        v0.CopyTo(to);
        v1.CopyTo(to[stride..]);
        v2.CopyTo(to[(2 * stride)..]);
        v3.CopyTo(to[(3 * stride)..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposePair(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> p0 = Avx.UnpackLow(v0, v2), p1 = Avx.UnpackLow(v1, v3), p2 = Avx.UnpackHigh(v0, v2), p3 = Avx.UnpackHigh(v1, v3);
            v0 = Avx.UnpackLow(p0, p1);
            v1 = Avx.UnpackHigh(p0, p1);
            v2 = Avx.UnpackLow(p2, p3);
            v3 = Avx.UnpackHigh(p2, p3);
            return;
        }
        Vector256<float> a = v0, b = v1, c = v2, d = v3;
        v0 = Vector256.Create(a[0], b[0], c[0], d[0], a[4], b[4], c[4], d[4]);
        v1 = Vector256.Create(a[1], b[1], c[1], d[1], a[5], b[5], c[5], d[5]);
        v2 = Vector256.Create(a[2], b[2], c[2], d[2], a[6], b[6], c[6], d[6]);
        v3 = Vector256.Create(a[3], b[3], c[3], d[3], a[7], b[7], c[7], d[7]);
    }

    // ---- Any length, 16 columns ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse4(ref Vector512<float> a, ref Vector512<float> b, ref Vector512<float> c, ref Vector512<float> d)
    {
        InverseTail4(ref a, ref b, ref c, ref d, a + c, a - c);
    }

    /// <summary>
    /// The transform of 4, after its first step. The compiler of the original joins multiplications with the additions that
    /// follow (GCC does so by default), and so the same is done here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InverseTail4(ref Vector512<float> a, ref Vector512<float> b, ref Vector512<float> c, ref Vector512<float> d, Vector512<float> e0, Vector512<float> e1)
    {
        Vector512<float> o1 = d + b, sqrt2 = Vector512.Create(Sqrt2);
        Vector512<float> f0 = Fma(b, sqrt2, o1), f1 = Fma(b, sqrt2, -o1), m0 = Vector512.Create(0.541196100146197f), m1 = Vector512.Create(1.3065629648763764f);
        a = Fma(m0, f0, e0);
        d = Fma(-m0, f0, e0);
        b = Fma(m1, f1, e1);
        c = Fma(-m1, f1, e1);
    }

    private static void Inverse8(Span<Vector512<float>> v)
    {
        v = v[..8];
        Vector512<float> e0 = v[0], e1 = v[2], e2 = v[4], e3 = v[6], v1 = v[1], v3 = v[3], v5 = v[5], v7 = v[7];
        Inverse4(ref e0, ref e1, ref e2, ref e3);
        Vector512<float> o3 = v7 + v5, o2 = v5 + v3, o1 = v3 + v1, o0 = default, root = Vector512.Create(Sqrt2);
        InverseTail4(ref o0, ref o1, ref o2, ref o3, Fma(v1, root, o2), Fma(v1, root, -o2));
        Vector512<float> m = Vector512.Create(0.5097955791041592f);
        v[0] = Fma(m, o0, e0);
        v[7] = Fma(-m, o0, e0);
        m = Vector512.Create(0.6013448869350453f);
        v[1] = Fma(m, o1, e1);
        v[6] = Fma(-m, o1, e1);
        m = Vector512.Create(0.8999762231364156f);
        v[2] = Fma(m, o2, e2);
        v[5] = Fma(-m, o2, e2);
        m = Vector512.Create(2.5629154477415055f);
        v[3] = Fma(m, o3, e3);
        v[4] = Fma(-m, o3, e3);
    }

    /// <summary>IDCT1DImpl: from the even and odd halves of the input in v to the output in o.</summary>
    private static void InverseHalves(Span<Vector512<float>> v, Span<Vector512<float>> o, Span<Vector512<float>> tmp)
    {
        int half = v.Length / 2;
        Span<Vector512<float>> even = v[..half], odd = v.Slice(half, half);
        Inverse(even, tmp);
        for (int i = odd.Length - 1; i > 0; i--) odd[i] += odd[i - 1];
        odd[0] *= Sqrt2;
        Inverse(odd, tmp);
        ReadOnlySpan<float> multipliers = MultipliersOf(v.Length)[..half];
        Span<Vector512<float>> top = o[..half], bottom = o.Slice(half, half);
        for (int i = 0; i < half; i++)
        {
            Vector512<float> m = Vector512.Create(multipliers[i]), a = even[i], b = odd[i];
            top[i] = Fma(m, b, a);
            bottom[half - 1 - i] = Fma(-m, b, a);
        }
    }

    private static void Inverse(Span<Vector512<float>> v, Span<Vector512<float>> tmp)
    {
        if (v.Length == 8)
        {
            Inverse8(v);
            return;
        }
        int n = v.Length, half = n / 2;
        Span<Vector512<float>> t = tmp[..n];
        for (int i = 0; i < half; i++)
        {
            t[i] = v[2 * i];
            t[half + i] = v[2 * i + 1];
        }
        InverseHalves(t, v, tmp[n..]);
    }

    /// <summary>IDCT1D: n rows (at least 8) of m columns.</summary>
    private static void InverseColumns(int n, int m, ReadOnlySpan<float> from, int fromStride, Span<float> to, int toStride, JxlDctScratch scratch)
    {
        Span<Vector512<float>> all = scratch.Lines, lines = all[..n], halves = all.Slice(n, n);
        for (int x = 0; x < m; x += 16)
        {
            ReadOnlySpan<float> f = from[x..];
            bool narrow = m < 16;
            for (int i = 0; i < n; i++)
            {
                Vector512<float> v = narrow ? Vector256.Create(f).ToVector512() : Vector512.Create(f);
                lines[i] = v;
                if (i + 1 < n) f = f[fromStride..];
            }
            Inverse(lines, all[n..]);
            Span<float> t = to[x..];
            for (int i = 0; i < n; i++)
            {
                if (narrow) lines[i].GetLower().CopyTo(t);
                else lines[i].CopyTo(t);
                if (i + 1 < n) t = t[toStride..];
            }
        }
    }

    /// <summary>ComputeScaledIDCT for sides of 8 and more. Destroys <paramref name="from"/>.</summary>
    internal static void Inverse(int rows, int columns, Span<float> from, Span<float> to, int stride, JxlDctScratch scratch)
    {
        if (rows == 8 && columns == 8)
        {
            Inverse8X8(from, to, stride);
            return;
        }
        Span<float> block = scratch.Block;
        if (rows < columns)
        {
            Transpose(from, columns, rows, columns, block, rows);
            InverseColumns(columns, rows, block, rows, from, rows, scratch);
            Transpose(from, rows, columns, rows, block, columns);
            InverseColumns(rows, columns, block, columns, to, stride, scratch);
        }
        else
        {
            InverseColumns(columns, rows, from, rows, block, rows, scratch);
            Transpose(block, rows, columns, rows, from, columns);
            InverseColumns(rows, columns, from, columns, to, stride, scratch);
        }
    }

    // ---- Scalar forward transform, for the few low frequencies ----

    /// <summary>
    /// DCT1DImpl. The input is still to be multiplied by <paramref name="factors"/> (if any): the compiler of the original joins
    /// that multiplication with the additions that follow in some instances of the template (<paramref name="join"/>).
    /// </summary>
    internal static void Forward(Span<float> v, Span<float> tmp, bool join, ReadOnlySpan<float> factors = default)
    {
        int n = v.Length, half = n / 2;
        if (n <= 1) return;
        Span<float> a = tmp[..half], b = tmp.Slice(half, half), rest = tmp[n..];
        for (int i = 0; i < half; i++)
        {
            float x = v[i], y = v[n - 1 - i];
            if (factors.IsEmpty) (a[i], b[i]) = (x + y, x - y);
            else
            {
                y *= factors[n - 1 - i];
                a[i] = MathF.FusedMultiplyAdd(x, factors[i], y);
                b[i] = MathF.FusedMultiplyAdd(x, factors[i], -y);
            }
        }
        if (n == 2)
        {
            (v[0], v[1]) = (a[0], b[0]);
            return;
        }
        Forward(a, rest, join);
        ReadOnlySpan<float> multipliers = MultipliersOf(n);
        if (join && n <= 8) Forward(b, rest, join, multipliers);
        else
        {
            for (int i = 0; i < half; i++) b[i] *= multipliers[i];
            Forward(b, rest, join);
        }
        b[0] = MathF.FusedMultiplyAdd(b[0], Sqrt2, b[1]);
        for (int i = 1; i + 1 < half; i++) b[i] += b[i + 1];
        for (int i = 0; i < half; i++)
        {
            v[2 * i] = a[i];
            v[2 * i + 1] = b[i];
        }
    }

    /// <summary>
    /// LowestFrequenciesFromDC: averages of 8 x 8 pixels to the lowest frequencies of a block of rows x columns such averages.
    /// </summary>
    internal static void LowFrequencies(int rows, int columns, ReadOnlySpan<float> dc, int stride, Span<float> output)
    {
        if (rows == 1 && columns == 1)
        {
            output[0] = dc[0];
            return;
        }
        Span<float> block = stackalloc float[32 * 32], line = stackalloc float[32], tmp = stackalloc float[64];
        for (int x = 0; x < columns; x++)
        {
            for (int y = 0; y < rows; y++) line[y] = dc[y * stride + x];
            Forward(line[..rows], tmp, columns >= 4);
            float scale = 1f / rows;
            for (int y = 0; y < rows; y++) block[y * 32 + x] = scale * line[y];
        }
        ReadOnlySpan<float> rowScales = ScaleUp(rows), columnScales = ScaleUp(columns);
        int outputStride = Math.Max(rows, columns) * 8;
        for (int y = 0; y < rows; y++)
        {
            Span<float> row = block.Slice(y * 32, columns);
            Forward(row, tmp, rows >= 4);
            float scale = 1f / columns;
            for (int x = 0; x < columns; x++)
            {
                float v = scale * row[x];
                if (rows < columns) output[y * outputStride + x] = v * rowScales[y] * columnScales[x];
                else output[x * outputStride + y] = v * columnScales[x] * rowScales[y];
            }
        }
    }

    // ---- The other transforms of 8 x 8 ----

    private static void Inverse2(int size, Span<float> block, Span<float> temp)
    {
        int half = size / 2;
        for (int y = 0; y < half; y++)
            for (int x = 0; x < half; x++)
            {
                float c00 = block[y * 8 + x], c01 = block[y * 8 + half + x], c10 = block[(y + half) * 8 + x], c11 = block[(y + half) * 8 + half + x];
                temp[y * 16 + x * 2] = c00 + c01 + c10 + c11;
                temp[y * 16 + x * 2 + 1] = c00 + c01 - c10 - c11;
                temp[y * 16 + 8 + x * 2] = c00 - c01 + c10 - c11;
                temp[y * 16 + 8 + x * 2 + 1] = c00 - c01 - c10 + c11;
            }
        for (int y = 0; y < size; y++) temp.Slice(y * 8, size).CopyTo(block[(y * 8)..]);
    }

    private static void InverseIdentity(ReadOnlySpan<float> c, Span<float> to, int stride)
    {
        c = c[..64];
        float b00 = c[0], b01 = c[1], b10 = c[8], b11 = c[9];
        Span<float> dcs = [b00 + b01 + b10 + b11, b00 + b01 - b10 - b11, b00 - b01 + b10 - b11, b00 - b01 - b10 + b11];
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
            {
                float sum = 0;
                for (int iy = 0; iy < 4; iy++)
                    for (int ix = 0; ix < 4; ix++)
                        if (ix != 0 || iy != 0) sum += c[(y + iy * 2) * 8 + x + ix * 2];
                Span<float> p = to[(4 * y * stride + 4 * x)..];
                float middle = dcs[y * 2 + x] - sum * (1f / 16);
                p[stride + 1] = middle;
                for (int iy = 0; iy < 4; iy++)
                    for (int ix = 0; ix < 4; ix++)
                        if (ix != 1 || iy != 1) p[iy * stride + ix] = c[(y + iy * 2) * 8 + x + ix * 2] + middle;
                p[0] = c[(y + 2) * 8 + x + 2] + middle;
            }
    }

    private static void InverseAfv(int kind, ReadOnlySpan<float> c, Span<float> to, int stride)
    {
        c = c[..64];
        int afvX = kind & 1, afvY = kind / 2;
        float b00 = c[0], b01 = c[1], b10 = c[8];
        Span<float> block = stackalloc float[32];
        Vector512<float> pixels = Vector512<float>.Zero;
        ReadOnlySpan<float> basis = AfvBasis;
        for (int i = 0; i < 16; i++)
        {
            float v = i == 0 ? (b00 + b10 + b01) * 4f : c[(i >> 2) * 16 + (i & 3) * 2];
            pixels = Fma(Vector512.Create(v), Vector512.Create(basis.Slice(i * 16, 16)), pixels);
        }
        pixels.CopyTo(block);
        for (int y = 0; y < 4; y++)
        {
            Span<float> o = to.Slice((y + afvY * 4) * stride + afvX * 4, 4);
            ReadOnlySpan<float> from = block.Slice((afvY == 1 ? 3 - y : y) * 4, 4);
            for (int x = 0; x < 4; x++) o[x] = from[afvX == 1 ? 3 - x : x];
        }
        block.Clear();
        Span<float> pair = stackalloc float[32];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++) block[y * 8 + x] = c[y * 16 + x * 2 + 1];
        block[0] = b00 + b10 - b01;
        Inverse4X4Pair(block, pair, 8);
        for (int y = 0; y < 4; y++) pair.Slice(y * 8, 4).CopyTo(to[((afvY * 4 + y) * stride + (afvX == 1 ? 0 : 4))..]);
        for (int y = 0; y < 4; y++) c.Slice((1 + y * 2) * 8, 8).CopyTo(block[(y * 8)..]);
        block[0] = b00 - b10;
        Inverse4X8(block, to[((afvY == 1 ? 0 : 4) * stride)..], stride);
    }

    /// <summary>TransformToPixels(). Destroys the coefficients.</summary>
    internal static void ToPixels(int strategy, Span<float> c, Span<float> to, int stride, JxlDctScratch scratch)
    {
        Span<float> block = stackalloc float[64];
        switch (strategy)
        {
            case JxlStrategy.Identity:
                InverseIdentity(c, to, stride);
                break;
            case JxlStrategy.Dct2X2:
                c = c[..64];
                Inverse2(2, c, block);
                Inverse2(4, c, block);
                Inverse2(8, c, block);
                for (int y = 0; y < 8; y++) c.Slice(y * 8, 8).CopyTo(to[(y * stride)..]);
                break;
            case JxlStrategy.Dct4X4:
            {
                c = c[..64];
                float b00 = c[0], b01 = c[1], b10 = c[8], b11 = c[9];
                c[0] = b00 + b01 + b10 + b11;
                c[1] = b00 + b01 - b10 - b11;
                c[8] = b00 - b01 + b10 - b11;
                c[9] = b00 - b01 - b10 + b11;
                for (int y = 0; y < 2; y++)
                {
                    for (int iy = 0; iy < 4; iy++)
                        for (int ix = 0; ix < 4; ix++)
                        {
                            block[iy * 8 + ix] = c[(y + iy * 2) * 8 + ix * 2];
                            block[iy * 8 + 4 + ix] = c[(y + iy * 2) * 8 + ix * 2 + 1];
                        }
                    Inverse4X4Pair(block, to[(y * 4 * stride)..], stride);
                }
                break;
            }
            case JxlStrategy.Dct4X8 or JxlStrategy.Dct8X4:
            {
                c = c[..64];
                (c[0], c[8]) = (c[0] + c[8], c[0] - c[8]);
                for (int i = 0; i < 2; i++)
                    for (int y = 0; y < 4; y++) c.Slice((i + y * 2) * 8, 8).CopyTo(block[(i * 32 + y * 8)..]);
                if (strategy == JxlStrategy.Dct8X4) Inverse8X4Pair(block, to, stride);
                else
                {
                    Inverse4X8(block, to, stride);
                    Inverse4X8(block[32..], to[(4 * stride)..], stride);
                }
                break;
            }
            case >= JxlStrategy.Afv0 and < JxlStrategy.Afv0 + 4:
                InverseAfv(strategy - JxlStrategy.Afv0, c, to, stride);
                break;
            default:
                Inverse(JxlStrategy.BlocksY(strategy) * 8, JxlStrategy.BlocksX(strategy) * 8, c, to, stride, scratch);
                break;
        }
    }
}

/// <summary>AcStrategy: the transforms and the sizes of their blocks.</summary>
internal static class JxlStrategy
{
    internal const int Count = 27, Identity = 1, Dct2X2 = 2, Dct4X4 = 3, Dct16X16 = 4, Dct32X32 = 5, Dct16X8 = 6, Dct8X16 = 7, Dct32X8 = 8, Dct8X32 = 9,
        Dct32X16 = 10, Dct16X32 = 11, Dct4X8 = 12, Dct8X4 = 13, Afv0 = 14, Dct64X64 = 18, Dct64X32 = 19, Dct32X64 = 20;
    internal const int Orders = 13, Tables = 17;

    private static ReadOnlySpan<byte> WidthTable => [1, 1, 1, 1, 2, 4, 1, 2, 1, 4, 2, 4, 1, 1, 1, 1, 1, 1, 8, 4, 8, 16, 8, 16, 32, 16, 32];
    private static ReadOnlySpan<byte> HeightTable => [1, 1, 1, 1, 2, 4, 2, 1, 4, 1, 4, 2, 1, 1, 1, 1, 1, 1, 8, 8, 4, 16, 16, 8, 32, 32, 16];
    private static ReadOnlySpan<byte> OrderTable => [0, 1, 1, 1, 2, 3, 4, 4, 5, 5, 6, 6, 1, 1, 1, 1, 1, 1, 7, 8, 8, 9, 10, 10, 11, 12, 12];
    private static ReadOnlySpan<byte> QuantTable => [0, 1, 2, 3, 4, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 10, 10, 11, 12, 12, 13, 14, 14, 15, 16, 16];

    internal static int BlocksX(int strategy) => WidthTable[strategy];
    internal static int BlocksY(int strategy) => HeightTable[strategy];
    /// <summary>Which order of coefficients it uses.</summary>
    internal static int Order(int strategy) => OrderTable[strategy];
    /// <summary>Which quantisation table it uses.</summary>
    internal static int Table(int strategy) => QuantTable[strategy];
    internal static int LogBlocks(int strategy) => BitOperations.Log2((uint)(WidthTable[strategy] * HeightTable[strategy]));

    private static readonly int[]?[] s_orders = new int[]?[Orders];

    /// <summary>ComputeNaturalCoeffOrder(): positions in the block by rank.</summary>
    internal static int[] NaturalOrder(int order)
    {
        if (s_orders[order] is { } known) return known;
        int strategy = OrderTable.IndexOf((byte)order);
        int cx = Math.Max(BlocksX(strategy), BlocksY(strategy)), cy = Math.Min(BlocksX(strategy), BlocksY(strategy));
        int ratio = cx / cy, shift = BitOperations.Log2((uint)ratio), next = cx * cy, side = cx * 8;
        int[] o = new int[64 * cx * cy];
        for (int i = 0; i < side; i++)
            for (int j = 0; j <= i; j++)
            {
                (int x, int y) = i % 2 != 0 ? (i - j, j) : (j, i - j);
                if ((y & ratio - 1) != 0) continue;
                y >>= shift;
                o[x < cx && y < cy ? y * cx + x : next++] = y * side + x;
            }
        for (int i = side - 2; i >= 0; i--)
            for (int j = 0; j <= i; j++)
            {
                int x = side - 1 - (i - j), y = side - 1 - j;
                if (i % 2 != 0) (x, y) = (y, x);
                if ((y & ratio - 1) != 0) continue;
                o[next++] = (y >> shift) * side + x;
            }
        return s_orders[order] = o;
    }
}
