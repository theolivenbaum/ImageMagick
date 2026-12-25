using System.Runtime.CompilerServices;

namespace MagickSharp.Harness;

internal static class Documents
{
    /// <summary>Everything that uses the harness reads PDF and PostScript, too.</summary>
    [ModuleInitializer]
    internal static void Register() => Pdf.PdfSupport.Register();
}
