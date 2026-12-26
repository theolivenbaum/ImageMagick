using MagickSharp.Operators;

namespace MagickSharp;

public sealed partial class ImagePipeline
{
    // ---- Blurring and sharpening

    /// <summary>
    /// Blurs. As with all operations that take both numbers, a radius of 0 is chosen to suit the sigma, which is nearly
    /// always better than one that is given.
    /// </summary>
    public ImagePipeline Blur(double radius, double sigma) => Add("-blur", Pair(radius, sigma));
    public ImagePipeline GaussianBlur(double radius, double sigma) => Add("-gaussian-blur", Pair(radius, sigma));
    public ImagePipeline MotionBlur(double radius, double sigma, double degrees) => Add("-motion-blur", Pair(radius, sigma) + OptionText.Signed(degrees));
    public ImagePipeline RotationalBlur(double degrees) => Add("-rotational-blur", Number(degrees));
    /// <summary>Blurs places with less contrast than a threshold.</summary>
    public ImagePipeline SelectiveBlur(double radius, double sigma, double thresholdPercent) => Add("-selective-blur", $"{Pair(radius, sigma)}{OptionText.Signed(thresholdPercent)}%");
    public ImagePipeline BilateralBlur(int width, int height) => Add("-bilateral-blur", Area(width, height));
    public ImagePipeline AdaptiveBlur(double radius, double sigma) => Add("-adaptive-blur", Pair(radius, sigma));
    public ImagePipeline Sharpen(double radius, double sigma) => Add("-sharpen", Pair(radius, sigma));
    public ImagePipeline AdaptiveSharpen(double radius, double sigma) => Add("-adaptive-sharpen", Pair(radius, sigma));
    /// <summary>Sharpens by an amount (1 is all) where the difference is above a threshold (from 0 to 1).</summary>
    public ImagePipeline Unsharp(double radius, double sigma, double amount = 1, double threshold = 0.05)
        => Add("-unsharp", Pair(radius, sigma) + OptionText.Signed(amount) + OptionText.Signed(threshold));
    public ImagePipeline LocalContrast(double radiusPercent, double strengthPercent) => Add("-local-contrast", Pair(radiusPercent, strengthPercent));

    // ---- Noise

    public ImagePipeline Despeckle() => Add("-despeckle");
    public ImagePipeline Kuwahara(double radius, double sigma) => Add("-kuwahara", Pair(radius, sigma));
    /// <param name="softness">From 0 to 1.</param>
    public ImagePipeline WaveletDenoise(double thresholdPercent, double softness = 0)
        => Add("-wavelet-denoise", Pair(thresholdPercent * (Quantum.Range / 100.0), softness));
    public ImagePipeline GuidedFilter(double radius, double epsilon = 0.01) => Add("-guided-filter", Pair(radius, epsilon));
    public ImagePipeline MeanShift(int width, int height, double distancePercent = 10) => Add("-mean-shift", $"{Area(width, height)}{OptionText.Signed(distancePercent)}%");
    /// <summary>Replaces each pixel by the median, maximum or another statistic of those around it.</summary>
    public ImagePipeline Statistic(StatisticType type, int width, int height) => Add("-statistic", Name(type), Area(width, height));
    public ImagePipeline AddNoise(NoiseType type, double attenuate = 1) => Add("-attenuate", Number(attenuate), "+noise", Name(type));

    // ---- Edges and shapes

    public ImagePipeline Edge(double radius) => Add("-edge", Number(radius));
    public ImagePipeline Emboss(double radius, double sigma) => Add("-emboss", Pair(radius, sigma));
    public ImagePipeline Canny(double radius, double sigma, double lowerPercent = 10, double upperPercent = 30)
        => Add("-canny", $"{Pair(radius, sigma)}{OptionText.Signed(lowerPercent)}%{OptionText.Signed(upperPercent)}%");
    /// <param name="radius">Its size; if left out, the usual one of the kernel.</param>
    public ImagePipeline Morphology(MorphologyMethod method, KernelType kernel, double? radius = null, int iterations = 1)
        => Add("-morphology", $"{Name(method)}:{Index(iterations)}", Name(kernel) + (radius is { } r ? ":" + Number(r) : ""));
    /// <summary>With a kernel from <see cref="Kernel.Parse"/>.</summary>
    public ImagePipeline Morphology(MorphologyMethod method, Kernel kernel, int iterations = 1)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        return Do($"-morphology {Name(method)}:{Index(iterations)} {{kernel}}",
            line => OperatorTable.RunAs("-morphology", line.Context, image => Operators.Morphology.Apply(image, method, iterations, kernel)));
    }
    /// <summary>Convolves with a kernel, given row by row. It is scaled so that the brightness stays.</summary>
    public ImagePipeline Convolve(int width, int height, params ReadOnlySpan<double> values)
    {
        if ((long)width * height != values.Length) throw new ArgumentException($"{width}x{height} values are needed", nameof(values));
        return Add("-convolve", $"{Area(width, height)}:{OptionText.Numbers(values)}");
    }

    // ---- Pictures

    public ImagePipeline Charcoal(double radius, double sigma) => Add("-charcoal", Pair(radius, sigma));
    public ImagePipeline Sketch(double radius, double sigma, double degrees) => Add("-sketch", Pair(radius, sigma) + OptionText.Signed(degrees));
    public ImagePipeline OilPaint(double radius) => Add("-paint", Number(radius));
    public ImagePipeline Shade(double azimuth, double elevation) => Add("-shade", Pair(azimuth, elevation));
    public ImagePipeline Spread(double radius) => Add("-spread", Number(radius));
    /// <summary>Fades to the background colour in an ellipse that ends a tenth of the size inside of the edges.</summary>
    public ImagePipeline Vignette(double radius, double sigma) => Add("-vignette", Pair(radius, sigma));
    public ImagePipeline Vignette(double radius, double sigma, int x, int y) => Add("-vignette", Pair(radius, sigma) + OptionText.Offset(x, y));
    /// <summary>
    /// Makes the shadow of the image, in the background colour. To have both, make it in a <see cref="Group"/>, exchange the
    /// two and use <see cref="Layers"/> with <see cref="LayerMethod.Merge"/>.
    /// </summary>
    public ImagePipeline Shadow(double opacityPercent, double sigma, int x, int y) => Add("-shadow", Pair(opacityPercent, sigma) + OptionText.Offset(x, y));
    public ImagePipeline Polaroid(double degrees) => Add("-polaroid", Number(degrees));

    // ---- Drawing, with the colours and fonts of the settings

    /// <summary>
    /// Writes text, taken as it is, without percent escapes. The place counts from the gravity; without one it is where the
    /// text starts on its base line.
    /// </summary>
    public ImagePipeline Annotate(string text, double x = 0, double y = 0, double degrees = 0)
        => Add("-annotate", Pair(degrees, degrees) + OptionText.Signed(x) + OptionText.Signed(y), OptionText.Literal(text));

    public ImagePipeline DrawLine(double x1, double y1, double x2, double y2) => Shape("line", x1, y1, x2, y2);
    public ImagePipeline DrawRectangle(double x1, double y1, double x2, double y2) => Shape("rectangle", x1, y1, x2, y2);
    public ImagePipeline DrawRoundRectangle(double x1, double y1, double x2, double y2, double radiusX, double radiusY) => Shape("roundrectangle", x1, y1, x2, y2, radiusX, radiusY);
    public ImagePipeline DrawCircle(double x, double y, double radius) => Shape("circle", x, y, x + radius, y);
    public ImagePipeline DrawEllipse(double x, double y, double radiusX, double radiusY, double startDegrees = 0, double endDegrees = 360) => Shape("ellipse", x, y, radiusX, radiusY, startDegrees, endDegrees);
    public ImagePipeline DrawPolyline(params ReadOnlySpan<(double X, double Y)> points) => Shape("polyline", points);
    public ImagePipeline DrawPolygon(params ReadOnlySpan<(double X, double Y)> points) => Shape("polygon", points);

    /// <summary>Draws a path in the notation of SVG.</summary>
    public ImagePipeline DrawPath(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.AsSpan().IndexOfAny("'\"\\") >= 0) throw new ArgumentException("this is not the data of a path", nameof(data));
        return Add("-draw", $"path '{data}'");
    }

    /// <summary>Draws in the original's drawing language, MVG. It can read files: do not pass on text from others.</summary>
    public ImagePipeline Draw(string commands) => Add("-draw", OptionText.NoFile(commands));

    private ImagePipeline Shape(string name, params ReadOnlySpan<double> numbers) => Add("-draw", $"{name} {OptionText.Numbers(numbers)}");

    private ImagePipeline Shape(string name, ReadOnlySpan<(double X, double Y)> points)
    {
        double[] numbers = new double[2 * points.Length];
        for (int i = 0; i < points.Length; i++) (numbers[2 * i], numbers[2 * i + 1]) = points[i];
        return Shape(name, numbers);
    }
}
