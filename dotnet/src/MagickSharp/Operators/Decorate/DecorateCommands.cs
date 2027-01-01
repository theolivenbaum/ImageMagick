namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterDecorate(OperatorTable table)
    {
        table.Each("-border", 1, (image, args) =>
        {
            GeometryFlags flags = ImageGeometry.ParsePage(image, args[0], out Rect g);
            if (!args.Settings.Session.IsOlder && (flags & (GeometryFlags.Width | GeometryFlags.Height)) == 0)
                throw new MagickException($"invalid argument for option '-border' '{args[0]}'");
            Decorator.Border(image, g.Width, g.Height, ComposeOperators.Parse(args.Settings.Compose));
        });
        table.Each("-frame", 1, (image, args) =>
        {
            ImageGeometry.ParsePage(image, args[0], out Rect g);
            Decorator.Frame(image, g.Width, g.Height, g.X, g.Y, ComposeOperators.Parse(args.Settings.Compose));
        });
        table.Each("-raise", 1, Raise);
        table.Each("+raise", 1, Raise);

        static void Raise(Image image, OperatorArguments args)
        {
            ImageGeometry.ParsePage(image, args[0], out Rect g);
            Decorator.Raise(image, g.Width, g.Height, raise: !args.IsPlus);
        }
    }
}
