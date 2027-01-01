using MagickSharp.Coders;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp;

/// <summary>
/// Executes `magick`-style option lists: settings, operators, parentheses and image reads, strictly left to right as
/// ImageMagick 7 does.
/// </summary>
public sealed partial class CommandLine
{
    private readonly PipelineContext _context = new();
    private readonly Stack<List<Image>> _stack = new();
    private readonly Stack<MagickSettings> _settings = new();
    private readonly TextWriter? _errors;
    /// <summary>Operators here that are also settings, so that they may come before any image.</summary>
    private static readonly HashSet<string> WorksWithoutImages = new(StringComparer.OrdinalIgnoreCase) { "colorspace", "depth", "monochrome", "type" };
    private string _name = "magick";
    /// <summary>The program being run.</summary>
    internal string Name => _name;
    /// <summary>Number of the option being processed, from 1.</summary>
    private int _position;

    public CommandLine() { }
    private CommandLine(TextWriter errors) => _errors = errors;

    /// <summary>-respect-parenthesis: parentheses then also bracket settings, as braces always do.</summary>
    private bool BracketsSettings => (_context.Settings.Option("respect-parentheses") ?? _context.Settings.Option("respect-parenthesis")) == "true";

    public PipelineContext Context => _context;

    /// <summary>
    /// Applies options to images already in memory; the result replaces the list. Consumes the inputs: after an exception
    /// they are disposed.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static List<Image> Apply(IEnumerable<Image> images, ReadOnlySpan<string> tokens, MagickSettings? settings = null, CancellationToken cancellationToken = default)
        => Apply(images, tokens, static (line, tokens) => line.Run(tokens), settings, cancellationToken);

    internal static List<Image> Apply<T>(IEnumerable<Image> images, T work, Action<CommandLine, T> run, MagickSettings? settings, CancellationToken cancellationToken) where T : allows ref struct
    {
        CommandLine c = new();
        c._context.Images = [.. images];
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        try
        {
            if (settings is not null)
            {
                c._context.Settings = settings;
                if (settings.ChannelMask != ChannelMask.Default) c.SelectChannels();
            }
            run(c, work);
            c.Synchronize();
            Cancellation.Check();
            return c._context.Images;
        }
        catch
        {
            foreach (Image image in c._stack.SelectMany(static l => l).Concat(c._context.Images)) image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <see cref="Apply"/> on a thread of the pool. Until it is finished, neither the images nor the settings may be used
    /// by anything else.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<List<Image>> ApplyAsync(IEnumerable<Image> images, IEnumerable<string> tokens, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(tokens);
        // Not cancelled by Task.Run(), which would leave the images to nobody.
        Image[] inputs = [.. images];
        string[] options = [.. tokens];
        return await Task.Run(() => Apply(inputs, options, settings, cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The `magick` program: options, then the output, or "magick TOOL ...". Returns the exit code; messages go to
    /// <paramref name="errors"/> after <paramref name="name"/>, worded as the original words them.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static int Main(ReadOnlySpan<string> arguments, Stream output, TextWriter errors, string name = "magick", CancellationToken cancellationToken = default)
    {
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        return FindBenchmark(arguments) is { } benchmark ? RunBenchmark(arguments, benchmark, output, errors, name) : RunOnce(arguments, output, errors, name);
    }

    private static int RunOnce(ReadOnlySpan<string> arguments, Stream output, TextWriter errors, string name)
    {
        MagickSettings settings = new() { Session = new() { CollectsErrors = true, Log = errors.Write }, StandardOutput = output };
        CommandLine c = new(errors) { _name = name };
        c._context.Settings = settings;
        ColorText.TrackNames();
        using IDisposable session = settings.Session.Enter();
        try
        {
            if (arguments.Length > 0 && Programs.TryGetValue(arguments[0], out Tool? tool))
            {
                c._name = arguments[0].ToLowerInvariant();
                if (c.Greet(arguments[1..]) is { } answer) return answer;
                int exit = tool(c, arguments[1..]);
                // -quiet does not help: what it keeps from the screen counts all the same. Only these programs look at the option.
                return exit == 0 && c._warned && RegardsWarnings(arguments[1..^1]) ? c._failure : exit;
            }
            if (arguments.Length < 2) return c.Start(arguments);
            if (arguments.Length == 2 && arguments[0].Equals("-list", StringComparison.OrdinalIgnoreCase))
            {
                string name2 = arguments[1];
                c.List(name2, what => $"{what} '-list' '{name2}' Initializing");
                return 0;
            }
            if (arguments[0].Equals("-script", StringComparison.OrdinalIgnoreCase))
            {
                c._where = "Initializing";
                c.RunScript(arguments[1]);
            }
            else c.Execute(arguments);
            return 0;
        }
        catch (StopException) { return c._failure; }
        catch (DoneException)
        {
            c.Report(stop: false, last: true);
            return 0;
        }
        catch (FatalException e)
        {
            c.Report(stop: false, last: true);
            c.Say(e.Message);
            return 16;
        }
        catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException or OutOfMemoryException or OverflowException)
        {
            c.Report(stop: false, last: true);
            c.Say(e is OutOfMemoryException or OverflowException ? "memory allocation failed" : e.Message);
            return e is UsageException && !c._older ? 11 : c._failure;
        }
        finally { foreach (Image i in c._context.Images) i.Dispose(); }
    }

    private static bool RegardsWarnings(ReadOnlySpan<string> arguments)
    {
        foreach (string argument in arguments) if (argument.Equals("-regard-warnings", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>-list NAME</summary>
    internal void List(string name, Func<string, string> wrong)
    {
        if (Listings.FindList(name) is not { } known) throw new MagickException(wrong("unrecognized list type"));
        Print(Listings.List(known));
        Report();
    }

    /// <summary>Ends a program early, successfully.</summary>
    internal sealed class DoneException() : MagickException("done");

    /// <summary>Options that any of the older programs answers wherever it meets them. Returns false for others.</summary>
    internal bool Answer(string option, string? value)
    {
        switch (option[1..].ToLowerInvariant())
        {
            case "help":
                Print(Listings.Usage(_name));
                throw new DoneException();
            case "version":
                Print(Listings.Version);
                return true;
            case "list" when option[0] == '-' && value is not null:
                List(value, what => $"{what} `{value}'");
                throw new DoneException();
            default: return false;
        }
    }

    /// <summary>What a program does before it looks at its arguments one by one. Returns the exit code, or null to go on.</summary>
    private int? Greet(ReadOnlySpan<string> arguments)
    {
        if (_name == "convert") WriteMessage("WARNING: The convert command is deprecated in IMv7, use \"magick\" instead of \"convert\" or \"magick convert\"\n");
        (int least, bool dashes) = _name switch
        {
            "compare" or "convert" or "montage" or "stream" => (2, true),
            "composite" => (3, true),
            "conjure" or "identify" or "mogrify" => (1, false),
            _ => (0, false),
        };
        if (arguments.Length == 1)
            switch (arguments[0].ToLowerInvariant())
            {
                case "-help": case "--help" when dashes:
                    Print(Listings.Usage(_name));
                    return 0;
                case "-version": case "--version" when _name != "conjure":
                    Print(Listings.Version);
                    return 0;
            }
        if (arguments.Length >= least) return null;
        if (arguments.Length == 2 && arguments[0].Equals("-list", StringComparison.OrdinalIgnoreCase) && _name != "stream") return null;
        Say("missing required argument ");
        Print(Listings.Usage(_name));
        return _name == "compare" ? 2 : 1;
    }

    /// <summary>The programs that need a display, which is never there.</summary>
    private int Display(ReadOnlySpan<string> arguments)
    {
        string display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
        for (int i = 0; i < arguments.Length; i++)
            if (arguments[i].Equals("-display", StringComparison.OrdinalIgnoreCase) && i + 1 < arguments.Length) display = arguments[++i];
            else if (arguments[i].Equals("-help", StringComparison.OrdinalIgnoreCase)) Answer("-help", null);
        throw new MagickException($"unable to open X server `{display}'");
    }

    /// <summary>A program of the original that is run as "magick NAME ...". Returns the exit code.</summary>
    private delegate int Tool(CommandLine line, ReadOnlySpan<string> arguments);

    private static readonly Dictionary<string, Tool> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["identify"] = static (c, a) => c.Identify(a),
        ["convert"] = static (c, a) => c.Older(a, Tools.Convert),
        ["mogrify"] = static (c, a) => c.Older(a, Tools.Mogrify),
        ["composite"] = static (c, a) => c.Older(a, Tools.Composite),
        ["compare"] = static (c, a) => c.Older(a, Tools.Compare, failure: 2),
        ["montage"] = static (c, a) => c.Montage(a),
        ["conjure"] = static (c, a) => c.Conjure(a),
        ["stream"] = static (c, a) => c.Older(a, StreamCommand.Run),
        ["animate"] = static (c, a) => c.Display(a),
        ["display"] = static (c, a) => c.Display(a),
        ["import"] = static (c, a) => c.Display(a),
    };

    private int Older(ReadOnlySpan<string> arguments, Tool tool, int failure = 1)
    {
        (_older, _failure) = (true, failure);
        _context.Settings.Session.IsOlder = true;
        return tool(this, arguments);
    }

    /// <summary>Running one of the programs that know nothing of replaced or removed options.</summary>
    private bool _older;

    /// <summary>A line that behaves as within the older programs.</summary>
    internal static CommandLine Older(string name) => new() { _older = true, _name = name };
    /// <summary>The exit code after an error.</summary>
    private int _failure = 1;
    /// <summary>Whether there was any message.</summary>
    private bool _warned;

    internal void WriteMessage(string text) => _errors?.Write(text);

    /// <summary>Placeholders for options that need no further attention but still have 0, 1 or 2 arguments.</summary>
    internal static readonly List<string> Skip = ["-sans0", "-sans", "-sans2"];

    /// <summary>For the older programs: whether the plus form is an operator that does the same as the minus form.</summary>
    internal static bool SignMeansNothing(string option)
    {
        string minus = "-" + option[1..];
        return !SettingParser.IsKnown(option) && !Aliases.ContainsKey(option) && !OlderAliases.ContainsKey(option) && (Aliases.ContainsKey(minus) || OlderAliases.ContainsKey(minus) || OperatorTable.Default.TryGet(minus, out _))
            && (Removed.Contains(option) || !OperatorTable.Default.TryGet(option, out _));
    }

    /// <summary>Arguments that an option takes, or -1 for one that does not exist.</summary>
    internal static int CountArguments(string option)
    {
        if (Skip.IndexOf(option) is >= 0 and int skipped) return skipped;
        if (Aliases.TryGetValue(option, out string[]? alias) || OlderAliases.TryGetValue(option, out alias)) return CountArguments(alias[0]) - alias.Length + 1;
        if (option.ToLowerInvariant() is "+repage") return 0;
        if (option.ToLowerInvariant() is "-write" or "+write" or "-clone" or "-delete" or "-duplicate" or "-insert" or "-swap" or "-print" or "-read" or "-repage") return 1;
        if (option.Equals("-set", StringComparison.OrdinalIgnoreCase)) return 2;
        if (option.ToLowerInvariant() is "+set") return 1;
        if (option.ToLowerInvariant() is "+clone" or "+delete" or "+duplicate" or "+insert" or "+swap" or "-identify" or "+identify" or "-reverse" or "+reverse") return 0;
        return OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry) ? entry.ArgumentCount
            : SettingParser.IsKnown(option) || OperatorTable.Default.TryGet("-" + option[1..], out _) ? SettingParser.CountArguments(option)
            : option.ToLowerInvariant() is "-concurrent" or "-monitor" or "-noop" or "-synchronize" or "-taint" or "-help" ? 0
            : option.ToLowerInvariant() is "-bench" or "-duration" or "-path" or "-blend" or "-displace" or "-dissolve" or "-watermark" or "-stegano" or "-stereo"
                or "-dissimilarity-threshold" or "-similarity-threshold" or "-storage-type" or "-map" ? 1
            : option.ToLowerInvariant() is "+path" or "+blend" or "+displace" or "+dissolve" or "+watermark" or "+stegano" or "+stereo"
                or "+dissimilarity-threshold" or "+similarity-threshold" or "-subimage-search" or "+subimage-search" ? 0 : -1;
    }

    /// <summary>MogrifyImageInfo(): applies the settings among the options, except those that the original leaves for the images.</summary>
    internal void ApplySettings(List<string> options)
    {
        for (int i = 0; i < options.Count;)
        {
            string option = options[i++], name = option.Length > 1 ? option[1..].ToLowerInvariant() : "";
            if (!IsOption(option)) continue;
            int count = Math.Max(CountArguments(option), 0);
            if (i + count > options.Count) break;
            string[] values = [.. options.Skip(i).Take(count)];
            i += count;
            if (WorksWithoutImages.Contains(name) && OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry))
            {
                Remember(option, values);
                entry.Run(new() { Settings = _context.Settings }, new(option, values, _context.Settings));
            }
            else if (name != "channel" && SettingParser.IsKnown(option) && !IsWrongColor(option, values))
            {
                try { SettingParser.Apply(_context.Settings, option, values); }
                catch (MagickException) when (name is "fill" or "stroke") { } // Reported once there is an image to use it.
            }
        }
    }

    /// <summary>Operators that are settings for the files read later as well.</summary>
    private void Remember(string option, string[] args)
    {
        if (option is "-monochrome") _context.Settings.IsMonochrome = true;
        else if (option is "-colorspace") _context.Settings.InputColorspace = OptionParser.Enum<Colorspace>(args[0]);
    }

    private int Montage(ReadOnlySpan<string> arguments)
    {
        List<Image> pages = MontageCommand.Run(arguments[..^1], _context.Settings, this, arguments[^1]);
        try { ImageFile.WriteFile(pages, arguments[^1], _context.Settings); }
        finally { foreach (Image page in pages) page.Dispose(); }
        Report();
        return 0;
    }

    /// <summary>The "magick" program with nothing to do but, at most, to describe itself.</summary>
    private int Start(ReadOnlySpan<string> arguments)
    {
        string option = arguments.Length > 0 ? arguments[0] : "";
        switch (option.ToLowerInvariant())
        {
            case "-version" or "--version": Print(Listings.Version); return 0;
            case "-usage": Print(Listings.Usage("usage")); return 0;
            case "-help" or "--help": Print(Listings.Usage("magick")); return 0;
        }
        Say($"invalid argument for option {option}");
        Print(Listings.Usage("magick"));
        return 1;
    }

    private void Execute(ReadOnlySpan<string> arguments)
    {
        string target = arguments[^1];
        _last = target;
        Run(arguments[..^1]);
        _position = arguments.Length;
        if (_exit) return;
        if (_stack.Count > 0) throw Error("unbalanced parenthesis `(end of cli)'");
        if (_settings.Count > 0) throw Error("unbalanced braces `(end of cli)'");
        if (target.Equals("-exit", StringComparison.OrdinalIgnoreCase)) return;
        if (IsOption(target)) throw Error($"missing output filename `{target}'");
        Synchronize();
        Write(target);
        Report();
    }

    /// <summary>An error about the option at hand, which the original locates by its number.</summary>
    private MagickException Error(string message) => new(_where is null ? $"{message} at CLI arg {_position}" : $"{message} {_where}");

    private void Say(string message) => _errors?.WriteLine($"{_name}: {message}.");

    /// <summary>Prints the messages of the last option (CLICatchException()) and stops after an error.</summary>
    internal void Report(bool stop = true, bool last = false)
    {
        // The older programs print everything at the end.
        if (_errors is null || _older && !last) return;
        Session session = _context.Settings.Session;
        bool quiet = _context.Settings.Option("quiet") == "true", failed = session.HasError;
        foreach ((bool error, string message) in session.Drain())
        {
            _warned = true;
            if (error || !quiet) Say(message);
        }
        if (failed && stop) throw new StopException();
    }

    /// <summary>Ends the program after errors that have been printed.</summary>
    private sealed class StopException() : MagickException("stopped");

    /// <summary>Reads each file and describes its images, by -format or one line each. Stops at a file that fails.</summary>
    private int Identify(ReadOnlySpan<string> arguments)
    {
        if (arguments.Length == 0) throw new MagickException("missing required argument ");
        _context.Settings.Session.IsOlder = true;
        List<string> operators = [];
        Dictionary<string, string> own = [];
        // Without operators only the header counts, and a region after the file name means nothing.
        bool failed = false, ping = true;
        for (int i = 0; i < arguments.Length;)
        {
            string t = arguments[i++];
            if (t == "--" && i < arguments.Length) t = arguments[i++];
            else if (IsOption(t))
            {
                if (t[1..].Equals("help", StringComparison.OrdinalIgnoreCase) || t.Equals("-list", StringComparison.OrdinalIgnoreCase) && i < arguments.Length)
                    Answer(t, i < arguments.Length ? arguments[i] : null);
                if (t is "-ping") ping = true;
                else if (Operates(t) || t[1..].ToLowerInvariant() is "verbose" or "ping" or "format" or "channel" or "depth" or "moments" or "unique" or "features") ping = false;
                // For the last of several images that an operator makes of one.
                if (t is "-verbose" or "-channel" or "+channel") operators.AddRange(t is "-channel" && i < arguments.Length ? [t, arguments[i]] : [t]);
                // Here these belong to the images, which keep whatever follows as the value.
                if (t[0] == '-' && t[1..].ToLowerInvariant() is "moments" or "unique" or "features")
                {
                    string name = t[1..].ToLowerInvariant();
                    ToolOptions.Check("identify", t, arguments[i..], _context.Settings);
                    own[name == "unique" ? "identify:unique-colors" : "identify:" + name] = name == "unique" ? "true" : i < arguments.Length ? arguments[i] : "";
                    own["verbose"] = "true";
                    if (name == "features") i++;
                    continue;
                }
                if (t is "+verbose") own["verbose"] = "false";
                int count = ToolOptions.Check("identify", t, arguments[i..], _context.Settings);
                ReadOnlySpan<string> values = arguments.Slice(i, count);
                i += count;
                if (Operates(t) || t[1..].ToLowerInvariant() is "matte" or "set" or "mask" or "clip-mask")
                {
                    if (t[0] == '-' || !SignMeansNothing(t))
                    {
                        operators.Add(t);
                        operators.AddRange(values);
                    }
                    continue;
                }
                if (SettingParser.IsKnown(t)) Set(t, values);
                Report();
                continue;
            }
            List<Image> images = [];
            string file = t, region = ping ? new PathParts(t).Modifier : "";
            if (Geometry.Parse(region, out _) == 0) region = "";
            if (region.Length > 0) file = t[..^(region.Length + 2)];
            try
            {
                images = ImageFile.ReadFile(file, Quietly(ping));
                foreach (Image image in images)
                {
                    image.Attributes.SourceName = t;
                    // The PNG reader takes the type of colour images from the pixels.
                    if (ping && image.Attributes is { FormatName: "PNG", Type: ImageType.TrueColor or ImageType.TrueColorAlpha or ImageType.Palette or ImageType.PaletteAlpha }) image.Attributes.Type = ImageType.Undefined;
                }
            }
            catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException)
            {
                _context.Settings.Session.Error(e.Message);
            }
            failed |= _context.Settings.Session.HasError;
            Report(stop: false);
            // The original describes nothing more after an error, but still reads the other files.
            if (failed)
            {
                foreach (Image image in images) image.Dispose();
                continue;
            }
            _context.Images = images;
            foreach (Image image in images)
                foreach ((string key, string value) in own) image.Attributes.SetArtifact(key, value);
            // The operators are those of the older programs; what they complain about does not keep the description back.
            _older = true;
            try { RunEach(operators.ToArray()); }
            finally { _older = false; }
            images = _context.Images;
            int number = 0;
            foreach (Image image in images)
            {
                _context.Settings.ApplyTo(image);
                if (image.Attributes.Scene == 0) image.Attributes.Scene = number++;
                Print(Describe(image, images));
            }
            _context.Images = [];
            foreach (Image image in images) image.Dispose();
            Report();
        }
        return failed ? 1 : 0;
    }

    /// <summary>The settings without -verbose, which here is only about the description.</summary>
    private MagickSettings Quietly(bool ping)
    {
        MagickSettings settings = _context.Settings.Clone();
        settings.Options.Remove("verbose");
        settings.IsPing = ping;
        return settings;
    }

    private static bool Operates(string option) => OperatorTable.Default.TryGet(option, out _);

    private string Describe(Image image, IReadOnlyList<Image> list)
        => _context.Settings.Option("format") is { } format ? PropertyText.Interpret(format, image, _context.Settings, list)
            : ImageFile.Identify(image, list, _context.Settings);

    private void Print(string text) => _context.Settings.StandardOutput.Write(System.Text.Encoding.UTF8.GetBytes(text));

    private void Write(string target)
    {
        if (_context.Images.Count > 0) ImageFile.WriteFile(_context.Images, target, _context.Settings);
        else if (!target.Equals("null:", StringComparison.OrdinalIgnoreCase)) throw Error($"no images for write '-write' '{target}'");
    }

    /// <summary>
    /// SyncImagesSettings(): every option first applies the settings to the images present. That is when -page reaches
    /// them, once.
    /// </summary>
    internal void Synchronize()
    {
        foreach (Image image in _context.Images) _context.Settings.ApplyTo(image);
        if (_context.Images.Count > 0) _context.Settings.PendingPage = null;
    }

    /// <summary>
    /// The older programs apply the settings to the images present only before an operator, and at the end: these operators do
    /// without, and these settings do it as well.
    /// </summary>
    private static readonly HashSet<string> Unsynchronized = new(StringComparer.OrdinalIgnoreCase)
        { "delete", "features", "gaussian", "gaussian-blur", "insert", "level-colors", "matte", "moments", "raise", "repage", "reverse", "set", "swap", "unique" };
    private static readonly HashSet<string> SynchronizedSettings = new(StringComparer.OrdinalIgnoreCase)
        { "channel", "compose", "depth", "geometry", "preview", "render", "type" };

    private string? _usedPage;

    /// <summary>
    /// MogrifyImage() and MogrifyImageList() on their own copy of the settings: -page holds for every operator on single images,
    /// but for the first one on the list only. What comes after them starts with it again.
    /// </summary>
    private void SynchronizeOlder(string option)
    {
        MagickSettings settings = _context.Settings;
        if (_context.Images.Count == 0 || (SettingParser.IsKnown(option) ? SynchronizedSettings : Unsynchronized).Contains(option[1..]) != SettingParser.IsKnown(option)) return;
        foreach (Image image in _context.Images) settings.ApplyTo(image);
        if (!ToolLine.ListOperators.Contains(option[1..])) return;
        _usedPage = settings.PendingPage ?? _usedPage;
        settings.PendingPage = null;
    }

    /// <summary>AppendImageStack(): adds images that were read or copied, with the settings in force.</summary>
    internal void Append(List<Image> images)
    {
        _context.Images.AddRange(images);
        if (!_older || images.Count == 0) return;
        foreach (Image image in images) _context.Settings.ApplyTo(image);
        _context.Settings.PendingPage = null;
    }

    /// <summary>Older options that still work, and what the original suggests instead.</summary>
    private static readonly Dictionary<string, string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-contrast"] = "-level", ["+contrast"] = "+level", ["-gaussian"] = "-gaussian-blur", ["-map"] = "-remap", ["+map"] = "+remap",
        ["-matte"] = "-alpha Set", ["+matte"] = "-alpha Off", ["-median"] = "-statistic Median", ["-mode"] = "-statistic Mode",
        ["-noise"] = "-statistic NonPeak", ["-recolor"] = "-color-matrix", ["-average"] = "-evaluate-sequence Mean",
        ["-deconstruct"] = "-layers CompareAny", ["-features"] = "-verbose -define identify:features=",
        ["-moments"] = "-verbose -define identify:moments=", ["-transform"] = "+distort AffineProjection",
        ["+features"] = "-verbose -define identify:features=", ["+moments"] = "-verbose -define identify:moments=",
    };

    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-gaussian"] = ["-gaussian-blur"], ["-map"] = ["-remap"], ["+map"] = ["+remap"], ["-matte"] = ["-alpha", "Set"], ["+matte"] = ["-alpha", "Deactivate"],
        ["-average"] = ["-evaluate-sequence", "Mean"],
    };

    /// <summary>What still works in the older programs only.</summary>
    private static readonly Dictionary<string, string[]> OlderAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-mask"] = ["-write-mask"], ["+mask"] = ["+write-mask"], ["-maximum"] = ["-evaluate-sequence", "Max"], ["-minimum"] = ["-evaluate-sequence", "Min"],
    };

    /// <summary>Options that the original still knows, but no longer does anything for (DeprecateOptionFlag).</summary>
    private static readonly HashSet<string> Removed = new(StringComparer.OrdinalIgnoreCase)
    {
        "-affinity", "-mask", "-maximum", "-minimum", "+adaptive-blur", "+adaptive-resize", "+adaptive-sharpen", "+affinity",
        "+alpha", "+annotate", "+auto-gamma", "+auto-level", "+auto-orient", "+auto-threshold", "+average", "+bench",
        "+bilateral-blur", "+black-threshold", "+blur", "+border", "+brightness-contrast", "+canny", "+cdl", "+charcoal",
        "+chop", "+clahe", "+clamp", "+clut", "+coalesce", "+color-matrix", "+color-threshold", "+colorize", "+colors",
        "+compare", "+complex", "+composite", "+concurrent", "+connected-components", "+contrast-stretch", "+convolve",
        "+copy", "+crop", "+cycle", "+decipher", "+deconstruct", "+despeckle", "+draw", "+edge", "+emboss", "+encipher",
        "+enhance", "+equalize", "+evaluate", "+evaluate-sequence", "+extent", "+family", "+flatten", "+flip", "+flop",
        "+frame", "+function", "+gaussian", "+gaussian-blur", "+guided-filter", "+hald-clut", "+hough-lines", "+identify",
        "+implode", "+interpolative-resize", "+kuwahara", "+lat", "+layers", "+limit", "+linear-stretch", "+liquid-rescale",
        "+list", "+local-contrast", "+log", "+magnify", "+mask", "+maximum", "+mean-shift", "+median", "+metric", "+minimum",
        "+modulate", "+morph", "+morphology", "+mosaic", "+motion-blur", "+normalize", "+ordered-dither", "+paint", "+poly",
        "+posterize", "+preview", "+print", "+process", "+random-threshold", "+range-threshold", "+recolor", "+resample",
        "+reshape", "+resize", "+reverse", "+roll", "+rotate", "+sample", "+scale", "+segment", "+selective-blur", "+separate",
        "+sepia-tone", "+shade", "+shadow", "+sharpen", "+shave", "+shear", "+shuffle", "+sketch", "+solarize", "+sort-pixels",
        "+sparse-color", "+splice", "+spread", "+statistic", "+stereo", "+stretch", "+strip", "+swirl", "+thumbnail",
        "+transform", "+transpose", "+transverse", "+treedepth", "+trim", "+unique-colors", "+unsharp", "+version",
        "+vignette", "+wave", "+wavelet-denoise", "+weight", "+white-balance", "+white-threshold",
    };

    internal static bool IsOption(string token) => token.Length >= 2 && token[0] is '-' or '+' && token.Length >= 2 && char.IsAsciiLetter(token[1]);

    private int Set(string option, ReadOnlySpan<string> rest)
    {
        if (SettingParser.CountArguments(option) > rest.Length && SettingParser.IsKnown(option)) throw Missing(option);
        if (IsRejected(option, rest)) return 1;
        int count = SettingParser.Apply(_context.Settings, option, rest);
        if (option.Equals("-channel", StringComparison.OrdinalIgnoreCase) || option.Equals("+channel", StringComparison.OrdinalIgnoreCase)) SelectChannels();
        // The older programs have checked the option; what does nothing here is skipped.
        return count >= 0 ? count : _older ? Math.Max(MagickOptions.CountArguments(option), 0) : throw new UsageException(Error($"unrecognized option `{option}'").Message);
    }

    /// <summary>Colours of an operator of the older programs: one that does not exist is black, with a warning.</summary>
    private string WithoutWrongColors(string colors, bool several)
    {
        System.Text.StringBuilder result = new();
        for (int i = 0, depth = 0, start = 0; i <= colors.Length; i++)
        {
            char c = i < colors.Length ? colors[i] : ',';
            if (c == '(') depth++;
            else if (c == ')') depth--;
            if ((!several || c is not (',' or ' ' or '-') || depth > 0) && i < colors.Length) continue;
            string color = colors[start..i];
            // In a list, what does not look like a colour stands for the default.
            bool wrong = color.Length > 0 && (!several || char.IsAsciiLetter(color[0]) || color[0] == '#') && !ColorParser.TryParse(color, out _, out _);
            if (wrong) _context.Settings.Session.Warn($"unrecognized color `{color}'");
            result.Append(wrong ? "black" : color);
            if (i < colors.Length) result.Append(c);
            start = i + 1;
        }
        return result.ToString();
    }

    /// <summary>
    /// SetPixelChannelMask() for the images present. The mask belongs to them: those read later have none, and an operator that
    /// makes an image of another kind, such as -separate, resets it.
    /// </summary>
    private void SelectChannels()
    {
        foreach (Image image in _context.Images) image.Attributes.ChannelMask = _context.Settings.ChannelMask;
    }

    internal void SelectChannels(ChannelMask mask)
    {
        _context.Settings.ChannelMask = mask;
        SelectChannels();
    }

    /// <summary>Works on a list of its own, which then goes behind the present one. The settings are as before afterwards.</summary>
    internal void Group(Action<CommandLine> work)
    {
        MagickSettings settings = _context.Settings;
        _stack.Push(_context.Images);
        _context.Images = [];
        _context.Settings = settings.Clone();
        work(this);
        List<Image> outer = _stack.Pop();
        outer.AddRange(_context.Images);
        _context.Images = outer;
        _context.Settings = settings;
    }

    /// <summary>Goes on with a copy, so that the settings of the caller are in force again, and his own, at the end.</summary>
    private void PushSettings()
    {
        _settings.Push(_context.Settings);
        _context.Settings = _context.Settings.Clone();
    }

    private UsageException Missing(string option) => new(Error($"MissingArgument `{option}'").Message);

    /// <summary>Set while the operators on lists of images run apart: the others have had their turn and now only count as settings.</summary>
    private bool _listsOnly;

    /// <summary>Whether -fill was given since the older programs began with the operators at hand, which know no earlier one.</summary>
    private bool _hasFill;

    /// <summary>The background of the image as it was before these operators and their settings, which then takes the place of -fill.</summary>
    private PixelColor? _backdrop;

    /// <summary>The operators on lists among those that wait (MogrifyImageList()).</summary>
    internal void RunLists(ReadOnlySpan<string> tokens)
    {
        _listsOnly = true;
        try { Run(tokens); }
        finally { _listsOnly = false; }
    }

    /// <summary>
    /// The operators on single images among those that wait (MogrifyImages()). All of them work on one image before the next
    /// has its turn. Where an operator makes several images of one, those after it see only the last of these.
    /// </summary>
    internal void RunEach(ReadOnlySpan<string> tokens)
    {
        _hasFill = false;
        if (FindSplit(tokens) is var first && (first == 0 || first == tokens.Length) && !PaintsWithFill(tokens))
        {
            Run(tokens);
            return;
        }
        MagickSettings settings = _context.Settings;
        List<Image> images = _context.Images, done = [];
        int next = 0;
        try
        {
            while (next < images.Count)
            {
                _context.Settings = settings.Clone();
                _context.Images = [images[next++]];
                _hasFill = false;
                _backdrop = _context.Images[0].Attributes.Background;
                ReadOnlySpan<string> rest = tokens;
                for (int end; rest.Length > 0 && _context.Images.Count > 0; rest = rest[end..])
                {
                    end = FindSplit(rest) is > 0 and var split ? split : rest.Length;
                    done.AddRange(_context.Images[..^1]);
                    _context.Images = [_context.Images[^1]];
                    Run(rest[..end]);
                }
                done.AddRange(_context.Images);
                _context.Images = [];
            }
        }
        finally
        {
            done.AddRange(_context.Images);
            done.AddRange(images[next..]);
            _context.Images = done;
            _backdrop = null;
        }
    }

    private static bool UsesFill(string option) => option is "-tint" or "-colorize" or "-opaque" or "+opaque";

    private static bool PaintsWithFill(ReadOnlySpan<string> tokens)
    {
        foreach (string token in tokens) if (UsesFill(token)) return true;
        return false;
    }

    /// <summary>The end of the first operator that makes several images of one, or 0 without any.</summary>
    private static int FindSplit(ReadOnlySpan<string> tokens)
    {
        for (int i = 0; i < tokens.Length;)
        {
            string option = tokens[i++];
            if (IsOption(option)) i += Math.Max(CountArguments(option), 0);
            if (option.Equals("-crop", StringComparison.OrdinalIgnoreCase) || option.Equals("-separate", StringComparison.OrdinalIgnoreCase)) return Math.Min(i, tokens.Length);
        }
        return 0;
    }

    public void Run(ReadOnlySpan<string> tokens)
    {
        int open = _stack.Count;
        for (int i = 0; i < tokens.Length; Report())
        {
            Cancellation.Check();
            string t = tokens[i++];
            _position = i;
            if (!_older) Synchronize();
            else if (IsOption(t)) SynchronizeOlder(t);
            switch (t)
            {
                case "(":
                    if (_stack.Count >= 512) throw Error("parenthesis nested too deeply `('");
                    _stack.Push(_context.Images);
                    _context.Images = [];
                    if (BracketsSettings) PushSettings();
                    continue;
                case ")":
                    if (_stack.Count == 0) throw Error("unbalanced parenthesis `)'");
                    List<Image> outer = _stack.Pop();
                    outer.AddRange(_context.Images);
                    _context.Images = outer;
                    if (BracketsSettings && _settings.Count > 0) _context.Settings = _settings.Pop();
                    continue;
                case "{":
                    if (_settings.Count >= 512) throw Error("CurlyBracesNestedTooDeeply `{'");
                    PushSettings();
                    continue;
                case "}":
                    if (_settings.Count == 0) throw Error("UnbalancedCurlyBraces `}'");
                    _context.Settings = _settings.Pop();
                    continue;
            }
            if (IsMagick && (t == "--" || IsOption(t)))
            {
                if (_where is null && t.Equals("-script", StringComparison.OrdinalIgnoreCase)) RunScript(i < tokens.Length ? tokens[i] : _last);
                else RunOption(t, tokens, ref i);
                if (_exit) return;
                continue;
            }
            if (!IsOption(t))
            {
                Append(ImageFile.ReadFile(t, _context.Settings));
                continue;
            }
            if (_older && t.Equals("-verbose", StringComparison.OrdinalIgnoreCase))
                foreach (Image image in _context.Images) image.Attributes.SetArtifact("verbose", "true");
            string[]? given = null;
            if (_older && OlderAliases.TryGetValue(t, out string[]? other)) (t, given) = (other[0], other.Length > 1 ? other[1..] : null);
            if (_older && Removed.Contains(t)) { i += Math.Max(CountArguments(t), 0); continue; }
            if (!_older && i < tokens.Length && OptionNames.CheckNumber(t, tokens[i]) is { } problem) throw new MagickException(problem);
            if (Aliases.TryGetValue(t, out string[]? alias)) (t, given) = (alias[0], alias.Length > 1 ? alias[1..] : null);
            if (OperatorTable.Default.TryGet(t, out OperatorTable.Entry entry) && !(_listsOnly && SettingParser.IsKnown(t)))
            {
                string[] args = given ?? Take(tokens, ref i, entry.ArgumentCount, t);
                Remember(t, args);
                if (_errors is not null && _context.Images.Count == 0 && !WorksWithoutImages.Contains(t[1..])) throw Error($"no images found for operation `{t}'");
                // The older programs forget the type that an image was read with.
                if (_older && t == "-type") foreach (Image image in _context.Images) image.Attributes.Type = ImageType.Undefined;
                if (t is "-distort" or "+distort" or "-function" or "-sparse-color" && args.Any(static a => a.Contains('%')) || t is "-region" && args[0].Contains("%[")) RunInterpreted(entry, t, args);
                else if (_older && t == "-gamma") OperatorTable.RunAs("-gamma-map", _context, image => Enhancement.GammaMap(image, OptionParser.Number(args[0])));
                else if (!_older) entry.Run(_context, new OperatorArguments(t, args, _context.Settings));
                else
                {
                    // These go on with the image as it was.
                    try
                    {
                        string[] filled = FillIn(t, args);
                        if (TakesColors.Contains(t[1..])) filled = Array.ConvertAll(filled, c => WithoutWrongColors(c, several: t[1..] is "level-colors" or "color-threshold"));
                        entry.Run(_context, new OperatorArguments(t, filled, OlderFill(t)));
                    }
                    catch (MagickException e) { _context.Settings.Session.Error(e.Message); }
                    catch (IOException e) when (t is "-profile") { _context.Settings.Session.Error($"unable to read blob '{args[0]}': {ImageFile.Reason(args[0], e)}"); }
                }
                continue;
            }
            if (_older && t.Equals("-insert", StringComparison.OrdinalIgnoreCase))
            {
                InsertLast(Take(tokens, ref i, 1, t)[0]);
                continue;
            }
            if (ListOperators(t, tokens, ref i)) continue;
            if (_older && t[1..].Equals("fill", StringComparison.OrdinalIgnoreCase)) _hasFill = true;
            try { i += Set(t, tokens[i..]); }
            catch (MagickException e) when (!_older && e.Message.EndsWith('\'') && e.Message.Contains($"'{t}'")) { throw Error(e.Message); }
        }
        _context.Settings.PendingPage ??= _usedPage;
        _usedPage = null;
        if (_stack.Count != open && tokens.Length > 0 && _errors is null) throw new MagickException("unbalanced parenthesis");
    }

    /// <summary>Second numbers that the older programs take for granted, in place of 1.</summary>
    private static string[] FillIn(string option, string[] args)
    {
        if (option is not ("-lat" or "-shade" or "-mean-shift") || (Geometry.Parse(args[0], out GeometryInfo g) & GeometryFlags.Sigma) != 0) return args;
        string second = option switch { "-lat" => "0", "-shade" => "1", _ => CFormat.G(g.Rho) };
        int end = args[0].AsSpan().IndexOfAny("+%");
        return [end < 0 ? $"{args[0]}x{second}" : $"{args[0][..end]}x{second}{args[0][end..]}"];
    }

    /// <summary>The older programs paint with the background colour of the image as long as there is no -fill among the options at hand.</summary>
    private MagickSettings OlderFill(string option)
    {
        MagickSettings settings = _context.Settings;
        if (_hasFill && settings.Fill is not null || !UsesFill(option)) return settings;
        settings = settings.Clone();
        if (_backdrop is not null || _context.Images.Count > 0) settings.Fill = _backdrop ?? _context.Images[0].Attributes.Background;
        return settings;
    }

    /// <summary>-insert as MogrifyImageList() does it: a place that does not exist costs the image.</summary>
    private void InsertLast(string place)
    {
        List<Image> images = _context.Images;
        int at = OptionParser.Integer(place);
        Image last = images[^1];
        images.RemoveAt(images.Count - 1);
        int before = at == 0 || at == images.Count ? at : ImageLists.Find(images.Count, at - 1) + 1;
        if (before == 0 && at != 0) _context.Settings.Session.Error($"no such image `{place}'");
        else images.Insert(before, last);
    }

    /// <summary>For operators whose arguments may hold percent escapes, which can differ from image to image.</summary>
    private void RunInterpreted(OperatorTable.Entry entry, string option, string[] args)
    {
        List<Image> images = _context.Images, result = [];
        foreach (Image image in images)
        {
            PipelineContext one = new() { Images = [image], Settings = _context.Settings };
            entry.Run(one, new OperatorArguments(option, Array.ConvertAll(args, a => PropertyText.Interpret(a, image, one.Settings, images)), one.Settings));
            result.AddRange(one.Images);
        }
        _context.Images = result;
    }

    /// <summary>-set and +set (a null value).</summary>
    /// <summary>Options that SyncImageSettings() applies to the images whichever way they were set.</summary>
    private static readonly HashSet<string> Synchronized = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "black-point-compensation", "blue-primary", "bordercolor", "compose", "compress", "depth", "endian", "filter", "fuzz",
        "gravity", "green-primary", "intent", "intensity", "interlace", "interpolate", "loop", "mattecolor", "orient", "page", "quality",
        "red-primary", "scene", "size", "tile-offset", "transparent-color", "type", "units", "virtual-pixel", "white-point",
    };

    private void SetProperty(string key, string? value)
    {
        List<Image> images = _context.Images;
        MagickSettings settings = _context.Settings;
        key = PropertyText.Interpret(key, images.FirstOrDefault(), settings, images);
        if (Is("registry:", out string name))
        {
            settings.Session.SetValue(name, value is null ? null : PropertyText.Interpret(value, images.FirstOrDefault(), settings, images));
            return;
        }
        if (Is("option:", out name))
        {
            foreach (Image image in images) image.Attributes.Artifacts.Remove(name);
            if (value is null) settings.Options.Remove(name);
            else
            {
                string text = PropertyText.Interpret(value, images.FirstOrDefault(), settings, images);
                settings.Options[name] = text;
                if (Synchronized.Contains(name))
                {
                    try { SettingParser.Apply(settings, "-" + name, (string[])[text]); }
                    catch (MagickException) { settings.Options[name] = text; }
                }
            }
            return;
        }
        if (images.Count == 0) settings.Session.Warn(Error($"no image to apply a property '-set' '{key}'").Message);
        foreach (Image image in images)
        {
            string? text = value is null ? null : PropertyText.Interpret(value, image, settings, images);
            if (Is("artifact:", out name))
            {
                image.Attributes.Artifacts.Remove(name);
                if (text is not null) image.Attributes.Artifacts[name] = text;
            }
            else
            {
                _ = Is("property:", out name);
                ImageProperties.Set(image, name, text, settings.Session);
            }
        }

        bool Is(string prefix, out string rest)
        {
            bool match = key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            rest = match ? key[prefix.Length..] : key;
            return match;
        }
    }

    private string[] Take(ReadOnlySpan<string> tokens, ref int i, int count, string option)
    {
        if (count == 0) return [];
        if (i + count > tokens.Length) throw Missing(option);
        string[] args = tokens.Slice(i, count).ToArray();
        i += count;
        return args;
    }

    /// <summary>What -clone copies from: inside parentheses, the images outside.</summary>
    internal List<Image> CloneSources => _stack.Count > 0 ? _stack.Peek() : _context.Images;

    internal void Clone(string option, string scenes, List<Image> from)
    {
        if (!PathParts.IsSceneList(scenes)) throw new MagickException($"invalid argument for option '{option}': {scenes}");
        if (from.Count == 0) throw new MagickException($"image sequence is required `{option}'");
        List<Image> copies = ImageLists.Clone(from, scenes, _context.Settings.Session);
        if (copies.Count == 0 && _older) throw new MagickException($"no such image `{option}'");
        Append(copies);
    }

    private bool ListOperators(string t, ReadOnlySpan<string> tokens, ref int i)
    {
        List<Image> l = _context.Images;
        switch (t.ToLowerInvariant())
        {
            case "-set": case "+set":
            {
                string[] p = Take(tokens, ref i, t[0] == '+' ? 1 : 2, t);
                SetProperty(p[0], p.Length > 1 ? p[1] : null);
                return true;
            }
            case "-write": case "+write": Write(Take(tokens, ref i, 1, t)[0]); return true;
            case "-read": l.AddRange(ImageFile.ReadFile(Take(tokens, ref i, 1, t)[0], _context.Settings)); return true;
            case "-print":
                Print(PropertyText.Interpret(Take(tokens, ref i, 1, t)[0], l.FirstOrDefault(), _context.Settings, l));
                return true;
            case "-identify": foreach (Image x in l) Print(Describe(x, l)); return true;
            case "+clone": case "-clone":
                Clone(t, t[0] == '+' ? "-1" : Take(tokens, ref i, 1, t)[0], CloneSources);
                return true;
            case "+delete": case "-delete":
            {
                HashSet<int> drop = ImageLists.Select(l.Count, t[0] == '+' ? "-1" : Take(tokens, ref i, 1, t)[0]);
                _context.ReplaceImages(l.Where((_, k) => !drop.Contains(k)).ToList());
                return true;
            }
            case "+duplicate": l.AddRange(ImageLists.Clone(l, "-1", _context.Settings.Session)); return true;
            case "-duplicate":
            {
                string[] p = Take(tokens, ref i, 1, t)[0].Split(',', 2);
                List<Image> added = [];
                for (int n = OptionParser.Integer(p[0]); n > 0; n--)
                {
                    List<Image> next = ImageLists.Clone(l, p.Length > 1 ? p[1] : "-1", _context.Settings.Session);
                    if (next.Count == 0) break;
                    added.AddRange(next);
                }
                l.AddRange(added);
                return true;
            }
            case "+swap": case "-swap":
            {
                double first = -1, second = -2;
                if (t[0] == '-')
                {
                    GeometryFlags f = Geometry.Parse(Take(tokens, ref i, 1, t)[0], out GeometryInfo g);
                    (first, second) = (Math.Truncate(g.Rho), (f & GeometryFlags.Sigma) != 0 ? Math.Truncate(g.Sigma) : -1);
                }
                int a = ImageLists.Find(l.Count, first), b = ImageLists.Find(l.Count, second);
                if (a < 0 || b < 0) _context.Settings.Session.Error($"no such image `{(l.Count > 0 ? l[0].Attributes.FileName : "")}'");
                else (l[a], l[b]) = (l[b], l[a]);
                return true;
            }
            case "-reverse": l.Reverse(); return true;
            case "+insert": case "-insert":
            {
                int at = t[0] == '+' ? 0 : OptionParser.Integer(Take(tokens, ref i, 1, t)[0]);
                Image x = l[^1];
                l.RemoveAt(l.Count - 1);
                if (at < 0) at += l.Count + 1;
                l.Insert(Math.Clamp(at, 0, l.Count), x);
                return true;
            }
            case "+repage": foreach (Image x in l) x.Attributes.Page = default; return true;
            case "-repage":
            {
                string g = Take(tokens, ref i, 1, t)[0];
                foreach (Image x in l)
                {
                    Rect r = default;
                    GeometryFlags f = Geometry.ParseRect(g, ref r);
                    Rect page = x.Attributes.Page;
                    if ((f & GeometryFlags.Width) != 0)
                    {
                        if ((f & GeometryFlags.Height) == 0) r.Height = r.Width;
                        page.Width = r.Width;
                        page.Height = r.Height;
                    }
                    if ((f & GeometryFlags.Aspect) != 0)
                    {
                        page.X += r.X;
                        page.Y += r.Y;
                    }
                    else
                    {
                        if ((f & GeometryFlags.X) != 0)
                        {
                            page.X = r.X;
                            if (page.Width == 0 && r.X > 0) page.Width = x.Width + r.X;
                        }
                        if ((f & GeometryFlags.Y) != 0)
                        {
                            page.Y = r.Y;
                            if (page.Height == 0 && r.Y > 0) page.Height = x.Height + r.Y;
                        }
                    }
                    x.Attributes.Page = page;
                }
                return true;
            }
            default: return false;
        }
    }
}
