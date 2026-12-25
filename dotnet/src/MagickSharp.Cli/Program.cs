using MagickSharp;
using MagickSharp.Pdf;

PdfSupport.Register();
using Stream output = Console.OpenStandardOutput();
return CommandLine.Main(args, output, Console.Error, "magick-sharp");
