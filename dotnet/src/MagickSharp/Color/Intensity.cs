using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>GetPixelIntensity(): one gray value per pixel, by the image's -intensity method (default Rec709Luma).</summary>
internal static class Intensity
{
    /// <summary>Writes the intensity of each pixel of a row.</summary>
    public static void Row(Image image, ReadOnlySpan<float> row, Span<float> output)
    {
        if (image.Channels == 1 && !image.HasHiddenChannels)
        {
            row.CopyTo(output);
            return;
        }
        IntensityKernel k = IntensityKernel.For(image);
        output = output[..image.Width];
        switch (image.ColorChannels, image.HasAlpha)
        {
            case (1, false): PixelMap.Row<IntensityKernel, GrayLayout, GrayLayout>(row, output, ref k); break;
            case (1, true): PixelMap.Row<IntensityKernel, GrayAlphaLayout, GrayLayout>(row, output, ref k); break;
            case (3, false): PixelMap.Row<IntensityKernel, RgbLayout, GrayLayout>(row, output, ref k); break;
            case (3, true): PixelMap.Row<IntensityKernel, RgbAlphaLayout, GrayLayout>(row, output, ref k); break;
            case (4, false): PixelMap.Row<IntensityKernel, CmykLayout, GrayLayout>(row, output, ref k); break;
            default: PixelMap.Row<IntensityKernel, CmykAlphaLayout, GrayLayout>(row, output, ref k); break;
        }
    }

    /// <summary>
    /// The arithmetic follows the C expressions without fused operations: histogram operators count these values in
    /// unit-wide bins, where a last-digit difference moves a pixel to the next bin.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static V Compute(PixelIntensity method, bool encode, bool decode, V r, V g, V b)
    {
        switch (method)
        {
            case PixelIntensity.Average: return (r + g + b) / 3.0;
            case PixelIntensity.Brightness: return ColorFormulas.Max3(r, g, b);
            case PixelIntensity.Lightness: return (ColorFormulas.Min3(r, g, b) + ColorFormulas.Max3(r, g, b)) * 0.5;
            case PixelIntensity.MS: return (r * r + g * g + b * b) / (3.0 * 65535.0);
            case PixelIntensity.RMS: return Vector512.Sqrt(r * r + g * g + b * b) / Math.Sqrt(3.0);
        }
        if (encode) Encode3(ref r, ref g, ref b);
        if (decode) Decode3(ref r, ref g, ref b);
        return method is PixelIntensity.Rec601Luma or PixelIntensity.Rec601Luminance
            ? r * 0.298839 + g * 0.586811 + b * 0.114350 : r * 0.212656 + g * 0.715158 + b * 0.072186;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Encode3(ref V r, ref V g, ref V b) => (r, g, b) = (Encode(r), Encode(g), Encode(b));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Decode3(ref V r, ref V g, ref V b) => (r, g, b) = (Decode(r), Decode(g), Decode(b));
}

/// <summary>Replaces the colour lanes by the pixel intensity.</summary>
internal readonly struct IntensityKernel(PixelIntensity method, bool encode, bool decode) : IPixelKernel
{
    public static bool UsesAlpha => false;

    public static IntensityKernel For(Image image)
    {
        PixelIntensity m = image.Attributes.Intensity;
        bool luminance = m is PixelIntensity.Rec601Luminance or PixelIntensity.Rec709Luminance;
        return new(m, !luminance && image.Colorspace is (Colorspace.RGB or Colorspace.LinearGray),
            luminance && image.Colorspace is (Colorspace.sRGB or Colorspace.Gray));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        => r = g = b = Intensity.Compute(method, encode, decode, r, g, b);
}
