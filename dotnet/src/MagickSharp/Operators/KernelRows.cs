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
    private readonly float[]? _columns;
    private readonly bool _random;
    private int _next = int.MinValue;

    /// <summary>Distance between ring rows, in samples.</summary>
    public int Stride { get; }

    /// <summary>
    /// <paramref name="premultiply"/> multiplies colour samples by normalised alpha. <paramref name="byColumns"/> tells that
    /// the original visits the image column by column, which decides which random virtual pixel goes where.
    /// </summary>
    public KernelRows(Image image, int kernelWidth, int kernelHeight, int offsetX, int offsetY, bool premultiply = false, bool byColumns = false)
    {
        _image = image;
        _random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        (_offsetX, _offsetY, _kernelHeight, _premultiply) = (offsetX, offsetY, kernelHeight, premultiply);
        _padded = checked((image.Width + kernelWidth - 1) * image.Channels);
        Stride = _padded + Vector512<float>.Count;
        _ring = ArrayPool<T>.Shared.Rent(checked(Stride * kernelHeight));
        // For float the ring rows are filled directly.
        _line = typeof(T) == typeof(float) ? [] : ArrayPool<float>.Shared.Rent(Stride);
        if (byColumns && _random) _columns = RandomColumns();
    }

    /// <summary>Random pixels above and below the image, drawn column by column.</summary>
    private float[] RandomColumns()
    {
        int ch = _image.Channels, below = _kernelHeight - 1 - _offsetY;
        float[] rows = new float[checked((_offsetY + below) * _image.Stride)];
        for (int x = 0; x < _image.Width; x++)
            for (int v = 0; v < _offsetY + below; v++)
                VirtualPixels.CopyPixel(_image, x, v < _offsetY ? v - _offsetY : _image.Height + v - _offsetY,
                    rows.AsSpan(v * _image.Stride + x * ch, ch));
        return rows;
    }

    private void CopyRow(int row, Span<float> destination)
    {
        if (_columns is null || (uint)row < (uint)_image.Height)
            VirtualPixels.CopyRow(_image, -_offsetX, row, _padded / _image.Channels, destination);
        else
            _columns.AsSpan((row < 0 ? row + _offsetY : row - _image.Height + _offsetY) * _image.Stride, _image.Stride).CopyTo(destination);
    }

    public ReadOnlySpan<T> Ring => _ring;

    /// <summary>Makes the window of output row <paramref name="y"/> available. Rows must be visited in order.</summary>
    public void MoveTo(int y)
    {
        int first = y - _offsetY, end = first + _kernelHeight;
        // The original fetches the whole window for each row, so random pixels differ from one to the next.
        if (_random) _next = first;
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
            CopyRow(row, r);
        }
        else
        {
            CopyRow(row, _line);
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
