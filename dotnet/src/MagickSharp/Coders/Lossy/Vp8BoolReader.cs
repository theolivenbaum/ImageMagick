using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>State of the arithmetic decoder between rows.</summary>
internal struct Vp8BoolState
{
    public ulong Value;
    public uint Range;
    public int Bits, Position;
    public bool Ended;
}

/// <summary>The arithmetic decoder of VP8; port of utils/bit_reader_utils.</summary>
internal ref struct Vp8BoolReader
{
    private readonly ReadOnlySpan<byte> _data;
    public ulong Value;
    /// <summary>Current range minus one.</summary>
    public uint Range;
    public int Bits;
    private int _position;
    /// <summary>More bits were needed than there are.</summary>
    public bool Ended;

    public Vp8BoolReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        (Range, Bits) = (254, -8);
        Load();
    }

    public Vp8BoolReader(ReadOnlySpan<byte> data, in Vp8BoolState s)
    {
        _data = data;
        (Value, Range, Bits, _position, Ended) = (s.Value, s.Range, s.Bits, s.Position, s.Ended);
    }

    public readonly Vp8BoolState State => new() { Value = Value, Range = Range, Bits = Bits, Position = _position, Ended = Ended };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Load()
    {
        if (_data.Length - _position >= 8)
        {
            Value = Value << 56 | BinaryPrimitives.ReadUInt64BigEndian(_data[_position..]) >> 8;
            _position += 7;
            Bits += 56;
        }
        else if (_position < _data.Length)
        {
            Value = Value << 8 | _data[_position++];
            Bits += 8;
        }
        else if (!Ended)
        {
            Value <<= 8;
            Bits += 8;
            Ended = true;
        }
        else Bits = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bit(int probability)
    {
        if (Bits < 0) Load();
        return Step(ref Value, ref Range, ref Bits, (uint)probability);
    }

    /// <summary>Decodes a bit when at least one bit is loaded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Step(ref ulong value, ref uint range, ref int bits, uint probability)
    {
        uint split = range * probability >> 8, v = (uint)(value >> bits);
        int bit;
        uint r;
        if (v > split)
        {
            r = range - split;
            value -= (ulong)(split + 1) << bits;
            bit = 1;
        }
        else
        {
            r = split + 1;
            bit = 0;
        }
        int shift = 7 ^ BitOperations.Log2(r);
        range = (r << shift) - 1;
        bits -= shift;
        return bit;
    }

    public bool Flag() => Bit(128) != 0;

    public int Unsigned(int bits)
    {
        int v = 0;
        while (bits-- > 0) v |= Bit(128) << bits;
        return v;
    }

    public int Signed(int bits)
    {
        int v = Unsigned(bits);
        return Flag() ? -v : v;
    }

    /// <summary>An optional signed value; 0 when absent.</summary>
    public int OptionalSigned(int bits) => Flag() ? Signed(bits) : 0;
}
