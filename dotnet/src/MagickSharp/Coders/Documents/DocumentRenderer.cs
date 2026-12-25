namespace MagickSharp.Coders.Documents;

/// <summary>The box of a PDF page that becomes the image.</summary>
public enum DocumentBox { Media, Crop, Trim }

/// <summary>How the pixels of a page are stored.</summary>
public enum DocumentColors
{
    /// <summary>sRGB with alpha; the paper is transparent.</summary>
    Rgba,
    Cmyk,
    /// <summary>Black and white.</summary>
    Bilevel,
}

/// <summary>What the readers of PDF and PostScript ask of a <see cref="IDocumentRenderer"/>: the options that the original gives to Ghostscript.</summary>
public sealed class DocumentRequest
{
    public required ReadOnlyMemory<byte> Data { get; init; }
    public bool IsPostScript { get; init; }
    /// <summary>Pixels per inch.</summary>
    public double ResolutionX { get; init; } = 72;
    public double ResolutionY { get; init; } = 72;
    /// <summary>Size of every image in pixels, or 0 to take the size of each page. The page stands in the lower left corner.</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Scales each page to fit into <see cref="Width"/> and <see cref="Height"/>, turned when it has the other orientation, and centres it.</summary>
    public bool FitPage { get; init; }
    public DocumentBox Box { get; init; }
    /// <summary>The first page, counted from 0, and how many to render.</summary>
    public int FirstPage { get; init; }
    public int PageCount { get; init; } = int.MaxValue;
    public string? Password { get; init; }
    public DocumentColors Colors { get; init; }
    public bool AntiAlias { get; init; } = true;
    public bool ShowAnnotations { get; init; } = true;
    /// <summary>Draws the annotations that are meant for print, not those for the screen.</summary>
    public bool IsPrinted { get; init; }
    public bool Interpolate { get; init; }
    public bool StopOnError { get; init; }
    /// <summary>PostScript only: the image is the bounding box of an EPS file.</summary>
    public bool CropToBoundingBox { get; init; }
    /// <summary>PostScript only: scales and moves the drawing on the first page, in points before scaling.</summary>
    public double Scale { get; init; } = 1;
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
}

/// <summary>Draws the pages of a document, the part that Ghostscript has in the original.</summary>
public interface IDocumentRenderer
{
    /// <summary>Returns the pages asked for, at least one.</summary>
    /// <exception cref="MagickException">The document cannot be read, or has no such page.</exception>
    List<Image> Render(DocumentRequest request);
}

/// <summary>Where a renderer for PDF and PostScript is plugged in. Without one these formats are only written.</summary>
public static class DocumentRenderers
{
    public static IDocumentRenderer? Current { get; set; }
}
