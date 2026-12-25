using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// The rows a kernel covers, padded left and right with virtual pixels and kept in a ring so that moving down one row
/// copies one row. T is float, or double where rounding would show. Each row ends with a vector of slack, so whole
/// vectors may be read past its last sample.
/// </summary>
internal sealed class KernelRows<T> : IDisposable where T : unmanaged, INumber<T>
{
    private readonly Image _image;
    private readonly int _offsetX, _offsetY, _kernelHeight, _padded;
    private readonly bool _premultiply;
    private readonly T[] _ring;
    private readonly float[] _line;
    private int _next = int.MinValue;

    /// <summary>Distance between ring rows, in samples.</summary>
    public int Stride { get; }

    /// <summary><paramref name="premultiply"/> multiplies colour samples by normalised alpha.</summary>
    public KernelRows(Image image, int kernelWidth, int kernelHeight, int offsetX, int offsetY, bool premultiply = false)
    {
        _image = image;
        (_offsetX, _offsetY, _kernelHeight, _premultiply) = (offsetX, offsetY, kernelHeight, premultiply);
        _padded = checked((image.Width + kernelWidth - 1) * image.Channels);
        Stride = _padded + Vector512<float>.Count;
        _ring = ArrayPool<T>.Shared.Rent(checked(Stride * kernelHeight));
        // For float the ring rows are filled directly.
        _line = typeof(T) == typeof(float) ? [] : ArrayPool<float>.Shared.Rent(Stride);
    }

    public ReadOnlySpan<T> Ring => _ring;

    /// <summary>Makes the window of output row <paramref name="y"/> available. Rows must be visited in order.</summary>
    public void MoveTo(int y)
    {
        int first = y - _offsetY, end = first + _kernelHeight;
        for (int r = Math.Max(first, _next); r < end; r++) Load(r);
        _next = end;
    }

    /// <summary>Start of kernel row <paramref name="v"/> for output row <paramref name="y"/> in <see cref="Ring"/>.</summary>
    public int RowStart(int y, int v)
    {
        int m = (y - _offsetY + v) % _kernelHeight;
        return (m < 0 ? m + _kernelHeight : m) * Stride;
    }

    private void Load(int row)
    {
        int start = RowStart(row + _offsetY, 0);
        if (typeof(T) == typeof(float))
        {
            Span<float> r = ((float[])(object)_ring).AsSpan(start, Stride);
            VirtualPixels.CopyRow(_image, -_offsetX, row, _padded / _image.Channels, r);
        }
        else
        {
            VirtualPixels.CopyRow(_image, -_offsetX, row, _padded / _image.Channels, _line);
            FilterSimd.Widen(_line.AsSpan(0, Stride), ((double[])(object)_ring).AsSpan(start, Stride));
        }
        if (_premultiply) Premultiply(_ring.AsSpan(start, Stride), _image.Channels);
    }

    private static void Premultiply(Span<T> row, int channels)
    {
        T scale = T.CreateTruncating(Quantum.Scale);
        if (channels is 2 or 4)
        {
            Vector512<T> vs = Vector512.Create(scale), one = Vector512<T>.One, mask = FilterSimd.AlphaLanes<T>(channels);
            for (; row.Length >= Vector512<T>.Count; row = row[Vector512<T>.Count..])
            {
                Vector512<T> p = Vector512.Create<T>(row);
                (p * Vector512.ConditionalSelect(mask, one, FilterSimd.SplatAlpha(p, channels) * vs)).CopyTo(row);
            }
            return;
        }
        for (; row.Length >= channels; row = row[channels..])
        {
            T a = row[channels - 1] * scale;
            for (int c = 0; c < channels - 1; c++) row[c] *= a;
        }
    }

    public void Dispose()
    {
        ArrayPool<T>.Shared.Return(_ring);
        if (_line.Length > 0) ArrayPool<float>.Shared.Return(_line);
    }
}
