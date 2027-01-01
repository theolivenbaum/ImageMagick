using MagickSharp.Coders;
using MagickSharp.Operators;

namespace MagickSharp;

// The options of the "magick" program: MagickWand/operation.c with its messages.
public sealed partial class CommandLine
{
    /// <summary>Set by -exit, and after a script, which leave out the output file.</summary>
    private bool _exit;

    private bool IsMagick => !_older && _name != "identify";

    /// <summary>What the original runs in place of an older option, which is then the one that messages name.</summary>
    private static readonly Dictionary<string, string> Inner = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-gaussian"] = "-gaussian-blur", ["-median"] = "-statistic", ["-mode"] = "-statistic", ["-noise"] = "-statistic", ["-recolor"] = "-color-matrix",
        ["-average"] = "-evaluate-sequence",
    };

    /// <summary>Operators that say when a colour is unknown, and then do nothing.</summary>
    private static readonly HashSet<string> TakesColors = new(StringComparer.OrdinalIgnoreCase) { "opaque", "transparent", "floodfill", "level-colors", "color-threshold", "sparse-color" };

    /// <summary>Operators whose argument is a kernel or matrix.</summary>
    private static readonly HashSet<string> TakesKernel = new(StringComparer.OrdinalIgnoreCase) { "-convolve", "-color-matrix", "-recolor" };

    /// <summary>Prints the errors collected so far and gives the exception that ends the run.</summary>
    private StopException Stop()
    {
        Report();
        return new();
    }

    /// <summary>One option with its arguments, which <paramref name="i"/> moves over.</summary>
    private void RunOption(string option, ReadOnlySpan<string> tokens, ref int i)
    {
        int count = option == "--" ? 1 : MagickOptions.CountArguments(option);
        if (count < 0) throw new UsageException(Error($"unrecognized option `{option}'").Message);
        string[] args = Take(tokens, ref i, count, option);
        RunOption(option, args);
    }

    internal void RunOption(string option, string[] args)
    {
        MagickSettings settings = _context.Settings;
        List<Image> images = _context.Images;
        if (Removed.Contains(option)) throw Error($"option deprecated, unable to execute `{option}'");
        string name = option[1..].ToLowerInvariant();
        bool plus = option[0] == '+';
        switch (name)
        {
            case "-": images.AddRange(ImageFile.ReadFile(args[0], settings)); return;
            // The last ones concern the whole run and have been dealt with before it.
            case "noop" or "sans" or "sans0" or "sans1" or "sans2" or "bench" or "concurrent" or "duration": return;
            case "exit": _exit = true; return;
            case "version": Print(Listings.Version); return;
            case "list": List(args[0], what => Error($"{what} '-list' '{args[0]}'").Message); return;
        }
        bool isOperator = Aliases.ContainsKey(option) || OperatorTable.Default.TryGet(option, out _);
        if (name is "repage" or "identify" && images.Count == 0 && _errors is not null) throw Error($"no images found for operation `{option}'");
        if (!isOperator)
        {
            if (name == "repage" && images.Count > 1 && MagickOptions.IsInterpreted(option, args))
            {
                foreach (Image image in images)
                {
                    _context.Images = [image];
                    RunOption(option, Interpret(args, image));
                }
                _context.Images = images;
                return;
            }
            if (MagickOptions.IsInterpreted(option, args)) args = Interpret(args, images.Count > 0 ? images[0] : null);
            if (MagickOptions.Check(option, option, args) is { } wrong) throw Error(wrong);
            int nothing = 0;
            if (!ArrangeImages(name, plus, args) && !ListOperators(option, args, ref nothing)) Set(name, plus, option, args);
            return;
        }
        if (_errors is not null && images.Count == 0 && !WorksWithoutImages.Contains(name)) throw Error($"no images found for operation `{option}'");
        if (!MagickOptions.IsInterpreted(option, args))
        {
            Operate(option, args);
            return;
        }
        if (MagickOptions.IsListOperator(option) || images.Count == 0)
        {
            Operate(option, Interpret(args, images.Count > 0 ? images[0] : null));
            return;
        }
        List<Image> result = [];
        try
        {
            foreach (Image image in images)
            {
                _context.Images = [image];
                Operate(option, Interpret(args, image));
                result.AddRange(_context.Images);
            }
        }
        finally { _context.Images = result.Count > 0 || images.Count == 0 ? result : images; }

        string[] Interpret(string[] values, Image? image) => Array.ConvertAll(values, v => PropertyText.Interpret(v, image, settings, images));
    }

    /// <summary>Runs an operator on the images present, with all messages that it leads to.</summary>
    private void Operate(string option, string[] args)
    {
        Session session = _context.Settings.Session;
        List<Image> images = _context.Images;
        string name = option[1..];
        bool replaced = Replaced.TryGetValue(option, out string? now);
        string notice = replaced ? Error($"option has been replaced '{option}', use \"{now}\"").Message : "";
        // The original goes over all images, or finds the same thing wrong for each.
        int repeat = MagickOptions.IsListOperator(option) ? 1 : images.Count;
        if (MagickOptions.Check(option, Inner.GetValueOrDefault(option, option), args) is { } wrong)
        {
            string? before = replaced ? notice : name.Equals("border", StringComparison.OrdinalIgnoreCase) ? $"invalid geometry `{args[0]}'"
                : args[^1].Length == 0 && wrong.StartsWith("invalid list of numbers", StringComparison.Ordinal) ? "memory allocation failed `'" : null;
            wrong = Error(wrong).Message;
            Repeat(before, wrong, before is null ? 1 : repeat);
            throw Stop();
        }
        if (replaced) session.Warn(notice);
        string[] given = args;
        string target = option;
        if (Aliases.TryGetValue(option, out string[]? alias))
        {
            target = alias[0];
            if (alias.Length > 1) args = alias[1..];
        }
        if (!OperatorTable.Default.TryGet(target, out OperatorTable.Entry entry)) throw new UsageException(Error($"unrecognized option `{option}'").Message);
        Remember(target, args);
        try { entry.Run(_context, new OperatorArguments(target, args, _context.Settings)); }
        catch (MagickException e) when (TakesColors.Contains(name) && e.Message.StartsWith("unrecognized color", StringComparison.Ordinal)) { session.Warn(e.Message); }
        catch (MagickException) when (TakesKernel.Contains(option)) { Fail(Error($"invalid argument for option '{Inner.GetValueOrDefault(option, option)}' '{given[0]}'").Message); }
        catch (MagickException e) when (replaced && repeat > 1) { Fail(e.Message); }
        catch (MagickException e) when (name.Equals("decipher", StringComparison.OrdinalIgnoreCase) && e.Message.StartsWith("unable to read blob", StringComparison.Ordinal))
        {
            Repeat(e.Message, Error($"invalid argument for option '{option}' '{given[0]}'").Message, repeat);
            throw Stop();
        }
        catch (FileNotFoundException) when (name.Equals("profile", StringComparison.OrdinalIgnoreCase))
        {
            Repeat($"no decode delegate for this image format `{given[0]}'", $"unable to read blob '{given[0]}': No such file or directory", repeat);
            throw Stop();
        }

        void Fail(string message)
        {
            session.Error(message);
            if (replaced) Repeat(notice, message, repeat - 1);
            throw Stop();
        }

        void Repeat(string? before, string message, int times)
        {
            for (; times > 0; times--)
            {
                if (before is not null) session.Warn(before);
                session.Error(message);
            }
        }
    }

    /// <summary>Keeps the text of a colour that does not exist, with a warning, and takes black instead.</summary>
    private bool IsWrongColor(string option, ReadOnlySpan<string> args)
    {
        string name = option[1..].ToLowerInvariant();
        if (option[0] == '+' || args.Length == 0 || !(_older && name is "highlight-color" or "lowlight-color") && name is not ("background" or "bordercolor" or "mattecolor" or "transparent-color" or "undercolor" or "box")
            || ColorParser.TryParse(args[0], out _)) return false;
        if (name is "background" or "bordercolor" or "mattecolor") SettingParser.Apply(_context.Settings, option, ["black"]);
        _context.Settings.Options[name] = args[0];
        _context.Settings.Session.Warn($"unrecognized color `{args[0]}'");
        return true;
    }

    /// <summary>What the older programs report when a setting makes no sense; they go on without it.</summary>
    private bool IsRejected(string option, ReadOnlySpan<string> args)
    {
        if (IsWrongColor(option, args)) return true;
        if (!_older || args.Length == 0 || option.ToLowerInvariant() is not ("-tile" or "-fill" or "-stroke")) return false;
        MagickSettings settings = _context.Settings;
        try
        {
            if (!option.Equals("-tile", StringComparison.OrdinalIgnoreCase)) SettingParser.Apply(settings.Clone(), option, args);
            else if (_name is "convert" or "mogrify")
                foreach (Image image in ImageFile.ReadFile(args[0], settings)) image.Dispose();
            return false;
        }
        catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException)
        {
            settings.Session.Error(e.Message);
            if (option.Equals("-fill", StringComparison.OrdinalIgnoreCase)) settings.Fill = PixelColor.FromBytes(0, 0, 0);
            return true;
        }
    }

    /// <summary>A setting.</summary>
    private void Set(string name, bool plus, string option, string[] args)
    {
        MagickSettings settings = _context.Settings;
        Session session = settings.Session;
        if (name == "channel" && _errors is not null && _context.Images.Count == 0) throw Error($"no images found for operation `{option}'");
        switch (name)
        {
            case "background" or "bordercolor" or "mattecolor" or "transparent-color" or "undercolor" or "box":
                if (name == "box")
                {
                    session.Warn(Error($"option has been replaced '{option}', use \"-undercolor\"").Message);
                    (name, option) = ("undercolor", option[..1] + "undercolor");
                }
                if (IsWrongColor(option, args)) return;
                break;
            case "affine":
                session.Warn(Error($"option has been replaced '{option}', use \"-draw 'affine ...'\"").Message);
                if (plus) break;
                if (BuiltinOperators.IsAffine(args[0])) break;
                settings.Options[name] = args[0];
                session.Error($"invalid argument for option '{args[0]}' : 'Indeterminate Matrix'");
                return;
            case "monochrome":
                settings.IsMonochrome = !plus;
                return;
            case "features" or "moments":
                session.Warn(Error($"option has been replaced '{option}', use \"-verbose -define identify:{name}=\"").Message);
                return;
            case "define" when plus:
                if (args[0].StartsWith("registry:", StringComparison.OrdinalIgnoreCase)) session.SetValue(args[0][9..], null);
                else if (!settings.Options.Remove(args[0])) throw Error($"no such option '{option}' '{args[0]}'");
                return;
            case "define" when args[0].StartsWith("registry:", StringComparison.OrdinalIgnoreCase):
                int equal = args[0].IndexOf('=');
                session.SetValue(equal < 0 ? args[0][9..] : args[0][9..equal], equal < 0 ? "" : args[0][(equal + 1)..]);
                return;
            case "tile" when !plus:
                // The picture is read here and now.
                foreach (Image image in ImageFile.ReadFile(args[0], settings)) image.Dispose();
                break;
        }
        if (!SettingParser.IsKnown(option)) return;
        try
        {
            SettingParser.Apply(settings, option, args);
            if (name == "channel") SelectChannels();
        }
        catch (MagickException e) when (e.Message.EndsWith('\'') && e.Message.Contains($"'{option}'", StringComparison.Ordinal)) { throw Error(e.Message); }
    }

    /// <summary>Operations on the list of images itself.</summary>
    private bool ArrangeImages(string name, bool plus, string[] args)
    {
        List<Image> images = _context.Images;
        Session session = _context.Settings.Session;
        string option = (plus ? '+' : '-') + name;
        if (name is not ("clone" or "delete" or "duplicate" or "insert" or "swap" or "reverse")) return false;
        if (_errors is not null && images.Count == 0 && name != "clone") throw Error($"no images found for operation `{option}'");
        switch (name)
        {
            case "clone":
                List<Image> from = _stack.Count > 0 ? _stack.Peek() : images;
                if (from.Count == 0) throw Error($"UnableToCloneImage `{option}'");
                List<Image> copies = ImageLists.Clone(from, plus ? "-1" : args[0], session);
                images.AddRange(copies);
                if (copies.Count == 0) throw Error($"no such image `{option}'");
                break;
            case "delete" when !plus && args[0].StartsWith("registry:", StringComparison.OrdinalIgnoreCase): session.SetValue(args[0][9..], null); break;
            case "delete":
                HashSet<int> drop = ImageLists.Select(images.Count, plus ? "-1" : args[0]);
                _context.ReplaceImages(images.Where((_, k) => !drop.Contains(k)).ToList());
                break;
            case "duplicate":
                int comma = plus ? -1 : args[0].IndexOf(',');
                List<Image> added = [];
                for (long n = plus ? 1 : (long)OptionParser.Number(args[0]); n > 0; n--)
                {
                    List<Image> next = ImageLists.Clone(images, comma < 0 ? "-1" : args[0][(comma + 1)..], session);
                    if (next.Count == 0) break;
                    added.AddRange(next);
                }
                images.AddRange(added);
                break;
            case "insert":
                Image last = images[^1];
                images.RemoveAt(images.Count - 1);
                int at = plus ? 0 : OptionParser.Integer(args[0]);
                int place = at == 0 ? 0 : at == images.Count ? at : ImageLists.Find(images.Count, at - 1) + 1;
                bool found = at == 0 || place > 0;
                images.Insert(found ? place : images.Count, last);
                if (!found) throw Error($"no such image '{option}' '{args[0]}'");
                break;
            case "swap":
                double first = -1, second = -2;
                if (!plus)
                {
                    GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
                    if ((flags & GeometryFlags.Rho) == 0) throw Error($"invalid argument for option '{option}' '{args[0]}'");
                    (first, second) = (Math.Truncate(g.Rho), (flags & GeometryFlags.Sigma) != 0 ? Math.Truncate(g.Sigma) : -1);
                }
                int a = ImageLists.Find(images.Count, first), b = ImageLists.Find(images.Count, second);
                if (plus && (a < 0 || b < 0)) throw Error($"TwoOrMoreImagesRequired `{option}'");
                if (a < 0 || b < 0 || a == b) throw Error($"invalid image index '{option}' '{(plus ? "" : args[0])}'");
                (images[a], images[b]) = (images[b], images[a]);
                break;
            case "reverse": images.Reverse(); break;
        }
        return true;
    }
}
