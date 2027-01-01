using System.Buffers;
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Conversion between TIFF sample rows of any depth and quanta (MagickCore/quantum-import.c and quantum-export.c).</summary>
internal static class TiffSamples
{
    /// <summary>Decodes a row of samples. Depths that are not whole bytes are packed, first sample in the high bits.</summary>
    internal static void ToQuanta(ReadOnlySpan<byte> s, Span<float> d, int bits, bool real, bool big)
    {
        s = s[..(int)(((long)d.Length * bits + 7) / 8)];
        switch (bits)
        {
            case 8: CodecSimd.BytesToQuanta(s, d); return;
            case 16 when real: SampleConversion.FromHalf(s, d, big); return;
            case 16: SampleConversion.FromUInt16(s, d, big); return;
            case 32 when real:
                SampleConversion.FromSingle(s, d, big);
                // Out of range values saturate for this depth and for 24 bits.
                TensorPrimitives.Clamp<float>(d, -float.MaxValue, float.MaxValue, d);
                return;
            case 32: SampleConversion.FromUInt32(s, d, big); return;
            case 24 when real:
                for (int i = 0; i < d.Length; i++, s = s[3..])
                    d[i] = Quantum.FromDouble(65535.0 * Single24(big ? s[0] << 16 | s[1] << 8 | s[2] : s[2] << 16 | s[1] << 8 | s[0]));
                TensorPrimitives.Clamp<float>(d, -float.MaxValue, float.MaxValue, d);
                return;
            case 24:
                // ImageMagick reads the most significant byte first after libtiff has made the samples little-endian.
                for (int i = 0; i < d.Length; i++, s = s[3..])
                    d[i] = SampleConversion.FromLevel((uint)(big ? s[2] << 16 | s[1] << 8 | s[0] : s[0] << 16 | s[1] << 8 | s[2]), 0xFFFFFF);
                return;
            case 64:
                for (int i = 0; i < d.Length; i++, s = s[8..])
                    d[i] = Quantum.FromDouble(65535.0 * (big ? BinaryPrimitives.ReadDoubleBigEndian(s) : BinaryPrimitives.ReadDoubleLittleEndian(s)));
                return;
            case 1: FromBits(s, d); return;
            case 2:
                for (int i = 0; i < d.Length; i++) d[i] = (s[i >> 2] >> (6 - 2 * (i & 3)) & 3) * 21845f;
                return;
            case 4:
            {
                int i = 0;
                for (; i + 2 <= d.Length; i += 2)
                {
                    int b = s[i >> 1];
                    d[i] = (b >> 4) * 4369f;
                    d[i + 1] = (b & 15) * 4369f;
                }
                if (i < d.Length) d[i] = (s[i >> 1] >> 4) * 4369f;
                return;
            }
            default:
            {
                ulong acc = 0;
                int have = 0, p = 0;
                uint max = (uint)((1UL << bits) - 1);
                for (int i = 0; i < d.Length; i++)
                {
                    while (have < bits) { acc = acc << 8 | s[p++]; have += 8; }
                    have -= bits;
                    d[i] = SampleConversion.FromLevel((uint)(acc >> have) & max, max);
                }
                return;
            }
        }
    }

    private static void FromBits(ReadOnlySpan<byte> s, Span<float> d)
    {
        int i = 0;
        Vector256<int> mask = Vector256.Create(128, 64, 32, 16, 8, 4, 2, 1);
        Vector256<float> white = Vector256.Create(Quantum.Range);
        for (; i + 8 <= d.Length; i += 8)
        {
            Vector256<int> clear = Vector256.Equals(Vector256.Create((int)s[i >> 3]) & mask, Vector256<int>.Zero);
            Vector256.AndNot(white, clear.AsSingle()).CopyTo(d[i..]);
        }
        for (; i < d.Length; i++) d[i] = (s[i >> 3] >> (7 - (i & 7)) & 1) * Quantum.Range;
    }

    private static float Single24(int v)
    {
        uint sign = (uint)(v & 0x800000) << 8, exponent = (uint)(v >> 16) & 0x7F, significand = (uint)v & 0xFFFF;
        if (exponent == 0)
        {
            if (significand != 0)
            {
                exponent = 65;
                while ((significand & 0x10000) == 0) { significand <<= 1; exponent--; }
                significand &= 0xFFFF;
            }
        }
        else exponent = exponent == 127 ? 255 : exponent + 64;
        return BitConverter.UInt32BitsToSingle(sign | exponent << 23 | significand << 7);
    }

    /// <summary>Encodes a row of samples; the reverse of <see cref="ToQuanta"/>.</summary>
    internal static void FromQuanta(ReadOnlySpan<float> s, Span<byte> d, int bits, bool real, bool big)
    {
        switch (bits)
        {
            case 8: CodecSimd.QuantaToBytes(s, d); return;
            case 16 when real: SampleConversion.ToHalf(s, d, big); return;
            case 16: SampleConversion.ToUInt16(s, d, big); return;
            case 32 when real: SampleConversion.ToSingle(s, d, big, 1.0 / 65535.0); return;
            case 32: SampleConversion.ToUInt32(s, d, big); return;
            case 24 when real:
                foreach (float q in s)
                {
                    int v = Bits24((float)(q * (1.0 / 65535.0)));
                    if (big) (d[0], d[1], d[2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
                    else (d[0], d[1], d[2]) = ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
                    d = d[3..];
                }
                return;
            case 24:
                foreach (float q in s)
                {
                    uint v = SampleConversion.ToLevel(q, 0xFFFFFFu);
                    if (big) (d[0], d[1], d[2]) = ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
                    else (d[0], d[1], d[2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
                    d = d[3..];
                }
                return;
            case 64:
                foreach (float q in s)
                {
                    if (big) BinaryPrimitives.WriteDoubleBigEndian(d, q * (1.0 / 65535.0)); else BinaryPrimitives.WriteDoubleLittleEndian(d, q * (1.0 / 65535.0));
                    d = d[8..];
                }
                return;
            default:
            {
                ulong acc = 0;
                int have = 0, p = 0;
                uint max = (uint)((1UL << bits) - 1);
                foreach (float q in s)
                {
                    acc = acc << bits | SampleConversion.ToLevel(q, max);
                    have += bits;
                    while (have >= 8) { have -= 8; d[p++] = (byte)(acc >> have); }
                }
                if (have > 0) d[p] = (byte)(acc << (8 - have));
                return;
            }
        }
    }

    /// <summary>One sign bit, seven exponent bits (bias 63) and sixteen fraction bits, rounded to even.</summary>
    private static int Bits24(float value)
    {
        uint u = BitConverter.SingleToUInt32Bits(value), sign = u >> 8 & 0x800000, exponent = u >> 23 & 0xFF, significand = u & 0x7FFFFF, v = 0;
        if (exponent == 255)
        {
            v = 0x7F0000 | significand >> 7;
            if (significand != 0 && (v & 0xFFFF) == 0) v |= 1;
        }
        else if (exponent <= 64)
        {
            if (exponent >= 48)
            {
                significand |= 0x800000;
                int shift = 72 - (int)exponent;
                v = significand + (1u << shift - 1) - 1 + (significand >> shift & 1) >> shift;
            }
        }
        else
        {
            exponent -= 64;
            significand = significand + 0x3F + (significand >> 7 & 1) >> 7;
            if (significand == 0x10000) { significand = 0; exponent++; }
            v = exponent >= 127 ? 0x7F0000 : exponent << 16 | significand;
        }
        return (int)(v | sign);
    }

    /// <summary>Divides the colour samples by alpha; transparent pixels follow MagickSafeReciprocal.</summary>
    internal static void Disassociate(Span<float> row, int channels)
    {
        int colors = channels - 1;
        for (int i = 0; i + colors < row.Length; i += channels)
        {
            float alpha = row[i + colors];
            if (alpha == Quantum.Opaque) continue;
            double gamma = Quantum.SafeReciprocal(Quantum.Scale * alpha);
            for (int c = 0; c < colors; c++) row[i + c] = Quantum.FromDouble(gamma * row[i + c]);
        }
    }

    internal static void Associate(Span<float> row, int channels)
    {
        int colors = channels - 1;
        for (int i = 0; i + colors < row.Length; i += channels)
        {
            double alpha = Quantum.Scale * row[i + colors];
            if (alpha == 1.0) continue;
            for (int c = 0; c < colors; c++) row[i + c] = Quantum.FromDouble(alpha * row[i + c]);
        }
    }
}
