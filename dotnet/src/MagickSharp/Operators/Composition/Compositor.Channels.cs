using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public static partial class Compositor
{
    /// <summary>Everything one channel-wise composite needs, shared by all row ranges.</summary>
    private sealed record ChannelJob(Image Image, Image Source, Outside? Outside, int X, int Y, bool Clamp,
        BlendArguments Arguments, int OnlyChannel);

    /// <summary>Selects the specialised loop for a compose method.</summary>
    private static void CompositeChannels(Image image, Image source, ComposeOperator compose, bool clip, int x, int y,
        bool clamp, in BlendArguments a)
    {
        // Methods that take a single channel from the source leave the others at the canvas value.
        int only = compose switch
        {
            ComposeOperator.CopyRed or ComposeOperator.CopyCyan or ComposeOperator.Stereo => 0,
            ComposeOperator.CopyGreen or ComposeOperator.CopyMagenta => 1,
            ComposeOperator.CopyBlue or ComposeOperator.CopyYellow => 2,
            ComposeOperator.CopyBlack => 3,
            _ => -1,
        };
        ChannelJob j = new(image, source, clip ? null : OutsideRule(compose), x, y, clamp, a, only);
        switch (compose)
        {
            case ComposeOperator.Alpha: Run<Coverage.Source, Blends.Alpha>(j); return;
            case ComposeOperator.Atop or ComposeOperator.SrcAtop: Run<Coverage.Canvas, Blends.Atop>(j); return;
            case ComposeOperator.Blend: Run<Coverage.Sum, Blends.Weighted>(j); return;
            case ComposeOperator.Copy or ComposeOperator.Replace:
                Run<Coverage.Source, Blends.PremultipliedSource>(j); return;
            case ComposeOperator.Src or ComposeOperator.Blur or ComposeOperator.Displace or ComposeOperator.Distort:
                Run<Coverage.Source, Blends.Source>(j); return;
            case ComposeOperator.Clear: Run<Coverage.None, Blends.Clear>(j); return;
            case ComposeOperator.ColorBurn: Run<Coverage.Union, Blends.ColorBurn>(j); return;
            case ComposeOperator.ColorDodge: Run<Coverage.Union, Blends.ColorDodge>(j); return;
            case ComposeOperator.Dst: Run<Coverage.Canvas, Blends.Canvas>(j); return;
            case ComposeOperator.None: Run<Coverage.Canvas, Blends.PremultipliedCanvas>(j); return;
            case ComposeOperator.CopyRed or ComposeOperator.CopyCyan or ComposeOperator.CopyGreen
                or ComposeOperator.CopyMagenta or ComposeOperator.CopyBlue or ComposeOperator.CopyYellow
                or ComposeOperator.CopyBlack:
                Run<Coverage.Canvas, Blends.Source>(j); return;
            case ComposeOperator.Stereo: Run<Coverage.Mean, Blends.Source>(j); return;
            case ComposeOperator.Darken when !a.Sync: Run<Coverage.Union, Blends.DarkenRaw>(j); return;
            case ComposeOperator.Darken: Run<Coverage.Union, Blends.Darken>(j); return;
            case ComposeOperator.Lighten when !a.Sync: Run<Coverage.Union, Blends.LightenRaw>(j); return;
            case ComposeOperator.Lighten: Run<Coverage.Union, Blends.Lighten>(j); return;
            case ComposeOperator.Difference when !a.Sync: Run<Coverage.AbsoluteDifference, Blends.DifferenceRaw>(j); return;
            case ComposeOperator.Difference:
                Run<Coverage.AbsoluteDifference, Blends.Straight<Blends.Difference>>(j); return;
            case ComposeOperator.Dissolve: Run<Coverage.Dissolve, Blends.Dissolve>(j); return;
            case ComposeOperator.Divide: Run<Coverage.Union, Blends.Divide>(j); return;
            case ComposeOperator.DivideDst when !a.Sync: Run<Coverage.Union, Blends.DivideDstRaw>(j); return;
            case ComposeOperator.DivideDst: Run<Coverage.Union, Blends.DivideDst>(j); return;
            case ComposeOperator.DivideSrc when !a.Sync: Run<Coverage.Union, Blends.DivideSrcRaw>(j); return;
            case ComposeOperator.DivideSrc: Run<Coverage.Union, Blends.DivideSrc>(j); return;
            case ComposeOperator.DstAtop: Run<Coverage.Source, Blends.DstAtop>(j); return;
            case ComposeOperator.DstIn: Run<Coverage.Product, Blends.DstIn>(j); return;
            case ComposeOperator.DstOut: Run<Coverage.CanvasOut, Blends.DstOut>(j); return;
            case ComposeOperator.DstOver: Run<Coverage.Over, Blends.DstOver>(j); return;
            case ComposeOperator.Exclusion: Run<Coverage.Union, Blends.Straight<Blends.Exclusion>>(j); return;
            case ComposeOperator.Freeze: Run<Coverage.Freeze, Blends.Freeze>(j); return;
            case ComposeOperator.HardLight: Run<Coverage.Union, Blends.Straight<Blends.HardLight>>(j); return;
            case ComposeOperator.HardMix: Run<Coverage.Union, Blends.Straight<Blends.HardMix>>(j); return;
            case ComposeOperator.In or ComposeOperator.SrcIn: Run<Coverage.Product, Blends.In>(j); return;
            case ComposeOperator.Interpolate: Run<Coverage.Interpolate, Blends.Interpolate>(j); return;
            case ComposeOperator.LinearBurn: Run<Coverage.Union, Blends.Straight<Blends.LinearBurn>>(j); return;
            case ComposeOperator.LinearDodge: Run<Coverage.Union, Blends.Straight<Blends.LinearDodge>>(j); return;
            case ComposeOperator.LinearLight: Run<Coverage.Union, Blends.Straight<Blends.LinearLight>>(j); return;
            case ComposeOperator.Mathematics when !a.Sync: Run<Coverage.Union, Blends.MathematicsRaw>(j); return;
            case ComposeOperator.Mathematics: Run<Coverage.Union, Blends.Mathematics>(j); return;
            case ComposeOperator.MinusDst when !a.Sync: Run<Coverage.Union, Blends.MinusDstRaw>(j); return;
            case ComposeOperator.MinusDst: Run<Coverage.Union, Blends.MinusDst>(j); return;
            case ComposeOperator.MinusSrc when !a.Sync: Run<Coverage.Union, Blends.MinusSrcRaw>(j); return;
            case ComposeOperator.MinusSrc: Run<Coverage.Union, Blends.MinusSrc>(j); return;
            case ComposeOperator.ModulusAdd when !a.Sync: Run<Coverage.WrappedSum, Blends.ModulusAddRaw>(j); return;
            case ComposeOperator.ModulusAdd: Run<Coverage.WrappedSum, Blends.ModulusAdd>(j); return;
            case ComposeOperator.ModulusSubtract when !a.Sync: Run<Coverage.WrappedDifference, Blends.ModulusSubtractRaw>(j); return;
            case ComposeOperator.ModulusSubtract: Run<Coverage.WrappedDifference, Blends.ModulusSubtract>(j); return;
            case ComposeOperator.Multiply when !a.Sync: Run<Coverage.UnionStoredProduct, Blends.MultiplyRaw>(j); return;
            case ComposeOperator.Multiply: Run<Coverage.Union, Blends.Multiply>(j); return;
            case ComposeOperator.Negate: Run<Coverage.Negate, Blends.Negate>(j); return;
            case ComposeOperator.Out or ComposeOperator.SrcOut: Run<Coverage.SourceOut, Blends.Out>(j); return;
            case ComposeOperator.Over or ComposeOperator.SrcOver: Run<Coverage.Over, Blends.Over>(j); return;
            case ComposeOperator.Overlay: Run<Coverage.Union, Blends.Overlay>(j); return;
            case ComposeOperator.PegtopLight: Run<Coverage.Union, Blends.PegtopLight>(j); return;
            case ComposeOperator.PinLight: Run<Coverage.Union, Blends.Straight<Blends.PinLight>>(j); return;
            case ComposeOperator.Plus when !a.Sync: Run<Coverage.Sum, Blends.PlusRaw>(j); return;
            case ComposeOperator.Plus: Run<Coverage.Sum, Blends.Plus>(j); return;
            case ComposeOperator.Reflect when !a.Sync: Run<Coverage.Reflect, Blends.ReflectRaw>(j); return;
            case ComposeOperator.Reflect: Run<Coverage.Reflect, Blends.Reflect>(j); return;
            case ComposeOperator.Screen when !a.Sync: Run<Coverage.Union, Blends.ScreenRaw>(j); return;
            case ComposeOperator.Screen: Run<Coverage.Union, Blends.Straight<Blends.Screen>>(j); return;
            case ComposeOperator.SoftBurn: Run<Coverage.Union, Blends.SoftBurn>(j); return;
            case ComposeOperator.SoftDodge: Run<Coverage.Union, Blends.SoftDodge>(j); return;
            case ComposeOperator.SoftLight: Run<Coverage.Union, Blends.Straight<Blends.SoftLight>>(j); return;
            case ComposeOperator.Stamp: Run<Coverage.Stamp, Blends.Stamp>(j); return;
            case ComposeOperator.Threshold: Run<Coverage.Opaque, Blends.Threshold>(j); return;
            case ComposeOperator.VividLight: Run<Coverage.Union, Blends.VividLight>(j); return;
            case ComposeOperator.Xor: Run<Coverage.Xor, Blends.Xor>(j); return;
            default: Run<Coverage.Opaque, Blends.Source>(j); return;
        }
    }

    /// <summary>Pixels handled at a time: all scratch for a block stays in the L1/L2 cache.</summary>
    private const int BlockPixels = 512;

    private static void Run<TCoverage, TBlend>(ChannelJob j) where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        ForOverlay(j.Image, j.Source, j.Outside, j.X, j.Y, j.Clamp, j.Arguments.CanvasDissolve, 4,
            (y0, y1, x0, x1, result) => RunRows<TCoverage, TBlend>(j, y0, y1, x0, x1, result));
    }

    private static void RunRows<TCoverage, TBlend>(ChannelJob j, int y0, int y1, int x0, int x1, Image result)
        where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        Image image = j.Image, source = j.Source;
        int ch = image.Channels, colors = image.ColorChannels, sch = source.Channels;
        bool sameLayout = source.ColorChannels == colors && source.HasAlpha == image.HasAlpha && j.OnlyChannel < 0;
        const int length = BlockPixels * 5, lanes = 16 * 5;
        float[] scratch = ArrayPool<float>.Shared.Rent(length * 3 + lanes * 2);
        try
        {
            Span<float> s = scratch.AsSpan(0, length), sa = scratch.AsSpan(length, length), da = scratch.AsSpan(2 * length, length);
            // Lane masks repeat every 16 pixels.
            Span<float> keep = scratch.AsSpan(3 * length, 16 * ch), alphaLane = scratch.AsSpan(3 * length + lanes, 16 * ch);
            bool masked = LaneMasks(image, keep, alphaLane);
            sa.Fill(Quantum.Opaque);
            da.Fill(Quantum.Opaque);
            for (int y = y0; y < y1; y++)
            {
                ReadOnlySpan<float> dRow = image.Row(y), sRow = source.Row(y - j.Y);
                Span<float> oRow = result.MutableRow(y);
                for (int x = x0; x < x1; x += BlockPixels)
                {
                    int n = Math.Min(BlockPixels, x1 - x), count = n * ch;
                    ReadOnlySpan<float> d = dRow.Slice(x * ch, count), from = sRow.Slice((x - j.X) * sch, n * sch), color = from;
                    if (!sameLayout)
                    {
                        LayoutConverter.Convert(from, source.ColorChannels, source.HasAlpha, s[..count], colors, image.HasAlpha);
                        for (int c = 0; c < ch && j.OnlyChannel >= 0; c++)
                            for (int i = c; i < count && c != j.OnlyChannel; i += ch) s[i] = d[i];
                        color = s[..count];
                    }
                    if (source.HasAlpha) LayoutConverter.SpreadAlpha(from, sch, source.AlphaIndex, sa[..count], ch);
                    if (image.HasAlpha) LayoutConverter.SpreadAlpha(d, ch, colors, da[..count], ch);
                    BlendBlock<TCoverage, TBlend>(color, sa[..count], d, da[..count], oRow.Slice(x * ch, count),
                        masked ? keep : default, alphaLane, j.Clamp, j.Arguments);
                }
            }
        }
        finally { ArrayPool<float>.Shared.Return(scratch); }
    }

    /// <summary>
    /// Builds all-ones/all-zeros lane masks for samples that keep the canvas value and for alpha samples. Returns false
    /// when every sample is an updated colour, so that masks can be skipped.
    /// </summary>
    private static bool LaneMasks(Image image, Span<float> keep, Span<float> alphaLane)
    {
        int ch = image.Channels;
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        float ones = BitConverter.Int32BitsToSingle(-1);
        for (int i = 0; i < keep.Length; i++)
        {
            keep[i] = update[i % ch] ? 0f : ones;
            alphaLane[i] = image.HasAlpha && i % ch == ch - 1 ? ones : 0f;
        }
        return image.HasAlpha || update[..ch].Contains(false);
    }

    private static void BlendBlock<TCoverage, TBlend>(ReadOnlySpan<float> s, ReadOnlySpan<float> sa, ReadOnlySpan<float> d,
        ReadOnlySpan<float> da, Span<float> o, ReadOnlySpan<float> keep, ReadOnlySpan<float> alphaLane, bool clamp,
        BlendArguments a) where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        Vector512<float> low = Vector512.Create(clamp ? 0f : float.NegativeInfinity);
        Vector512<float> high = Vector512.Create(clamp ? Quantum.Range : float.PositiveInfinity);
        int i = 0, m = 0;
        for (; i <= d.Length - 16; i += 16)
        {
            Vector512<float> canvas = Vector512.Create(d.Slice(i, 16)), color = Vector512.Create(s.Slice(i, 16));
            Vector512<float> av = Vector512.Create(sa.Slice(i, 16)), dv = Vector512.Create(da.Slice(i, 16));
            if (keep.IsEmpty)
            {
                Vector512<float> v = BlendVector<TCoverage, TBlend>(color, canvas, av, dv, a);
                Limit(v, low, high).CopyTo(o.Slice(i, 16));
            }
            else
            {
                Vector512<float> v = BlendVector<TCoverage, TBlend>(color, canvas, av, dv, Vector512.Create(alphaLane.Slice(m, 16)), a);
                v = Limit(v, low, high);
                Vector512.ConditionalSelect(Vector512.Create(keep.Slice(m, 16)), canvas, v).CopyTo(o.Slice(i, 16));
                m += 16;
                if (m == keep.Length) m = 0;
            }
        }
        int rest = d.Length - i;
        if (rest == 0) return;
        // The rest goes through zero-padded copies.
        Span<float> tail = stackalloc float[16 * 5];
        tail.Clear();
        s.Slice(i, rest).CopyTo(tail);
        d.Slice(i, rest).CopyTo(tail[16..]);
        sa.Slice(i, rest).CopyTo(tail[32..]);
        da.Slice(i, rest).CopyTo(tail[48..]);
        BlendBlock<TCoverage, TBlend>(tail[..16], tail.Slice(32, 16), tail.Slice(16, 16), tail.Slice(48, 16), tail.Slice(64, 16),
            keep.IsEmpty ? default : keep.Slice(m, 16), alphaLane.Slice(m, 16), clamp, a);
        tail.Slice(64, rest).CopyTo(o[i..]);
    }

    /// <summary>ClampPixel, or ClampToQuantum when the limits are infinite. NaN becomes 0 either way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Limit(Vector512<float> v, Vector512<float> low, Vector512<float> high)
        => Vector512.MinNative(Vector512.MaxNative(v & Vector512.Equals(v, v), low), high);

    /// <summary>16 colour samples, computed in double precision like the original.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> BlendVector<TCoverage, TBlend>(Vector512<float> s, Vector512<float> d, Vector512<float> sa,
        Vector512<float> da, in BlendArguments a) where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        Vector512<double> scale = BlendMath.Scale;
        Vector512<double> lower = BlendHalf<TCoverage, TBlend>(Vector512.WidenLower(s), Vector512.WidenLower(d),
            Vector512.WidenLower(sa) * scale, Vector512.WidenLower(da) * scale, a);
        Vector512<double> upper = BlendHalf<TCoverage, TBlend>(Vector512.WidenUpper(s), Vector512.WidenUpper(d),
            Vector512.WidenUpper(sa) * scale, Vector512.WidenUpper(da) * scale, a);
        return Vector512.Narrow(lower, upper);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<double> BlendHalf<TCoverage, TBlend>(Vector512<double> s, Vector512<double> d, Vector512<double> sa,
        Vector512<double> da, in BlendArguments a) where TCoverage : struct, ICoverage where TBlend : struct, IBlend
        => TBlend.Color(s, d, sa, da, BlendMath.Scale * sa * s, BlendMath.Scale * da * d,
            BlendMath.Reciprocal(TCoverage.Alpha(sa, da, a)), a);

    /// <summary>16 samples of which <paramref name="alphaLane"/> marks the alphas.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> BlendVector<TCoverage, TBlend>(Vector512<float> s, Vector512<float> d, Vector512<float> sa,
        Vector512<float> da, Vector512<float> alphaLane, in BlendArguments a)
        where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        Vector512<double> scale = BlendMath.Scale;
        Vector512<double> lower = BlendHalf<TCoverage, TBlend>(Vector512.WidenLower(s), Vector512.WidenLower(d),
            Vector512.WidenLower(sa) * scale, Vector512.WidenLower(da) * scale,
            Vector512.WidenLower(alphaLane.AsInt32()).AsDouble(), a);
        Vector512<double> upper = BlendHalf<TCoverage, TBlend>(Vector512.WidenUpper(s), Vector512.WidenUpper(d),
            Vector512.WidenUpper(sa) * scale, Vector512.WidenUpper(da) * scale,
            Vector512.WidenUpper(alphaLane.AsInt32()).AsDouble(), a);
        return Vector512.Narrow(lower, upper);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<double> BlendHalf<TCoverage, TBlend>(Vector512<double> s, Vector512<double> d, Vector512<double> sa,
        Vector512<double> da, Vector512<double> alphaLane, in BlendArguments a)
        where TCoverage : struct, ICoverage where TBlend : struct, IBlend
    {
        Vector512<double> alpha = TCoverage.Alpha(sa, da, a);
        Vector512<double> color = TBlend.Color(s, d, sa, da, BlendMath.Scale * sa * s, BlendMath.Scale * da * d,
            BlendMath.Reciprocal(alpha), a);
        return Vector512.ConditionalSelect(alphaLane, BlendMath.Full * TCoverage.Stored(sa, da, alpha), color);
    }
}
