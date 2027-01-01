using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp;

/// <summary>Channel order of packed samples.</summary>
public enum SampleLayout { Gray, GrayAlpha, Rgb, Rgba, Bgr, Bgra, Cmyk, Cmyka }

/// <summary>Encoding of one packed sample. Integers scale 0..max to 0..QuantumRange; floats scale 0..1.</summary>
public enum SampleFormat { UInt8, UInt16BigEndian, UInt16LittleEndian }

/// <summary>
/// Vectorised conversion between quantum floats and packed samples, bit-exact with MagickCore's ScaleQuantumTo* and
/// Scale*ToQuantum. The To*/From* kernels work on contiguous samples whatever the channel count; PackRow/UnpackRow
/// also translate between an image's channel layout and the packed one.
/// </summary>
public static class SampleConversion
{
    /// <summary>ScaleQuantumToChar for every sample.</summary>
    public static void ToBytes(ReadOnlySpan<float> source, Span<byte> target)
    {
        target = target[..source.Length];
        int n = Vector<float>.Count;
        while (source.Length >= 4 * n)
        {
            Vector<ushort> a = Vector.Narrow(Round8(new Vector<float>(source)), Round8(new Vector<float>(source[n..])));
            Vector<ushort> b = Vector.Narrow(Round8(new Vector<float>(source[(2 * n)..])), Round8(new Vector<float>(source[(3 * n)..])));
            Vector.Narrow(a, b).CopyTo(target);
            source = source[(4 * n)..];
            target = target[(4 * n)..];
        }
        for (int i = 0; i < source.Length; i++) target[i] = Quantum.ToByte(source[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Round8(Vector<float> v)
        => Vector.AsVectorUInt32(Vector.ConvertToInt32Native(Vector.MinNative(
            Vector.MaxNative(v, Vector<float>.Zero) / new Vector<float>(257f), new Vector<float>(255f)) + new Vector<float>(0.5f)));

    /// <summary>Whether all samples are whole numbers in 0..QuantumRange, that is, exact as 16-bit integers.</summary>
    public static bool AreIntegers(ReadOnlySpan<float> source)
    {
        int n = Vector<float>.Count;
        Vector<float> range = new(Quantum.Range);
        while (source.Length >= n)
        {
            Vector<float> v = new(source);
            if (!Vector.EqualsAll(v, Vector.Truncate(Vector.Min(Vector.Max(v, Vector<float>.Zero), range)))) return false;
            source = source[n..];
        }
        foreach (float v in source) if (!(v >= 0 && v <= Quantum.Range && v == MathF.Truncate(v))) return false;
        return true;
    }

    /// <summary>ScaleCharToQuantum for every sample.</summary>
    public static void FromBytes(ReadOnlySpan<byte> source, Span<float> target)
    {
        target = target[..source.Length];
        int n = Vector<float>.Count;
        while (source.Length >= 4 * n)
        {
            Vector.Widen(new Vector<byte>(source), out Vector<ushort> lo, out Vector<ushort> hi);
            Vector.Widen(lo * 257, out Vector<uint> a, out Vector<uint> b);
            Vector.Widen(hi * 257, out Vector<uint> c, out Vector<uint> d);
            Vector.ConvertToSingle(Vector.AsVectorInt32(a)).CopyTo(target);
            Vector.ConvertToSingle(Vector.AsVectorInt32(b)).CopyTo(target[n..]);
            Vector.ConvertToSingle(Vector.AsVectorInt32(c)).CopyTo(target[(2 * n)..]);
            Vector.ConvertToSingle(Vector.AsVectorInt32(d)).CopyTo(target[(3 * n)..]);
            source = source[(4 * n)..];
            target = target[(4 * n)..];
        }
        for (int i = 0; i < source.Length; i++) target[i] = source[i] * 257f;
    }

    /// <summary>ScaleQuantumToShort for every sample, in host order.</summary>
    public static void ToUInt16(ReadOnlySpan<float> source, Span<ushort> target)
    {
        target = target[..source.Length];
        int n = Vector<float>.Count;
        while (source.Length >= 2 * n)
        {
            Vector.Narrow(Round16(new Vector<float>(source)), Round16(new Vector<float>(source[n..]))).CopyTo(target);
            source = source[(2 * n)..];
            target = target[(2 * n)..];
        }
        for (int i = 0; i < source.Length; i++) target[i] = Quantum.ToUInt16(source[i]);
    }

    /// <summary>ScaleQuantumToShort for every sample, two bytes each.</summary>
    public static void ToUInt16(ReadOnlySpan<float> source, Span<byte> target, bool bigEndian)
    {
        target = target[..(source.Length * 2)];
        bool swap = bigEndian == BitConverter.IsLittleEndian;
        int n = Vector<float>.Count;
        while (source.Length >= 2 * n)
        {
            Vector<ushort> v = Vector.Narrow(Round16(new Vector<float>(source)), Round16(new Vector<float>(source[n..])));
            Vector.AsVectorByte(swap ? Swap(v) : v).CopyTo(target);
            source = source[(2 * n)..];
            target = target[(4 * n)..];
        }
        for (; source.Length > 0; source = source[1..], target = target[2..])
        {
            ushort v = Quantum.ToUInt16(source[0]);
            BinaryPrimitives.WriteUInt16LittleEndian(target, bigEndian ? BinaryPrimitives.ReverseEndianness(v) : v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Round16(Vector<float> v)
        => Vector.AsVectorUInt32(Vector.ConvertToInt32Native(Vector.MinNative(
            Vector.MaxNative(v, Vector<float>.Zero) + new Vector<float>(0.5f), new Vector<float>(65535f))));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<ushort> Swap(Vector<ushort> v) => (v << 8) | (v >>> 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Swap(Vector<uint> v)
        => (v << 24) | (v >>> 24) | ((v & new Vector<uint>(0xff00)) << 8) | ((v >>> 8) & new Vector<uint>(0xff00));

    /// <summary>Host-order 16-bit samples to quanta (exact).</summary>
    public static void FromUInt16(ReadOnlySpan<ushort> source, Span<float> target)
    {
        target = target[..source.Length];
        int n = Vector<float>.Count;
        while (source.Length >= 2 * n)
        {
            Vector.Widen(new Vector<ushort>(source), out Vector<uint> a, out Vector<uint> b);
            Vector.ConvertToSingle(Vector.AsVectorInt32(a)).CopyTo(target);
            Vector.ConvertToSingle(Vector.AsVectorInt32(b)).CopyTo(target[n..]);
            source = source[(2 * n)..];
            target = target[(2 * n)..];
        }
        for (int i = 0; i < source.Length; i++) target[i] = source[i];
    }

    /// <summary>ScaleShortToQuantum for every two-byte sample.</summary>
    public static void FromUInt16(ReadOnlySpan<byte> source, Span<float> target, bool bigEndian)
    {
        target = target[..(source.Length / 2)];
        bool swap = bigEndian == BitConverter.IsLittleEndian;
        int n = Vector<float>.Count;
        while (source.Length >= 4 * n)
        {
            Vector<ushort> v = Vector.AsVectorUInt16(new Vector<byte>(source));
            if (swap) v = Swap(v);
            Vector.Widen(v, out Vector<uint> a, out Vector<uint> b);
            Vector.ConvertToSingle(Vector.AsVectorInt32(a)).CopyTo(target);
            Vector.ConvertToSingle(Vector.AsVectorInt32(b)).CopyTo(target[n..]);
            source = source[(4 * n)..];
            target = target[(2 * n)..];
        }
        for (; source.Length >= 2; source = source[2..], target = target[1..])
            target[0] = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(source) : BinaryPrimitives.ReadUInt16LittleEndian(source);
    }

    /// <summary>ScaleQuantumToLong for every sample.</summary>
    public static void ToUInt32(ReadOnlySpan<float> source, Span<byte> target, bool bigEndian)
    {
        for (; source.Length > 0; source = source[1..], target = target[4..])
        {
            float q = source[0];
            double d = 65537.0 * q;
            uint v = !(q > 0f) ? 0 : d >= uint.MaxValue ? uint.MaxValue : (uint)(d + 0.5);
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(target, v);
            else BinaryPrimitives.WriteUInt32LittleEndian(target, v);
        }
    }

    /// <summary>ScaleLongToQuantum for every four-byte sample.</summary>
    public static void FromUInt32(ReadOnlySpan<byte> source, Span<float> target, bool bigEndian)
    {
        for (; source.Length >= 4; source = source[4..], target = target[1..])
            target[0] = (float)((bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(source) : BinaryPrimitives.ReadUInt32LittleEndian(source)) / 65537.0);
    }

    /// <summary>
    /// Quanta to IEEE single samples: value * <paramref name="scale"/> in double precision, as PopQuantumFloatPixel does.
    /// </summary>
    public static void ToSingle(ReadOnlySpan<float> source, Span<byte> target, bool bigEndian, double scale = Quantum.Scale)
    {
        target = target[..(source.Length * 4)];
        bool swap = bigEndian == BitConverter.IsLittleEndian;
        int n = Vector<float>.Count;
        Vector<double> k = new(scale);
        while (source.Length >= n)
        {
            Vector.Widen(new Vector<float>(source), out Vector<double> a, out Vector<double> b);
            Vector<uint> v = Vector.AsVectorUInt32(Vector.Narrow(a * k, b * k));
            Vector.AsVectorByte(swap ? Swap(v) : v).CopyTo(target);
            source = source[n..];
            target = target[(4 * n)..];
        }
        for (; source.Length > 0; source = source[1..], target = target[4..])
        {
            float v = (float)(source[0] * scale);
            if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(target, v); else BinaryPrimitives.WriteSingleLittleEndian(target, v);
        }
    }

    /// <summary>IEEE single samples to quanta: value * <paramref name="scale"/> in double precision; NaN becomes 0.</summary>
    public static void FromSingle(ReadOnlySpan<byte> source, Span<float> target, bool bigEndian = false, double scale = Quantum.Range)
    {
        target = target[..(source.Length / 4)];
        bool swap = bigEndian == BitConverter.IsLittleEndian;
        int n = Vector<float>.Count;
        Vector<double> k = new(scale);
        while (target.Length >= n)
        {
            Vector<uint> u = Vector.AsVectorUInt32(new Vector<byte>(source));
            Vector.Widen(Vector.AsVectorSingle(swap ? Swap(u) : u), out Vector<double> a, out Vector<double> b);
            // ScaleFloatPixel() clamps to what a float can hold.
            Vector<float> v = Vector.Narrow(a * k, b * k), c = Vector.Min(Vector.Max(v, new(-float.MaxValue)), new(float.MaxValue));
            Vector.ConditionalSelect(Vector.Equals(v, v), c, Vector<float>.Zero).CopyTo(target);
            source = source[(4 * n)..];
            target = target[n..];
        }
        for (; target.Length > 0; source = source[4..], target = target[1..])
            target[0] = Math.Clamp(Quantum.FromDouble((bigEndian ? BinaryPrimitives.ReadSingleBigEndian(source) : BinaryPrimitives.ReadSingleLittleEndian(source)) * scale), -float.MaxValue, float.MaxValue);
    }

    /// <summary>Quanta to IEEE half samples (1.0 is QuantumRange).</summary>
    public static void ToHalf(ReadOnlySpan<float> source, Span<byte> target, bool bigEndian = false)
    {
        if (Vector512.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Vector512<double> scale = Vector512.Create(Quantum.Scale);
            while (source.Length >= 32 && target.Length >= 64)
            {
                Vector512<float> a = Vector512.Create(source), b = Vector512.Create(source[16..]);
                Vector512<ushort> h = Vector512.Narrow(
                    HalfBits(Vector512.Narrow(Vector512.WidenLower(a) * scale, Vector512.WidenUpper(a) * scale)),
                    HalfBits(Vector512.Narrow(Vector512.WidenLower(b) * scale, Vector512.WidenUpper(b) * scale)));
                if (bigEndian) h = h << 8 | h >>> 8;
                h.AsByte().CopyTo(target);
                source = source[32..];
                target = target[64..];
            }
        }
        for (int i = 0; i < source.Length; i++)
        {
            Half h = (Half)(float)(Quantum.Scale * source[i]);
            if (bigEndian) BinaryPrimitives.WriteHalfBigEndian(target[(2 * i)..], h);
            else BinaryPrimitives.WriteHalfLittleEndian(target[(2 * i)..], h);
        }
    }

    /// <summary>The bits of the nearest halves, ties to even.</summary>
    private static Vector512<uint> HalfBits(Vector512<float> v)
    {
        Vector512<uint> u = v.AsUInt32(), sign = u & Vector512.Create(0x80000000u), magnitude = u ^ sign;
        // Values below the smallest normal half: adding 0.5 puts their bits into place, rounded.
        Vector512<uint> small = (magnitude.AsSingle() + Vector512.Create(0.5f)).AsUInt32() - Vector512.Create(0x3f000000u);
        Vector512<uint> normal = magnitude - Vector512.Create(112u << 23) + Vector512.Create(0xfffu) + (magnitude >>> 13 & Vector512<uint>.One) >>> 13;
        Vector512<uint> special = Vector512.ConditionalSelect(Vector512.GreaterThan(magnitude, Vector512.Create(0x7f800000u)), Vector512.Create(0x7e00u), Vector512.Create(0x7c00u));
        Vector512<uint> h = Vector512.ConditionalSelect(Vector512.LessThan(magnitude, Vector512.Create(113u << 23)), small, normal);
        return Vector512.ConditionalSelect(Vector512.GreaterThanOrEqual(magnitude, Vector512.Create(143u << 23)), special, h) | sign >>> 16;
    }

    /// <summary>IEEE half samples to quanta; NaN becomes 0.</summary>
    public static void FromHalf(ReadOnlySpan<byte> source, Span<float> target, bool bigEndian = false)
    {
        if (Vector512.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            while (target.Length >= 32 && source.Length >= 64)
            {
                Vector512<ushort> h = Vector512.Create(source).AsUInt16();
                if (bigEndian) h = h << 8 | h >>> 8;
                Value(Vector512.WidenLower(h)).CopyTo(target);
                Value(Vector512.WidenUpper(h)).CopyTo(target[16..]);
                source = source[64..];
                target = target[32..];
            }
        for (int i = 0; i < target.Length; i++)
        {
            Half h = bigEndian ? BinaryPrimitives.ReadHalfBigEndian(source[(2 * i)..]) : BinaryPrimitives.ReadHalfLittleEndian(source[(2 * i)..]);
            target[i] = Half.IsNaN(h) ? 0 : (float)h * Quantum.Range;
        }

        static Vector512<float> Value(Vector512<uint> h)
        {
            Vector512<uint> magnitude = (h & Vector512.Create(0x7fffu)) << 13, exponent = magnitude & Vector512.Create(0x7c00u << 13);
            Vector512<uint> normal = magnitude + Vector512.Create(112u << 23), special = normal + Vector512.Create(112u << 23);
            // Denormals: a normal number of the smallest exponent less its implied bit.
            Vector512<float> small = (normal + Vector512.Create(1u << 23)).AsSingle() - Vector512.Create(113u << 23).AsSingle();
            Vector512<uint> v = Vector512.ConditionalSelect(Vector512.Equals(exponent, Vector512<uint>.Zero), small.AsUInt32(), normal);
            v = Vector512.ConditionalSelect(Vector512.Equals(exponent, Vector512.Create(0x7c00u << 13)), special, v);
            Vector512<float> value = (v | (h & Vector512.Create(0x8000u)) << 16).AsSingle() * Quantum.Range;
            return Vector512.ConditionalSelect(Vector512.Equals(value, value), value, Vector512<float>.Zero);
        }
    }

    /// <summary>ScaleQuantumToAny: rounds to integers 0..<paramref name="max"/> (at most 255).</summary>
    public static void ToLevels(ReadOnlySpan<float> source, Span<byte> target, int max)
    {
        for (int i = 0; i < source.Length; i++) target[i] = (byte)ToLevel(source[i], max);
    }

    /// <summary>ScaleQuantumToAny.</summary>
    public static uint ToLevel(float q, uint max)
    {
        if (!(q > 0f)) return 0;
        if (q >= Quantum.Range) return max;
        double v = (double)max * q / Quantum.Range + 0.5;
        return v >= max ? max : (uint)v;
    }

    /// <summary>ScaleQuantumToAny.</summary>
    public static int ToLevel(float q, int max) => (int)ToLevel(q, (uint)max);

    /// <summary>ScaleAnyToQuantum: an integer 0..<paramref name="max"/> to a quantum; larger values saturate.</summary>
    public static float FromLevel(uint value, uint max)
        => value > max ? Quantum.Range : (float)((double)Quantum.Range * (value * Quantum.SafeReciprocal(max)));

    /// <summary>GetPixelLuma for RGB samples with <paramref name="stride"/> floats per pixel.</summary>
    public static void ToLuma(ReadOnlySpan<float> source, Span<float> target, int stride)
    {
        for (int x = 0, i = 0; x < target.Length; x++, i += stride)
        {
            ReadOnlySpan<float> p = source.Slice(i, 3);
            float r = p[0], g = p[1], b = p[2];
            target[x] = r == g && g == b ? r : (float)(0.212656 * r + 0.715158 * g + 0.072186 * b);
        }
    }

    public static int ChannelCount(SampleLayout layout) => layout switch
    {
        SampleLayout.Gray => 1,
        SampleLayout.GrayAlpha => 2,
        SampleLayout.Rgb or SampleLayout.Bgr => 3,
        SampleLayout.Cmyka => 5,
        _ => 4,
    };

    /// <summary>The packed layout that matches an image's own channel order.</summary>
    public static SampleLayout LayoutOf(Image image) => (image.ColorChannels, image.HasAlpha) switch
    {
        (1, false) => SampleLayout.Gray,
        (1, true) => SampleLayout.GrayAlpha,
        (3, false) => SampleLayout.Rgb,
        (3, true) => SampleLayout.Rgba,
        (_, false) => SampleLayout.Cmyk,
        _ => SampleLayout.Cmyka,
    };

    public static int BytesPerSample(SampleFormat format) => format == SampleFormat.UInt8 ? 1 : 2;

    /// <summary>Bytes in a packed row.</summary>
    public static int RowBytes(int width, SampleLayout layout, SampleFormat format)
        => checked(width * ChannelCount(layout) * BytesPerSample(format));

    private const int ChunkPixels = 256;
    private const byte Opaque = 0x80;

    /// <summary>
    /// Encodes one image row. Missing alpha is written opaque, surplus alpha is dropped, gray is replicated into colour
    /// layouts and colour is reduced to luma for gray layouts.
    /// </summary>
    public static void PackRow(Image image, int y, Span<byte> target, SampleLayout layout, SampleFormat format)
        => PackRow(image.Row(y), LayoutOf(image), target, layout, format);

    /// <summary>As <see cref="PackRow(Image, int, Span{byte}, SampleLayout, SampleFormat)"/>, for a bare row.</summary>
    public static void PackRow(ReadOnlySpan<float> row, SampleLayout source, Span<byte> target, SampleLayout layout, SampleFormat format)
    {
        int sc = ChannelCount(source), dc = ChannelCount(layout), bytes = BytesPerSample(format);
        int width = row.Length / sc;
        target = target[..(width * dc * bytes)];
        if (source == layout) { Convert(row, target, format); return; }
        Span<byte> packed = stackalloc byte[ChunkPixels * 5 * 2];
        if (dc <= 2 && sc >= 3)
        {
            Span<float> gray = stackalloc float[ChunkPixels * 2], luma = stackalloc float[ChunkPixels];
            for (int x = 0; x < width; x += ChunkPixels)
            {
                int n = Math.Min(ChunkPixels, width - x);
                ReadOnlySpan<float> s = row.Slice(x * sc, n * sc);
                ToLuma(s, luma[..n], sc);
                if (dc == 1) { Convert(luma[..n], target.Slice(x * bytes), format); continue; }
                int alpha = source is SampleLayout.Rgba ? 3 : source is SampleLayout.Cmyka ? 4 : -1;
                for (int i = 0; i < n; i++)
                {
                    gray[2 * i] = luma[i];
                    gray[2 * i + 1] = alpha < 0 ? Quantum.Opaque : s[i * sc + alpha];
                }
                Convert(gray[..(2 * n)], target.Slice(x * 2 * bytes), format);
            }
            return;
        }
        Span<byte> map = stackalloc byte[5];
        BuildMap(source, layout, map);
        Swizzler z = new(map[..dc], sc, bytes);
        for (int x = 0; x < width; x += ChunkPixels)
        {
            int n = Math.Min(ChunkPixels, width - x);
            Span<byte> p = packed[..(n * sc * bytes)];
            Convert(row.Slice(x * sc, n * sc), p, format);
            z.Run(p, target.Slice(x * dc * bytes, n * dc * bytes));
        }
    }

    /// <summary>
    /// Decodes one packed row into an image row. The reverse of PackRow: gray is replicated into colour images, surplus
    /// alpha dropped, missing alpha set opaque.
    /// </summary>
    public static void UnpackRow(ReadOnlySpan<byte> source, SampleLayout layout, SampleFormat format, Image image, int y)
        => UnpackRow(source, layout, format, image.MutableRow(y), LayoutOf(image));

    /// <summary>As <see cref="UnpackRow(ReadOnlySpan{byte}, SampleLayout, SampleFormat, Image, int)"/>, for a bare row.</summary>
    public static void UnpackRow(ReadOnlySpan<byte> source, SampleLayout layout, SampleFormat format, Span<float> row, SampleLayout target)
    {
        int sc = ChannelCount(layout), dc = ChannelCount(target), bytes = BytesPerSample(format);
        int width = row.Length / dc;
        source = source[..(width * sc * bytes)];
        if (layout == target) { Convert(source, row, format); return; }
        Span<byte> map = stackalloc byte[5];
        BuildMap(layout, target, map);
        Swizzler z = new(map[..dc], sc, bytes);
        Span<byte> packed = stackalloc byte[ChunkPixels * 5 * 2];
        for (int x = 0; x < width; x += ChunkPixels)
        {
            int n = Math.Min(ChunkPixels, width - x);
            Span<byte> p = packed[..(n * dc * bytes)];
            z.Run(source.Slice(x * sc * bytes, n * sc * bytes), p);
            Convert(p, row.Slice(x * dc, n * dc), format);
        }
    }

    /// <summary>Copies one image row as floats in another channel layout, with the same rules as PackRow.</summary>
    public static void SelectChannels(Image image, int y, Span<float> target, SampleLayout layout)
    {
        ReadOnlySpan<float> row = image.Row(y);
        SampleLayout source = LayoutOf(image);
        if (source == layout) { row.CopyTo(target); return; }
        int sc = image.Channels, dc = ChannelCount(layout), alpha = image.AlphaIndex;
        if (dc == 1 && sc >= 3) { ToLuma(row, target[..image.Width], sc); return; }
        Span<byte> map = stackalloc byte[5];
        BuildMap(source, layout, map);
        for (int i = 0, o = 0; i < row.Length; i += sc, o += dc)
        {
            ReadOnlySpan<float> s = row.Slice(i, sc);
            if (dc == 2 && sc >= 3)
            {
                target[o] = s[0] == s[1] && s[1] == s[2] ? s[0] : (float)(0.212656 * s[0] + 0.715158 * s[1] + 0.072186 * s[2]);
                target[o + 1] = alpha < 0 ? Quantum.Opaque : s[alpha];
                continue;
            }
            for (int c = 0; c < dc; c++) target[o + c] = map[c] == Opaque ? Quantum.Opaque : s[map[c]];
        }
    }

    private static void Convert(ReadOnlySpan<float> s, Span<byte> t, SampleFormat format)
    {
        if (format == SampleFormat.UInt8) ToBytes(s, t);
        else ToUInt16(s, t, format == SampleFormat.UInt16BigEndian);
    }

    private static void Convert(ReadOnlySpan<byte> s, Span<float> t, SampleFormat format)
    {
        if (format == SampleFormat.UInt8) FromBytes(s, t);
        else FromUInt16(s, t, format == SampleFormat.UInt16BigEndian);
    }

    /// <summary>Rearranges packed 8-bit samples between two layouts (no luma conversion: gray takes the first channel).</summary>
    public static void Swizzle(ReadOnlySpan<byte> source, SampleLayout from, Span<byte> target, SampleLayout to, int bytesPerSample = 1)
    {
        Span<byte> map = stackalloc byte[5];
        BuildMap(from, to, map);
        new Swizzler(map[..ChannelCount(to)], ChannelCount(from), bytesPerSample).Run(source, target);
    }

    private static void BuildMap(SampleLayout from, SampleLayout to, Span<byte> map)
    {
        Span<byte> s = stackalloc byte[4];
        Components(from, s, out byte sa);
        Span<byte> d = stackalloc byte[4];
        int colors = Components(to, d, out byte da);
        for (int c = 0; c < colors; c++) map[d[c]] = s[c];
        if (da != Opaque) map[da] = sa;
    }

    /// <summary>Positions of R, G, B, K and alpha inside a pixel.</summary>
    private static int Components(SampleLayout l, Span<byte> p, out byte alpha)
    {
        (p[0], p[1], p[2], p[3], alpha, int colors) = l switch
        {
            SampleLayout.Gray => ((byte)0, (byte)0, (byte)0, Opaque, Opaque, 1),
            SampleLayout.GrayAlpha => ((byte)0, (byte)0, (byte)0, Opaque, (byte)1, 1),
            SampleLayout.Rgb => ((byte)0, (byte)1, (byte)2, Opaque, Opaque, 3),
            SampleLayout.Rgba => ((byte)0, (byte)1, (byte)2, Opaque, (byte)3, 3),
            SampleLayout.Bgr => ((byte)2, (byte)1, (byte)0, Opaque, Opaque, 3),
            SampleLayout.Bgra => ((byte)2, (byte)1, (byte)0, Opaque, (byte)3, 3),
            SampleLayout.Cmyk => ((byte)0, (byte)1, (byte)2, (byte)3, Opaque, 4),
            _ => ((byte)0, (byte)1, (byte)2, (byte)3, (byte)4, 4),
        };
        return colors;
    }

    /// <summary>Byte shuffle over whole pixels; map entries with the <see cref="Opaque"/> bit produce 0xff bytes.</summary>
    private readonly ref struct Swizzler
    {
        private readonly ReadOnlySpan<byte> _map;
        private readonly int _sourceChannels, _bytes, _step;
        private readonly Vector128<byte> _shuffle, _fill;

        public Swizzler(ReadOnlySpan<byte> map, int sourceChannels, int bytes)
        {
            _map = map;
            _sourceChannels = sourceChannels;
            _bytes = bytes;
            int sp = sourceChannels * bytes, dp = map.Length * bytes;
            _step = 16 / Math.Max(sp, dp);
            Span<byte> shuffle = stackalloc byte[16], fill = stackalloc byte[16];
            shuffle.Fill(0xff);
            for (int i = 0; i < _step; i++)
                for (int c = 0; c < map.Length; c++)
                    for (int b = 0; b < bytes; b++)
                    {
                        int o = i * dp + c * bytes + b;
                        if (map[c] == Opaque) fill[o] = 0xff;
                        else shuffle[o] = (byte)(i * sp + map[c] * bytes + b);
                    }
            _shuffle = Vector128.Create(shuffle);
            _fill = Vector128.Create(fill);
        }

        public void Run(ReadOnlySpan<byte> source, Span<byte> target)
        {
            int sp = _sourceChannels * _bytes, dp = _map.Length * _bytes;
            int ss = _step * sp, ds = _step * dp;
            Vector128<byte> shuffle = _shuffle, fill = _fill;
            while (source.Length >= 16 && target.Length >= 16)
            {
                (Vector128.Shuffle(Vector128.Create(source), shuffle) | fill).CopyTo(target);
                source = source[ss..];
                target = target[ds..];
            }
            for (; source.Length >= sp && target.Length >= dp; source = source[sp..], target = target[dp..])
                for (int c = 0; c < _map.Length; c++)
                    for (int b = 0; b < _bytes; b++)
                        target[c * _bytes + b] = _map[c] == Opaque ? (byte)0xff : source[_map[c] * _bytes + b];
        }
    }
}
