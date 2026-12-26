using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.Coders.Lossy.CodecSimd;

namespace MagickSharp.Coders.Hevc;

/// <summary>Transposes square blocks of 16-bit numbers of 4x4 to 32x32.</summary>
internal static class Transposition
{
    /// <typeparam name="T">short or ushort.</typeparam>
    public static void Transpose<T>(ReadOnlySpan<T> source, int sourceStride, Span<T> target, int targetStride, int size) where T : struct
    {
        if (size == 4)
        {
            for (int y = 0; y < 4; y++)
            {
                ReadOnlySpan<T> s = source.Slice(y * sourceStride, 4);
                target[y] = s[0];
                target[targetStride + y] = s[1];
                target[2 * targetStride + y] = s[2];
                target[3 * targetStride + y] = s[3];
            }
            return;
        }
        for (int y = 0; y < size; y += 8)
            for (int x = 0; x < size; x += 8)
                Block8(source[(y * sourceStride + x)..], sourceStride, target[(x * targetStride + y)..], targetStride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair<T>(ReadOnlySpan<T> source, int stride, int row) where T : struct
        => Vector256.Create(Vector128.Create(source.Slice(row * stride, 8)), Vector128.Create(source.Slice((row + 4) * stride, 8))).AsInt16();

    internal static void Block8<T>(ReadOnlySpan<T> source, int stride, Span<T> target, int targetStride) where T : struct
    {
        // Rows 0 to 3 in the low lanes, 4 to 7 in the high ones.
        Vector256<short> r0 = Pair(source, stride, 0), r1 = Pair(source, stride, 1), r2 = Pair(source, stride, 2), r3 = Pair(source, stride, 3);
        Vector256<int> a0 = UnpackLow(r0, r1).AsInt32(), a1 = UnpackLow(r2, r3).AsInt32(), a2 = UnpackHigh(r0, r1).AsInt32(), a3 = UnpackHigh(r2, r3).AsInt32();
        Vector256<int> b0 = UnpackLow(a0, a1), b1 = UnpackHigh(a0, a1), b2 = UnpackLow(a2, a3), b3 = UnpackHigh(a2, a3);
        Put(b0, target, targetStride, 0);
        Put(b1, target, targetStride, 2);
        Put(b2, target, targetStride, 4);
        Put(b3, target, targetStride, 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put<T>(Vector256<int> v, Span<T> target, int stride, int row) where T : struct
    {
        // Low half of each lane is one row of the result, high half the next.
        Vector256<ulong> w = Vector256.Shuffle(v.AsUInt64(), Vector256.Create(0ul, 2, 1, 3));
        w.GetLower().As<ulong, T>().CopyTo(target.Slice(row * stride, 8));
        w.GetUpper().As<ulong, T>().CopyTo(target.Slice((row + 1) * stride, 8));
    }
}
