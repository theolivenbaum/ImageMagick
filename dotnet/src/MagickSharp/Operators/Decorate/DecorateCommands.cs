namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterDecorate(OperatorTable table)
    {
        table.Each("-border", 1, (image, args) =>
        {
            GeometryFlags flags = ParsePage(image, args[0], out Rect g);
            if ((flags & (GeometryFlags.Width | GeometryFlags.Height)) == 0) throw new MagickException($"invalid argument for option '-border': {args[0]}");
            Decorator.Border(image, g.Width, g.Height, ComposeOperators.Parse(args.Settings.Compose));
        });
        table.Each("-frame", 1, (image, args) =>
        {
            ParsePage(image, args[0], out Rect g);
            Decorator.Frame(image, g.Width, g.Height, g.X, g.Y, ComposeOperators.Parse(args.Settings.Compose));
        });
        table.Each("-raise", 1, Raise);
        table.Each("+raise", 1, Raise);

        static void Raise(Image image, OperatorArguments args)
        {
            ParsePage(image, args[0], out Rect g);
            Decorator.Raise(image, g.Width, g.Height, raise: !args.IsPlus);
        }
    }

    /// <summary>ParsePageGeometry(): a size relative to the virtual canvas; one dimension alone counts for both.</summary>
    private static GeometryFlags ParsePage(Image image, string text, out Rect region)
    {
        Rect page = image.Attributes.Page;
        region = new(0, 0, page.Width != 0 ? page.Width : image.Width, page.Height != 0 ? page.Height : image.Height);
        GeometryFlags flags = Geometry.ParseRect(text, ref region);
        if (flags == GeometryFlags.None) throw new MagickException($"invalid geometry '{text}'");
        if ((flags & GeometryFlags.Percent) != 0) (region.Width, region.Height) = (image.Width, image.Height);
        flags = Geometry.ParseMeta(text, ref region);
        if ((flags & (GeometryFlags.Width | GeometryFlags.Height)) != 0
            && (flags & (GeometryFlags.Percent | GeometryFlags.Separator)) != GeometryFlags.Separator)
        {
            if ((flags & GeometryFlags.Width) == 0) region.Width = region.Height;
            if ((flags & GeometryFlags.Height) == 0) region.Height = region.Width;
        }
        return flags;
    }
}
