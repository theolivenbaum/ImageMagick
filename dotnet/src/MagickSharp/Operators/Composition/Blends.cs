using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.Operators.BlendMath;

namespace MagickSharp.Operators;

/// <summary>
/// Colour formulas of CompositeImage(), one per compose method. "Raw" variants apply with compose:sync=false.
/// </summary>
internal static class Blends
{
    /// <summary>Adapts a straight-colour blend function, weighting it by coverage.</summary>
    public readonly struct Straight<T> : IBlend where T : struct, IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Mix(T.Blend(Unit(Ratio(sca, sa)), Unit(Ratio(dca, da))), sa, da, sca, dca, gamma);
    }

    public readonly struct Difference : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Vector512.Abs(s - d);
    }

    public readonly struct Exclusion : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Unit(s + d - K(2.0) * s * d);
    }

    public readonly struct HardLight : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => If(AtMost(s, K(0.5)), K(2.0) * s * d, One - K(2.0) * (One - s) * (One - d));
    }

    public readonly struct HardMix : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => If(Less(Vivid(s, d), K(0.5)), Zero, One);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<double> Vivid(Vector512<double> s, Vector512<double> d) => If(AtMost(s, K(0.5)),
            If(AtMost(s, Eps), Zero, One - (One - d) / (K(2.0) * s)),
            If(AtMost(One - (K(2.0) * s - One), Eps), One, d / (One - (K(2.0) * s - One))));
    }

    public readonly struct LinearBurn : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Unit(s + d - One);
    }

    public readonly struct LinearDodge : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Unit(s + d);
    }

    public readonly struct LinearLight : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Unit(d + K(2.0) * s - One);
    }

    public readonly struct PinLight : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => If(AtMost(s, K(0.5)), Vector512.Min(d, K(2.0) * s), Vector512.Max(d, K(2.0) * s - One));
    }

    public readonly struct Screen : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => Unit(s + d - s * d);
    }

    public readonly struct SoftLight : IStraightBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Blend(Vector512<double> s, Vector512<double> d)
            => If(AtMost(s, K(0.5)), d - (One - K(2.0) * s) * d * (One - d),
                d + (K(2.0) * s - One) * (If(Less(K(0.25), d), Vector512.Sqrt(d), ((K(16.0) * d - K(12.0)) * d + K(4.0)) * d) - d));
    }

    public readonly struct Alpha : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * sa;
    }

    /// <summary>The result alpha is Da.</summary>
    public readonly struct Atop : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * Reciprocal(da) * (sca * da + dca * (One - sa));
    }

    /// <summary>Blend.</summary>
    public readonly struct Weighted : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => gamma * (K(a.SourceDissolve) * sa * sc + K(a.CanvasDissolve) * da * dc);
    }

    /// <summary>Copy and Replace, when not a plain copy.</summary>
    public readonly struct PremultipliedSource : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * sca;
    }

    /// <summary>Src and the mapped (blur, displace, distort) source.</summary>
    public readonly struct Source : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => sc;
    }

    public readonly struct Canvas : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => dc;
    }

    /// <summary>None.</summary>
    public readonly struct PremultipliedCanvas : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * dca;
    }

    public readonly struct Clear : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Zero;
    }

    public readonly struct ColorBurn : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> d = Unit(Ratio(dca, da)), s = Unit(Ratio(sca, sa));
            Vector512<double> blend = If(Tiny(s), Zero, Unit(One - (One - d) / s));
            return Full * gamma * Unit(sa * da * blend + sa * (One - da) * s + da * (One - sa) * d);
        }
    }

    public readonly struct ColorDodge : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> d = Unit(Ratio(dca, da)), s = Unit(Ratio(sca, sa));
            Vector512<double> blend = If(AtMost(One, s), One, If(AtMost(d, Zero), Zero, Vector512.MinNative(One, d / (One - s))));
            return Full * gamma * (sa * da * blend + sca * (One - da) + dca * (One - sa));
        }
    }

    public readonly struct Darken : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * If(Less(sca * da, dca * sa), sca + dca * (One - sa), dca + sca * (One - da));
    }

    public readonly struct DarkenRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Vector512.Min(sc, dc);
    }

    public readonly struct Lighten : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * If(Less(dca * sa, sca * da), sca + dca * (One - sa), dca + sca * (One - da));
    }

    public readonly struct LightenRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Vector512.Max(sc, dc);
    }

    public readonly struct DifferenceRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Vector512.Abs(sc - dc);
    }

    public readonly struct Dissolve : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => gamma * (K(a.SourceDissolve) * sa * sc - K(a.SourceDissolve) * sa * K(a.CanvasDissolve) * da * dc
                + K(a.CanvasDissolve) * da * dc);
    }

    public readonly struct Divide : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> d = Ratio(dca, da), s = Ratio(sca, sa);
            return Mix(If(Tiny(s), One, Unit(d / s)), sa, da, sca, dca, gamma);
        }
    }

    public readonly struct DivideDst : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * If(Tiny(dca), sca + (One - sa), sca / dca + sca * (One - da) + dca * (One - sa));
    }

    public readonly struct DivideDstRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => If(Tiny(dc), Full, Full * (sc / dc));
    }

    public readonly struct DivideSrc : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * If(Tiny(sca), dca + (One - da), dca / sca + dca * (One - sa) + sca * (One - da));
    }

    public readonly struct DivideSrcRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => If(Tiny(sc), Full, Full * (dc / sc));
    }

    /// <summary>The result alpha is Sa.</summary>
    public readonly struct DstAtop : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * Reciprocal(sa) * (dca * sa + sca * (One - da));
    }

    public readonly struct DstIn : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (dca * sa);
    }

    public readonly struct DstOut : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (dca * (One - sa));
    }

    public readonly struct DstOver : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (dca + sca * (One - da));
    }

    public readonly struct Over : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (sca + dca * (One - sa));
    }

    public readonly struct Freeze : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * Unit(If(Vector512.Equals(dca, Zero), Zero, One - (One - sca) * (One - sca) / dca));
    }

    public readonly struct In : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (sca * da);
    }

    public readonly struct Out : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (sca * (One - da));
    }

    public readonly struct Interpolate : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * (K(0.5) - K(0.25) * Vector512.Cos(K(Math.PI) * sca) - K(0.25) * Vector512.Cos(K(Math.PI) * dca));
    }

    /// <summary>A*Sc*Dc + B*Sc + C*Dc + D.</summary>
    public readonly struct Mathematics : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (K(a.A) * sca * dca + K(a.B) * sca * da + K(a.C) * dca * sa + K(a.D) * sa * da
                + sca * (One - da) + dca * (One - sa));
    }

    public readonly struct MathematicsRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * (K(a.A) * (Scale * sc) * (Scale * dc) + K(a.B) * (Scale * sc) + K(a.C) * (Scale * dc) + K(a.D));
    }

    public readonly struct MinusDst : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => gamma * (sa * sc + da * dc - K(2.0) * da * dc * sa);
    }

    public readonly struct MinusDstRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => dc - sc;
    }

    public readonly struct MinusSrc : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => gamma * (da * dc + sa * sc - K(2.0) * sa * sc * da);
    }

    public readonly struct MinusSrcRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => sc - dc;
    }

    public readonly struct ModulusAdd : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * (sca + dca - Vector512.Floor(sca + dca));
    }

    public readonly struct ModulusAddRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => If(Less(Full, sc + dc), sc + dc - Full, sc + dc);
    }

    public readonly struct ModulusSubtract : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * (sca - dca - Vector512.Floor(sca - dca));
    }

    public readonly struct ModulusSubtractRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => If(Less(sc - dc, Zero), sc - dc + Full, sc - dc);
    }

    public readonly struct Multiply : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (sca * dca + sca * (One - da) + dca * (One - sa));
    }

    public readonly struct MultiplyRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Scale * sc * dc;
    }

    public readonly struct Negate : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * ((One - Vector512.Abs(One - Ratio(sca, sa) - Ratio(dca, da))) * da);
    }

    public readonly struct Overlay : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * If(Less(K(2.0) * dca, da), K(2.0) * dca * sca + dca * (One - sa) + sca * (One - da),
                da * sa - K(2.0) * (sa - sca) * (da - dca) + dca * (One - sa) + sca * (One - da));
    }

    public readonly struct PegtopLight : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> d = Unit(dca / da), s = Unit(sca);
            Vector512<double> high = If(AtMost(d, K(0.25)), ((K(16.0) * d - K(12.0)) * d + K(4.0)) * d, Vector512.Sqrt(d));
            Vector512<double> blend = If(AtMost(s, K(0.5)), d - (One - K(2.0) * s) * d * (One - d), d + (K(2.0) * s - One) * (high - d));
            return If(Tiny(da), Full * gamma * sca, Full * gamma * (Unit(blend) * da * sa + dca * (One - sa)));
        }
    }

    public readonly struct Plus : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * (sca + dca);
    }

    public readonly struct PlusRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => sc + dc;
    }

    public readonly struct Reflect : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> d = Ratio(dca, da), s = Ratio(sca, sa);
            Vector512<double> blend = If(Less(d, One), s * s / (One - d), One);
            return Full * Unit((sa + da - sa * da) * blend);
        }
    }

    public readonly struct ReflectRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> s = Scale * sc, d = Scale * dc;
            return Full * Unit(If(Less(d, One), s * s / (One - d), One));
        }
    }

    public readonly struct ScreenRaw : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * Unit(Scale * sc + Scale * dc - Scale * sc * (Scale * dc));
    }

    public readonly struct SoftBurn : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> s = Unit(sca), d = Unit(dca);
            Vector512<double> blend = If(AtMost(d, Zero), Zero, If(AtMost(One, s), One, One - Vector512.Min(One, (One - d) / s)));
            return Full * gamma * Unit(blend);
        }
    }

    public readonly struct SoftDodge : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> s = Unit(sca), d = Unit(dca);
            Vector512<double> blend = If(AtMost(s, Zero), d, If(AtMost(One, d), One, Vector512.Min(One, d / (One - s))));
            return Full * gamma * Unit(blend);
        }
    }

    public readonly struct Stamp : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * Unit(sca + dca - One);
    }

    public readonly struct Threshold : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> s = Ratio(sca, sa), d = Ratio(dca, da);
            Vector512<double> blend = If(Less(Vector512.Abs(K(2.0) * (s - d)), K(a.Threshold)), d, d + (s - d) * K(a.Amount));
            return Full * (sa * da * Unit(blend) + sca * (One - da) + dca * (One - sa));
        }
    }

    public readonly struct VividLight : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
        {
            Vector512<double> s = Unit(sca / sa), d = Unit(dca / da);
            Vector512<double> blend = If(AtMost(s, Zero), Zero, If(Less(s, K(0.5)), One - (One - d) / (K(2.0) * s),
                If(Less(s, One), d / (K(2.0) * (One - s)), One)));
            blend = If(Tiny(sa) | Tiny(da), One, Unit(blend));
            return Full * gamma * (sa * da * blend + sca * (One - da) + dca * (One - sa));
        }
    }

    public readonly struct Xor : IBlend
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Color(Vector512<double> sc, Vector512<double> dc, Vector512<double> sa,
            Vector512<double> da, Vector512<double> sca, Vector512<double> dca, Vector512<double> gamma, in BlendArguments a)
            => Full * gamma * (sca * (One - da) + dca * (One - sa));
    }
}
