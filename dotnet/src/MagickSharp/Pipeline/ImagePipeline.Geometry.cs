using MagickSharp.Operators;

namespace MagickSharp;

public sealed partial class ImagePipeline
{
    // ---- Size. A side of 0 follows from the other one.

    /// <summary>Changes the size with the filter of <see cref="WithFilter"/>. A side of 0 follows from the other one.</summary>
    public ImagePipeline Resize(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-resize", Size(width, height, mode));
    public ImagePipeline ResizePercent(double percent) => Add("-resize", Number(percent) + "%");
    public ImagePipeline ResizePercent(double horizontal, double vertical) => Add("-resize", Pair(horizontal, vertical) + "%");
    /// <summary><see cref="Resize(int, int, ResizeMode)"/> for small pictures: faster, and without profiles.</summary>
    public ImagePipeline Thumbnail(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-thumbnail", Size(width, height, mode));
    /// <summary>Changes the size by leaving out or repeating pixels.</summary>
    public ImagePipeline Sample(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-sample", Size(width, height, mode));
    /// <summary>Changes the size by averaging pixels.</summary>
    public ImagePipeline Scale(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-scale", Size(width, height, mode));
    public ImagePipeline AdaptiveResize(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-adaptive-resize", Size(width, height, mode));
    /// <summary>Changes the size with the method of <see cref="WithInterpolate"/>.</summary>
    public ImagePipeline InterpolativeResize(int width, int height, ResizeMode mode = ResizeMode.Fit) => Add("-interpolative-resize", Size(width, height, mode));
    /// <summary>Changes the proportions by removing or repeating the least important seams.</summary>
    public ImagePipeline LiquidRescale(int width, int height, ResizeMode mode = ResizeMode.Stretch) => Add("-liquid-rescale", Size(width, height, mode));
    /// <summary>Doubles the size of pixel art.</summary>
    public ImagePipeline Magnify() => Add("-magnify");
    /// <summary>Changes the size so that the picture stays as large as it was at another density.</summary>
    public ImagePipeline Resample(double density) => Add("-resample", Number(density));

    // ---- Parts and edges

    /// <summary>
    /// Cuts out an area. The image remembers where it was; <see cref="Repage()"/> makes it forget that, which most uses need.
    /// </summary>
    public ImagePipeline Crop(int width, int height, int x = 0, int y = 0) => Add("-crop", Area(width, height, x, y));
    /// <summary>Cuts the image into tiles, which take its place in the list.</summary>
    public ImagePipeline CropToTiles(int width, int height) => Add("-crop", Area(width, height));
    /// <summary>Cuts off edges of one colour, within <see cref="WithFuzz"/>. See <see cref="Crop"/> about the place.</summary>
    public ImagePipeline Trim() => Add("-trim");
    /// <summary>Forgets where in a larger canvas the image was.</summary>
    public ImagePipeline Repage() => Add("+repage");
    /// <summary>Puts the image at a place in a canvas, for <see cref="Layers"/>.</summary>
    public ImagePipeline Repage(int width, int height, int x, int y) => Add("-repage", Area(width, height, x, y));
    /// <summary>Sets the size by adding background or cutting off, at the side that the gravity says. A side of 0 stays.</summary>
    public ImagePipeline Extent(int width, int height, int x = 0, int y = 0) => Add("-extent", Area(width, height, x, y));
    public ImagePipeline Border(int width, int height) => Add("-border", Area(width, height));
    /// <summary>A border that looks raised, with the widths of its outer and inner bevel.</summary>
    public ImagePipeline Frame(int width, int height, int outerBevel = 0, int innerBevel = 0) => Add("-frame", Area(width, height, outerBevel, innerBevel));
    /// <summary>Makes the edges lighter and darker, so that the image looks raised or sunken.</summary>
    public ImagePipeline Raise(int width, int height, bool sunken = false) => Add(sunken ? "+raise" : "-raise", Area(width, height));
    /// <summary>Cuts off columns on the left and right, and rows at the top and bottom.</summary>
    public ImagePipeline Shave(int width, int height) => Add("-shave", Area(width, height));
    /// <summary>Removes columns and rows from the inside.</summary>
    public ImagePipeline Chop(int width, int height, int x = 0, int y = 0) => Add("-chop", Area(width, height, x, y));
    /// <summary>Inserts columns and rows of the background colour.</summary>
    public ImagePipeline Splice(int width, int height, int x = 0, int y = 0) => Add("-splice", Area(width, height, x, y));

    // ---- Turning and moving

    public ImagePipeline Flip() => Add("-flip");
    public ImagePipeline Flop() => Add("-flop");
    /// <summary>Puts the same pixels, in the order of reading, into rows of another length. The number of pixels has to stay.</summary>
    public ImagePipeline Reshape(int width, int height) => Add("-reshape", Area(width, height));
    /// <summary>Sorts the pixels of each row by their intensity.</summary>
    public ImagePipeline SortPixels() => Add("-sort-pixels");
    /// <summary>
    /// Copies an area to another place of the first image. If there are more images, it comes from the second.
    /// </summary>
    public ImagePipeline Copy(int width, int height, int fromX, int fromY, int toX, int toY)
        => Add("-copy", Area(width, height, fromX, fromY), OptionText.Offset(toX, toY));
    public ImagePipeline Transpose() => Add("-transpose");
    public ImagePipeline Transverse() => Add("-transverse");
    /// <summary>Turns the image; the canvas grows with it, in the background colour.</summary>
    public ImagePipeline Rotate(double degrees) => Add("-rotate", Number(degrees));
    /// <summary>Turns photographs as the camera noted it.</summary>
    public ImagePipeline AutoOrient() => Add("-auto-orient");
    /// <summary>Straightens scanned pages.</summary>
    public ImagePipeline Deskew(double thresholdPercent = 40) => Add("-deskew", Number(thresholdPercent) + "%");
    public ImagePipeline Shear(double xDegrees, double yDegrees) => Add("-shear", Pair(xDegrees, yDegrees));
    /// <summary>Moves the image; what leaves on one side comes back on the other.</summary>
    public ImagePipeline Roll(int x, int y) => Add("-roll", OptionText.Offset(x, y));

    /// <summary>Distorts within the size of the image; the original's documentation lists the arguments of each method.</summary>
    public ImagePipeline Distort(DistortMethod method, params ReadOnlySpan<double> arguments) => Distort("-distort", method, arguments);
    /// <summary><see cref="Distort(DistortMethod, ReadOnlySpan{double})"/> with a canvas that holds the whole result.</summary>
    public ImagePipeline DistortToFit(DistortMethod method, params ReadOnlySpan<double> arguments) => Distort("+distort", method, arguments);

    private ImagePipeline Distort(string option, DistortMethod method, ReadOnlySpan<double> arguments)
        => method == DistortMethod.Resize ? throw new ArgumentException("use Resize()", nameof(method)) : Add(option, Name(method), OptionText.Numbers(arguments));

    public ImagePipeline Swirl(double degrees) => Add("-swirl", Number(degrees));
    /// <summary>Pulls the image to its middle, or pushes it away with a negative amount.</summary>
    public ImagePipeline Implode(double amount) => Add("-implode", Number(amount));
    public ImagePipeline Wave(double amplitude, double wavelength) => Add("-wave", Pair(amplitude, wavelength));
}
