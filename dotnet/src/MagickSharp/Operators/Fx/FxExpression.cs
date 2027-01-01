using MagickSharp.Operators.Fx;

namespace MagickSharp.Operators;

/// <summary>
/// Expands an escape such as "%[mean]", brackets included, to text; null or empty when there is no such property.
/// </summary>
public delegate string? FxPropertyLookup(Image image, string escape);

/// <summary>
/// A compiled fx expression over a list of images: the evaluator behind -fx and the %[fx:...], %[pixel:...] and %[hex:...]
/// escapes. Port of MagickCore/fx.c. Values are 0..1 for the quantum range.
/// </summary>
public sealed class FxExpression
{
    /// <summary>The channel %[fx:...] is evaluated for: pixels give their first channel, statistics cover all.</summary>
    public const int CompositeChannel = FxChannel.Composite;

    private readonly Lazy<PixelStatistics>[] _statistics;
    private readonly Lazy<int>[] _depths;
    private readonly MagickSettings _settings;

    /// <param name="images">u is the first image, v the second.</param>
    /// <param name="index">Which image is s, the one evaluated over.</param>
    /// <param name="settings">Supplies the seed for rand().</param>
    /// <param name="properties">Expands escapes inside the expression, for example by the property interpreter.</param>
    /// <exception cref="MagickException">The expression is malformed.</exception>
    public FxExpression(IReadOnlyList<Image> images, int index, string text, MagickSettings? settings = null,
        FxPropertyLookup? properties = null)
    {
        if ((uint)index >= images.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (text.Length > 1 && text[0] == '@') text = ReadFile(text[1..]);
        Images = [.. images];
        ImageIndex = index;
        _settings = settings ?? new();
        properties ??= (image, escape) => PropertyText.Interpret(escape, image, _settings, images);
        (Elements, SymbolCount) = FxParser.Parse(Images[index], Images.Length, text, properties);
        _statistics = Array.ConvertAll(Images, static i => new Lazy<PixelStatistics>(() => PixelStatistics.Measure(i)));
        _depths = Array.ConvertAll(Images, static i => new Lazy<int>(() => PixelStatistics.Depth(i)));
    }

    internal Image[] Images { get; }
    internal int ImageIndex { get; }
    internal FxElement[] Elements { get; }
    internal int SymbolCount { get; }
    /// <summary>Whether there is no expression at all: then pixels stay as they are, and %[fx:] is empty.</summary>
    internal bool IsEmpty => Elements.Length == 0;

    /// <summary>Evaluates an expression once, as %[fx:...] does.</summary>
    public static double Evaluate(IReadOnlyList<Image> images, int index, string text, MagickSettings? settings = null,
        FxPropertyLookup? properties = null)
        => new FxExpression(images, index, text, settings, properties).Evaluate(CompositeChannel);

    /// <summary>
    /// Evaluates for one pixel. <paramref name="channel"/> is 0 to 4 for red, green, blue, black and alpha, or
    /// <see cref="CompositeChannel"/>.
    /// </summary>
    /// <exception cref="MagickException">For example on division by zero.</exception>
    public double Evaluate(int channel, int x = 0, int y = 0) => new FxMachine(this, _settings).Run(channel, x, y);

    /// <summary>Evaluates for every pixel and channel of the current image (FxImage).</summary>
    public Image Apply()
    {
        Image source = Images[ImageIndex];
        int channels = source.Channels;
        bool[] update = new bool[5];
        source.GetUpdateFlags(update);
        bool meta = Images.Any(static i => i.MetaChannels > 0), any = update.AsSpan(0, channels).Contains(true);
        for (int m = 0; m < source.MetaChannels; m++) any |= source.UpdatesMeta(m);
        if (!any || IsEmpty) return source.Clone();
        if (meta) return ApplyWithMeta(source, update);
        Image result = source.CloneEmpty(source.Width, source.Height);
        // Each channel of each pixel draws random virtual pixels of its own.
        bool random = Images.Any(static i => i.Attributes.VirtualPixel == VirtualPixelMethod.Random);
        FxPlan? plan = random ? null : FxPlan.TryCreate(this, update);
        bool copies = update.AsSpan(0, channels).Contains(false);
        long cost = channels * (8L + Elements.Length);
        int threads = RowParallel.MaxThreads;
        if (plan is not null)
        {
            RowParallel.ForRange(source.Height, source.Width * cost, (from, to) =>
            {
                using FxColumns columns = new(this, plan, new FxMachine(this, _settings), update);
                for (int y = from; y < to; y++)
                {
                    if (copies) source.Row(y).CopyTo(result.MutableRow(y));
                    columns.Row(y, result.MutableRow(y));
                }
            });
            return result;
        }
        bool sequential = random || IsSequential();
        void Rows(int from, int to)
        {
            FxMachine machine = new(this, _settings);
            for (int y = from; y < to; y++)
            {
                Span<float> q = result.MutableRow(y);
                if (copies) source.Row(y).CopyTo(q);
                machine.Row(y, 0, source.Width, q, update);
            }
        }
        if (sequential) Rows(0, source.Height);
        else RowParallel.ForRange(source.Height, source.Width * cost * 4, Rows);
        return result;
    }

    /// <summary>The same with meta channels in any image, one pixel and channel after the other.</summary>
    private Image ApplyWithMeta(Image source, bool[] update)
    {
        Image result = source.Clone();
        _planes = Array.ConvertAll(Images, static i => MetaPlanes.All(i));
        try
        {
            void Rows(int from, int to)
            {
                FxMachine machine = new(this, _settings);
                for (int y = from; y < to; y++) machine.RowWithMeta(y, result, update);
            }
            if (Images.Any(static i => i.Attributes.VirtualPixel == VirtualPixelMethod.Random) || IsSequential()) Rows(0, source.Height);
            else RowParallel.ForRange(source.Height, (long)source.Width * (source.Channels + source.MetaChannels) * (8 + Elements.Length) * 4, Rows);
        }
        finally
        {
            foreach (Image[] planes in _planes) foreach (Image plane in planes) plane.Dispose();
            _planes = null;
        }
        return result;
    }

    private Image[][]? _planes;

    /// <summary>A meta channel as an image, with alpha if the picture has it; null when the image has no such channel.</summary>
    internal Image? Plane(int image, int channel)
        => _planes is not null && channel - FxChannel.Meta < _planes[image].Length ? _planes[image][channel - FxChannel.Meta] : null;

    /// <summary>
    /// Whether pixels must be visited in order: seeded random numbers, debug output, or a user symbol that is read before the
    /// expression sets it and so carries over from the previous pixel.
    /// </summary>
    private bool IsSequential()
    {
        bool[] written = new bool[SymbolCount];
        // For the targets of jumps: what is written on every way there.
        Dictionary<int, bool[]> arriving = [];
        bool reached = true;
        for (int i = 0; i < Elements.Length; i++)
        {
            if (arriving.TryGetValue(i, out bool[]? other))
            {
                for (int s = 0; s < written.Length; s++) written[s] = other[s] && (written[s] || !reached);
                reached = true;
            }
            FxElement e = Elements[i];
            if (e.Op == FxOp.Debug || e.Op == FxOp.Rand && _settings.Option("seed") is not null) return true;
            if (e.Op == FxOp.CopyTo) written[e.Index] = true;
            else if ((e.Op == FxOp.CopyFrom || FxTables.IsInPlace(e.Op)) && !written[e.Index]) return true;
            else if (e.Op is FxOp.Goto or FxOp.GotoCheck or FxOp.IfZeroGoto or FxOp.IfNotZeroGoto)
            {
                // On the way back more is written than on the way there.
                if (e.Index > i)
                {
                    if (!arriving.TryGetValue(e.Index, out bool[]? ways)) arriving[e.Index] = (bool[])written.Clone();
                    else for (int s = 0; s < ways.Length; s++) ways[s] &= written[s];
                }
                reached = e.Op is FxOp.IfZeroGoto or FxOp.IfNotZeroGoto;
            }
        }
        return false;
    }

    /// <summary>Statistics or header value of an image. <paramref name="channel"/> may be a qualifier.</summary>
    internal double Attribute(FxOp attribute, int image, int channel)
    {
        Image i = Images[image];
        ImageAttributes a = i.Attributes;
        switch (attribute)
        {
            case FxOp.Depth or FxOp.BitDepth: return _depths[image].Value;
            case FxOp.Extent: return a.OpenSize;
            case FxOp.PageX: return a.Page.X;
            case FxOp.PageY: return a.Page.Y;
            case FxOp.PageWidth: return a.Page.Width;
            case FxOp.PageHeight: return a.Page.Height;
            case FxOp.PrintSizeX: return Quantum.SafeReciprocal(a.ResolutionX) * i.Width;
            case FxOp.PrintSizeY: return Quantum.SafeReciprocal(a.ResolutionY) * i.Height;
            case FxOp.Quality: return a.Quality;
            case FxOp.ResolutionX: return a.ResolutionX;
            case FxOp.ResolutionY: return a.ResolutionY;
            case FxOp.Height: return i.Height;
            case FxOp.Width: return i.Width;
            case FxOp.Count: return Images.Length;
            case FxOp.Index: return image;
        }
        if (!FxTables.IsPerChannel(attribute)) return 0.0;
        PixelStatistics all = _statistics[image].Value;
        ChannelStatistics s = channel != FxChannel.Composite ? all[channel] : all.Composite;
        return attribute switch
        {
            FxOp.Mean => s.Mean * Quantum.Scale,
            FxOp.Median => s.Median * Quantum.Scale,
            FxOp.Minima => s.Minima * Quantum.Scale,
            FxOp.Maxima => s.Maxima * Quantum.Scale,
            FxOp.StandardDeviation => s.StandardDeviation * Quantum.Scale,
            FxOp.Skewness => s.Skewness,
            _ => s.Kurtosis,
        };
    }

    /// <summary>The channel an attribute covers for a qualifier while evaluating <paramref name="channel"/>.</summary>
    internal static int AttributeChannel(int qualifier, int channel) => qualifier switch
    {
        FxChannel.None => FxChannel.Composite,
        FxChannel.This => channel,
        _ => qualifier,
    };

    /// <summary>The channel a pixel reference reads for a qualifier while evaluating <paramref name="channel"/>.</summary>
    internal static int PixelChannel(int qualifier, int channel)
        => qualifier is FxChannel.None or FxChannel.This or FxChannel.Composite
            ? channel == FxChannel.Composite ? 0 : channel : qualifier;

    /// <summary>
    /// Where a channel is inside a pixel. Like the original, a channel the image lacks reads the first sample.
    /// </summary>
    internal static int Offset(Image image, int channel) => channel switch
    {
        FxChannel.Alpha => Math.Max(image.AlphaIndex, 0),
        _ => channel < image.ColorChannels ? channel : 0,
    };

    internal static bool HasChannel(Image image, int channel) => channel switch
    {
        FxChannel.Alpha => image.HasAlpha,
        3 => image.ColorChannels == 4,
        _ => true,
    };

    /// <summary>Whether interpolation weights the channel by alpha: not outside the channel mask.</summary>
    internal static bool IsWeighted(Image image, int channel)
        => image.HasAlpha && channel != FxChannel.Alpha && ((int)image.Attributes.ChannelMask >> channel & 1) != 0;

    private static string ReadFile(string path)
    {
        try { return File.ReadAllText(path).TrimEnd('\0'); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new MagickException($"fx: cannot read '{path}'", e);
        }
    }
}
