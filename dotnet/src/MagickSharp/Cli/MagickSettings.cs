namespace MagickSharp;

/// <summary>
/// Settings that apply to the images operated on, read or written afterwards (the ImageInfo analogue). Null means
/// "not set": the image keeps its own value.
/// </summary>
public sealed class MagickSettings
{
    /// <summary>The "convert" program still knows the file's permissions when it describes an image, "magick" does not.</summary>
    internal bool KeepsFileMode { get; set; }

    public PixelColor? Background { get; set; }
    public PixelColor? BorderColor { get; set; }
    public PixelColor? MatteColor { get; set; }
    public PixelColor? TransparentColor { get; set; }
    public PixelColor? Fill { get; set; }
    public PixelColor? Stroke { get; set; }
    public ChannelMask ChannelMask { get; set; } = ChannelMask.Default;
    public double? Fuzz { get; set; }
    public FilterType? Filter { get; set; }
    public InterpolateMethod? Interpolate { get; set; }
    public VirtualPixelMethod? VirtualPixel { get; set; }
    public PixelIntensity? Intensity { get; set; }
    public Gravity? Gravity { get; set; }
    public string? Compose { get; set; }
    public string? Size { get; set; }
    public int? Depth { get; set; }
    public int? Quality { get; set; }
    public string? Density { get; set; }
    public ResolutionUnits? Units { get; set; }
    public Interlace? Interlace { get; set; }
    public string? Compression { get; set => field = value is null ? null : PropertyText.CompressionName(value); }
    public string? SamplingFactor { get; set; }
    /// <summary>"DELAY[xTICKS][&lt;&gt;]"</summary>
    public string? Delay { get; set; }
    public DisposeMethod? Dispose { get; set; }
    public int? Loop { get; set; }
    /// <summary>Canvas of images that do not bring their own: "WxH[+X+Y]".</summary>
    public string? Page { get; set; }
    /// <summary>-page also changes the images present when it is given, once.</summary>
    internal string? PendingPage { get; set; }
    public string? Type { get; set; }
    internal ImageType ImageType => Type is null ? ImageType.Undefined : OptionParser.Enum<ImageType>(Type);
    /// <summary>-dither method; "" after +dither.</summary>
    public string? Dither { get; set; }

    /// <summary>
    /// Every other setting by option name without sign ("font", "pointsize", "strokewidth", "tile-offset", "seed" ...)
    /// and every -define key ("jpeg:extent", "filter:blur" ...).
    /// </summary>
    public Dictionary<string, string> Options { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Significant digits of computed numbers in text (-precision).</summary>
    internal int Precision => Session.Precision;
    internal bool IsVerbose => Option("verbose") == "true";
    /// <summary>State shared by all clones of the settings.</summary>
    internal Session Session { get; init; } = new();
    /// <summary>File being written, for the %o escape.</summary>
    internal string? OutputName { get; set; }
    /// <summary>Where "-", info: and -identify write.</summary>
    internal Stream StandardOutput { get; set; } = Stream.Null;
    /// <summary>A writer for listings on <see cref="StandardOutput"/>, which stays open.</summary>
    internal StreamWriter OpenOutput() => new(StandardOutput, new System.Text.UTF8Encoding(false), leaveOpen: true);

    public string? Option(string key) => Options.GetValueOrDefault(key);

    /// <summary>The first number in brackets behind a file name, for formats where it selects a resolution.</summary>
    internal int? FirstScene { get; set; }
    /// <summary>How many images from <see cref="FirstScene"/> on are wanted, for formats that make each at a cost.</summary>
    internal int? SceneCount { get; set; }

    /// <summary>-colorspace and -monochrome also ask some decoders for such pixels.</summary>
    internal Colorspace? InputColorspace { get; set; }
    internal bool IsMonochrome { get; set; }
    /// <summary>Only the size and description of the images are wanted (identify); the readers may leave the pixels out.</summary>
    internal bool IsPing { get; set; }

    public MagickSettings Clone()
    {
        MagickSettings c = (MagickSettings)MemberwiseClone();
        c.Options = new(Options, Options.Comparer);
        return c;
    }

    /// <summary>Pushes the settings that are set onto an image (SyncImageSettings).</summary>
    public void ApplyTo(Image image)
    {
        ImageAttributes a = image.Attributes;
        a.Background = Background ?? a.Background;
        a.BorderColor = BorderColor ?? a.BorderColor;
        a.MatteColor = MatteColor ?? a.MatteColor;
        a.TransparentColor = TransparentColor ?? a.TransparentColor;
        a.Fuzz = Fuzz ?? a.Fuzz;
        a.Filter = Filter ?? a.Filter;
        a.Interpolate = Interpolate ?? a.Interpolate;
        a.VirtualPixel = VirtualPixel ?? a.VirtualPixel;
        a.Seed = Option("seed");
        a.Intensity = Intensity ?? a.Intensity;
        a.Gravity = Gravity ?? a.Gravity;
        a.Compose = Compose ?? a.Compose;
        a.Type = Type is null ? a.Type : ImageType;
        a.Quality = Quality ?? a.Quality;
        a.Compression = Compression ?? a.Compression;
        a.Interlace = Interlace ?? a.Interlace;
        a.Iterations = Loop ?? a.Iterations;
        if (Option("orient") is { } orient) a.Orientation = OptionParser.Enum<Orientation>(orient);
        if (Option("scene") is { } scene) a.Scene = OptionParser.Integer(scene);
        if (Option("intent") is { } intent) a.RenderingIntent = OptionParser.Enum<RenderingIntent>(intent);
        Chromaticity c = a.Chromaticity;
        if (Point("red-primary") is { } red) c = c with { RedX = red.X, RedY = red.Y };
        if (Point("green-primary") is { } green) c = c with { GreenX = green.X, GreenY = green.Y };
        if (Point("blue-primary") is { } blue) c = c with { BlueX = blue.X, BlueY = blue.Y };
        if (Point("white-point") is { } white) c = c with { WhiteX = white.X, WhiteY = white.Y };
        a.Chromaticity = c;
        if (PendingPage is not null)
        {
            Rect page = a.Page;
            PageGeometry.Apply(PendingPage, ref page);
            a.Page = page;
        }
        if (Units is { } units && units != ResolutionUnits.Undefined)
        {
            if (a.Units == ResolutionUnits.PixelsPerInch && units == ResolutionUnits.PixelsPerCentimeter)
                (a.ResolutionX, a.ResolutionY) = (a.ResolutionX / 2.54, a.ResolutionY / 2.54);
            else if (a.Units == ResolutionUnits.PixelsPerCentimeter && units == ResolutionUnits.PixelsPerInch)
                (a.ResolutionX, a.ResolutionY) = (ToInch(a.ResolutionX), ToInch(a.ResolutionY));
            a.Units = units;
        }
        if (Density is not null) ImageProperties.SetDensity(a, Density);
        a.MirrorOptions(Options);
        if (VirtualPixel is { } outside) Operators.Transform.UseVirtualPixel(image, outside);

        (double X, double Y)? Point(string option)
        {
            if (Option(option) is not { } text) return null;
            GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
            return (g.Rho, (f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho);
        }

        static double ToInch(double v) => Math.Floor(100.0 * 2.54 * v + 0.5) / 100.0;
    }

    /// <summary>Settings that images take only when they are read or created (AcquireImage).</summary>
    public void ApplyToNew(Image image)
    {
        if (Delay is not null) ImageProperties.SetDelay(image.Attributes, Delay);
        image.Attributes.Dispose = Dispose ?? image.Attributes.Dispose;
    }
}
