namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    private static void RegisterVision(OperatorTable table)
    {
        table.Each("-connected-components", 1, static (image, a) =>
        {
            if (Geometry.Parse(a[0], out GeometryInfo g) == 0) throw new MagickException($"invalid argument for option '-connected-components': {a[0]}");
            ConnectedComponents.Apply(image, (int)g.Rho, Console.Out, a.Settings.Precision);
        });
    }
}
