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

    /// <summary>Operators whose result is a new image without masks, even in the same size.</summary>
    private static readonly HashSet<string> Rebuilds = new(StringComparer.OrdinalIgnoreCase)
        { "-flip", "-flop", "-transpose", "-transverse", "-rotate", "-resize", "-scale", "-sample", "-extent", "-crop", "-distort", "-shear" };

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
            foreach (Image image in context.Images)
            {
                if (image.Attributes.Masks is { Applies: true } masks) RunMasked(image, masks, args, run);
                else run(image, args);
            }
        });

    /// <summary>
    /// The original blends the old pixels back in whenever it writes to a masked image. For operators that write once, that is
    /// the same as doing it at the end.
    /// </summary>
    /// <remarks>
    /// Known to differ, because they write several times or measure the image in between: -level, -level-colors, -grayscale,
    /// -linear-stretch, -unsharp, -emboss, -kuwahara, -adaptive-blur, -adaptive-sharpen, -clahe, -white-balance, -color-threshold,
    /// -posterize, -charcoal, -sepia-tone, -statistic, -depth, -blur along the edge of the mask, and the colour reductions.
    /// </remarks>
    private static void RunMasked(Image image, PixelMasks masks, OperatorArguments args, Action<Image, OperatorArguments> run)
    {
        if (args.Name is "-draw" or "-annotate")
        {
            // These know masks themselves, and may change them on the way.
            run(image, args);
            return;
        }
        using Image old = image.Clone();
        run(image, args);
        if (image.SharesPixels(old)) return;
        if (image.Width != masks.Width || image.Height != masks.Height || Rebuilds.Contains(args.Name))
        {
            image.Attributes.Masks = null;
            return;
        }
        if (image.Channels != old.Channels) return;
        RowParallel.For(image.Height, image.Stride, y => masks.Apply(old.Row(y), image.MutableRow(y), 0, y, image.Channels, image.AlphaIndex));
    }

    /// <summary>Registers an operator over the whole image list.</summary>
    public void List(string signedName, int argumentCount, Action<PipelineContext, OperatorArguments> run)
    {
        if (signedName[0] is not ('-' or '+')) throw new ArgumentException("name must include its sign", nameof(signedName));
        _entries.Add(signedName, new(argumentCount, run));
    }

    internal bool TryGet(string signedName, out Entry entry) => _entries.TryGetValue(signedName, out entry);
}
