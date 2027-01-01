using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterDraw(OperatorTable table)
    {
        table.Each("-draw", 1, (image, args) =>
        {
            DrawInfo info = CreateDrawInfo(args.Settings);
            info.Primitive = args[0];
            MvgInterpreter.Draw(image, info);
        });
        table.Each("-annotate", 2, (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if (flags == 0) throw new MagickException($"invalid argument for option -annotate `{args[0]}'");
            double rotate = PrimitiveTracer.Radians(g.Rho % 360.0);
            double slant = (flags & GeometryFlags.Sigma) != 0 ? PrimitiveTracer.Radians(g.Sigma % 360.0) : rotate;
            DrawInfo info = CreateDrawInfo(args.Settings);
            info.Text = PropertyText.Interpret(args[1], image, args.Settings);
            info.Affine = info.Affine with { Sx = Math.Cos(rotate), Rx = Math.Sin(rotate), Ry = -Math.Sin(slant), Sy = Math.Cos(slant) };
            AnnotatePainter.Annotate(image, info, g.Xi, g.Psi);
        });
    }

    /// <summary>The command line's drawing settings as a graphic context.</summary>
    internal static DrawInfo CreateDrawInfo(MagickSettings s, bool patterns = true)
    {
        DrawInfo info = new()
        {
            Gravity = s.Gravity ?? Gravity.Undefined,
            Font = s.Option("font"),
            Family = s.Option("family"),
            Weight = TypeCatalog.Weight(s.Option("weight") ?? ""),
            Density = s.Density,
            StrokeAntialias = s.Option("antialias") != "false",
            TextAntialias = s.Option("antialias") != "false",
        };
        if (s.Fill is { } fill) info.Fill = fill;
        if (s.Stroke is { } stroke) info.Stroke = stroke;
        if (s.BorderColor is { } border) info.BorderColor = border;
        if ((s.Option("undercolor") ?? s.Option("box")) is { } under) info.Undercolor = ColorParser.TryParse(under, out PixelColor c) ? c : PixelColor.FromBytes(0, 0, 0);
        info.StrokeWidth = Number("strokewidth", 1.0);
        info.PointSize = Number("pointsize", 12.0);
        info.Kerning = Number("kerning", 0.0);
        info.InterlineSpacing = Number("interline-spacing", 0.0);
        info.InterwordSpacing = Number("interword-spacing", 0.0);
        if (s.Option("style") is { } style) info.Style = OptionParser.Enum<FontStyle>(style);
        if (s.Option("stretch") is { } stretch) info.Stretch = OptionParser.Enum<FontStretch>(stretch);
        if (s.Option("direction") is { } direction) info.Direction = OptionParser.Enum<TextDirection>(direction);
        if (s.Option("affine") is { } affine) info.Affine = ParseAffine(affine);
        info.WordBreak = (s.Option("word-break") ?? "").Replace("-", "").Equals("breakword", StringComparison.OrdinalIgnoreCase);
        if (!patterns) return info;
        info.StrokePattern = ImagePainter.LoadPattern(s, "stroke-pattern");
        info.FillPattern = ImagePainter.LoadPattern(s, "fill-pattern");
        return info;

        double Number(string key, double fallback) => s.Option(key) is { } v ? OptionParser.Number(v) : fallback;
    }

    /// <summary>ParseAffineGeometry(): sx,rx,ry,sy[,tx,ty]. What is missing stays as it is in the unit matrix.</summary>
    private static Affine ParseAffine(string text)
    {
        Span<double> v = [1, 0, 0, 1, 0, 0];
        string[] parts = text.Split([',', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(parts.Length, 6); i++) v[i] = OptionParser.Number(parts[i]);
        return new(v[0], v[1], v[2], v[3], v[4], v[5]);
    }

    /// <summary>Whether -affine names a transformation that can be inverted.</summary>
    internal static bool IsAffine(string text)
    {
        Affine a = ParseAffine(text);
        return Math.Abs(a.Sx * a.Sy - a.Rx * a.Ry) >= Quantum.Epsilon;
    }
}
