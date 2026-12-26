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

    /// <summary>Finds straight lines in a picture of edges, such as that of <see cref="Canny"/>, and draws them with <see cref="WithStroke"/>.</summary>
    /// <param name="width">How many degrees lines have to be apart at least.</param>
    /// <param name="height">How many pixels they have to be apart at least.</param>
    /// <param name="threshold">How many pixels a line needs.</param>
    public ImagePipeline HoughLines(int width, int height, int threshold = 40) => Add("-hough-lines", Area(width, height) + OptionText.Signed(threshold));

    /// <summary>
    /// Finds connected areas of one colour, within <see cref="WithFuzz"/>, and replaces the pixels by the number of their area.
    /// <see cref="WithDefine"/> takes more options, such as "connected-components:area-threshold".
    /// </summary>
    /// <param name="connectivity">4, or 8 for areas that touch at corners to be connected as well.</param>
    /// <param name="found">Is called for each image with its areas.</param>
    public ImagePipeline ConnectedComponents(int connectivity = 4, Action<Image, IReadOnlyList<ConnectedObject>>? found = null)
    {
        if (connectivity is not (4 or 8)) throw new ArgumentOutOfRangeException(nameof(connectivity), connectivity, "4 or 8 is needed");
        if (found is null) return Add("-connected-components", Index(connectivity));
        return Do($"-connected-components {connectivity}", line => OperatorTable.RunAs("-connected-components", line.Context, image =>
        {
            Operators.ConnectedComponents.Apply(image, connectivity, out List<ConnectedObject> objects);
            found(image, objects);
        }));
    }

    /// <summary>Measures lightness and saturation, as properties such as "filter:brightness.mean".</summary>
    public ImagePipeline Analyze() => Add("-process", "analyze");

    // ---- Calculating with whole images

    /// <summary>
    /// Fourier transform of the first image, to two: magnitude and phase, or the real and the imaginary part. The result has to
    /// stay in memory or in a format of floating-point numbers to be of use for <see cref="Ift"/>.
    /// </summary>
    public ImagePipeline Fft(bool realImaginary = false) => Add(realImaginary ? "+fft" : "-fft");
    /// <summary>The reverse of <see cref="Fft"/>, for the first two images.</summary>
    public ImagePipeline Ift(bool realImaginary = false) => Add(realImaginary ? "+ift" : "-ift");
    /// <summary>Calculates with pairs of images that are the real and the imaginary parts of numbers.</summary>
    public ImagePipeline Complex(ComplexOperator op) => Add("-complex", Name(op));
    /// <summary>The sum of coefficient * image ^ exponent, with one pair for each image of the list.</summary>
    public ImagePipeline Poly(params ReadOnlySpan<(double Coefficient, double Exponent)> terms)
    {
        if (terms.IsEmpty) throw new ArgumentException("a term is needed at least", nameof(terms));
        double[] numbers = new double[2 * terms.Length];
        for (int i = 0; i < terms.Length; i++) (numbers[2 * i], numbers[2 * i + 1]) = terms[i];
        return Add("-poly", OptionText.Numbers(numbers));
    }
    /// <summary>Makes each pixel the sum of all above and to the left.</summary>
    public ImagePipeline Integral() => Add("-integral");

    // ---- Secrets

    /// <summary>
    /// Scrambles the pixels with AES, as the original does. The file format has to keep all samples exactly, and the properties.
    /// This hides pictures from a glance; it does not protect against changes, and is no replacement for encrypting files.
    /// </summary>
    public ImagePipeline Encipher(byte[] passphrase) => Cipher("-encipher", passphrase);
    /// <summary>The reverse of <see cref="Encipher"/>.</summary>
    public ImagePipeline Decipher(byte[] passphrase) => Cipher("-decipher", passphrase);

    private ImagePipeline Cipher(string option, byte[] passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        if (passphrase.Length < 2) throw new ArgumentException("the passphrase is too short", nameof(passphrase));
        return Do(option + " {passphrase}", line => OperatorTable.RunAs(option, line.Context, image => ImageCipher.Apply(image, passphrase, option == "-encipher")));
    }

    // ---- Pictures

    /// <summary>Nine small pictures that show an effect with growing strength.</summary>
    public ImagePipeline Preview(PreviewType effect) => Add("-preview", Name(effect));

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

/// <summary>The effects that <see cref="ImagePipeline.Preview"/> can show.</summary>
public enum PreviewType
{
    AddNoise, Blur, Brightness, Charcoal, Despeckle, Dull, EdgeDetect, Gamma, Grayscale, Hue, Implode, JPEG, OilPaint, Quantize, Raise,
    ReduceNoise, Roll, Rotate, Saturation, Segment, Shade, Sharpen, Shear, Solarize, Spiff, Spread, Swirl, Threshold, Wave,
}
