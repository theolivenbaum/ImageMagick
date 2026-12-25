using MagickSharp.Coders;

namespace MagickSharp;

public sealed partial class CommandLine
{
    /// <summary>
    /// The "conjure" program: runs scripts in the Magick Scripting Language (MagickWand/conjure.c). Options that it does not
    /// know become settings with one argument each, for the script to use.
    /// </summary>
    private int Conjure(ReadOnlySpan<string> arguments)
    {
        MagickSettings settings = _context.Settings;
        bool found = false, failed = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            string option = arguments[i];
            if (!IsOption(option))
            {
                found = true;
                settings.Options["filename"] = option;
                try
                {
                    List<Image> images = ImageFile.ReadFile(option, settings);
                    failed |= images.Count == 0;
                    foreach (Image image in images) image.Dispose();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException || e is MagickException and not FatalException)
                {
                    settings.Session.Error(e.Message);
                    failed = true;
                }
                Report(stop: false);
                continue;
            }
            bool on = option[0] == '-';
            string name = option[1..].ToLowerInvariant();
            switch (name)
            {
                case "help": Answer(option, null); break;
                case "version":
                    Answer(option, null);
                    return 0;
                case "concurrent" or "monitor" or "quiet" or "regard-warnings": break;
                case "debug" when on:
                    if (Argument(arguments) is var domain && !OptionNames.IsName("Debug", domain)) throw new MagickException($"unrecognized event type `{domain}'");
                    break;
                case "duration" or "seed" when on:
                    if (Argument(arguments) is var value && Geometry.Parse(value, out _) == GeometryFlags.None) throw new MagickException($"invalid argument for option '{option}': {value}");
                    break;
                case "log" when on:
                    if (++i == arguments.Length) throw new MagickException($"MissingLogFormat `{option}'");
                    break;
                case "debug" or "duration" or "seed" or "log": break;
                case "verbose": settings.Options["verbose"] = on ? "true" : "false"; break;
                default:
                    settings.Options.Remove(name);
                    settings.Options[name] = Argument(arguments);
                    break;
            }

            string Argument(ReadOnlySpan<string> all) => ++i < all.Length ? all[i] : throw new MagickException($"missing required argument `{option}'");
        }
        return !found ? throw new MagickException($"missing an image filename `{arguments[^1]}'") : failed ? 1 : 0;
    }
}
