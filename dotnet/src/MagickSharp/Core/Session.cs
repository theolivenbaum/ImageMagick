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

    /// <summary>Whether an error was reported since the last <see cref="Drain"/>.</summary>
    public bool HasError { get; private set; }

    /// <summary>Significant digits of computed numbers in text (-precision).</summary>
    public int Precision { get; private set; } = DefaultPrecision;

    /// <summary>Values of -set registry:NAME.</summary>
    public SortedDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>Image lists stored by mpr:NAME.</summary>
    public Dictionary<string, List<Image>> Images { get; } = new(StringComparer.OrdinalIgnoreCase);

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

    public void Warn(string message)
    {
        if (CollectsErrors && (_messages.Count == 0 || _messages[^1].Text != message)) _messages.Add((false, message));
    }

    /// <summary>An error after which the operation continues. Without a program to report it, it is thrown.</summary>
    public void Error(string message)
    {
        if (!CollectsErrors) throw new MagickException(message);
        _messages.Add((true, message));
        HasError = true;
    }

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
