// Derived from OpenEXR 3.1.5 (ImfDwaCompressor.cpp, ImfDwaCompressorSimd.h, dwaLookups.cpp).
// SPDX-License-Identifier: BSD-3-Clause. Copyright Contributors to the OpenEXR Project; copyright (c) 2009-2014 DreamWorks
// Animation LLC. See licenses/openexr.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Exr;

/// <summary>
/// DWAA and DWAB: colours go through a cosine transform like that of JPEG, alpha is run-length coded, and other channels are
/// deflated.
/// </summary>
internal static class ExrDwa
{
    private const int HeaderFields = 11, BlockSize = 64, Version = 2;
    private const float CompressionLevel = 45;

    private enum Scheme { Unknown, Dct, Rle }

    /// <summary>What to do with a channel, by the end of its name and its type.</summary>
    private readonly record struct Rule(string Suffix, Scheme Scheme, ExrPixelType Type, int Color, bool IgnoresCase)
    {
        public int Size => Suffix.Length + 3;

        public bool Matches(string suffix, ExrPixelType type)
            => type == Type && string.Equals(suffix, Suffix, IgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static readonly Rule[] s_rules = [.. ForDct(false, 0, "R"), .. ForDct(false, 1, "G"), .. ForDct(false, 2, "B"), .. ForDct(false, -1, "Y", "BY", "RY"), .. ForRle(false, "A")];

    /// <summary>The rules of files of version 1, which do not store them.</summary>
    private static readonly Rule[] s_oldRules =
        [.. ForDct(true, 0, "r", "red"), .. ForDct(true, 1, "g", "grn", "green"), .. ForDct(true, 2, "b", "blu", "blue"), .. ForDct(true, -1, "y", "by", "ry"), .. ForRle(true, "a")];

    private static IEnumerable<Rule> ForDct(bool ignoresCase, int color, params string[] names)
        => names.SelectMany(n => new Rule[] { new(n, Scheme.Dct, ExrPixelType.Half, color, ignoresCase), new(n, Scheme.Dct, ExrPixelType.Float, color, ignoresCase) });

    private static IEnumerable<Rule> ForRle(bool ignoresCase, string name)
        => new[] { ExrPixelType.UInt, ExrPixelType.Half, ExrPixelType.Float }.Select(t => new Rule(name, Scheme.Rle, t, -1, ignoresCase));

    private static (string Prefix, string Suffix) Split(string name)
        => name.LastIndexOf('.') is >= 0 and int dot ? (name[..dot], name[(dot + 1)..]) : ("", name);

    /// <summary>The scheme of each channel, and the triples of red, green and blue that are converted to luma and chroma.</summary>
    private static (Scheme[] Schemes, List<int[]> Triples) Classify(ReadOnlySpan<ExrPlane> planes, IReadOnlyList<Rule> rules)
    {
        Scheme[] schemes = new Scheme[planes.Length];
        SortedDictionary<string, int[]> sets = new(StringComparer.Ordinal);
        for (int i = 0; i < planes.Length; i++)
        {
            (string prefix, string suffix) = Split(planes[i].Channel.Name);
            if (!sets.TryGetValue(prefix, out int[]? set)) sets[prefix] = set = [-1, -1, -1];
            foreach (Rule rule in rules)
            {
                if (!rule.Matches(suffix, planes[i].Channel.Type)) continue;
                schemes[i] = rule.Scheme;
                if (rule.Color >= 0) set[rule.Color] = i;
            }
        }
        List<int[]> triples = [];
        foreach (int[] set in sets.Values)
        {
            if (set.AsSpan().Contains(-1)) continue;
            ExrChannel r = planes[set[0]].Channel, g = planes[set[1]].Channel, b = planes[set[2]].Channel;
            if ((r.XSampling, r.YSampling) == (g.XSampling, g.YSampling) && (r.XSampling, r.YSampling) == (b.XSampling, b.YSampling)) triples.Add(set);
        }
        return (schemes, triples);
    }

    private static List<Rule>? ReadRules(ReadOnlySpan<byte> s)
    {
        List<Rule> rules = [];
        while (s.Length > 0)
        {
            int end = s.IndexOf((byte)0);
            if (end < 0 || end > 255 || s.Length < end + 3) return null;
            int value = s[end + 1], type = s[end + 2], color = (value >> 4) - 1, scheme = value >> 2 & 3;
            if (color >= 3 || scheme >= 3 || type >= 3) return null;
            rules.Add(new(CoderSupport.Latin1(s[..end]), (Scheme)scheme, (ExrPixelType)type, color, (value & 1) != 0));
            s = s[(end + 3)..];
        }
        return rules;
    }

    private static int Blocks(ExrPlane p) => (p.Width + 7) / 8 * ((p.Height + 7) / 8);

    // ---- Decoding ----------------------------------------------------------------------------------------------------

    /// <summary>Data of the lossy channels that is still to be used.</summary>
    private ref struct Coefficients
    {
        public ReadOnlySpan<ushort> Ac;
        public ReadOnlySpan<byte> Dc;
    }

    public static bool Decode(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> packed, Span<byte> output)
    {
        if (packed.Length < HeaderFields * 8) return false;
        Span<long> header = stackalloc long[HeaderFields];
        for (int i = 0; i < header.Length; i++) header[i] = BinaryPrimitives.ReadInt64LittleEndian(packed[(8 * i)..]);
        long version = header[0], unknownSize = header[1], unknownPacked = header[2], acPacked = header[3], dcPacked = header[4];
        long rlePacked = header[5], runsSize = header[6], rleSize = header[7], acCount = header[8], dcCount = header[9], acMethod = header[10];
        packed = packed[(HeaderFields * 8)..];
        foreach (long v in header[1..10]) if (v < 0) return false;
        foreach (long v in header[2..6]) if (v > packed.Length) return false;
        if (version is < 0 or > Version || unknownPacked + acPacked + dcPacked + rlePacked > packed.Length) return false;
        IReadOnlyList<Rule>? rules = s_oldRules;
        if (version >= 2)
        {
            if (packed.Length < 2) return false;
            int size = BinaryPrimitives.ReadUInt16LittleEndian(packed);
            if (size < 2 || packed.Length < size) return false;
            rules = ReadRules(packed[2..size]);
            packed = packed[size..];
            if (rules is null || unknownPacked + acPacked + dcPacked + rlePacked > packed.Length) return false;
        }
        (Scheme[] schemes, List<int[]> triples) = Classify(planes, rules);
        foreach (int[] t in triples)
            foreach (int i in t)
                if (schemes[i] != Scheme.Dct) return false;
        // What each scheme has to deliver: nothing larger is accepted.
        long total = 0, unknownNeeded = 0, rleNeeded = 0, blocks = 0;
        for (int i = 0; i < planes.Length; i++)
        {
            total += planes[i].Bytes;
            if (schemes[i] == Scheme.Unknown) unknownNeeded += planes[i].Bytes;
            else if (schemes[i] == Scheme.Rle) rleNeeded += planes[i].Bytes;
            else blocks += Blocks(planes[i]);
        }
        if (total > output.Length || unknownSize > unknownNeeded || rleSize > rleNeeded || runsSize > 2 * rleNeeded || acCount > blocks * (BlockSize - 1) || dcCount > blocks) return false;

        byte[] planar = ArrayPool<byte>.Shared.Rent((int)total), unknown = ArrayPool<byte>.Shared.Rent((int)unknownNeeded);
        byte[] rle = ArrayPool<byte>.Shared.Rent((int)rleNeeded), dc = ArrayPool<byte>.Shared.Rent((int)(2 * dcCount));
        ushort[] ac = ArrayPool<ushort>.Shared.Rent((int)acCount);
        try
        {
            unknown.AsSpan(0, (int)unknownNeeded).Clear();
            rle.AsSpan(0, (int)rleNeeded).Clear();
            if (unknownPacked > 0 && ExrCodecs.Inflate(packed[..(int)unknownPacked], unknown.AsSpan(0, (int)unknownSize)) < 0) return false;
            packed = packed[(int)unknownPacked..];
            if (!ReadAc(packed[..(int)acPacked], acMethod, ac.AsSpan(0, (int)acCount))) return false;
            packed = packed[(int)acPacked..];
            if (dcPacked == 0 ? dcCount != 0 : !ExrCodecs.DecodeBytes(packed[..(int)dcPacked], dc.AsSpan(0, (int)(2 * dcCount)), isZip: true)) return false;
            packed = packed[(int)dcPacked..];
            if (rleSize > 0 && !ReadRuns(packed[..(int)rlePacked], (int)runsSize, rle.AsSpan(0, (int)rleSize))) return false;

            Span<byte> all = planar.AsSpan(0, (int)total);
            Coefficients rest = new() { Ac = ac.AsSpan(0, (int)acCount), Dc = dc.AsSpan(0, (int)(2 * dcCount)) };
            Span<int> starts = stackalloc int[planes.Length];
            for (int i = 1; i < starts.Length; i++) starts[i] = starts[i - 1] + planes[i - 1].Bytes;
            foreach (int[] t in triples)
            {
                if (planes[t[0]].Bytes > 0 && !DecodeDct(planes, t, starts, all, ref rest, ToLinear)) return false;
                foreach (int i in t) starts[i] = -1;
            }
            ReadOnlySpan<byte> unknownRest = unknown.AsSpan(0, (int)unknownNeeded), rleRest = rle.AsSpan(0, (int)rleNeeded);
            for (int i = 0; i < planes.Length; i++)
            {
                if (starts[i] < 0 || planes[i].Bytes == 0) continue;
                Span<byte> plane = all.Slice(starts[i], planes[i].Bytes);
                if (schemes[i] == Scheme.Dct)
                {
                    if (!DecodeDct(planes, [i], starts, all, ref rest, planes[i].Channel.Linear ? null : ToLinear)) return false;
                }
                else if (schemes[i] == Scheme.Unknown)
                {
                    unknownRest[..plane.Length].CopyTo(plane);
                    unknownRest = unknownRest[plane.Length..];
                }
                else
                {
                    // The first bytes of all samples, then the second ones.
                    int bytes = planes[i].Channel.Bytes, count = plane.Length / bytes;
                    if (bytes == 2) ExrCodecs.InterleavePairs(rleRest[..count], rleRest.Slice(count, count), plane);
                    else for (int k = 0; k < bytes; k++) Planes.Insert(rleRest.Slice(k * count, count), plane, k, bytes, 1);
                    rleRest = rleRest[plane.Length..];
                }
            }
            return ExrCodecs.ToLines(planes, y, lines, all, output, out _);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planar);
            ArrayPool<byte>.Shared.Return(unknown);
            ArrayPool<byte>.Shared.Return(rle);
            ArrayPool<byte>.Shared.Return(dc);
            ArrayPool<ushort>.Shared.Return(ac);
        }
    }

    private static bool ReadAc(ReadOnlySpan<byte> packed, long method, Span<ushort> ac)
    {
        if (packed.Length == 0)
        {
            ac.Clear();
            return true;
        }
        if (method == 0) return ExrHuffman.Decode(packed, ac);
        if (method != 1) return false;
        byte[] bytes = ArrayPool<byte>.Shared.Rent(2 * ac.Length);
        try
        {
            if (ExrCodecs.Inflate(packed, bytes.AsSpan(0, 2 * ac.Length)) != 2 * ac.Length) return false;
            for (int i = 0; i < ac.Length; i++) ac[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2 * i));
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static bool ReadRuns(ReadOnlySpan<byte> packed, int size, Span<byte> output)
    {
        byte[] runs = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            return ExrCodecs.Inflate(packed, runs.AsSpan(0, size)) == size && ExrCodecs.UnpackRuns(runs.AsSpan(0, size), output) == output.Length;
        }
        finally { ArrayPool<byte>.Shared.Return(runs); }
    }

    /// <summary>One channel, or three that belong together.</summary>
    private static bool DecodeDct(scoped ReadOnlySpan<ExrPlane> planes, scoped ReadOnlySpan<int> which, scoped ReadOnlySpan<int> starts, scoped Span<byte> all, ref Coefficients rest, ushort[]? toLinear)
    {
        ExrPlane first = planes[which[0]];
        int across = (first.Width + 7) / 8, down = (first.Height + 7) / 8, blocks = across * down;
        if (rest.Dc.Length < 2 * blocks * which.Length) return false;
        ReadOnlySpan<byte> dc = rest.Dc;
        rest.Dc = dc[(2 * blocks * which.Length)..];
        Span<float> data = stackalloc float[3 * BlockSize];
        Span<ushort> zigzag = stackalloc ushort[BlockSize];
        Span<Half> halves = stackalloc Half[BlockSize];
        for (int block = 0; block < blocks; block++)
        {
            bool isConstant = true;
            for (int c = 0; c < which.Length; c++)
            {
                Span<float> d = data.Slice(c * BlockSize, BlockSize);
                zigzag.Clear();
                zigzag[0] = BinaryPrimitives.ReadUInt16LittleEndian(dc[(2 * (c * blocks + block))..]);
                int last = Expand(ref rest.Ac, zigzag);
                if (last < 0) return false;
                if (last == 0) d.Fill((float)BitConverter.UInt16BitsToHalf(zigzag[0]) * 3.535536e-01f * 3.535536e-01f);
                else
                {
                    isConstant = false;
                    ReadOnlySpan<byte> order = ZigZag;
                    halves.Clear();
                    for (int i = 0; i <= last; i++) halves[order[i]] = BitConverter.UInt16BitsToHalf(zigzag[i]);
                    TensorPrimitives.ConvertToSingle(halves, d);
                    InverseTransform(d, last < 2 ? 1 : last < 3 ? 2 : last < 9 ? 3 : last < 10 ? 4 : last < 20 ? 5 : last < 21 ? 6 : last < 35 ? 7 : 8);
                }
            }
            if (which.Length == 3) ToRgb(data);
            int x = block % across * 8, y = block / across * 8, w = Math.Min(8, first.Width - x), h = Math.Min(8, first.Height - y);
            for (int c = 0; c < which.Length; c++)
            {
                ExrPlane p = planes[which[c]];
                int bytes = p.Channel.Bytes, start = starts[which[c]] + y * p.RowBytes + x * bytes;
                ReadOnlySpan<float> d = data.Slice(c * BlockSize, BlockSize);
                if (isConstant) halves.Fill((Half)d[0]);
                else TensorPrimitives.ConvertToHalf(d, halves);
                for (int row = 0; row < h; row++)
                {
                    Span<byte> o = all.Slice(start + row * p.RowBytes, w * bytes);
                    ReadOnlySpan<Half> s = halves.Slice(row * 8, w);
                    for (int i = 0; i < s.Length; i++)
                    {
                        ushort v = BitConverter.HalfToUInt16Bits(s[i]);
                        if (toLinear is not null) v = toLinear[v];
                        if (bytes == 2) BinaryPrimitives.WriteUInt16LittleEndian(o[(2 * i)..], v);
                        else BinaryPrimitives.WriteSingleLittleEndian(o[(4 * i)..], (float)BitConverter.UInt16BitsToHalf(v));
                    }
                }
            }
        }
        return true;
    }

    /// <summary>unRleAc(): the index of the last coefficient that was stored, or -1 when there is no more data.</summary>
    private static int Expand(ref ReadOnlySpan<ushort> ac, scoped Span<ushort> block)
    {
        int last = 0, used = 0;
        for (int i = 1; i < BlockSize; used++)
        {
            if (used >= ac.Length) return -1;
            int v = ac[used];
            if (v == 0xff00) i = BlockSize;
            else if (v >> 8 == 0xff) i += v & 0xff;
            else block[last = i++] = (ushort)v;
        }
        ac = ac[used..];
        return last;
    }

    /// <summary>Position in the block of the coefficients in the order of the file.</summary>
    private static ReadOnlySpan<byte> ZigZag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    /// <summary>
    /// The inverse cosine transform with the order of operations of the AVX version of the library, which decides about the last
    /// bit. Rows from <paramref name="rows"/> on are zero.
    /// </summary>
    private static void InverseTransform(Span<float> d, int rows)
    {
        Vector128<float> e0 = Vector128.Create(3.535536e-01f), e1 = Vector128.Create(4.619398e-01f, 1.913422e-01f, -1.913422e-01f, -4.619398e-01f),
            e2 = Vector128.Create(3.535536e-01f, -3.535536e-01f, -3.535536e-01f, 3.535536e-01f), e3 = Vector128.Create(1.913422e-01f, -4.619398e-01f, 4.619398e-01f, -1.913422e-01f),
            o0 = Vector128.Create(4.903927e-01f, 4.157349e-01f, 2.777855e-01f, 9.754573e-02f), o1 = Vector128.Create(4.157349e-01f, -9.754573e-02f, -4.903927e-01f, -2.777855e-01f),
            o2 = Vector128.Create(2.777855e-01f, -4.903927e-01f, 9.754573e-02f, 4.157349e-01f), o3 = Vector128.Create(9.754573e-02f, -2.777855e-01f, 4.157349e-01f, -4.903927e-01f);
        for (int y = 0; y < rows; y++)
        {
            Span<float> r = d.Slice(8 * y, 8);
            Vector128<float> even = e0 * r[0] + e1 * r[2] + (e2 * r[4] + e3 * r[6]), odd = o0 * r[1] + o1 * r[3] + (o2 * r[5] + o3 * r[7]);
            (even + odd).CopyTo(r);
            Vector128.Shuffle(even - odd, Vector128.Create(3, 2, 1, 0)).CopyTo(r[4..]);
        }
        Vector256<float> r0 = Vector256.Create<float>(d), a = Vector256.Create(3.535536e-01f);
        if (rows == 1)
        {
            r0 *= a;
            for (int y = 0; y < 8; y++) r0.CopyTo(d[(8 * y)..]);
            return;
        }
        Vector256<float> r1 = Row(d, 1), r2 = Row(d, 2), r3 = Row(d, 3), r4 = Row(d, 4), r5 = Row(d, 5), r6 = Row(d, 6), r7 = Row(d, 7);
        const float K1 = 4.903927e-01f, K3 = 4.157349e-01f, K5 = 2.777855e-01f, K7 = 9.754573e-02f, K2 = 4.619398e-01f, K6 = 1.913422e-01f;
        Vector256<float> s0 = r1 * K1 + r3 * K3 + (r5 * K5 + r7 * K7), s1 = r1 * K3 - (r3 * K7 + r5 * K1) - r7 * K5;
        Vector256<float> s2 = r1 * K5 - r3 * K1 + r5 * K7 + r7 * K3, s3 = r1 * K7 + r5 * K3 - (r3 * K5 + r7 * K1);
        r0 *= a;
        r4 *= a;
        Vector256<float> sum = r0 + r4, difference = r0 - r4, b = r2 * K2 + r6 * K6, c = r2 * K6 - r6 * K2;
        Vector256<float> t0 = sum + b, t1 = difference + c, t2 = difference - c, t3 = sum - b;
        (t0 + s0).CopyTo(d);
        (t1 + s1).CopyTo(d[8..]);
        (t2 + s2).CopyTo(d[16..]);
        (t3 + s3).CopyTo(d[24..]);
        (t3 - s3).CopyTo(d[32..]);
        (t2 - s2).CopyTo(d[40..]);
        (t1 - s1).CopyTo(d[48..]);
        (t0 - s0).CopyTo(d[56..]);
    }

    private static Vector256<float> Row(ReadOnlySpan<float> d, int y) => Vector256.Create(d.Slice(8 * y, 8));

    /// <summary>csc709Inverse64().</summary>
    private static void ToRgb(Span<float> data)
    {
        Span<float> r = data[..BlockSize], g = data.Slice(BlockSize, BlockSize), b = data.Slice(2 * BlockSize, BlockSize);
        for (int i = 0; i < BlockSize; i += 8)
        {
            Vector256<float> y = Vector256.Create<float>(r[i..]), u = Vector256.Create<float>(g[i..]), v = Vector256.Create<float>(b[i..]);
            (y + v * 1.5747f).CopyTo(r[i..]);
            (u * -0.1873f + y + v * -0.4682f).CopyTo(g[i..]);
            (u * 1.8556f + y).CopyTo(b[i..]);
        }
    }

    // ---- Encoding ----------------------------------------------------------------------------------------------------

    /// <summary>All channels are halves, as the writer of the original stores nothing else.</summary>
    public static void Encode(ReadOnlySpan<ExrPlane> planes, int y, int lines, ReadOnlySpan<byte> input, PooledBufferWriter output)
    {
        (Scheme[] schemes, List<int[]> triples) = Classify(planes, s_rules);
        int start = output.WrittenCount, total = input.Length, blocks = 0;
        output.GetSpan(HeaderFields * 8 + 2).Slice(0, HeaderFields * 8 + 2).Clear();
        output.Advance(HeaderFields * 8 + 2);
        foreach (Rule rule in s_rules)
        {
            bool isRelevant = false;
            foreach (ExrPlane p in planes) isRelevant |= rule.Matches(Split(p.Channel.Name).Suffix, p.Channel.Type);
            if (!isRelevant) continue;
            output.Write(rule.Suffix);
            output.WriteByte(0);
            output.WriteByte(rule.Color + 1 << 4 | (int)rule.Scheme << 2 | (rule.IgnoresCase ? 1 : 0));
            output.WriteByte((int)rule.Type);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(output.MutableWrittenSpan[(start + HeaderFields * 8)..], (ushort)(output.WrittenCount - start - HeaderFields * 8));
        for (int i = 0; i < planes.Length; i++) if (schemes[i] == Scheme.Dct) blocks += Blocks(planes[i]);
        byte[] planar = ArrayPool<byte>.Shared.Rent(total), rle = ArrayPool<byte>.Shared.Rent(total), dc = ArrayPool<byte>.Shared.Rent(2 * blocks);
        ushort[] ac = ArrayPool<ushort>.Shared.Rent(blocks * (BlockSize - 1));
        try
        {
            ExrCodecs.ToPlanes(planes, y, lines, input, planar.AsSpan(0, total));
            Span<int> starts = stackalloc int[planes.Length];
            for (int i = 1; i < starts.Length; i++) starts[i] = starts[i - 1] + planes[i - 1].Bytes;
            int acCount = 0, dcCount = 0, rleCount = 0;
            foreach (int[] t in triples)
            {
                acCount += EncodeDct(planes, t, starts, planar, ToNonlinear, ac.AsSpan(acCount), dc.AsSpan(2 * dcCount));
                dcCount += 3 * Blocks(planes[t[0]]);
                foreach (int i in t) starts[i] = -1;
            }
            for (int i = 0; i < planes.Length; i++)
            {
                if (starts[i] < 0) continue;
                ReadOnlySpan<byte> plane = planar.AsSpan(starts[i], planes[i].Bytes);
                if (schemes[i] == Scheme.Dct)
                {
                    acCount += EncodeDct(planes, [i], starts, planar, planes[i].Channel.Linear ? null : ToNonlinear, ac.AsSpan(acCount), dc.AsSpan(2 * dcCount));
                    dcCount += Blocks(planes[i]);
                }
                else
                {
                    int count = plane.Length / 2;
                    Planes.Extract(plane, rle.AsSpan(rleCount, count), 0, 2, 1);
                    Planes.Extract(plane, rle.AsSpan(rleCount + count, count), 1, 2, 1);
                    rleCount += plane.Length;
                }
            }
            Span<long> header = stackalloc long[HeaderFields];
            header.Clear();
            header[0] = Version;
            int at = output.WrittenCount;
            if (acCount > 0) ExrHuffman.Encode(ac.AsSpan(0, acCount), output);
            header[3] = output.WrittenCount - at;
            at = output.WrittenCount;
            if (dcCount > 0) ExrCodecs.EncodeBytes(dc.AsSpan(0, 2 * dcCount), output, ExrCodecs.ZipLevel);
            header[4] = output.WrittenCount - at;
            at = output.WrittenCount;
            if (rleCount > 0)
            {
                using PooledBufferWriter runs = new(rleCount);
                ExrCodecs.PackRuns(rle.AsSpan(0, rleCount), runs);
                Deflater.Compress(runs.WrittenSpan, 9, output);
                header[5] = output.WrittenCount - at;
                header[6] = runs.WrittenCount;
                header[7] = rleCount;
            }
            header[8] = acCount;
            header[9] = dcCount;
            for (int i = 0; i < header.Length; i++) BinaryPrimitives.WriteInt64LittleEndian(output.MutableWrittenSpan[(start + 8 * i)..], header[i]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planar);
            ArrayPool<byte>.Shared.Return(rle);
            ArrayPool<byte>.Shared.Return(dc);
            ArrayPool<ushort>.Shared.Return(ac);
        }
    }

    /// <summary>The quantisation tables of JPEG over their least element, times the base error.</summary>
    private static readonly float[] s_lumaErrors = Errors(10,
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ]);

    private static readonly float[] s_chromaErrors = Errors(17,
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ]);

    private static float[] Errors(int least, int[] table) => Array.ConvertAll(table, v => CompressionLevel / 100000f * ((float)v / least));

    /// <summary>Appends the coefficients of one channel or of three that belong together. Returns how many AC values there are.</summary>
    private static int EncodeDct(ReadOnlySpan<ExrPlane> planes, ReadOnlySpan<int> which, ReadOnlySpan<int> starts, ReadOnlySpan<byte> all, ushort[]? toNonlinear, Span<ushort> ac, Span<byte> dc)
    {
        ExrPlane p = planes[which[0]];
        int across = (p.Width + 7) / 8, down = (p.Height + 7) / 8, blocks = across * down, count = 0;
        Span<float> data = stackalloc float[3 * BlockSize];
        Span<Half> halves = stackalloc Half[BlockSize];
        Span<ushort> zigzag = stackalloc ushort[BlockSize];
        for (int block = 0; block < blocks; block++)
        {
            int x0 = block % across * 8, y0 = block / across * 8;
            for (int c = 0; c < which.Length; c++)
            {
                for (int y = 0; y < 8; y++)
                {
                    ReadOnlySpan<byte> row = all.Slice(starts[which[c]] + Mirror(y0 + y, p.Height) * p.RowBytes, p.RowBytes);
                    for (int x = 0; x < 8; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(row[(2 * Mirror(x0 + x, p.Width))..]);
                        halves[8 * y + x] = BitConverter.UInt16BitsToHalf(toNonlinear is null ? v : toNonlinear[v]);
                    }
                }
                TensorPrimitives.ConvertToSingle(halves, data[(c * BlockSize)..]);
            }
            if (which.Length == 3) ToLumaChroma(data);
            for (int c = 0; c < which.Length; c++)
            {
                Span<float> d = data.Slice(c * BlockSize, BlockSize);
                ForwardTransform(d);
                TensorPrimitives.ConvertToHalf(d, halves);
                float[] errors = c == 0 ? s_lumaErrors : s_chromaErrors;
                ReadOnlySpan<byte> order = ZigZag;
                for (int i = 0; i < BlockSize; i++) zigzag[i] = Quantize(halves[order[i]], errors[order[i]]);
                BinaryPrimitives.WriteUInt16LittleEndian(dc[(2 * (c * blocks + block))..], zigzag[0]);
                count += PackZeros(zigzag, ac[count..]);
            }
        }
        return count;

        static int Mirror(int v, int size)
        {
            if (v >= size) v = size - (v - (size - 1));
            return v < 0 ? size - 1 : v;
        }
    }

    /// <summary>rleAc().</summary>
    private static int PackZeros(ReadOnlySpan<ushort> block, Span<ushort> ac)
    {
        int n = 0;
        for (int i = 1; i < BlockSize;)
        {
            int run = 1;
            if (block[i] == 0) while (i + run < BlockSize && block[i + run] == 0) run++;
            ac[n++] = run == 1 ? block[i] : i + run == BlockSize ? (ushort)0xff00 : (ushort)(0xff00 | run);
            i += run;
        }
        return n;
    }

    /// <summary>The value with the fewest bits set that is close enough.</summary>
    private static ushort Quantize(Half value, float tolerance)
    {
        ushort bits = BitConverter.HalfToUInt16Bits(value);
        if (!Half.IsFinite(value)) return bits;
        float v = (float)value;
        (int[] offsets, ushort[] closest) = Closest;
        foreach (ushort candidate in closest.AsSpan(offsets[bits], BitOperations.PopCount(bits)))
            if (Math.Abs((float)BitConverter.UInt16BitsToHalf(candidate) - v) < tolerance) return candidate;
        return bits;
    }

    private static void ToLumaChroma(Span<float> data)
    {
        Span<float> r = data[..BlockSize], g = data.Slice(BlockSize, BlockSize), b = data.Slice(2 * BlockSize, BlockSize);
        for (int i = 0; i < BlockSize; i += 8)
        {
            Vector256<float> x = Vector256.Create<float>(r[i..]), y = Vector256.Create<float>(g[i..]), z = Vector256.Create<float>(b[i..]);
            (x * 0.2126f + y * 0.7152f + z * 0.0722f).CopyTo(r[i..]);
            (x * -0.1146f - y * 0.3854f + z * 0.5f).CopyTo(g[i..]);
            (x * 0.5f - y * 0.4542f - z * 0.0458f).CopyTo(b[i..]);
        }
    }

    /// <summary>dctForward8x8(): the columns, then the rows.</summary>
    private static void ForwardTransform(Span<float> d)
    {
        const float C4 = .70710678f, C1 = .490392640f, C2 = .461939770f, C3 = .415734810f, C5 = .277785120f, C6 = .191341720f, C7 = .097545161f;
        Vector256<float> r0 = Row(d, 0), r1 = Row(d, 1), r2 = Row(d, 2), r3 = Row(d, 3), r4 = Row(d, 4), r5 = Row(d, 5), r6 = Row(d, 6), r7 = Row(d, 7);
        for (int pass = 0; pass < 2; pass++)
        {
            Vector256<float> a0 = r0 + r7, a1 = r1 + r2, a3 = r3 + r4, a5 = r5 + r6, a7 = r0 - r7, a2 = r1 - r2, a4 = r3 - r4, a6 = r5 - r6;
            Vector256<float> k0 = (a0 + a3) * C4, k1 = (a1 + a5) * C4;
            r0 = (k0 + k1) * .5f;
            r4 = (k0 - k1) * .5f;
            k0 = a2 - a6;
            k1 = a0 - a3;
            r2 = k0 * C6 + k1 * C2;
            r6 = k1 * C6 - k0 * C2;
            k0 = (a1 - a5) * C4;
            k1 = (a2 + a6) * -C4;
            Vector256<float> x = a7 - k0, y = a4 + k1;
            r3 = x * C3 - y * C5;
            r5 = x * C5 + y * C3;
            x = a7 + k0;
            y = k1 - a4;
            r1 = x * C1 - y * C7;
            r7 = x * C7 + y * C1;
            r0.CopyTo(d);
            r1.CopyTo(d[8..]);
            r2.CopyTo(d[16..]);
            r3.CopyTo(d[24..]);
            r4.CopyTo(d[32..]);
            r5.CopyTo(d[40..]);
            r6.CopyTo(d[48..]);
            r7.CopyTo(d[56..]);
            for (int i = 0; i < 8; i++) for (int j = i + 1; j < 8; j++) (d[8 * i + j], d[8 * j + i]) = (d[8 * j + i], d[8 * i + j]);
            if (pass == 1) return;
            (r0, r1, r2, r3, r4, r5, r6, r7) = (Row(d, 0), Row(d, 1), Row(d, 2), Row(d, 3), Row(d, 4), Row(d, 5), Row(d, 6), Row(d, 7));
        }
    }

    // ---- Tables ------------------------------------------------------------------------------------------------------

    private static ushort[]? s_toLinear, s_toNonlinear;
    private static (int[] Offsets, ushort[] Values)? s_closest;
    private static readonly Lock s_lock = new();

    /// <summary>A scale on which steps look about equal: a power below 1, a logarithm above.</summary>
    internal static ushort[] ToNonlinear => s_toNonlinear ??= Table(static v => v <= 1 ? Math.Pow(v, 1f / 2.2f) : Math.Log(v) / Math.Log(LogBase) + 1.0);

    internal static ushort[] ToLinear => s_toLinear ??= Table(static v => v <= 1 ? MathF.Pow(v, 2.2f) : MathF.Pow(LogBase, (float)(v - 1.0)));

    private static readonly float LogBase = (float)Math.Pow(2.7182818, 2.2);

    private static ushort[] Table(Func<float, double> f)
    {
        ushort[] table = new ushort[1 << 16];
        for (int i = 1; i < table.Length; i++)
        {
            Half h = BitConverter.UInt16BitsToHalf((ushort)i);
            if (Half.IsFinite(h)) table[i] = BitConverter.HalfToUInt16Bits((Half)(float)(((float)h < 0 ? -1f : 1f) * f(Math.Abs((float)h))));
        }
        return table;
    }

    /// <summary>
    /// For every half with n bits set, the closest halves with 0, 1, ... n - 1 bits set; of two that are equally close the one
    /// with the lower bit pattern.
    /// </summary>
    private static (int[] Offsets, ushort[] Values) Closest
    {
        get
        {
            if (s_closest is { } known) return known;
            lock (s_lock) return s_closest ??= FindClosest();
        }
    }

    internal static (int[] Offsets, ushort[] Values) FindClosest()
    {
        const int Count = 1 << 16;
        int[] offsets = new int[Count];
        int total = 0;
        for (int i = 0; i < Count; i++)
        {
            offsets[i] = total;
            total += BitOperations.PopCount((uint)i);
        }
        ushort[] values = new ushort[total];
        // Finite halves in ascending order, so that the neighbours with n bits set are found in passing.
        ushort[] sorted = new ushort[2 * 0x7c00];
        for (int i = 0; i < 0x7c00; i++) (sorted[0x7c00 - 1 - i], sorted[0x7c00 + i]) = ((ushort)(0x8000 | i), (ushort)i);
        Span<int> below = stackalloc int[17];
        for (int direction = 0; direction < 2; direction++)
        {
            below.Fill(-1);
            for (int k = 0; k < sorted.Length; k++)
            {
                ushort v = sorted[direction == 0 ? k : sorted.Length - 1 - k];
                int bits = BitOperations.PopCount(v);
                for (int n = 0; n < bits; n++)
                {
                    if (below[n] < 0) continue;
                    ref ushort best = ref values[offsets[v] + n];
                    ushort candidate = (ushort)below[n];
                    if (direction == 0) best = candidate;
                    else if (!HasBelow(v, best, n) || IsCloser(v, candidate, best)) best = candidate;
                }
                below[bits] = v;
            }
        }
        // From -1 down the difference to the least positive number rounds to that from zero, and that number comes first.
        for (int v = 0xbc00; v < 0xfc00; v++) if (values[offsets[v] + 1] == 0x8000) values[offsets[v] + 1] = 1;
        return (offsets, values);

        // Whether the first pass found something: a zero stands for nothing unless zero itself was meant.
        static bool HasBelow(ushort v, ushort best, int n) => BitOperations.PopCount(best) == n && Value(best) <= Value(v);

        static bool IsCloser(ushort v, ushort a, ushort b)
        {
            float da = Math.Abs(Value(a) - Value(v)), db = Math.Abs(Value(b) - Value(v));
            return da < db || da == db && a < b;
        }

        static float Value(ushort h) => (float)BitConverter.UInt16BitsToHalf(h);
    }
}
