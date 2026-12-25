// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.JpegXl;

/// <summary>
/// Bits of a codestream, least significant first. Reads past the end give zeros; <see cref="Check"/> reports them, so that
/// inner loops need not.
/// </summary>
internal ref struct JxlBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _buffer;
    private int _bits;
    private long _position;

    internal JxlBitReader(ReadOnlySpan<byte> data) => _data = data;

    internal readonly long BitsConsumed => _position * 8 - _bits;
    internal readonly long TotalBits => _data.Length * 8L;
    internal readonly bool IsWithinBounds => BitsConsumed <= TotalBits;

    internal readonly void Check()
    {
        if (!IsWithinBounds) throw CoderSupport.Truncated();
    }

    /// <summary>At least 56 bits are there afterwards.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Refill()
    {
        if (_position <= _data.Length - 8)
        {
            _buffer |= BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice((int)_position, 8)) << _bits;
            _position += (63 - _bits) >> 3;
            _bits |= 56;
        }
        else RefillSlowly();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefillSlowly()
    {
        // The bits above _bits may already hold bytes that a fast refill read ahead.
        _buffer &= _bits == 0 ? 0 : ulong.MaxValue >> (64 - _bits);
        while (_bits <= 56)
        {
            if (_position < _data.Length) _buffer |= (ulong)_data[(int)_position] << _bits;
            _position++;
            _bits += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly uint Peek(int count) => (uint)(_buffer & ((1ul << count) - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Consume(int count)
    {
        _bits -= count;
        _buffer >>= count;
    }

    /// <summary>Up to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint Read(int count)
    {
        Refill();
        uint v = Peek(count);
        Consume(count);
        return v;
    }

    internal bool Bool() => Read(1) != 0;

    internal void Skip(long count)
    {
        if (count < 0 || count > TotalBits - BitsConsumed) throw CoderSupport.Truncated();
        long target = BitsConsumed + count;
        _position = target >> 3;
        _bits = 0;
        _buffer = 0;
        Refill();
        Consume((int)(target & 7));
    }

    internal void JumpToByteBoundary()
    {
        int partial = (int)(BitsConsumed & 7);
        if (partial != 0 && Read(8 - partial) != 0) throw CoderSupport.Corrupt("nonzero padding bits");
    }

    // ---- Field codings ----

    /// <summary>One of four distributions, each an offset and a number of extra bits.</summary>
    internal uint U32(uint o0, int b0, uint o1, int b1, uint o2, int b2, uint o3, int b3)
    {
        uint v = Read(2) switch
        {
            0 => o0 + (b0 == 0 ? 0 : Read(b0)),
            1 => o1 + (b1 == 0 ? 0 : Read(b1)),
            2 => o2 + (b2 == 0 ? 0 : Read(b2)),
            _ => o3 + (b3 == 0 ? 0 : Read(b3)),
        };
        Check();
        return v;
    }

    internal ulong U64()
    {
        switch (Read(2))
        {
            case 0: return 0;
            case 1: return 1 + Read(4);
            case 2: return 17 + Read(8);
        }
        ulong v = Read(12);
        for (int shift = 12; Bool(); shift += 8)
        {
            if (shift == 60)
            {
                v |= (ulong)Read(4) << shift;
                break;
            }
            v |= (ulong)Read(8) << shift;
        }
        Check();
        return v;
    }

    internal float F16()
    {
        uint bits = Read(16), exponent = bits >> 10 & 31;
        Check();
        if (exponent == 31) throw CoderSupport.Corrupt("infinite or undefined number");
        return (float)BitConverter.UInt16BitsToHalf((ushort)bits);
    }

    internal int Enum(ulong valid)
    {
        uint v = U32(0, 0, 1, 0, 2, 4, 18, 6);
        if (v > 63 || (valid >> (int)v & 1) == 0) throw CoderSupport.Corrupt("invalid enumeration value");
        return (int)v;
    }

    internal string Name()
    {
        int length = (int)U32(0, 0, 0, 4, 16, 5, 48, 10);
        Span<char> name = stackalloc char[1072];
        for (int i = 0; i < length; i++) name[i] = (char)Read(8);
        Check();
        return new string(name[..length]);
    }

    /// <summary>Skips extensions; none are defined.</summary>
    internal void Extensions()
    {
        ulong present = U64(), total = 0;
        for (; present != 0; present &= present - 1)
        {
            ulong bits = U64();
            if (bits > long.MaxValue || total + bits > long.MaxValue) throw CoderSupport.Corrupt("extension size");
            total += bits;
        }
        if (total != 0) Skip((long)total);
    }

    internal static int UnpackSigned(uint v) => (int)(v >> 1 ^ (0u - (v & 1)));
}
