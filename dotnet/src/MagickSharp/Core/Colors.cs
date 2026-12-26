namespace MagickSharp;

/// <summary>Common colours, as the original defines their names. <see cref="ColorParser.Parse"/> knows all the others.</summary>
public static class Colors
{
    public static PixelColor Transparent { get; } = PixelColor.FromBytes(0, 0, 0, 0);
    public static PixelColor Black { get; } = PixelColor.FromBytes(0, 0, 0);
    public static PixelColor White { get; } = PixelColor.FromBytes(255, 255, 255);
    public static PixelColor Red { get; } = PixelColor.FromBytes(255, 0, 0);
    /// <summary>The dark green of CSS; <see cref="Lime"/> is the pure one.</summary>
    public static PixelColor Green { get; } = PixelColor.FromBytes(0, 128, 0);
    public static PixelColor Lime { get; } = PixelColor.FromBytes(0, 255, 0);
    public static PixelColor Blue { get; } = PixelColor.FromBytes(0, 0, 255);
    public static PixelColor Yellow { get; } = PixelColor.FromBytes(255, 255, 0);
    public static PixelColor Cyan { get; } = PixelColor.FromBytes(0, 255, 255);
    public static PixelColor Magenta { get; } = PixelColor.FromBytes(255, 0, 255);
    public static PixelColor Orange { get; } = PixelColor.FromBytes(255, 165, 0);
    public static PixelColor Purple { get; } = PixelColor.FromBytes(128, 0, 128);
}
