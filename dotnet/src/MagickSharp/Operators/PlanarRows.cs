using System.Buffers;
using System.Numerics;

namespace MagickSharp.Operators;

/// <summary>
/// The rows a window covers, split into one plane per channel, padded with virtual pixels and kept in a ring. In an image
/// with alpha the colour planes are multiplied by alpha, and alpha itself is scaled to 0..1, so that
/// sum(w * colour) / sum(w * alpha) is the alpha-weighted mean.
/// </summary>
internal sealed class PlanarRows<T> : IDisposable where T : unmanaged, INumber<T>
{
    /// <summary>Samples that may be read past the end of a plane row.</summary>
    private const int Slack = 16;

    private readonly Image _image;
    private readonly int _windowHeight, _offsetX, _offsetY, _width, _plane;
    private readonly T[] _ring;
    private readonly float[] _line;
    private readonly bool _random;
    private int _next = int.MinValue;

    public PlanarRows(Image image, int windowWidth, int windowHeight, int offsetX, int offsetY)
    {
        _image = image;
        _random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        (_windowHeight, _offsetX, _offsetY) = (windowHeight, offsetX, offsetY);
        _width = checked(image.Width + windowWidth - 1);
        _plane = _width + Slack;
        int length = checked(_plane * image.Channels * windowHeight);
        _ring = ArrayPool<T>.Shared.Rent(length);
        _ring.AsSpan(0, length).Clear();
        _line = ArrayPool<float>.Shared.Rent(checked(_width * image.Channels));
    }

    /// <summary>Makes the window of output row <paramref name="y"/> available. Rows must be visited in order.</summary>
    public void MoveTo(int y)
    {
        int first = y - _offsetY, end = first + _windowHeight;
        // The original fetches the whole window for each row, so random pixels differ from one to the next.
        if (_random) _next = first;
        for (int r = Math.Max(first, _next); r < end; r++) Load(r);
        _next = end;
    }

    /// <summary>
    /// Plane of window row <paramref name="v"/> for output row <paramref name="y"/>; element x + u belongs to window
    /// column u of output pixel x.
    /// </summary>
    public ReadOnlySpan<T> Row(int y, int v, int channel) => _ring.AsSpan(Start(y - _offsetY + v, channel), _plane);

    private int Start(int row, int channel)
    {
        int m = row % _windowHeight;
        return ((m < 0 ? m + _windowHeight : m) * _image.Channels + channel) * _plane;
    }

    private void Load(int row)
    {
        int ch = _image.Channels, cc = _image.ColorChannels;
        VirtualPixels.CopyRow(_image, -_offsetX, row, _width, _line);
        ReadOnlySpan<float> s = _line.AsSpan(0, _width * ch);
        if (!_image.HasAlpha)
        {
            for (int c = 0; c < ch; c++)
            {
                Span<T> d = _ring.AsSpan(Start(row, c), _width);
                for (int x = 0, i = c; x < d.Length && i < s.Length; x++, i += ch) d[x] = T.CreateTruncating(s[i]);
            }
            return;
        }
        Span<T> alpha = _ring.AsSpan(Start(row, cc), _width);
        T scale = T.CreateTruncating(Quantum.Scale);
        for (int x = 0, i = cc; x < alpha.Length && i < s.Length; x++, i += ch) alpha[x] = T.CreateTruncating(s[i]) * scale;
        for (int c = 0; c < cc; c++)
        {
            Span<T> d = _ring.AsSpan(Start(row, c), _width)[..alpha.Length];
            for (int x = 0, i = c; x < alpha.Length && i < s.Length; x++, i += ch) d[x] = T.CreateTruncating(s[i]) * alpha[x];
        }
    }

    public void Dispose()
    {
        ArrayPool<T>.Shared.Return(_ring);
        ArrayPool<float>.Shared.Return(_line);
    }
}
