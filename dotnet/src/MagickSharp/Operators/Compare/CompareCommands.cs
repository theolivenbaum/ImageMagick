using System.Globalization;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterCompare(OperatorTable table)
    {
        table.List("-subimage", 0, (context, args) =>
        {
            List<Image> images = context.Images;
            if (images.Count < 2) throw new MagickException("no such image '-subimage'");
            Metric metric = args.Settings.Option("metric") is { } name ? OptionParser.Enum<Metric>(name) : Metric.Undefined;
            // The original passes 0 here: the search ends in the first row where a correlation is not negative.
            if (ImageComparison.Search(images[0], images[1], metric, out Rect offset, out double similarity, threshold: 0.0) is not { } map)
            {
                Session.Notify($"geometry does not contain image `{images[0].Attributes.FileName}'");
                return;
            }
            Dictionary<string, string> properties = map.Attributes.Properties;
            properties["subimage:similarity"] = similarity.ToString("G6", CultureInfo.InvariantCulture).ToLowerInvariant();
            properties["subimage:x"] = $"+{offset.X}";
            properties["subimage:y"] = $"+{offset.Y}";
            properties["subimage:offset"] = $"{offset.Width}x{offset.Height}+{offset.X}+{offset.Y}";
            context.ReplaceImages([map]);
        });
        table.List("-compare", 0, (context, args) =>
        {
            List<Image> images = context.Images;
            if (images.Count < 2) throw new MagickException("image sequence is required `-compare'");
            // These settings are stored under other names than the ones they are looked up by.
            foreach (string key in (ReadOnlySpan<string>)["highlight-color", "lowlight-color"])
                if (args.Settings.Option(key) is { } color) images[0].Attributes.Artifacts["compare:" + key] = color;
            Metric metric = args.Settings.Option("metric") is { } name ? OptionParser.Enum<Metric>(name) : Metric.Undefined;
            context.ReplaceImages([ImageComparison.Compare(images[0], images[1], metric, out _)]);
        });
    }
}
