using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Hevc;

/// <summary>Where bins go: the arithmetic coder, or a counter that only estimates their cost.</summary>
internal interface IBinSink
{
    void Bit(ref byte context, int bin);
    /// <summary>Bins of equal probability, the highest first.</summary>
    void Bypass(uint bins, int count);
}

/// <summary>Adds up the cost of bins, in 1/<see cref="One"/> bits, and adapts contexts as the coder would.</summary>
internal struct BitCounter : IBinSink
{
    public const int One = 1 << 12;

    /// <summary>Cost of a bin by context ^ bin: the lowest bit then says whether it is the less probable one.</summary>
    public static readonly int[] Costs = MakeCosts();

    public long Total;

    private static int[] MakeCosts()
    {
        int[] costs = new int[256];
        // Probability of the less probable symbol in state s: 0.5 * a^s, with 0.01875 in state 63 (9.3.4.3.1).
        double a = Math.Pow(0.01875 / 0.5, 1 / 63.0);
        for (int i = 0; i < 128; i++)
        {
            double p = 0.5 * Math.Pow(a, i >> 1);
            costs[i] = (int)Math.Round(-Math.Log2((i & 1) != 0 ? p : 1 - p) * One);
        }
        return costs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bit(ref byte context, int bin)
    {
        int c = context;
        Total += Costs[c ^ bin];
        context = HevcTables.NextState[c + (((c ^ bin) & 1) << 7)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bypass(uint bins, int count) => Total += (long)count * One;
}

/// <summary>
/// Arithmetic encoder (H.265 clause 9.3.5). It is written for whole words: bits leave the register 32 at a time, and a carry
/// goes back into the bytes already written. Dispose returns the buffer.
/// </summary>
internal struct CabacEncoder : IBinSink, IDisposable
{
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(1 << 14);
    private int _length;
    private ulong _low;
    private uint _range = 510;
    /// <summary>Bits in _low above the ten of the interval's register. The very first one to come out is not part of the data.</summary>
    private int _pending = -1;

    public CabacEncoder() { }

    public readonly ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bit(ref byte context, int bin)
    {
        int c = context;
        uint lps = HevcTables.RangeLps[(c >> 1) * 4 + (int)(_range >> 6 & 3)];
        _range -= lps;
        int less = (c ^ bin) & 1;
        if (less != 0)
        {
            _low += _range;
            _range = lps;
        }
        context = HevcTables.NextState[c + (less << 7)];
        int shift = BitOperations.LeadingZeroCount(_range) - 23;
        _range <<= shift;
        Shift(shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Shift(int count)
    {
        _low <<= count;
        if ((_pending += count) >= 32) Flush();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Flush()
    {
        int rest = _pending - 32 + 10;
        ulong word = _low >> rest;
        _low &= (1UL << rest) - 1;
        _pending -= 32;
        if (_buffer.Length - _length < 8) Grow();
        if (word >> 32 != 0) Carry();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_length), (uint)word);
        _length += 4;
    }

    private readonly void Carry()
    {
        int i = _length - 1;
        while (++_buffer[i] == 0) i--;
    }

    private void Grow()
    {
        byte[] larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
        _buffer.AsSpan(0, _length).CopyTo(larger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = larger;
    }

    public void Bypass(uint bins, int count)
    {
        // _low has room for 64 - 42 bits; the range has nine.
        while (count > 0)
        {
            int n = Math.Min(count, 12);
            count -= n;
            uint part = bins >> count & (1u << n) - 1;
            _low = (_low << n) + part * _range;
            if ((_pending += n) >= 32) Flush();
        }
    }

    public void Terminate(int bin)
    {
        _range -= 2;
        if (bin == 0)
        {
            if (_range >= 256) return;
            _range <<= 1;
            Shift(1);
            return;
        }
        // 9.3.5.5: the interval has the size 2 now; the last bit written is the 1 that begins the alignment.
        _low += _range;
        Shift(7);
        _low |= 1 << 7;
        Shift(3);
        int rest = _pending & 7;
        if (rest != 0) Shift(8 - rest);
        if (_pending == 0) return;
        int bytes = _pending >> 3;
        ulong word = _low >> 10;
        if (_buffer.Length - _length < 8) Grow();
        if (word >> _pending != 0) Carry();
        for (int i = bytes - 1; i >= 0; i--) _buffer[_length++] = (byte)(word >> 8 * i);
        (_low, _pending) = (0, 0);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }
}
