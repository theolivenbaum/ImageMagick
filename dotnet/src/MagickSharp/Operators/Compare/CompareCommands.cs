namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterCompare(OperatorTable table)
    {
        table.List("-compare", 0, (context, args) =>
        {
            List<Image> images = context.Images;
            if (images.Count < 2) throw new MagickException("image sequence required '-compare'");
            // These settings are stored under other names than the ones they are looked up by.
            foreach (string key in (ReadOnlySpan<string>)["highlight-color", "lowlight-color"])
                if (args.Settings.Option(key) is { } color) images[0].Attributes.Artifacts["compare:" + key] = color;
            Metric metric = args.Settings.Option("metric") is { } name ? OptionParser.Enum<Metric>(name) : Metric.Undefined;
            context.ReplaceImages([ImageComparison.Compare(images[0], images[1], metric, out _)]);
        });
    }
}
