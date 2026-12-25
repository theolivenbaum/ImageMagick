namespace MagickSharp.Operators.Drawing;

internal readonly record struct TextMetrics(double Ascent, double Descent, double Width, double Height, double MaxAdvance,
    Bounds Bounds, PointD Origin);

internal static class AnnotatePainter
{
    public static void Annotate(DrawSurface surface, DrawInfo info, double x, double y) => throw new NotSupportedException("text");
    public static TextMetrics Measure(DrawInfo info) => throw new NotSupportedException("text");
}
