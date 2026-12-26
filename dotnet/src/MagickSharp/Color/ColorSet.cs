using System.Buffers;
using System.Runtime.Intrinsics;
using S = System.Runtime.Intrinsics.Vector128<float>;

namespace MagickSharp;

/// <summary>The distinct colours of an image, as found by the histogram tree of histogram.c.</summary>
internal sealed class ColorSet : IDisposable
{
    private readonly Image _image;
    private int[] _slots;               // position + 1 in _first, 0 = free
    private int[] _first;               // the first pixel of each colour
    private int _mask;

    public int Count { get; private set; }

    /// <param name="limit">Stop looking once there are more colours than this.</param>
    public ColorSet(Image image, int limit = int.MaxValue)
    {
        _image = image;
        _slots = ArrayPool<int>.Shared.Rent(1 << 16);
        _mask = (1 << 16) - 1;
        _slots.AsSpan(0, _mask + 1).Clear();
        _first = ArrayPool<int>.Shared.Rent(1 << 15);
        ReadOnlySpan<float> pixels = image.Pixels;
        int n = image.Channels, total = image.Width * image.Height;
        for (int i = 0; i < total && Count <= limit; i++)
        {
            if (i % 4096 == 0) Cancellation.Check();
            ReadOnlySpan<float> p = pixels.Slice(i * n, n);
            if (i > 0 && p.SequenceEqual(pixels.Slice((i - 1) * n, n))) continue;
            Add(pixels, p, i, n);
        }
    }

    public void Dispose()
    {
        ArrayPool<int>.Shared.Return(_slots);
        ArrayPool<int>.Shared.Return(_first);
    }

    private static int Hash(ReadOnlySpan<float> pixel)
    {
        ulong h = 0;
        foreach (float f in pixel) h = (h ^ BitConverter.SingleToUInt32Bits(f + 0f)) * 0x9E3779B97F4A7C15UL;    // + 0 turns -0 into 0
        return (int)(h >> 32);
    }

    private void Add(ReadOnlySpan<float> pixels, ReadOnlySpan<float> pixel, int position, int n)
    {
        int slot = Hash(pixel) & _mask;
        while (_slots[slot] != 0)
        {
            if (pixels.Slice(_first[_slots[slot] - 1] * n, n).SequenceEqual(pixel)) return;
            slot = (slot + 1) & _mask;
        }
        if (Count == _first.Length)
        {
            int[] larger = ArrayPool<int>.Shared.Rent(Count * 2);
            _first.AsSpan(0, Count).CopyTo(larger);
            ArrayPool<int>.Shared.Return(_first);
            _first = larger;
        }
        _first[Count++] = position;
        _slots[slot] = Count;
        if (Count * 2 > _mask) Grow(pixels, n);
    }

    private void Grow(ReadOnlySpan<float> pixels, int n)
    {
        int size = (_mask + 1) * 4;
        ArrayPool<int>.Shared.Return(_slots);
        _slots = ArrayPool<int>.Shared.Rent(size);
        _slots.AsSpan(0, size).Clear();
        _mask = size - 1;
        for (int i = 0; i < Count; i++)
        {
            int slot = Hash(pixels.Slice(_first[i] * n, n)) & _mask;
            while (_slots[slot] != 0) slot = (slot + 1) & _mask;
            _slots[slot] = i + 1;
        }
    }

    /// <summary>Writes the colours in tree order; colours of one leaf (the upper seven bits agree) stay in image order.</summary>
    public void CopyTo(Span<float> row)
    {
        ReadOnlySpan<float> pixels = _image.Pixels;
        int n = _image.Channels, alpha = _image.AlphaIndex;
        ulong[] keys = ArrayPool<ulong>.Shared.Rent(Count);
        for (int i = 0; i < Count; i++)
        {
            ReadOnlySpan<float> p = pixels.Slice(_first[i] * n, n);
            S color = Vector128.Create(p[0], p[n > 2 ? 1 : 0], p[n > 2 ? 2 : 0], alpha < 0 ? 0f : p[alpha]);
            S clamped = ColorOctree.Narrow(ColorOctree.Clamp(ColorOctree.Widen(color)));
            keys[i] = (ulong)(ColorOctree.Path(ColorOctree.ToBytes(clamped), alpha >= 0) >> 4) << 32 | (uint)i;
        }
        keys.AsSpan(0, Count).Sort();
        for (int i = 0; i < Count; i++) pixels.Slice(_first[(int)(uint)keys[i]] * n, n).CopyTo(row[(i * n)..]);
        ArrayPool<ulong>.Shared.Return(keys);
    }
}
