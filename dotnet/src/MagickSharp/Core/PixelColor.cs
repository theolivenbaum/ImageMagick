namespace MagickSharp;

/// <summary>A colour in quantum units (the PixelInfo analogue). Gray images use only <see cref="Red"/>.</summary>
public readonly record struct PixelColor(double Red, double Green, double Blue, double Alpha = Quantum.Range,
    double Black = 0, Colorspace Colorspace = Colorspace.sRGB, bool HasAlpha = false)
{
    public static PixelColor FromBytes(byte r, byte g, byte b, byte a = 255)
        => new(r * 257.0, g * 257.0, b * 257.0, a * 257.0, HasAlpha: a != 255);

    /// <summary>Bits per channel of the notation it was given in, which only matters for writing it as text; 0 is unknown.</summary>
    public int Depth { get; init; }

    // The depth does not make a different colour.
    public bool Equals(PixelColor other) => Red == other.Red && Green == other.Green && Blue == other.Blue && Alpha == other.Alpha
        && Black == other.Black && Colorspace == other.Colorspace && HasAlpha == other.HasAlpha;
    public override int GetHashCode() => HashCode.Combine(Red, Green, Blue, Alpha, Black, Colorspace, HasAlpha);

    public bool IsGray => Red == Green && Green == Blue;

    public override string ToString() =>
        $"#{Quantum.ToByte((float)Red):X2}{Quantum.ToByte((float)Green):X2}{Quantum.ToByte((float)Blue):X2}"
        + (HasAlpha ? $"{Quantum.ToByte((float)Alpha):X2}" : "");
}

/// <summary>Integer rectangle: size plus offset (RectangleInfo).</summary>
public record struct Rect(int X, int Y, int Width, int Height);
