// Derived from OpenEXR 3.1.5 (OpenEXRCore: decoding.c, internal_rle.c, internal_zip.c, internal_pxr24.c, internal_b44.c;
// OpenEXR: ImfRle.cpp, ImfZip.cpp, ImfPxr24Compressor.cpp, ImfB44Compressor.cpp, b44ExpLogTable.cpp).
// SPDX-License-Identifier: BSD-3-Clause. Copyright Contributors to the OpenEXR Project. See licenses/openexr.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Exr;

/// <summary>The samples of one channel in a chunk.</summary>
internal readonly record struct ExrPlane(ExrChannel Channel, int Width, int Height)
{
    public int RowBytes => Width * Channel.Bytes;
    public int Bytes => RowBytes * Height;

    /// <summary>Whether image line <paramref name="y"/> has samples of this channel.</summary>
    public bool HasLine(int y) => Channel.YSampling <= 1 || y % Channel.YSampling == 0;

    public static ExrPlane[] Of(IReadOnlyList<ExrChannel> channels, int width, int height, int y)
    {
        ExrPlane[] planes = new ExrPlane[channels.Count];
        for (int i = 0; i < planes.Length; i++)
        {
            ExrChannel c = channels[i];
            int lines = c.YSampling <= 1 ? height : height == 1 ? y % c.YSampling == 0 ? 1 : 0 : height / c.YSampling;
            planes[i] = new(c, width / c.XSampling, lines);
        }
        return planes;
    }
}

/// <summary>
/// The compression methods of OpenEXR. Uncompressed chunks hold their lines from top to bottom, and in each line the samples
/// of one channel after the other; all numbers are little-endian.
/// </summary>
internal static partial class ExrCodecs
{
    /// <summary>Decompresses a chunk. False when it is damaged.</summary>
    public static bool Decode(ExrCompression compression, ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> packed, Span<byte> output)
    {
        if (packed.Length == 0) return true;
        if (packed.Length == output.Length && compression is not (ExrCompression.B44 or ExrCompression.B44A))
        {
            packed.CopyTo(output);
            return true;
        }
        return compression switch
        {
            ExrCompression.Rle => DecodeBytes(packed, output, isZip: false),
            ExrCompression.ZipS or ExrCompression.Zip => DecodeBytes(packed, output, isZip: true),
            ExrCompression.Piz => DecodePiz(planes, y, lines, packed, output),
            ExrCompression.Pxr24 => DecodePxr24(planes, y, lines, packed, output),
            ExrCompression.B44 or ExrCompression.B44A => DecodeB44(planes, y, lines, packed, output),
            ExrCompression.Dwaa or ExrCompression.Dwab => ExrDwa.Decode(planes, y, lines, packed, output),
            _ => false,
        };
    }

    /// <summary>Compresses a chunk. The result can be larger than the input; then the input is to be stored.</summary>
    public static void Encode(ExrCompression compression, ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, PooledBufferWriter output)
    {
        switch (compression)
        {
            case ExrCompression.Rle: EncodeBytes(input, output, -1); break;
            case ExrCompression.ZipS or ExrCompression.Zip: EncodeBytes(input, output, ZipLevel); break;
            case ExrCompression.Piz: EncodePiz(planes, y, lines, input, output); break;
            case ExrCompression.Pxr24: EncodePxr24(planes, y, lines, input, output); break;
            case ExrCompression.B44 or ExrCompression.B44A: EncodeB44(planes, y, lines, input, compression == ExrCompression.B44A, output); break;
            case ExrCompression.Dwaa or ExrCompression.Dwab: ExrDwa.Encode(planes, y, lines, input, output); break;
        }
    }

    /// <summary>Header::zipCompressionLevel().</summary>
    public const int ZipLevel = 4;

    // ---- Order of samples --------------------------------------------------------------------------------------------

    /// <summary>Whole channels, one after the other, to lines. False when the lines need more than there is.</summary>
    internal static bool ToLines(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> planar, Span<byte> output, out int written)
    {
        written = 0;
        for (int row = 0; row < lines; row++)
        {
            int start = 0;
            foreach (ExrPlane p in planes)
            {
                int n = p.RowBytes, index = row / Math.Max(p.Channel.YSampling, 1), at = start + index * n;
                start += p.Bytes;
                if (n == 0 || !p.HasLine(y + row)) continue;
                if (index >= p.Height || n > output.Length) return false;
                planar.Slice(at, n).CopyTo(output);
                output = output[n..];
                written += n;
            }
        }
        return true;
    }

    /// <summary>Lines to whole channels.</summary>
    internal static void ToPlanes(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, Span<byte> planar)
    {
        for (int row = 0; row < lines; row++)
        {
            int start = 0;
            foreach (ExrPlane p in planes)
            {
                int n = p.RowBytes, at = start + row / Math.Max(p.Channel.YSampling, 1) * n;
                start += p.Bytes;
                if (n == 0 || !p.HasLine(y + row)) continue;
                input[..n].CopyTo(planar[at..]);
                input = input[n..];
            }
        }
    }

    // ---- RLE and ZIP -------------------------------------------------------------------------------------------------

    internal static bool DecodeBytes(ReadOnlySpan<byte> packed, Span<byte> output, bool isZip)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(output.Length);
        try
        {
            Span<byte> s = scratch.AsSpan(0, output.Length);
            if ((isZip ? Inflate(packed, s) : UnpackRuns(packed, s)) != s.Length) return false;
            Unpredict(s);
            Interleave(s, output);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    internal static void EncodeBytes(ReadOnlySpan<byte> input, PooledBufferWriter output, int zipLevel)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(input.Length);
        try
        {
            Span<byte> s = scratch.AsSpan(0, input.Length);
            Deinterleave(input, s);
            Predict(s);
            if (zipLevel < 0) PackRuns(s, output);
            else Deflater.Compress(s, zipLevel, output);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    /// <summary>uncompress(): inflates a whole stream. The number of bytes, or -1 when it is damaged or needs more room.</summary>
    internal static int Inflate(ReadOnlySpan<byte> packed, Span<byte> output)
        => System.IO.Compression.ZLibDecoder.TryDecompress(packed, output, out int written) ? written : -1;

    /// <summary>rleUncompress(). The number of bytes, or -1.</summary>
    internal static int UnpackRuns(ReadOnlySpan<byte> packed, Span<byte> output)
    {
        int written = 0;
        while (packed.Length > 0)
        {
            int count = (sbyte)packed[0];
            if (count < 0)
            {
                count = -count;
                if (count >= packed.Length || count > output.Length) return -1;
                packed.Slice(1, count).CopyTo(output);
                packed = packed[(count + 1)..];
            }
            else
            {
                if (packed.Length < 2 || ++count > output.Length) return -1;
                output[..count].Fill(packed[1]);
                packed = packed[2..];
            }
            output = output[count..];
            written += count;
        }
        return written;
    }

    /// <summary>rleCompress().</summary>
    internal static void PackRuns(ReadOnlySpan<byte> s, PooledBufferWriter output)
    {
        const int ShortestRun = 3, LongestRun = 127;
        Span<byte> o = output.GetSpan(s.Length * 3 / 2 + 16);
        int start = 0, end = 1, n = 0;
        while (start < s.Length)
        {
            while (end < s.Length && s[start] == s[end] && end - start - 1 < LongestRun) end++;
            if (end - start >= ShortestRun)
            {
                o[n++] = (byte)(end - start - 1);
                o[n++] = s[start];
                start = end;
            }
            else
            {
                while (end < s.Length && (end + 1 >= s.Length || s[end] != s[end + 1] || end + 2 >= s.Length || s[end + 1] != s[end + 2]) && end - start < LongestRun) end++;
                o[n++] = (byte)(start - end);
                s[start..end].CopyTo(o[n..]);
                n += end - start;
                start = end;
            }
            end++;
        }
        output.Advance(n);
    }

    /// <summary>Each byte is stored as its difference from the one before, plus 128.</summary>
    private static void Unpredict(Span<byte> s)
    {
        if (s.Length == 0) return;
        byte p = s[0];
        s = s[1..];
        if (Ssse3.IsSupported)
        {
            Vector128<byte> last = Vector128.Create((byte)15), sum = Vector128.Create(p), bias = Vector128.Create((byte)128);
            while (s.Length >= 16)
            {
                Vector128<byte> v = Vector128.Create<byte>(s) + bias;
                v += Sse2.ShiftLeftLogical128BitLane(v, 1);
                v += Sse2.ShiftLeftLogical128BitLane(v, 2);
                v += Sse2.ShiftLeftLogical128BitLane(v, 4);
                v += Sse2.ShiftLeftLogical128BitLane(v, 8);
                v += sum;
                v.CopyTo(s);
                sum = Ssse3.Shuffle(v, last);
                s = s[16..];
            }
            p = sum.ToScalar();
        }
        for (int i = 0; i < s.Length; i++) s[i] = p = (byte)(p + s[i] - 128);
    }

    private static void Predict(Span<byte> s)
    {
        if (s.Length == 0) return;
        byte p = s[0];
        for (int i = 1; i < s.Length; i++)
        {
            byte v = s[i];
            s[i] = (byte)(v - p + 128);
            p = v;
        }
    }

    /// <summary>The first half of the input becomes the even bytes, the second the odd ones.</summary>
    private static void Interleave(ReadOnlySpan<byte> s, Span<byte> o)
    {
        ReadOnlySpan<byte> a = s[..((s.Length + 1) / 2)], b = s[a.Length..];
        InterleavePairs(a[..b.Length], b, o);
        if (a.Length > b.Length) o[s.Length - 1] = a[^1];
    }

    internal static void InterleavePairs(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> o)
    {
        if (Sse2.IsSupported)
            while (a.Length >= 16 && b.Length >= 16 && o.Length >= 32)
            {
                Vector128<byte> x = Vector128.Create(a), y = Vector128.Create(b);
                Sse2.UnpackLow(x, y).CopyTo(o);
                Sse2.UnpackHigh(x, y).CopyTo(o[16..]);
                a = a[16..];
                b = b[16..];
                o = o[32..];
            }
        for (int i = 0; i < a.Length; i++) (o[2 * i], o[2 * i + 1]) = (a[i], b[i]);
    }

    private static void Deinterleave(ReadOnlySpan<byte> s, Span<byte> o)
    {
        Span<byte> a = o[..((s.Length + 1) / 2)], b = o[a.Length..];
        if (s.Length % 2 == 1) a[^1] = s[^1];
        a = a[..b.Length];
        while (s.Length >= 64 && a.Length >= 32 && b.Length >= 32)
        {
            Vector256<ushort> x = Vector256.Create(s).AsUInt16(), y = Vector256.Create(s[32..]).AsUInt16(), low = Vector256.Create((ushort)0xff);
            Vector256.Narrow(x & low, y & low).CopyTo(a);
            Vector256.Narrow(x >>> 8, y >>> 8).CopyTo(b);
            s = s[64..];
            a = a[32..];
            b = b[32..];
        }
        for (int i = 0; i < b.Length; i++) (a[i], b[i]) = (s[2 * i], s[2 * i + 1]);
    }

    // ---- PXR24 -------------------------------------------------------------------------------------------------------

    /// <summary>Differences between neighbours, their bytes in planes, deflated. Floats lose their last 8 bits.</summary>
    private static bool DecodePxr24(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> packed, Span<byte> output)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(output.Length);
        try
        {
            int size = Inflate(packed, scratch.AsSpan(0, output.Length));
            if (size < 0) return false;
            ReadOnlySpan<byte> s = scratch.AsSpan(0, size);
            for (int row = 0; row < lines; row++)
                foreach (ExrPlane p in planes)
                {
                    int w = p.Width;
                    if (p.Height == 0 || !p.HasLine(y + row)) continue;
                    if (p.RowBytes > output.Length) return false;
                    int stored = p.Channel.Type switch { ExrPixelType.UInt => 4, ExrPixelType.Half => 2, _ => 3 };
                    if (s.Length < stored * w) return false;
                    ReadOnlySpan<byte> a = s[..w], b = s.Slice(w, w);
                    uint pixel = 0;
                    if (stored == 2)
                        for (int x = 0; x < w; x++)
                        {
                            pixel += (uint)(a[x] << 8 | b[x]);
                            BinaryPrimitives.WriteUInt16LittleEndian(output[(2 * x)..], (ushort)pixel);
                        }
                    else
                    {
                        ReadOnlySpan<byte> c = s.Slice(2 * w, w), d = stored == 4 ? s.Slice(3 * w, w) : default;
                        for (int x = 0; x < w; x++)
                        {
                            pixel += (uint)(a[x] << 24 | b[x] << 16 | c[x] << 8 | (d.Length > 0 ? d[x] : 0));
                            BinaryPrimitives.WriteUInt32LittleEndian(output[(4 * x)..], pixel);
                        }
                    }
                    s = s[(stored * w)..];
                    output = output[p.RowBytes..];
                }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    /// <summary>Only for halves: the writer of the original stores nothing else.</summary>
    private static void EncodePxr24(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, PooledBufferWriter output)
    {
        const int Level = 6;
        int size = input.Length;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            Span<byte> t = scratch.AsSpan(0, input.Length);
            for (int row = 0; row < lines; row++)
                foreach (ExrPlane p in planes)
                {
                    if (!p.HasLine(y + row)) continue;
                    int w = p.Width;
                    ReadOnlySpan<byte> s = input[..(2 * w)];
                    Span<byte> high = t[..w], low = t.Slice(w, w);
                    int before = 0;
                    for (int x = 0; x < w; x++)
                    {
                        int pixel = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]), difference = pixel - before;
                        before = pixel;
                        (high[x], low[x]) = ((byte)(difference >> 8), (byte)difference);
                    }
                    input = input[(2 * w)..];
                    t = t[(2 * w)..];
                }
            Deflater.Compress(scratch.AsSpan(0, size), Level, output);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    // ---- B44 ---------------------------------------------------------------------------------------------------------

    private static ushort[]? s_exp, s_log;

    /// <summary>expTable: exp(h / 8).</summary>
    internal static ushort[] ExpTable => s_exp ??= Table(static h => h >= 8 * Math.Log(65504.0) ? 65504 : Math.Exp(h / 8));

    /// <summary>logTable: 8 log(h).</summary>
    internal static ushort[] LogTable => s_log ??= Table(static h => h < 0 ? 0 : 8 * Math.Log(h));

    private static ushort[] Table(Func<float, double> f)
    {
        ushort[] table = new ushort[1 << 16];
        for (int i = 0; i < table.Length; i++)
        {
            Half h = BitConverter.UInt16BitsToHalf((ushort)i);
            if (Half.IsFinite(h)) table[i] = BitConverter.HalfToUInt16Bits((Half)(float)f((float)h));
        }
        return table;
    }

    /// <summary>Blocks of 4 x 4 halves in 14 bytes, or in 3 when all are equal. Other samples are stored as they are.</summary>
    private static bool DecodeB44(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> packed, Span<byte> output)
    {
        int total = 0;
        foreach (ExrPlane p in planes) total += p.Bytes;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            Span<byte> planar = scratch.AsSpan(0, total);
            // The original leaves what it does not reach undefined.
            foreach (ExrPlane p in planes)
            {
                Span<byte> plane = planar[..p.Bytes];
                planar = planar[p.Bytes..];
                if (plane.Length == 0) continue;
                if (p.Channel.Type != ExrPixelType.Half)
                {
                    if (packed.Length < plane.Length) return false;
                    packed[..plane.Length].CopyTo(plane);
                    packed = packed[plane.Length..];
                }
                else if (!DecodeB44(p, ref packed, plane)) return false;
            }
            return ToLines(planes, y, lines, scratch.AsSpan(0, total), output, out _);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    private static bool DecodeB44(ExrPlane p, ref ReadOnlySpan<byte> packed, Span<byte> plane)
    {
        const int Flat = 13 << 2;
        int stride = p.RowBytes, w = p.Width;
        ushort[]? log = p.Channel.Linear ? LogTable : null;
        ReadOnlySpan<byte> s = packed;
        Span<ushort> t = stackalloc ushort[16];
        for (int y = 0; y < p.Height; y += 4)
        {
            Span<byte> band = plane[(y * stride)..];
            int rows = Math.Min(4, p.Height - y);
            for (int x = 0; x < w; x += 4)
            {
                if (s.Length < 3) return false;
                Vector128<ushort> top, bottom;
                if (s[2] >= Flat)
                {
                    top = bottom = Vector128.Create((ushort)(s[0] << 8 | s[1]));
                    s = s[3..];
                }
                else
                {
                    if (s.Length < 14) return false;
                    (top, bottom) = Unpack(s[..14]);
                    s = s[14..];
                }
                // A sign-magnitude number from one whose order is that of the values.
                Vector128<ushort> sign = Vector128.Create((ushort)0x8000);
                Vector128<ushort> isPositive = ~Vector128.Equals(top & sign, Vector128<ushort>.Zero);
                top = Vector128.ConditionalSelect(isPositive, top & ~sign, ~top);
                isPositive = ~Vector128.Equals(bottom & sign, Vector128<ushort>.Zero);
                bottom = Vector128.ConditionalSelect(isPositive, bottom & ~sign, ~bottom);
                if (log is not null)
                {
                    top.CopyTo(t);
                    bottom.CopyTo(t[8..]);
                    for (int i = 0; i < t.Length; i++) t[i] = log[t[i]];
                    top = Vector128.Create<ushort>(t);
                    bottom = Vector128.Create<ushort>(t[8..]);
                }
                Vector128<ulong> r01 = top.AsUInt64(), r23 = bottom.AsUInt64();
                int bytes = Math.Min(8, 2 * (w - x));
                for (int row = 0; row < rows; row++)
                {
                    ulong four = row switch { 0 => r01.ToScalar(), 1 => r01.GetElement(1), 2 => r23.ToScalar(), _ => r23.GetElement(1) };
                    Span<byte> o = band.Slice(row * stride + 2 * x, bytes);
                    if (bytes == 8) BinaryPrimitives.WriteUInt64LittleEndian(o, four);
                    else for (int i = 0; i < o.Length; i++) o[i] = (byte)(four >> (8 * i));
                }
            }
        }
        packed = s;
        return true;
    }

    private static (Vector128<ushort> Top, Vector128<ushort> Bottom) Unpack(ReadOnlySpan<byte> b)
    {
        int shift = b[2] >> 2;
        uint bias = 0x20u << shift;
        ushort s0 = (ushort)(b[0] << 8 | b[1]);
        ushort s4 = Next(s0, b[2] << 4 | b[3] >> 4), s8 = Next(s4, b[3] << 2 | b[4] >> 6), s12 = Next(s8, b[4]);
        ushort s1 = Next(s0, b[5] >> 2), s5 = Next(s4, b[5] << 4 | b[6] >> 4), s9 = Next(s8, b[6] << 2 | b[7] >> 6), s13 = Next(s12, b[7]);
        ushort s2 = Next(s1, b[8] >> 2), s6 = Next(s5, b[8] << 4 | b[9] >> 4), s10 = Next(s9, b[9] << 2 | b[10] >> 6), s14 = Next(s13, b[10]);
        ushort s3 = Next(s2, b[11] >> 2), s7 = Next(s6, b[11] << 4 | b[12] >> 4), s11 = Next(s10, b[12] << 2 | b[13] >> 6), s15 = Next(s14, b[13]);
        return (Vector128.Create(s0, s1, s2, s3, s4, s5, s6, s7), Vector128.Create(s8, s9, s10, s11, s12, s13, s14, s15));

        ushort Next(ushort before, int difference) => (ushort)(before + ((uint)(difference & 0x3f) << shift) - bias);
    }

    private static void EncodeB44(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, bool packFlat, PooledBufferWriter output)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(input.Length);
        try
        {
            Span<byte> planar = scratch.AsSpan(0, input.Length);
            ToPlanes(planes, y, lines, input, planar);
            Span<ushort> s = stackalloc ushort[16];
            foreach (ExrPlane p in planes)
            {
                ushort[]? exp = p.Channel.Linear ? ExpTable : null;
                for (int row = 0; row < p.Height; row += 4)
                {
                    ReadOnlySpan<byte> r0 = Row(planar, p, row), r1 = Row(planar, p, row + 1), r2 = Row(planar, p, row + 2), r3 = Row(planar, p, row + 3);
                    for (int x = 0; x < p.Width; x += 4)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            int at = 2 * Math.Min(x + i, p.Width - 1);
                            s[i] = BinaryPrimitives.ReadUInt16LittleEndian(r0[at..]);
                            s[i + 4] = BinaryPrimitives.ReadUInt16LittleEndian(r1[at..]);
                            s[i + 8] = BinaryPrimitives.ReadUInt16LittleEndian(r2[at..]);
                            s[i + 12] = BinaryPrimitives.ReadUInt16LittleEndian(r3[at..]);
                        }
                        if (exp is not null) for (int i = 0; i < s.Length; i++) s[i] = exp[s[i]];
                        output.Advance(Pack(s, output.GetSpan(14), packFlat, exp is null));
                    }
                }
                planar = planar[p.Bytes..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }

        static ReadOnlySpan<byte> Row(ReadOnlySpan<byte> planar, ExrPlane p, int row) => planar.Slice(Math.Min(row, p.Height - 1) * p.RowBytes, p.RowBytes);
    }

    private static int Pack(ReadOnlySpan<ushort> s, Span<byte> b, bool packFlat, bool exactMax)
    {
        const int Bias = 0x20;
        // Order of the values as unsigned numbers; infinities and NaN count as zero.
        Vector256<ushort> v = Vector256.Create(s), infinite = Vector256.Create((ushort)0x7c00), sign = Vector256.Create((ushort)0x8000);
        Vector256<ushort> t = Vector256.ConditionalSelect(Vector256.Equals(v & sign, Vector256<ushort>.Zero), v | sign, ~v);
        t = Vector256.ConditionalSelect(Vector256.Equals(v & infinite, infinite), sign, t);
        Span<ushort> u = stackalloc ushort[16];
        t.CopyTo(u);
        int max = TensorPrimitives.Max<ushort>(u), shift = 0;
        Vector256<int> low = Vector256.Create(max) - Vector256.WidenLower(t).AsInt32(), high = Vector256.Create(max) - Vector256.WidenUpper(t).AsInt32();
        Span<int> d = stackalloc int[16], r = stackalloc int[15];
        for (; ; shift++)
        {
            ShiftAndRound(low, shift).CopyTo(d);
            ShiftAndRound(high, shift).CopyTo(d[8..]);
            (r[0], r[1], r[2]) = (d[0] - d[4] + Bias, d[4] - d[8] + Bias, d[8] - d[12] + Bias);
            for (int i = 0; i < 4; i++)
            {
                r[3 + i] = d[4 * i] - d[4 * i + 1] + Bias;
                r[7 + i] = d[4 * i + 1] - d[4 * i + 2] + Bias;
                r[11 + i] = d[4 * i + 2] - d[4 * i + 3] + Bias;
            }
            int all = 0;
            foreach (int x in r) all |= x;
            if ((all & ~0x3f) == 0) break;
        }
        int first = u[0];
        if (packFlat && r.IndexOfAnyExcept(Bias) < 0)
        {
            (b[0], b[1], b[2]) = ((byte)(first >> 8), (byte)first, 0xfc);
            return 3;
        }
        if (exactMax) first = max - (d[0] << shift);
        b = b[..14];
        (b[0], b[1]) = ((byte)(first >> 8), (byte)first);
        b[2] = (byte)(shift << 2 | r[0] >> 4);
        b[3] = (byte)(r[0] << 4 | r[1] >> 2);
        b[4] = (byte)(r[1] << 6 | r[2]);
        b[5] = (byte)(r[3] << 2 | r[4] >> 4);
        b[6] = (byte)(r[4] << 4 | r[5] >> 2);
        b[7] = (byte)(r[5] << 6 | r[6]);
        b[8] = (byte)(r[7] << 2 | r[8] >> 4);
        b[9] = (byte)(r[8] << 4 | r[9] >> 2);
        b[10] = (byte)(r[9] << 6 | r[10]);
        b[11] = (byte)(r[11] << 2 | r[12] >> 4);
        b[12] = (byte)(r[12] << 4 | r[13] >> 2);
        b[13] = (byte)(r[13] << 6 | r[14]);
        return 14;

        // To the nearest, halves to even.
        static Vector256<int> ShiftAndRound(Vector256<int> x, int shift)
        {
            x <<= 1;
            Vector256<int> a = Vector256.Create((1 << shift) - 1);
            shift++;
            return (x + a + (x >> shift & Vector256<int>.One)) >> shift;
        }
    }
}
