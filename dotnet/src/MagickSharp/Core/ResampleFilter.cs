using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp;

/// <summary>
/// Reads an image through an elliptical area: MagickCore/resample.c (EWA with clamped axes and a filter lookup table).
/// Set the area with <see cref="Scale"/>, then <see cref="Sample"/> any number of points. Not safe for sharing between
/// threads; give each its own <see cref="Clone"/>.
/// </summary>
/// <remarks>
/// Multiplications are fused where the compiled original fuses them: the table index truncates, so a difference in the last
/// bit can select another weight.
/// </remarks>
public sealed class ResampleFilter : IDisposable
{
    private const int TableSize = 1024;

    private sealed class Average
    {
        /// <summary>Red, green, blue and black, then alpha; a gray image has its sample in all three colours.</summary>
        public double[]? Color;
    }

    private readonly Image _image;
    private readonly VirtualPixelMethod _virtualPixel;
    private readonly InterpolateMethod _interpolate;
    private readonly double[]? _weights;
    private readonly double _support;
    private readonly Average _average;
    private float[] _scratch = [];
    private double[] _constant = [];
    private double[]? _background;
    private bool _blends;
    private double _a, _b, _c, _verticalLimit, _horizontalLimit, _halfWidth, _slope;
    private bool _limitReached;

    /// <summary>Uses the image's filter (default Robidoux), interpolation and virtual pixel method.</summary>
    public ResampleFilter(Image image) : this(image, image.Attributes.Filter) { }

    public ResampleFilter(Image image, FilterType filter)
    {
        _image = image;
        _virtualPixel = image.Attributes.VirtualPixel;
        _interpolate = image.Attributes.Interpolate;
        _average = new();
        _blends = image.HasAlpha;
        if (filter == FilterType.Undefined) filter = FilterType.Robidoux;
        if (filter == FilterType.Point) return; // no area sampling, only interpolation
        ResizeFilter weights = new(image.Attributes, filter, cylindrical: true);
        _support = weights.Support;
        _weights = new double[TableSize];
        double scale = _support * Math.Sqrt(1.0 / TableSize);
        for (int q = 0; q < TableSize; q++) _weights[q] = weights.Weight(Math.Sqrt(q) * scale);
        Scale(1.0, 0.0, 0.0, 1.0);
    }

    private ResampleFilter(ResampleFilter other)
    {
        _image = other._image;
        _virtualPixel = other._virtualPixel;
        _interpolate = other._interpolate;
        _weights = other._weights;
        _support = other._support;
        _average = other._average;
        _blends = other._blends;
        (_a, _b, _c, _limitReached) = (other._a, other._b, other._c, other._limitReached);
        (_verticalLimit, _horizontalLimit) = (other._verticalLimit, other._horizontalLimit);
        (_halfWidth, _slope) = (other._halfWidth, other._slope);
    }

    /// <summary>A copy for another thread; the table is shared.</summary>
    public ResampleFilter Clone() => new(this);

    public void Dispose()
    {
        if (_scratch.Length > 0) ArrayPool<float>.Shared.Return(_scratch);
        _scratch = [];
    }

    /// <summary>
    /// ScaleResampleFilter(): the area one output pixel covers in the source, as the derivatives of source x (dux, duy) and
    /// source y (dvx, dvy) by output x and y.
    /// </summary>
    public void Scale(double dux, double duy, double dvx, double dvy)
    {
        _limitReached = false;
        if (_weights is null) return;
        // ClampUpAxes(): singular value decomposition, with axes no shorter than a pixel.
        double n11 = Dot(dux, dux, duy, duy), n12 = Dot(dux, dvx, duy, dvy), n22 = Dot(dvx, dvx, dvy, dvy);
        double det = Math.FusedMultiplyAdd(dux, dvy, -(duy * dvx)), twice = det + det, norm2 = n11 + n22;
        double discriminant = (norm2 + twice) * (norm2 - twice);
        double root = Math.Sqrt(discriminant > 0.0 ? discriminant : 0.0);
        double s1 = 0.5 * (norm2 + root), s2 = 0.5 * (norm2 - root), d1 = s1 - n11, d2 = s1 - n22;
        bool first = d1 * d1 >= d2 * d2;
        double x = first ? n12 : d2, y = first ? d1 : n12, length = Math.Sqrt(Dot(n12, n12, first ? d1 : d2, first ? d1 : d2));
        (x, y) = length > 0.0 ? (x / length, y / length) : (1.0, 0.0);
        double major = s1 <= 1.0 ? 1.0 : Math.Sqrt(s1), minor = s2 <= 1.0 ? 1.0 : Math.Sqrt(s2);
        double majorX = x * major, majorY = y * major, minorX = -y * minor, minorY = x * minor;

        // The ellipse a u^2 + b u v + c v^2 = f.
        double a = Dot(majorY, majorY, minorY, minorY), b = -2.0 * Dot(majorX, majorY, minorX, minorY);
        double c = Dot(majorX, majorX, minorX, minorX), f = major * minor;
        f *= f;
        _limitReached = true;
        if (!(4 * a * c - b * b <= double.MaxValue)) return;
        f *= _support;
        f *= _support;
        double area = Math.FusedMultiplyAdd(a, c, -(0.25 * b * b));
        if (!(a > 0.0) || !(area > 0.0) || !(f <= double.MaxValue)) return;
        _horizontalLimit = Math.Sqrt(c * f / area);
        _verticalLimit = Math.Sqrt(a * f / area);
        _halfWidth = Math.Sqrt(f / a);
        _slope = -b / (2.0 * a);
        if (!(_halfWidth * _verticalLimit <= 4.0 * ((double)_image.Width * _image.Height))) return;
        _limitReached = false;
        double scale = TableSize * Quantum.SafeReciprocal(f);
        (_a, _b, _c) = (a * scale, b * scale, c * scale);
    }

    /// <summary>a*b + c*d the way a contracting compiler evaluates it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Dot(double a, double b, double c, double d) => Math.FusedMultiplyAdd(a, b, c * d);

    /// <summary>
    /// ResamplePixelColor(): the weighted average around a point; whole numbers are pixel centres. The result has the
    /// image's channel layout.
    /// </summary>
    public void Sample(double u, double v, Span<double> pixel)
    {
        if (!Resample(u, v, pixel)) return;
        CopyConstant(pixel, _image.ColorChannels);
        if (_image.HasAlpha) pixel[_image.AlphaIndex] = _constant[4];
    }

    /// <summary>
    /// Whether the colour sampled last has an alpha trait. Adding up an area leaves that as it was, everything else sets it, as
    /// the original keeps one colour for a whole row. Without the trait colours are not weighted by alpha and come out opaque.
    /// </summary>
    internal bool Blends { get => _blends; set => _blends = value; }

    /// <summary>
    /// Like <see cref="Sample"/>, for an image with <paramref name="colors"/> colour channels, which are three for a gray
    /// image that meets coloured backgrounds. Returns the alpha.
    /// </summary>
    internal double SampleColor(double u, double v, Span<double> pixel, int colors)
    {
        if (Resample(u, v, pixel[.._image.Channels]))
        {
            CopyConstant(pixel, colors);
            return _constant[4];
        }
        double alpha = _image.HasAlpha ? pixel[_image.AlphaIndex] : Quantum.Opaque;
        if (colors > _image.ColorChannels) pixel[1] = pixel[2] = pixel[0];
        return alpha;
    }

    private void CopyConstant(Span<double> pixel, int colors)
    {
        _constant.AsSpan(0, colors).CopyTo(pixel);
        // The original writes red, green and blue in turn, all into the gray channel.
        if (colors == 1) pixel[0] = _constant[2];
    }

    /// <summary>True when the result is not in <paramref name="pixel"/> but in <see cref="_constant"/>.</summary>
    private bool Resample(double u, double v, Span<double> pixel)
    {
        if (_weights is not null)
        {
            if (OutsideIsPlain(u, v))
            {
                Interpolation.Sample(_image, InterpolateMethod.Integer, u, v, pixel);
                _blends = _image.HasAlpha;
                return false;
            }
            if (_limitReached) return SampleLimit(u, v, pixel);
            if (SampleEllipse(u, v, pixel)) return false;
        }
        if (_interpolate == InterpolateMethod.Background)
        {
            _constant = _background ??= ToArray(_image.Attributes.Background);
            _blends = _image.Attributes.Background.HasAlpha;
            return true;
        }
        Interpolation.Sample(_image, _interpolate, u, v, pixel);
        _blends = _image.HasAlpha;
        return false;
    }

    private static double[] ToArray(in PixelColor c) => [c.Red, c.Green, c.Blue, c.Black, c.HasAlpha ? c.Alpha : Quantum.Opaque];

    /// <summary>True when the whole area lies outside the image where the virtual pixels are all alike.</summary>
    private bool OutsideIsPlain(double u, double v)
    {
        double w = _image.Width - 1.0, h = _image.Height - 1.0;
        bool left = u + _horizontalLimit < 0.0, right = u - _horizontalLimit > w;
        bool above = v + _verticalLimit < 0.0, below = v - _verticalLimit > h;
        return _virtualPixel switch
        {
            VirtualPixelMethod.Background or VirtualPixelMethod.Transparent or VirtualPixelMethod.Black
                or VirtualPixelMethod.Gray or VirtualPixelMethod.White or VirtualPixelMethod.Mask
                => _limitReached || left || right || above || below,
            VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge => (left || right) && (above || below),
            VirtualPixelMethod.HorizontalTile => above || below,
            VirtualPixelMethod.VerticalTile => left || right,
            VirtualPixelMethod.Dither => (u + _horizontalLimit < -32.0 || u - _horizontalLimit > w + 32.0)
                && (v + _verticalLimit < -32.0 || v - _verticalLimit > h + 32.0),
            _ => false,
        };
    }

    /// <summary>The area is too large to add up: settle for something like its average.</summary>
    private bool SampleLimit(double u, double v, Span<double> pixel)
    {
        _blends = _image.HasAlpha;
        switch (_virtualPixel)
        {
            case VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge or VirtualPixelMethod.Dither
                or VirtualPixelMethod.HorizontalTileEdge or VirtualPixelMethod.VerticalTileEdge:
                Interpolation.Sample(_image, InterpolateMethod.Average, u, v, pixel);
                return false;
            case VirtualPixelMethod.HorizontalTile or VirtualPixelMethod.VerticalTile:
                Interpolation.Sample(_image, InterpolateMethod.Integer, -1.0, -1.0, pixel);
                return false;
            default:
                lock (_average) _constant = _average.Color ??= AverageOfImage();
                return true;
        }
    }

    private double[] AverageOfImage()
    {
        using Image one = _image.Clone();
        Operators.Resize.Apply(one, 1, 1, FilterType.Box);
        double[] p = ToArray(one.GetPixel(0, 0));
        if (_virtualPixel != VirtualPixelMethod.CheckerTile) return p;
        // Half of the plane is the background colour.
        double[] other = ToArray(_image.Attributes.Background);
        double wa = Quantum.Scale * p[4], wb = Quantum.Scale * other[4];
        for (int c = 0; c < 3; c++) p[c] = (p[c] * wa + wb * other[c]) / (wa + wb);
        p[4] = (p[4] + other[4]) / 2;
        return p;
    }

    private bool SampleEllipse(double u0, double v0, Span<double> pixel)
    {
        int top = Ceiling(v0 - _verticalLimit), bottom = Interpolation.Floor(v0 + _verticalLimit);
        double u1 = Math.FusedMultiplyAdd(top - v0, _slope, u0) - _halfWidth;
        int width = (int)(2.0 * _halfWidth) + 1, ch = _image.Channels;
        ReadOnlySpan<double> table = _weights;
        table = table[..TableSize];
        double a = _a, b = _b, c = _c, ddq = 2 * a, plain = 0, weighted = 0, black = 0, alphaSum = 0;
        bool hasAlpha = _image.HasAlpha && _blends;
        Vector256<double> sum = Vector256<double>.Zero;
        for (int v = top; v <= bottom; v++)
        {
            int left = Ceiling(u1);
            u1 += _slope;
            double x = left - u0, y = v - v0, by = b * y;
            double q = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(a, x, by), x, c * y * y);
            double dq = Math.FusedMultiplyAdd(a, 2.0 * x + 1, by);
            ReadOnlySpan<float> p;
            if ((uint)v < (uint)_image.Height && left >= 0 && left <= _image.Width - width)
                p = _image.Pixels.Slice(v * _image.Stride + left * ch, width * ch);
            else
            {
                if (_scratch.Length < width * ch)
                {
                    Dispose();
                    _scratch = ArrayPool<float>.Shared.Rent(width * ch);
                }
                VirtualPixels.CopyRow(_image, left, v, width, _scratch);
                p = _scratch.AsSpan(0, width * ch);
            }
            // Skip to the ellipse, which is convex, and leave after it.
            int i = 0;
            for (; i < width && !(q > -1.0 && q < TableSize); i++)
            {
                q += dq;
                dq += ddq;
            }
            p = p[(i * ch)..];
            switch (ch)
            {
                case 1:
                    for (; p.Length > 0 && q > -1.0 && q < TableSize; p = p[1..], q += dq, dq += ddq)
                    {
                        double w = table[(int)q];
                        plain += w;
                        sum = Vector256.MultiplyAddEstimate(Vector256.CreateScalar(w), Vector256.CreateScalar((double)p[0]), sum);
                    }
                    break;
                case 3:
                    for (; p.Length >= 3 && q > -1.0 && q < TableSize; p = p[3..], q += dq, dq += ddq)
                    {
                        double w = table[(int)q];
                        Vector128<float> f = p.Length >= 4 ? Vector128.Create(p) : Vector128.Create(p[0], p[1], p[2], 0f);
                        plain += w;
                        sum = Vector256.MultiplyAddEstimate(Vector256.Create(w), Widen(f), sum);
                    }
                    break;
                case 4 when hasAlpha:
                    for (; p.Length >= 4 && q > -1.0 && q < TableSize; p = p[4..], q += dq, dq += ddq)
                    {
                        double w = table[(int)q];
                        Vector256<double> f = Widen(Vector128.Create(p));
                        plain += w;
                        alphaSum = Math.FusedMultiplyAdd(w, p[3], alphaSum);
                        w *= Quantum.Scale * p[3];
                        weighted += w;
                        sum = Vector256.MultiplyAddEstimate(Vector256.Create(w), f, sum);
                    }
                    break;
                default:
                {
                    int colors = _image.ColorChannels;
                    for (; p.Length >= ch && q > -1.0 && q < TableSize; p = p[ch..], q += dq, dq += ddq)
                    {
                        double w = table[(int)q];
                        plain += w;
                        if (hasAlpha)
                        {
                            alphaSum = Math.FusedMultiplyAdd(w, p[colors], alphaSum);
                            w *= Quantum.Scale * p[colors];
                            weighted += w;
                        }
                        Vector256<double> f = colors == 1 ? Vector256.CreateScalar((double)p[0]) : Vector256.Create((double)p[0], p[1], p[2], 0);
                        sum = Vector256.MultiplyAddEstimate(Vector256.Create(w), f, sum);
                        if (colors == 4) black = Math.FusedMultiplyAdd(w, p[3], black);
                    }
                    break;
                }
            }
        }
        if (!hasAlpha) weighted = plain;
        if (plain <= Quantum.Epsilon || weighted <= Quantum.Epsilon) return false;
        Span<double> r = stackalloc double[4];
        (sum * (1.0 / weighted)).CopyTo(r);
        int n = _image.ColorChannels;
        if (n == 4) r[3] = 1.0 / weighted * black;
        r[..n].CopyTo(pixel);
        if (hasAlpha) pixel[n] = 1.0 / plain * alphaSum;
        else if (ch > n) pixel[n] = Quantum.Opaque;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Widen(Vector128<float> f) => Vector256.WidenLower(f.ToVector256());

    private static int Ceiling(double v) => (int)Math.Clamp(Math.Ceiling(v), -(1 << 29), 1 << 29);
}
