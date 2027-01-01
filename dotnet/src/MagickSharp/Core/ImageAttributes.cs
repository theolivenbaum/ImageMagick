namespace MagickSharp;

/// <summary>Per-image metadata that is not pixel data (the non-pixel part of MagickCore's Image struct).</summary>
public sealed class ImageAttributes
{
    /// <summary>
    /// What is known about the pixels, or was asked for with -type; often Undefined. See <see cref="Operators.ImageTypes"/>.
    /// </summary>
    public ImageType Type { get; set; }
    /// <summary>Changing it also forgets <see cref="Type"/>, since the original then lays out the pixels anew.</summary>
    public StorageClass StorageClass
    {
        get;
        set
        {
            if (field != value) Type = ImageType.Undefined;
            field = value;
        }
    } = StorageClass.Direct;
    /// <summary>Palette, when the image came from or is destined for an indexed format. Pixels are always direct.</summary>
    public PixelColor[]? Colormap
    {
        get;
        set
        {
            field = value;
            ColormapAlphaIsStale = false;
            if (value is not null) Colors = value.Length;
        }
    }
    /// <summary>Whether the alpha values of the pixels were changed, but not those of the colormap.</summary>
    internal bool ColormapAlphaIsStale { get; set; }
    /// <summary>Entries of the last colormap. As in the original this remains when the image no longer uses it.</summary>
    internal int Colors { get; set; }
    /// <summary>Byte order of the file: "LSB", "MSB" or "Undefined".</summary>
    internal string Endian { get; set; } = "Undefined";
    /// <summary>The -size in force when the image was read.</summary>
    internal Rect TileGeometry { get; set; }
    /// <summary>Whether the coder built the image from several others, so that it knows nothing of the file.</summary>
    internal bool IsDetached { get; set; }
    /// <summary>Whether the file states where the image is on its canvas, so that -page does not.</summary>
    internal bool HasOwnOffset { get; set; }
    /// <summary>
    /// Size of the file, which %[size] is about: until the image is replaced by another.
    /// </summary>
    internal long OpenSize { get; set; }
    /// <summary>Whether the image came from a name like "xc:red" instead of a file.</summary>
    internal bool IsGenerated { get; set; }
    /// <summary>Permission bits of the file, or 0.</summary>
    internal int FileMode { get; set; }
    /// <summary>GetImageQuantizeError(): mean per pixel, normalised mean and maximum; measured with -verbose.</summary>
    internal (double Mean, double Normalized, double Maximum) QuantizeError { get; set; }
    internal int TotalColors { get; set; }
    /// <summary>Layout and file names of a montage, each name ending with '\u00ff'.</summary>
    internal string? Montage { get; set; }
    internal string? MontageDirectory { get; set; }
    public int Depth { get; set; } = 16;
    public int Quality { get; set; }
    public double Gamma { get; set; } = 1.0 / 2.2;
    public PixelIntensity Intensity { get; set; }
    public InterpolateMethod Interpolate { get; set; }
    public VirtualPixelMethod VirtualPixel { get; set; }
    /// <summary>The -seed setting, for random virtual pixels.</summary>
    internal string? Seed { get; set; }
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
    public Interlace Interlace { get; set; } = Interlace.None;
    public Orientation Orientation { get; set; }
    public DisposeMethod Dispose { get; set; }

    /// <summary>GIF files can hold numbers without a meaning, which are kept.</summary>
    internal string DisposeName => Dispose <= DisposeMethod.Previous ? Dispose.ToString() : "Unrecognized";
    public int Delay { get; set; }
    public int TicksPerSecond { get; set; } = 100;
    public int Iterations { get; set; }
    public int Scene { get; set; }
    /// <summary>Upper-case name of the format the image was read from; empty when it was made in memory.</summary>
    public string Format { get; set; } = "";
    /// <summary>As the original reports it: "MIFF" for an image that was not read.</summary>
    internal string FormatName => Format.Length > 0 ? Format : "MIFF";
    /// <summary>Path of the file without format prefix and modifiers.</summary>
    public string FileName { get; set; } = "";
    /// <summary>The name exactly as it was given for reading, such as "png:in.png[0]".</summary>
    public string SourceName { get; set; } = "";
    /// <summary>Size of the image when it was read.</summary>
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    /// <summary>Bytes of the file the image was read from.</summary>
    public long FileSize { get; set; }
    /// <summary>Compression by its -compress name, of the file read or for the file to write. Null is undefined.</summary>
    public string? Compression { get; set => field = value is null ? null : PropertyText.CompressionName(value); }
    public RenderingIntent RenderingIntent { get; set; } = RenderingIntent.Perceptual;
    public Chromaticity Chromaticity { get; set; } = Chromaticity.Srgb;

    /// <summary>What SetImageColorspace() sets besides the colorspace: gamma, rendering intent and primaries.</summary>
    internal void Describe(Colorspace colorspace)
    {
        bool gray = colorspace is Colorspace.Gray or Colorspace.LinearGray;
        bool linear = colorspace is Colorspace.LinearGray or Colorspace.RGB or Colorspace.scRGB or Colorspace.XYZ or Colorspace.xyY;
        Gamma = linear ? 1.0 : 1.0 / 2.2;
        RenderingIntent = gray || linear ? RenderingIntent.Undefined : RenderingIntent.Perceptual;
        Chromaticity = gray || linear ? default : Chromaticity.Srgb;
    }
    /// <summary>Saved metadata ("comment", "date:create", "exif:*", "png:*" ...).</summary>
    public Dictionary<string, string> Properties { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Operator tuning values from -define / -set option: (not saved).</summary>
    public Dictionary<string, string> Artifacts { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The entries of <see cref="Artifacts"/> that only mirror settings.</summary>
    private Dictionary<string, string>? _mirrored;

    /// <summary>The artifacts that belong to the image itself, by name.</summary>
    internal IEnumerable<KeyValuePair<string, string>> OwnArtifacts
        => Artifacts.Where(p => _mirrored is null || !ReferenceEquals(_mirrored.GetValueOrDefault(p.Key), p.Value))
            .OrderBy(static p => p.Key, LowerCase.Instance);

    /// <summary>Sets an artifact of the image itself, even if a setting has the same value.</summary>
    internal void SetArtifact(string name, string value)
    {
        _mirrored?.Remove(name);
        Artifacts[name] = value;
    }

    /// <summary>
    /// Makes the settings visible as artifacts. The image's own artifacts win; mirrored ones follow later changes of the
    /// setting.
    /// </summary>
    internal void MirrorOptions(Dictionary<string, string> options)
    {
        if (_mirrored is not null)
            foreach ((string k, string v) in _mirrored)
                if (ReferenceEquals(Artifacts.GetValueOrDefault(k), v)) Artifacts.Remove(k);
        _mirrored = null;
        if (options.Count == 0) return;
        _mirrored = new(options.Count, Artifacts.Comparer);
        foreach ((string k, string v) in options) if (Artifacts.TryAdd(k, v)) _mirrored.Add(k, v);
    }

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

/// <summary>CIE xy coordinates of the primaries and the white point; all zero when unknown.</summary>
public readonly record struct Chromaticity(double RedX, double RedY, double GreenX, double GreenY, double BlueX, double BlueY, double WhiteX, double WhiteY)
{
    /// <summary>
    /// The z values that the original prints: files only set x and y, so that those of sRGB remain, or zeros for images
    /// that were gray before their primaries were known.
    /// </summary>
    internal bool IsWithoutZ { get; init; }

    public static Chromaticity Srgb { get; } = new(0.64, 0.33, 0.30, 0.60, 0.15, 0.06, 0.3127, 0.3290);
}

/// <summary>LocaleCompare(): ignores the case by comparing small letters, so that '_' comes before 'a'.</summary>
internal sealed class LowerCase : IComparer<string>
{
    public static LowerCase Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        ReadOnlySpan<char> a = x, b = y;
        for (int i = 0; i < a.Length && i < b.Length; i++)
        {
            char p = char.ToLowerInvariant(a[i]), q = char.ToLowerInvariant(b[i]);
            if (p != q) return p - q;
        }
        return a.Length - b.Length;
    }
}
