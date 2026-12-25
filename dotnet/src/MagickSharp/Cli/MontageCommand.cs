using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// The arguments of the "montage" utility. Unlike "magick" it collects operators and applies them late (FireImageStack()):
/// before reading another image, when they are kept for later images too and so can act twice on earlier ones; and for good at
/// an operator on the whole list, at a parenthesis and at the end.
/// </summary>
public sealed class MontageCommand
{
    private readonly CommandLine _line = new();
    private readonly MontageSettings _settings = new();
    private readonly Stack<List<Image>> _outer = new();
    private readonly List<string> _waiting = [];
    private bool _pending;

    private MontageCommand() { }

    /// <summary>Reads and arranges images. The output file is not among the arguments.</summary>
    public static List<Image> Run(ReadOnlySpan<string> arguments, MagickSettings? initial = null)
    {
        MontageCommand command = new();
        if (initial is not null) command._line.Context.Settings = initial;
        command.Process(arguments);
        List<Image> images = command.Images;
        try
        {
            if (images.Count == 0) throw new MagickException("no images defined");
            MagickSettings settings = command._line.Context.Settings;
            foreach (Image image in images) settings.ApplyTo(image);
            command._settings.Drawing = settings;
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
                if (!_outer.TryPop(out List<Image>? images)) throw new MagickException("unbalanced parenthesis");
                images.AddRange(Images);
                Images = images;
            }
            else if (option.Length > 1 && option[0] is '-' or '+' && char.IsAsciiLetter(option[1]))
            {
                int count = Math.Min(CountArguments(option), arguments.Length - i);
                Take(option, arguments.Slice(i, count));
                i += count;
            }
            else
            {
                // Without an image yet this only sets settings.
                if (_pending || Images.Count == 0) Fire(finish: false);
                _line.Run([option]);
            }
        }
        if (_outer.Count != 0) throw new MagickException("unbalanced parenthesis");
        Fire(finish: true);
    }

    private void Fire(bool finish)
    {
        bool any = Images.Count > 0;
        _line.Run([.. _waiting]);
        // The settings remain set; operators without an image wait for one.
        if (finish && any) _waiting.Clear();
        if (any) _pending = false;
    }

    private static int CountArguments(string option)
    {
        if (option.ToLowerInvariant() is "-border" or "-frame" or "-tile" or "-mode" or "-clone" or "-delete") return 1;
        if (option is "-shadow" or "+shadow") return 0;
        return OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry) ? entry.ArgumentCount : SettingParser.CountArguments(option);
    }

    private void Take(string option, ReadOnlySpan<string> values)
    {
        string? value = values.Length > 0 ? values[0] : null;
        if (option[0] == '-' && value is null && CountArguments(option) > 0)
            throw new MagickException($"option requires an argument '{option}'");
        string name = option[1..].ToLowerInvariant();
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
