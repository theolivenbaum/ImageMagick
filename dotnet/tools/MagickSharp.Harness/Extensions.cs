using System.Runtime.CompilerServices;

namespace MagickSharp.Harness;

internal static class Extensions
{
    /// <summary>Everything that uses the harness has PDF, PostScript and HEIC, too.</summary>
    [ModuleInitializer]
    internal static void Register()
    {
        Pdf.PdfSupport.Register();
        Hevc.HevcSupport.Register();
    }
}
