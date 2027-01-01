using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp.Operators;

/// <summary>Port of CompositeImage() (MagickCore/composite.c).</summary>
public static partial class Compositor
{
    /// <summary>
    /// Composites <paramref name="source"/> onto <paramref name="image"/> at the given offset, changing
    /// <paramref name="image"/>. With <paramref name="clipToSelf"/> only the overlaid area is touched. The channel mask
    /// and the "compose:*" artifacts are taken from <paramref name="image"/>.
    /// </summary>
    public static void Composite(Image image, Image source, ComposeOperator compose, bool clipToSelf, int x, int y)
    {
        image.Attributes.StorageClass = StorageClass.Direct;
        x = Math.Clamp(x, -source.Width, image.Width);
        y = Math.Clamp(y, -source.Height, image.Height);
        // Turning the source into alpha leaves meta channels alone, except that masks blend them like the rest.
        if (image.MetaChannels > 0 && !(compose == ComposeOperator.CopyAlpha || compose == ComposeOperator.Intensity && Contains(image, source, x, y)))
        {
            CompositeWithMeta(image, source, compose, clipToSelf, x, y);
            return;
        }
        bool inside = compose is (ComposeOperator.Copy or ComposeOperator.Intensity) && Contains(image, source, x, y);
        // The relaxing operators blend at each of their many steps.
        bool relaxes = compose is ComposeOperator.SaliencyBlend or ComposeOperator.SeamlessBlend;
        if (image.IsMasked && !relaxes || inside && source.Masks is not null)
        {
            CompositeMasked(image, source, compose, clipToSelf, x, y, inside);
            return;
        }
        bool clamp = !image.Attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || IsTrue(text);
        bool sync = !image.Attributes.Artifacts.TryGetValue("compose:sync", out text) || IsTrue(text);
        string? args = image.Attributes.Artifacts.GetValueOrDefault("compose:args");
        Image? mapped = null;
        try
        {
            switch (compose)
            {
                case ComposeOperator.Over or ComposeOperator.SrcOver:
                    CompositeOver(image, source, clipToSelf, x, y, clamp);
                    return;
                case ComposeOperator.Copy when Contains(image, source, x, y):
                    CopyInside(image, source, x, y);
                    return;
                case ComposeOperator.Intensity when Contains(image, source, x, y):
                    IntensityToAlpha(image, source, x, y, clamp);
                    return;
                case ComposeOperator.CopyAlpha or ComposeOperator.ChangeMask:
                    image.AddAlpha();
                    break;
                case ComposeOperator.Blur:
                    mapped = BlurByMap(image, source, x, y, args);
                    if (mapped is null) return;
                    source = mapped;
                    break;
                case ComposeOperator.Displace or ComposeOperator.Distort:
                    source = mapped = DisplaceByMap(image, source, x, y, args, compose == ComposeOperator.Distort);
                    break;
                case ComposeOperator.SaliencyBlend:
                    SaliencyBlend(image, source, x, y, args);
                    return;
                case ComposeOperator.SeamlessBlend:
                    SeamlessBlend(image, source, x, y, args);
                    return;
            }
            BlendArguments a = ParseArguments(compose, args, sync);
            if (IsWholePixel(compose)) CompositeWholePixels(image, source, compose, clipToSelf, x, y, clamp, a);
            else CompositeChannels(image, source, compose, clipToSelf, x, y, clamp, a);
        }
        finally
        {
            image.Synchronize();
            mapped?.Dispose();
        }
    }

    /// <summary>
    /// The same under masks: composes a copy, then writes back what the original writes back, which is all of a row if the
    /// overlay touches it, but only the overlay when copying within the image. Copying also skips what the source's read
    /// mask hides.
    /// </summary>
    private static void CompositeMasked(Image image, Image source, ComposeOperator compose, bool clipToSelf, int x, int y, bool inside,
        ChannelMask missing = ChannelMask.None)
    {
        if (compose is ComposeOperator.CopyAlpha or ComposeOperator.ChangeMask) AlphaChannel.Require(image);
        image.Synchronize();
        using Image work = image.Clone();
        work.DropMasks();
        work.Attributes.ChannelMask &= ~missing;
        using Image overlay = source.Clone();
        if (inside)
        {
            // New alpha of the source obeys the source's own mask.
            if (compose == ComposeOperator.Copy && image.HasAlpha) overlay.AddAlpha();
            overlay.DropMasks();
        }
        Composite(work, overlay, compose, clipToSelf, x, y);
        int top = clipToSelf ? Math.Max(y, 0) : 0, bottom = clipToSelf ? Math.Min(y + source.Height, image.Height) : image.Height;
        Rect area = inside ? new(x, y, source.Width, source.Height) : new(0, top, image.Width, Math.Max(bottom - top, 0));
        float[]? read = inside ? source.Masks?.Read : null;
        int ch = image.Channels;
        _ = image.MutablePixels;
        for (int row = 0; row < area.Height; row++)
        {
            ReadOnlySpan<float> s = work.Row(area.Y + row).Slice(area.X * ch, area.Width * ch);
            Span<float> d = image.MutableRow(area.Y + row).Slice(area.X * ch, area.Width * ch);
            if (read is null) s.CopyTo(d);
            else
            {
                for (int i = 0; i < area.Width; i++)
                    if (PixelMasks.IsReadable(read, row * source.Width + i)) s.Slice(i * ch, ch).CopyTo(d[(i * ch)..]);
            }
        }
        image.Synchronize(area);
    }

    /// <summary>IsStringTrue().</summary>
    internal static bool IsTrue(string? value) => value?.ToLowerInvariant() is "true" or "on" or "yes" or "1";

    /// <summary>IsStringFalse().</summary>
    internal static bool IsFalse(string? value) => value?.ToLowerInvariant() is "false" or "off" or "no" or "0";

    private static bool Contains(Image image, Image source, int x, int y)
        => x >= 0 && y >= 0 && source.Width <= image.Width - x && source.Height <= image.Height - y;

    private static BlendArguments ParseArguments(ComposeOperator compose, string? args, bool sync)
    {
        const double e = Quantum.Epsilon;
        BlendArguments a = new(1, 1, 0, 0, 0, 0, 0.5, 0.05f, sync);
        GeometryFlags f = Geometry.Parse(args, out GeometryInfo g);
        bool hasSigma = (f & GeometryFlags.Sigma) != 0;
        switch (compose)
        {
            case ComposeOperator.Threshold:
                if (args is not null) a = a with { Amount = g.Rho, Threshold = hasSigma ? g.Sigma : 0.05f };
                return a with { Threshold = a.Threshold * Quantum.Range };
            case ComposeOperator.Dissolve when args is not null:
            {
                double source = g.Rho / 100.0, canvas = 1.0;
                if (source - e < 0.0) source = 0.0;
                if (source + e > 1.0)
                {
                    canvas = 2.0 - source;
                    source = 1.0;
                }
                if (hasSigma) canvas = g.Sigma / 100.0;
                if (canvas - e < 0.0) canvas = 0.0;
                if (canvas + e > 1.0) canvas = 1.0;
                return a with { SourceDissolve = source, CanvasDissolve = canvas };
            }
            case ComposeOperator.Blend when args is not null:
            {
                double source = g.Rho / 100.0;
                return a with { SourceDissolve = source, CanvasDissolve = hasSigma ? g.Sigma / 100.0 : 1.0 - source };
            }
            case ComposeOperator.Mathematics when args is not null:
                if (f == GeometryFlags.None) throw new MagickException($"invalid geometry '{args}'");
                return a with { A = g.Rho, B = g.Sigma, C = g.Xi, D = g.Psi };
            case ComposeOperator.Modulate:
                // A = luma percentage, B = chroma percentage.
                return args is null ? a with { A = 100.0, B = 100.0 } : a with { A = g.Rho, B = hasSigma ? g.Sigma : 100.0 };
            default: return a;
        }
    }

    /// <summary>Copy when the source lies entirely inside the canvas: samples move without blending.</summary>
    private static void CopyInside(Image image, Image source, int x, int y)
    {
        int ch = image.Channels, colors = image.ColorChannels;
        bool alpha = image.HasAlpha;
        bool[] flags = new bool[ch];
        image.GetUpdateFlags(flags);
        bool all = !flags.Contains(false);
        if (all && source.Width == image.Width && source.Height == image.Height && source.ColorChannels == colors
            && source.HasAlpha == alpha)
        {
            Image copy = source.Clone();
            copy.Colorspace = image.Colorspace;
            copy.SetMetaChannels(0);
            image.ReplacePixels(copy);
            return;
        }
        ForOverlay(image, source, null, x, y, true, 1, 1, (y0, y1, x0, x1, result) =>
        {
            int count = (x1 - x0) * ch, left = x0 * ch;
            float[]? scratch = all ? null : ArrayPool<float>.Shared.Rent(count);
            for (int row = y0; row < y1; row++)
            {
                ReadOnlySpan<float> s = source.Row(row - y), before = image.Row(row).Slice(left, count);
                Span<float> d = result.MutableRow(row).Slice(left, count);
                if (scratch is null)
                {
                    LayoutConverter.Convert(s, source.ColorChannels, source.HasAlpha, d, colors, alpha);
                    continue;
                }
                Span<float> t = scratch.AsSpan(0, count);
                LayoutConverter.Convert(s, source.ColorChannels, source.HasAlpha, t, colors, alpha);
                for (int c = 0; c < ch; c++)
                {
                    ReadOnlySpan<float> from = flags[c] ? t : before;
                    for (int o = c; o < d.Length; o += ch) d[o] = from[o];
                }
            }
            if (scratch is not null) ArrayPool<float>.Shared.Return(scratch);
        });
    }

    /// <summary>Intensity: the source's intensity becomes the canvas alpha (no effect without an alpha channel).</summary>
    private static void IntensityToAlpha(Image image, Image source, int x, int y, bool clamp)
    {
        if (!image.HasAlpha) return;
        int ch = image.Channels, alpha = image.AlphaIndex;
        _ = image.MutablePixels;
        RowParallel.ForRange(source.Height, source.Stride * 2L, (from, to) =>
        {
            double[] intensity = ArrayPool<double>.Shared.Rent(source.Width);
            for (int i = from; i < to; i++)
            {
                IntensityRow(source, image.Colorspace, source.Row(i), intensity.AsSpan(0, source.Width));
                Span<float> d = image.MutableRow(i + y);
                for (int k = 0, o = x * ch + alpha; k < source.Width; k++, o += ch) d[o] = Finish(intensity[k], clamp);
            }
            ArrayPool<double>.Shared.Return(intensity);
        });
    }

    /// <summary>What happens to canvas pixels the source does not cover, when not clipping to the source.</summary>
    private enum Outside
    {
        /// <summary>Colours stay, alpha becomes transparent.</summary>
        Transparent,
        /// <summary>All samples become 0.</summary>
        Clear,
        /// <summary>The source's virtual pixels are copied.</summary>
        Virtual,
        /// <summary>As Virtual with alpha scaled by the canvas dissolve factor.</summary>
        Dissolve,
        /// <summary>Over: the canvas is only clamped.</summary>
        Keep,
    }

    private static Outside OutsideRule(ComposeOperator compose) => compose switch
    {
        ComposeOperator.Alpha or ComposeOperator.ChangeMask or ComposeOperator.CopyAlpha or ComposeOperator.DstAtop
            or ComposeOperator.DstIn or ComposeOperator.In or ComposeOperator.Out or ComposeOperator.SrcIn
            or ComposeOperator.SrcOut => Outside.Transparent,
        ComposeOperator.Clear or ComposeOperator.Copy or ComposeOperator.Replace => Outside.Clear,
        ComposeOperator.Blend or ComposeOperator.Dissolve => Outside.Dissolve,
        ComposeOperator.Over or ComposeOperator.SrcOver => Outside.Keep,
        _ => Outside.Virtual,
    };

    /// <summary>
    /// The "virtual composite" branch, for the canvas pixels in <paramref name="d"/>. The alpha slot only changes when
    /// the source has alpha, whatever the channel mask says, as in the original.
    /// </summary>
    private static void RenderOutside(Outside rule, Image source, int sourceX, int sourceY, ReadOnlySpan<float> d,
        Span<float> o, int colors, bool alpha, bool clamp, double canvasDissolve)
    {
        int ch = colors + (alpha ? 1 : 0);
        bool setAlpha = alpha && source.HasAlpha;
        Span<float> pixel = stackalloc float[5], converted = stackalloc float[5];
        for (int i = 0, x = sourceX; i + ch <= d.Length; i += ch, x++)
        {
            float a = alpha ? d[i + colors] : 0f;
            if (rule is Outside.Virtual or Outside.Dissolve)
            {
                VirtualPixels.CopyPixel(source, x, sourceY, pixel[..source.Channels]);
                LayoutConverter.Convert(pixel[..source.Channels], source.ColorChannels, source.HasAlpha, converted[..ch], colors, alpha);
                for (int c = 0; c < colors; c++) o[i + c] = Finish(converted[c], clamp);
                // GetOneVirtualPixel() returns samples indexed by channel number while its caller expects image order. Only
                // for CMYK do these agree; elsewhere the alpha slot reads as 0.
                float virtualAlpha = colors == 4 ? converted[colors] : 0f;
                if (setAlpha) a = Finish(rule == Outside.Virtual ? virtualAlpha : canvasDissolve * virtualAlpha, clamp);
            }
            else
            {
                for (int c = 0; c < colors; c++) o[i + c] = rule == Outside.Clear ? 0f : Finish(d[i + c], clamp);
                if (setAlpha) a = rule == Outside.Keep ? Finish(a, clamp) : 0f;
            }
            if (alpha) o[i + colors] = a;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Finish(double v, bool clamp) => clamp ? Quantum.ClampPixel(v) : Quantum.FromDouble(v);

    /// <summary>Methods that work on whole pixels rather than channel by channel.</summary>
    private static bool IsWholePixel(ComposeOperator compose) => compose is ComposeOperator.Bumpmap
        or ComposeOperator.ChangeMask or ComposeOperator.Colorize or ComposeOperator.CopyAlpha
        or ComposeOperator.DarkenIntensity or ComposeOperator.LightenIntensity or ComposeOperator.Hue
        or ComposeOperator.Luminize or ComposeOperator.Modulate or ComposeOperator.RMSE or ComposeOperator.Saturate;

    /// <summary>Handles rows [y0, y1) and columns [x0, x1) of the canvas, writing to <paramref name="result"/>.</summary>
    private delegate void OverlayRows(int y0, int y1, int x0, int x1, Image result);

    /// <summary>
    /// Runs <paramref name="body"/> on the overlaid part of the canvas, taking care of everything outside it. When the
    /// canvas storage is shared the result goes to new storage, which saves the copy-on-write pass.
    /// </summary>
    private static void ForOverlay(Image image, Image source, Outside? outside, int x, int y, bool clamp,
        double canvasDissolve, long costPerSample, OverlayRows body)
    {
        int ch = image.Channels, colors = image.ColorChannels;
        bool alpha = image.HasAlpha;
        int x0 = Math.Max(x, 0), x1 = (int)Math.Max(Math.Min((long)x + source.Width, image.Width), x0);
        int y0 = Math.Max(y, 0), y1 = (int)Math.Max(Math.Min((long)y + source.Height, image.Height), y0);
        if (outside is null && (x0 == x1 || y0 == y1)) return;
        bool fresh = image.IsShared;
        Image result = fresh ? image.CloneEmpty(image.Width, image.Height) : image;
        bool allRows = fresh || outside is not null;
        int first = allRows ? 0 : y0, rows = allRows ? image.Height : y1 - y0;
        RowParallel.ForRange(rows, image.Stride * costPerSample, (from, to) =>
        {
            for (int row = first + from; row < first + to; row++)
            {
                bool covered = row >= y0 && row < y1;
                if (covered && x0 == 0 && x1 == image.Width) continue;
                ReadOnlySpan<float> d = image.Row(row);
                Span<float> o = result.MutableRow(row);
                int left = covered ? x0 * ch : d.Length, right = covered ? x1 * ch : d.Length;
                if (outside is { } r)
                {
                    RenderOutside(r, source, -x, row - y, d[..left], o, colors, alpha, clamp, canvasDissolve);
                    RenderOutside(r, source, right / ch - x, row - y, d[right..], o[right..], colors, alpha, clamp, canvasDissolve);
                }
                else if (fresh)
                {
                    d[..left].CopyTo(o);
                    d[right..].CopyTo(o[right..]);
                }
            }
            int top = Math.Max(first + from, y0), bottom = Math.Min(first + to, y1);
            if (x1 > x0 && top < bottom) body(top, bottom, x0, x1, result);
        });
        if (fresh) image.ReplacePixels(result);
    }
}
