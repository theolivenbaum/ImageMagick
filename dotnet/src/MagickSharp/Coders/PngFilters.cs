using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders;

/// <summary>The five PNG row filters, both directions. "bpp" is the distance in bytes to the pixel on the left (1..8).</summary>
internal static class PngFilters
{
    /// <summary>Undoes the subtraction of green from red and blue (filter method 64, only in MNG files).</summary>
    public static void AddGreen(Span<byte> row, int bpp, int depth) => Difference(row, bpp, depth, 1);

    /// <summary>Subtracts green from red and blue before filtering.</summary>
    public static void SubtractGreen(Span<byte> row, int bpp, int depth) => Difference(row, bpp, depth, -1);

    private static void Difference(Span<byte> row, int bpp, int depth, int sign)
    {
        if (depth == 8)
            for (; row.Length >= bpp && row.Length > 2; row = row[bpp..])
            {
                int green = sign * row[1];
                row[0] = (byte)(row[0] + green);
                row[2] = (byte)(row[2] + green);
            }
        else
            for (; row.Length >= bpp && row.Length > 5; row = row[bpp..])
            {
                int green = sign * BinaryPrimitives.ReadUInt16BigEndian(row[2..]);
                BinaryPrimitives.WriteUInt16BigEndian(row, (ushort)(BinaryPrimitives.ReadUInt16BigEndian(row) + green));
                BinaryPrimitives.WriteUInt16BigEndian(row[4..], (ushort)(BinaryPrimitives.ReadUInt16BigEndian(row[4..]) + green));
            }
    }

    /// <summary>Bytes that must exist after a destination row, because kernels store whole vectors.</summary>
    public const int Padding = 16;

    /// <summary>Reverses a filter. <paramref name="target"/> extends <see cref="Padding"/> bytes past the row.</summary>
    /// <param name="prior">The decoded row above (zeros for the first row).</param>
    public static void Unfilter(int filter, ReadOnlySpan<byte> source, ReadOnlySpan<byte> prior, Span<byte> target, int bpp)
    {
        prior = prior[..source.Length];
        switch (filter)
        {
            case 0: source.CopyTo(target); break;
            case 1: UnfilterSub(source, target, bpp); break;
            case 2: Add(source, prior, target[..source.Length]); break;
            case 3: UnfilterAverage(source, prior, target, bpp); break;
            case 4:
                if (bpp >= 3) UnfilterPaeth(source, prior, target, bpp);
                else UnfilterPaethScalar(source, prior, target, bpp, 0);
                break;
            default: throw CoderSupport.Corrupt("bad PNG adaptive filter value");
        }
    }

    private static void Add(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> target)
    {
        int n = Vector<byte>.Count;
        while (a.Length >= n && b.Length >= n)
        {
            (new Vector<byte>(a) + new Vector<byte>(b)).CopyTo(target);
            a = a[n..];
            b = b[n..];
            target = target[n..];
        }
        for (int i = 0; i < target.Length; i++) target[i] = (byte)(a[i] + b[i]);
    }

    private static void UnfilterSub(ReadOnlySpan<byte> s, Span<byte> d, int bpp)
    {
        int i = 0;
        if (bpp is 3 or 4)
        {
            // Prefix sum over four pixels per step.
            Vector128<byte> one = ShiftMask(bpp), two = ShiftMask(2 * bpp), last = Vector128.Create((byte)0);
            for (int k = 0; k < 16; k++) last = last.WithElement(k, (byte)(3 * bpp + k % bpp));
            Vector128<byte> carry = Vector128<byte>.Zero;
            for (int step = 4 * bpp; i + 16 <= s.Length; i += step)
            {
                Vector128<byte> v = Vector128.Create(s.Slice(i, 16));
                v += Vector128.Shuffle(v, one);
                v += Vector128.Shuffle(v, two);
                v += carry;
                v.CopyTo(d.Slice(i, 16));
                carry = Vector128.Shuffle(v, last);
            }
        }
        for (; i < s.Length; i++) d[i] = (byte)(s[i] + (i >= bpp ? d[i - bpp] : 0));
    }

    private static Vector128<byte> ShiftMask(int bytes)
    {
        Vector128<byte> m = Vector128<byte>.AllBitsSet;
        for (int k = bytes; k < 16; k++) m = m.WithElement(k, (byte)(k - bytes));
        return m;
    }

    private static void UnfilterAverage(ReadOnlySpan<byte> s, ReadOnlySpan<byte> p, Span<byte> d, int bpp)
    {
        int i = 0;
        if (bpp is 3 or 4)
        {
            uint a = 0;
            for (; i + 4 <= s.Length; i += bpp)
            {
                uint b = BinaryPrimitives.ReadUInt32LittleEndian(p[i..]), x = BinaryPrimitives.ReadUInt32LittleEndian(s[i..]);
                uint m = (a & b) + (((a ^ b) & 0xfefefefe) >> 1);
                a = ((x & 0x7f7f7f7f) + (m & 0x7f7f7f7f)) ^ ((x ^ m) & 0x80808080);
                BinaryPrimitives.WriteUInt32LittleEndian(d[i..], a);
            }
        }
        else if (bpp is 6 or 8)
        {
            ulong a = 0;
            for (; i + 8 <= s.Length; i += bpp)
            {
                ulong b = BinaryPrimitives.ReadUInt64LittleEndian(p[i..]), x = BinaryPrimitives.ReadUInt64LittleEndian(s[i..]);
                ulong m = (a & b) + (((a ^ b) & 0xfefefefefefefefe) >> 1);
                a = ((x & 0x7f7f7f7f7f7f7f7f) + (m & 0x7f7f7f7f7f7f7f7f)) ^ ((x ^ m) & 0x8080808080808080);
                BinaryPrimitives.WriteUInt64LittleEndian(d[i..], a);
            }
        }
        for (; i < s.Length; i++) d[i] = (byte)(s[i] + (((i >= bpp ? d[i - bpp] : 0) + p[i]) >> 1));
    }

    private static void UnfilterPaeth(ReadOnlySpan<byte> s, ReadOnlySpan<byte> p, Span<byte> d, int bpp)
    {
        Vector128<short> a = default, c = default, low = Vector128.Create((short)0xff);
        int i = 0;
        if (bpp <= 4)
        {
            for (; i + 4 <= s.Length; i += bpp)
            {
                Vector128<short> b = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(p[i..])).AsByte()).AsInt16();
                Vector128<short> x = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(s[i..])).AsByte()).AsInt16();
                a = (x + Nearest(a, b, c)) & low;
                c = b;
                BinaryPrimitives.WriteUInt32LittleEndian(d[i..], Vector128.Narrow(a, a).AsUInt32().ToScalar());
            }
        }
        else
        {
            for (; i + 8 <= s.Length; i += bpp)
            {
                Vector128<short> b = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(p[i..])).AsByte()).AsInt16();
                Vector128<short> x = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[i..])).AsByte()).AsInt16();
                a = (x + Nearest(a, b, c)) & low;
                c = b;
                BinaryPrimitives.WriteUInt64LittleEndian(d[i..], Vector128.Narrow(a, a).AsUInt64().ToScalar());
            }
        }
        UnfilterPaethScalar(s, p, d, bpp, i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Nearest(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        Vector128<short> pa = b - c, pb = a - c, pc = Vector128.Abs(pa + pb);
        pa = Vector128.Abs(pa);
        pb = Vector128.Abs(pb);
        Vector128<short> min = Vector128.Min(pc, Vector128.Min(pa, pb));
        return Vector128.ConditionalSelect(Vector128.Equals(min, pa), a,
            Vector128.ConditionalSelect(Vector128.Equals(min, pb), b, c));
    }

    private static void UnfilterPaethScalar(ReadOnlySpan<byte> s, ReadOnlySpan<byte> p, Span<byte> d, int bpp, int start)
    {
        for (int i = start; i < s.Length; i++)
            d[i] = (byte)(s[i] + (i >= bpp ? Paeth(d[i - bpp], p[i], p[i - bpp]) : p[i]));
    }

    private static int Paeth(int a, int b, int c)
    {
        int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>
    /// Applies a filter and returns the sum of absolute signed residuals, libpng's selection criterion.
    /// Stops early once the sum exceeds <paramref name="limit"/>.
    /// </summary>
    /// <param name="row">The row, preceded by 8 zero bytes so that the left neighbour always exists.</param>
    /// <param name="prior">The row above, with the same 8 leading bytes.</param>
    public static long Filter(int filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> prior, Span<byte> target, int bpp, long limit)
    {
        const int Lead = 8;
        ReadOnlySpan<byte> x = row[Lead..], a = row[(Lead - bpp)..], b = prior[Lead..], c = prior[(Lead - bpp)..];
        target = target[..x.Length];
        int n = Vector<byte>.Count, i = 0;
        long sum = 0;
        while (i + n <= x.Length)
        {
            int end = Math.Min(x.Length - n, i + 64 * n);
            Vector<ushort> acc = default;
            for (; i <= end; i += n)
            {
                Vector<byte> vx = new(x[i..]), r = vx - filter switch
                {
                    0 => Vector<byte>.Zero,
                    1 => new Vector<byte>(a[i..]),
                    2 => new Vector<byte>(b[i..]),
                    3 => Average(new Vector<byte>(a[i..]), new Vector<byte>(b[i..])),
                    _ => PaethVector(new Vector<byte>(a[i..]), new Vector<byte>(b[i..]), new Vector<byte>(c[i..])),
                };
                r.CopyTo(target[i..]);
                Vector<byte> magnitude = Vector.Min(r, Vector<byte>.Zero - r);
                Vector.Widen(magnitude, out Vector<ushort> lo, out Vector<ushort> hi);
                acc += lo + hi;
            }
            Vector.Widen(acc, out Vector<uint> l, out Vector<uint> h);
            sum += Vector.Sum(l + h);
            if (sum > limit) return sum;
        }
        for (; i < x.Length; i++)
        {
            byte r = (byte)(x[i] - filter switch
            {
                0 => 0, 1 => a[i], 2 => b[i], 3 => (a[i] + b[i]) >> 1, _ => Paeth(a[i], b[i], c[i]),
            });
            target[i] = r;
            sum += Math.Min(r, 256 - r);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> Average(Vector<byte> a, Vector<byte> b)
        => (a & b) + ((a ^ b) >>> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> PaethVector(Vector<byte> a, Vector<byte> b, Vector<byte> c)
    {
        Vector.Widen(a, out Vector<ushort> al, out Vector<ushort> ah);
        Vector.Widen(b, out Vector<ushort> bl, out Vector<ushort> bh);
        Vector.Widen(c, out Vector<ushort> cl, out Vector<ushort> ch);
        return Vector.Narrow(PaethHalf(al, bl, cl), PaethHalf(ah, bh, ch));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<ushort> PaethHalf(Vector<ushort> a, Vector<ushort> b, Vector<ushort> c)
    {
        Vector<short> pa = Vector.AsVectorInt16(b - c), pb = Vector.AsVectorInt16(a - c), pc = Vector.Abs(pa + pb);
        pa = Vector.Abs(pa);
        pb = Vector.Abs(pb);
        Vector<short> min = Vector.Min(pc, Vector.Min(pa, pb));
        return Vector.ConditionalSelect(Vector.AsVectorUInt16(Vector.Equals(min, pa)), a,
            Vector.ConditionalSelect(Vector.AsVectorUInt16(Vector.Equals(min, pb)), b, c));
    }
}
