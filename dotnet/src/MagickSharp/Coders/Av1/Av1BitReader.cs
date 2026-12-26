// Bit reader of the AV1 headers, after dav1d's getbits.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Numerics;

namespace MagickSharp.Coders.Av1;

/// <summary>Most significant bit first reader over a header; reading past the end is an error.</summary>
internal ref struct Av1BitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _bit;

    /// <summary>Bytes consumed, a started byte counting as consumed.</summary>
    public readonly int BytePosition => (_bit + 7) >> 3;

    public int Bit()
    {
        int at = _bit >> 3;
        if (at >= _data.Length) throw new MagickException("AV1: header is truncated");
        int v = _data[at] >> (7 - (_bit & 7)) & 1;
        _bit++;
        return v;
    }

    public bool Flag() => Bit() != 0;

    public uint Unsigned(int count)
    {
        uint v = 0;
        while (count-- > 0) v = v << 1 | (uint)Bit();
        return v;
    }

    public int Bits(int count) => (int)Unsigned(count);

    /// <summary>Two's complement value of <paramref name="count"/> bits.</summary>
    public int Signed(int count) => (int)Unsigned(count) << (32 - count) >> (32 - count);

    /// <summary>An optional signed value: one flag, then the value.</summary>
    public int Delta(int count) => Flag() ? Signed(count) : 0;

    /// <summary>Value in [0, max) with nearly uniform code lengths.</summary>
    public int Uniform(int max)
    {
        int l = BitOperations.Log2((uint)max) + 1;
        int m = (1 << l) - max;
        int v = Bits(l - 1);
        return v < m ? v : (v << 1) - m + Bit();
    }

    public uint VariableLength()
    {
        int zeros = 0;
        while (!Flag())
            if (++zeros == 32) return uint.MaxValue;
        return (1u << zeros) - 1 + Unsigned(zeros);
    }

    public int Leb128()
    {
        ulong value = 0;
        for (int i = 0; i < 8; i++)
        {
            uint b = Unsigned(8);
            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) != 0) continue;
            if (value > int.MaxValue) break;
            return (int)value;
        }
        throw new MagickException("AV1: bad size field");
    }

    public void Align() => _bit = (_bit + 7) & ~7;
}
