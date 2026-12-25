using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Row kernels of jdsample.c (triangle-filter upsampling) and jdcolor.c.</summary>
internal static class JpegUpsampler
{
    /// <summary>
    /// Writes 2*width samples: even (s[i]*3+s[i-1]+even)>>shift, odd (s[i]*3+s[i+1]+odd)>>shift, edges replicated.
    /// <paramref name="sums"/> holds the samples from index 1 and needs 2+slack extra entries.
    /// </summary>
    private static void Triangle(Span<ushort> sums, int width, Span<byte> destination, int even, int odd, int shift)
    {
        sums[0] = sums[1];
        sums[width + 1] = sums[width];
        int i = 0;
        destination = destination[..(width * 2)];
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ushort> e = Vector256.Create((ushort)even), o = Vector256.Create((ushort)odd);
            for (; i <= width - 16; i += 16)
            {
                ReadOnlySpan<ushort> s = sums.Slice(i, 18);
                Vector256<ushort> c = Vector256.Create(s[1..]);
                c += c + c;
                Vector256<ushort> l = (c + Vector256.Create(s) + e) >>> shift, r = (c + Vector256.Create(s[2..]) + o) >>> shift;
                (l | (r << 8)).AsByte().CopyTo(destination.Slice(i * 2, 32));
            }
        }
        for (; i < width; i++)
        {
            int c = sums[i + 1] * 3;
            destination[2 * i] = (byte)((c + sums[i] + even) >> shift);
            destination[2 * i + 1] = (byte)((c + sums[i + 2] + odd) >> shift);
        }
    }

    internal static void H2V1(ReadOnlySpan<byte> source, int width, Span<byte> destination, Span<ushort> sums)
    {
        Widen(source[..width], sums.Slice(1, width));
        Triangle(sums, width, destination, 1, 2, 2);
    }

    internal static void H2V2(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, int width, Span<byte> destination, Span<ushort> sums)
    {
        near = near[..width];
        far = far[..width];
        Span<ushort> s = sums.Slice(1, width);
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= width - 16; i += 16)
            {
                Vector256<ushort> n = Vector256.WidenLower(Vector128.Create(near.Slice(i, 16)).ToVector256());
                Vector256<ushort> f = Vector256.WidenLower(Vector128.Create(far.Slice(i, 16)).ToVector256());
                (n + n + n + f).CopyTo(s.Slice(i, 16));
            }
        for (; i < width; i++) s[i] = (ushort)(near[i] * 3 + far[i]);
        Triangle(sums, width, destination, 8, 7, 4);
    }

    internal static void H1V2(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, int width, Span<byte> destination, int bias)
    {
        near = near[..width];
        far = far[..width];
        destination = destination[..width];
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= width - 16; i += 16)
            {
                Vector256<ushort> n = Vector256.WidenLower(Vector128.Create(near.Slice(i, 16)).ToVector256());
                Vector256<ushort> f = Vector256.WidenLower(Vector128.Create(far.Slice(i, 16)).ToVector256());
                Vector256<ushort> r = (n + n + n + f + Vector256.Create((ushort)bias)) >>> 2;
                Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(destination.Slice(i, 16));
            }
        for (; i < width; i++) destination[i] = (byte)((near[i] * 3 + far[i] + bias) >> 2);
    }

    /// <summary>Sample replication for the ratios without a triangle filter.</summary>
    internal static void Box(ReadOnlySpan<byte> source, int factor, Span<byte> destination, int width)
    {
        if (factor == 1) { source[..width].CopyTo(destination); return; }
        for (int i = 0, x = 0; x < width; i++)
            for (int k = 0; k < factor && x < width; k++) destination[x++] = source[i];
    }

    private static void Widen(ReadOnlySpan<byte> s, Span<ushort> d)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= s.Length - 16; i += 16)
                Vector256.WidenLower(Vector128.Create(s.Slice(i, 16)).ToVector256()).CopyTo(d.Slice(i, 16));
        for (; i < s.Length; i++) d[i] = s[i];
    }

    /// <summary>YCbCr to interleaved RGB.</summary>
    internal static void YccToRgb(ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, Span<byte> rgb, int width)
    {
        int i = 0;
        rgb = rgb[..(width * 3)];
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= width - 16; i += 16)
            {
                YccToRgb(Vector128.Create(y.Slice(i, 16)), Vector128.Create(cb.Slice(i, 16)), Vector128.Create(cr.Slice(i, 16)),
                    out Vector128<byte> r, out Vector128<byte> g, out Vector128<byte> b);
                (r, g, b) = CodecSimd.Interleave3(r, g, b);
                Span<byte> d = rgb.Slice(i * 3, 48);
                r.CopyTo(d);
                g.CopyTo(d[16..]);
                b.CopyTo(d[32..]);
            }
        }
        for (; i < width; i++)
        {
            (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = YccToRgb(y[i], cb[i], cr[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte R, byte G, byte B) YccToRgb(int y, int cb, int cr)
    {
        const int half = 1 << 15;
        cb -= 128;
        cr -= 128;
        return ((byte)Math.Clamp(y + ((91881 * cr + half) >> 16), 0, 255),
            (byte)Math.Clamp(y + ((-22554 * cb - 46802 * cr + half) >> 16), 0, 255),
            (byte)Math.Clamp(y + ((116130 * cb + half) >> 16), 0, 255));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void YccToRgb(Vector128<byte> yy, Vector128<byte> cbb, Vector128<byte> crr,
        out Vector128<byte> r, out Vector128<byte> g, out Vector128<byte> b)
    {
        Vector256<short> center = Vector256.Create((short)128), one = Vector256<short>.One;
        Vector256<short> y = Vector256.WidenLower(yy.ToVector256()).AsInt16();
        Vector256<short> cb = Vector256.WidenLower(cbb.ToVector256()).AsInt16() - center;
        Vector256<short> cr = Vector256.WidenLower(crr.ToVector256()).AsInt16() - center;
        // 1.402 = 1 + 0.402; 1.772 = 2 - 0.228; the green sum needs 32 bits.
        Vector256<short> ry = ((CodecSimd.MultiplyHigh(cr + cr, Vector256.Create((short)26345)) + one) >> 1) + cr;
        Vector256<short> by = ((CodecSimd.MultiplyHigh(cb + cb, Vector256.Create((short)-14942)) + one) >> 1) + cb + cb;
        Vector256<short> factors = Vector256.Create((-22554 & 0xFFFF) | ((65536 - 46802) << 16)).AsInt16();
        Vector256<int> half = Vector256.Create(1 << 15);
        Vector256<int> lo = (CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(cb, cr), factors) + half) >> 16;
        Vector256<int> hi = (CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(cb, cr), factors) + half) >> 16;
        Vector256<short> gy = CodecSimd.PackSigned(lo, hi) - cr;
        r = CodecSimd.ClampToBytes(y + ry);
        g = CodecSimd.ClampToBytes(y + gy);
        b = CodecSimd.ClampToBytes(y + by);
    }
}
