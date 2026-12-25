using MagickSharp;
using MagickSharp.Coders;

if (args.Length == 0 || args[0] is "-help" or "--help")
{
    Console.WriteLine("Usage: magick-sharp [settings] input... [operators] output");
    Console.WriteLine("       magick-sharp montage [settings] input... output");
    return args.Length == 0 ? 1 : 0;
}
if (args[0] is "-version")
{
    Console.WriteLine($"MagickSharp Q16-HDRI, .NET {Environment.Version}");
    Console.WriteLine($"Formats: {string.Join(' ', ImageFile.SupportedFormats)}");
    return 0;
}
try
{
    if (args[0] == "montage" && args.Length > 2)
    {
        ImageFile.WriteFile(MontageCommand.Run(args.AsSpan(1, args.Length - 2)), args[^1]);
        return 0;
    }
    CommandLine line = new();
    line.Run(args.AsSpan(0, args.Length - 1));
    if (line.Context.Images.Count == 0) throw new MagickException("no images defined");
    foreach (Image image in line.Context.Images) line.Context.Settings.ApplyTo(image);
    ImageFile.WriteFile(line.Context.Images, args[^1], line.Context.Settings);
    return 0;
}
catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"magick-sharp: {e.Message}");
    return 1;
}
