namespace MagickSharp.Operators;

/// <summary>Compose methods (CompositeOperator), named as on the command line.</summary>
public enum ComposeOperator
{
    Undefined, Alpha, Atop, Blend, Blur, Bumpmap, ChangeMask, Clear, ColorBurn, ColorDodge, Colorize, CopyBlack,
    CopyBlue, Copy, CopyCyan, CopyGreen, CopyMagenta, CopyAlpha, CopyRed, CopyYellow, Darken, DarkenIntensity,
    Difference, Displace, Dissolve, Distort, DivideDst, DivideSrc, DstAtop, Dst, DstIn, DstOut, DstOver, Exclusion,
    HardLight, HardMix, Hue, In, Intensity, Lighten, LightenIntensity, LinearBurn, LinearDodge, LinearLight, Luminize,
    Mathematics, MinusDst, MinusSrc, Modulate, ModulusAdd, ModulusSubtract, Multiply, None, Out, Over, Overlay,
    PegtopLight, PinLight, Plus, Replace, Saturate, Screen, SoftLight, SrcAtop, Src, SrcIn, SrcOut, SrcOver, Threshold,
    VividLight, Xor, Stereo, Freeze, Interpolate, Negate, Reflect, SoftBurn, SoftDodge, Stamp, RMSE, SaliencyBlend,
    SeamlessBlend, Divide,
}

public static class ComposeOperators
{
    /// <summary>Parses a -compose value; null means Over, as for the list operators of the original.</summary>
    public static ComposeOperator Parse(string? name)
    {
        if (name is null) return ComposeOperator.Over;
        return name.Replace("-", "").Replace("_", "").ToLowerInvariant() switch
        {
            "add" => ComposeOperator.ModulusAdd,
            "subtract" => ComposeOperator.ModulusSubtract,
            "minus" => ComposeOperator.MinusDst,
            "copyopacity" => ComposeOperator.CopyAlpha,
            // Internal to the original as well: not in its option table.
            "alpha" => throw new MagickException($"unrecognized compose operator '{name}'"),
            _ => OptionParser.TryEnum(name, out ComposeOperator c) ? c
                : throw new MagickException($"unrecognized compose operator '{name}'"),
        };
    }

    /// <summary>GetCompositeClipToSelf(): whether the canvas outside the source keeps its pixels by default.</summary>
    public static bool ClipsToSelf(ComposeOperator compose) => compose is not (ComposeOperator.Clear
        or ComposeOperator.Src or ComposeOperator.In or ComposeOperator.SrcIn or ComposeOperator.Out
        or ComposeOperator.SrcOut or ComposeOperator.DstIn or ComposeOperator.DstAtop or ComposeOperator.CopyAlpha
        or ComposeOperator.ChangeMask);
}
