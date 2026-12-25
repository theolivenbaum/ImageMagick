using System.Collections.Frozen;

namespace MagickSharp.Operators;

/// <summary>Arguments of one operator use on the command line.</summary>
public readonly struct OperatorArguments(string name, string[] values, MagickSettings settings)
{
    /// <summary>Option including its sign, e.g. "-resize" or "+level".</summary>
    public string Name { get; } = name;
    public bool IsPlus => Name[0] == '+';
    public MagickSettings Settings { get; } = settings;
    public string this[int index] => values[index];
}

/// <summary>State of a running command line: the image list plus settings.</summary>
public sealed class PipelineContext
{
    public List<Image> Images { get; internal set; } = [];
    public MagickSettings Settings { get; internal set; } = new();

    /// <summary>Replaces the image list, disposing images that are no longer in it.</summary>
    public void ReplaceImages(IEnumerable<Image> images)
    {
        List<Image> next = [.. images];
        foreach (Image i in Images) if (!next.Contains(i)) i.Dispose();
        Images = next;
    }
}

/// <summary>Command-line operators by signed name. The harness and the CLI both dispatch through this.</summary>
public sealed class OperatorTable
{
    internal readonly record struct Entry(int ArgumentCount, Action<PipelineContext, OperatorArguments> Run);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public static OperatorTable Default { get; } = CreateDefault();

    private static OperatorTable CreateDefault()
    {
        OperatorTable t = new();
        BuiltinOperators.RegisterAll(t);
        return t;
    }

    public IEnumerable<string> Names => _entries.Keys;

    /// <summary>
    /// Registers an operator that runs on each image. It edits the image in place, or builds a new one and hands it over
    /// with <see cref="Image.ReplacePixels"/>.
    /// </summary>
    public void Each(string signedName, int argumentCount, Action<Image, OperatorArguments> run)
        => List(signedName, argumentCount, (context, args) =>
        {
            foreach (Image image in context.Images) run(image, args);
        });

    /// <summary>Registers an operator over the whole image list.</summary>
    public void List(string signedName, int argumentCount, Action<PipelineContext, OperatorArguments> run)
    {
        if (signedName[0] is not ('-' or '+')) throw new ArgumentException("name must include its sign", nameof(signedName));
        _entries.Add(signedName, new(argumentCount, run));
    }

    internal bool TryGet(string signedName, out Entry entry) => _entries.TryGetValue(signedName, out entry);
}
