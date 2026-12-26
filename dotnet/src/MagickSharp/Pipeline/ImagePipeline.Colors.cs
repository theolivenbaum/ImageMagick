using MagickSharp.Operators;

namespace MagickSharp;

public sealed partial class ImagePipeline
{
    // ---- Kind of image

    public ImagePipeline Colorspace(Colorspace colorspace) => Add("-colorspace", Name(colorspace));
    public ImagePipeline Alpha(AlphaChannelOption option) => Add("-alpha", Name(option));
    public ImagePipeline Type(ImageType type) => Add("-type", Name(type));
    /// <summary>Bits per sample of the files that are written.</summary>
    public ImagePipeline Depth(int bits) => Add("-depth", Index(bits));
    public ImagePipeline Grayscale(PixelIntensity method = PixelIntensity.Rec709Luma) => Add("-grayscale", Name(method));
    /// <summary>Black and white, dithered.</summary>
    public ImagePipeline Monochrome() => Add("-monochrome");
    /// <summary>Makes a gray image of each channel.</summary>
    public ImagePipeline Separate() => Add("-separate");
    /// <summary>The reverse of <see cref="Separate"/>.</summary>
    public ImagePipeline Combine(Colorspace colorspace = MagickSharp.Colorspace.sRGB) => Add("+combine", Name(colorspace));

    // ---- Tone

    /// <summary>Stretches the range between two values to the full one.</summary>
    public ImagePipeline Level(double blackPercent, double whitePercent, double gamma = 1) => Level("-level", blackPercent, whitePercent, gamma);
    /// <summary>The reverse of <see cref="Level(double, double, double)"/>: squeezes the full range between two values.</summary>
    public ImagePipeline LevelInverse(double blackPercent, double whitePercent, double gamma = 1) => Level("+level", blackPercent, whitePercent, gamma);
    private ImagePipeline Level(string option, double black, double white, double gamma) => Add(option, $"{Number(black)}%,{Number(white)}%,{Number(gamma)}");
    /// <summary>Makes one colour black and another one white, or the other way round with <paramref name="inverse"/>.</summary>
    public ImagePipeline LevelColors(PixelColor black, PixelColor white, bool inverse = false)
        => Add(inverse ? "+level-colors" : "-level-colors", $"{OptionText.Color(black)},{OptionText.Color(white)}");
    public ImagePipeline Gamma(double gamma) => Add("-gamma", Number(gamma));
    public ImagePipeline AutoLevel() => Add("-auto-level");
    public ImagePipeline AutoGamma() => Add("-auto-gamma");
    public ImagePipeline Normalize() => Add("-normalize");
    public ImagePipeline Equalize() => Add("-equalize");
    public ImagePipeline Enhance() => Add("-enhance");
    public ImagePipeline WhiteBalance() => Add("-white-balance");
    /// <summary>Stretches the contrast so far that shares of the pixels become black and white.</summary>
    public ImagePipeline ContrastStretch(double blackPercent, double whitePercent) => Add("-contrast-stretch", Pair(blackPercent, whitePercent) + "%");
    public ImagePipeline LinearStretch(double blackPercent, double whitePercent) => Add("-linear-stretch", Pair(blackPercent, whitePercent) + "%");
    /// <summary>Both from -100 to 100.</summary>
    public ImagePipeline BrightnessContrast(double brightness, double contrast) => Add("-brightness-contrast", Pair(brightness, contrast));
    /// <summary>Changes the contrast along a curve that keeps light and dark places. A negative contrast reduces it.</summary>
    public ImagePipeline SigmoidalContrast(double contrast, double midpointPercent = 50)
        => Add(contrast < 0 ? "+sigmoidal-contrast" : "-sigmoidal-contrast", Pair(Math.Abs(contrast), midpointPercent) + "%");
    /// <summary>Equalises tiles of the image, with a limit to the contrast.</summary>
    public ImagePipeline Clahe(int tileWidth, int tileHeight, int bins = 128, double clipLimit = 3)
        => Add("-clahe", $"{Area(tileWidth, tileHeight)}{OptionText.Signed(bins)}{OptionText.Signed(clipLimit)}");
    /// <summary>Lightness and saturation in percent, and the hue, where 100 is as it was and 0 and 200 are half a turn away.</summary>
    public ImagePipeline Modulate(double brightness = 100, double saturation = 100, double hue = 100)
        => Add("-modulate", $"{Number(brightness)},{Number(saturation)},{Number(hue)}");
    /// <summary>Enhances the contrast a little, or reduces it.</summary>
    public ImagePipeline Contrast(bool reduce = false) => Add(reduce ? "+contrast" : "-contrast");
    public ImagePipeline Negate(bool onlyGray = false) => Add(onlyGray ? "+negate" : "-negate");
    public ImagePipeline Clamp() => Add("-clamp");
    /// <summary>Calculates with all samples. The value is in units of the samples, which go to 65535, or in percent of that.</summary>
    public ImagePipeline Evaluate(EvaluateOperator op, double value, bool percent = false) => Add("-evaluate", Name(op), Number(value) + (percent ? "%" : ""));
    public ImagePipeline Function(ImageFunction function, params ReadOnlySpan<double> parameters) => Add("-function", Name(function), OptionText.Numbers(parameters));
    /// <summary>Calculates each pixel from an expression such as "u*0.5".</summary>
    public ImagePipeline Fx(string expression) => Add("-fx", OptionText.NoFile(expression));

    /// <summary>Pushes values closer to 0 than <paramref name="epsilon"/>, in units of the samples, away to it.</summary>
    public ImagePipeline Perceptible(double epsilon) => Add("-perceptible", Number(epsilon));

    // ---- Channels

    /// <summary>
    /// Copies, exchanges and sets channels: "red&lt;=&gt;blue" exchanges two, "red=&gt;green" copies one, "green=50%" sets one, and
    /// "blue" makes a gray image of one. ',' separates steps, ';' starts another result and '|' goes on to the next image.
    /// </summary>
    public ImagePipeline ChannelFx(string expression) => Add("-channel-fx", NotNull(expression));

    // ---- Colours

    /// <summary>Mixes in the colour of <see cref="WithFill"/>.</summary>
    public ImagePipeline Colorize(double percent) => Add("-colorize", Number(percent));
    /// <summary>Tints the middle tones with the colour of <see cref="WithFill"/>.</summary>
    public ImagePipeline Tint(double percent) => Add("-tint", Number(percent));
    public ImagePipeline SepiaTone(double thresholdPercent = 80) => Add("-sepia-tone", Number(thresholdPercent) + "%");
    public ImagePipeline Solarize(double thresholdPercent) => Add("-solarize", Number(thresholdPercent) + "%");
    public ImagePipeline BlueShift(double factor = 1.5) => Add("-blue-shift", Number(factor));

    /// <summary>Multiplies the channels with a matrix of 1x1 to 6x6 numbers, given row by row. The sixth column is an offset.</summary>
    public ImagePipeline ColorMatrix(params ReadOnlySpan<double> matrix)
    {
        int side = (int)Math.Sqrt(matrix.Length);
        if (side is < 1 or > 6 || side * side != matrix.Length) throw new ArgumentException("the matrix is not square, or too large", nameof(matrix));
        return Add("-color-matrix", $"{Area(side, side)}:{OptionText.Numbers(matrix)}");
    }

    /// <summary>Replaces a colour, within <see cref="WithFuzz"/>, by that of <see cref="WithFill"/>; or all others.</summary>
    public ImagePipeline Opaque(PixelColor color, bool others = false) => Add(others ? "+opaque" : "-opaque", OptionText.Color(color));
    /// <summary>Makes a colour transparent, within <see cref="WithFuzz"/>; or all others.</summary>
    public ImagePipeline Transparent(PixelColor color, bool others = false) => Add(others ? "+transparent" : "-transparent", OptionText.Color(color));
    /// <summary>Fills the area of one colour, within <see cref="WithFuzz"/>, around a place with the colour of <see cref="WithFill"/>.</summary>
    /// <param name="target">The colour to replace.</param>
    public ImagePipeline FloodFill(int x, int y, PixelColor target) => Add("-floodfill", OptionText.Offset(x, y), OptionText.Color(target));

    /// <summary>
    /// Corrects colours with the ten numbers of an ASC CDL: (slope * value + offset) ^ power for red, green and blue, then the
    /// saturation, where 1 leaves it.
    /// </summary>
    public ImagePipeline ColorDecisionList((double Red, double Green, double Blue) slope, (double Red, double Green, double Blue) offset,
        (double Red, double Green, double Blue) power, double saturation = 1)
    {
        double[] s = [slope.Red, slope.Green, slope.Blue], o = [offset.Red, offset.Green, offset.Blue], p = [power.Red, power.Green, power.Blue];
        string text = $"-cdl {{{OptionText.Numbers(s)} {OptionText.Numbers(o)} {OptionText.Numbers(p)} {Number(saturation)}}}";
        return Do(text, line => OperatorTable.RunAs("-cdl", line.Context, image => Operators.ColorDecisionList.Apply(image, s, o, p, saturation)));
    }

    /// <summary>The same with what is in a CDL file, which is XML with a ColorCorrection element.</summary>
    public ImagePipeline ColorDecisionList(byte[] file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return Do("-cdl {file}", line => OperatorTable.RunAs("-cdl", line.Context, image => Operators.ColorDecisionList.Apply(image, file)));
    }

    /// <summary>
    /// Fills the image with colours that go over from one given point to the next. It changes the channels of
    /// <see cref="WithChannels"/>.
    /// </summary>
    public ImagePipeline SparseColor(SparseColorMethod method, params ReadOnlySpan<(double X, double Y, PixelColor Color)> points)
    {
        if (points.IsEmpty) throw new ArgumentException("a point is needed at least", nameof(points));
        System.Text.StringBuilder text = new();
        foreach ((double x, double y, PixelColor color) in points) text.Append(text.Length > 0 ? " " : "").Append($"{Number(x)},{Number(y)} {OptionText.Color(color)}");
        return Add("-sparse-color", Name(method), text.ToString());
    }

    /// <summary>Exchanges every colour of the colormap for the one some places further on. Images without one get one.</summary>
    public ImagePipeline Cycle(int places) => Add("-cycle", Index(places));
    /// <summary>Divides the image into areas of similar colours, from the peaks of its histograms.</summary>
    /// <param name="clusterPercent">The share of the pixels that an area needs.</param>
    /// <param name="smoothing">Larger values remove more noise from the histograms.</param>
    public ImagePipeline Segment(double clusterPercent = 1, double smoothing = 1.5) => Add("-segment", Pair(clusterPercent, smoothing));

    /// <summary>Reduces the number of colours; <see cref="WithDither"/> says how.</summary>
    public ImagePipeline Colors(int count) => Add("-colors", Index(count));
    public ImagePipeline Kmeans(int colors, int iterations = 300, double tolerance = 0.0001) => Add("-kmeans", $"{Index(colors)}x{Index(iterations)}{OptionText.Signed(tolerance)}");
    public ImagePipeline Posterize(int levels) => Add("-posterize", Index(levels));
    /// <summary>One pixel for each colour of the image.</summary>
    public ImagePipeline UniqueColors() => Add("-unique-colors");

    // ---- Thresholds

    public ImagePipeline Threshold(double percent) => Add("-threshold", Number(percent) + "%");
    public ImagePipeline AutoThreshold(AutoThresholdMethod method) => Add("-auto-threshold", Name(method));
    public ImagePipeline BlackThreshold(double percent) => Add("-black-threshold", Number(percent) + "%");
    public ImagePipeline WhiteThreshold(double percent) => Add("-white-threshold", Number(percent) + "%");
    /// <summary>White between the two values in the middle, black outside of the outer ones, and gradual in between.</summary>
    public ImagePipeline RangeThreshold(double lowBlackPercent, double lowWhitePercent, double highWhitePercent, double highBlackPercent)
        => Add("-range-threshold", $"{Number(lowBlackPercent)}%,{Number(lowWhitePercent)}%,{Number(highWhitePercent)}%,{Number(highBlackPercent)}%");
    /// <summary>White where every channel is between those of two colours, and black elsewhere.</summary>
    public ImagePipeline ColorThreshold(PixelColor from, PixelColor to) => Add("-color-threshold", $"{OptionText.Color(from)}-{OptionText.Color(to)}");
    /// <summary>Compares each pixel with the average around it, plus an offset.</summary>
    public ImagePipeline AdaptiveThreshold(int width, int height, double offsetPercent = 0) => Add("-lat", $"{Area(width, height)}{OptionText.Signed(offsetPercent)}%");
    public ImagePipeline RandomThreshold(double lowPercent, double highPercent) => Add("-random-threshold", Pair(lowPercent, highPercent) + "%");

    /// <summary>Dithers with a threshold map such as "o8x8" or "h4x4a", to a number of levels per channel.</summary>
    public ImagePipeline OrderedDither(string map, int levels = 2)
    {
        ArgumentException.ThrowIfNullOrEmpty(map);
        if (map.AsSpan().IndexOfAny(", \t\n") >= 0) throw new ArgumentException("this is not the name of a map", nameof(map));
        return Add("-ordered-dither", $"{map},{Index(levels)}");
    }
}
