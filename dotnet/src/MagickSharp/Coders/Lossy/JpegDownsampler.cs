using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Colour conversion and chroma averaging of the JPEG encoder (jccolor.c, jcsample.c).</summary>
internal static class JpegDownsampler
{
    /// <summary>Splits interleaved samples; <paramref name="step"/> is the distance between pixels.</summary>
    internal static void Split3(ReadOnlySpan<byte> s, int step, Span<byte> r, Span<byte> g, Span<byte> b, int n)
    {
        int x = 0;
        if (Vector128.IsHardwareAccelerated && step == 3)
        {
            const byte z = 0x80;
            Vector128<byte> r0 = Vector128.Create(0, 3, 6, 9, 12, 15, z, z, z, z, z, z, z, z, z, z);
            Vector128<byte> r1 = Vector128.Create(z, z, z, z, z, z, 2, 5, 8, 11, 14, z, z, z, z, z);
            Vector128<byte> r2 = Vector128.Create(z, z, z, z, z, z, z, z, z, z, z, 1, 4, 7, 10, 13);
            Vector128<byte> g0 = Vector128.Create(1, 4, 7, 10, 13, z, z, z, z, z, z, z, z, z, z, z);
            Vector128<byte> g1 = Vector128.Create(z, z, z, z, z, 0, 3, 6, 9, 12, 15, z, z, z, z, z);
            Vector128<byte> g2 = Vector128.Create(z, z, z, z, z, z, z, z, z, z, z, 2, 5, 8, 11, 14);
            Vector128<byte> b0 = Vector128.Create(2, 5, 8, 11, 14, z, z, z, z, z, z, z, z, z, z, z);
            Vector128<byte> b1 = Vector128.Create(z, z, z, z, z, 1, 4, 7, 10, 13, z, z, z, z, z, z);
            Vector128<byte> b2 = Vector128.Create(z, z, z, z, z, z, z, z, z, z, 0, 3, 6, 9, 12, 15);
            for (; x <= n - 16; x += 16)
            {
                ReadOnlySpan<byte> p = s.Slice(x * 3, 48);
                Vector128<byte> v0 = Vector128.Create(p), v1 = Vector128.Create(p[16..]), v2 = Vector128.Create(p[32..]);
                (Vector128.Shuffle(v0, r0) | Vector128.Shuffle(v1, r1) | Vector128.Shuffle(v2, r2)).CopyTo(r.Slice(x, 16));
                (Vector128.Shuffle(v0, g0) | Vector128.Shuffle(v1, g1) | Vector128.Shuffle(v2, g2)).CopyTo(g.Slice(x, 16));
                (Vector128.Shuffle(v0, b0) | Vector128.Shuffle(v1, b1) | Vector128.Shuffle(v2, b2)).CopyTo(b.Slice(x, 16));
            }
        }
        for (int i = x * step; x < n; x++, i += step)
        {
            r[x] = s[i];
            g[x] = s[i + 1];
            b[x] = s[i + 2];
        }
    }

    internal static void Split1(ReadOnlySpan<byte> s, int step, Span<byte> d, int n)
    {
        for (int x = 0, i = 0; x < n; x++, i += step) d[x] = s[i];
    }

    /// <summary>RGB planes to YCbCr in place. The planes must have room for whole vectors.</summary>
    internal static void RgbToYcc(Span<byte> r, Span<byte> g, Span<byte> b, int n)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<short> yRg = Pair(19595, 38470 - 16384), yBg = Pair(7471, 16384);
            Vector256<short> cbRg = Pair(-11059, -21709), crBg = Pair(-5329, -27439);
            Vector256<int> half = Vector256.Create(32768), chroma = Vector256.Create((128 << 16) + 32767);
            for (; x <= n - 16; x += 16)
            {
                Vector256<short> vr = Widen(r, x), vg = Widen(g, x), vb = Widen(b, x), zero = Vector256<short>.Zero;
                Vector256<short> rgL = CodecSimd.UnpackLow(vr, vg), rgH = CodecSimd.UnpackHigh(vr, vg);
                Vector256<short> bgL = CodecSimd.UnpackLow(vb, vg), bgH = CodecSimd.UnpackHigh(vb, vg);
                Store(CodecSimd.MultiplyAddPairs(rgL, yRg) + CodecSimd.MultiplyAddPairs(bgL, yBg) + half,
                    CodecSimd.MultiplyAddPairs(rgH, yRg) + CodecSimd.MultiplyAddPairs(bgH, yBg) + half, r.Slice(x, 16));
                // x * 0.5 with 16 fraction bits is x << 15.
                Store(CodecSimd.MultiplyAddPairs(rgL, cbRg) + (CodecSimd.UnpackLow(zero, vb).AsInt32() >>> 1) + chroma,
                    CodecSimd.MultiplyAddPairs(rgH, cbRg) + (CodecSimd.UnpackHigh(zero, vb).AsInt32() >>> 1) + chroma, g.Slice(x, 16));
                Store(CodecSimd.MultiplyAddPairs(bgL, crBg) + (CodecSimd.UnpackLow(zero, vr).AsInt32() >>> 1) + chroma,
                    CodecSimd.MultiplyAddPairs(bgH, crBg) + (CodecSimd.UnpackHigh(zero, vr).AsInt32() >>> 1) + chroma, b.Slice(x, 16));
            }
        }
        for (; x < n; x++)
        {
            int vr = r[x], vg = g[x], vb = b[x];
            r[x] = (byte)((19595 * vr + 38470 * vg + 7471 * vb + 32768) >> 16);
            g[x] = (byte)((-11059 * vr - 21709 * vg + 32768 * vb + (128 << 16) + 32767) >> 16);
            b[x] = (byte)((32768 * vr - 27439 * vg - 5329 * vb + (128 << 16) + 32767) >> 16);
        }

        static Vector256<short> Pair(int a, int b) => Vector256.Create((a & 0xFFFF) | (b << 16)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen(ReadOnlySpan<byte> s, int x)
        => Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<int> l, Vector256<int> h, Span<byte> d)
        => CodecSimd.ClampToBytes(CodecSimd.PackSigned(l >> 16, h >> 16)).CopyTo(d);

    /// <summary>Averages horizontal pairs, rounding down and up alternately. Reads and writes whole vectors.</summary>
    internal static void H2V1(ReadOnlySpan<byte> s, Span<byte> d, int n)
    {
        Vector256<ushort> bias = Vector256.Create(0x00010000u).AsUInt16(), low = Vector256.Create((ushort)0xFF);
        for (int x = 0; x < n; x += 16)
        {
            Vector256<ushort> v = Vector256.Create(s.Slice(x * 2, 32)).AsUInt16();
            Vector256<ushort> sum = ((v & low) + (v >>> 8) + bias) >>> 1;
            Vector128.Narrow(sum.GetLower(), sum.GetUpper()).CopyTo(d.Slice(x, 16));
        }
    }

    /// <summary>Averages 2x2 groups with a rounding bias alternating between 1 and 2.</summary>
    internal static void H2V2(ReadOnlySpan<byte> s0, ReadOnlySpan<byte> s1, Span<byte> d, int n)
    {
        Vector256<ushort> bias = Vector256.Create(0x00020001u).AsUInt16(), low = Vector256.Create((ushort)0xFF);
        for (int x = 0; x < n; x += 16)
        {
            Vector256<ushort> a = Vector256.Create(s0.Slice(x * 2, 32)).AsUInt16(), b = Vector256.Create(s1.Slice(x * 2, 32)).AsUInt16();
            Vector256<ushort> sum = ((a & low) + (a >>> 8) + (b & low) + (b >>> 8) + bias) >>> 2;
            Vector128.Narrow(sum.GetLower(), sum.GetUpper()).CopyTo(d.Slice(x, 16));
        }
    }

    /// <summary>int_downsample: any integral ratio.</summary>
    internal static void Box(ReadOnlySpan<byte> s, int stride, Span<byte> d, int n, int h, int v)
    {
        int count = h * v, half = count / 2;
        for (int x = 0; x < n; x++)
        {
            int sum = half;
            for (int j = 0; j < v; j++)
                foreach (byte p in s.Slice(j * stride + x * h, h)) sum += p;
            d[x] = (byte)(sum / count);
        }
    }
}
