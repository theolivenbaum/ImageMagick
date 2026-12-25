namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    /// <summary>Artifact holding the offset recorded by -geometry (the image->geometry field of the original).</summary>
    internal const string GeometryKey = "magicksharp:geometry";

    static partial void RegisterComposite(OperatorTable table)
    {
        table.List("-composite", 0, static (context, args) => CompositeCommand(context, args.Settings));
        table.Each("+geometry", 0, static (image, _) => image.Attributes.Artifacts.Remove(GeometryKey));
        table.List("-geometry", 1, static (context, args) =>
        {
            foreach (Image image in context.Images)
            {
                Rect region = default;
                if ((Geometry.ParseRect(args[0], ref region) & (GeometryFlags.X | GeometryFlags.Y)) != 0)
                    image.Attributes.Artifacts[GeometryKey] = args[0];
                else ResizeSource(image, args[0], args.Settings);
            }
        });
    }

    /// <summary>Resizes one image through the -resize operator of the resize family.</summary>
    internal static void ResizeSource(Image image, string geometry, MagickSettings settings)
    {
        Rect size = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta(geometry, ref size);
        if (size.Width == image.Width && size.Height == image.Height) return;
        if (!OperatorTable.Default.TryGet("-resize", out OperatorTable.Entry resize))
            throw new NotSupportedException("-geometry with a size needs the -resize operator");
        PipelineContext context = new() { Images = [image], Settings = settings };
        resize.Run(context, new OperatorArguments("-resize", [$"{size.Width}x{size.Height}!"], settings));
        if (!ReferenceEquals(context.Images[0], image)) image.ReplacePixels(context.Images[0]);
    }

    /// <summary>The -composite list operator: destination, source and optional mask become one image.</summary>
    private static void CompositeCommand(PipelineContext context, MagickSettings settings)
    {
        List<Image> images = context.Images;
        if (images.Count < 2) throw new MagickException("image sequence is required `-composite'");
        ComposeOperator compose = ComposeOperators.Parse(settings.Compose);
        bool clip = ComposeOperators.ClipsToSelf(compose);
        if (settings.Option("compose:clip-to-self") is { } text) clip = Compositor.IsTrue(text);
        if (settings.Option("compose:outside-overlay") is { } outside) clip = Compositor.IsFalse(outside);

        Image target = images[0], source = images[1];
        string? geometry = source.Attributes.Artifacts.GetValueOrDefault(GeometryKey);
        if (geometry is not null) ResizeSource(source, geometry, settings);
        Rect place = new(0, 0, source.Width, source.Height);
        Geometry.ParseRect(geometry, ref place);
        Geometry.AdjustForGravity(target.Width, target.Height, target.Attributes.Gravity, ref place);
        if (images.Count == 2)
        {
            Compositor.Composite(target, source, compose, clip, place.X, place.Y);
            context.ReplaceImages([target]);
            return;
        }

        Image mask = images[2], canvas = target.Clone();
        switch (compose)
        {
            case ComposeOperator.Blend:
                Compositor.Composite(target, source, compose, clip, place.X, place.Y);
                Compositor.Composite(target, mask, ComposeOperator.CopyAlpha, true, 0, 0);
                break;
            case ComposeOperator.Displace or ComposeOperator.Distort:
                Compositor.Composite(source, mask, ComposeOperator.CopyGreen, true, 0, 0);
                Compositor.Composite(target, source, compose, clip, place.X, place.Y);
                break;
            case ComposeOperator.SaliencyBlend or ComposeOperator.SeamlessBlend:
                Compositor.Composite(source, mask, ComposeOperator.CopyAlpha, true, 0, 0);
                Compositor.Composite(target, source, compose, clip, place.X, place.Y);
                break;
            default:
                using (Image overlaid = target.Clone())
                {
                    Compositor.Composite(overlaid, source, compose, clip, place.X, place.Y);
                    Compositor.Composite(overlaid, mask, ComposeOperator.CopyAlpha, true, 0, 0);
                    Compositor.Composite(target, overlaid, ComposeOperator.Over, clip, 0, 0);
                }
                break;
        }
        Compositor.Composite(canvas, target, compose is ComposeOperator.Displace or ComposeOperator.Distort
            ? ComposeOperator.Copy : ComposeOperator.Over, clip, 0, 0);
        context.ReplaceImages([canvas]);
    }
}
