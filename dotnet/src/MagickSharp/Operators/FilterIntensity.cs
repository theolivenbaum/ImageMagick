namespace MagickSharp.Operators;

/// <summary>GetPixelIntensity() over whole rows.</summary>
internal static class FilterIntensity
{
    /// <summary>
    /// Intensity of each pixel of an interleaved row. <paramref name="method"/> Undefined means Rec709Luma.
    /// </summary>
    /// <param name="hidden">Whether the image has mask or meta channels: those count as well.</param>
    public static void Row(ReadOnlySpan<float> row, int channels, int colorChannels, Colorspace colorspace,
        PixelIntensity method, Span<double> target, bool hidden = false)
    {
        bool linear = colorspace is Colorspace.RGB or Colorspace.LinearGray;
        bool plain = method is PixelIntensity.Undefined or PixelIntensity.Rec709Luma;
        if (channels == 1 && !hidden)
        {
            // MagickCore skips the formula, which can be off in the last digit, only for single-channel images.
            for (int x = 0, i = 0; x < target.Length; x++, i += channels) target[x] = row[i];
            return;
        }
        if (plain && !linear && colorChannels >= 3)
        {
            for (int x = 0; x < target.Length && row.Length >= 3; x++)
            {
                target[x] = Luma(row[0], row[1], row[2]);
                row = row[Math.Min(channels, row.Length)..];
            }
            return;
        }
        int green = colorChannels == 1 ? 0 : 1, blue = colorChannels == 1 ? 0 : 2;
        for (int x = 0, i = 0; x < target.Length; x++, i += channels)
            target[x] = Pixel(row[i], row[i + green], row[i + blue], colorspace, method);
    }

    public static void Row(Image image, int y, Span<double> target)
        => Row(image.Row(y), image.Channels, image.ColorChannels, image.Colorspace, image.Attributes.Intensity,
            target[..image.Width], image.ChannelsWithMasks > image.Channels);

    public static double Pixel(double r, double g, double b, Colorspace colorspace, PixelIntensity method)
    {
        switch (method)
        {
            case PixelIntensity.Average: return (r + g + b) / 3.0;
            case PixelIntensity.Brightness: return Math.Max(Math.Max(r, g), b);
            case PixelIntensity.Lightness: return (Math.Min(Math.Min(r, g), b) + Math.Max(Math.Max(r, g), b)) / 2.0;
            case PixelIntensity.MS: return (r * r + g * g + b * b) / (3.0 * Quantum.Range);
            case PixelIntensity.RMS: return Math.Sqrt(r * r + g * g + b * b) / Math.Sqrt(3.0);
            case PixelIntensity.Rec601Luminance or PixelIntensity.Rec709Luminance:
                if (colorspace is Colorspace.sRGB or Colorspace.Gray)
                    (r, g, b) = (PixelGamma.Decode(r), PixelGamma.Decode(g), PixelGamma.Decode(b));
                break;
            default:
                if (colorspace is Colorspace.RGB or Colorspace.LinearGray)
                    (r, g, b) = (PixelGamma.Encode(r), PixelGamma.Encode(g), PixelGamma.Encode(b));
                break;
        }
        return method is PixelIntensity.Rec601Luma or PixelIntensity.Rec601Luminance
            ? Math.FusedMultiplyAdd(0.114350, b, Math.FusedMultiplyAdd(0.298839, r, 0.586811 * g))
            : Luma(r, g, b);
    }

    /// <summary>Rec. 709 luma, fused the way GCC contracts the original: thresholds and bit planes see the last digit.</summary>
    internal static double Luma(double r, double g, double b)
        => Math.FusedMultiplyAdd(0.072186, b, Math.FusedMultiplyAdd(0.212656, r, 0.715158 * g));
}
