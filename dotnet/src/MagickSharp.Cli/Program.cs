using MagickSharp;
using MagickSharp.Tool;
using MagickSharp.Pdf;

const string Name = "magick-sharp";
ReadOnlySpan<string> arguments = args;
if (!HevcOption.Apply(ref arguments, Console.Error, Name)) return 1;
PdfSupport.Register();
using Stream output = Console.OpenStandardOutput();
return CommandLine.Main(arguments, output, Console.Error, Name);
