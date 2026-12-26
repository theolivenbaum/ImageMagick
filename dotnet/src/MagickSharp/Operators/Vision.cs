namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    private static void RegisterVision(OperatorTable table)
    {
        table.Each("-connected-components", 1, static (image, a) =>
        {
            if (Geometry.Parse(a[0], out GeometryInfo g) == 0) throw new MagickException($"invalid argument for option '-connected-components': {a[0]}");
            using StreamWriter output = a.Settings.OpenOutput();
            ConnectedComponents.Apply(image, (int)g.Rho, output, a.Settings.Precision);
        });
        table.List("-hough-lines", 1, static (context, a) =>
        {
            GeometryFlags f = Geometry.Parse(a[0], out GeometryInfo g);
            if ((f & (GeometryFlags.Rho | GeometryFlags.Sigma)) == 0 || !IsSize(g.Rho) || !IsSize(g.Sigma) || !IsSize(g.Xi)) throw Invalid("-hough-lines", a[0]);
            int width = (int)g.Rho, height = (f & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : width, least = (f & GeometryFlags.Xi) != 0 ? (int)g.Xi : 40;
            context.ReplaceImages(context.Images.SelectMany(i => HoughLines.Apply(i, width, height, least, a.Settings)));
        });
        table.Each("-mean-shift", 1, static (image, a) =>
        {
            GeometryFlags f = Geometry.Parse(a[0], out GeometryInfo g);
            if ((f & (GeometryFlags.Rho | GeometryFlags.Sigma)) == 0 || !IsSize(g.Rho) || !IsSize(g.Sigma)) throw Invalid("-mean-shift", a[0]);
            double distance = (f & GeometryFlags.Xi) == 0 ? 0.10 * Quantum.Range : (f & GeometryFlags.Percent) != 0 ? Quantum.Range * g.Xi / 100.0 : g.Xi;
            MeanShift.Apply(image, (int)g.Rho, (f & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : 1, distance);
        });
        table.Each("-segment", 1, static (image, a) =>
        {
            GeometryFlags f = Geometry.Parse(a[0], out GeometryInfo g);
            if ((f & (GeometryFlags.Rho | GeometryFlags.Sigma)) == 0) throw Invalid("-segment", a[0]);
            using StreamWriter output = a.Settings.OpenOutput();
            Segmentation.Apply(image, g.Rho, (f & GeometryFlags.Sigma) != 0 ? g.Sigma : 1.0, a.Settings.Option("verbose") is null ? null : output);
        });
        // The numbers appear in the verbose output of -identify; see ImageFeatures.
        table.Each("-features", 1, static (image, a) =>
        {
            image.Attributes.SetArtifact("identify:features", a[0]);
            image.Attributes.SetArtifact("verbose", "true");
        });
        table.Each("-moments", 0, static (image, _) =>
        {
            image.Attributes.SetArtifact("identify:moments", "true");
            image.Attributes.SetArtifact("verbose", "true");
        });
        table.Each("+moments", 0, static (image, _) => image.Attributes.Artifacts.Remove("identify:moments"));
        table.Each("-unique", 0, static (image, _) =>
        {
            image.Attributes.SetArtifact("identify:unique-colors", "true");
            image.Attributes.SetArtifact("verbose", "true");
        });
        table.Each("+unique", 0, static (image, _) => image.Attributes.Artifacts.Remove("identify:unique-colors"));
        table.Each("+features", 0, static (image, a) => image.Attributes.Artifacts.Remove("identify:features"));
    }

    /// <summary>CLIInvalidSizeArg()</summary>
    private static bool IsSize(double v) => v >= 0.0 && v <= int.MaxValue / 4;
    private static MagickException Invalid(string option, string argument) => new($"invalid argument for option '{option}': {argument}");
}
