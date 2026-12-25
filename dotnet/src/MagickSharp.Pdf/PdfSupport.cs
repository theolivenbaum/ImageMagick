using MagickSharp.Coders.Documents;

namespace MagickSharp.Pdf;

/// <summary>Adds reading of PDF, PostScript, EPS and their relatives to MagickSharp.</summary>
public static class PdfSupport
{
    /// <summary>Call once before the first such file is read. Costs next to nothing: the renderer loads with the first file.</summary>
    public static void Register() => DocumentRenderers.Current ??= new XRayRenderer();
}
