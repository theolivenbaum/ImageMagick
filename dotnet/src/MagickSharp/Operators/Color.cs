namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterColor(OperatorTable table)
    {
        table.Each("-colorspace", 1, static (image, args) => ColorspaceTransform.Convert(image, OptionParser.Enum<Colorspace>(args[0])));
        table.List("-set", 2, static (context, args) => SetProperty(context, args[0], args[1]));
        table.List("+set", 1, static (context, args) => SetProperty(context, args[0], null));
        table.Each("+colorspace", 0, static (image, _) => ColorspaceTransform.Convert(image, Colorspace.sRGB));
    }

    /// <summary>
    /// -set KEY VALUE and +set KEY. Handles "colorspace" (re-tags without converting) and the option:, artifact: and
    /// property: prefixes; other keys are stored as literal properties, without percent escapes.
    /// </summary>
    private static void SetProperty(PipelineContext context, string key, string? value)
    {
        if (TryPrefix(key, "option:", out string name))
        {
            foreach (Image image in context.Images) image.Attributes.Artifacts.Remove(name);
            Store(context.Settings.Options, name, value);
            return;
        }
        bool artifact = TryPrefix(key, "artifact:", out name);
        if (!artifact) _ = TryPrefix(key, "property:", out name);
        foreach (Image image in context.Images)
        {
            if (artifact) Store(image.Attributes.Artifacts, name, value);
            else if (value is not null && name.Equals("colorspace", StringComparison.OrdinalIgnoreCase))
                ColorspaceTransform.Assign(image, OptionParser.Enum<Colorspace>(value));
            else Store(image.Attributes.Properties, name, value);
        }

        static bool TryPrefix(string key, string prefix, out string rest)
        {
            bool match = key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            rest = match ? key[prefix.Length..] : key;
            return match;
        }

        static void Store(Dictionary<string, string> target, string key, string? value)
        {
            if (value is null) target.Remove(key);
            else target[key] = value;
        }
    }
}
