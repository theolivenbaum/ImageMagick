namespace MagickSharp;

/// <summary>Colorspaces, mirroring MagickCore's ColorspaceType (same names, same order).</summary>
public enum Colorspace
{
    Undefined, CMY, CMYK, Gray, HCL, HCLp, HSB, HSI, HSL, HSV, HWB, Lab, LCH, LCHab, LCHuv, Log, LMS, Luv, OHTA,
    Rec601YCbCr, Rec709YCbCr, RGB, scRGB, sRGB, Transparent, xyY, XYZ, YCbCr, YCC, YDbDr, YIQ, YPbPr, YUV,
    LinearGray, Jzazbz, DisplayP3, Adobe98, ProPhoto, Oklab, Oklch, CAT02LMS,
}

/// <summary>Channel selection mask, mirroring MagickCore's ChannelType bits.</summary>
[Flags]
public enum ChannelMask
{
    None = 0, Red = 1, Gray = 1, Cyan = 1, L = 1, Green = 2, Magenta = 2, a = 2, Blue = 4, b = 4, Yellow = 4,
    Black = 8, Alpha = 16, Index = 32,
    RGB = Red | Green | Blue, RGBA = RGB | Alpha, CMYK = RGB | Black, CMYKA = CMYK | Alpha,
    /// <summary>The first meta channel; the others follow, up to bit 31. The default mask covers 17 of them.</summary>
    Meta0 = 0x400,
    /// <summary>"User has not selected channels": operators treat channels as one unit. It is also the bit of the eighth meta channel.</summary>
    Sync = 0x20000,
    All = 0x7FFFFFF, Default = All,
}

/// <summary>
/// alpha_trait of an image that has alpha. Blend: ordinary alpha. Copy: kept but inactive, so operators do not modify it.
/// Update: a plain channel that does not blend.
/// </summary>
public enum AlphaTrait { Blend, Copy, Update }

/// <summary>Image types, mirroring MagickCore's ImageType. "Matte" is the older name of "Alpha".</summary>
public enum ImageType
{
    Undefined, Bilevel, Grayscale, GrayscaleAlpha, Palette, PaletteAlpha, TrueColor, TrueColorAlpha, ColorSeparation,
    ColorSeparationAlpha, Optimize, PaletteBilevelAlpha,
    GrayscaleMatte = GrayscaleAlpha, PaletteMatte = PaletteAlpha, TrueColorMatte = TrueColorAlpha,
    ColorSeparationMatte = ColorSeparationAlpha, PaletteBilevelMatte = PaletteBilevelAlpha,
}

public enum RenderingIntent { Undefined, Saturation, Perceptual, Absolute, Relative }

public enum StorageClass { Undefined, Direct, Pseudo }

public enum PixelIntensity
{
    Undefined, Average, Brightness, Lightness, MS, Rec601Luma, Rec601Luminance, Rec709Luma, Rec709Luminance, RMS,
}

public enum InterpolateMethod
{
    Undefined, Average, Average9, Average16, Background, Bilinear, Blend, Catrom, Integer, Mesh, Nearest, Spline,
}

public enum VirtualPixelMethod
{
    Undefined, Background, Dither, Edge, Mirror, Random, Tile, Transparent, Mask, Black, Gray, White,
    HorizontalTile, VerticalTile, HorizontalTileEdge, VerticalTileEdge, CheckerTile,
}

public enum Gravity { Undefined, NorthWest, North, NorthEast, West, Center, East, SouthWest, South, SouthEast }

public enum Interlace { Undefined, None, Line, Plane, Partition, GIF, JPEG, PNG }

public enum ResolutionUnits { Undefined, PixelsPerInch, PixelsPerCentimeter }

public enum DisposeMethod { Undefined, None, Background, Previous }

public enum Orientation
{
    Undefined, TopLeft, TopRight, BottomRight, BottomLeft, LeftTop, RightTop, RightBottom, LeftBottom,
}

public enum FilterType
{
    Undefined, Point, Box, Triangle, Hermite, Hann, Hamming, Blackman, Gaussian, Quadratic, Cubic, Catrom, Mitchell,
    Jinc, Sinc, SincFast, Kaiser, Welch, Parzen, Bohman, Bartlett, Lagrange, Lanczos, LanczosSharp, Lanczos2,
    Lanczos2Sharp, Robidoux, RobidouxSharp, Cosine, Spline, LanczosRadius, CubicSpline,
    MagicKernelSharp2013, MagicKernelSharp2021,
}
