using System.Numerics;

namespace MagickSharp.Coders.Hevc;

/// <summary>Reads the fixed and Exp-Golomb coded fields of parameter sets and slice headers (H.265 clauses 7.2 and 9.2).</summary>
internal ref struct HevcBitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private long _position;

    public readonly long Position => _position;
    public readonly long Length => _data.Length * 8L;

    public int Bit()
    {
        if (_position >= Length) throw CoderSupport.Truncated();
        int bit = _data[(int)(_position >> 3)] >> (7 - (int)(_position & 7)) & 1;
        _position++;
        return bit;
    }

    public bool Flag() => Bit() != 0;

    public uint Bits(int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++) value = value << 1 | (uint)Bit();
        return value;
    }

    public void Skip(long count)
    {
        if (count < 0 || _position + count > Length) throw CoderSupport.Truncated();
        _position += count;
    }

    /// <summary>ue(v).</summary>
    public uint Unsigned()
    {
        int zeros = 0;
        while (Bit() == 0)
            if (++zeros > 31) throw CoderSupport.Corrupt("Exp-Golomb code");
        return zeros == 0 ? 0 : (1u << zeros) - 1 + Bits(zeros);
    }

    /// <summary>ue(v) that has to be within limits.</summary>
    public int Unsigned(int max, string what)
    {
        uint value = Unsigned();
        return value <= (uint)max ? (int)value : throw CoderSupport.Corrupt(what);
    }

    /// <summary>se(v).</summary>
    public int Signed()
    {
        uint k = Unsigned();
        return (k & 1) != 0 ? (int)((k >> 1) + 1) : -(int)(k >> 1);
    }

    public int Signed(int min, int max, string what)
    {
        int value = Signed();
        return value >= min && value <= max ? value : throw CoderSupport.Corrupt(what);
    }

    /// <summary>more_rbsp_data( ).</summary>
    public readonly bool MoreData()
    {
        int last = _data.Length - 1;
        while (last >= 0 && _data[last] == 0) last--;
        if (last < 0) return false;
        long stop = last * 8L + 7 - BitOperations.TrailingZeroCount(_data[last]);
        return _position < stop;
    }

    public void AlignToByte() => _position = _position + 7 & ~7;
}
