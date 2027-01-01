using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    /// <summary>The fill colour of a new DrawInfo, "#000F": opaque, but with an alpha channel.</summary>
    internal static readonly PixelColor DefaultFill = PixelColor.FromBytes(0, 0, 0) with { HasAlpha = true };

    static partial void RegisterPaint(OperatorTable table)
    {
        table.Each("-opaque", 1, Opaque);
        table.Each("+opaque", 1, Opaque);
        table.Each("-transparent", 1, Transparent);
        table.Each("+transparent", 1, Transparent);
        table.Each("-floodfill", 2, FloodFill);
        table.Each("+floodfill", 2, FloodFill);
        table.Each("-paint", 1, (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if ((flags & (GeometryFlags.Rho | GeometryFlags.Sigma)) == 0) throw new MagickException($"invalid argument for option '-paint': {args[0]}");
            image.ReplacePixels(Painter.Oil(image, g.Rho, g.Sigma));
        });

        static void Opaque(Image image, OperatorArguments args)
            => Painter.Opaque(image, ColorParser.Parse(args[0]), args.Settings.Fill ?? DefaultFill, args.IsPlus);

        static void Transparent(Image image, OperatorArguments args)
            => Painter.Transparent(image, ColorParser.Parse(args[0]), 0f, args.IsPlus);

        static void FloodFill(Image image, OperatorArguments args)
        {
            ImageGeometry.ParsePage(image, args[0], out Rect at);
            using Image? pattern = ImagePainter.LoadPattern(args.Settings, "fill-pattern");
            Painter.FloodFill(image, at.X, at.Y, ColorParser.Parse(args[1]), args.Settings.Fill ?? DefaultFill, args.IsPlus, pattern);
        }
    }
}
