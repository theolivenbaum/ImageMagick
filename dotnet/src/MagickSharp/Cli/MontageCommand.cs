using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// The arguments of the "montage" utility. Unlike "magick" it collects operators and applies them late (FireImageStack()):
/// before reading another image, when they are kept for later images too and so can act twice on earlier ones; and for good at
/// an operator on the whole list, at a parenthesis and at the end.
/// </summary>
public sealed class MontageCommand
{
    private readonly CommandLine _line = CommandLine.Older("montage");
    private readonly MontageSettings _settings = new();
    private readonly Stack<List<Image>> _outer = new();
    private readonly List<string> _waiting = [];
    private bool _pending;
    private CommandLine? _program;
    private string _target = "";

    private MontageCommand() { }

    /// <summary>Reads and arranges images. The output file is not among the arguments.</summary>
    public static List<Image> Run(ReadOnlySpan<string> arguments, MagickSettings? initial = null) => Run(arguments, initial, null, "");

    /// <param name="arguments">Everything but the output.</param>
    /// <param name="initial">Settings to start with.</param>
    /// <param name="program">Answers questions about the program itself.</param>
    /// <param name="target">The output, which messages name.</param>
    internal static List<Image> Run(ReadOnlySpan<string> arguments, MagickSettings? initial, CommandLine? program, string target)
    {
        MontageCommand command = new() { _program = program, _target = target };
        if (initial is not null) command._line.Context.Settings = initial;
        command.Process(arguments);
        List<Image> images = command.Images;
        try
        {
            if (images.Count == 0) throw new MagickException($"missing an image filename `{target}'");
            MagickSettings settings = command._line.Context.Settings;
            foreach (Image image in images) settings.ApplyTo(image);
            command._settings.Drawing = settings;
            command._settings.Older = program is not null;
            return Montage.Create(images, command._settings);
        }
        finally { foreach (Image image in images) image.Dispose(); }
    }

    private List<Image> Images { get => _line.Context.Images; set => _line.Context.Images = value; }

    private void Process(ReadOnlySpan<string> arguments)
    {
        for (int i = 0; i < arguments.Length;)
        {
            string option = arguments[i++];
            if (option == "(")
            {
                if (_pending) Fire(finish: true);
                _outer.Push(Images);
                Images = [];
            }
            else if (option == ")")
            {
                Fire(finish: true);
                if (!_outer.TryPop(out List<Image>? images)) throw new MagickException("unable to parse expression `)'");
                images.AddRange(Images);
                Images = images;
            }
            else if (option.Length > 1 && option[0] is '-' or '+' && char.IsAsciiLetter(option[1]))
            {
                if (option[1..].ToLowerInvariant() is "help" or "version" || option.Equals("-list", StringComparison.OrdinalIgnoreCase))
                {
                    _program?.Answer(option, i < arguments.Length ? arguments[i] : _target);
                    continue;
                }
                if (!OptionNames.Montage.Contains(option[1..])) throw new MagickException($"unrecognized option `{option}'");
                OptionNames.Check("montage", option, i < arguments.Length ? arguments[i] : null);
                int count = CountArguments(option), left = arguments.Length - i;
                if (_program is not null && count > left)
                {
                    // It takes the name of the output for its argument.
                    if (count == left + 1) OptionNames.Check("montage", option, left > 0 ? arguments[i] : _target);
                    throw new MagickException(count == left + 1 ? $"missing an image filename `{_target}'" : $"missing required argument `{option}'");
                }
                count = Math.Min(count, left);
                Take(option, arguments.Slice(i, count));
                i += count;
            }
            else
            {
                // Without an image yet this only sets settings.
                if (_pending || Images.Count == 0) Fire(finish: false);
                if (_program is null) _line.Run([option]);
                else if (!_program.Context.Settings.Session.HasError)
                {
                    try { _line.Run([option]); }
                    catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException) { _program.Context.Settings.Session.Error(e.Message); }
                }
            }
        }
        if (_outer.Count != 0) throw new MagickException($"unbalanced parenthesis `{_target}'");
        Fire(finish: true);
    }

    private void Fire(bool finish)
    {
        bool any = Images.Count > 0;
        if (any) _line.Run([.. _waiting]);
        else _line.ApplySettings(_waiting);
        // The settings remain set; operators without an image wait for one.
        if (finish && any) _waiting.Clear();
        if (any) _pending = false;
    }

    private static int CountArguments(string option)
    {
        if (option.ToLowerInvariant() is "-border" or "-frame" or "-tile" or "-mode" or "-clone" or "-delete") return 1;
        if (option is "-shadow" or "+shadow") return 0;
        return OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry) ? entry.ArgumentCount
            : CommandLine.CountArguments(option) is >= 0 and int count ? count : SettingParser.CountArguments(option);
    }

    private void Take(string option, ReadOnlySpan<string> values)
    {
        string? value = values.Length > 0 ? values[0] : null;
        string name = option[1..].ToLowerInvariant();
        if (option[0] == '-' && value is null && CountArguments(option) > 0)
            throw new MagickException($"missing required argument `{option}'");
        bool top = _outer.Count == 0;
        switch (name)
        {
            case "borderwidth": _settings.BorderWidth = Width(value); return;
            case "texture": _settings.Texture = value; return;
            case "title": _settings.Title = value; return;
            case "gravity": _settings.Gravity = value is null ? Gravity.Undefined : OptionParser.Enum<Gravity>(value); break;
            // Inside parentheses these are operators.
            case "border" when top: _settings.BorderWidth = Width(value); return;
            case "frame" when top: _settings.Frame = value; return;
            case "tile" when top: _settings.Tile = value; return;
            case "shadow" when top: _settings.Shadow = option[0] == '-'; return;
            case "mode": SetMode(value); return;
            case "geometry":
                _settings.Geometry = value;
                // Without an offset it is also an operator that resizes.
                if (value is null || (Geometry.Parse(value, out _) & (GeometryFlags.Xi | GeometryFlags.Psi)) != 0) return;
                option = "-resize";
                break;
            case "clone":
                Fire(finish: true);
                List<Image> from = _outer.TryPeek(out List<Image>? outer) ? outer : Images;
                if (value is not null && Geometry.Parse(value, out _) == GeometryFlags.None || value?.IndexOfAnyInRange('0', '9') < 0) throw new MagickException($"invalid argument for option '-clone': {value}");
                foreach (int k in CommandLine.Selected(from, value ?? "-1", _line.Context.Settings)) Images.Add(from[k].Clone());
                return;
        }
        _waiting.Add(option);
        _waiting.AddRange(values);
        _pending = Images.Count > 0;
        if (IsListOperator(name)) Fire(finish: true);

        static int Width(string? value) => value is null ? 0 : Math.Max(OptionParser.Integer(value), 0);
    }

    private void SetMode(string? mode)
    {
        switch (mode?.ToLowerInvariant())
        {
            case null: break;
            case "frame": (_settings.Frame, _settings.Shadow) = ("15x15+3+3", true); break;
            case "unframe": (_settings.Frame, _settings.Shadow, _settings.BorderWidth) = (null, false, 0); break;
            case "concatenate": _settings.UseConcatenation(); break;
            default: throw new MagickException($"unrecognized image mode `{mode}'");
        }
    }

    /// <summary>The options montage accepts that carry FireOptionFlag.</summary>
    private static bool IsListOperator(string name) => name is "append" or "clut" or "coalesce" or "combine" or "composite" or "crop"
        or "delete" or "duplicate" or "flatten" or "hald-clut" or "insert" or "layers" or "reverse" or "separate" or "swap";
}
