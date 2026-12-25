using System.Buffers;
using System.Text;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>
/// The Magick Scripting Language (coders/msl.c): a script that reads, changes and writes images. Reading one runs it, so it is
/// never recognised by its content, only by the prefix or extension "msl". The image it gives back is a single pixel.
/// </summary>
internal sealed class MslCoder : IImageCoder
{
    /// <summary>Scripts that read further scripts. The original only stops at one that reads itself by the same name.</summary>
    private const int MaxNesting = 64;

    public IReadOnlyList<string> Formats { get; } = ["MSL"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        Session session = settings.Session;
        if (session.Scripts.Count > MaxNesting) throw new MagickException($"vector graphics nested too deeply `{session.FileName}'");
        using MslInterpreter script = new(settings);
        MslParser.Parse(data.Span, script, VerboseDescription.IsTrue(settings.Option("msl:substitute-entities")));
        // Even a warning keeps the original from returning the image.
        if (!script.HasMessage) return [NewPixel(settings)];
        foreach ((MslInterpreter.Severity severity, string text) in script.Messages)
        {
            if (severity == MslInterpreter.Severity.Fatal) throw new FatalException(text);
            if (severity == MslInterpreter.Severity.Error) session.Error(text);
            else session.Warn(text);
        }
        return [];
    }

    internal static Image NewPixel(MagickSettings settings)
    {
        Image image = new(1, 1);
        image.Attributes.Format = "MSL";
        image.Attributes.IsDetached = true;
        settings.ApplyTo(image);
        return image;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format `{format}'");
}

/// <summary>Runs the elements of a script. Every image element opens a level that inherits the settings around it.</summary>
internal sealed partial class MslInterpreter : IMslSink, IDisposable
{
    private const int MaxElements = 600;

    internal enum Severity { Warning, Error, Fatal }

    /// <summary>One image element: settings, drawing settings, attributes such as its id, and the images it holds.</summary>
    private sealed class Level(MagickSettings settings, DrawInfo draw, Image attributes)
    {
        public readonly MagickSettings Settings = settings;
        public readonly DrawInfo Draw = draw;
        public readonly Image Attributes = attributes;
        public List<Image> Images = [];
    }

    private readonly List<Level> _levels = [];
    /// <summary>For every open group the number of levels opened within; those stay until the group ends.</summary>
    private readonly List<int> _groups = [];
    private readonly List<(Severity Severity, string Text)> _messages = [];
    private readonly Session _session;
    private StringBuilder? _content;
    private int _depth;

    public MslInterpreter(MagickSettings settings)
    {
        _session = settings.Session;
        Image attributes = MslCoder.NewPixel(settings);
        attributes.Attributes.FileName = attributes.Attributes.SourceName = _session.FileName ?? "";
        _levels.Add(new(settings.Clone(), BuiltinOperators.CreateDrawInfo(settings), attributes));
    }

    public IReadOnlyList<(Severity Severity, string Text)> Messages => _messages;
    public bool HasMessage => _messages.Count > 0;
    public bool HasError { get; private set; }

    private Level Top => _levels[^1];
    private MagickSettings Settings => Top.Settings;

    /// <summary>The first image of the innermost level, which is the one that operators change.</summary>
    private Image Image => Top.Images[0];

    public void Dispose()
    {
        while (_levels.Count > 0) Pop();
    }

    private void Pop()
    {
        foreach (Image image in Top.Images) image.Dispose();
        Top.Attributes.Dispose();
        _levels.RemoveAt(_levels.Count - 1);
    }

    private void Error(string message)
    {
        Say((Severity.Error, message));
        HasError = true;
    }

    private void Error(string reason, string what) => Error($"{reason} `{what}'");

    private void Unknown(string attribute) => Error("unrecognized attribute", attribute);

    public void Malformed(string message)
    {
        Say((Severity.Fatal, $"{message}\n `SAX error'"));
        HasError = true;
    }

    public void Text(string text) => (_content ??= new()).Append(text);

    public void Start(string name, List<(string Name, string Value)> attributes)
    {
        if (_depth++ >= MaxElements)
        {
            Say((Severity.Error, $"vector graphics nested too deeply `{name}'"));
            HasError = true;
            return;
        }
        Run(name, attributes);
    }

    public void End(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "comment" or "label" when !Ready(name): break;
            case "comment" or "label":
                Image.Attributes.Properties.Remove(name);
                if (_content is not null) Report(() => ImageProperties.Set(Image, name.ToLowerInvariant(), _content.ToString().Trim(' ', '\t', '\n', '\r', '\v', '\f'), _session));
                break;
            case "group":
                if (_groups.Count == 0) break;
                for (int i = _groups[^1]; i > 0 && _levels.Count > 1; i--) Pop();
                _groups.RemoveAt(_groups.Count - 1);
                break;
            case "image" when _groups.Count == 0 && _levels.Count > 1: Pop(); break;
        }
        _content = null;
        _depth--;
    }

    /// <summary>Whether there is an image to work on; reports an error if not.</summary>
    private bool Ready(string element)
    {
        if (_levels.Count > 1 && Top.Images.Count > 0) return true;
        Error("no images defined", element);
        return false;
    }

    /// <summary>Runs something whose messages count for the script.</summary>
    private void Report(Action run)
    {
        (int, bool) mark = _session.Mark;
        try { run(); }
        catch (Exception e) when (IsOrdinary(e)) { Error(e.Message); }
        foreach ((bool error, string text) in _session.Recall(mark))
        {
            Say((error ? Severity.Error : Severity.Warning, text));
            HasError |= error;
        }
    }

    /// <summary>The same words twice in a row are said once.</summary>
    private void Say((Severity Severity, string Text) message)
    {
        if (_messages.Count == 0 || _messages[^1] != message) _messages.Add(message);
    }

    /// <summary>Runs something whose messages the original throws away.</summary>
    private void Ignore(Action run)
    {
        (int, bool) mark = _session.Mark;
        try { run(); }
        catch (Exception e) when (IsOrdinary(e)) { }
        _session.Recall(mark);
    }

    private static bool IsOrdinary(Exception e) => e is IOException or UnauthorizedAccessException || e is MagickException and not FatalException;

    /// <summary>Reads images into the current level. What goes wrong is said at once, and the script goes on.</summary>
    private void Read(string file)
    {
        (int, bool) mark = _session.Mark;
        string? script = _session.FileName;
        _session.FileName = null;
        try
        {
            foreach (Image image in ImageFile.ReadFile(file, Settings))
            {
                Settings.ApplyTo(image);
                Top.Images.Add(image);
            }
        }
        catch (Exception e) when (IsOrdinary(e)) { _session.Warn(e.Message); }
        // Reported, but not counted as errors of the script.
        foreach ((_, string text) in _session.Recall(mark)) _session.Warn(text);
        _session.FileName = script;
    }

    /// <summary>The image of the outer level with the given id, or null.</summary>
    private Image? Find(string id)
    {
        for (int i = 0; i < _levels.Count - 1; i++)
            if (string.Equals(_levels[i].Attributes.Attributes.Properties.GetValueOrDefault("id"), id, StringComparison.OrdinalIgnoreCase))
                return _levels[i].Images.Count > 0 ? _levels[i].Images[0] : null;
        return null;
    }

    /// <summary>SetMSLAttributes(): settings that every element which opens, reads or writes an image can carry.</summary>
    private void Set(string attribute, string value)
    {
        MagickSettings s = Settings;
        switch (attribute.ToLowerInvariant())
        {
            case "adjoin":
                if (Parse(value, out bool adjoin, "unrecognized type")) s.Options["adjoin"] = adjoin ? "true" : "false";
                break;
            case "alpha":
                if (Parse(value, out AlphaChannelOption alpha, "unrecognized type") && Top.Images.Count > 0) Report(() => AlphaChannel.Apply(Image, alpha));
                break;
            case "antialias":
                if (Parse(value, out bool antialias, "unrecognized gravity type")) s.Options["antialias"] = antialias ? "true" : "false";
                break;
            // Limits that a script could only lower are not kept here.
            case "area-limit": break;
            case "attenuate" or "authenticate": s.Options[attribute] = value; break;
            case "background": Color(value, c => s.Background = c); break;
            case "blue-primary":
                if (Top.Images.Count == 0) break;
                GeometryFlags flags = Geometry.Parse(value, out GeometryInfo g);
                ImageAttributes a = Image.Attributes;
                a.Chromaticity = a.Chromaticity with { BlueX = g.Rho, BlueY = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho };
                break;
            case "bordercolor": Color(value, c => s.BorderColor = c); break;
            // What to read or write next, which the elements that do so set themselves.
            case "filename" or "magick": break;
            case "density": s.Density = Top.Draw.Density = value; break;
            case "fill":
                Color(value, c => s.Fill = Top.Draw.Fill = c);
                break;
            case "gravity":
                if (Parse(value, out Gravity gravity, "unrecognized gravity type")) s.Gravity = gravity;
                break;
            case "id": Report(() => ImageProperties.Set(Top.Attributes, "id", value, _session)); break;
            case "mattecolor": Color(value, c => s.MatteColor = c); break;
            case "pointsize":
                Top.Draw.PointSize = Number(value);
                s.Options["pointsize"] = Top.Draw.PointSize.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "quality":
                s.Quality = Whole(value);
                if (Top.Images.Count > 0) Image.Attributes.Quality = Whole(value);
                break;
            case "size": s.Size = value; break;
            case "stroke":
                Color(value, c => s.Stroke = Top.Draw.Stroke = c);
                break;
            default: Unknown(attribute); break;
        }

        void Color(string text, Action<PixelColor> use) => Report(() => use(ColorParser.Parse(text)));
    }

    /// <summary>StringToDouble(): the number a text starts with.</summary>
    private static double Number(string text)
    {
        int position = 0;
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        return position < text.Length ? Geometry.ReadDouble(text, ref position) : 0.0;
    }

    /// <summary>StringToLong(): the whole number a text starts with, without what is behind a point.</summary>
    private static int Whole(string text)
    {
        ReadOnlySpan<char> t = text.AsSpan().TrimStart();
        bool negative = !t.IsEmpty && t[0] == '-';
        if (!t.IsEmpty && t[0] is '-' or '+') t = t[1..];
        long value = 0;
        foreach (char c in t)
        {
            if (!char.IsAsciiDigit(c)) break;
            value = Math.Min(value * 10 + c - '0', int.MaxValue);
        }
        return (int)(negative ? -value : value);
    }

    private bool Parse<T>(string text, out T value, string reason) where T : struct, Enum
    {
        if (OptionParser.TryEnum(text, out value)) return true;
        Error(reason, text);
        return false;
    }

    private bool Parse(string text, out bool value, string reason)
    {
        value = text.ToLowerInvariant() is "true" or "1";
        if (value || text.ToLowerInvariant() is "false" or "0") return true;
        Error(reason, text);
        return false;
    }

    private bool Parse(string text, out ChannelMask value)
    {
        value = ChannelMask.Default;
        try
        {
            value = OptionParser.Channels(text);
            return true;
        }
        catch (MagickException)
        {
            Error("unrecognized channel type", text);
            return false;
        }
    }
}
