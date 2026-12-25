using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>Meta channels: they are blended like colours, each as a gray image with the alpha channels of the two pictures.</summary>
public static partial class Compositor
{
    private static void CompositeWithMeta(Image image, Image source, ComposeOperator compose, bool clipToSelf, int x, int y)
    {
        using Image before = image.Clone();
        using Image overlay = source.Clone();
        image.SetMetaChannels(0);
        image.Guide = before;
        Composite(image, source, compose, clipToSelf, x, y);
        image.Guide = null;
        image.ShareMetaChannels(before);
        image.Settle();
        if (compose == ComposeOperator.ChangeMask) KeepDifferent(image, before, overlay, x, y);
        // These draw the source anew from the canvas, but only its colours.
        bool maps = compose is ComposeOperator.Blur or ComposeOperator.Displace or ComposeOperator.Distort;
        if (compose == ComposeOperator.Intensity && Contains(before, overlay, x, y)) return;
        // Without a counterpart in the source a channel stays as it is.
        for (int m = 0; m < before.MetaChannels && (maps || m < overlay.MetaChannels); m++)
        {
            using Image canvas = MetaPlanes.Plane(before, m), plane = maps ? new(overlay.Width, overlay.Height, Colorspace.Gray) : MetaPlanes.Plane(overlay, m);
            bool masked = canvas.IsMasked;
            if (JudgesPixels(compose))
            {
                Judge(canvas, before, plane, overlay, compose, clipToSelf, x, y);
                canvas.Synchronize();
            }
            else Composite(canvas, plane, maps ? ComposeOperator.Src : compose, clipToSelf, x, y);
            if (!clipToSelf && !masked && OutsideRule(compose) is Outside.Virtual or Outside.Dissolve) FillOutside(canvas, before, overlay, m, x, y);
            image.SetMetaPlane(m, canvas);
        }
        image.Settle();
    }

    /// <summary>
    /// Methods that depend on the colours of the pixels or on the kind of channel; what they do with a meta channel is simple.
    /// </summary>
    private static bool JudgesPixels(ComposeOperator compose) => IsWholePixel(compose) || compose is ComposeOperator.CopyRed or ComposeOperator.Stereo
        or ComposeOperator.CopyGreen or ComposeOperator.CopyBlue or ComposeOperator.CopyBlack or ComposeOperator.CopyCyan
        or ComposeOperator.CopyMagenta or ComposeOperator.CopyYellow;

    private static void Judge(Image canvas, Image picture, Image plane, Image source, ComposeOperator compose, bool clipToSelf, int x, int y)
    {
        ImageAttributes attributes = picture.Attributes;
        bool clamp = !attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || IsTrue(text);
        bool sync = !attributes.Artifacts.TryGetValue("compose:sync", out text) || IsTrue(text);
        bool update = (canvas.Attributes.ChannelMask & ChannelMask.Red) != 0, transparent = OutsideRule(compose) == Outside.Transparent;
        int step = canvas.Channels, sourceStep = plane.Channels;
        _ = canvas.MutablePixels;
        RowParallel.For(canvas.Height, canvas.Stride * 6L, row =>
        {
            int sy = row - y;
            bool covered = sy >= 0 && sy < source.Height;
            if (clipToSelf && !covered) return;
            Span<float> q = canvas.MutableRow(row);
            double[] si = ArrayPool<double>.Shared.Rent(source.Width), di = ArrayPool<double>.Shared.Rent(picture.Width);
            if (covered && compose is ComposeOperator.Bumpmap or ComposeOperator.DarkenIntensity or ComposeOperator.LightenIntensity)
            {
                FilterIntensity.Row(source, sy, si);
                FilterIntensity.Row(picture, row, di);
            }
            for (int i = 0; i < canvas.Width; i++)
            {
                int sx = i - x;
                ref float d = ref q[i * step];
                if (!covered || sx < 0 || sx >= source.Width)
                {
                    if (!clipToSelf && transparent) d = Finish(d, clamp);
                    continue;
                }
                if (!update) continue;
                ReadOnlySpan<float> p = plane.Row(sy).Slice(sx * sourceStep, sourceStep);
                double sa = sourceStep == 2 ? Quantum.Scale * p[1] : 1.0, da = step == 2 ? Quantum.Scale * q[i * step + 1] : 1.0;
                d = Finish(compose switch
                {
                    ComposeOperator.Bumpmap => Clear(sa) ? d : Quantum.Scale * si[sx] * d,
                    ComposeOperator.DarkenIntensity => (sync ? sa * si[sx] < da * di[i] : si[sx] < di[i]) ? p[0] : d,
                    ComposeOperator.LightenIntensity => (sync ? sa * si[sx] > da * di[i] : si[sx] > di[i]) ? p[0] : d,
                    ComposeOperator.Colorize or ComposeOperator.Hue or ComposeOperator.Luminize or ComposeOperator.RMSE
                        or ComposeOperator.Saturate => !Clear(sa) && Clear(da) ? p[0] : d,
                    _ => d,
                }, clamp);
            }
            ArrayPool<double>.Shared.Return(si);
            ArrayPool<double>.Shared.Return(di);
        });

        static bool Clear(double alpha) => Math.Abs(Quantum.Range * alpha) < Quantum.Epsilon;
    }

    /// <summary>For ChangeMask: pixels that differ in a meta channel are not the same, and keep their alpha.</summary>
    private static void KeepDifferent(Image image, Image before, Image source, int x, int y)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        if (!image.HasAlpha || !update[image.AlphaIndex]) return;
        bool clamp = !image.Attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || IsTrue(text);
        double fuzz = image.Attributes.Fuzz * image.Attributes.Fuzz + source.Attributes.Fuzz * source.Attributes.Fuzz;
        for (int m = 0; m < before.MetaChannels && m < source.MetaChannels; m++)
        {
            if (!before.UpdatesMeta(m)) continue;
            for (int row = Math.Max(y, 0); row < image.Height && row - y < source.Height; row++)
            {
                ReadOnlySpan<float> p = source.MetaRow(m, row - y), q = before.MetaRow(m, row), sourcePixels = source.Row(row - y), old = before.Row(row);
                Span<float> d = image.MutableRow(row);
                for (int i = Math.Max(x, 0); i < image.Width && i - x < source.Width; i++)
                {
                    double sa = source.HasAlpha ? Quantum.Scale * sourcePixels[(i - x) * source.Channels + source.AlphaIndex] : 1.0;
                    float alpha = before.HasAlpha ? old[i * before.Channels + before.AlphaIndex] : Quantum.Opaque;
                    double e = sa * p[i - x] - Quantum.Scale * alpha * q[i];
                    if (ColorMath.IsSignificant(e * e, fuzz)) d[i * image.Channels + image.AlphaIndex] = Finish(alpha, clamp);
                }
            }
        }
    }

    /// <summary>
    /// GetOneVirtualPixel() orders samples by channel number while its caller expects image order, so that a meta channel
    /// outside the overlay gets what is at the number that is its position in the source: black, alpha, a gap or, with ten
    /// channels before it, another meta channel.
    /// </summary>
    private static void FillOutside(Image canvas, Image picture, Image source, int m, int x, int y)
    {
        bool clamp = !canvas.Attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || IsTrue(text);
        // The source has the colour channels of the canvas by then.
        int number = source.ChannelsWithMasks - source.MetaChannels - source.ColorChannels + picture.ColorChannels + m, step = canvas.Channels;
        int index = number switch { < 3 => source.IsGray ? 0 : number, 3 => source.ColorChannels == 4 ? 3 : -1, 4 => source.AlphaIndex, _ => -1 };
        using Image? other = number >= MetaPlanes.FirstChannel && number - MetaPlanes.FirstChannel < source.MetaChannels
            ? MetaPlanes.Plane(source, number - MetaPlanes.FirstChannel, withAlpha: false) : null;
        Span<float> pixel = stackalloc float[5];
        for (int row = 0; row < canvas.Height; row++)
        {
            Span<float> q = canvas.MutableRow(row);
            bool covered = row >= y && row - y < source.Height;
            for (int i = 0; i < canvas.Width; i++)
            {
                if (covered && i >= x && i - x < source.Width) continue;
                float v = 0f;
                if (other is not null)
                {
                    VirtualPixels.CopyPixel(other, i - x, row - y, pixel[..1]);
                    v = pixel[0];
                }
                else if (index >= 0)
                {
                    VirtualPixels.CopyPixel(source, i - x, row - y, pixel[..source.Channels]);
                    v = pixel[index];
                }
                q[i * step] = Finish(v, clamp);
            }
        }
    }
}
