using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>Scalar parameters of the compose methods, parsed from "compose:args".</summary>
internal readonly record struct BlendArguments(double SourceDissolve, double CanvasDissolve, double A, double B, double C,
    double D, double Amount, double Threshold, bool Sync);

/// <summary>Result coverage: the alpha used to un-premultiply colours, and the alpha stored in the canvas.</summary>
internal interface ICoverage
{
    /// <summary>"alpha" in CompositeImage(), normalised.</summary>
    static abstract Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a);

    /// <summary>The alpha sample to store, normalised.</summary>
    static abstract Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha);
}

/// <summary>
/// Colour of a compose method. sc/dc are samples in quantum units; sca/dca are normalised and premultiplied. Returns
/// quantum units.
/// </summary>
internal interface IBlend
{
    static abstract Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
        Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a);
}

/// <summary>Blend function B(S, D) of straight, normalised colours; the common form of most separable methods.</summary>
internal interface IStraightBlend
{
    static abstract Vector512<double> Blend(Vector512<double> s, Vector512<double> d);
}

/// <summary>Vector building blocks named after their C counterparts.</summary>
internal static class BlendMath
{
    public static Vector512<double> One { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512<double>.One; }
    public static Vector512<double> Zero { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512<double>.Zero; }
    public static Vector512<double> Full { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create((double)Quantum.Range); }
    public static Vector512<double> Scale { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(Quantum.Scale); }
    public static Vector512<double> Eps { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(Quantum.Epsilon); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> K(double v) => Vector512.Create(v);

    /// <summary>RoundToUnity().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Unit(Vector512<double> v) => Vector512.MinNative(Vector512.MaxNative(v, Zero), One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> If(Vector512<double> condition, Vector512<double> yes, Vector512<double> no)
        => Vector512.ConditionalSelect(condition, yes, no);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Less(Vector512<double> a, Vector512<double> b) => Vector512.LessThan(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> AtMost(Vector512<double> a, Vector512<double> b) => Vector512.LessThanOrEqual(a, b);

    /// <summary>|v| &lt; MagickEpsilon.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Tiny(Vector512<double> v) => Less(Vector512.Abs(v), Eps);

    /// <summary>MagickSafeReciprocal().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Reciprocal(Vector512<double> v)
        => If(Tiny(v), If(Less(v, Zero), K(-1.0 / Quantum.Epsilon), K(1.0 / Quantum.Epsilon)), One / v);

    /// <summary>premultiplied/alpha, or 0 without coverage.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Ratio(Vector512<double> premultiplied, Vector512<double> alpha)
        => Vector512.GreaterThan(alpha, Zero) & (premultiplied / alpha);

    /// <summary>Weights a blend result by the coverage of both images, then un-premultiplies.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> Mix(Vector512<double> blend, Vector512<double> sa, Vector512<double> da,
        Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma)
        => Full * gamma * Unit(sa * da * blend + sca * (One - da) + dca * (One - sa));
}
