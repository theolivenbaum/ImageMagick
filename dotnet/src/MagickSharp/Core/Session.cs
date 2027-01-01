using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace MagickSharp;

/// <summary>
/// What the original keeps once per process: numeric precision, the registry, and the messages raised while images are
/// processed. All clones of the settings share it.
/// </summary>
internal sealed class Session
{
    private const int DefaultPrecision = 6;

    private readonly Lock _lock = new();
    private readonly List<(bool IsError, string Text)> _messages = [];
    private readonly SortedDictionary<string, string> _values = new(StringComparer.Ordinal);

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

    /// <summary>Stores what -set registry:NAME gives; null removes it.</summary>
    public void SetValue(string name, string? value)
    {
        lock (_lock)
        {
            if (value is null) _values.Remove(name);
            else _values[name] = value;
        }
    }

    /// <summary>Image lists stored by mpr:NAME.</summary>
    public ConcurrentDictionary<string, List<Image>> Images { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The registry as the original lists it.</summary>
    public IEnumerable<KeyValuePair<string, string>> Entries()
    {
        lock (_lock) return [.. _values.Concat(Images.Keys.Select(static k => KeyValuePair.Create(k, k))).OrderBy(static p => p.Key, StringComparer.Ordinal)];
    }

    /// <summary>SetMagickPrecision(): 0 changes nothing, a negative number restores the default.</summary>
    public void SetPrecision(int digits)
    {
        if (digits > 0) Precision = digits;
        else if (digits < 0)
        {
            Precision = DefaultPrecision;
            if (_values.TryGetValue("precision", out string? text) && int.TryParse(text, out int own) && own > 0) Precision = own;
        }
    }

    // These flow to the threads that work for the one that sets them.
    private static readonly AsyncLocal<Session?> Current = new();
    private static readonly AsyncLocal<string?> File = new();
    private static readonly AsyncLocal<ImmutableHashSet<string>?> OpenScripts = new();

    /// <summary>Makes this the session that <see cref="Notify"/> reports to, until the result is disposed.</summary>
    internal IDisposable Enter()
    {
        Scope scope = new(Current.Value);
        Current.Value = this;
        return scope;
    }

    private sealed class Scope(Session? outer) : IDisposable
    {
        public void Dispose() => Current.Value = outer;
    }

    /// <summary>A warning from code that knows nothing about the command that runs it; without a program it is dropped.</summary>
    internal static void Notify(string message) => Current.Value?.Warn(message);

    /// <summary>An error of the same kind, after which the operation goes on. Without a program it is thrown.</summary>
    internal static void Fail(string message)
    {
        if (Current.Value is not { } session) throw new MagickException(message);
        session.Error(message);
    }

    /// <summary>A warning about an operation that changes nothing then, which the older programs count as failed. Without a program it is thrown.</summary>
    internal static void Refuse(string message)
    {
        if (Current.Value is not { } session) throw new MagickException(message);
        if (session.IsOlder) session.Error(message);
        else session.Warn(message);
    }

    /// <summary>The end of messages that the name of the file being read belongs into.</summary>
    internal const string NoName = " `'";

    /// <summary>The file being read; coders are not told. Files read at the same time with the same settings have one each.</summary>
    internal string? FileName
    {
        get => File.Value;
        set => File.Value = value;
    }

    private string Complete(string message) => FileName is not null && message.EndsWith(NoName, StringComparison.Ordinal) ? $"{message[..^1]}{FileName}'" : message;

    public void Warn(string message)
    {
        message = Complete(message);
        if (!CollectsErrors) return;
        lock (_lock) if (_messages.Count == 0 || _messages[^1].Text != message) _messages.Add((false, message));
    }

    /// <summary>An error after which the operation continues. Without a program to report it, it is thrown.</summary>
    public void Error(string message)
    {
        message = Complete(message);
        if (!CollectsErrors) throw new MagickException(message);
        lock (_lock)
        {
            if (!IsOlder || _messages.Count == 0 || _messages[^1] != (true, message)) _messages.Add((true, message));
            HasError = true;
        }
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

    /// <summary>How many scripts are being read, one from another.</summary>
    internal static int ScriptDepth => OpenScripts.Value?.Count ?? 0;

    /// <summary>Notes that a script is being read, which may not read itself again: then the result is false.</summary>
    internal static bool EnterScript(string file)
    {
        ImmutableHashSet<string> open = OpenScripts.Value ?? [];
        if (open.Contains(file)) return false;
        OpenScripts.Value = open.Add(file);
        return true;
    }

    internal static void LeaveScript(string file) => OpenScripts.Value = OpenScripts.Value?.Remove(file);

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
