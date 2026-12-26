using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.Coders.Lossy.CodecSimd;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// The transposes of the matrices in <see cref="InverseTransform"/>. The standard leaves this to the encoder. The result is
/// 2^(15 - depth - log2(size)) times that of an orthonormal transform.
/// </summary>
internal static class ForwardTransform
{
    /// <summary>
    /// For sizes 8, 16 and 32: per output coefficient, pairs of factors for the sums (even outputs) or differences (odd
    /// ones) of input k and its mirror image. A size starts at (size * size - 64) / 12 and has size / 4 pairs per output.
    /// </summary>
    private static readonly int[] Pairs = MakePairs();

    private static int[] MakePairs()
    {
        int[] pairs = new int[16 + 64 + 256];
        int at = 0;
        for (int size = 8; size <= 32; size *= 2)
            for (int j = 0; j < size; j++)
                for (int k = 0; k < size / 2; k += 2)
                    pairs[at++] = Pack(Coefficient(size, j, k), Coefficient(size, j, k + 1));
        return pairs;

        // The table holds the left half of the matrix for 32; smaller ones are parts of it.
        static int Coefficient(int size, int j, int k) => HevcTables.Transform32[32 / size * j * 16 + k];
    }

    private static int Pack(int a, int b) => (int)((uint)b << 16 | (uint)a & 0xFFFF);

    /// <param name="residual">size * size samples.</param>
    /// <param name="scratch">As large.</param>
    public static void Run(ReadOnlySpan<short> residual, int log2, bool sine, int depth, Span<short> coefficients, Span<short> scratch)
    {
        int size = 1 << log2;
        if (size == 4)
        {
            Run4(residual, sine, depth, coefficients);
            return;
        }
        // Between the passes there is half of what the usual shifts would leave, so that sums of two fit 16 bits.
        Columns(residual, log2, log2 + depth - 8, scratch);
        Transposition.Transpose(scratch, size, coefficients, size, size);
        Columns(coefficients, log2, log2 + 5, scratch);
        Transposition.Transpose(scratch, size, coefficients, size, size);
    }

    private static void Columns(ReadOnlySpan<short> source, int log2, int shift, Span<short> target)
    {
        int size = 1 << log2, half = size >> 1, perOutput = size >> 2;
        ReadOnlySpan<int> table = Pairs.AsSpan((size * size - 64) / 12, size * perOutput);
        Vector256<int> round = Vector256.Create(1 << shift - 1);
        // Pairs of neighbouring rows of sums and differences, for eight columns.
        Span<short> sums = stackalloc short[8 * 16], differences = stackalloc short[8 * 16];
        for (int x = 0; x < size; x += 8)
        {
            for (int k = 0; k < half; k += 2)
            {
                Vector128<short> a0 = Row(source, k * size + x), b0 = Row(source, (size - 1 - k) * size + x);
                Vector128<short> a1 = Row(source, (k + 1) * size + x), b1 = Row(source, (size - 2 - k) * size + x);
                Interleave(a0 + b0, a1 + b1).CopyTo(sums.Slice(k * 8, 16));
                Interleave(a0 - b0, a1 - b1).CopyTo(differences.Slice(k * 8, 16));
            }
            ReadOnlySpan<int> t = table;
            for (int j = 0; j < size; j++)
            {
                ReadOnlySpan<short> from = (j & 1) == 0 ? sums : differences;
                Vector256<int> sum = round;
                for (int k = 0; k < t.Length && k < perOutput; k++)
                    sum += MultiplyAddPairs(Vector256.Create(from.Slice(k * 16, 16)), Vector256.Create(t[k]).AsInt16());
                t = t[perOutput..];
                sum >>= shift;
                Vector128.Narrow(sum.GetLower(), sum.GetUpper()).CopyTo(target.Slice(j * size + x, 8));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(ReadOnlySpan<short> s, int at) => Vector128.Create(s.Slice(at, 8));

    /// <summary>a0 b0 a1 b1 ... in the order of the columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Interleave(Vector128<short> a, Vector128<short> b)
    {
        Vector256<int> low = Vector256.WidenLower(a.AsUInt16().ToVector256()).AsInt32(), high = Vector256.WidenLower(b.AsUInt16().ToVector256()).AsInt32();
        return (low | high << 16).AsInt16();
    }

    private static void Run4(ReadOnlySpan<short> r, bool sine, int depth, Span<short> coefficients)
    {
        Span<int> t = stackalloc int[16];
        int shift = depth - 7, round = 1 << shift - 1;
        for (int x = 0; x < 4; x++)
        {
            (int a, int b, int c, int d) = Four(r[x], r[4 + x], r[8 + x], r[12 + x], sine);
            (t[x], t[4 + x], t[8 + x], t[12 + x]) = (a + round >> shift, b + round >> shift, c + round >> shift, d + round >> shift);
        }
        for (int y = 0; y < 16; y += 4)
        {
            (int a, int b, int c, int d) = Four(t[y], t[y + 1], t[y + 2], t[y + 3], sine);
            (coefficients[y], coefficients[y + 1], coefficients[y + 2], coefficients[y + 3]) = ((short)(a + 128 >> 8), (short)(b + 128 >> 8), (short)(c + 128 >> 8), (short)(d + 128 >> 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int, int, int, int) Four(int a, int b, int c, int d, bool sine) => sine
        ? (29 * a + 55 * b + 74 * c + 84 * d, 74 * (a + b - d), 84 * a - 29 * b - 74 * c + 55 * d, 55 * a - 84 * b + 74 * c - 29 * d)
        : (64 * (a + b + c + d), 83 * (a - d) + 36 * (b - c), 64 * (a - b - c + d), 36 * (a - d) - 83 * (b - c));
}
