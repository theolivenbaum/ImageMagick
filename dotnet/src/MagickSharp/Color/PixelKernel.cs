using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>
/// A per-pixel colour function over eight pixels at once, in quantum units and double precision like the C code.
/// Gray pixels arrive with the gray value in all three colour lanes; gray results are taken from the first.
/// </summary>
internal interface IPixelKernel
{
    /// <summary>Whether the kernel reads or writes alpha. When false alpha is copied through.</summary>
    static abstract bool UsesAlpha { get; }

    void Invoke(ref V red, ref V green, ref V blue, ref V black, ref V alpha);
}

/// <summary>Runs an <see cref="IPixelKernel"/> over whole images, converting between pixel layouts on the way.</summary>
internal static class PixelMap
{
    /// <summary>Applies the kernel in place.</summary>
    public static void Apply<TKernel>(Image image, TKernel kernel, int cost = 4) where TKernel : struct, IPixelKernel
    {
        _ = image.MutablePixels; // Detach once, so that reads and writes below share storage.
        Apply(image, image, kernel, cost);
        image.Synchronize();
    }

    /// <summary>
    /// Applies the kernel to every pixel of <paramref name="source"/>, writing <paramref name="target"/> (same size, any
    /// layout). Alpha is carried over; a target alpha without a source alpha becomes opaque.
    /// </summary>
    public static void Apply<TKernel>(Image source, Image target, TKernel kernel, int cost = 4) where TKernel : struct, IPixelKernel
    {
        switch (source.ColorChannels, source.HasAlpha)
        {
            case (1, false): To<TKernel, GrayLayout>(source, target, kernel, cost); break;
            case (1, true): To<TKernel, GrayAlphaLayout>(source, target, kernel, cost); break;
            case (3, false): To<TKernel, RgbLayout>(source, target, kernel, cost); break;
            case (3, true): To<TKernel, RgbAlphaLayout>(source, target, kernel, cost); break;
            case (4, false): To<TKernel, CmykLayout>(source, target, kernel, cost); break;
            default: To<TKernel, CmykAlphaLayout>(source, target, kernel, cost); break;
        }
    }

    private static void To<TKernel, TSource>(Image source, Image target, TKernel kernel, int cost)
        where TKernel : struct, IPixelKernel where TSource : struct, IPixelLayout
    {
        switch (target.ColorChannels, target.HasAlpha)
        {
            case (1, false): Rows<TKernel, TSource, GrayLayout>(source, target, kernel, cost); break;
            case (1, true): Rows<TKernel, TSource, GrayAlphaLayout>(source, target, kernel, cost); break;
            case (3, false): Rows<TKernel, TSource, RgbLayout>(source, target, kernel, cost); break;
            case (3, true): Rows<TKernel, TSource, RgbAlphaLayout>(source, target, kernel, cost); break;
            case (4, false): Rows<TKernel, TSource, CmykLayout>(source, target, kernel, cost); break;
            default: Rows<TKernel, TSource, CmykAlphaLayout>(source, target, kernel, cost); break;
        }
    }

    private static void Rows<TKernel, TSource, TTarget>(Image source, Image target, TKernel kernel, int cost)
        where TKernel : struct, IPixelKernel where TSource : struct, IPixelLayout where TTarget : struct, IPixelLayout
        => RowParallel.ForRange(source.Height, (long)source.Stride * cost, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = target.MutableRow(y);
                Row<TKernel, TSource, TTarget>(source.Row(y), d, ref kernel);
            }
        });

    /// <summary>Applies the kernel to a run of pixels.</summary>
    public static void Row<TKernel, TSource, TTarget>(ReadOnlySpan<float> s, Span<float> d, ref TKernel kernel)
        where TKernel : struct, IPixelKernel where TSource : struct, IPixelLayout where TTarget : struct, IPixelLayout
    {
        int ns = PixelLanes.Count<TSource>() * PixelLanes.Pixels, nd = PixelLanes.Count<TTarget>() * PixelLanes.Pixels;
        TKernel k = kernel;
        while (s.Length >= ns && d.Length >= nd)
        {
            Batch<TKernel, TSource, TTarget>(s, d, ref k);
            s = s[ns..];
            d = d[nd..];
        }
        if (s.IsEmpty) return;
        Tail<TKernel, TSource, TTarget>(s, d, ref k);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Tail<TKernel, TSource, TTarget>(ReadOnlySpan<float> s, Span<float> d, ref TKernel kernel)
        where TKernel : struct, IPixelKernel where TSource : struct, IPixelLayout where TTarget : struct, IPixelLayout
    {
        Span<float> ts = stackalloc float[PixelLanes.Pixels * 5], td = stackalloc float[PixelLanes.Pixels * 5];
        ts.Clear();
        s.CopyTo(ts);
        Batch<TKernel, TSource, TTarget>(ts, td, ref kernel);
        td[..d.Length].CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Batch<TKernel, TSource, TTarget>(ReadOnlySpan<float> s, Span<float> d, ref TKernel kernel)
        where TKernel : struct, IPixelKernel where TSource : struct, IPixelLayout where TTarget : struct, IPixelLayout
    {
        PixelLanes.Load<TSource>(s, out F c0, out F c1, out F c2, out F c3, out F c4);
        F alpha = !TSource.HasAlpha ? Vector512.Create(Quantum.Opaque) : TSource.Colors switch { 1 => c1, 3 => c3, _ => c4 };
        if (TSource.Colors == 1) c1 = c2 = c0;
        (V r0, V r1) = Vector512.Widen(c0);
        (V g0, V g1) = Vector512.Widen(c1);
        (V b0, V b1) = Vector512.Widen(c2);
        V k0 = V.Zero, k1 = V.Zero, a0 = V.Zero, a1 = V.Zero;
        if (TSource.Colors == 4) (k0, k1) = Vector512.Widen(c3);
        if (TKernel.UsesAlpha) (a0, a1) = Vector512.Widen(alpha);
        kernel.Invoke(ref r0, ref g0, ref b0, ref k0, ref a0);
        kernel.Invoke(ref r1, ref g1, ref b1, ref k1, ref a1);
        c0 = VectorMath.NaNToZero(Vector512.Narrow(r0, r1));
        if (TTarget.Colors >= 3)
        {
            c1 = VectorMath.NaNToZero(Vector512.Narrow(g0, g1));
            c2 = VectorMath.NaNToZero(Vector512.Narrow(b0, b1));
        }
        if (TTarget.Colors == 4) c3 = VectorMath.NaNToZero(Vector512.Narrow(k0, k1));
        if (TTarget.HasAlpha)
        {
            if (TKernel.UsesAlpha) alpha = VectorMath.NaNToZero(Vector512.Narrow(a0, a1));
            if (TTarget.Colors == 1) c1 = alpha;
            else if (TTarget.Colors == 3) c3 = alpha;
            else c4 = alpha;
        }
        PixelLanes.Store<TTarget>(d, c0, c1, c2, c3, c4);
    }
}
