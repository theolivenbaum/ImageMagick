namespace MagickSharp;

/// <summary>
/// What the original keeps once per process: numeric precision, the registry, and the messages raised while images are
/// processed. All clones of the settings share it.
/// </summary>
internal sealed class Session
{
    private const int DefaultPrecision = 6;

    private readonly List<(bool IsError, string Text)> _messages = [];

    /// <summary>Set by the command-line programs, which report messages and errors that let work go on.</summary>
    public bool CollectsErrors { get; init; }

    /// <summary>Whether one of the older programs runs ("convert" and so on).</summary>
    public bool IsOlder { get; set; }

    /// <summary>Where -verbose reports the images that are read.</summary>
    public Action<string>? Log { get; init; }

    private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();

    internal TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(_start);

    /// <summary>Whether an error was reported since the last <see cref="Drain"/>.</summary>
    public bool HasError { get; private set; }

    /// <summary>Significant digits of computed numbers in text (-precision).</summary>
    public int Precision { get; private set; } = DefaultPrecision;

    /// <summary>Values of -set registry:NAME.</summary>
    public SortedDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>Image lists stored by mpr:NAME.</summary>
    public Dictionary<string, List<Image>> Images { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The registry as the original lists it.</summary>
    public IEnumerable<KeyValuePair<string, string>> Entries()
        => Values.Concat(Images.Keys.Select(static k => KeyValuePair.Create(k, k))).OrderBy(static p => p.Key, StringComparer.Ordinal);

    /// <summary>SetMagickPrecision(): 0 changes nothing, a negative number restores the default.</summary>
    public void SetPrecision(int digits)
    {
        if (digits > 0) Precision = digits;
        else if (digits < 0)
        {
            Precision = DefaultPrecision;
            if (Values.TryGetValue("precision", out string? text) && int.TryParse(text, out int own) && own > 0) Precision = own;
        }
    }

    [ThreadStatic] private static Session? s_current;

    /// <summary>Makes this the session that <see cref="Notify"/> reports to on this thread.</summary>
    internal void Enter() => s_current = this;

    /// <summary>A warning from code that knows nothing about the command that runs it; without a program it is dropped.</summary>
    internal static void Notify(string message) => s_current?.Warn(message);

    /// <summary>The end of messages that the name of the file being read belongs into.</summary>
    internal const string NoName = " `'";

    /// <summary>The file being read; coders are not told.</summary>
    internal string? FileName { get; set; }

    private string Complete(string message) => FileName is not null && message.EndsWith(NoName, StringComparison.Ordinal) ? $"{message[..^1]}{FileName}'" : message;

    public void Warn(string message)
    {
        message = Complete(message);
        if (CollectsErrors && (_messages.Count == 0 || _messages[^1].Text != message)) _messages.Add((false, message));
    }

    /// <summary>An error after which the operation continues. Without a program to report it, it is thrown.</summary>
    public void Error(string message)
    {
        message = Complete(message);
        if (!CollectsErrors) throw new MagickException(message);
        if (!IsOlder || _messages.Count == 0 || _messages[^1] != (true, message)) _messages.Add((true, message));
        HasError = true;
    }

    /// <summary>The error of a file that ends early; the image stays as far as it goes.</summary>
    internal void EndOfFile() => Error(EndOfFile(FileName).Message);

    /// <summary>The same where nothing is left of the image. The cause is the last error of the system, whatever it was about.</summary>
    internal static MagickException EndOfFile(string? name, string cause = "Invalid argument") => new($"unexpected end-of-file '{name}': {cause}");

    /// <summary>A place in the list of messages, for <see cref="Recall"/>.</summary>
    internal (int Count, bool HasError) Mark => (_messages.Count, HasError);

    /// <summary>Takes back the messages since a mark, for code that decides itself what becomes of them.</summary>
    internal List<(bool IsError, string Text)> Recall((int Count, bool HasError) mark)
    {
        int first = Math.Min(mark.Count, _messages.Count);
        List<(bool, string)> taken = _messages.GetRange(first, _messages.Count - first);
        _messages.RemoveRange(first, _messages.Count - first);
        HasError = mark.HasError;
        return taken;
    }

    /// <summary>Scripts being read, which may not read themselves again.</summary>
    internal HashSet<string> Scripts { get; } = new(StringComparer.Ordinal);

    /// <summary>The messages since the last call.</summary>
    public (bool IsError, string Text)[] Drain()
    {
        if (_messages.Count == 0 && !HasError) return [];
        (bool IsError, string Text)[] all = [.. _messages];
        _messages.Clear();
        HasError = false;
        return all;
    }
}

/// <summary>A malformed command line. The original calls these errors fatal and exits with 11.</summary>
internal sealed class UsageException(string message) : MagickException(message);

/// <summary>An error that ends the program at once, with exit code 16.</summary>
internal sealed class FatalException(string message) : MagickException(message);
