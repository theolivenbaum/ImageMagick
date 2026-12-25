using MagickSharp;
using MagickSharp.Coders;
using MagickSharp.Pdf;

PdfSupport.Register();
if (args.Length == 0 || args[0] is "-help" or "--help")
{
    Console.WriteLine("Usage: magick-sharp [settings] input... [operators] output");
    Console.WriteLine("       magick-sharp identify [-format text] file...");
    Console.WriteLine("       magick-sharp convert [settings] input... [operators] output");
    Console.WriteLine("       magick-sharp mogrify [-path folder] [-format name] [operators] file...");
    Console.WriteLine("       magick-sharp composite [settings] overlay image [mask] output");
    Console.WriteLine("       magick-sharp compare [-metric name] [-subimage-search] image reconstruction difference");
    Console.WriteLine("       magick-sharp montage [settings] input... output");
    return args.Length == 0 ? 1 : 0;
}
if (args[0] is "-version")
{
    Console.WriteLine($"MagickSharp Q16-HDRI, .NET {Environment.Version}");
    Console.WriteLine($"Formats: {string.Join(' ', ImageFile.SupportedFormats)}");
    return 0;
}
using Stream output = Console.OpenStandardOutput();
return CommandLine.Main(args, output, Console.Error, "magick-sharp");
