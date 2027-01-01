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
    public float[] Data => _data ?? throw new ObjectDisposedException(nameof(Image));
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

    /// <summary>What disposed images have: any use of it throws.</summary>
    public static readonly PixelBuffer Gone = new();

    private PixelBuffer() { }

    public PixelBuffer(int length, bool clear)
    {
        Length = length;
        try { _data = ArrayPool<float>.Shared.Rent(Math.Max(length, 1)); }
        catch (OutOfMemoryException e) { throw new MagickException("memory allocation failed", e); }
        if (clear) _data.AsSpan(0, length).Clear();
    }

    public PixelBuffer AddReference()
    {
        ObjectDisposedException.ThrowIf(ReferenceEquals(this, Gone), typeof(Image));
        Interlocked.Increment(ref _references);
        return this;
    }

    private IndexPlane? _indexes;

    /// <summary>The colormap indices of the pixels, if they are still known.</summary>
    public IndexPlane? Indexes => Volatile.Read(ref _indexes);

    /// <summary>
    /// Keeps the indices that the pixels were made from. They count as one more owner of the pixels, so that whoever wants to
    /// write finds the buffer shared and drops them (<see cref="DropIndexes"/>); writing itself has nothing more to check.
    /// </summary>
    public void Attach(IndexPlane indexes)
    {
        AddReference();
        if (Interlocked.CompareExchange(ref _indexes, indexes, null) is null) return;
        indexes.Dispose();
        Release();
    }

    /// <summary>Whether somebody else has these pixels, too.</summary>
    public bool HasOtherOwners => Volatile.Read(ref _references) > (Indexes is null ? 1 : 2);

    /// <summary>Forgets the indices of pixels that nobody else has and that are about to change.</summary>
    public void DropIndexes()
    {
        if (HasOtherOwners || Interlocked.Exchange(ref _indexes, null) is not { } plane) return;
        plane.Dispose();
        Interlocked.Decrement(ref _references);
    }

    public void Release()
    {
        if (ReferenceEquals(this, Gone)) return;
        int left = Interlocked.Decrement(ref _references);
        if (left == 1 && Interlocked.Exchange(ref _indexes, null) is { } plane)
        {
            plane.Dispose();
            left = Interlocked.Decrement(ref _references);
        }
        if (left != 0) return;
        float[]? data = Interlocked.Exchange(ref _data, null);
        if (data is not null) ArrayPool<float>.Shared.Return(data);
    }
}

/// <summary>One index per pixel into a colormap of up to 256 colours. The bytes come from the pool.</summary>
internal sealed class IndexPlane(byte[] indices, PixelColor[] map) : IDisposable
{
    private byte[]? _indices = indices;

    public byte[] Indices => _indices ?? throw new ObjectDisposedException(nameof(IndexPlane));

    /// <summary>The colormap that the indices belong to; for another one they mean nothing.</summary>
    public PixelColor[] Map { get; } = map;

    public static byte[] Rent(int count) => Coders.Zlib.Pool.Rent(count);

    /// <summary>Gives back what was rented and not handed over to a plane.</summary>
    public static void Return(byte[] indices) => Coders.Zlib.Pool.Return(indices);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _indices, null) is { } bytes) Coders.Zlib.Pool.Return(bytes);
    }
}
