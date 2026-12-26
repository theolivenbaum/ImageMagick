// Range coder of AV1, after libaom's entenc.c (BSD 2-Clause), see licenses/aom.txt.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Av1;

/// <summary>Writes the symbols of one tile and adapts their distributions like <see cref="Av1TileParser"/> does.</summary>
internal sealed class Av1SymbolWriter : IDisposable
{
    internal readonly ushort[] Cdf = new ushort[Av1Cdf.Length + 16];

    private byte[] _bytes = ArrayPool<byte>.Shared.Rent(1 << 16);
    private int _length;
    /// <summary>Lower end of the interval; below bit 16 what the range still changes, above it <see cref="_pending"/> bits.</summary>
    private ulong _low;
    private uint _range = 0x8000;
    private int _pending = -1;

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = [];
    }

    /// <summary>What <see cref="Finish"/> made.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, _length);

    private void Normalize(uint range)
    {
        int d = BitOperations.LeadingZeroCount(range) - 16;
        _range = range << d;
        _low <<= d;
        _pending += d;
        if (_pending >= 24) Emit();
    }

    /// <summary>Moves whole bytes to the output.</summary>
    private void Emit()
    {
        if (_length + 8 > _bytes.Length)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(_bytes.Length * 2);
            _bytes.AsSpan(0, _length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = larger;
        }
        do
        {
            int shift = _pending + 8;
            uint v = (uint)(_low >> shift);
            _low &= (1UL << shift) - 1;
            _pending -= 8;
            if (v > 0xFF)
                for (int i = _length - 1; ++_bytes[i] == 0; i--) { }
            _bytes[_length++] = (byte)v;
        }
        while (_pending >= 8);
    }

    /// <summary>Ends the data; what follows it does not matter to a decoder.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        _low = ((_low + 0x3FFF) & ~0x3FFFUL) | 0x4000;
        // Down to bit 14.
        int bits = _pending + 2;
        _low <<= 8;
        _pending += 8;
        while (bits > 0)
        {
            if (_pending < 8)
            {
                _low <<= 8 - _pending;
                _pending = 8;
            }
            Emit();
            bits -= 8;
            _low <<= 8;
            _pending += 8;
        }
        return _bytes.AsSpan(0, _length);
    }

    /// <summary>A bit with equal probabilities.</summary>
    public void Bit(int bit)
    {
        uint r = _range, v = ((r >> 8) << 7) + 4;
        if (bit != 0) _low += r - v;
        Normalize(bit != 0 ? v : r - v);
    }

    public void Literal(int value, int count)
    {
        while (count-- > 0) Bit(value >> count & 1);
    }

    /// <summary>A flag whose probability is given and does not adapt.</summary>
    public void Chance(bool bit, uint p)
    {
        uint r = _range, v = ((r >> 8) * (p >> 6) >> 1) + 4;
        if (bit) _low += r - v;
        Normalize(bit ? v : r - v);
    }

    public void Flag(int at, bool bit)
    {
        ushort[] cdf = Cdf;
        uint p = cdf[at], n = cdf[at + 1];
        Chance(bit, p);
        int rate = 4 + (int)(n >> 4);
        cdf[at] = (ushort)(bit ? p + ((32768 - p) >> rate) : p - (p >> rate));
        cdf[at + 1] = (ushort)(n + (n < 32 ? 1u : 0));
    }

    private void Interval(ReadOnlySpan<ushort> cdf, int n, int symbol)
    {
        uint r = _range, r8 = r >> 8;
        uint v = (r8 * ((uint)cdf[symbol] >> 6) >> 1) + 4 * (uint)(n - symbol);
        if (symbol == n) v = 0;
        uint u = symbol == 0 ? r : (r8 * ((uint)cdf[symbol - 1] >> 6) >> 1) + 4 * (uint)(n - symbol + 1);
        _low += r - u;
        Normalize(u - v);
    }

    /// <summary>A symbol of [0, n], where n is at most 3.</summary>
    public void Symbol4(int at, int n, int symbol)
    {
        Span<ushort> cdf = Cdf.AsSpan(at, 4);
        Interval(cdf, n, symbol);
        uint count = cdf[n];
        int rate = 4 + (int)(count >> 4) + (n > 2 ? 1 : 0);
        // Not with Vector64, which x64 has no instructions for.
        cdf[0] = Adapted(cdf[0], -symbol >> 31, rate);
        cdf[1] = Adapted(cdf[1], 1 - symbol >> 31, rate);
        cdf[2] = Adapted(cdf[2], 2 - symbol >> 31, rate);
        cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
    }

    /// <param name="below">All ones for an entry before the symbol, which goes towards 32768; 0 for the others, which go towards 0.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Adapted(int c, int below, int rate)
    {
        int d = ((c ^ below) - below + (below & 32768)) >> rate;
        return (ushort)(c - ((d ^ below) - below));
    }

    /// <summary>A symbol of [0, n], where n is at most 7.</summary>
    public void Symbol8(int at, int n, int symbol)
    {
        Span<ushort> cdf = Cdf.AsSpan(at, 8);
        Interval(cdf, n, symbol);
        uint count = cdf[n];
        Vector128<ushort> below = Vector128.LessThan(Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7), Vector128.Create((ushort)symbol));
        Vector128<ushort> c = Vector128.Create<ushort>(cdf);
        int rate = 4 + (int)(count >> 4) + (n > 2 ? 1 : 0);
        Vector128<ushort> d = ((c ^ below) - below + (below & Vector128.Create((ushort)32768))) >>> rate;
        (c - ((d ^ below) - below)).CopyTo(cdf);
        cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
    }

    /// <summary>A symbol of [0, n], where n is at most 15.</summary>
    public void Symbol16(int at, int n, int symbol)
    {
        Span<ushort> cdf = Cdf.AsSpan(at, 16);
        Interval(cdf, n, symbol);
        uint count = cdf[n];
        Vector256<ushort> below = Vector256.LessThan(Vector256.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15),
            Vector256.Create((ushort)symbol));
        Vector256<ushort> c = Vector256.Create<ushort>(cdf);
        int rate = 4 + (int)(count >> 4) + (n > 2 ? 1 : 0);
        Vector256<ushort> d = ((c ^ below) - below + (below & Vector256.Create((ushort)32768))) >>> rate;
        (c - ((d ^ below) - below)).CopyTo(cdf);
        cdf[n] = (ushort)(count + (count < 32 ? 1u : 0));
    }

    /// <summary>What a magnitude has above 14.</summary>
    public void Golomb(int magnitude)
    {
        int v = magnitude - 14, length = BitOperations.Log2((uint)v);
        for (int i = 0; i < length; i++) Bit(0);
        Literal(v, length + 1);
    }
}
