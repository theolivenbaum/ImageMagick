using System.Buffers;

namespace MagickSharp;

/// <summary>Growable byte writer over <see cref="ArrayPool{T}"/>; dispose to return the storage.</summary>
public sealed class PooledBufferWriter(int initialCapacity = 1 << 16) : IBufferWriter<byte>, IDisposable
{
    private byte[] _data = ArrayPool<byte>.Shared.Rent(initialCapacity);

    public int WrittenCount { get; private set; }
    public ReadOnlySpan<byte> WrittenSpan => _data.AsSpan(0, WrittenCount);
    public ReadOnlyMemory<byte> WrittenMemory => _data.AsMemory(0, WrittenCount);

    /// <summary>Written bytes, for back-patching lengths and offsets.</summary>
    public Span<byte> MutableWrittenSpan => _data.AsSpan(0, WrittenCount);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _data.Length - WrittenCount);
        WrittenCount += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return _data.AsMemory(WrittenCount); }
    public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return _data.AsSpan(WrittenCount); }
    public void Clear() => WrittenCount = 0;

    private void Ensure(int sizeHint)
    {
        int needed = checked(WrittenCount + Math.Max(sizeHint, 1));
        if (needed <= _data.Length) return;
        byte[] bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max((long)needed, _data.Length * 2L), Array.MaxLength));
        WrittenSpan.CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_data);
        _data = bigger;
    }

    public void Dispose()
    {
        byte[] d = Interlocked.Exchange(ref _data, []);
        if (d.Length > 0) ArrayPool<byte>.Shared.Return(d);
        WrittenCount = 0;
    }
}
