// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Writes bits, lowest first, to pooled memory.</summary>
internal sealed class JxlBitWriter : IDisposable
{
    private byte[] _buffer = [];
    private int _length, _bits;
    private ulong _pending;

    internal long BitCount => _length * 8L + _bits;

    /// <summary>The whole bytes; call <see cref="Align"/> first.</summary>
    internal ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    public void Dispose()
    {
        if (_buffer.Length > 0) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
        _length = 0;
    }

    /// <summary>Starts anew; the writer must be aligned.</summary>
    internal void Clear() => _length = 0;

    /// <summary>Makes sure that the next writes do not have to grow the buffer.</summary>
    internal void Reserve(long bytes)
    {
        long need = _length + bytes + 16;
        if (need <= _buffer.Length) return;
        byte[] next = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(Math.Max(need, Math.Min(_buffer.Length * 2L, Array.MaxLength))));
        _buffer.AsSpan(0, _length).CopyTo(next);
        if (_buffer.Length > 0) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    /// <summary>Writes up to 56 bits. <paramref name="value"/> must not have others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Write(int bits, ulong value)
    {
        _pending |= value << _bits;
        _bits += bits;
        if (_buffer.Length - _length < 16) Reserve(256);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_length), _pending);
        int bytes = _bits >> 3;
        _length += bytes;
        // Fewer than 64 bits are pending, so that at most 7 bytes leave.
        _pending >>= bytes * 8;
        _bits &= 7;
    }

    internal void Write(bool value) => Write(1, value ? 1u : 0u);

    internal void Align()
    {
        if (_bits > 0) Write(8 - _bits, 0);
    }

    /// <summary>Appends bytes; the writer must be aligned.</summary>
    internal void Append(ReadOnlySpan<byte> bytes)
    {
        Reserve(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_length));
        _length += bytes.Length;
    }

    /// <summary>Appends all bits of another writer.</summary>
    internal void Append(JxlBitWriter other)
    {
        Reserve(other._length + 8L);
        ReadOnlySpan<byte> s = other.Written;
        for (; s.Length >= 4; s = s[4..]) Write(32, BinaryPrimitives.ReadUInt32LittleEndian(s));
        foreach (byte b in s) Write(8, b);
        Write(other._bits, other._pending);
    }

    /// <summary>A number in one of four ranges, each an offset and a number of raw bits.</summary>
    internal void U32(uint value, uint o0, int b0, uint o1, int b1, uint o2, int b2, uint o3, int b3)
    {
        int best = -1, bits = int.MaxValue;
        uint offset = 0;
        Try(0, o0, b0);
        Try(1, o1, b1);
        Try(2, o2, b2);
        Try(3, o3, b3);
        if (best < 0) throw new MagickException($"JPEG XL: {value} can not be stored");
        Write(2, (uint)best);
        Write(bits, value - offset);

        void Try(int selector, uint o, int b)
        {
            if (value >= o && value - o <= (1ul << b) - 1 && b < bits) (best, bits, offset) = (selector, b, o);
        }
    }

    internal void U64(ulong value)
    {
        if (value == 0) Write(2, 0);
        else if (value <= 16)
        {
            Write(2, 1);
            Write(4, value - 1);
        }
        else if (value <= 272)
        {
            Write(2, 2);
            Write(8, value - 17);
        }
        else
        {
            Write(2, 3);
            Write(12, value & 4095);
            value >>= 12;
            int shift = 12;
            while (value > 0 && shift < 60)
            {
                Write(1, 1);
                Write(8, value & 255);
                value >>= 8;
                shift += 8;
            }
            if (value > 0)
            {
                Write(1, 1);
                Write(4, value & 15);
            }
            else Write(1, 0);
        }
    }

    internal void Enum(int value) => U32((uint)value, 0, 0, 1, 0, 2, 4, 18, 6);

    internal void F16(float value) => Write(16, BitConverter.HalfToUInt16Bits((Half)value));

    internal static uint PackSigned(int value) => (uint)(value << 1 ^ value >> 31);

    internal static int CeilLog2(int value) => value <= 1 ? 0 : BitOperations.Log2((uint)value - 1) + 1;
}
