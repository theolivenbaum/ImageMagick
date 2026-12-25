using System.Collections.Frozen;

namespace MagickSharp.Operators;

/// <summary>
/// Runs operators on images with meta channels. The original's kernels treat a meta channel like a colour channel that is
/// independent of the others, so an operator that does the same here runs once on the picture and then once on each meta
/// channel, as a gray image with the alpha channel of the picture. Operators that change only colours leave
/// meta channels alone (<see cref="Image.ReplacePixels"/> keeps them), and some handle them on their own.
/// </summary>
internal static class MetaPlanes
{
    /// <summary>The bit of the first meta channel in a <see cref="ChannelMask"/> (MetaPixelChannels).</summary>
    public const int FirstChannel = 10;

    /// <summary>Operators that work on each channel independently, or move pixels.</summary>
    private static readonly FrozenSet<string> PerChannel = FrozenSet.ToFrozenSet(
    [
        "flip", "flop", "transpose", "transverse", "auto-orient", "roll", "chop", "shave", "crop", "rotate", "shear", "distort",
        "resize", "thumbnail", "sample", "scale", "adaptive-resize", "interpolative-resize", "resample",
        "blur", "gaussian-blur", "sharpen", "unsharp", "edge", "emboss", "motion-blur", "rotational-blur", "radial-blur",
        "convolve", "morphology", "statistic", "median", "mode", "noise", "despeckle", "local-contrast",
        "evaluate", "function", "negate", "level", "gamma", "swirl", "implode", "wave", "spread", "threshold", "perceptible", "clamp",
        "extent", "splice", "wavelet-denoise",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds the treatment of meta channels to an operator.</summary>
    public static Action<PipelineContext, OperatorArguments> Wrap(string name, Action<PipelineContext, OperatorArguments> run)
        => !PerChannel.Contains(name) ? run : (context, args) =>
        {
            if (context.Images.Exists(static i => i.MetaChannels > 0)) Run(context, args, run);
            else run(context, args);
        };

    private static void Run(PipelineContext context, OperatorArguments args, Action<PipelineContext, OperatorArguments> run)
    {
        Image[] sources = [.. context.Images.Select(static i => i.Clone())];
        try
        {
            run(context, args);
            int count = sources.Max(static i => i.MetaChannels);
            for (int m = 0; m < count; m++)
            {
                PipelineContext planes = new() { Settings = context.Settings };
                foreach (Image source in sources)
                    planes.Images.Add(m < source.MetaChannels ? Plane(source, m) : new Image(source.Width, source.Height, Colorspace.Gray));
                run(planes, args);
                foreach (Image plane in planes.Images) plane.Synchronize();
                for (int i = 0; i < planes.Images.Count && i < context.Images.Count; i++)
                {
                    Image plane = planes.Images[i], target = context.Images[i];
                    if (plane.Width == target.Width && plane.Height == target.Height && target.MetaChannels >= m) target.SetMetaPlane(m, plane);
                }
                foreach (Image plane in planes.Images) plane.Dispose();
            }
        }
        finally { foreach (Image source in sources) source.Dispose(); }
    }

    /// <summary>A meta channel as an image to run an operator on: gray, with the alpha channel, masks and settings of the picture.</summary>
    internal static Image Plane(Image source, int index)
    {
        Image plane = source.MetaPlane(index, withAlpha: true);
        ChannelMask mask = source.Attributes.ChannelMask;
        plane.Attributes.ChannelMask = mask & (ChannelMask.Alpha | ChannelMask.Sync) | (source.UpdatesMeta(index) ? ChannelMask.Red : 0);
        plane.Masks = source.Masks;
        return plane;
    }
}
