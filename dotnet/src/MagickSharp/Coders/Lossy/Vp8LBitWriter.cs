using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>Little-endian bit writer of VP8L streams that can go back to an earlier position.</summary>
internal sealed class Vp8LBitWriter(int capacity) : IDisposable
{
    internal readonly record struct Mark(int Length, ulong Bits, int Used);

    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, 1024));
    private int _length;
    private ulong _bits;
    private int _used;

    /// <summary>Appends up to 32 bits.</summary>
    internal void Put(uint value, int count)
    {
        _bits |= (ulong)value << _used;
        _used += count;
        if (_used >= 32) Flush();
    }

    private void Flush()
    {
        if (_length + 8 > _buffer.Length)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
            _buffer.AsSpan(0, _length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), (uint)_bits);
        _length += 4;
        _bits >>= 32;
        _used -= 32;
    }

    /// <summary>Size in bytes, counting a last partial byte.</summary>
    internal int ByteCount => _length + (_used + 7) / 8;

    internal Mark Position => new(_length, _bits, _used);

    internal void Rewind(Mark mark) => (_length, _bits, _used) = (mark.Length, mark.Bits, mark.Used);

    /// <summary>Copies what was written since a mark, to go on from there later.</summary>
    internal (byte[] Data, Mark End) Capture(Mark since)
    {
        byte[] copy = ArrayPool<byte>.Shared.Rent(_length - since.Length + 1);
        _buffer.AsSpan(since.Length, _length - since.Length).CopyTo(copy);
        return (copy, Position);
    }

    internal void Restore(Mark since, (byte[] Data, Mark End) captured)
    {
        captured.Data.AsSpan(0, captured.End.Length - since.Length).CopyTo(_buffer.AsSpan(since.Length));
        Rewind(captured.End);
    }

    /// <summary>Pads to a whole byte and returns the data.</summary>
    internal ReadOnlySpan<byte> Finish()
    {
        int length = ByteCount;
        if (_used > 0)
        {
            _used = 32;
            Flush();
        }
        return _buffer.AsSpan(0, length);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }
}
