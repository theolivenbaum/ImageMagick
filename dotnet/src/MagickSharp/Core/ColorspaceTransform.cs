namespace MagickSharp;

/// <summary>Colorspace conversion (MagickCore/colorspace.c). Owned by the Color area.</summary>
public static class ColorspaceTransform
{
    /// <summary>
    /// Converts pixels in place to <paramref name="target"/>, changing the channel count when needed
    /// (TransformImageColorspace). No-op when already there.
    /// </summary>
    public static void Convert(Image image, Colorspace target)
    {
        if (image.Colorspace == target) return;
        throw new NotSupportedException($"{image.Colorspace} to {target}");
    }

    /// <summary>Converts a single colour.</summary>
    public static PixelColor Convert(in PixelColor color, Colorspace target)
        => color.Colorspace == target ? color : throw new NotSupportedException($"{color.Colorspace} to {target}");
}
