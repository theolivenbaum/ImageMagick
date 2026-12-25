using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using F = System.Runtime.Intrinsics.Vector512<float>;

namespace MagickSharp;

/// <summary>Pixel layout known to the JIT, so layout code specialises.</summary>
internal interface IPixelLayout
{
    /// <summary>Colour samples per pixel: 1, 3 or 4 (CMYK).</summary>
    static abstract int Colors { get; }
    static abstract bool HasAlpha { get; }
}

internal readonly struct GrayLayout : IPixelLayout { public static int Colors => 1; public static bool HasAlpha => false; }
internal readonly struct GrayAlphaLayout : IPixelLayout { public static int Colors => 1; public static bool HasAlpha => true; }
internal readonly struct RgbLayout : IPixelLayout { public static int Colors => 3; public static bool HasAlpha => false; }
internal readonly struct RgbAlphaLayout : IPixelLayout { public static int Colors => 3; public static bool HasAlpha => true; }
internal readonly struct CmykLayout : IPixelLayout { public static int Colors => 4; public static bool HasAlpha => false; }
internal readonly struct CmykAlphaLayout : IPixelLayout { public static int Colors => 4; public static bool HasAlpha => true; }

/// <summary>Converts sixteen interleaved pixels to and from one vector per channel.</summary>
internal static class PixelLanes
{
    public const int Pixels = 16;

    /// <summary>Samples per pixel of a layout.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Count<TLayout>() where TLayout : struct, IPixelLayout => TLayout.Colors + (TLayout.HasAlpha ? 1 : 0);

    /// <summary>Loads 16 pixels. Channels beyond the count are left as zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Load<TLayout>(ReadOnlySpan<float> s, out F c0, out F c1, out F c2, out F c3, out F c4)
        where TLayout : struct, IPixelLayout
    {
        c1 = c2 = c3 = c4 = F.Zero;
        if (Count<TLayout>() == 1)
        {
            c0 = Vector512.Create(s);
            return;
        }
        if (Avx512F.IsSupported && Count<TLayout>() <= 4)
        {
            F v0 = Vector512.Create(s), v1 = Vector512.Create(s[16..]);
            if (Count<TLayout>() == 2)
            {
                c0 = Avx512F.PermuteVar16x32x2(v0, Vector512.Create(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30), v1);
                c1 = Avx512F.PermuteVar16x32x2(v0, Vector512.Create(1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31), v1);
                return;
            }
            F v2 = Vector512.Create(s[32..]);
            if (Count<TLayout>() == 3)
            {
                c0 = Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(v0, Vector512.Create(0, 3, 6, 9, 12, 15, 18, 21, 24, 27, 30, 0, 0, 0, 0, 0), v1),
                    Vector512.Create(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 17, 20, 23, 26, 29), v2);
                c1 = Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(v0, Vector512.Create(1, 4, 7, 10, 13, 16, 19, 22, 25, 28, 31, 0, 0, 0, 0, 0), v1),
                    Vector512.Create(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 18, 21, 24, 27, 30), v2);
                c2 = Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(v0, Vector512.Create(2, 5, 8, 11, 14, 17, 20, 23, 26, 29, 0, 0, 0, 0, 0, 0), v1),
                    Vector512.Create(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 16, 19, 22, 25, 28, 31), v2);
                return;
            }
            F v3 = Vector512.Create(s[48..]);
            // Channels 0 and 1 (then 2 and 3) of eight pixels per register.
            Vector512<int> pick01 = Vector512.Create(0, 4, 8, 12, 16, 20, 24, 28, 1, 5, 9, 13, 17, 21, 25, 29);
            Vector512<int> pick23 = Vector512.Create(2, 6, 10, 14, 18, 22, 26, 30, 3, 7, 11, 15, 19, 23, 27, 31);
            F a = Avx512F.PermuteVar16x32x2(v0, pick01, v1), b = Avx512F.PermuteVar16x32x2(v2, pick01, v3);
            F c = Avx512F.PermuteVar16x32x2(v0, pick23, v1), d = Avx512F.PermuteVar16x32x2(v2, pick23, v3);
            c0 = Vector512.Create(a.GetLower(), b.GetLower());
            c1 = Vector512.Create(a.GetUpper(), b.GetUpper());
            c2 = Vector512.Create(c.GetLower(), d.GetLower());
            c3 = Vector512.Create(c.GetUpper(), d.GetUpper());
            return;
        }
        LoadScalar(s, Count<TLayout>(), out c0, out c1, out c2, out c3, out c4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadScalar(ReadOnlySpan<float> s, int n, out F c0, out F c1, out F c2, out F c3, out F c4)
    {
        Span<float> t = stackalloc float[Pixels * 5];
        t.Clear();
        for (int c = 0; c < n; c++)
        {
            Span<float> plane = t.Slice(c * Pixels, Pixels);
            for (int i = 0, p = c; i < plane.Length; i++, p += n) plane[i] = s[p];
        }
        c0 = Vector512.Create<float>(t);
        c1 = Vector512.Create<float>(t[16..]);
        c2 = Vector512.Create<float>(t[32..]);
        c3 = Vector512.Create<float>(t[48..]);
        c4 = Vector512.Create<float>(t[64..]);
    }

    /// <summary>Stores 16 pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store<TLayout>(Span<float> d, F c0, F c1, F c2, F c3, F c4) where TLayout : struct, IPixelLayout
    {
        if (Count<TLayout>() == 1)
        {
            c0.CopyTo(d);
            return;
        }
        if (Avx512F.IsSupported && Count<TLayout>() <= 4)
        {
            if (Count<TLayout>() == 2)
            {
                Avx512F.PermuteVar16x32x2(c0, Vector512.Create(0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23), c1).CopyTo(d);
                Avx512F.PermuteVar16x32x2(c0, Vector512.Create(8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31), c1).CopyTo(d[16..]);
                return;
            }
            if (Count<TLayout>() == 3)
            {
                Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(c0, Vector512.Create(0, 16, 0, 1, 17, 0, 2, 18, 0, 3, 19, 0, 4, 20, 0, 5), c1),
                    Vector512.Create(0, 1, 16, 3, 4, 17, 6, 7, 18, 9, 10, 19, 12, 13, 20, 15), c2).CopyTo(d);
                Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(c0, Vector512.Create(21, 0, 6, 22, 0, 7, 23, 0, 8, 24, 0, 9, 25, 0, 10, 26), c1),
                    Vector512.Create(0, 21, 2, 3, 22, 5, 6, 23, 8, 9, 24, 11, 12, 25, 14, 15), c2).CopyTo(d[16..]);
                Avx512F.PermuteVar16x32x2(
                    Avx512F.PermuteVar16x32x2(c0, Vector512.Create(0, 11, 27, 0, 12, 28, 0, 13, 29, 0, 14, 30, 0, 15, 31, 0), c1),
                    Vector512.Create(26, 1, 2, 27, 4, 5, 28, 7, 8, 29, 10, 11, 30, 13, 14, 31), c2).CopyTo(d[32..]);
                return;
            }
            Vector512<int> low = Vector512.Create(0, 16, 0, 0, 1, 17, 0, 0, 2, 18, 0, 0, 3, 19, 0, 0);
            Vector512<int> join = Vector512.Create(0, 1, 16, 24, 4, 5, 17, 25, 8, 9, 18, 26, 12, 13, 19, 27);
            Vector512<int> join2 = Vector512.Create(0, 1, 20, 28, 4, 5, 21, 29, 8, 9, 22, 30, 12, 13, 23, 31);
            Vector512<int> step = Vector512.Create(4);
            // Channel 2 of eight pixels in the lower half, channel 3 in the upper half.
            F e = Vector512.Create(c2.GetLower(), c3.GetLower()), f = Vector512.Create(c2.GetUpper(), c3.GetUpper());
            Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(c0, low, c1), join, e).CopyTo(d);
            Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(c0, low + step, c1), join2, e).CopyTo(d[16..]);
            Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(c0, low + step * 2, c1), join, f).CopyTo(d[32..]);
            Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(c0, low + step * 3, c1), join2, f).CopyTo(d[48..]);
            return;
        }
        StoreScalar(d, Count<TLayout>(), c0, c1, c2, c3, c4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreScalar(Span<float> d, int n, F c0, F c1, F c2, F c3, F c4)
    {
        Span<float> t = stackalloc float[Pixels * 5];
        c0.CopyTo(t);
        c1.CopyTo(t[16..]);
        c2.CopyTo(t[32..]);
        c3.CopyTo(t[48..]);
        c4.CopyTo(t[64..]);
        for (int c = 0; c < n; c++)
        {
            ReadOnlySpan<float> plane = t.Slice(c * Pixels, Pixels);
            for (int i = 0, p = c; i < plane.Length; i++, p += n) d[p] = plane[i];
        }
    }
}
