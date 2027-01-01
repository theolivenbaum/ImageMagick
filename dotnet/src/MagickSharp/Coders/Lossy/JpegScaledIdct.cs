using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The inverse DCTs of jidctint.c and jidctred.c that turn a block of 8x8 coefficients into 1..16 samples squared. Their
/// factorisations are exact in integers up to the final shift, so each pass is evaluated as a product with the matrix
/// that the original's fixed-point constants multiply out to.
/// </summary>
internal sealed class JpegScaledIdct
{
    /// <summary>For each size from 2 (8 excepted), the first half of the rows; the others follow by symmetry.</summary>
    private static ReadOnlySpan<int> Matrices =>
    [
        // 2 x 2
        32768, 29692, 0, -10426, 0, 6967, 0, -5906,
        // 3 x 3
        8192, 10033, 5793, 0, 0, 0, 0, 0,
        8192, 0, -11586, 0, 0, 0, 0, 0,
        // 4 x 4
        16384, 20995, 15137, 7373, 0, -4926, -6270, -4176,
        16384, 8697, -15137, -17799, 0, 11893, 6270, -1730,
        // 5 x 5
        8192, 11019, 9372, 6810, 3580, 0, 0, 0,
        8192, 6810, -3580, -11018, -9372, 0, 0, 0,
        8192, 0, -11584, 0, 11584, 0, 0, 0,
        // 6 x 6
        8192, 11190, 10033, 8192, 5793, 2998, 0, 0,
        8192, 8192, 0, -8192, -11586, -8192, 0, 0,
        8192, 2998, -10033, -8192, 5793, 11190, 0, 0,
        // 7 x 7
        8192, 11295, 10438, 9058, 7223, 5027, 2578, 0,
        8192, 9058, 2578, -5027, -10438, -11295, -7223, 0,
        8192, 5027, -7223, -11295, -2578, 9058, 10438, 0,
        8192, 0, -11585, 0, 11585, 0, -11585, 0,
        // 9 x 9
        8192, 11409, 10887, 10033, 8875, 7447, 5793, 3962,
        8192, 10033, 5793, 0, -5793, -10033, -11586, -10033,
        8192, 7447, -2012, -10033, -10887, -3962, 5793, 11409,
        8192, 3962, -8875, -10033, 2012, 11409, 5793, -7447,
        8192, 0, -11586, 0, 11586, 0, -11586, 0,
        // 10 x 10
        8192, 11443, 11019, 10322, 9373, 8192, 6810, 5260,
        8192, 10323, 6810, 1812, -3580, -8192, -11018, -11442,
        8192, 8192, 0, -8192, -11586, -8192, 0, 8192,
        8192, 5260, -6810, -11442, -3580, 8192, 11018, 1812,
        8192, 1812, -11019, -5260, 9373, 8192, -6810, -10322,
        // 11 x 11
        8192, 11468, 11116, 10538, 9746, 8756, 7587, 6264,
        8192, 10538, 7587, 3264, -1649, -6263, -9746, -11467,
        8192, 8756, 1649, -6263, -11116, -10537, -4812, 3264,
        8192, 6264, -4812, -11467, -7587, 3264, 11116, 8756,
        8192, 3264, -9746, -8755, 4813, 11467, 1649, -10538,
        8192, 0, -11585, 0, 11585, 0, -11585, 0,
        // 12 x 12
        8192, 11487, 11190, 10703, 10033, 9192, 8192, 7053,
        8192, 10703, 8192, 4433, 0, -4433, -8192, -10703,
        8192, 9192, 2998, -4433, -10033, -11485, -8192, -1512,
        8192, 7053, -2998, -10703, -10033, -1512, 8192, 11486,
        8192, 4433, -8192, -10704, 0, 10704, 8192, -4433,
        8192, 1513, -11190, -4433, 10033, 7053, -8192, -9191,
        // 13 x 13
        8192, 11499, 11249, 10832, 10258, 9534, 8672, 7682,
        8192, 10832, 8672, 5384, 1397, -2773, -6581, -9534,
        8192, 9534, 4108, -2773, -8672, -11502, -10258, -5384,
        8192, 7682, -1396, -9534, -11248, -5384, 4108, 10832,
        8192, 5384, -6581, -11500, -4108, 7682, 11248, 2773,
        8192, 2773, -10258, -7682, 6581, 10832, -1397, -11500,
        8192, 0, -11585, 0, 11585, 0, -11585, 0,
        // 14 x 14
        8192, 11513, 11295, 10935, 10438, 9810, 9058, 8192,
        8192, 10935, 9058, 6164, 2578, -1297, -5026, -8192,
        8192, 9810, 5027, -1297, -7223, -10934, -11295, -8192,
        8192, 8192, 0, -8192, -11586, -8192, 0, 8192,
        8192, 6164, -5027, -11512, -7223, 3826, 11295, 8192,
        8192, 3826, -9058, -9809, 2578, 11512, 5026, -8192,
        8192, 1297, -11295, -3826, 10438, 6164, -9058, -8192,
        // 15 x 15
        8192, 11522, 11332, 11018, 10584, 10033, 9373, 8609,
        8192, 11019, 9372, 6810, 3580, 0, -3580, -6810,
        8192, 10033, 5792, 0, -5792, -10033, -11586, -10033,
        8192, 8609, 1211, -6810, -11332, -10033, -3580, 4712,
        8192, 6810, -3580, -11018, -9372, 0, 9373, 11018,
        8192, 4712, -7753, -11018, -1211, 10033, 9373, -2409,
        8192, 2409, -10584, -6810, 7753, 10033, -3580, -11522,
        8192, 0, -11584, 0, 11584, 0, -11586, 0,
        // 16 x 16
        8192, 11529, 11363, 11086, 10703, 10217, 9632, 8956,
        8192, 11086, 9633, 7350, 4433, 1136, -2260, -5461,
        8192, 10217, 6437, 1136, -4433, -8955, -11363, -11086,
        8192, 8956, 2260, -5461, -10703, -11086, -6436, 1137,
        8192, 7350, -2260, -10217, -10703, -3363, 6436, 11529,
        8192, 5461, -6437, -11529, -4433, 7349, 11363, 3363,
        8192, 3363, -9633, -8955, 4433, 11529, 2260, -10217,
        8192, 1136, -11363, -3363, 10703, 5461, -9632, -7350,
    ];

    private readonly int _size, _shift;
    private readonly Vector256<int>[] _quant = new Vector256<int>[8];
    /// <summary>Per output row and coefficient, and per coefficient for all outputs.</summary>
    private readonly Vector256<int>[] _rows;
    private readonly Vector512<int>[] _columns = new Vector512<int>[8];

    internal JpegScaledIdct(int size, ReadOnlySpan<ushort> quant)
    {
        _size = size;
        _shift = 11 + size switch { 2 => 2, 4 => 1, _ => 0 };
        for (int i = 0; i < 64 && !quant.IsEmpty; i++) _quant[i >> 3] = _quant[i >> 3].WithElement(i & 7, quant[i]);
        int half = (size + 1) / 2, start = 0;
        for (int n = 2; n < size; n++) if (n != 8) start += (n + 1) / 2 * 8;
        _rows = new Vector256<int>[half * 8];
        if (size == 1) return;
        int[] columns = new int[128];
        ReadOnlySpan<int> m = Matrices.Slice(start, half * 8);
        for (int i = 0; i < size; i++)
            for (int k = 0; k < 8; k++)
            {
                int v = i < half ? m[i * 8 + k] : (k & 1) == 0 ? m[(size - 1 - i) * 8 + k] : -m[(size - 1 - i) * 8 + k];
                if (i < half) _rows[i * 8 + k] = Vector256.Create(v);
                columns[k * 16 + i] = v;
            }
        for (int k = 0; k < 8; k++) _columns[k] = Vector512.Create(columns.AsSpan(k * 16, 16));
    }

    private static Vector512<short> Ac => Vector512.Create(0xFFFF0000, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue,
        uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue,
        uint.MaxValue).AsInt16();

    /// <summary>Transforms a row of blocks. At least 16 more samples must be writable after each row.</summary>
    internal void InverseRow(ReadOnlySpan<short> coefficients, int blocks, Span<byte> destination, int stride)
    {
        for (int b = 0; b < blocks; b++) Inverse(coefficients.Slice(b * 64, 64), destination[(b * _size)..], stride);
    }

    private void Inverse(ReadOnlySpan<short> c, Span<byte> d, int stride)
    {
        ReadOnlySpan<Vector256<int>> q = _quant.AsSpan(0, 8);
        Vector512<short> low = Vector512.Create(c), high = Vector512.Create(c[32..]);
        if (_size == 1 || (low & Ac | high) == Vector512<short>.Zero)
        {
            int dc = c[0] * q[0].ToScalar();
            Vector128<byte> flat = Vector128.Create(_size is 2 or 4 && dc is < -8192 or >= 8192 ? FlatOfSimd(dc) : Limit(dc + 4 >> 3));
            for (int y = 0; y < _size; y++) flat.CopyTo(d[(y * stride)..]);
            return;
        }
        Vector256<int> r0 = Widen(c, 0) * q[0], r1 = Widen(c, 8) * q[1], r2 = Widen(c, 16) * q[2], r3 = Widen(c, 24) * q[3];
        Vector256<int> r4 = Widen(c, 32) * q[4], r5 = Widen(c, 40) * q[5], r6 = Widen(c, 48) * q[6], r7 = Widen(c, 56) * q[7];
        // Only damaged files go beyond. 1024 is a power of two above what gives more than 16 bits at 4x4.
        Vector256<int> limit = Vector256.Create(_size is 2 or 4 ? 1024 : 16384);
        Vector256<int> beyond = r0 + limit | r1 + limit | (r2 + limit | r3 + limit) | (r4 + limit | r5 + limit | (r6 + limit | r7 + limit));
        if ((beyond & Vector256.Create(_size is 2 or 4 ? -2048 : -32768)) != Vector256<int>.Zero)
        {
            InverseFar(c, d, stride);
            return;
        }
        Vector256<int> round = Vector256.Create(1 << _shift - 1);
        Span<int> work = stackalloc int[128];
        int n = _size;
        for (int i = 0; i < _rows.Length / 8; i++)
        {
            ReadOnlySpan<Vector256<int>> m = _rows.AsSpan(i * 8, 8);
            Vector256<int> even = r0 * m[0] + r2 * m[2] + (r4 * m[4] + r6 * m[6]) + round, odd = r1 * m[1] + r3 * m[3] + (r5 * m[5] + r7 * m[7]);
            (even + odd >> _shift).CopyTo(work[(i * 8)..]);
            (even - odd >> _shift).CopyTo(work[((n - 1 - i) * 8)..]);
        }
        ReadOnlySpan<Vector512<int>> k = _columns.AsSpan(0, 8);
        int shift = _shift + 7;
        Vector512<int> center = Vector512.Create(1 << shift - 1);
        for (int y = 0; y < n; y++)
        {
            ReadOnlySpan<int> w = work.Slice(y * 8, 8);
            Vector512<int> sum = center + k[0] * w[0] + k[1] * w[1] + (k[2] * w[2] + k[3] * w[3]) + (k[4] * w[4] + k[5] * w[5]) + (k[6] * w[6] + k[7] * w[7]);
            // The original looks up 10 bits.
            sum = Vector512.Clamp((sum << 22 - shift >> 22) + Vector512.Create(128), Vector512<int>.Zero, Vector512.Create(255));
            Vector256<short> s = Vector256.Narrow(sum.GetLower(), sum.GetUpper());
            Vector128.Narrow(s.GetLower(), s.GetUpper()).AsByte().CopyTo(d[(y * stride)..]);
        }
    }

    /// <summary>The range limit table of jdmaster.c, which is as long as 10 bits.</summary>
    private static byte Limit(int v) => (byte)Math.Clamp((v << 22 >> 22) + 128, 0, 255);

    private byte FlatOfSimd(int dc)
    {
        int work = _size == 4 ? (short)((short)dc << 2) : (short)dc << 2;
        return (byte)Math.Clamp((work + 16 >> 5) + 128, 0, 255);
    }

    /// <summary>
    /// Coefficients that leave the usual range. The sizes 2 and 4 follow the SIMD versions of libjpeg-turbo, with their 16-bit
    /// intermediates; the others the C code, whose products have 64 bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InverseFar(ReadOnlySpan<short> c, Span<byte> d, int stride)
    {
        int n = _size, second = _shift + 7;
        bool simd = n is 2 or 4;
        Span<int> work = stackalloc int[128];
        bool top = n == 4 && !c[8..32].ContainsAnyExcept((short)0) && !c[40..].ContainsAnyExcept((short)0);
        for (int x = 0; x < 8; x++)
            for (int y = 0; y < n; y++)
            {
                long sum = 1 << _shift - 1;
                for (int k = 0; k < 8; k++)
                {
                    int v = c[k * 8 + x] * _quant[k][x];
                    sum += (long)(simd ? (short)v : v) * _columns[k][y];
                }
                int w = (int)((simd ? (int)sum : sum) >> _shift);
                // At 2x2 the first column keeps its 32 bits.
                if (simd && (n == 4 || x > 0)) w = Math.Clamp(w, short.MinValue, short.MaxValue);
                if (top) w = (short)((short)(c[x] * _quant[0][x]) << 2);
                work[y * 8 + x] = w;
            }
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                long sum = 1 << second - 1;
                for (int k = 0; k < 8; k++) sum += (long)work[y * 8 + k] * _columns[k][x];
                d[y * stride + x] = simd ? (byte)Math.Clamp(((int)sum >> second) + 128, 0, 255) : Limit((int)(sum >> second));
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(ReadOnlySpan<short> c, int at) => Vector256.WidenLower(Vector128.Create(c.Slice(at, 8)).ToVector256());
}
