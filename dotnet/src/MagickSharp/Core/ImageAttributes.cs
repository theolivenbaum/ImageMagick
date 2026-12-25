namespace MagickSharp;

/// <summary>Per-image metadata that is not pixel data (the non-pixel part of MagickCore's Image struct).</summary>
public sealed class ImageAttributes
{
    /// <summary>
    /// What is known about the pixels, or was asked for with -type; often Undefined. See <see cref="Operators.ImageTypes"/>.
    /// </summary>
    public ImageType Type { get; set; }
    public StorageClass StorageClass { get; set; } = StorageClass.Direct;
    /// <summary>Palette, when the image came from or is destined for an indexed format. Pixels are always direct.</summary>
    public PixelColor[]? Colormap { get; set; }
    public int Depth { get; set; } = 16;
    public int Quality { get; set; }
    public double Gamma { get; set; } = 1.0 / 2.2;
    /// <summary>x and y of the red, green and blue primaries and of the white point; null for those of sRGB.</summary>
    public double[]? Chromaticities { get; set; }
    public static ReadOnlySpan<double> SrgbChromaticities => [0.64, 0.33, 0.3, 0.6, 0.15, 0.06, 0.3127, 0.329];
    public PixelIntensity Intensity { get; set; }
    public InterpolateMethod Interpolate { get; set; }
    public VirtualPixelMethod VirtualPixel { get; set; }
    public FilterType Filter { get; set; }
    public Gravity Gravity { get; set; }
    public string? Compose { get; set; }
    public ChannelMask ChannelMask { get; set; } = ChannelMask.Default;
    /// <summary>What the alpha channel means, when there is one.</summary>
    public AlphaTrait AlphaTrait { get; set; }
    /// <summary>Colour distance treated as equal, in quantum units.</summary>
    public double Fuzz { get; set; }
    public PixelColor Background { get; set; } = PixelColor.FromBytes(255, 255, 255);
    public PixelColor BorderColor { get; set; } = PixelColor.FromBytes(223, 223, 223);
    public PixelColor MatteColor { get; set; } = PixelColor.FromBytes(189, 189, 189);
    public PixelColor TransparentColor { get; set; } = PixelColor.FromBytes(0, 0, 0, 0);
    public Rect Page { get; set; }
    public double ResolutionX { get; set; }
    public double ResolutionY { get; set; }
    public ResolutionUnits Units { get; set; }
    public Interlace Interlace { get; set; }
    public Orientation Orientation { get; set; }
    public DisposeMethod Dispose { get; set; }
    public int Delay { get; set; }
    public int TicksPerSecond { get; set; } = 100;
    public int Iterations { get; set; }
    public int Scene { get; set; }
    public string Format { get; set; } = "";
    public string FileName { get; set; } = "";
    /// <summary>Saved metadata ("comment", "date:create", "exif:*", "png:*" ...).</summary>
    public Dictionary<string, string> Properties { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Operator tuning values from -define / -set option: (not saved).</summary>
    public Dictionary<string, string> Artifacts { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Embedded profiles: "icc", "exif", "xmp", "iptc", "8bim". Treat the arrays as immutable.</summary>
    public Dictionary<string, byte[]> Profiles { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public ImageAttributes Clone()
    {
        ImageAttributes c = (ImageAttributes)MemberwiseClone();
        c.Properties = new(Properties, Properties.Comparer);
        c.Artifacts = new(Artifacts, Artifacts.Comparer);
        c.Profiles = new(Profiles, Profiles.Comparer);
        return c;
    }
}
