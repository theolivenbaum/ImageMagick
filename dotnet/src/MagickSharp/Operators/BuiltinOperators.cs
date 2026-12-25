namespace MagickSharp.Operators;

/// <summary>
/// Hook points for operator families. Each family implements its partial method in Operators/&lt;Family&gt;*.cs;
/// families not yet ported compile away. Add a line here only for a brand-new family.
/// </summary>
internal static partial class BuiltinOperators
{
    internal static void RegisterAll(OperatorTable table)
    {
        RegisterTransform(table);
        RegisterResize(table);
        RegisterEffect(table);
        RegisterMorphology(table);
        RegisterStatistic(table);
        RegisterColor(table);
        RegisterEnhance(table);
        RegisterThreshold(table);
        RegisterComposite(table);
        RegisterCompare(table);
        RegisterDecorate(table);
        RegisterPaint(table);
        RegisterLayers(table);
        RegisterDistort(table);
        RegisterShear(table);
        RegisterQuantize(table);
        RegisterProfiles(table);
        RegisterVisual(table);
        RegisterDraw(table);
        RegisterProperty(table);
        RegisterMask(table);
        RegisterRearrange(table);
    }

    static partial void RegisterTransform(OperatorTable table);
    static partial void RegisterResize(OperatorTable table);
    static partial void RegisterEffect(OperatorTable table);
    static partial void RegisterMorphology(OperatorTable table);
    static partial void RegisterStatistic(OperatorTable table);
    static partial void RegisterColor(OperatorTable table);
    static partial void RegisterEnhance(OperatorTable table);
    static partial void RegisterThreshold(OperatorTable table);
    static partial void RegisterComposite(OperatorTable table);
    static partial void RegisterCompare(OperatorTable table);
    static partial void RegisterDecorate(OperatorTable table);
    static partial void RegisterPaint(OperatorTable table);
    static partial void RegisterLayers(OperatorTable table);
    static partial void RegisterDistort(OperatorTable table);
    static partial void RegisterShear(OperatorTable table);
    static partial void RegisterQuantize(OperatorTable table);
    static partial void RegisterProfiles(OperatorTable table);
    static partial void RegisterVisual(OperatorTable table);
    static partial void RegisterDraw(OperatorTable table);
    static partial void RegisterProperty(OperatorTable table);
    static partial void RegisterMask(OperatorTable table);
    static partial void RegisterRearrange(OperatorTable table);
}
