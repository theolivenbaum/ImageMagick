namespace MagickSharp;

/// <summary>
/// Settings that apply to the images operated on, read or written afterwards (the ImageInfo analogue). Null means
/// "not set": the image keeps its own value.
/// </summary>
public sealed class MagickSettings
{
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
    public string? Compression { get; set; }
    public string? SamplingFactor { get; set; }
    public int? Delay { get; set; }
    public DisposeMethod? Dispose { get; set; }
    public int? Loop { get; set; }
    public string? Page { get; set; }
    public string? Type { get; set; }
    /// <summary>-dither method; "" after +dither.</summary>
    public string? Dither { get; set; }

    /// <summary>
    /// Every other setting by option name without sign ("font", "pointsize", "strokewidth", "tile-offset", "seed" ...)
    /// and every -define key ("jpeg:extent", "filter:blur" ...).
    /// </summary>
    public Dictionary<string, string> Options { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Option(string key) => Options.GetValueOrDefault(key);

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
        a.ChannelMask = ChannelMask;
        a.Background = Background ?? a.Background;
        a.BorderColor = BorderColor ?? a.BorderColor;
        a.MatteColor = MatteColor ?? a.MatteColor;
        a.TransparentColor = TransparentColor ?? a.TransparentColor;
        a.Fuzz = Fuzz ?? a.Fuzz;
        a.Filter = Filter ?? a.Filter;
        a.Interpolate = Interpolate ?? a.Interpolate;
        a.VirtualPixel = VirtualPixel ?? a.VirtualPixel;
        a.Intensity = Intensity ?? a.Intensity;
        a.Gravity = Gravity ?? a.Gravity;
        a.Compose = Compose ?? a.Compose;
        a.Depth = Depth ?? a.Depth;
        a.Quality = Quality ?? a.Quality;
        a.Units = Units ?? a.Units;
        a.Interlace = Interlace ?? a.Interlace;
        a.Iterations = Loop ?? a.Iterations;
        if (Density is not null)
        {
            GeometryFlags f = Geometry.Parse(Density, out GeometryInfo g);
            a.ResolutionX = g.Rho;
            a.ResolutionY = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho;
        }
        foreach ((string k, string v) in Options) a.Artifacts[k] = v;
        if (VirtualPixel is { } outside) Operators.Transform.UseVirtualPixel(image, outside);
    }

    /// <summary>Settings that images take only when they are read or created (AcquireImage).</summary>
    public void ApplyToNew(Image image)
    {
        image.Attributes.Delay = Delay ?? image.Attributes.Delay;
        image.Attributes.Dispose = Dispose ?? image.Attributes.Dispose;
        foreach (string key in (ReadOnlySpan<string>)["caption", "comment", "label"])
            if (Option(key) is { } text) image.Attributes.Properties[key] = Operators.Drawing.TextEscapes.Interpret(image, text);
    }
}
