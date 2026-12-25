namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterLayers(OperatorTable table)
    {
        table.List("-append", 0, (c, _) => c.ReplaceImages([ImageJoiner.Append(NonEmpty(c), stack: true)]));
        table.List("+append", 0, (c, _) => c.ReplaceImages([ImageJoiner.Append(NonEmpty(c), stack: false)]));
        table.List("-smush", 1, (c, a) => c.ReplaceImages([ImageJoiner.Smush(NonEmpty(c), stack: true, OptionParser.Integer(a[0]))]));
        table.List("+smush", 1, (c, a) => c.ReplaceImages([ImageJoiner.Smush(NonEmpty(c), stack: false, OptionParser.Integer(a[0]))]));
        table.List("-layers", 1, (c, a) => Layers(c, a[0], a.Settings));
        table.List("-flatten", 0, (c, a) => Layers(c, "flatten", a.Settings));
        table.List("-mosaic", 0, (c, a) => Layers(c, "mosaic", a.Settings));
        table.List("-coalesce", 0, (c, a) => Layers(c, "coalesce", a.Settings));
        table.List("-deconstruct", 0, (c, a) => Layers(c, "compareany", a.Settings));
    }

    private static List<Image> NonEmpty(PipelineContext context)
        => context.Images.Count > 0 ? context.Images : throw new MagickException("no images defined");

    private static void Layers(PipelineContext context, string method, MagickSettings settings)
    {
        List<Image> images = NonEmpty(context);
        switch (method.Replace("-", "").Replace("_", "").ToLowerInvariant())
        {
            case "coalesce": context.ReplaceImages(ImageLayers.Coalesce(images)); break;
            case "compareany": context.ReplaceImages(ImageLayers.Compare(images, LayerDifference.Any)); break;
            case "compareclear": context.ReplaceImages(ImageLayers.Compare(images, LayerDifference.Clear)); break;
            case "compareoverlay": context.ReplaceImages(ImageLayers.Compare(images, LayerDifference.Overlay)); break;
            case "dispose": context.ReplaceImages(ImageLayers.DisposeFrames(images)); break;
            case "optimizeframe": context.ReplaceImages(ImageLayers.OptimizeFrames(images, addFrames: false)); break;
            case "optimizeplus": context.ReplaceImages(ImageLayers.OptimizeFrames(images, addFrames: true)); break;
            case "optimizetransparency": ImageLayers.OptimizeTransparency(images); break;
            case "optimize":
                List<Image> frames = ImageLayers.Coalesce(images);
                context.ReplaceImages(ImageLayers.OptimizeFrames(frames, addFrames: false));
                foreach (Image frame in frames) frame.Dispose();
                ImageLayers.OptimizeTransparency(context.Images);
                if (!OperatorTable.Default.TryGet("+remap", out OperatorTable.Entry remap))
                    throw new NotSupportedException("-layers optimize needs the +remap operator");
                remap.Run(context, new OperatorArguments("+remap", [], settings));
                break;
            case "removedups": context.ReplaceImages(ImageLayers.RemoveDuplicates(images)); break;
            case "removezero": context.ReplaceImages(ImageLayers.RemoveZeroDelay(images)); break;
            case "merge": context.ReplaceImages([ImageLayers.Merge(images, MergeMethod.Merge)!]); break;
            case "flatten": context.ReplaceImages([ImageLayers.Merge(images, MergeMethod.Flatten)!]); break;
            case "mosaic": context.ReplaceImages([ImageLayers.Merge(images, MergeMethod.Mosaic)!]); break;
            case "trimbounds": ImageLayers.Merge(images, MergeMethod.TrimBounds); break;
            case "composite": CompositeLists(context, settings); break;
            default: throw new MagickException($"unrecognized layer method '{method}'");
        }
    }

    /// <summary>-layers composite: the lists before and after the first NULL: image are combined.</summary>
    private static void CompositeLists(PipelineContext context, MagickSettings settings)
    {
        List<Image> images = context.Images;
        int split = images.FindIndex(1, i => i.Attributes.Format.Equals("NULL", StringComparison.OrdinalIgnoreCase));
        if (split < 1 || split == images.Count - 1) throw new MagickException("missing null: separator 'layers composite'");
        List<Image> source = images[(split + 1)..];
        Rect place = default, canvas = images[0].Attributes.Page, layer = source[0].Attributes.Page;
        Geometry.ParseRect(images[0].Attributes.Artifacts.GetValueOrDefault(GeometryKey), ref place);
        place.Width = layer.Width != 0 ? layer.Width : source[0].Width;
        place.Height = layer.Height != 0 ? layer.Height : source[0].Height;
        Geometry.AdjustForGravity(canvas.Width != 0 ? canvas.Width : images[0].Width,
            canvas.Height != 0 ? canvas.Height : images[0].Height, images[0].Attributes.Gravity, ref place);
        context.ReplaceImages(ImageLayers.Composite(images[..split], ComposeOperators.Parse(settings.Compose), source, place.X, place.Y));
    }
}
