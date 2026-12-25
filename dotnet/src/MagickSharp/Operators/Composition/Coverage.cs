using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.Operators.BlendMath;

namespace MagickSharp.Operators;

/// <summary>Coverage rules (both alpha switches of CompositeImage).</summary>
internal static class Coverage
{
    /// <summary>roundToUnity(Sa+Da-Sa*Da): SVG 'over' coverage.</summary>
    public readonly struct Union : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>Sa+Da-Sa*Da.</summary>
    public readonly struct Over : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => sa + da - sa * da;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>Sa*Da.</summary>
    public readonly struct Product : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => sa * da;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>Sa*(1-Da).</summary>
    public readonly struct SourceOut : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => sa * (One - da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>Da*(1-Sa).</summary>
    public readonly struct CanvasOut : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => da * (One - sa);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>'over' with both images attenuated.</summary>
    public readonly struct Dissolve : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => K(a.SourceDissolve) * sa * (K(-a.CanvasDissolve) * da) + K(a.SourceDissolve) * sa + K(a.CanvasDissolve) * da;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>weighted sum, limited to 1.</summary>
    public readonly struct Sum : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(K(a.SourceDissolve) * sa + K(a.CanvasDissolve) * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>Sa+Da-2SaDa.</summary>
    public readonly struct Xor : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => sa + da - K(2.0) * sa * da;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>sum modulo 1.</summary>
    public readonly struct WrappedSum : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => If(AtMost(sa + da, One), sa + da, sa + da - One);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>difference modulo 1.</summary>
    public readonly struct WrappedDifference : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => If(AtMost(Zero, sa - da), sa - da, sa - da + One);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => alpha;
    }

    /// <summary>1.</summary>
    public readonly struct Opaque : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => One;
    }

    /// <summary>keeps the canvas alpha.</summary>
    public readonly struct Canvas : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => da;
    }

    /// <summary>takes the source alpha.</summary>
    public readonly struct Source : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => sa;
    }

    /// <summary>fully transparent.</summary>
    public readonly struct None : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => Zero;
    }

    /// <summary>|Sa-Da|.</summary>
    public readonly struct AbsoluteDifference : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => Vector512.Abs(sa - da);
    }

    public readonly struct Freeze : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => Vector512.MaxNative(One - (One - sa) * (One - sa) * Reciprocal(da), Zero);
    }

    public readonly struct Interpolate : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => K(0.5) - K(0.25) * Vector512.Cos(K(Math.PI) * sa) - K(0.25) * Vector512.Cos(K(Math.PI) * da);
    }

    public readonly struct UnionStoredProduct : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => sa * da;
    }

    public readonly struct Negate : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => One - sa - da;
    }

    public readonly struct Reflect : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => Vector512.MinNative(sa * sa * Reciprocal(One - da), One);
    }

    public readonly struct Stamp : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => Unit(sa + da - sa * da);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => sa + da * da - One;
    }

    public readonly struct Mean : ICoverage
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Alpha(Vector512<double> sa, Vector512<double> da, in BlendArguments a)
            => One;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<double> Stored(Vector512<double> sa, Vector512<double> da, Vector512<double> alpha)
            => (sa + da) / K(2.0);
    }
}
