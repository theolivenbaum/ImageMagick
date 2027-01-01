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

    /// <summary>Operators that first store an image with a colormap directly (SetImageStorageClass()).</summary>
    private static readonly FrozenSet<string> MakesDirect = FrozenSet.ToFrozenSet(
    [
        "adaptive-blur", "adaptive-sharpen", "black-threshold", "blue-shift", "blur", "border",
        "brightness-contrast", "channel-fx", "charcoal", "clut", "coalesce", "color-matrix", "recolor", "colorize",
        "complex", "convolve", "decipher", "encipher", "despeckle", "draw", "annotate", "edge", "emboss", "enhance",
        "evaluate", "extent", "flatten", "floodfill", "frame", "function", "gamma", "gaussian-blur", "guided-filter",
        "hald-clut", "implode", "integral", "kuwahara", "lat", "local-contrast", "mean-shift", "median",
        "mode", "morphology", "mosaic", "motion-blur", "noise", "opaque", "ordered-dither", "paint", "raise",
        "random-threshold", "range-threshold", "rotational-blur", "radial-blur", "separate", "shadow", "sharpen",
        "smush", "splice", "spread", "statistic", "swirl", "threshold", "tint", "transparent", "unique-colors",
        "unsharp", "vignette", "wave", "wavelet-denoise", "white-balance", "white-threshold",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>The same for operators that take intensities of the image before: a gray image with indexes has more than one channel.</summary>
    private static readonly FrozenSet<string> EndsDirect = FrozenSet.ToFrozenSet(
        ["bilateral-blur", "fft", "fx", "polaroid", "selective-blur", "sepia-tone", "shade", "subimage"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Operators that hand on the type of the image before, which is otherwise forgotten with the colormap.</summary>
    private static readonly FrozenSet<string> KeepsType = FrozenSet.ToFrozenSet(
        ["adaptive-blur", "adaptive-sharpen", "bilateral-blur", "despeckle", "lat", "selective-blur", "unsharp"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Operators whose result is a new image of no known type.</summary>
    private static readonly FrozenSet<string> MakesNew = FrozenSet.ToFrozenSet(
        ["append", "smush", "flatten", "mosaic", "evaluate-sequence", "combine"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Operators after which the type is not known: the original lays out the pixels anew and does not copy the type over.
    /// </summary>
    private static readonly FrozenSet<string> ForgetsType = FrozenSet.ToFrozenSet(
    [
        "adaptive-resize", "border", "deskew", "distort", "extent", "frame", "interpolative-resize", "level-colors",
        "liquid-rescale", "magnify", "polaroid", "shadow", "shear", "splice", "transform", "unique-colors", "vignette", "wave",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Operators that change the image itself, which is laid out anew when -channel leaves channels out.</summary>
    private static readonly FrozenSet<string> ForgetsTypeUnderMask = FrozenSet.ToFrozenSet(
    [
        "alpha", "annotate", "auto-gamma", "auto-level", "auto-threshold", "black-threshold", "brightness-contrast", "clahe", "clamp",
        "clut", "colorspace", "composite", "contrast", "contrast-stretch", "draw", "equalize", "evaluate", "floodfill", "function",
        "gamma", "gamma-map", "hald-clut", "level", "linear-stretch", "modulate", "negate", "normalize", "opaque", "ordered-dither",
        "perceptible", "posterize", "raise", "random-threshold", "range-threshold", "sigmoidal-contrast", "solarize", "threshold",
        "transparent", "white-balance", "white-threshold",
    ], StringComparer.OrdinalIgnoreCase);

    private static bool LeavesOut(Image image)
    {
        if (image.Attributes.ChannelMask == ChannelMask.Default) return false;
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        return update[..image.Channels].Contains(false);
    }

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
    /// with <see cref="Image.ReplacePixels"/>. An operator that goes over the pixels several times in place calls
    /// <see cref="Image.Synchronize()"/> in between, for images with masks.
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
        _entries.Add(signedName, new(argumentCount, Wrap(signedName, run)));
    }

    /// <summary>Runs something with the preparations and the cleaning up that belong to an operator.</summary>
    internal static void RunAs(string signedName, PipelineContext context, Action<Image> run)
        => Wrap(signedName, (c, _) =>
        {
            foreach (Image image in c.Images) run(image);
        })(context, new OperatorArguments(signedName, [], context.Settings));

    private static Action<PipelineContext, OperatorArguments> Wrap(string signedName, Action<PipelineContext, OperatorArguments> run)
    {
        if (MakesNew.Contains(signedName[1..]))
        {
            Action<PipelineContext, OperatorArguments> inner = run;
            run = (context, args) =>
            {
                HashSet<Image> before = [.. context.Images];
                inner(context, args);
                foreach (Image image in context.Images)
                    if (!before.Contains(image)) image.Attributes.Type = ImageType.Undefined;
            };
        }
        bool forgets = ForgetsType.Contains(signedName[1..]), underMask = ForgetsTypeUnderMask.Contains(signedName[1..]);
        if (MakesDirect.Contains(signedName[1..]))
        {
            Action<PipelineContext, OperatorArguments> inner = run;
            run = (context, args) =>
            {
                foreach (Image image in context.Images) image.Attributes.StorageClass = StorageClass.Direct;
                inner(context, args);
            };
        }
        else if (EndsDirect.Contains(signedName[1..]))
        {
            Action<PipelineContext, OperatorArguments> inner = run;
            run = (context, args) =>
            {
                inner(context, args);
                foreach (Image image in context.Images) image.Attributes.StorageClass = StorageClass.Direct;
            };
        }
        if (KeepsType.Contains(signedName[1..]))
        {
            Action<PipelineContext, OperatorArguments> inner = run;
            run = (context, args) =>
            {
                ImageType[] types = [.. context.Images.Select(static i => i.Attributes.Type)];
                inner(context, args);
                for (int i = 0; i < types.Length; i++) if (types[i] != ImageType.Undefined) context.Images[i].Attributes.Type = types[i];
            };
        }
        return (context, args) =>
        {
            if (underMask)
                foreach (Image image in context.Images)
                    if (LeavesOut(image) && !(signedName == "-alpha" && args[0].Equals("off", StringComparison.OrdinalIgnoreCase))) image.Attributes.Type = ImageType.Undefined;
            try
            {
                if (context.Images.Exists(static i => i.Attributes.VirtualPixel == VirtualPixelMethod.Random)) RowParallel.InOrder(() => run(context, args));
                else run(context, args);
            }
            // Sizes that follow from absurd arguments, such as the kernel of "-sharpen 1e5".
            catch (Exception e) when (e is OverflowException or OutOfMemoryException) { throw new MagickException($"memory allocation failed `{signedName}'", e); }
            foreach (Image image in context.Images)
            {
                image.Synchronize();
                if (forgets) image.Attributes.Type = ImageType.Undefined;
            }
        };
    }

    internal bool TryGet(string signedName, out Entry entry) => _entries.TryGetValue(signedName, out entry);
}
