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
    public ImagePipeline Negate(bool onlyGray = false) => Add(onlyGray ? "+negate" : "-negate");
    public ImagePipeline Clamp() => Add("-clamp");
    /// <summary>Calculates with all samples. The value is in units of the samples, which go to 65535, or in percent of that.</summary>
    public ImagePipeline Evaluate(EvaluateOperator op, double value, bool percent = false) => Add("-evaluate", Name(op), Number(value) + (percent ? "%" : ""));
    public ImagePipeline Function(ImageFunction function, params ReadOnlySpan<double> parameters) => Add("-function", Name(function), OptionText.Numbers(parameters));
    /// <summary>Calculates each pixel from an expression such as "u*0.5".</summary>
    public ImagePipeline Fx(string expression) => Add("-fx", OptionText.NoFile(expression));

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
