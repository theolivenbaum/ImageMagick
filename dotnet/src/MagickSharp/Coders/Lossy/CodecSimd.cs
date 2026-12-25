using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// 128-bit-lane integer primitives that the cross-platform vector API lacks, with portable fallbacks. All of them work
/// on values, never on addresses.
/// </summary>
internal static class CodecSimd
{
    /// <summary>pmaddwd: a0*b0+a1*b1 per 32-bit element.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> MultiplyAddPairs(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyAddAdjacent(a, b);
        Vector256<int> ai = a.AsInt32(), bi = b.AsInt32();
        return ((ai << 16) >> 16) * ((bi << 16) >> 16) + (ai >> 16) * (bi >> 16);
    }

    /// <summary>pmulhw: high half of the 32-bit product.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> MultiplyHigh(Vector256<short> a, Vector256<short> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, b);
        Vector256<int> ai = a.AsInt32(), bi = b.AsInt32();
        Vector256<int> even = ((ai << 16) >> 16) * ((bi << 16) >> 16), odd = (ai >> 16) * (bi >> 16);
        return ((even >>> 16) | (odd & Vector256.Create(unchecked((int)0xFFFF0000)))).AsInt16();
    }

    /// <summary>pmulhuw.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<ushort> MultiplyHigh(Vector256<ushort> a, Vector256<ushort> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, b);
        Vector256<uint> ai = a.AsUInt32(), bi = b.AsUInt32(), low = Vector256.Create(0xFFFFu);
        Vector256<uint> even = (ai & low) * (bi & low), odd = (ai >>> 16) * (bi >>> 16);
        return ((even >>> 16) | (odd & ~low)).AsUInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> UnpackLow(Vector256<short> a, Vector256<short> b)
        => Avx2.IsSupported ? Avx2.UnpackLow(a, b)
            : Vector256.Create(ZipLow(a.GetLower(), b.GetLower()), ZipLow(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> UnpackHigh(Vector256<short> a, Vector256<short> b)
        => Avx2.IsSupported ? Avx2.UnpackHigh(a, b)
            : Vector256.Create(ZipHigh(a.GetLower(), b.GetLower()), ZipHigh(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> UnpackLow(Vector256<int> a, Vector256<int> b)
        => Avx2.IsSupported ? Avx2.UnpackLow(a, b)
            : Vector256.Create(ZipLow(a.GetLower(), b.GetLower()), ZipLow(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> UnpackHigh(Vector256<int> a, Vector256<int> b)
        => Avx2.IsSupported ? Avx2.UnpackHigh(a, b)
            : Vector256.Create(ZipHigh(a.GetLower(), b.GetLower()), ZipHigh(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> UnpackLow64(Vector256<int> a, Vector256<int> b)
        => (Avx2.IsSupported ? Avx2.UnpackLow(a.AsInt64(), b.AsInt64())
            : Vector256.Create(a.AsInt64().GetElement(0), b.AsInt64().GetElement(0), a.AsInt64().GetElement(2),
                b.AsInt64().GetElement(2))).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> UnpackHigh64(Vector256<int> a, Vector256<int> b)
        => (Avx2.IsSupported ? Avx2.UnpackHigh(a.AsInt64(), b.AsInt64())
            : Vector256.Create(a.AsInt64().GetElement(1), b.AsInt64().GetElement(1), a.AsInt64().GetElement(3),
                b.AsInt64().GetElement(3))).AsInt16();

    /// <summary>packssdw: saturate to 16 bits, lane by lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> PackSigned(Vector256<int> a, Vector256<int> b)
        => Avx2.IsSupported ? Avx2.PackSignedSaturate(a, b)
            : Vector256.Create(Vector128.NarrowWithSaturation(a.GetLower(), b.GetLower()),
                Vector128.NarrowWithSaturation(a.GetUpper(), b.GetUpper()));

    /// <summary>packsswb, lane by lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<sbyte> PackSigned(Vector256<short> a, Vector256<short> b)
        => Avx2.IsSupported ? Avx2.PackSignedSaturate(a, b)
            : Vector256.Create(Vector128.NarrowWithSaturation(a.GetLower(), b.GetLower()),
                Vector128.NarrowWithSaturation(a.GetUpper(), b.GetUpper()));

    /// <summary>16 signed values clamped to 0..255, in order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> ClampToBytes(Vector256<short> v)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper());
        v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)255));
        return Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ZipLow(Vector128<short> a, Vector128<short> b)
        => (Vector128.WidenLower(a.AsUInt16()) | (Vector128.WidenLower(b.AsUInt16()) << 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ZipHigh(Vector128<short> a, Vector128<short> b)
        => (Vector128.WidenUpper(a.AsUInt16()) | (Vector128.WidenUpper(b.AsUInt16()) << 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ZipLow(Vector128<int> a, Vector128<int> b)
        => (Vector128.WidenLower(a.AsUInt32()) | (Vector128.WidenLower(b.AsUInt32()) << 32)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ZipHigh(Vector128<int> a, Vector128<int> b)
        => (Vector128.WidenUpper(a.AsUInt32()) | (Vector128.WidenUpper(b.AsUInt32()) << 32)).AsInt32();

    /// <summary>Bytes to quanta: b * 257.</summary>
    internal static void BytesToQuanta(ReadOnlySpan<byte> source, Span<float> destination)
    {
        int n = source.Length, i = 0;
        destination = destination[..n];
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<float> scale = Vector512.Create(257f);
            for (; i <= n - 64; i += 64)
            {
                Vector512<byte> b = Vector512.Create(source.Slice(i, 64));
                (Vector512<ushort> lo, Vector512<ushort> hi) = Vector512.Widen(b);
                (Vector512<uint> a0, Vector512<uint> a1) = Vector512.Widen(lo);
                (Vector512<uint> a2, Vector512<uint> a3) = Vector512.Widen(hi);
                Span<float> d = destination.Slice(i, 64);
                (Vector512.ConvertToSingle(a0.AsInt32()) * scale).CopyTo(d);
                (Vector512.ConvertToSingle(a1.AsInt32()) * scale).CopyTo(d[16..]);
                (Vector512.ConvertToSingle(a2.AsInt32()) * scale).CopyTo(d[32..]);
                (Vector512.ConvertToSingle(a3.AsInt32()) * scale).CopyTo(d[48..]);
            }
        }
        if (Vector128.IsHardwareAccelerated)
        {
            Vector256<float> scale = Vector256.Create(257f);
            for (; i <= n - 16; i += 16)
            {
                Vector256<ushort> w = Vector256.WidenLower(Vector128.Create(source.Slice(i, 16)).ToVector256());
                Span<float> d = destination.Slice(i, 16);
                (Vector256.ConvertToSingle(Vector256.WidenLower(w).AsInt32()) * scale).CopyTo(d);
                (Vector256.ConvertToSingle(Vector256.WidenUpper(w).AsInt32()) * scale).CopyTo(d[8..]);
            }
        }
        for (; i < n; i++) destination[i] = source[i] * 257f;
    }

    internal static void Invert(Span<byte> bytes) => System.Numerics.Tensors.TensorPrimitives.OnesComplement<byte>(bytes, bytes);

    /// <summary>Quantum.ToByte over a span (ScaleQuantumToChar).</summary>
    internal static void QuantaToBytes(ReadOnlySpan<float> source, Span<byte> destination)
    {
        int n = source.Length, i = 0;
        destination = destination[..n];
        if (Vector512.IsHardwareAccelerated)
        {
            for (; i <= n - 64; i += 64)
            {
                ReadOnlySpan<float> s = source.Slice(i, 64);
                Vector512<short> lo = Vector512.Narrow(ToByteRange(Vector512.Create(s)), ToByteRange(Vector512.Create(s[16..])));
                Vector512<short> hi = Vector512.Narrow(ToByteRange(Vector512.Create(s[32..])), ToByteRange(Vector512.Create(s[48..])));
                Vector512.Narrow(lo.AsUInt16(), hi.AsUInt16()).CopyTo(destination.Slice(i, 64));
            }
        }
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= n - 16; i += 16)
            {
                ReadOnlySpan<float> s = source.Slice(i, 16);
                Vector256<short> v = Vector256.Narrow(ToByteRange(Vector256.Create(s)), ToByteRange(Vector256.Create(s[8..])));
                Vector128.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16()).CopyTo(destination.Slice(i, 16));
            }
        }
        for (; i < n; i++) destination[i] = Quantum.ToByte(source[i]);
    }

    /// <summary>ScaleQuantumToChar(QuantumRange - q), the form CMYK samples take in JPEG files.</summary>
    internal static void QuantaToInvertedBytes(ReadOnlySpan<float> source, Span<byte> destination)
    {
        const int block = 256;
        Span<float> t = stackalloc float[block];
        while (!source.IsEmpty)
        {
            int n = Math.Min(source.Length, block);
            System.Numerics.Tensors.TensorPrimitives.Subtract(Quantum.Range, source[..n], t);
            QuantaToBytes(t[..n], destination);
            source = source[n..];
            destination = destination[n..];
        }
    }

    /// <summary>Whether red, green and blue agree everywhere (IdentifyImageGray).</summary>
    internal static bool IsGray(Image image)
    {
        if (image.ColorChannels == 1) return true;
        if (image.ColorChannels != 3) return false;
        int step = image.Channels;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> p = image.Row(y);
            for (; p.Length >= step; p = p[step..])
                if (!(Math.Abs((double)p[0] - p[1]) < Quantum.Epsilon && Math.Abs((double)p[1] - p[2]) < Quantum.Epsilon)) return false;
        }
        return true;
    }

    // max(v, 0) with the operand order of maxps maps NaN to 0, as !(q > 0) does.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> ToByteRange(Vector512<float> v)
    {
        v = Vector512.ConditionalSelect(Vector512.GreaterThan(v, Vector512<float>.Zero), v, Vector512<float>.Zero);
        return Vector512.ConvertToInt32Native(Vector512.Min(v / 257f, Vector512.Create(255f)) + Vector512.Create(0.5f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ToByteRange(Vector256<float> v)
    {
        v = Vector256.ConditionalSelect(Vector256.GreaterThan(v, Vector256<float>.Zero), v, Vector256<float>.Zero);
        return Vector256.ConvertToInt32Native(Vector256.Min(v / 257f, Vector256.Create(255f)) + Vector256.Create(0.5f));
    }

    /// <summary>Interleaves three byte planes. Works on whole vectors, so all spans may need slack past the row end.</summary>
    internal static void Interleave3(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, Span<byte> destination, int n)
    {
        int i = 0;
        destination = destination[..(n * 3)];
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= n - 16; i += 16)
            {
                (Vector128<byte> o0, Vector128<byte> o1, Vector128<byte> o2) = Interleave3(
                    Vector128.Create(r.Slice(i, 16)), Vector128.Create(g.Slice(i, 16)), Vector128.Create(b.Slice(i, 16)));
                Span<byte> d = destination.Slice(i * 3, 48);
                o0.CopyTo(d);
                o1.CopyTo(d[16..]);
                o2.CopyTo(d[32..]);
            }
        }
        for (; i < n; i++)
        {
            destination[i * 3] = r[i];
            destination[i * 3 + 1] = g[i];
            destination[i * 3 + 2] = b[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (Vector128<byte>, Vector128<byte>, Vector128<byte>) Interleave3(Vector128<byte> r, Vector128<byte> g, Vector128<byte> b)
    {
        const byte z = 0x80;
        Vector128<byte> o0 = Vector128.Shuffle(r, Vector128.Create(0, z, z, 1, z, z, 2, z, z, 3, z, z, 4, z, z, 5))
            | Vector128.Shuffle(g, Vector128.Create(z, 0, z, z, 1, z, z, 2, z, z, 3, z, z, 4, z, z))
            | Vector128.Shuffle(b, Vector128.Create(z, z, 0, z, z, 1, z, z, 2, z, z, 3, z, z, 4, z));
        Vector128<byte> o1 = Vector128.Shuffle(r, Vector128.Create(z, z, 6, z, z, 7, z, z, 8, z, z, 9, z, z, 10, z))
            | Vector128.Shuffle(g, Vector128.Create(5, z, z, 6, z, z, 7, z, z, 8, z, z, 9, z, z, 10))
            | Vector128.Shuffle(b, Vector128.Create(z, 5, z, z, 6, z, z, 7, z, z, 8, z, z, 9, z, z));
        Vector128<byte> o2 = Vector128.Shuffle(r, Vector128.Create(z, 11, z, z, 12, z, z, 13, z, z, 14, z, z, 15, z, z))
            | Vector128.Shuffle(g, Vector128.Create(z, z, 11, z, z, 12, z, z, 13, z, z, 14, z, z, 15, z))
            | Vector128.Shuffle(b, Vector128.Create(10, z, z, 11, z, z, 12, z, z, 13, z, z, 14, z, z, 15));
        return (o0, o1, o2);
    }

    /// <summary>
    /// Rejects headers whose pixel count is far beyond what the file could describe, so that a few bytes cannot demand
    /// gigabytes. 64 megapixels are always accepted.
    /// </summary>
    internal static void CheckPixelCount(long width, long height, long dataLength, int bytesPerPixel)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size {width}x{height}");
        long pixels = checked(width * height);
        if (pixels > Array.MaxLength / Math.Max(bytesPerPixel, 4))
            throw new MagickException($"width or height exceeds limit {width}x{height}");
        if (pixels > 1L << 26 && pixels / 2048 > dataLength) throw new MagickException("insufficient image data in file");
    }
}
