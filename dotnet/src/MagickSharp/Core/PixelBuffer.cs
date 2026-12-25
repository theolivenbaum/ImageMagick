using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// Reference-counted float storage rented from <see cref="ArrayPool{T}"/>. Images share buffers after Clone() and
/// detach on first write (copy-on-write, like MagickCore's pixel cache). If an owner forgets to dispose, the array is
/// simply garbage collected rather than returned to the pool.
/// </summary>
internal sealed class PixelBuffer
{
    private float[]? _data;
    private int _references = 1;

    public int Length { get; }
    public float[] Data => _data ?? throw new ObjectDisposedException(nameof(PixelBuffer));
    public bool IsShared => Volatile.Read(ref _references) > 1;

    private FilterRandom? _random;

    /// <summary>A place chosen at random for a virtual pixel. As in the original, each pixel cache has a generator of its own.</summary>
    public (int X, int Y) RandomPosition(string? seed, int width, int height)
    {
        lock (this)
        {
            _random ??= FilterRandom.FromSeed(seed);
            int y = Math.Min((int)(height * _random.Next()), height - 1);
            return (Math.Min((int)(width * _random.Next()), width - 1), y);
        }
    }

    public PixelBuffer(int length, bool clear)
    {
        Length = length;
        _data = ArrayPool<float>.Shared.Rent(Math.Max(length, 1));
        if (clear) _data.AsSpan(0, length).Clear();
    }

    public PixelBuffer AddReference()
    {
        Interlocked.Increment(ref _references);
        return this;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        float[]? data = Interlocked.Exchange(ref _data, null);
        if (data is not null) ArrayPool<float>.Shared.Return(data);
    }
}
