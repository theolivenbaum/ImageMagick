using System.Reflection;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>
/// The typed methods. Each is compared with options that say the same, and those with the original.
/// </summary>
public sealed class ImagePipelineTests
{
    private const string Rgb = "photo:97x65:rgb", Rgba = "photo:97x65:rgba";
    private static readonly PixelColor Odd = new(12345, 543, 65000, 30000, HasAlpha: true);

    private sealed record Row(string Method, Func<ImagePipeline, ImagePipeline> Build, string Options, string Input = Rgb, string Tolerance = "1");

    private static string Repository(string file) => Path.Combine(Paths.Repository, file);

    private static readonly Row[] Rows =
    [
        new("Resize", p => p.Resize(50, 50), "-resize 50x50"),
        new("Resize", p => p.Resize(50, 0), "-resize 50"),
        new("Resize", p => p.Resize(0, 50), "-resize x50"),
        new("Resize", p => p.Resize(50, 50, ResizeMode.Fill), "-resize 50x50^"),
        new("Resize", p => p.Resize(50, 50, ResizeMode.Stretch), "-resize 50x50!"),
        new("Resize", p => p.Resize(500, 50, ResizeMode.ShrinkOnly), "-resize 500x50>"),
        new("Resize", p => p.Resize(150, 150, ResizeMode.EnlargeOnly), "-resize 150x150<"),
        new("ResizePercent", p => p.ResizePercent(62.5), "-resize 62.5%"),
        new("ResizePercent", p => p.ResizePercent(62.5, 40), "-resize 62.5%x40%"),
        new("Thumbnail", p => p.Thumbnail(40, 30, ResizeMode.Fill), "-thumbnail 40x30^"),
        new("Sample", p => p.Sample(40, 30), "-sample 40x30"),
        new("Scale", p => p.Scale(40, 30), "-scale 40x30"),
        new("AdaptiveResize", p => p.AdaptiveResize(80, 30), "-adaptive-resize 80x30"),
        new("InterpolativeResize", p => p.WithInterpolate(InterpolateMethod.Catrom).InterpolativeResize(80, 60), "-interpolate Catrom -interpolative-resize 80x60"),
        new("LiquidRescale", p => p.LiquidRescale(80, 60), "-liquid-rescale 80x60!"),
        new("Magnify", p => p.Magnify(), "-magnify"),
        new("Resample", p => p.WithDensity(72).Resample(50), "-units PixelsPerInch -density 72 -resample 50"),
        new("WithDensity", p => p.WithDensity(72, 144).Resample(50), "-units PixelsPerInch -density 72x144 -resample 50"),
        new("Crop", p => p.Crop(30, 20, 5, 7), "-crop 30x20+5+7"),
        new("Crop", p => p.WithGravity(Gravity.Center).Crop(30, 20, -5, 7), "-gravity Center -crop 30x20-5+7"),
        new("CropToTiles", p => p.CropToTiles(40, 40), "-crop 40x40"),
        new("Trim", p => p.WithBorderColor(Colors.Red).Border(3, 4).WithFuzz(5).Trim(), "-bordercolor red -border 3x4 -fuzz 5% -trim"),
        new("Repage", p => p.Crop(30, 20, 5, 7).Repage(), "-crop 30x20+5+7 +repage"),
        new("Repage", p => p.WithBackground(Colors.Green).Repage(120, 80, 9, -3).Flatten(), "-background green -repage 120x80+9-3 -flatten"),
        new("Extent", p => p.WithBackground(Odd).WithGravity(Gravity.SouthEast).Extent(120, 90), "-background #3039021FFDE87530 -gravity SouthEast -extent 120x90", Rgba),
        new("Border", p => p.WithBorderColor(Colors.Orange).Border(3, 4), "-bordercolor orange -border 3x4"),
        new("Frame", p => p.WithMatteColor(Colors.Purple).Frame(9, 8, 3, 2), "-mattecolor purple -frame 9x8+3+2"),
        new("Raise", p => p.Raise(5, 6), "-raise 5x6"),
        new("Raise", p => p.Raise(5, 6, sunken: true), "+raise 5x6"),
        new("Shave", p => p.Shave(5, 6), "-shave 5x6"),
        new("Chop", p => p.Chop(5, 6, 10, 11), "-chop 5x6+10+11"),
        new("Splice", p => p.WithBackground(Colors.Cyan).Splice(5, 6, 10, 11), "-background cyan -splice 5x6+10+11"),
        new("Flip", p => p.Flip(), "-flip"), new("Flop", p => p.Flop(), "-flop"),
        new("Transpose", p => p.Transpose(), "-transpose"), new("Transverse", p => p.Transverse(), "-transverse"),
        new("Rotate", p => p.WithBackground(Colors.Blue).Rotate(-7.5), "-background blue -rotate -7.5"),
        new("AutoOrient", p => p.AutoOrient(), "-auto-orient"),
        new("Deskew", p => p.Deskew(), "-deskew 40%"),
        new("Shear", p => p.Shear(5, -3.5), "-shear 5x-3.5"),
        new("Roll", p => p.Roll(-5, 13), "-roll -5+13"),
        new("Distort", p => p.WithVirtualPixel(VirtualPixelMethod.Mirror).Distort(DistortMethod.ScaleRotateTranslate, 0.8, -20), "-virtual-pixel mirror -distort SRT 0.8,-20"),
        new("DistortToFit", p => p.WithVirtualPixel(VirtualPixelMethod.White).DistortToFit(DistortMethod.Affine, 0, 0, 5, 5, 60, 0, 70, 9, 0, 50, -3, 44), "-virtual-pixel white +distort Affine 0,0,5,5,60,0,70,9,0,50,-3,44"),
        new("Swirl", p => p.Swirl(-70), "-swirl -70"),
        new("Implode", p => p.Implode(-0.4), "-implode -0.4"),
        new("Wave", p => p.Wave(5, 40), "-wave 5x40"),

        new("Colorspace", p => p.Colorspace(Colorspace.Lab), "-colorspace Lab"),
        new("Alpha", p => p.WithBackground(Colors.Yellow).Alpha(AlphaChannelOption.Remove), "-background yellow -alpha Remove", Rgba),
        new("Type", p => p.Type(ImageType.Grayscale), "-type Grayscale"),
        new("Depth", p => p.Depth(4), "-depth 4"),
        new("Grayscale", p => p.Grayscale(), "-grayscale Rec709Luma"),
        new("Grayscale", p => p.Grayscale(PixelIntensity.Brightness), "-grayscale Brightness"),
        new("Monochrome", p => p.Monochrome(), "-monochrome"),
        new("Separate", p => p.Separate(), "-separate"),
        new("Combine", p => p.Colorspace(Colorspace.HSL).Separate().Combine(Colorspace.HSL), "-colorspace HSL -separate +combine HSL"),
        new("Level", p => p.Level(10, 85.5, 1.25), "-level 10%,85.5%,1.25"),
        new("LevelInverse", p => p.LevelInverse(10, 85.5), "+level 10%,85.5%"),
        new("LevelColors", p => p.LevelColors(PixelColor.FromBytes(16, 32, 48), Colors.Yellow), "-level-colors #102030,yellow"),
        new("LevelColors", p => p.LevelColors(PixelColor.FromBytes(16, 32, 48), Colors.Yellow, inverse: true), "+level-colors #102030,yellow"),
        new("Gamma", p => p.Gamma(1.7), "-gamma 1.7"),
        new("AutoLevel", p => p.AutoLevel(), "-auto-level"), new("AutoGamma", p => p.AutoGamma(), "-auto-gamma"),
        new("Normalize", p => p.Normalize(), "-normalize"), new("Equalize", p => p.Equalize(), "-equalize"),
        new("Enhance", p => p.Enhance(), "-enhance"), new("WhiteBalance", p => p.WhiteBalance(), "-white-balance"),
        new("ContrastStretch", p => p.ContrastStretch(2, 3.5), "-contrast-stretch 2%x3.5%"),
        new("LinearStretch", p => p.LinearStretch(2, 3.5), "-linear-stretch 2%x3.5%"),
        new("BrightnessContrast", p => p.BrightnessContrast(-10, 25), "-brightness-contrast -10x25"),
        new("BrightnessContrast", p => p.BrightnessContrast(10, -25), "-brightness-contrast 10x-25"),
        new("SigmoidalContrast", p => p.SigmoidalContrast(4, 40), "-sigmoidal-contrast 4x40%"),
        new("SigmoidalContrast", p => p.SigmoidalContrast(-4), "+sigmoidal-contrast 4x50%"),
        new("Clahe", p => p.Clahe(30, 25, 100, 2.5), "-clahe 30x25+100+2.5"),
        new("Modulate", p => p.Modulate(90, 120, 80), "-modulate 90,120,80"),
        new("Negate", p => p.Negate(), "-negate"), new("Negate", p => p.Negate(onlyGray: true), "+negate"),
        new("Clamp", p => p.Evaluate(EvaluateOperator.Add, 30, percent: true).Clamp(), "-evaluate Add 30% -clamp"),
        new("Evaluate", p => p.Evaluate(EvaluateOperator.Multiply, 0.75), "-evaluate Multiply 0.75"),
        new("Function", p => p.Function(ImageFunction.Polynomial, 2, -1, 0.25), "-function Polynomial 2,-1,0.25"),
        new("Fx", p => p.Fx("u*0.5 + 0.1"), "-fx 'u*0.5 + 0.1'"),
        new("Colorize", p => p.WithFill(Colors.Red).Colorize(35), "-fill red -colorize 35"),
        new("Tint", p => p.WithFill(Colors.Magenta).Tint(60), "-fill magenta -tint 60"),
        new("SepiaTone", p => p.SepiaTone(), "-sepia-tone 80%"), new("Solarize", p => p.Solarize(45), "-solarize 45%"),
        new("BlueShift", p => p.BlueShift(), "-blue-shift 1.5"),
        new("ColorMatrix", p => p.ColorMatrix(0.5, 0.25, 0.25, 0, 1, -0.1, 0.3, 0, 0.7), "-color-matrix '3x3: 0.5,0.25,0.25,0,1,-0.1,0.3,0,0.7'"),
        new("Opaque", p => p.WithFuzz(20).WithFill(Colors.Lime).Opaque(PixelColor.FromBytes(128, 100, 90)), "-fuzz 20% -fill lime -opaque #80645A"),
        new("Opaque", p => p.WithFuzz(20).WithFill(Colors.Lime).Opaque(PixelColor.FromBytes(128, 100, 90), others: true), "-fuzz 20% -fill lime +opaque #80645A"),
        new("Transparent", p => p.WithFuzz(20).Transparent(PixelColor.FromBytes(128, 100, 90)), "-fuzz 20% -transparent #80645A"),
        new("Transparent", p => p.WithFuzz(20).Transparent(PixelColor.FromBytes(128, 100, 90), others: true), "-fuzz 20% +transparent #80645A"),
        new("FloodFill", p => p.WithFuzz(25).WithFill(Colors.Red).FloodFill(5, 6, PixelColor.FromBytes(20, 30, 40)), "-fuzz 25% -fill red -floodfill +5+6 #141E28", "flat:97x65:rgb"),
        new("Colors", p => p.WithDither(DitherMethod.FloydSteinberg).Colors(9), "-dither FloydSteinberg -colors 9"),
        new("Kmeans", p => p.Kmeans(5, 20, 0.001), "-kmeans 5x20+0.001"),
        new("Posterize", p => p.WithDither(DitherMethod.None).Posterize(3), "-dither None -posterize 3"),
        new("UniqueColors", p => p.Posterize(3).UniqueColors(), "-posterize 3 -unique-colors"),
        new("Threshold", p => p.Threshold(45), "-threshold 45%"),
        new("AutoThreshold", p => p.AutoThreshold(AutoThresholdMethod.OTSU), "-auto-threshold OTSU"),
        new("BlackThreshold", p => p.BlackThreshold(45), "-black-threshold 45%"),
        new("WhiteThreshold", p => p.WhiteThreshold(45), "-white-threshold 45%"),
        new("AdaptiveThreshold", p => p.AdaptiveThreshold(9, 7, -4), "-lat 9x7-4%"),
        new("RandomThreshold", p => p.WithSeed(7).RandomThreshold(20, 80), "-seed 7 -random-threshold 20%x80%"),
        new("OrderedDither", p => p.OrderedDither("o4x4", 3), "-ordered-dither o4x4,3"),

        new("Blur", p => p.Blur(0, 1.5), "-blur 0x1.5"),
        new("Blur", p => p.WithChannels(ChannelMask.Red | ChannelMask.Blue).Blur(0, 1.5), "-channel RB -blur 0x1.5"),
        new("WithChannels", p => p.WithChannels(ChannelMask.RGB).Negate().WithChannels(ChannelMask.Default).Blur(2, 1), "-channel RGB -negate +channel -blur 2x1", Rgba),
        new("GaussianBlur", p => p.GaussianBlur(3, 1.5), "-gaussian-blur 3x1.5"),
        new("MotionBlur", p => p.MotionBlur(0, 4, -30), "-motion-blur 0x4-30"),
        new("RotationalBlur", p => p.RotationalBlur(12), "-rotational-blur 12"),
        new("SelectiveBlur", p => p.SelectiveBlur(0, 2, 7), "-selective-blur 0x2+7%"),
        new("BilateralBlur", p => p.BilateralBlur(5, 7), "-bilateral-blur 5x7"),
        new("AdaptiveBlur", p => p.AdaptiveBlur(0, 1.5), "-adaptive-blur 0x1.5"),
        new("Sharpen", p => p.Sharpen(0, 1.5), "-sharpen 0x1.5"),
        new("AdaptiveSharpen", p => p.AdaptiveSharpen(0, 1.5), "-adaptive-sharpen 0x1.5"),
        new("Unsharp", p => p.Unsharp(0, 2, 0.8, 0.02), "-unsharp 0x2+0.8+0.02"),
        new("LocalContrast", p => p.LocalContrast(20, 30), "-local-contrast 20x30"),
        new("Despeckle", p => p.Despeckle(), "-despeckle"),
        new("Kuwahara", p => p.Kuwahara(3, 1.5), "-kuwahara 3x1.5"),
        new("WaveletDenoise", p => p.WaveletDenoise(4, 0.5), "-wavelet-denoise 2621.4x0.5"),
        new("GuidedFilter", p => p.GuidedFilter(4, 0.05), "-guided-filter 4x0.05"),
        new("MeanShift", p => p.MeanShift(7, 5), "-mean-shift 7x5+10%"),
        new("Statistic", p => p.Statistic(StatisticType.Median, 3, 5), "-statistic Median 3x5"),
        new("AddNoise", p => p.WithSeed(42).AddNoise(NoiseType.Gaussian, 0.5), "-seed 42 -attenuate 0.5 +noise Gaussian"),
        new("Edge", p => p.Edge(2), "-edge 2"), new("Emboss", p => p.Emboss(0, 1.2), "-emboss 0x1.2"),
        new("Canny", p => p.Canny(0, 1, 8, 25), "-canny 0x1+8%+25%"),
        new("Morphology", p => p.Morphology(MorphologyMethod.Dilate, KernelType.Disk, 2.5, 2), "-morphology Dilate:2 Disk:2.5"),
        new("Morphology", p => p.Morphology(MorphologyMethod.EdgeOut, KernelType.Diamond), "-morphology EdgeOut Diamond"),
        new("Morphology", p => p.Morphology(MorphologyMethod.Erode, Kernel.Parse("3x1: 1,1,1")), "-morphology Erode '3x1: 1,1,1'"),
        new("Convolve", p => p.Convolve(3, 3, 1, 2, 1, 2, 4, 2, 1, 2, 1), "-convolve '3x3: 1,2,1,2,4,2,1,2,1'"),
        new("Charcoal", p => p.Charcoal(0, 1.5), "-charcoal 0x1.5"),
        new("Sketch", p => p.WithSeed(3).Sketch(0, 5, 45), "-seed 3 -sketch 0x5+45", Tolerance: "2"),    // As in visual.txt: ColorDodge amplifies rounding.
        new("OilPaint", p => p.OilPaint(3), "-paint 3"), new("Shade", p => p.Shade(120, 45), "-shade 120x45"),
        new("Spread", p => p.WithSeed(5).Spread(3), "-seed 5 -spread 3"),
        new("Vignette", p => p.WithBackground(Colors.Black).Vignette(0, 4), "-background black -vignette 0x4"),
        new("Vignette", p => p.WithBackground(Colors.Black).Vignette(0, 4, -5, 7), "-background black -vignette 0x4-5+7"),
        new("Shadow", p => p.WithBackground(Colors.Blue).Shadow(60, 2, 4, -3), "-background blue -shadow 60x2+4-3"),
        new("Polaroid", p => p.Polaroid(-8), "-polaroid -8"),

        new("Annotate", p => p.WithFont(Repository("PerlMagick/t/ttf/input.ttf")).WithPointSize(20).WithFill(Colors.Red).Annotate("Abc", 5, 30, 10), "-font {repo}/PerlMagick/t/ttf/input.ttf -pointsize 20 -fill red -annotate 10x10+5+30 Abc"),
        new("DrawLine", p => p.WithStroke(Colors.Red).WithStrokeWidth(3).DrawLine(3, 4, 60.5, 50), "-stroke red -strokewidth 3 -draw 'line 3,4 60.5,50'"),
        new("DrawRectangle", p => p.WithFill(Colors.Cyan).DrawRectangle(3, 4, 60.5, 50), "-fill cyan -draw 'rectangle 3,4 60.5,50'"),
        new("DrawRoundRectangle", p => p.WithStroke(Colors.Red).WithStroke(null).DrawRoundRectangle(3, 4, 60, 50, 7, 9), "-stroke none -draw 'roundrectangle 3,4 60,50 7,9'"),
        new("DrawCircle", p => p.WithAntialias(false).DrawCircle(30, 25, 17.5), "+antialias -draw 'circle 30,25 47.5,25'"),
        new("DrawEllipse", p => p.DrawEllipse(40, 30, 25, 15, 20, 250), "-draw 'ellipse 40,30 25,15 20,250'"),
        new("DrawPolyline", p => p.WithFill(Colors.Transparent).WithStroke(Colors.Blue).DrawPolyline((3, 4), (50, 9), (30, 55)), "-fill transparent -stroke blue -draw 'polyline 3,4 50,9 30,55'"),
        new("DrawPolygon", p => p.DrawPolygon((3, 4), (50, 9), (30, 55)), "-draw 'polygon 3,4 50,9 30,55'"),
        new("DrawPath", p => p.DrawPath("M 5,5 C 20,60 70,-10 80,50 Z"), "-draw 'path \"M 5,5 C 20,60 70,-10 80,50 Z\"'"),
        new("Draw", p => p.Draw("fill yellow point 5,5"), "-draw 'fill yellow point 5,5'"),

        new("Contrast", p => p.Contrast(), "-contrast"), new("Contrast", p => p.Contrast(reduce: true), "+contrast"),
        new("Perceptible", p => p.Perceptible(20000.5), "-perceptible 20000.5"),
        new("ChannelFx", p => p.ChannelFx("red<=>blue"), "-channel-fx 'red<=>blue'"),
        new("ChannelFx", p => p.ChannelFx("green; blue, alpha=50%"), "-channel-fx 'green; blue, alpha=50%'", Rgba),
        new("SparseColor", p => p.SparseColor(SparseColorMethod.Shepards, (10, 10.5, Colors.Red), (80, 20, Colors.Lime), (-3, 60, Colors.Blue)), "-sparse-color Shepards '10,10.5 red 80,20 lime -3,60 blue'"),
        new("SparseColor", p => p.SparseColor(SparseColorMethod.Voronoi, (10, 10, Odd), (80, 20, new(1000, 2000, 3000, Black: 4000, Colorspace: Colorspace.CMYK))),
            "-sparse-color Voronoi '10,10 #3039021FFDE87530 80,20 cmyk(3.8910505836575875,7.782101167315175,11.673151750972762,15.56420233463035)'", Rgba),
        new("Cycle", p => p.Colors(16).Cycle(-3), "-colors 16 -cycle -3"),
        new("Segment", p => p.Segment(0.5, 1), "-segment 0.5x1", "photo:131x77:rgb"), new("Segment", p => p.Segment(), "-segment 1x1.5"),
        new("RangeThreshold", p => p.RangeThreshold(20, 40, 60, 80.5), "-range-threshold 20%,40%,60%,80.5%"),
        new("ColorThreshold", p => p.ColorThreshold(PixelColor.FromBytes(20, 30, 40), PixelColor.FromBytes(180, 250, 190)), "-color-threshold 'rgb(20,30,40)-rgb(180,250,190)'"),
        new("HoughLines", p => p.Edge(1).Threshold(40).WithBackground(Colors.White).WithStroke(Colors.Blue).WithStrokeWidth(2).HoughLines(9, 7, 30),
            "-edge 1 -threshold 40% -background white -stroke blue -strokewidth 2 -hough-lines 9x7+30", "photo:131x77:rgb"),
        new("ConnectedComponents", p => p.Posterize(3).ConnectedComponents(), "-posterize 3 -connected-components 4"),
        new("ConnectedComponents", p => p.Posterize(3).ConnectedComponents(8), "-posterize 3 -connected-components 8"),
        new("ConnectedComponents", p => p.Posterize(3).ConnectedComponents(8, static (_, _) => { }), "-posterize 3 -connected-components 8"),
        new("Analyze", p => p.Analyze(), "-process analyze"),
        new("Fft", p => p.Fft(), "-fft"), new("Fft", p => p.Fft(realImaginary: true), "+fft"),
        new("Ift", p => p.Fft().Ift(), "-fft -ift"), new("Ift", p => p.Ift(realImaginary: true), "+ift", "photo:60x44:rgb+noise:60x44:rgb"),
        new("Complex", p => p.Complex(ComplexOperator.MagnitudePhase), "-complex magnitude-phase", "photo:61x47:rgb+noise:61x47:rgb"),
        new("Complex", p => p.Complex(ComplexOperator.Conjugate), "-complex conjugate", "photo:61x47:rgb+noise:61x47:rgb"),
        new("Poly", p => p.Poly((0.4, 1), (0.6, 2.2)), "-poly 0.4,1,0.6,2.2", "photo:61x47:rgb+noise:61x47:rgb"),
        new("Integral", p => p.Integral(), "-integral"), new("SortPixels", p => p.SortPixels(), "-sort-pixels"),
        new("Reshape", p => p.Reshape(65, 97), "-reshape 65x97"),
        new("Copy", p => p.Copy(30, 20, 5, 6, 40, 33), "-copy 30x20+5+6 +40+33"),
        new("Copy", p => p.Copy(30, 20, 5, 6, 1, 2), "-copy 30x20+5+6 +1+2", Rgb + "+flat:40x30:rgb"),
        new("Preview", p => p.Preview(PreviewType.Rotate), "-preview Rotate", "photo:204x204:rgb"),
        new("Region", p => p.Region(31, 19, 11, -7, r => r.Negate().Blur(0, 2)).Flip(), "-region 31x19+11-7 -negate -blur 0x2 +region -flip"),
        new("Region", p => p.WithGravity(Gravity.Center).Region(31, 19, 1, 2, r => r.Negate()), "-gravity Center -region 31x19+1+2 -negate +region"),
        new("ClipPath", p => p.Options("-profile", Repository("dotnet/tests/data/8bim/paths.8bim")).ClipPath().Negate(), "-profile {repo}/dotnet/tests/data/8bim/paths.8bim -clip -negate"),
        new("ClipPath", p => p.Options("-profile", Repository("dotnet/tests/data/8bim/paths.8bim")).ClipPath("Path 1", outside: true).Negate().ClipPath(null).Flip(),
            "-profile {repo}/dotnet/tests/data/8bim/paths.8bim +clip-path 'Path 1' -negate +clip -flip"),
        new("DuplicateImage", p => p.DuplicateImage(2, 0).Flop(), "-duplicate 2,0 -flop", Rgb + "+flat:40x30:rgb"),
        new("DuplicateImage", p => p.DuplicateImage(), "-duplicate 1,-1", Rgb + "+flat:40x30:rgb"),
        new("InsertImage", p => p.InsertImage(0), "-insert 0", Rgb + "+flat:40x30:rgb"),
        new("ShuffleImages", p => p.WithSeed(9).ShuffleImages(), "-seed 9 -shuffle random", Rgb + "+flat:40x30:rgb+flat:20x10:rgb"),
        new("RemapTogether", p => p.WithDither(DitherMethod.None).RemapTogether(), "-dither None +remap", Rgb + "+noise:41x23:rgb"),

        new("CloneImage", p => p.CloneImage(0).Flop(), "-clone 0 -flop"),
        new("DeleteImage", p => p.DeleteImage(0), "-delete 0", Rgb + "+flat:40x30:rgb"),
        new("SwapImages", p => p.SwapImages(), "+swap", Rgb + "+flat:40x30:rgb"),
        new("ReverseImages", p => p.ReverseImages(), "-reverse", Rgb + "+flat:40x30:rgb"),
        new("Join", p => p.Join(), "+append", Rgb + "+flat:40x30:rgb"),
        new("Join", p => p.Join(vertical: true), "-append", Rgb + "+flat:40x30:rgb"),
        new("Smush", p => p.Smush(5), "+smush 5", Rgb + "+flat:40x30:rgb"),
        new("Smush", p => p.Smush(-4, vertical: true), "-smush -4", Rgb + "+flat:40x30:rgb"),
        new("Flatten", p => p.Flatten(), "-flatten", Rgba + "+flat:40x30:rgba"),
        new("Layers", p => p.Layers(LayerMethod.TrimBounds), "-layers trim-bounds", Rgba + "+flat:40x30:rgba"),
        new("Coalesce", p => p.Coalesce(), "-coalesce", Rgba + "+flat:40x30:rgba"),
        new("Morph", p => p.Morph(2), "-morph 2", "photo:40x30:rgb+flat:40x30:rgb"),
        new("EvaluateSequence", p => p.EvaluateSequence(EvaluateOperator.Mean), "-evaluate-sequence mean", "photo:40x30:rgb+flat:40x30:rgb"),
        new("Group", p => p.WithBackground(Colors.Black).Group(g => g.CloneImage().Shadow(60, 2, 4, 4)).SwapImages().WithBackground(Colors.Transparent).Layers(LayerMethod.Merge).Repage(),
            "-background black ( +clone -shadow 60x2+4+4 ) +swap -background transparent -layers merge +repage", Rgba),
        new("Group", p => p.Group(g => g.CloneImage(0).Group(h => h.CloneImage(0).WithChannels(ChannelMask.Red).Negate()).Join()).Blur(0, 1),
            "( -clone 0 ( -clone 0 -channel R -negate +channel ) +append ) -blur 0x1"),
        new("Options", p => p.Options("-wave", "3x20", "-negate"), "-wave 3x20 -negate"),
        new("Append", p => p.Flip().Append(new ImagePipeline().Negate()).Flop(), "-flip -negate -flop"),
        new("WithFilter", p => p.WithFilter(FilterType.Triangle).Resize(50, 50), "-filter Triangle -resize 50x50"),
        new("WithIntensity", p => p.WithIntensity(PixelIntensity.Average).Threshold(50), "-intensity Average -threshold 50%"),
        new("WithCompose", p => p.WithCompose(ComposeOperator.Multiply).Flatten(), "-compose Multiply -flatten", Rgba + "+flat:40x30:rgba"),
        new("WithDefine", p => p.WithDefine("filter:blur", "1.3").Resize(50, 50), "-define filter:blur=1.3 -resize 50x50"),
        new("WithUnderColor", p => p.WithFont(Repository("PerlMagick/t/ttf/input.ttf")).WithUnderColor(Colors.Lime).Annotate("x y", 5, 30), "-font {repo}/PerlMagick/t/ttf/input.ttf -undercolor lime -annotate +5+30 'x y'"),
    ];

    public static TheoryData<int, string> Cases() => [.. Rows.Select(static (r, i) => new TheoryDataRow<int, string>(i, $"{r.Method}: {r.Options}"))];

    [Theory]
    [MemberData(nameof(Cases))]
    public void MethodsAreTheirOptions(int index, string name)
    {
        Row row = Rows[index];
        string[] options = TestCase.Tokenize(row.Options.Replace("{repo}", Paths.Repository));
        TestCase test = new("pipeline", "op", name, row.Input, options, new Dictionary<string, string> { ["tol"] = row.Tolerance });
        CaseResult original = Assert.Single(Validator.Run([test]));
        Assert.True(original.Passed, original.Detail);

        List<Image> expected = CommandLine.Apply(Load(row.Input), options);
        List<Image> actual = row.Build(new()).Apply(Load(row.Input));
        AssertSame(expected, actual);
        Clear(expected, actual);
    }

    [Fact]
    public void EveryMethodIsTested()
    {
        // Settings count when a row calls them, which its text shows.
        string source = File.ReadAllText(Path.Combine(Paths.Repository, "dotnet/tests/MagickSharp.Tests/ImagePipelineTests.cs"));
        IEnumerable<string> methods = typeof(ImagePipeline).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static m => m.ReturnType == typeof(ImagePipeline)).Select(static m => m.Name).Distinct();
        string missing = string.Join(' ', methods.Where(m => !source.Contains($".{m}(")));
        Assert.Equal("", missing);
    }

    // ---- With other images

    private static List<Image> Load(string spec) => [.. TestImages.Load(spec).Select(static i => i.Clone())];

    private static void Clear(params IEnumerable<Image>[] lists) { foreach (Image i in lists.SelectMany(static l => l)) i.Dispose(); }

    private static void AssertSame(IReadOnlyList<Image> expected, IReadOnlyList<Image> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Image e = expected[i], a = actual[i];
            Assert.Equal((e.Width, e.Height, e.Channels, e.Colorspace, e.Attributes.Page), (a.Width, a.Height, a.Channels, a.Colorspace, a.Attributes.Page));
            Assert.True(e.Pixels.SequenceEqual(a.Pixels), $"image {i} differs");
        }
    }

    /// <summary>The option version gets the other images behind the first one, or from a file.</summary>
    private static void Compare(string input, string others, Func<ImagePipeline, Image[], ImagePipeline> build, string options)
    {
        List<Image> other = Load(others);
        float[][] before = [.. other.Select(static o => o.Pixels.ToArray())];
        List<Image> expected = CommandLine.Apply(Load(input + "+" + others), TestCase.Tokenize(options));
        List<Image> actual = build(new(), [.. other]).Apply(Load(input));
        AssertSame(expected, actual);
        for (int i = 0; i < other.Count; i++) Assert.True(before[i].AsSpan().SequenceEqual(other[i].Pixels));
        Clear(expected, actual, other);
    }

    [Fact]
    public void OtherImagesAreJoinedAsTheOptionsJoinThem()
    {
        const string Small = "flat:40x30:rgba", Mask = "photo:97x65:gray";
        Compare(Rgb, Small, (p, o) => p.Composite(o[0]), "-composite");
        Compare(Rgb, Small, (p, o) => p.Composite(o[0], ComposeOperator.Multiply, 11, -7), "-compose Multiply -geometry +11-7 -composite");
        Compare(Rgba, Small, (p, o) => p.WithGravity(Gravity.SouthEast).Composite(o[0], ComposeOperator.Over, 3, 4), "-gravity SouthEast -geometry +3+4 -composite");
        Compare(Rgb, "flat:97x65:rgb+" + Mask, (p, o) => p.Composite(o[0], o[1]), "-composite");
        Compare(Rgb, "photo:256x1:rgb", (p, o) => p.Clut(o[0]), "-clut");
        Compare(Rgb, "photo:64x64:rgb", (p, o) => p.HaldClut(o[0]), "-hald-clut");
        Compare(Rgb, "flat:97x65:rgb", (p, o) => p.Compare(o[0]), "-metric RMSE -compare");
        Compare(Rgb, "flat:97x65:rgb", (p, o) => p.WithFuzz(10).WithHighlightColor(Colors.Lime).WithLowlightColor(Odd).Compare(o[0], Metric.AE),
            "-fuzz 10% -highlight-color lime -lowlight-color #3039021FFDE87530 -metric AE -compare");
        Compare("photo:41x33:rgb", "flat:14x9:rgb", (p, o) => p.Subimage(o[0], Metric.MSE), "-metric MSE -subimage");
    }

    [Fact]
    public void EveryImageGetsTheOverlay()
    {
        using Image overlay = Load("flat:40x30:rgba")[0];
        List<Image> expected = [];
        foreach (string input in (string[])[Rgb, Rgba]) expected.AddRange(new ImagePipeline().Composite(overlay, x: 5, y: 6).Apply(Load(input)));
        List<Image> actual = new ImagePipeline().Composite(overlay, x: 5, y: 6).Apply(Load(Rgb + "+" + Rgba));
        AssertSame(expected, actual);
        Clear(expected, actual);
    }

    [Fact]
    public void PalettesMasksAndProfilesAreLikeThoseFromFiles()
    {
        string directory = Directory.CreateTempSubdirectory("msharp-pipeline-").FullName;
        try
        {
            string palette = Path.Combine(directory, "p.miff"), mask = Path.Combine(directory, "m.miff");
            List<Image> palettes = new ImagePipeline().Colors(7).UniqueColors().Apply(Load(Rgb)), masks = Load("photo:97x65:gray");
            ImageFile.WriteFile(palettes, palette);
            ImageFile.WriteFile(masks, mask);
            Clear(palettes, masks);
            // Files hold rounded samples.
            (palettes, masks) = (ImageFile.ReadFile(palette), ImageFile.ReadFile(mask));
            Same(p => p.Remap(palettes[0]), "-remap", palette);
            Same(p => p.WithDither(DitherMethod.None).Remap(palettes[0]), "-dither", "None", "-remap", palette);
            Same(p => p.WriteMask(masks[0]).Negate().WriteMask(null).Blur(0, 1), "-write-mask", mask, "-negate", "+write-mask", "-blur", "0x1");
            Same(p => p.ReadMask(masks[0]).Blur(0, 2).ReadMask(null), "-read-mask", mask, "-blur", "0x2", "+read-mask");
            Clear(palettes, masks);

            string srgb = Path.Combine(Paths.Repository, "config/sRGB.icm"), gamma = Path.Combine(Paths.Repository, "dotnet/tests/profiles/gamma-v2.icc");
            byte[] data = File.ReadAllBytes(srgb);
            Same(p => p.ConvertProfile(data).ConvertProfile(File.ReadAllBytes(gamma)), "-profile", srgb, "-profile", gamma);
            List<Image> images = new ImagePipeline().ConvertProfile(data).Apply(Load(Rgb));
            Assert.Equal(data, images[0].Attributes.Profiles["icc"]);
            images = new ImagePipeline().RemoveProfile("icc").Apply(images);
            Assert.Empty(images[0].Attributes.Profiles);
            Clear(images);
        }
        finally { Directory.Delete(directory, recursive: true); }

        static void Same(Func<ImagePipeline, ImagePipeline> build, params string[] options)
        {
            List<Image> expected = CommandLine.Apply(Load(Rgb), options), actual = build(new()).Apply(Load(Rgb));
            AssertSame(expected, actual);
            Clear(expected, actual);
        }
    }

    [Fact]
    public void DataIsLikeThatFromFiles()
    {
        string directory = Directory.CreateTempSubdirectory("msharp-pipeline-").FullName;
        try
        {
            byte[] pass = "0123456789 my secret words"u8.ToArray();
            byte[] cdl = "<A><ColorCorrection><SOPNode><Slope>0.9 1.2 0.5</Slope><Offset>0.4 -0.5 0.6</Offset><Power>1 0.8 1.5</Power></SOPNode><SATNode><Saturation>0.85</Saturation></SATNode></ColorCorrection></A>"u8.ToArray();
            string secret = Path.Combine(directory, "pass"), file = Path.Combine(directory, "a.cc");
            File.WriteAllBytes(secret, pass);
            File.WriteAllBytes(file, cdl);
            Same(["-cdl", file], p => p.ColorDecisionList(cdl));
            Same(["-cdl", file], p => p.ColorDecisionList((0.9, 1.2, 0.5), (0.4, -0.5, 0.6), (1, 0.8, 1.5), 0.85));
            Same(["-encipher", secret], p => p.Encipher(pass));
            Same(["-encipher", secret, "-decipher", secret], p => p.Encipher(pass).Decipher(pass));
        }
        finally { Directory.Delete(directory, recursive: true); }

        static void Same(string[] options, Func<ImagePipeline, ImagePipeline> build)
        {
            CaseResult original = Assert.Single(Validator.Run([new("pipeline", "op", options[0], Rgb, options, new Dictionary<string, string>())]));
            Assert.True(original.Passed, original.Detail);
            List<Image> expected = CommandLine.Apply(Load(Rgb), options), actual = build(new()).Apply(Load(Rgb));
            AssertSame(expected, actual);
            Clear(expected, actual);
        }
    }

    [Fact]
    public void FindingsArrive()
    {
        List<(Image, IReadOnlyList<ConnectedObject>)> found = [];
        List<Image> images = new ImagePipeline().Posterize(2).ConnectedComponents(4, (i, objects) => found.Add((i, objects))).Analyze().Apply(Load(Rgb));
        (Image image, IReadOnlyList<ConnectedObject> areas) = Assert.Single(found);
        Assert.Same(images[0], image);
        Assert.Equal(97 * 65, areas.Sum(static o => o.Area));
        Assert.Contains("filter:brightness.mean", image.Attributes.Properties);

        // A piece of the image fits best where it was.
        using Image part = new ImagePipeline().Crop(14, 9, 0, 0).Repage().Apply(Load(Rgb))[0];
        List<Image> map = new ImagePipeline().Subimage(part).Apply(Load(Rgb));
        Assert.Equal(("+0", "+0"), (map[0].Attributes.Properties["subimage:x"], map[0].Attributes.Properties["subimage:y"]));
        Clear(images, map);
    }

    /// <summary>What a method would only say in another way, and why.</summary>
    private static readonly Dictionary<string, string> WithoutMethod = new()
    {
        ["geometry"] = "Composite has the place, Resize the size", ["transform"] = "Distort with AffineProjection", ["recolor"] = "ColorMatrix",
        ["deconstruct"] = "Layers with CompareAny", ["mosaic"] = "Layers with Mosaic", ["median"] = "Statistic", ["mode"] = "Statistic",
        ["radial-blur"] = "RotationalBlur", ["clip-mask"] = "WriteMask", ["clip"] = "ClipPath",
        ["features"] = "only for the output of -identify", ["moments"] = "only for the output of -identify", ["unique"] = "only for the output of -identify",
    };

    [Fact]
    public void EveryOperatorHasAMethod()
    {
        string source = string.Concat(Directory.EnumerateFiles(Path.Combine(Paths.Repository, "dotnet/src/MagickSharp/Pipeline"), "*.cs").Select(File.ReadAllText));
        string[] missing = [.. OperatorTable.Default.Names.Select(static n => n.TrimStart('-', '+')).Distinct()
            .Where(n => !WithoutMethod.ContainsKey(n) && !source.Contains($"-{n}\"") && !source.Contains($"+{n}\"") && !source.Contains($"\"{n}\"")).Order()];
        Assert.Equal("", string.Join(' ', missing));
    }

    // ---- Notation

    [Fact]
    public void TextStaysAsItIs()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "secret");
            foreach (string text in (string[])["plain", "50% off", "%w x %h", "%[fx:1+1]", "a & b &lt; &amp;", "C:\\new\\table", "@" + file, " @" + file, "  lead", "\n\r\n\tx", "a\nb \n c ", "%%", "\\", "\"q\" 'r'", "\u00e4\ud83d\ude00", "", " "])
            {
                List<Image> images = new ImagePipeline().Property("comment", text).Property("a%b", text).Apply(Load(Rgb));
                Assert.Equal(text, images[0].Attributes.Properties.GetValueOrDefault("comment") ?? "");
                Assert.Equal(text, images[0].Attributes.Properties.GetValueOrDefault("a%b") ?? "");
                images = new ImagePipeline().Property("comment", null).Apply(images);
                Assert.False(images[0].Attributes.Properties.ContainsKey("comment"));
                Clear(images);
            }
        }
        finally { File.Delete(file); }
        Assert.Throws<ArgumentException>(() => new ImagePipeline().Draw(" @file"));
        Assert.Throws<ArgumentException>(() => new ImagePipeline().Fx("@file"));
        Assert.Throws<ArgumentException>(() => new ImagePipeline().DrawPath("M 0,0' image over 0,0 0,0 'x"));
        Assert.Throws<ArgumentException>(() => new ImagePipeline().WithDefine("a=b", "c"));
    }

    [Fact]
    public void ColorsSurviveTheirNotation()
    {
        foreach (PixelColor c in (PixelColor[])
            [
                Colors.Transparent, Colors.White, Odd, new(1, 2, 3), new(0.25, 100.5, 65534.75), new(10, 20, 30, 40.5, HasAlpha: true), new(10, 20, 30, 40),
                new(300, 300, 300, Colorspace: Colorspace.Gray), new(300.5, 300.5, 300.5, 999, Colorspace: Colorspace.LinearGray, HasAlpha: true),
                new(1000, 2000, 3000, Black: 4000, Colorspace: Colorspace.CMYK), new(1000, 2000, 3000, 5000, 4000, Colorspace.CMYK, true),
                new(1000, 2000, 3000, Colorspace: Colorspace.RGB),
            ])
        {
            PixelColor back = ColorParser.Parse(OptionText.Color(c));
            Assert.Equal((c.Colorspace, c.HasAlpha || c.Alpha != Quantum.Range), (back.Colorspace, back.HasAlpha));
            foreach ((double e, double a) in ((double, double)[])[(c.Red, back.Red), (c.Green, back.Green), (c.Blue, back.Blue), (c.Alpha, back.Alpha), (c.Black, back.Black)])
                Assert.Equal(e, a, 0.005);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => OptionText.Color(new(-1, 0, 0)));
        Assert.Throws<ArgumentException>(() => OptionText.Color(new(1, 0, 0, Colorspace: Colorspace.Lab)));
        foreach (PropertyInfo p in typeof(Colors).GetProperties()) Assert.Equal(ColorParser.Parse(p.Name), (PixelColor)p.GetValue(null)!);
    }

    [Fact]
    public void NamesAndNumbersSurviveTheirNotation()
    {
        Check<Gravity>(); Check<FilterType>(); Check<InterpolateMethod>(); Check<VirtualPixelMethod>(); Check<PixelIntensity>(); Check<Interlace>();
        Check<ResolutionUnits>(); Check<DisposeMethod>(); Check<Colorspace>(); Check<ImageType>(); Check<AlphaChannelOption>(); Check<EvaluateOperator>();
        Check<ImageFunction>(); Check<DistortMethod>(); Check<MorphologyMethod>(); Check<KernelType>(); Check<StatisticType>(); Check<NoiseType>();
        Check<AutoThresholdMethod>(); Check<DitherMethod>(); Check<SparseColorMethod>(); Check<Metric>();
        foreach (ComplexOperator c in Enum.GetValues<ComplexOperator>()) Assert.Equal(c, ComplexOperations.Parse(c.ToString()));
        Assert.Equal(Listings.List("Preview").Split('\n', StringSplitOptions.RemoveEmptyEntries), Enum.GetNames<PreviewType>());
        foreach (ComposeOperator c in Enum.GetValues<ComposeOperator>())
            if (c is not (ComposeOperator.Undefined or ComposeOperator.Alpha)) Assert.Equal(c, ComposeOperators.Parse(c.ToString()));
        foreach (double v in (double[])[0, -0.0, 0.1, -1e-9, 1e20, 123456.789, double.Epsilon, 1.0 / 3])
        {
            Assert.Equal(v + 0.0, OptionParser.Number(OptionText.Number(v)));
            Assert.Equal(v + 0.0, OptionParser.Number(OptionText.Signed(v)));
        }

        static void Check<T>() where T : struct, Enum
        {
            foreach (T v in Enum.GetValues<T>()) Assert.Equal(v, OptionParser.Enum<T>(v.ToString()));
        }
    }

    [Fact]
    public void WrongArgumentsAreRefusedAtOnce()
    {
        ImagePipeline p = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Blur(0, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Rotate(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Resize(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Resize(-5, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Colorspace((Colorspace)999));
        Assert.Throws<ArgumentException>(() => p.ColorMatrix(1, 2, 3));
        Assert.Throws<ArgumentException>(() => p.Convolve(3, 3, 1, 2));
        Assert.Throws<ArgumentException>(() => p.OrderedDither("o8x8,5"));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.ConnectedComponents(5));
        Assert.Throws<ArgumentException>(() => p.Encipher([1]));
        Assert.Throws<ArgumentException>(() => p.Poly());
        Assert.Throws<ArgumentException>(() => p.SparseColor(SparseColorMethod.Shepards));
        Assert.Equal("", p.ToString());
        Assert.Equal("-resize 80x60 -annotate '0x0+0+0' 'a b' ( -clone -1 -negate )".Replace("'0x0+0+0'", "0x0+0+0"),
            p.Resize(80, 60).Annotate("a b").Group(g => g.CloneImage().Negate()).ToString());
    }

    // ---- Use

    [Fact]
    public void SettingsOfAGroupEndWithIt()
    {
        List<Image> expected = CommandLine.Apply(Load(Rgb), ["-rotate", "5"]);
        List<Image> actual = new ImagePipeline().Group(g => g.CloneImage().WithBackground(Colors.Red).Rotate(5)).Rotate(5).Apply(Load(Rgb));
        Assert.True(expected[0].Pixels.SequenceEqual(actual[0].Pixels));
        Clear(expected, actual);
    }

    [Fact]
    public void ForEachCallsForEveryImage()
    {
        List<Image> actual = new ImagePipeline().ForEach(static i => Transform.Flip(i)).ForEach(static i =>
        {
            for (int y = 0; y < i.Height; y++) foreach (ref float v in i.MutableRow(y)) v = Quantum.Range - v;
        }).Apply(Load(Rgb + "+flat:40x30:rgb"));
        List<Image> expected = new ImagePipeline().Flip().Negate().Apply(Load(Rgb + "+flat:40x30:rgb"));
        AssertSame(expected, actual);
        Clear(expected, actual);
    }

    [Fact]
    public async Task OnePipelineServesManyThreads()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using Image overlay = Load("flat:40x30:rgba")[0];
        ImagePipeline p = new ImagePipeline().Resize(80, 80).WithChannels(ChannelMask.Red).Negate().WithChannels(ChannelMask.Default).Composite(overlay).Group(g => g.CloneImage().Flip()).Join();
        List<Image> expected = p.Apply(Load(Rgb));
        List<Image>[] results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => p.ApplyAsync(Load(Rgb), cancellationToken: token)));
        foreach (List<Image> r in results) AssertSame(expected, r);
        Clear([expected, .. results]);
    }

    [Fact]
    public void FailureDisposesTheInputs()
    {
        List<Image> images = Load(Rgb);
        Assert.Throws<InvalidOperationException>(() => new ImagePipeline().Group(g => g.CloneImage().ForEach(static _ => throw new InvalidOperationException())).Apply(images));
        Assert.ThrowsAny<Exception>(() => images[0].Row(0).Length);
        images = Load(Rgb);
        Assert.Throws<OperationCanceledException>(() => new ImagePipeline().Flip().Apply(images, cancellationToken: new(true)));
        Assert.ThrowsAny<Exception>(() => images[0].Row(0).Length);
    }

    // ---- Converting

    [Fact]
    public async Task ConvertAsyncIsReadingApplyingAndWriting()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        byte[] source = Encode("PNG", new());
        string[] options = ["-resize", "60x60", "-quality", "35", "-sampling-factor", "1x1", "-interlace", "JPEG"];
        ImagePipeline pipeline = new ImagePipeline().Resize(60, 60).WithQuality(35).WithSamplingFactor(1, 1).WithInterlace(Interlace.JPEG);
        MagickSettings settings = new();
        List<Image> images = CommandLine.Apply(ImageFile.Read(source), options, settings);
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "JPEG", settings);
        byte[] expected = w.WrittenSpan.ToArray();
        Clear(images);

        Assert.Equal(expected, await Run(static (i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG", static p => p.Resize(60, 60).WithQuality(35).WithSamplingFactor(1, 1).WithInterlace(Interlace.JPEG), t)));
        Assert.Equal(expected, await Run((i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG", pipeline, cancellationToken: t)));
        Assert.Equal(expected, await Run((i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG", options, t)));
        Assert.Equal(expected, await Run(static (i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG",
            ["-resize", "60x60", "-quality", "35", "-sampling-factor", "1x1", "-interlace", "JPEG"], t)));
        Assert.NotEqual(expected, await Run(static (i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG", static p => p.Resize(60, 60), t)));

        // Settings are for all three steps, and stay as they were.
        MagickSettings given = new() { Quality = 35, SamplingFactor = "1x1", Interlace = Interlace.JPEG };
        Assert.Equal(expected, await Run((i, o, t) => ImageFile.ConvertAsync(i, o, "JPEG", new ImagePipeline().Resize(60, 60).WithLoop(3), settings: given, cancellationToken: t)));
        Assert.Null(given.Loop);

        // Without operations, and a format that has to be named.
        byte[] tga = await Run(static (i, o, t) => ImageFile.ConvertAsync(i, o, "TGA", t));
        using MemoryStream back = new();
        await ImageFile.ConvertAsync(new MemoryStream(tga), back, "PNG", new ImagePipeline(), inputFormat: "TGA", cancellationToken: token);
        List<Image> first = ImageFile.Read(source), second = ImageFile.Read(back.ToArray());
        Assert.Equal((first[0].Width, first[0].Height), (second[0].Width, second[0].Height));
        Clear(first, second);

        async Task<byte[]> Run(Func<Stream, Stream, CancellationToken, Task> convert)
        {
            using MemoryStream input = new(source), output = new();
            await convert(input, output, token);
            Assert.True(input.CanRead && output.CanWrite);
            return output.ToArray();
        }
    }

    [Fact]
    public async Task ConvertAsyncWritesNothingWhenItFails()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        byte[] source = Encode("PNG", new());
        using MemoryStream output = new();
        await Assert.ThrowsAsync<MagickException>(() => ImageFile.ConvertAsync(new MemoryStream(source), output, "NOTHING", token));
        await Assert.ThrowsAnyAsync<Exception>(() => ImageFile.ConvertAsync(new MemoryStream([1, 2, 3]), output, "PNG", token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFile.ConvertAsync(new MemoryStream(source), output, "PNG", static p => p.ForEach(static _ => throw new InvalidOperationException()), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageFile.ConvertAsync(new MemoryStream(source), output, "PNG", static p => p.Flip(), new CancellationToken(true)));
        using CancellationTokenSource during = new();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageFile.ConvertAsync(new MemoryStream(source), output, "PNG", p => p.ForEach(_ => during.Cancel()), during.Token));
        Assert.Equal(0, output.Length);
    }

    private static byte[] Encode(string format, MagickSettings settings)
    {
        List<Image> images = Load(Rgb);
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, format, settings);
        Clear(images);
        return w.WrittenSpan.ToArray();
    }

    [Fact]
    public void SettingsForWritingArrive()
    {
        MagickSettings settings = new();
        List<Image> images = new ImagePipeline().Property("comment", "x").Strip().WithCompression("LZW").WithLoop(4).WithFontFamily("Sans")
            .FrameDelay(15).FrameDispose(DisposeMethod.Background).Apply(Load(Rgb), settings);
        ImageAttributes a = images[0].Attributes;
        Assert.Equal(("LZW", 4, 15, DisposeMethod.Background, "Sans"), (a.Compression, a.Iterations, a.Delay, a.Dispose, settings.Option("family")));
        Assert.False(a.Properties.ContainsKey("comment"));
        Clear(images);
    }
}
