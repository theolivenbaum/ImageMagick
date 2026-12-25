namespace MagickSharp.Operators;

/// <summary>How <see cref="Montage"/> arranges and decorates its tiles (MontageInfo).</summary>
public sealed class MontageSettings
{
    /// <summary>Size of a tile and the space around it. Without a size, tiles are packed by the sizes of the images.</summary>
    public string? Geometry { get; set; } = "120x120+4+3>";
    /// <summary>Columns and rows of tiles on a page ("4x3", "4x", "x3"); null for about as many rows as columns.</summary>
    public string? Tile { get; set; }
    /// <summary>Width, height and bevels of an ornamental frame ("15x15+3+3").</summary>
    public string? Frame { get; set; }
    public string? Title { get; set; }
    /// <summary>An image file to tile the background with.</summary>
    public string? Texture { get; set; }
    public bool Shadow { get; set; }
    public int BorderWidth { get; set; }
    /// <summary>Where images smaller than the tile go, unless they have a gravity of their own.</summary>
    public Gravity Gravity { get; set; } = Gravity.Center;
    /// <summary>Background, font, text size and colours.</summary>
    public MagickSettings Drawing { get; set; } = new();

    /// <summary>Whether the "montage" program runs, which reports a texture that cannot be read and goes on.</summary>
    internal bool Older { get; set; }

    /// <summary>-mode concatenate: images side by side without space.</summary>
    public void UseConcatenation()
    {
        (Frame, Shadow, BorderWidth) = (null, false, 0);
        (Gravity, Geometry) = (Gravity.NorthWest, "+0+0");
    }
}
