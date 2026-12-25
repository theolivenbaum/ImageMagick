using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Colour conversion between RGB and the YUV of WebP (BT.601, limited range); port of dsp/yuv.h.</summary>
internal static class Vp8Color
{
    /// <summary>Converts a row of full resolution YUV to RGB, or to RGBA if there is an alpha row.</summary>
    internal static void ToRgb(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, ReadOnlySpan<byte> alpha, Span<byte> target)
    {
        int x = 0, channels = alpha.IsEmpty ? 3 : 4;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; x <= y.Length - 16; x += 16)
            {
                Vector256<ushort> luma = CodecSimd.MultiplyHigh(Load(y, x), Vector256.Create((ushort)19077));
                Vector256<ushort> us = Load(u, x), vs = Load(v, x);
                Vector256<short> r = (luma + CodecSimd.MultiplyHigh(vs, Vector256.Create((ushort)26149))).AsInt16() - Vector256.Create((short)14234) >> 6;
                Vector256<short> g = (luma - CodecSimd.MultiplyHigh(us, Vector256.Create((ushort)6419))
                    - CodecSimd.MultiplyHigh(vs, Vector256.Create((ushort)13320))).AsInt16() + Vector256.Create((short)8708) >> 6;
                Vector256<ushort> b = Vector256.SubtractSaturate(luma + CodecSimd.MultiplyHigh(us, Vector256.Create((ushort)33050)),
                    Vector256.Create((ushort)17685)) >>> 6;
                Vector128<byte> rs = CodecSimd.ClampToBytes(r), gs = CodecSimd.ClampToBytes(g), bs = CodecSimd.ClampToBytes(b.AsInt16());
                Span<byte> t = target.Slice(x * channels, 16 * channels);
                if (channels == 3)
                {
                    (rs, gs, bs) = CodecSimd.Interleave3(rs, gs, bs);
                    rs.CopyTo(t);
                    gs.CopyTo(t.Slice(16, 16));
                    bs.CopyTo(t.Slice(32, 16));
                }
                else
                {
                    Vector128<byte> a = Vector128.Create(alpha.Slice(x, 16));
                    Vector256<ushort> rg = Widen(rs) | Widen(gs) << 8, ba = Widen(bs) | Widen(a) << 8;
                    (Vector256.WidenLower(rg) | Vector256.WidenLower(ba) << 16).AsByte().CopyTo(t);
                    (Vector256.WidenUpper(rg) | Vector256.WidenUpper(ba) << 16).AsByte().CopyTo(t.Slice(32, 32));
                }
            }
        }
        for (; x < y.Length; x++)
        {
            int luma = y[x] * 19077 >> 8, at = x * channels;
            target[at] = Clip(luma + (v[x] * 26149 >> 8) - 14234);
            target[at + 1] = Clip(luma - (u[x] * 6419 >> 8) - (v[x] * 13320 >> 8) + 8708);
            target[at + 2] = Clip(luma + (u[x] * 33050 >> 8) - 17685);
            if (channels == 4) target[at + 3] = alpha[x];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Load(ReadOnlySpan<byte> s, int x) => Widen(Vector128.Create(s.Slice(x, 16))) << 8;

        static byte Clip(int v) => (byte)Math.Clamp(v >> 6, 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Widen(Vector128<byte> v) => Vector256.WidenLower(v.ToVector256());
}
