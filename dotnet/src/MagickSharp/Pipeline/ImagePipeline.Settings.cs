using MagickSharp.Operators;

namespace MagickSharp;

public sealed partial class ImagePipeline
{
    // ---- Settings: colours and drawing

    /// <summary>The colour of new places, such as those of <see cref="Extent"/> and <see cref="Rotate"/>.</summary>
    public ImagePipeline WithBackground(PixelColor color) => Add("-background", OptionText.Color(color));
    public ImagePipeline WithBorderColor(PixelColor color) => Add("-bordercolor", OptionText.Color(color));
    /// <summary>The colour of <see cref="Frame"/>.</summary>
    public ImagePipeline WithMatteColor(PixelColor color) => Add("-mattecolor", OptionText.Color(color));
    /// <summary>The colour of shapes and text, and of <see cref="Colorize"/>, <see cref="Tint"/>, <see cref="Opaque"/> and <see cref="FloodFill"/>.</summary>
    public ImagePipeline WithFill(PixelColor color) => Add("-fill", OptionText.Color(color));
    /// <summary>The colour of outlines; null for none.</summary>
    public ImagePipeline WithStroke(PixelColor? color) => color is { } c ? Add("-stroke", OptionText.Color(c)) : Add("+stroke");
    public ImagePipeline WithStrokeWidth(double width) => Add("-strokewidth", Number(width));
    /// <summary>The colour behind text; null for none.</summary>
    public ImagePipeline WithUnderColor(PixelColor? color) => color is { } c ? Add("-undercolor", OptionText.Color(c)) : Add("+undercolor");
    /// <summary>The colour of differences in <see cref="Compare"/>.</summary>
    public ImagePipeline WithHighlightColor(PixelColor color) => Add("-highlight-color", OptionText.Color(color));
    /// <summary>The colour of what is the same in <see cref="Compare"/>.</summary>
    public ImagePipeline WithLowlightColor(PixelColor color) => Add("-lowlight-color", OptionText.Color(color));
    /// <summary>The name of a font, or its file.</summary>
    public ImagePipeline WithFont(string font) => Add("-font", NotNull(font));
    public ImagePipeline WithFontFamily(string family) => Add("-family", NotNull(family));
    public ImagePipeline WithPointSize(double size) => Add("-pointsize", Number(size));
    public ImagePipeline WithAntialias(bool antialias) => Add(antialias ? "-antialias" : "+antialias");

    // ---- Settings: how operations work

    /// <summary>
    /// Where offsets count from, and where <see cref="Extent"/>, <see cref="Annotate"/> and others place things.
    /// <see cref="Gravity.Undefined"/> is as without it.
    /// </summary>
    public ImagePipeline WithGravity(Gravity gravity) => gravity == MagickSharp.Gravity.Undefined ? Add("+gravity") : Add("-gravity", Name(gravity));
    /// <summary>How far colours may be apart to count as the same.</summary>
    public ImagePipeline WithFuzz(double percent) => Add("-fuzz", Number(percent) + "%");
    /// <summary>The channels that the operations that follow change. <see cref="ChannelMask.Default"/> is as without it.</summary>
    public ImagePipeline WithChannels(ChannelMask channels) => Do($"-channel {channels}", line => line.SelectChannels(channels));
    /// <summary>The filter of <see cref="Resize(int, int, ResizeMode)"/>.</summary>
    public ImagePipeline WithFilter(FilterType filter) => Add("-filter", Name(filter));
    public ImagePipeline WithInterpolate(InterpolateMethod method) => Add("-interpolate", Name(method));
    /// <summary>What lies outside of the image, for filters and distortions.</summary>
    public ImagePipeline WithVirtualPixel(VirtualPixelMethod method) => Add("-virtual-pixel", Name(method));
    /// <summary>How gray is made of colours.</summary>
    public ImagePipeline WithIntensity(PixelIntensity intensity) => Add("-intensity", Name(intensity));
    /// <summary>How <see cref="Border"/>, <see cref="Frame"/> and <see cref="Flatten"/> join images.</summary>
    public ImagePipeline WithCompose(ComposeOperator compose) => Add("-compose", Name(compose));
    /// <summary>How <see cref="Colors"/> and <see cref="Remap"/> spread the error.</summary>
    public ImagePipeline WithDither(DitherMethod method) => Add("-dither", Name(method));
    /// <summary>Makes operations that use random numbers repeatable.</summary>
    public ImagePipeline WithSeed(uint seed) => Add("-seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
    /// <summary>-define KEY=VALUE, such as "jpeg:extent" and "200KB".</summary>
    public ImagePipeline WithDefine(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (key.Contains('=')) throw new ArgumentException("a key has no '='", nameof(key));
        return Add("-define", $"{key}={NotNull(value)}");
    }

    // ---- Settings: writing

    /// <summary>From 1 to 100. What it means depends on the format; for PNG it is the compression.</summary>
    public ImagePipeline WithQuality(int quality)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quality);
        return Add("-quality", Index(quality));
    }
    /// <summary>The method by the name that the format gives it, such as "LZW" or "Zip" for TIFF.</summary>
    public ImagePipeline WithCompression(string method) => Add("-compress", NotNull(method));
    /// <summary>For JPEG, <see cref="Interlace.JPEG"/> makes progressive files.</summary>
    public ImagePipeline WithInterlace(Interlace interlace) => Add("-interlace", Name(interlace));
    /// <summary>How much smaller the colours of JPEG files are stored: 2, 2 is a quarter, and 1, 1 the full size.</summary>
    public ImagePipeline WithSamplingFactor(int horizontal, int vertical) => Add("-sampling-factor", Area(horizontal, vertical));
    /// <summary>Says how large the pixels are, without changing them.</summary>
    public ImagePipeline WithDensity(double x, double? y = null, ResolutionUnits units = ResolutionUnits.PixelsPerInch)
        => Add("-units", Name(units), "-density", y is { } vertical ? Pair(x, vertical) : Number(x));
    /// <summary>How often an animation runs; 0 is for ever.</summary>
    public ImagePipeline WithLoop(int count) => Add("-loop", Index(count));

    // ---- Metadata

    /// <summary>
    /// Sets a property such as "comment" or "caption", or removes it with null. The text is taken as it is, without percent
    /// escapes. Names of one letter and those that end with ":*" have a meaning of their own and cannot be set.
    /// </summary>
    public ImagePipeline Property(string name, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (value is not null && (name.Length == 1 || name.Length > 2 && name.EndsWith(":*", StringComparison.Ordinal)))
            throw new ArgumentException($"a property cannot have the name '{name}'", nameof(name));
        string key = OptionText.Literal("property:" + name);
        return value is null ? Add("+set", key) : Add("-set", key, OptionText.Literal(value));
    }

    /// <summary>Removes all profiles, properties and comments.</summary>
    public ImagePipeline Strip() => Add("-strip");

    /// <summary>
    /// Converts the colours from the ICC profile of the image to another one, which it then has. An image without a profile
    /// only gets this one.
    /// </summary>
    public ImagePipeline ConvertProfile(byte[] icc)
    {
        ArgumentNullException.ThrowIfNull(icc);
        return Do("-profile {icc}", line => OperatorTable.RunAs("-profile", line.Context, image => ColorProfiles.Apply(image, "icc", icc)));
    }

    /// <summary>Removes profiles by name, such as "icc", "exif" and "xmp".</summary>
    public ImagePipeline RemoveProfile(string name) => Add("+profile", NotNull(name));

    private static string NotNull(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text;
    }
}
