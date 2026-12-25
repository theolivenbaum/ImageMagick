namespace MagickSharp.Coders;

/// <summary>Hook points for coders, same scheme as BuiltinOperators: implement the partial in Coders/&lt;Name&gt;*.cs.</summary>
internal static partial class BuiltinCoders
{
    internal static void RegisterAll(List<IImageCoder> coders)
    {
        RegisterPnm(coders);
        RegisterPng(coders);
        RegisterBmp(coders);
        RegisterGif(coders);
        RegisterSimple(coders);
        RegisterMiff(coders);
        RegisterJpeg(coders);
        RegisterTiff(coders);
        RegisterWebP(coders);
        RegisterHeif(coders);
        RegisterJxl(coders);
        RegisterJpeg2000(coders);
        RegisterIcon(coders);
        RegisterListings(coders);
        RegisterPseudo(coders);
        RegisterFormats(coders);
        RegisterDocuments(coders);
    }

    static partial void RegisterPnm(List<IImageCoder> coders);
    static partial void RegisterPng(List<IImageCoder> coders);
    static partial void RegisterBmp(List<IImageCoder> coders);
    static partial void RegisterGif(List<IImageCoder> coders);
    static partial void RegisterSimple(List<IImageCoder> coders);
    static partial void RegisterMiff(List<IImageCoder> coders);
    static partial void RegisterJpeg(List<IImageCoder> coders);
    static partial void RegisterTiff(List<IImageCoder> coders);
    static partial void RegisterWebP(List<IImageCoder> coders);
    static partial void RegisterHeif(List<IImageCoder> coders);
    static partial void RegisterJxl(List<IImageCoder> coders);
    static partial void RegisterJpeg2000(List<IImageCoder> coders);
    static partial void RegisterIcon(List<IImageCoder> coders);
    static partial void RegisterPseudo(List<IImageCoder> coders);
    /// <summary>Less common formats, in Coders/Formats.</summary>
    static partial void RegisterFormats(List<IImageCoder> coders);
    /// <summary>PDF and PostScript, in Coders/Documents.</summary>
    static partial void RegisterDocuments(List<IImageCoder> coders);
}
