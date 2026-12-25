// Loop restoration of AV1, after dav1d's looprestoration_tmpl.c and lr_apply_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Rows above and below the stripes of 64 rows that restoration works on. They come from the picture before the directional
/// filter, and have to be kept because that picture is overwritten.
/// </summary>
internal sealed class Av1StripeEdges : IDisposable
{
    private const int Before = 16;

    private readonly ushort[]?[] _lines = new ushort[3][];
    private readonly int[] _strides = new int[3];

    public Av1StripeEdges(Av1Frame f)
    {
        int stripes = (f.Header.Height + 8 >> 6) + 1;
        for (int p = 0; p < (f.HasChroma ? 3 : 1); p++)
        {
            if (f.Restoration[p] is null) continue;
            int sx = p == 0 ? 0 : f.Sx;
            _strides[p] = Before + (f.Header.UpscaledWidth + sx >> sx) + 32;
            _lines[p] = ArrayPool<ushort>.Shared.Rent(_strides[p] * 4 * stripes);
        }
    }

    public ushort[] Lines(int plane) => _lines[plane]!;

    /// <summary>Index of a row at the upper end of a stripe: 0 and 1 above it, 2 and 3 its first ones.</summary>
    public int Offset(int plane, int stripe, int line) => (stripe * 4 + line) * _strides[plane] + Before;

    /// <summary>Keeps the rows around the stripes that begin within some superblock rows.</summary>
    public void Save(Av1Frame f, Av1Picture source, int y4, int rows4)
    {
        for (int stripe = Math.Max(1, y4 * 4 + 8 + 63 >> 6); stripe * 64 - 8 < Math.Min((y4 + rows4) * 4, f.Header.Height); stripe++)
            for (int p = 0; p < source.PlaneCount; p++)
            {
                if (_lines[p] is not { } lines) continue;
                int sx = p == 0 ? 0 : f.Sx, sy = p == 0 ? 0 : f.Sy, h = f.Header.Height + sy >> sy, w = f.Header.UpscaledWidth + sx >> sx;
                for (int i = 0; i < 4; i++)
                {
                    int y = Math.Min((stripe * 64 - 8 >> sy) - 2 + i, h - 1), at = Offset(p, stripe, i);
                    ReadOnlySpan<ushort> s = source.Planes[p].AsSpan(source.Origins[p] + y * source.Strides[p]);
                    Span<ushort> d = lines.AsSpan(at, w);
                    if (f.Header.SuperResolution)
                        Av1Superres.Row(s, f.Width4 * 4 >> sx, f.Header.Width + sx >> sx, d, (1 << source.BitDepth) - 1);
                    else s[..w].CopyTo(d);
                    Av1Restoration.Pad(lines, at, w);
                }
            }
    }

    public void Dispose()
    {
        foreach (ushort[]? a in _lines) if (a is not null) ArrayPool<ushort>.Shared.Return(a);
        Array.Clear(_lines);
    }
}

/// <summary>The Wiener and self-guided filters. Holds working memory: one per thread.</summary>
internal sealed class Av1Restoration
{
    private const int MaxUnit = 384, LineStride = MaxUnit + 32, StripeRows = 64;

    // Where the rows of a stripe are, from the third one above it on.
    private readonly ushort[][] _rowArrays = new ushort[StripeRows + 6][];
    private readonly int[] _rowOffsets = new int[StripeRows + 6];

    private ushort[]? _horizontal;
    private int[]? _box;

    /// <summary>Repeats the ends of a row on both sides.</summary>
    internal static void Pad(ushort[] a, int at, int w)
    {
        a.AsSpan(at - 4, 4).Fill(a[at]);
        a.AsSpan(at + w, 4).Fill(a[at + w - 1]);
    }

    /// <summary>Restores the stripes that end within some superblock rows, from one picture into another.</summary>
    internal void Run(Av1Frame f, Av1Picture source, Av1Picture target, Av1StripeEdges edges, int y4, int rows4)
    {
        bool lastRow = y4 + rows4 >= f.Height4;
        for (int p = 0; p < source.PlaneCount; p++)
        {
            if (f.Restoration[p] is not { } units) continue;
            int sy = p == 0 ? 0 : f.Sy, h = target.PlaneHeight(p), w = target.PlaneWidth(p);
            int log2 = f.Header.RestorationUnitLog2[p == 0 ? 0 : 1], columns = f.RestorationColumns[p];
            for (int stripe = y4 >> 4; lastRow || stripe < y4 + rows4 >> 4; stripe++)
            {
                int top = Math.Max(0, stripe * 64 - 8 >> sy), bottom = Math.Min(h, stripe * 64 + 56 >> sy), rows = bottom - top;
                if (rows <= 0) break;
                int unitRow = Math.Min(f.RestorationRows[p] - 1, (stripe * 64 >> sy) >> log2);
                Span<Av1RestorationUnit> row = units.AsSpan(unitRow * columns, columns);
                FindRows(source, p, edges, stripe, top, rows, bottom == h, w);
                for (int c = 0; c < columns; c++)
                {
                    int x = c << log2, n = (c == columns - 1 ? w : (c + 1) << log2) - x;
                    int at = target.Origins[p] + top * target.Strides[p] + x;
                    if (row[c].Type == 2) Wiener(x, n, rows, target.Planes[p], at, target.Strides[p], in row[c], source.BitDepth);
                    else if (row[c].Type == 3) SelfGuided(x, n, rows, target.Planes[p], at, target.Strides[p], in row[c], source.BitDepth);
                    else
                        for (int y = 0; y < rows; y++)
                            _rowArrays[y + 3].AsSpan(_rowOffsets[y + 3] + x, n).CopyTo(target.Planes[p].AsSpan(at + y * target.Strides[p]));
                }
            }
        }
    }

    private void FindRows(Av1Picture source, int p, Av1StripeEdges edges, int stripe, int top, int rows, bool last, int w)
    {
        int stride = source.Strides[p], first = source.Origins[p] + top * stride;
        for (int y = 0; y < rows; y++)
        {
            Pad(source.Planes[p], first + y * stride, w);
            (_rowArrays[y + 3], _rowOffsets[y + 3]) = (source.Planes[p], first + y * stride);
        }
        for (int i = 0; i < 3; i++)
        {
            (_rowArrays[i], _rowOffsets[i]) = stripe == 0 ? (source.Planes[p], first) : (edges.Lines(p), edges.Offset(p, stripe, i >> 1));
            (_rowArrays[rows + 3 + i], _rowOffsets[rows + 3 + i]) = last ? (source.Planes[p], first + (rows - 1) * stride)
                : (edges.Lines(p), edges.Offset(p, stripe + 1, 2 + (i + 1 >> 1)));
        }
    }

    private ReadOnlySpan<ushort> Source(int row, int x) => _rowArrays[row].AsSpan(_rowOffsets[row] + x);

    private void Wiener(int x, int w, int rows, ushort[] target, int at, int stride, in Av1RestorationUnit u, int depth)
    {
        ushort[] lines = _horizontal ??= new ushort[8 * LineStride];
        int roundH = depth == 12 ? 5 : 3, roundV = 14 - roundH, padded = w + 15 & ~15;
        int h3 = 128 - 2 * (u.H0 + u.H1 + u.H2), v3 = 128 - 2 * (u.V0 + u.V1 + u.V2);
        Vector256<short> h01 = Pair(u.H0, u.H1), h23 = Pair(u.H2, h3);
        Vector256<int> offsetH = Vector256.Create((1 << (depth + 6)) + (1 << (roundH - 1)));
        Vector256<ushort> limit = Vector256.Create((ushort)((1 << (depth + 8 - roundH)) - 1));
        for (int row = 0; row < rows + 6; row++)
        {
            ReadOnlySpan<ushort> s = Source(row, x - 3).Slice(0, padded + 6);
            Span<ushort> d = lines.AsSpan((row & 7) * LineStride, padded);
            for (int i = 0; i < d.Length; i += 16)
            {
                ReadOnlySpan<ushort> t = s.Slice(i, 22);
                Vector256<short> a = (Vector256.Create(t) + Vector256.Create(t[6..])).AsInt16();
                Vector256<short> b = (Vector256.Create(t[1..]) + Vector256.Create(t[5..])).AsInt16();
                Vector256<short> c = (Vector256.Create(t[2..]) + Vector256.Create(t[4..])).AsInt16(), e = Vector256.Create(t[3..]).AsInt16();
                Vector256<int> l = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(a, b), h01) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(c, e), h23);
                Vector256<int> h = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(a, b), h01) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(c, e), h23);
                Vector256.Min(PackUnsigned((l + offsetH) >> roundH, (h + offsetH) >> roundH), limit).CopyTo(d[i..]);
            }
            if (row < 6) continue;

            ReadOnlySpan<ushort> r0 = lines.AsSpan((row - 6 & 7) * LineStride, padded), r1 = lines.AsSpan((row - 5 & 7) * LineStride, padded);
            ReadOnlySpan<ushort> r2 = lines.AsSpan((row - 4 & 7) * LineStride, padded), r3 = lines.AsSpan((row - 3 & 7) * LineStride, padded);
            ReadOnlySpan<ushort> r4 = lines.AsSpan((row - 2 & 7) * LineStride, padded), r5 = lines.AsSpan((row - 1 & 7) * LineStride, padded);
            ReadOnlySpan<ushort> r6 = lines.AsSpan((row & 7) * LineStride, padded);
            Vector256<short> v00 = Pair(u.V0, u.V0), v11 = Pair(u.V1, u.V1), v22 = Pair(u.V2, u.V2), v31 = Pair(v3, 1 << (roundV - 2));
            Vector256<short> two = Vector256.Create((short)2);
            Vector256<int> offsetV = Vector256.Create(-(1 << (depth + roundV - 1)));
            Vector256<short> top = Vector256.Create((short)((1 << depth) - 1));
            Span<ushort> o = target.AsSpan(at + (row - 6) * stride, w);
            for (int i = 0; i < w; i += 16)
            {
                Vector256<short> a = Vector256.Create(r0[i..]).AsInt16(), b = Vector256.Create(r1[i..]).AsInt16(), c = Vector256.Create(r2[i..]).AsInt16(),
                    m = Vector256.Create(r3[i..]).AsInt16(), e = Vector256.Create(r4[i..]).AsInt16(), g = Vector256.Create(r5[i..]).AsInt16(),
                    h = Vector256.Create(r6[i..]).AsInt16();
                Vector256<int> lo = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(a, h), v00) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(b, g), v11)
                    + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(c, e), v22) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackLow(m, two), v31);
                Vector256<int> hi = CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(a, h), v00) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(b, g), v11)
                    + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(c, e), v22) + CodecSimd.MultiplyAddPairs(CodecSimd.UnpackHigh(m, two), v31);
                Vector256<short> v = CodecSimd.PackSigned((lo + offsetV) >> roundV, (hi + offsetV) >> roundV);
                Put(Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), top).AsUInt16(), o[i..]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Pair(int a, int b) => Vector256.Create(b << 16 | (a & 0xFFFF)).AsInt16();
    }

    /// <summary>packusdw within the lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> PackUnsigned(Vector256<int> a, Vector256<int> b)
    {
        if (Avx2.IsSupported) return Avx2.PackUnsignedSaturate(a, b);
        a = Vector256.Max(a, Vector256<int>.Zero);
        b = Vector256.Max(b, Vector256<int>.Zero);
        return Vector256.Create(Vector128.NarrowWithSaturation(a.GetLower().AsUInt32(), b.GetLower().AsUInt32()),
            Vector128.NarrowWithSaturation(a.GetUpper().AsUInt32(), b.GetUpper().AsUInt32()));
    }

    /// <summary>Stores the first values of a vector, all of them if there is room.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Vector256<ushort> v, Span<ushort> d)
    {
        if (d.Length >= 16) v.CopyTo(d);
        else
            for (int i = 0; i < d.Length; i++) d[i] = v.GetElement(i);
    }

    // Lines of the self-guided filter in _box: per radius (3x3 first) rings of 8 rows with the sums over neighbours in a
    // row, of the samples and of their squares; then rings of 4 rows with the weighted sums of A and B.
    private const int Rings = 2 * (2 * 8 + 4 * 4);

    private Span<int> Line(int radius, int kind, int row)
        => _box.AsSpan(((radius - 1) * (Rings / 2) + (kind < 2 ? kind * 8 + (row & 7) : 16 + (kind - 2) * 4 + (row & 3))) * LineStride, LineStride);

    private void SelfGuided(int x, int w, int rows, ushort[] target, int at, int stride, in Av1RestorationUnit u, int depth)
    {
        _box ??= new int[(Rings + 3) * LineStride];
        int s5 = Av1Tables.SgrParams[u.Set * 2], s3 = Av1Tables.SgrParams[u.Set * 2 + 1];
        int w0 = s5 != 0 ? u.W0 : 0, w1 = s3 != 0 ? 128 - u.W0 - u.W1 : 0;
        // Samples and squares of the row being summed, then the correction of the output row. Index 4 is the first column.
        Span<int> value = _box.AsSpan(Rings * LineStride, LineStride), square = _box.AsSpan((Rings + 1) * LineStride, LineStride);
        Span<int> sum = _box.AsSpan((Rings + 2) * LineStride, LineStride);
        // Row r of the stripe is row r + 3 here.
        for (int row = 0; row < rows + 6; row++)
        {
            ReadOnlySpan<ushort> s = Source(row, x - 4);
            for (int i = 0; i < w + 8; i += 8)
            {
                Vector256<int> v = Widen(s[i..]);
                v.CopyTo(value[i..]);
                (v * v).CopyTo(square[i..]);
            }
            if (s3 != 0)
            {
                Sum3(value, Line(1, 0, row), w);
                Sum3(square, Line(1, 1, row), w);
                // The box around the row before is complete.
                if (row >= 3 && row <= rows + 4) Box3(row - 1, w, s3, depth);
            }
            if (s5 != 0)
            {
                Sum5(value, Line(2, 0, row), w);
                Sum5(square, Line(2, 1, row), w);
                // Every other row, from the one above the stripe on.
                if (row >= 4 && (row & 1) == 0) Box5(row - 2, w, s5, depth);
            }
            // The row whose neighbours are all known now.
            if (row < 6) continue;
            int y = row - 3;
            s = Source(y, x);
            sum[..(w + 8)].Clear();
            if (s3 != 0) Smooth3(s, sum, y, w, w1);
            if (s5 != 0) Smooth5(s, sum, y, w, w0);
            Span<ushort> d = target.AsSpan(at + (row - 6) * stride, w);
            Vector256<int> half = Vector256.Create(1 << 10), most = Vector256.Create((1 << depth) - 1);
            for (int i = 0; i < w; i += 8)
            {
                Vector256<int> v = Widen(s[i..]) + ((Vector256.Create<int>(sum[i..]) + half) >> 11);
                v = Vector256.Min(Vector256.Max(v, Vector256<int>.Zero), most);
                Vector128<ushort> o = Vector128.Narrow(v.GetLower().AsUInt32(), v.GetUpper().AsUInt32());
                if (d.Length - i >= 8) o.CopyTo(d[i..]);
                else
                    for (int k = i; k < d.Length; k++) d[k] = o.GetElement(k - i);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(ReadOnlySpan<ushort> s)
    {
        Vector128<ushort> v = Vector128.Create(s);
        return Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt32();
    }

    // Sums are kept for the columns -1 to w, which are at 3 to w + 4.
    private static void Sum3(ReadOnlySpan<int> s, Span<int> d, int w)
    {
        for (int i = 3; i < w + 5; i += 8)
            (Vector256.Create(s[(i - 1)..]) + Vector256.Create(s[i..]) + Vector256.Create(s[(i + 1)..])).CopyTo(d[i..]);
    }

    private static void Sum5(ReadOnlySpan<int> s, Span<int> d, int w)
    {
        for (int i = 3; i < w + 5; i += 8)
            (Vector256.Create(s[(i - 2)..]) + Vector256.Create(s[(i - 1)..]) + Vector256.Create(s[i..]) + Vector256.Create(s[(i + 1)..])
                + Vector256.Create(s[(i + 2)..])).CopyTo(d[i..]);
    }

    private void Box3(int row, int w, int strength, int depth)
    {
        ReadOnlySpan<int> b0 = Line(1, 0, row - 1), b1 = Line(1, 0, row), b2 = Line(1, 0, row + 1);
        ReadOnlySpan<int> a0 = Line(1, 1, row - 1), a1 = Line(1, 1, row), a2 = Line(1, 1, row + 1);
        Span<int> da = Line(1, 2, row), db = Line(1, 3, row);
        for (int i = 3; i < w + 5; i += 8)
            Weigh(Vector256.Create(a0[i..]) + Vector256.Create(a1[i..]) + Vector256.Create(a2[i..]),
                Vector256.Create(b0[i..]) + Vector256.Create(b1[i..]) + Vector256.Create(b2[i..]), 9, strength, 455, depth - 8, da[i..], db[i..]);
    }

    private void Box5(int row, int w, int strength, int depth)
    {
        ReadOnlySpan<int> b0 = Line(2, 0, row - 2), b1 = Line(2, 0, row - 1), b2 = Line(2, 0, row), b3 = Line(2, 0, row + 1), b4 = Line(2, 0, row + 2);
        ReadOnlySpan<int> a0 = Line(2, 1, row - 2), a1 = Line(2, 1, row - 1), a2 = Line(2, 1, row), a3 = Line(2, 1, row + 1), a4 = Line(2, 1, row + 2);
        Span<int> da = Line(2, 2, row), db = Line(2, 3, row);
        for (int i = 3; i < w + 5; i += 8)
            Weigh(Vector256.Create(a0[i..]) + Vector256.Create(a1[i..]) + Vector256.Create(a2[i..]) + Vector256.Create(a3[i..]) + Vector256.Create(a4[i..]),
                Vector256.Create(b0[i..]) + Vector256.Create(b1[i..]) + Vector256.Create(b2[i..]) + Vector256.Create(b3[i..]) + Vector256.Create(b4[i..]),
                25, strength, 164, depth - 8, da[i..], db[i..]);
    }

    /// <summary>From the sums of squares and of samples in a box to the offset and the weight of the smoothed value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Weigh(Vector256<int> squares, Vector256<int> sum, int n, int strength, int inverse, int extra, Span<int> offset, Span<int> weight)
    {
        Vector256<int> a = (squares + Vector256.Create((1 << (2 * extra)) >> 1)) >> (2 * extra), b = (sum + Vector256.Create((1 << extra) >> 1)) >> extra;
        Vector256<uint> p = Vector256.Max(a * n - b * b, Vector256<int>.Zero).AsUInt32();
        Vector256<int> z = Vector256.Min((p * (uint)strength + Vector256.Create(1u << 19)) >>> 20, Vector256.Create(255u)).AsInt32();
        // The table is 256 - ((z << 8) + z / 2) / (z + 1), but for its ends; single precision is enough for the quotient.
        Vector256<int> q = Vector256.ConvertToInt32(Vector256.ConvertToSingle((z << 8) + (z >> 1)) / Vector256.ConvertToSingle(z + Vector256<int>.One));
        Vector256<int> x = Vector256.Min(Vector256.Create(256) - q, Vector256.Create(255)) & Vector256.LessThan(z, Vector256.Create(255));
        ((x.AsUInt32() * sum.AsUInt32() * (uint)inverse + Vector256.Create(1u << 11)) >>> 12).AsInt32().CopyTo(offset);
        x.CopyTo(weight);
    }

    private void Smooth3(ReadOnlySpan<ushort> s, Span<int> o, int row, int w, int factor)
    {
        ReadOnlySpan<int> a0 = Line(1, 2, row - 1), a1 = Line(1, 2, row), a2 = Line(1, 2, row + 1);
        ReadOnlySpan<int> b0 = Line(1, 3, row - 1), b1 = Line(1, 3, row), b2 = Line(1, 3, row + 1);
        for (int i = 0; i < w; i += 8)
        {
            Vector256<int> v = Eight(a0[(i + 3)..], a1[(i + 3)..], a2[(i + 3)..]) - Eight(b0[(i + 3)..], b1[(i + 3)..], b2[(i + 3)..]) * Widen(s[i..]);
            (Vector256.Create<int>(o[i..]) + ((v + Vector256.Create(1 << 8)) >> 9) * factor).CopyTo(o[i..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Eight(ReadOnlySpan<int> r0, ReadOnlySpan<int> r1, ReadOnlySpan<int> r2)
        {
            Vector256<int> corners = Vector256.Create(r0) + Vector256.Create(r0[2..]) + Vector256.Create(r2) + Vector256.Create(r2[2..]);
            Vector256<int> cross = Vector256.Create(r0[1..]) + Vector256.Create(r1) + Vector256.Create(r1[1..]) + Vector256.Create(r1[2..])
                + Vector256.Create(r2[1..]);
            return ((corners + cross) << 2) - corners;
        }
    }

    private void Smooth5(ReadOnlySpan<ushort> s, Span<int> o, int row, int w, int factor)
    {
        // Boxes exist for even numbers of rows here, which are the odd ones of the stripe.
        bool between = (row & 1) != 0;
        ReadOnlySpan<int> a0 = Line(2, 2, between ? row - 1 : row), a1 = Line(2, 2, row + 1), b0 = Line(2, 3, between ? row - 1 : row), b1 = Line(2, 3, row + 1);
        for (int i = 0; i < w; i += 8)
        {
            Vector256<int> a = Six(a0[(i + 3)..]), b = Six(b0[(i + 3)..]), v = Widen(s[i..]);
            if (between)
            {
                a += Six(a1[(i + 3)..]);
                b += Six(b1[(i + 3)..]);
                v = (a - b * v + Vector256.Create(1 << 8)) >> 9;
            }
            else v = (a - b * v + Vector256.Create(1 << 7)) >> 8;
            (Vector256.Create<int>(o[i..]) + v * factor).CopyTo(o[i..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Six(ReadOnlySpan<int> r)
        {
            Vector256<int> middle = Vector256.Create(r[1..]), all = Vector256.Create(r) + middle + Vector256.Create(r[2..]);
            return (all << 2) + all + middle;
        }
    }
}
