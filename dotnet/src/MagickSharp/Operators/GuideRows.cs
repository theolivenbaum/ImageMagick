using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>
/// Pixel intensities of the rows a window covers, padded with virtual pixels and kept in a ring like
/// <see cref="KernelRows{T}"/>.
/// </summary>
internal sealed class GuideRows : IDisposable
{
    public enum Mode
    {
        /// <summary>GetPixelIntensity().</summary>
        Exact,
        /// <summary>The intensity stored in a quantum, as in a gray copy of the image.</summary>
        Single,
        /// <summary>ClampPixel() of the intensity.</summary>
        Clamped,
        /// <summary>ScaleQuantumToChar() of the intensity.</summary>
        Byte,
    }

    /// <summary>Doubles that may be read past the end of a row.</summary>
    private const int Slack = 16;

    private readonly Image _image;
    private readonly int _windowHeight, _offsetX, _offsetY, _width;
    private readonly Mode _mode;
    private readonly double[] _ring;
    private readonly float[] _line;
    private readonly bool _random;
    private int _next = int.MinValue;

    public GuideRows(Image image, int windowWidth, int windowHeight, int offsetX, int offsetY, Mode mode)
    {
        _image = image;
        _random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        (_windowHeight, _offsetX, _offsetY, _mode) = (windowHeight, offsetX, offsetY, mode);
        _width = checked(image.Width + windowWidth - 1);
        _ring = ArrayPool<double>.Shared.Rent(checked((_width + Slack) * windowHeight));
        _line = ArrayPool<float>.Shared.Rent(checked(_width * image.Channels));
        _ring.AsSpan(0, (_width + Slack) * windowHeight).Clear();
    }

    /// <summary>Makes the window of output row <paramref name="y"/> available. Rows must be visited in order.</summary>
    public void MoveTo(int y)
    {
        int first = y - _offsetY, end = first + _windowHeight;
        // The original fetches the whole window for each row, so random pixels differ from one to the next.
        if (_random) _next = first;
        for (int r = Math.Max(first, _next); r < end; r++)
        {
            VirtualPixels.CopyRow(_image, -_offsetX, r, _width, _line);
            Span<double> d = _ring.AsSpan(Start(r), _width);
            FilterIntensity.Row(_line.AsSpan(0, _width * _image.Channels), _image.Channels, _image.ColorChannels,
                _image.Colorspace, _image.Attributes.Intensity, d, _image.Masks is not null);
            switch (_mode)
            {
                case Mode.Single: foreach (ref double v in d) v = (float)v; break;
                case Mode.Clamped: foreach (ref double v in d) v = Quantum.ClampPixel(v); break;
                case Mode.Byte: foreach (ref double v in d) v = Quantum.ToByte((float)v); break;
            }
        }
        _next = end;
    }

    /// <summary>
    /// Window row <paramref name="v"/> for output row <paramref name="y"/>; element x + u belongs to window column u of
    /// output pixel x.
    /// </summary>
    public ReadOnlySpan<double> Row(int y, int v) => _ring.AsSpan(Start(y - _offsetY + v), _width + Slack);

    private int Start(int row)
    {
        int m = row % _windowHeight;
        return (m < 0 ? m + _windowHeight : m) * (_width + Slack);
    }

    public void Dispose()
    {
        ArrayPool<double>.Shared.Return(_ring);
        ArrayPool<float>.Shared.Return(_line);
    }
}
