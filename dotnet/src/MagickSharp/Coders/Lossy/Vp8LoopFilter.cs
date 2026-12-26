using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>The deblocking filters of VP8, 16 pixels of an edge at a time; follows dsp/dec_sse2.c.</summary>
internal static class Vp8LoopFilter
{
    /// <summary>Filter parameters of a macroblock; no filtering when the limit is 0.</summary>
    internal readonly record struct Strength(byte Limit, byte InnerLimit, byte HighVariance);

    private static Vector128<byte> SignBit { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector128.Create((byte)0x80); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Difference(Vector128<byte> a, Vector128<byte> b)
        => Vector128.SubtractSaturate(a, b) | Vector128.SubtractSaturate(b, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AtMost(Vector128<byte> v, int limit)
        => Vector128.Equals(Vector128.Min(v, Vector128.Create((byte)limit)), v);

    /// <summary>Signed x >> 3 per byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> Shift3(Vector128<sbyte> v)
        => ((v.AsUInt16() >>> 3).AsByte() & Vector128.Create((byte)0x1F) ^ Vector128.Create((byte)0x10)).AsSByte() - Vector128.Create((sbyte)0x10);

    /// <summary>4 |p0 - q0| + |p1 - q1| &lt;= 2 threshold + 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> NeedsFilter(Vector128<byte> p1, Vector128<byte> p0, Vector128<byte> q0, Vector128<byte> q1, int threshold)
    {
        Vector128<byte> half = (Difference(p1, q1).AsUInt16() >>> 1).AsByte() & Vector128.Create((byte)0x7F);
        Vector128<byte> d = Difference(p0, q0);
        return AtMost(Vector128.AddSaturate(Vector128.AddSaturate(d, d), half), threshold);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Simple(ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, ref Vector128<byte> q1, int threshold)
    {
        Vector128<byte> mask = NeedsFilter(p1, p0, q0, q1, threshold), sign = SignBit;
        Vector128<sbyte> ps = (p0 ^ sign).AsSByte(), qs = (q0 ^ sign).AsSByte();
        Vector128<sbyte> a = BaseDelta((p1 ^ sign).AsSByte(), ps, qs, (q1 ^ sign).AsSByte()) & mask.AsSByte();
        Adjust(ref ps, ref qs, a);
        (p0, q0) = (ps.AsByte() ^ sign, qs.AsByte() ^ sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> BaseDelta(Vector128<sbyte> p1, Vector128<sbyte> p0, Vector128<sbyte> q0, Vector128<sbyte> q1)
    {
        Vector128<sbyte> d = Vector128.SubtractSaturate(q0, p0), a = Vector128.SubtractSaturate(p1, q1);
        return Vector128.AddSaturate(d, Vector128.AddSaturate(d, Vector128.AddSaturate(a, d)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Adjust(ref Vector128<sbyte> p0, ref Vector128<sbyte> q0, Vector128<sbyte> a)
    {
        q0 = Vector128.SubtractSaturate(q0, Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)4))));
        p0 = Vector128.AddSaturate(p0, Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)3))));
    }

    /// <summary>Filter for edges inside a macroblock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inner(ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0, ref Vector128<byte> q1,
        Vector128<byte> mask, int highVariance)
    {
        Vector128<byte> sign = SignBit;
        Vector128<sbyte> smooth = AtMost(Vector128.Max(Difference(p1, p0), Difference(q1, q0)), highVariance).AsSByte();
        Vector128<sbyte> p1s = (p1 ^ sign).AsSByte(), p0s = (p0 ^ sign).AsSByte(), q0s = (q0 ^ sign).AsSByte(), q1s = (q1 ^ sign).AsSByte();
        Vector128<sbyte> d = Vector128.SubtractSaturate(q0s, p0s);
        Vector128<sbyte> a = Vector128.AndNot(Vector128.SubtractSaturate(p1s, q1s), smooth);
        a = Vector128.AddSaturate(Vector128.AddSaturate(Vector128.AddSaturate(a, d), d), d) & mask.AsSByte();
        Vector128<sbyte> a1 = Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)4)));
        p0s = Vector128.AddSaturate(p0s, Shift3(Vector128.AddSaturate(a, Vector128.Create((sbyte)3))));
        q0s = Vector128.SubtractSaturate(q0s, a1);
        // (a1 + 1) >> 1, where a1 is within -16..15.
        Vector128<sbyte> b = a1 + Vector128.Create((sbyte)33);
        Vector128<sbyte> a3 = ((b.AsUInt16() >>> 1).AsByte() & Vector128.Create((byte)0x7F)).AsSByte() - Vector128.Create((sbyte)16) & smooth;
        q1 = Vector128.SubtractSaturate(q1s, a3).AsByte() ^ sign;
        p1 = Vector128.AddSaturate(p1s, a3).AsByte() ^ sign;
        (p0, q0) = (p0s.AsByte() ^ sign, q0s.AsByte() ^ sign);
    }

    /// <summary>Filter for edges between macroblocks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Outer(ref Vector128<byte> p2, ref Vector128<byte> p1, ref Vector128<byte> p0, ref Vector128<byte> q0,
        ref Vector128<byte> q1, ref Vector128<byte> q2, Vector128<byte> mask, int highVariance)
    {
        Vector128<byte> sign = SignBit;
        Vector128<sbyte> smooth = AtMost(Vector128.Max(Difference(p1, p0), Difference(q1, q0)), highVariance).AsSByte();
        Vector128<sbyte> p2s = (p2 ^ sign).AsSByte(), p1s = (p1 ^ sign).AsSByte(), p0s = (p0 ^ sign).AsSByte();
        Vector128<sbyte> q0s = (q0 ^ sign).AsSByte(), q1s = (q1 ^ sign).AsSByte(), q2s = (q2 ^ sign).AsSByte();
        Vector128<sbyte> a = BaseDelta(p1s, p0s, q0s, q1s) & mask.AsSByte();
        Adjust(ref p0s, ref q0s, Vector128.AndNot(a, smooth));
        a &= smooth;
        Vector128<short> nine = Vector128.Create((short)9), round = Vector128.Create((short)63);
        Vector128<short> low = Vector128.WidenLower(a) * nine, high = Vector128.WidenUpper(a) * nine;
        Vector128<short> l = low + round, h = high + round;
        Vector128<sbyte> d = Vector128.Narrow(l >> 7, h >> 7);
        p2 = Vector128.AddSaturate(p2s, d).AsByte() ^ sign;
        q2 = Vector128.SubtractSaturate(q2s, d).AsByte() ^ sign;
        (l, h) = (l + low, h + high);
        d = Vector128.Narrow(l >> 7, h >> 7);
        p1 = Vector128.AddSaturate(p1s, d).AsByte() ^ sign;
        q1 = Vector128.SubtractSaturate(q1s, d).AsByte() ^ sign;
        (l, h) = (l + low, h + high);
        d = Vector128.Narrow(l >> 7, h >> 7);
        p0 = Vector128.AddSaturate(p0s, d).AsByte() ^ sign;
        q0 = Vector128.SubtractSaturate(q0s, d).AsByte() ^ sign;
    }

    /// <summary>The eight pixels across an edge, 16 times.</summary>
    [InlineArray(8)]
    private struct Lines
    {
        private Vector128<byte> _first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Mask(in Lines v, int threshold, int inner)
    {
        Vector128<byte> m = Vector128.Max(Vector128.Max(Difference(v[0], v[1]), Difference(v[1], v[2])), Difference(v[2], v[3]));
        m = Vector128.Max(m, Vector128.Max(Vector128.Max(Difference(v[7], v[6]), Difference(v[6], v[5])), Difference(v[5], v[4])));
        return AtMost(m, inner) & NeedsFilter(v[2], v[3], v[4], v[5], threshold);
    }

    // ---- Edges in planes ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ReadOnlySpan<byte> s, int at) => Vector128.Create(s.Slice(at, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load2(ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int at)
        => Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(u[at..]), BinaryPrimitives.ReadUInt64LittleEndian(v[at..])).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2(Vector128<byte> x, Span<byte> u, Span<byte> v, int at)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(u[at..], x.AsUInt64().GetElement(0));
        BinaryPrimitives.WriteUInt64LittleEndian(v[at..], x.AsUInt64().GetElement(1));
    }

    /// <summary>Filters a macroblock with the simple filter, which leaves chroma alone.</summary>
    internal static void Simple(Span<byte> plane, int at, int stride, Strength s, bool inner, bool left, bool top)
    {
        if (s.Limit == 0) return;
        for (int x = left ? 0 : 4; x < 16; x += 4)
        {
            if (x > 0 && !inner) break;
            Lines v = default;
            LoadColumns(plane, plane, at + x - 4, at + x - 4 + 8 * stride, stride, ref v);
            Simple(ref v[2], ref v[3], ref v[4], ref v[5], x == 0 ? s.Limit + 4 : s.Limit);
            StoreColumns(plane, plane, at + x - 4, at + x - 4 + 8 * stride, stride, v);
        }
        for (int y = top ? 0 : 4; y < 16; y += 4)
        {
            if (y > 0 && !inner) break;
            int e = at + y * stride;
            Vector128<byte> p1 = Load(plane, e - 2 * stride), p0 = Load(plane, e - stride), q0 = Load(plane, e), q1 = Load(plane, e + stride);
            Simple(ref p1, ref p0, ref q0, ref q1, y == 0 ? s.Limit + 4 : s.Limit);
            p0.CopyTo(plane.Slice(e - stride, 16));
            q0.CopyTo(plane.Slice(e, 16));
        }
    }

    /// <summary>Filters a macroblock with the normal filter: left edge, inner columns, top edge, inner rows.</summary>
    internal static void Normal(Span<byte> yPlane, Span<byte> u, Span<byte> v, int yAt, int uvAt, int yStride, int uvStride,
        Strength s, bool inner, bool left, bool top)
    {
        if (s.Limit == 0) return;
        if (left)
        {
            Columns(yPlane, yPlane, yAt - 4, yAt - 4 + 8 * yStride, yStride, s.Limit + 4, s, true);
            Columns(u, v, uvAt - 4, uvAt - 4, uvStride, s.Limit + 4, s, true);
        }
        if (inner)
        {
            for (int x = 0; x < 12; x += 4) Columns(yPlane, yPlane, yAt + x, yAt + x + 8 * yStride, yStride, s.Limit, s, false);
            Columns(u, v, uvAt, uvAt, uvStride, s.Limit, s, false);
        }
        if (top)
        {
            Rows(yPlane, yAt, yStride, s.Limit + 4, s, true);
            RowsChroma(u, v, uvAt, uvStride, s.Limit + 4, s, true);
        }
        if (inner)
        {
            for (int y = 4; y < 16; y += 4) Rows(yPlane, yAt + y * yStride, yStride, s.Limit, s, false);
            RowsChroma(u, v, uvAt + 4 * uvStride, uvStride, s.Limit, s, false);
        }
    }

    private static void Rows(Span<byte> plane, int at, int stride, int threshold, Strength s, bool outer)
    {
        Lines v = default;
        for (int i = 0; i < 8; i++) v[i] = Load(plane, at + (i - 4) * stride);
        Vector128<byte> mask = Mask(v, threshold, s.InnerLimit);
        if (mask == Vector128<byte>.Zero) return;
        if (outer)
        {
            Outer(ref v[1], ref v[2], ref v[3], ref v[4], ref v[5], ref v[6], mask, s.HighVariance);
            v[1].CopyTo(plane.Slice(at - 3 * stride, 16));
            v[6].CopyTo(plane.Slice(at + 2 * stride, 16));
        }
        else Inner(ref v[2], ref v[3], ref v[4], ref v[5], mask, s.HighVariance);
        v[2].CopyTo(plane.Slice(at - 2 * stride, 16));
        v[3].CopyTo(plane.Slice(at - stride, 16));
        v[4].CopyTo(plane.Slice(at, 16));
        v[5].CopyTo(plane.Slice(at + stride, 16));
    }

    private static void RowsChroma(Span<byte> u, Span<byte> w, int at, int stride, int threshold, Strength s, bool outer)
    {
        Lines v = default;
        for (int i = 0; i < 8; i++) v[i] = Load2(u, w, at + (i - 4) * stride);
        Vector128<byte> mask = Mask(v, threshold, s.InnerLimit);
        if (mask == Vector128<byte>.Zero) return;
        if (outer) Outer(ref v[1], ref v[2], ref v[3], ref v[4], ref v[5], ref v[6], mask, s.HighVariance);
        else Inner(ref v[2], ref v[3], ref v[4], ref v[5], mask, s.HighVariance);
        for (int i = 1; i < 7; i++) Store2(v[i], u, w, at + (i - 4) * stride);
    }

    /// <summary>A vertical edge: eight rows of <paramref name="a"/> and eight rows of <paramref name="b"/>.</summary>
    private static void Columns(Span<byte> a, Span<byte> b, int atA, int atB, int stride, int threshold, Strength s, bool outer)
    {
        Lines v = default;
        LoadColumns(a, b, atA, atB, stride, ref v);
        Vector128<byte> mask = Mask(v, threshold, s.InnerLimit);
        if (mask == Vector128<byte>.Zero) return;
        if (outer) Outer(ref v[1], ref v[2], ref v[3], ref v[4], ref v[5], ref v[6], mask, s.HighVariance);
        else Inner(ref v[2], ref v[3], ref v[4], ref v[5], mask, s.HighVariance);
        StoreColumns(a, b, atA, atB, stride, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ZipLow(Vector128<byte> a, Vector128<byte> b) => Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : (Vector128.WidenLower(a) | Vector128.WidenLower(b) << 8).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ZipHigh(Vector128<byte> a, Vector128<byte> b) => Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : (Vector128.WidenUpper(a) | Vector128.WidenUpper(b) << 8).AsByte();

    /// <summary>Transposes 16 rows of 8 pixels into 8 vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadColumns(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int atA, int atB, int stride, ref Lines v)
    {
        Half(a, atA, stride, out Vector128<int> a0, out Vector128<int> a1, out Vector128<int> a2, out Vector128<int> a3);
        Half(b, atB, stride, out Vector128<int> b0, out Vector128<int> b1, out Vector128<int> b2, out Vector128<int> b3);
        v[0] = Vector128.Create(a0.GetLower(), b0.GetLower()).AsByte();
        v[1] = Vector128.Create(a0.GetUpper(), b0.GetUpper()).AsByte();
        v[2] = Vector128.Create(a1.GetLower(), b1.GetLower()).AsByte();
        v[3] = Vector128.Create(a1.GetUpper(), b1.GetUpper()).AsByte();
        v[4] = Vector128.Create(a2.GetLower(), b2.GetLower()).AsByte();
        v[5] = Vector128.Create(a2.GetUpper(), b2.GetUpper()).AsByte();
        v[6] = Vector128.Create(a3.GetLower(), b3.GetLower()).AsByte();
        v[7] = Vector128.Create(a3.GetUpper(), b3.GetUpper()).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Row(ReadOnlySpan<byte> s, int at) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[at..])).AsByte();

        // Each result holds two columns of eight pixels.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Half(ReadOnlySpan<byte> s, int at, int stride, out Vector128<int> c0, out Vector128<int> c2, out Vector128<int> c4, out Vector128<int> c6)
        {
            Vector128<short> r01 = ZipLow(Row(s, at), Row(s, at + stride)).AsInt16(), r23 = ZipLow(Row(s, at + 2 * stride), Row(s, at + 3 * stride)).AsInt16();
            Vector128<short> r45 = ZipLow(Row(s, at + 4 * stride), Row(s, at + 5 * stride)).AsInt16(), r67 = ZipLow(Row(s, at + 6 * stride), Row(s, at + 7 * stride)).AsInt16();
            Vector128<int> l0 = Vp8Predict.ZipLow(r01, r23).AsInt32(), h0 = Vp8Predict.ZipHigh(r01, r23).AsInt32();
            Vector128<int> l1 = Vp8Predict.ZipLow(r45, r67).AsInt32(), h1 = Vp8Predict.ZipHigh(r45, r67).AsInt32();
            (c0, c2, c4, c6) = (Vp8Predict.ZipLow(l0, l1), Vp8Predict.ZipHigh(l0, l1), Vp8Predict.ZipLow(h0, h1), Vp8Predict.ZipHigh(h0, h1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreColumns(Span<byte> a, Span<byte> b, int atA, int atB, int stride, in Lines v)
    {
        Half(a, atA, stride, ZipLow(v[0], v[1]).AsInt16(), ZipLow(v[2], v[3]).AsInt16(), ZipLow(v[4], v[5]).AsInt16(), ZipLow(v[6], v[7]).AsInt16());
        Half(b, atB, stride, ZipHigh(v[0], v[1]).AsInt16(), ZipHigh(v[2], v[3]).AsInt16(), ZipHigh(v[4], v[5]).AsInt16(), ZipHigh(v[6], v[7]).AsInt16());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Half(Span<byte> s, int at, int stride, Vector128<short> c01, Vector128<short> c23, Vector128<short> c45, Vector128<short> c67)
        {
            Vector128<int> l0 = Vp8Predict.ZipLow(c01, c23).AsInt32(), h0 = Vp8Predict.ZipHigh(c01, c23).AsInt32();
            Vector128<int> l1 = Vp8Predict.ZipLow(c45, c67).AsInt32(), h1 = Vp8Predict.ZipHigh(c45, c67).AsInt32();
            Pair(s, at, stride, Vp8Predict.ZipLow(l0, l1));
            Pair(s, at + 2 * stride, stride, Vp8Predict.ZipHigh(l0, l1));
            Pair(s, at + 4 * stride, stride, Vp8Predict.ZipLow(h0, h1));
            Pair(s, at + 6 * stride, stride, Vp8Predict.ZipHigh(h0, h1));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Pair(Span<byte> s, int at, int stride, Vector128<int> rows)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(s[at..], rows.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(s[(at + stride)..], rows.AsUInt64().GetElement(1));
        }
    }
}
