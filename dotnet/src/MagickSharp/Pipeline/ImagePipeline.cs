using System.Text;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// A list of operations with typed arguments: <c>new ImagePipeline().Resize(800, 600).Sharpen(0, 1).Apply(images)</c>.
/// The methods do what the options of the same name do, in the order in which they are called.
/// </summary>
/// <remarks>
/// <para>Methods whose name starts with "With" are settings: they do nothing by themselves, and apply to the operations that
/// follow and to the writing of the result.</para>
/// <para>A finished pipeline can be applied any number of times, also by several threads at once. Images that are passed to
/// its methods are neither changed nor disposed; they have to stay as they are for as long as it is in use.</para>
/// <para>Percentages are numbers from 0 to 100, offsets and sizes are in pixels, angles in degrees and clockwise.</para>
/// </remarks>
public sealed partial class ImagePipeline
{
    /// <param name="Tokens">The options that do it, or null if there are none.</param>
    /// <param name="Text">What it is, for <see cref="ToString"/>.</param>
    private readonly record struct Step(string[]? Tokens, string Text, Action<CommandLine>? Work);

    private readonly List<Step> _steps = [];

    // ---- Applying

    /// <summary>
    /// Applies the operations to images; the result replaces the list. Consumes the inputs: after an exception they are
    /// disposed.
    /// </summary>
    /// <param name="settings">Settings to start with. They change with the pipeline, and hold what its settings are then.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public List<Image> Apply(IEnumerable<Image> images, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        return CommandLine.Apply(images, this, static (line, pipeline) => pipeline.Run(line), settings, cancellationToken);
    }

    /// <summary>
    /// <see cref="Apply"/> on a thread of the pool. Until it is finished, neither the images nor the settings may be used by
    /// anything else.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<List<Image>> ApplyAsync(IEnumerable<Image> images, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        Image[] inputs = [.. images];
        // Not cancelled by Task.Run(), which would leave the images to nobody.
        return await Task.Run(() => Apply(inputs, settings, cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    private void Run(CommandLine line)
    {
        foreach (Step step in _steps)
        {
            if (step.Tokens is not null) line.Run(step.Tokens);
            else
            {
                Cancellation.Check();
                line.Synchronize();
                step.Work!(line);
            }
        }
    }

    /// <summary>The operations as options of the command line, with a description of those that have none.</summary>
    public override string ToString() => string.Join(' ', _steps.Select(static s => s.Text));

    // ---- Building

    private ImagePipeline Add(params string[] tokens)
    {
        _steps.Add(new(tokens, string.Join(' ', tokens.Select(Quote)), null));
        return this;

        static string Quote(string token) => token.Length > 0 && token.AsSpan().IndexOfAny(" \t\n\"'\\") < 0 ? token : $"'{token.Replace("'", "'\\''")}'";
    }

    private ImagePipeline Do(string text, Action<CommandLine> work)
    {
        _steps.Add(new(null, text, work));
        return this;
    }

    /// <summary>
    /// Any options of the command line, for what has no method here. They can name files: do not pass on text from others.
    /// </summary>
    public ImagePipeline Options(params ReadOnlySpan<string> options) => options.IsEmpty ? this : Add(options.ToArray());

    /// <summary>Appends the operations that another pipeline has now.</summary>
    public ImagePipeline Append(ImagePipeline other)
    {
        ArgumentNullException.ThrowIfNull(other);
        _steps.AddRange(other._steps.ToArray());
        return this;
    }

    /// <summary>
    /// Calls something for every image, such as an operator of <c>MagickSharp.Operators</c> or a loop over its pixels. The
    /// image is changed in place. With a pipeline that several threads use, it is called by all of them.
    /// </summary>
    public ImagePipeline ForEach(Action<Image> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return Do("{foreach}", line => OperatorTable.RunAs("-foreach", line.Context, work));
    }

    // ---- Lists of images

    /// <summary>
    /// Works on images apart, as parentheses do: <paramref name="work"/> starts without any, fetches some with
    /// <see cref="CloneImage"/>, and what it leaves goes to the end of the list. Settings in there end with it.
    /// </summary>
    public ImagePipeline Group(Action<ImagePipeline> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        ImagePipeline inner = new();
        work(inner);
        return Do($"( {inner} )", line => line.Group(inner.Run));
    }

    /// <summary>Adds a copy of an image; negative numbers count from the end. In a <see cref="Group"/> it is one from outside.</summary>
    public ImagePipeline CloneImage(int index = -1) => Add("-clone", Index(index));
    /// <summary>Drops an image; negative numbers count from the end.</summary>
    public ImagePipeline DeleteImage(int index = -1) => Add("-delete", Index(index));
    public ImagePipeline SwapImages(int first = -1, int second = -2) => Add("-swap", $"{Index(first)},{Index(second)}");
    public ImagePipeline ReverseImages() => Add("-reverse");
    /// <summary>Adds copies of an image; negative numbers count from the end.</summary>
    public ImagePipeline DuplicateImage(int copies = 1, int index = -1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(copies);
        return Add("-duplicate", $"{Index(copies)},{Index(index)}");
    }
    /// <summary>Moves the last image to another place in the list; 0 is the start.</summary>
    public ImagePipeline InsertImage(int index) => Add("-insert", Index(index));
    /// <summary>Sorts the images by their file names, or mixes them; <see cref="WithSeed"/> makes that repeatable.</summary>
    public ImagePipeline ShuffleImages(ShuffleOrder order = ShuffleOrder.Random) => Add("-shuffle", Name(order));

    /// <summary>Joins all images to one, side by side or one below the other.</summary>
    public ImagePipeline Join(bool vertical = false) => Add(vertical ? "-append" : "+append");
    /// <summary><see cref="Join"/> with a gap, or an overlap if it is negative.</summary>
    public ImagePipeline Smush(int gap, bool vertical = false) => Add(vertical ? "-smush" : "+smush", Index(gap));
    /// <summary>Lays all images over each other, on the background colour.</summary>
    public ImagePipeline Flatten() => Add("-flatten");
    public ImagePipeline Layers(LayerMethod method) => Add("-layers", Name(method));
    /// <summary>Makes complete pictures of the frames of an animation, as most operations need them.</summary>
    public ImagePipeline Coalesce() => Add("-coalesce");
    /// <summary>Inserts steps between each two images.</summary>
    public ImagePipeline Morph(int steps) => Add("-morph", Index(steps));
    /// <summary>Combines the pixels of all images in one place to one image.</summary>
    public ImagePipeline EvaluateSequence(EvaluateOperator op) => Add("-evaluate-sequence", Name(op));

    /// <summary>How long the images are shown, in hundredths of a second.</summary>
    public ImagePipeline FrameDelay(int hundredths) => Add("-set", "delay", Index(hundredths));
    public ImagePipeline FrameDispose(DisposeMethod method) => Add("-set", "dispose", Name(method));

    // ---- With other images

    /// <summary>
    /// Lays an image over each image. The place counts from the gravity (<see cref="WithGravity"/>), by default from the top
    /// left.
    /// </summary>
    public ImagePipeline Composite(Image overlay, ComposeOperator compose = ComposeOperator.Over, int x = 0, int y = 0)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        return Composite(compose, x, y, overlay);
    }

    /// <summary>Lays an image over each image where a mask is bright. The mask has the size of the image below.</summary>
    public ImagePipeline Composite(Image overlay, Image mask, ComposeOperator compose = ComposeOperator.Over, int x = 0, int y = 0)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(mask);
        return Composite(compose, x, y, overlay, mask);
    }

    private ImagePipeline Composite(ComposeOperator compose, int x, int y, params Image[] others)
        => Do($"{{image}} -compose {compose} -geometry {OptionText.Offset(x, y)} -composite", line =>
        {
            MagickSettings settings = line.Context.Settings.Clone();
            settings.Compose = Name(compose);
            RunWith(line, "-composite", settings, others, OptionText.Offset(x, y));
        });

    /// <summary>Replaces colours by those of a picture of a gradient, chosen by the value of each channel.</summary>
    public ImagePipeline Clut(Image colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        return Do("{image} -clut", line => RunWith(line, "-clut", line.Context.Settings, [colors]));
    }

    /// <summary>Replaces colours by those of a Hald colour table.</summary>
    public ImagePipeline HaldClut(Image table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return Do("{image} -hald-clut", line => RunWith(line, "-hald-clut", line.Context.Settings, [table]));
    }

    /// <summary>Runs an operator that joins images on each image together with copies of others.</summary>
    private static void RunWith(CommandLine line, string option, MagickSettings settings, Image[] others, string? geometry = null)
    {
        if (!OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry)) throw new InvalidOperationException(option);
        List<Image> result = [];
        foreach (Image image in line.Context.Images)
        {
            Cancellation.Check();
            PipelineContext context = new() { Settings = settings, Images = [image, .. others.Select(static o => o.Clone())] };
            Image[] all = [.. context.Images];
            foreach (Image other in all.AsSpan(1)) settings.ApplyTo(other);
            if (geometry is not null) all[1].Attributes.Artifacts[BuiltinOperators.GeometryKey] = geometry;
            try { entry.Run(context, new OperatorArguments(option, [], settings)); }
            catch
            {
                foreach (Image i in all) i.Dispose();
                throw;
            }
            result.AddRange(context.Images);
        }
        line.Context.Images = result;
    }

    /// <summary>Reduces the colours to those of a picture; <see cref="WithDither"/> says how.</summary>
    public ImagePipeline Remap(Image palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        return Do("-remap {image}", line => OperatorTable.RunAs("-remap", line.Context, image => Quantization.Remap(image, palette, BuiltinOperators.GetQuantizeSettings(line.Context.Settings))));
    }

    /// <summary>Gives all images one common palette, of as many colours as one image can have.</summary>
    public ImagePipeline RemapTogether() => Add("+remap");

    /// <summary>
    /// Replaces each image by a picture of where it differs from another one: differences are in the colour of
    /// <see cref="WithHighlightColor"/>. <see cref="WithFuzz"/> says what counts as different.
    /// </summary>
    /// <seealso cref="ImageComparison.GetDistortion"/>
    public ImagePipeline Compare(Image other, Metric metric = Metric.RMSE) => Measure("-compare", other, metric);

    /// <summary>
    /// Replaces each image by a map of how well a smaller one fits at each place. The best place is in the properties
    /// "subimage:x", "subimage:y" and "subimage:similarity". As in the original, the search ends with the first row that fits at
    /// all; <see cref="ImageComparison.Search"/> can search on.
    /// </summary>
    public ImagePipeline Subimage(Image part, Metric metric = Metric.RMSE) => Measure("-subimage", part, metric);

    private ImagePipeline Measure(string option, Image other, Metric metric)
    {
        ArgumentNullException.ThrowIfNull(other);
        string name = Name(metric);
        return Do($"{{image}} -metric {name} {option}", line =>
        {
            MagickSettings settings = line.Context.Settings.Clone();
            settings.Options["metric"] = name;
            RunWith(line, option, settings, [other]);
        });
    }

    /// <summary>
    /// Lets operations change an area only. The place counts from the gravity (<see cref="WithGravity"/>). The operations have
    /// to keep the size of the image. This ends a <see cref="WriteMask"/>.
    /// </summary>
    public ImagePipeline Region(int width, int height, int x, int y, Action<ImagePipeline> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        ImagePipeline inner = new();
        work(inner);
        return Add("-region", Area(width, height, x, y)).Append(inner).Add("+region");
    }

    /// <summary>
    /// Lets the operations that follow change what is inside of a clipping path of the image only, or outside of it. Null ends
    /// that. Files of JPEG, TIFF and PSD can have such paths.
    /// </summary>
    /// <param name="name">The name of the path, or "#1" for the first one.</param>
    public ImagePipeline ClipPath(string? name = "#1", bool outside = false)
        => name is null ? Add("+clip") : Do($"{(outside ? "+" : "-")}clip-path {{{name}}}", line =>
        {
            MagickSettings settings = line.Context.Settings;
            OperatorTable.RunAs("-clip-path", line.Context, image => Masking.ClipPath(image, name, !outside, settings));
        });

    /// <summary>Protects pixels where a mask is dark from the operations that follow; null ends that.</summary>
    public ImagePipeline WriteMask(Image? mask) => Mask(mask, read: false);
    /// <summary>Hides pixels where a mask is dark from the operations that follow; null ends that.</summary>
    public ImagePipeline ReadMask(Image? mask) => Mask(mask, read: true);

    private ImagePipeline Mask(Image? mask, bool read)
    {
        string option = read ? "read-mask" : "write-mask";
        if (mask is null) return Add("+" + option);
        return Do($"-{option} {{image}}", line => OperatorTable.RunAs("-" + option, line.Context, image => Masking.Set(image, read, Masking.FromImage(image, mask))));
    }

    // ---- Notation

    private static string Index(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string Number(double value) => OptionText.Number(value);

    private static string Name<T>(T value) where T : struct, Enum
        => Enum.IsDefined(value) && value.ToString() is not "Undefined" and var name ? name : throw new ArgumentOutOfRangeException(nameof(value), value, null);

    /// <summary>"RADIUSxSIGMA"</summary>
    private static string Pair(double first, double second) => $"{Number(first)}x{Number(second)}";

    private static string Size(int width, int height, ResizeMode mode)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (width == 0 && height == 0) throw new ArgumentOutOfRangeException(nameof(width), "one side at least has to be given");
        string sign = mode switch
        {
            ResizeMode.Fit => "", ResizeMode.Fill => "^", ResizeMode.Stretch => "!", ResizeMode.ShrinkOnly => ">", ResizeMode.EnlargeOnly => "<",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
        return $"{(width > 0 ? Index(width) : "")}x{(height > 0 ? Index(height) : "")}{sign}";
    }

    private static string Area(int width, int height, int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        return $"{Index(width)}x{Index(height)}{OptionText.Offset(x, y)}";
    }

    private static string Area(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        return $"{Index(width)}x{Index(height)}";
    }
}

/// <summary>How an image gets into a size.</summary>
public enum ResizeMode
{
    /// <summary>As large as possible within the size, with its own proportions.</summary>
    Fit,
    /// <summary>As small as possible with the size covered, with its own proportions.</summary>
    Fill,
    /// <summary>Exactly the size.</summary>
    Stretch,
    /// <summary><see cref="Fit"/>, but smaller images stay as they are.</summary>
    ShrinkOnly,
    /// <summary><see cref="Fit"/>, but larger images stay as they are.</summary>
    EnlargeOnly,
}

/// <summary>What <see cref="ImagePipeline.Layers"/> does with a list of images, as -layers does.</summary>
public enum LayerMethod
{
    Coalesce, CompareAny, CompareClear, CompareOverlay, Dispose, Optimize, OptimizeFrame, OptimizePlus, OptimizeTransparency,
    RemoveDups, RemoveZero, Merge, Flatten, Mosaic, TrimBounds,
}

/// <summary>What <see cref="ImagePipeline.ShuffleImages"/> does.</summary>
public enum ShuffleOrder { Random, Ascending, Descending }
