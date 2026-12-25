using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Arithmetic decoding engine (H.265 clause 9.3.4.3). The offset register of the standard is kept with the bits that
/// follow it in the stream below it, so that renormalisation only moves the place where the range is compared.
/// </summary>
internal struct CabacDecoder
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _position;
    private ulong _value; // ivlOffset followed by _spare bits
    private uint _range;
    private int _spare;

    public CabacDecoder(byte[] data, int start, int end)
    {
        (_data, _position, _end) = (data, start, end);
        _range = 510;
        _spare = -9;
        Refill();
        CheckOffset();
    }

    /// <summary>
    /// The offset has to be below the range, as 9.3.2.5 demands. Decoding keeps it so; without it Bypass(n) would give
    /// more than n bits.
    /// </summary>
    private readonly void CheckOffset()
    {
        if (_value >= (ulong)_range << _spare) throw CoderSupport.Corrupt("arithmetic code");
    }

    /// <summary>Position of the first byte after what was decoded, once a terminating bin was 1 (9.3.2.5).</summary>
    public readonly int EndPosition
    {
        // The last bit of the nine-bit register is the final one of the codeword; the data go on at the next byte.
        get => _position - (_spare >> 3);
    }

    /// <summary>Whether more was read than there is, by more than a register's worth of zeros.</summary>
    public readonly bool Overrun => _position - (_spare >> 3) > _end + 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Refill()
    {
        // At most 55 bits: 9 of the offset register and 46 spare ones.
        while (_spare <= 38)
        {
            _value = _value << 8 | (_position < _end ? _data[_position] : 0u);
            _position++;
            _spare += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(ref byte context)
    {
        if (_spare < 8) Refill();
        uint state = context;
        uint lps = HevcTables.RangeLps[(int)((state >> 1) << 2 | _range >> 6 & 3)];
        uint range = _range - lps;
        ulong scaled = (ulong)range << _spare;
        if (_value < scaled)
        {
            context = HevcTables.NextState[state];
            int shift = (int)(range >> 8 ^ 1);
            _range = range << shift;
            _spare -= shift;
            return (int)(state & 1);
        }
        else
        {
            _value -= scaled;
            context = HevcTables.NextState[128 + state];
            int shift = BitOperations.LeadingZeroCount(lps) - 23;
            _range = lps << shift;
            _spare -= shift;
            return (int)(~state & 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bypass()
    {
        if (_spare < 8) Refill();
        ulong scaled = (ulong)_range << --_spare;
        if (_value < scaled) return 0;
        _value -= scaled;
        return 1;
    }

    /// <summary>Up to 32 bypass bins, first one highest.</summary>
    public uint Bypass(int count)
    {
        uint bins = 0;
        while (count > 0)
        {
            int n = Math.Min(count, 16);
            if (_spare < 16) Refill();
            // n steps of comparing and subtracting are a division.
            _spare -= n;
            uint quotient = (uint)(_value >> _spare) / _range;
            _value -= (ulong)(quotient * _range) << _spare;
            bins = bins << n | quotient;
            count -= n;
        }
        return bins;
    }

    /// <summary>9.3.4.3.5. After a 1 the engine must be initialised again.</summary>
    public int Terminate()
    {
        if (_spare < 8) Refill();
        _range -= 2;
        ulong scaled = (ulong)_range << _spare;
        if (_value >= scaled) return 1;
        if (_range < 256)
        {
            _range <<= 1;
            _spare--;
        }
        return 0;
    }

    /// <summary>9.3.4.3.6.</summary>
    public void AlignBypass()
    {
        _range = 256;
        CheckOffset();
    }

    /// <summary>coeff_abs_level_remaining (9.3.3.11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Remaining(int rice)
    {
        int prefix = 0;
        while (prefix < 4 && Bypass() != 0) prefix++;
        if (prefix < 4) return (int)((uint)prefix << rice | (rice == 0 ? 0 : Bypass(rice)));
        while (Bypass() != 0)
            if (++prefix > 25) throw CoderSupport.Corrupt("coefficient");
        int bits = prefix - 3 + rice;
        if (bits > 30) throw CoderSupport.Corrupt("coefficient");
        return (int)(((1u << prefix - 3) + 2 << rice) + Bypass(bits));
    }
}
