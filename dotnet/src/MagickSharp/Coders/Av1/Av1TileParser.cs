// Symbol decoding of AV1, after dav1d's msac.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Reads the syntax of one tile, superblock row by superblock row, into <see cref="Av1BlockList"/>s. Nothing here looks at
/// pixels, so parsing can run ahead of reconstruction on another thread.
/// </summary>
internal sealed partial class Av1TileParser
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _position;
    /// <summary>The next bits of the stream, inverted, minus the bottom of the interval; the top 16 bits are compared.</summary>
    private ulong _window;
    private uint _range = 0x8000;
    /// <summary>Bits of the window still valid beyond those 16.</summary>
    private int _count = -15;
    private readonly bool _adapt;
    private readonly ushort[] _cdf = new ushort[Av1Cdf.Length + 16];

    private void StartSymbols() => Refill();

    /// <summary>Whether more bits were consumed than the tile has.</summary>
    private bool Overrun => _position > _end && _count - 8 * (_position - _end) <= -15;

    /// <summary>Up to eight bytes at a position, as if zeros followed the tile, inverted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NextBits(byte[] data, int position, int end) => position + 8 <= end
        ? ~BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position, 8)) : LastBits(data, position, end);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LastBits(byte[] data, int position, int end)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = v << 8 | (position + i < end ? data[position + i] : 0u);
        return ~v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        int count = _count;
        _window |= NextBits(_data, _position, _end) >> (16 + count);
        int n = ((40 - count) >> 3) + 1;
        _count = count + 8 * n;
        _position += n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize(ulong window, uint range)
    {
        int d = BitOperations.LeadingZeroCount(range) - 16;
        _window = window << d;
        _range = range << d;
        _count -= d;
        if (_count < 0) Refill();
    }

    /// <summary>One bit with equal probabilities.</summary>
    private int Bit()
    {
        uint r = _range, v = ((r >> 8) << 7) + 4;
        ulong at = (ulong)v << 48;
        if (_window >= at)
        {
            Normalize(_window - at, r - v);
            return 0;
        }
        Normalize(_window, v);
        return 1;
    }

    private int Literal(int count)
    {
        int v = 0;
        while (count-- > 0) v = v << 1 | Bit();
        return v;
    }

    private int Uniform(int n)
    {
        int l = BitOperations.Log2((uint)n) + 1, m = (1 << l) - n;
        int v = Literal(l - 1);
        return v < m ? v : (v << 1) - m + Bit();
    }

    /// <summary>A value near a reference, both in [0, n).</summary>
    private int Subexponential(int reference, int n, int k)
    {
        int a = 0;
        if (Bit() != 0)
        {
            if (Bit() != 0) k += Bit() + 1;
            a = 1 << k;
        }
        int v = Literal(k) + a;
        return reference * 2 <= n ? InverseRecenter(reference, v) : n - 1 - InverseRecenter(n - 1 - reference, v);
    }

    private static int InverseRecenter(int r, int v) => v > r << 1 ? v : (v & 1) == 0 ? (v >> 1) + r : r - ((v + 1) >> 1);

    /// <summary>A flag with an adaptive probability.</summary>
    private bool Flag(int at)
    {
        Span<ushort> cdf = _cdf.AsSpan(at, 2);
        uint r = _range, p = cdf[0];
        uint v = ((r >> 8) * (p >> 6) >> 1) + 4;
        ulong edge = (ulong)v << 48;
        bool bit = _window < edge;
        if (_adapt)
        {
            uint n = cdf[1];
            int rate = 4 + (int)(n >> 4);
            cdf[0] = (ushort)(bit ? p + ((32768 - p) >> rate) : p - (p >> rate));
            cdf[1] = (ushort)(n + (n < 32 ? 1u : 0));
        }
        if (bit) Normalize(_window, v);
        else Normalize(_window - edge, r - v);
        return bit;
    }

    /// <summary>A symbol of [0, n], where n is at most 3.</summary>
    private int Symbol4(int at, int n)
    {
        ulong window = _window;
        uint range = _range;
        int symbol = Decode4(_cdf.AsSpan(at, 4), n, ref window, ref range, _adapt);
        Normalize(window, range);
        return symbol;
    }

    /// <summary>A symbol of [0, n], where n is at most 7.</summary>
    private int Symbol8(int at, int n)
    {
        Span<ushort> cdf = _cdf.AsSpan(at, 8);
        Vector128<ushort> c = Vector128.Create<ushort>(cdf);
        Vector128<ushort> least = Vector128.Create((ushort)28, 24, 20, 16, 12, 8, 4, 0) - Vector128.Create((ushort)(28 - 4 * n));
        uint r = _range;
        Vector128<ushort> v = Scale(c, r) + least;
        Vector128<ushort> reached = Vector128.GreaterThanOrEqual(Vector128.Create((ushort)(_window >> 48)), v);
        int symbol = BitOperations.TrailingZeroCount(reached.AsByte().ExtractMostSignificantBits()) >> 1;
        Finish(cdf, symbol, n);
        if (_adapt)
        {
            uint count = cdf[n];
            Adapt(c, reached, 4 + (int)(count >> 4) + (n > 2 ? 1 : 0)).CopyTo(cdf);
            cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
        }
        return symbol;
    }

    /// <summary>A symbol of [0, n], where n is at most 15.</summary>
    private int Symbol16(int at, int n)
    {
        Span<ushort> cdf = _cdf.AsSpan(at, 16);
        Vector256<ushort> c = Vector256.Create<ushort>(cdf);
        Vector256<ushort> least = Vector256.Create((ushort)60, 56, 52, 48, 44, 40, 36, 32, 28, 24, 20, 16, 12, 8, 4, 0)
            - Vector256.Create((ushort)(60 - 4 * n));
        uint r = _range;
        Vector256<ushort> v = Vector256.Create(Scale(c.GetLower(), r), Scale(c.GetUpper(), r)) + least;
        Vector256<ushort> reached = Vector256.GreaterThanOrEqual(Vector256.Create((ushort)(_window >> 48)), v);
        int symbol = BitOperations.TrailingZeroCount(reached.AsByte().ExtractMostSignificantBits()) >> 1;
        Finish(cdf, symbol, n);
        if (_adapt)
        {
            uint count = cdf[n];
            int rate = 4 + (int)(count >> 4) + (n > 2 ? 1 : 0);
            Vector256<ushort> below = ~reached;
            Vector256<ushort> d = ((c ^ below) - below + (below & Vector256.Create((ushort)32768))) >>> rate;
            (c - ((d ^ below) - below)).CopyTo(cdf);
            cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
        }
        return symbol;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Finish(ReadOnlySpan<ushort> cdf, int symbol, int n)
    {
        uint r = _range >> 8;
        uint v = (r * ((uint)cdf[symbol] >> 6) >> 1) + 4 * (uint)(n - symbol);
        uint u = symbol == 0 ? _range : (r * ((uint)cdf[symbol - 1] >> 6) >> 1) + 4 * (uint)(n - symbol + 1);
        Normalize(_window - ((ulong)v << 48), u - v);
    }

    /// <summary>The interval bounds a distribution gives for a range, before the minimum per symbol is added.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Scale(Vector128<ushort> cdf, uint range)
    {
        // The probabilities have 9 bits and the range 8: 7 and 8 zero bits below them move the product to the high half.
        Vector128<ushort> p = (cdf >>> 6) << 7;
        var r = Vector128.Create((ushort)(range & 0xFF00));
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(p, r);
        (Vector128<uint> pl, Vector128<uint> ph) = Vector128.Widen(p);
        (Vector128<uint> rl, Vector128<uint> rh) = Vector128.Widen(r);
        return Vector128.Narrow((pl * rl) >>> 16, (ph * rh) >>> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Adapt(Vector128<ushort> c, Vector128<ushort> reached, int rate)
    {
        // Below the symbol c += (32768 - c) >> rate, from it on c -= c >> rate.
        Vector128<ushort> below = ~reached;
        Vector128<ushort> d = ((c ^ below) - below + (below & Vector128.Create((ushort)32768))) >>> rate;
        return c - ((d ^ below) - below);
    }

    /// <summary>The core of <see cref="Symbol4"/>, for loops that keep the state in locals. Leaves normalising to the caller.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Decode4(Span<ushort> cdf, int n, ref ulong window, ref uint range, bool adapt)
    {
        Vector128<ushort> c = Vector64.Create<ushort>(cdf).ToVector128();
        Vector128<ushort> least = Vector128.CreateScalar(0x0000_0004_0008_000CUL - 0x0004_0004_0004_0004UL * (uint)(3 - n)).AsUInt16();
        Vector128<ushort> v = Scale(c, range) + least;
        Vector128<ushort> reached = Vector128.GreaterThanOrEqual(Vector128.Create((ushort)(window >> 48)), v);
        int symbol = BitOperations.TrailingZeroCount(reached.AsByte().ExtractMostSignificantBits()) >> 1;
        ulong bounds = v.AsUInt64().ToScalar();
        uint low = (uint)(bounds >> (16 * symbol)) & 0xFFFF;
        uint high = (uint)((bounds << 16 | (ushort)range) >> (16 * symbol)) & 0xFFFF;
        window -= (ulong)low << 48;
        range = high - low;
        if (adapt)
        {
            uint count = cdf[n];
            Adapt(c, reached, 4 + (int)(count >> 4) + (n > 2 ? 1 : 0)).GetLower().CopyTo(cdf);
            cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
        }
        return symbol;
    }
}
