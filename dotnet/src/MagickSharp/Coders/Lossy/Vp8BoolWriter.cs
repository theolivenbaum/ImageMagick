using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Arithmetic coder of VP8; port of utils/bit_writer_utils.c.</summary>
internal sealed class Vp8BoolWriter : IDisposable
{
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(1 << 14);
    private int _length;
    private int _range = 254, _value, _pendingBits = -8;
    /// <summary>Bytes of 255 held back, as a carry may still turn them into 0.</summary>
    private int _run;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Put(bool bit, int probability)
    {
        int split = (_range * probability) >> 8;
        if (bit)
        {
            _value += split + 1;
            _range -= split + 1;
        }
        else _range = split;
        if (_range < 127) Normalize();
        return bit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize()
    {
        int shift = BitOperations.LeadingZeroCount((uint)_range + 1) - 24;
        _range = ((_range + 1) << shift) - 1;
        _value <<= shift;
        _pendingBits += shift;
        if (_pendingBits > 0) Flush();
    }

    internal bool PutUniform(bool bit)
    {
        int split = _range >> 1;
        if (bit)
        {
            _value += split + 1;
            _range -= split + 1;
        }
        else _range = split;
        if (_range < 127) Normalize();
        return bit;
    }

    internal void PutBits(int value, int count)
    {
        while (--count >= 0) PutUniform((value >> count & 1) != 0);
    }

    internal void PutSigned(int value, int count)
    {
        if (PutUniform(value != 0)) PutBits(Math.Abs(value) << 1 | (value < 0 ? 1 : 0), count + 1);
    }

    /// <summary>Writes tokens as recorded by <see cref="Vp8Tokens"/>.</summary>
    internal void PutTokens(ReadOnlySpan<ushort> tokens, ReadOnlySpan<byte> probabilities)
    {
        int range = _range, value = _value, pending = _pendingBits;
        foreach (ushort token in tokens)
        {
            int probability = (token & Vp8Tokens.Fixed) != 0 ? token & 0xFF : probabilities[token & 0x3FFF];
            int split = (range * probability) >> 8;
            // All ones for a set bit.
            int bit = (short)token >> 15;
            value += (split + 1) & bit;
            range = bit != 0 ? range - split - 1 : split;
            int shift = BitOperations.LeadingZeroCount((uint)range + 1) - 24;
            range = ((range + 1) << shift) - 1;
            value <<= shift;
            pending += shift;
            if (pending <= 0) continue;
            (_value, _pendingBits) = (value, pending);
            Flush();
            (value, pending) = (_value, _pendingBits);
        }
        (_range, _value, _pendingBits) = (range, value, pending);
    }

    private void Flush()
    {
        int shift = 8 + _pendingBits, bits = _value >> shift;
        _value -= bits << shift;
        _pendingBits -= 8;
        if ((bits & 0xFF) == 0xFF)
        {
            _run++;
            return;
        }
        if (_length + _run + 1 > _buffer.Length) Grow(_length + _run + 1);
        if ((bits & 0x100) != 0 && _length > 0) _buffer[_length - 1]++;
        if (_run > 0)
        {
            _buffer.AsSpan(_length, _run).Fill((bits & 0x100) != 0 ? (byte)0 : (byte)255);
            _length += _run;
            _run = 0;
        }
        _buffer[_length++] = (byte)bits;
    }

    private void Grow(int needed)
    {
        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _buffer.Length * 2));
        _buffer.AsSpan(0, _length).CopyTo(larger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = larger;
    }

    internal void Finish()
    {
        PutBits(0, 9 - _pendingBits);
        _pendingBits = 0;
        Flush();
    }

    internal ReadOnlySpan<byte> Data => _buffer.AsSpan(0, _length);

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
        _length = 0;
    }
}
