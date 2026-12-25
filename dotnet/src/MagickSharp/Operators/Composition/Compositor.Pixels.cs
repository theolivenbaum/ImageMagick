using System.Runtime.CompilerServices;

namespace MagickSharp.Operators;

public static partial class Compositor
{
    /// <summary>One source/canvas pixel pair. Alphas are normalised, everything else is in quantum units.</summary>
    private struct PixelPair
    {
        public double SR, SG, SB, SK, SA;
        public double DR, DG, DB, DK, DA;
        /// <summary>Intensities, filled in when <see cref="IPixelBlend.NeedsIntensity"/>.</summary>
        public double SI, DI;
        /// <summary>The result, preset to the canvas pixel; A is in quantum units.</summary>
        public double R, G, B, K, A;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TakeSource() => (R, G, B, K) = (SR, SG, SB, SK);

        /// <summary>
        /// The transparency rules the colour-model methods share. Returns true when they settled the pixel; the stored
        /// alpha is always settled.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Transparent()
        {
            if (Math.Abs(Quantum.Range * SA) < Quantum.Epsilon) return true;
            if (Math.Abs(Quantum.Range * DA) < Quantum.Epsilon)
            {
                TakeSource();
                A = Quantum.Range * SA;
                return true;
            }
            A = Quantum.Range * (SA < DA ? DA : SA);
            return false;
        }
    }

    private readonly record struct PixelBlendContext(Image Image, Image Source, Colorspace Model, double Luma, double Chroma,
        bool Sync, double Fuzz, int CompareMask)
    {
        public (double X, double Y, double Z) ToModel(double r, double g, double b)
        {
            if (Model == Colorspace.HCL) return ColorMath.ToHcl(r, g, b);
            PixelColor c = ColorspaceTransform.Convert(new PixelColor(r, g, b), Model);
            return (Quantum.Scale * c.Red, Quantum.Scale * c.Green, Quantum.Scale * c.Blue);
        }

        public void FromModel(double x, double y, double z, ref PixelPair p)
        {
            if (Model == Colorspace.HCL)
            {
                (p.R, p.G, p.B) = ColorMath.FromHcl(x, y, z);
                return;
            }
            PixelColor c = ColorspaceTransform.Convert(new PixelColor(Quantum.Range * x, Quantum.Range * y, Quantum.Range * z,
                Colorspace: Model), Colorspace.sRGB);
            (p.R, p.G, p.B) = (c.Red, c.Green, c.Blue);
        }
    }

    private interface IPixelBlend
    {
        static abstract bool NeedsIntensity { get; }
        static abstract void Blend(ref PixelPair p, in PixelBlendContext c);
    }

    private readonly struct BumpmapBlend : IPixelBlend
    {
        public static bool NeedsIntensity => true;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            p.A = p.SI * p.DA;
            if (Math.Abs(Quantum.Range * p.SA) < Quantum.Epsilon) return;
            double k = Quantum.Scale * p.SI;
            (p.R, p.G, p.B, p.K) = (k * p.DR, k * p.DG, k * p.DB, k * p.DK);
        }
    }

    private readonly struct CopyAlphaBlend : IPixelBlend
    {
        public static bool NeedsIntensity => true;
        public static void Blend(ref PixelPair p, in PixelBlendContext c) => p.A = c.Source.HasAlpha ? Quantum.Range * p.SA : p.SI;
    }

    private readonly struct ChangeMaskBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        /// <summary>IsFuzzyEquivalencePixel(): equal pixels become transparent.</summary>
        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            int m = c.CompareMask;
            double e = p.SA * p.SR - p.DA * p.DR;
            if ((m & 1) != 0 && ColorMath.IsSignificant(e * e, c.Fuzz)) return;
            e = p.SA * p.SG - p.DA * p.DG;
            if ((m & 2) != 0 && ColorMath.IsSignificant(e * e, c.Fuzz)) return;
            e = p.SA * p.SB - p.DA * p.DB;
            if ((m & 4) != 0 && ColorMath.IsSignificant(e * e, c.Fuzz)) return;
            e = p.SA * p.SK - p.DA * p.DK;
            if ((m & 8) != 0 && ColorMath.IsSignificant(e * e, c.Fuzz)) return;
            e = Quantum.Range * (p.SA - p.DA);
            if ((m & 16) != 0 && ColorMath.IsSignificant(e * e, c.Fuzz)) return;
            p.A = 0.0;
        }
    }

    private readonly struct DarkenIntensityBlend : IPixelBlend
    {
        public static bool NeedsIntensity => true;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (!(c.Sync ? p.SA * p.SI < p.DA * p.DI : p.SI < p.DI)) return;
            p.TakeSource();
            p.A = Quantum.Range * p.SA;
        }
    }

    private readonly struct LightenIntensityBlend : IPixelBlend
    {
        public static bool NeedsIntensity => true;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (!(c.Sync ? p.SA * p.SI > p.DA * p.DI : p.SI > p.DI)) return;
            p.TakeSource();
            p.A = Quantum.Range * p.SA;
        }
    }

    private readonly struct ColorizeBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (p.Transparent()) return;
            (_, _, double luma) = c.ToModel(p.DR, p.DG, p.DB);
            (double hue, double chroma, _) = c.ToModel(p.SR, p.SG, p.SB);
            c.FromModel(hue, chroma, luma, ref p);
        }
    }

    private readonly struct HueBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (p.Transparent()) return;
            (_, double chroma, double luma) = c.ToModel(p.DR, p.DG, p.DB);
            (double hue, _, _) = c.ToModel(p.SR, p.SG, p.SB);
            c.FromModel(hue, chroma, luma, ref p);
        }
    }

    private readonly struct LuminizeBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (p.Transparent()) return;
            (double hue, double chroma, _) = c.ToModel(p.DR, p.DG, p.DB);
            (_, _, double luma) = c.ToModel(p.SR, p.SG, p.SB);
            c.FromModel(hue, chroma, luma, ref p);
        }
    }

    private readonly struct SaturateBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (p.Transparent()) return;
            (double hue, _, double luma) = c.ToModel(p.DR, p.DG, p.DB);
            (_, double chroma, _) = c.ToModel(p.SR, p.SG, p.SB);
            c.FromModel(hue, chroma, luma, ref p);
        }
    }

    private readonly struct ModulateBlend : IPixelBlend
    {
        public static bool NeedsIntensity => true;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            const double midpoint = (Quantum.Range + 1.0) / 2.0;
            if (Math.Abs(Quantum.Range * p.SA) < Quantum.Epsilon) return;
            double offset = Math.Truncate(p.SI - midpoint);
            if (offset == 0) return;
            (double hue, double chroma, double luma) = c.ToModel(p.DR, p.DG, p.DB);
            c.FromModel(hue, chroma * 0.01 * c.Chroma, luma + 0.01 * c.Luma * offset / midpoint, ref p);
        }
    }

    private readonly struct RmseBlend : IPixelBlend
    {
        public static bool NeedsIntensity => false;

        public static void Blend(ref PixelPair p, in PixelBlendContext c)
        {
            if (p.Transparent()) return;
            double r = p.DR - p.SR, g = p.DG - p.SG, b = p.DB - p.SB;
            p.R = p.G = p.B = Math.Sqrt((r * r + g * g + b * b) / 3.0);
        }
    }

    private static void CompositeWholePixels(Image image, Image source, ComposeOperator compose, bool clip, int x, int y,
        bool clamp, in BlendArguments a)
    {
        Colorspace model = Colorspace.HCL;
        if (image.Attributes.Artifacts.TryGetValue("compose:colorspace", out string? text)
            && OptionParser.TryEnum(text, out Colorspace chosen) && chosen != Colorspace.Undefined) model = chosen;
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        int mask = 0;
        for (int i = 0; i < image.ColorChannels; i++) if (update[i]) mask |= 1 << i;
        if (source.HasAlpha && image.HasAlpha && update[image.ColorChannels]) mask |= 16;
        double fuzz = image.Attributes.Fuzz * image.Attributes.Fuzz + source.Attributes.Fuzz * source.Attributes.Fuzz;
        PixelBlendContext c = new(image, source, model, a.A, a.B, a.Sync, fuzz, mask);
        Outside? outside = clip ? null : OutsideRule(compose);
        switch (compose)
        {
            case ComposeOperator.Bumpmap: RunPixels<BumpmapBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.CopyAlpha: RunPixels<CopyAlphaBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.ChangeMask: RunPixels<ChangeMaskBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.DarkenIntensity: RunPixels<DarkenIntensityBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.LightenIntensity: RunPixels<LightenIntensityBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.Colorize: RunPixels<ColorizeBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.Hue: RunPixels<HueBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.Luminize: RunPixels<LuminizeBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.Saturate: RunPixels<SaturateBlend>(c, outside, x, y, clamp); break;
            case ComposeOperator.Modulate: RunPixels<ModulateBlend>(c, outside, x, y, clamp); break;
            default: RunPixels<RmseBlend>(c, outside, x, y, clamp); break;
        }
    }

    private static void RunPixels<TBlend>(PixelBlendContext context, Outside? outside, int offsetX, int offsetY, bool clamp)
        where TBlend : struct, IPixelBlend
    {
        Image image = context.Image, source = context.Source;
        bool[] update = new bool[5];
        image.GetUpdateFlags(update);
        ForOverlay(image, source, outside, offsetX, offsetY, clamp, 1, 8, (y0, y1, x0, x1, result) =>
        {
            int ch = image.Channels, colors = image.ColorChannels, sc = source.Channels, sourceColors = source.ColorChannels;
            bool alpha = image.HasAlpha, sourceAlpha = source.HasAlpha;
            // A single-channel pixel is its own intensity.
            bool sourceSingle = colors == 1 && !sourceAlpha && !source.HasHiddenChannels, canvasSingle = colors == 1 && !alpha && !image.HasHiddenChannels;
            for (int y = y0; y < y1; y++)
            {
                ReadOnlySpan<float> s = source.Row(y - offsetY)[((x0 - offsetX) * sc)..], d = image.Row(y)[(x0 * ch)..(x1 * ch)];
                Span<float> o = result.MutableRow(y)[(x0 * ch)..(x1 * ch)];
                for (; d.Length >= ch && o.Length >= ch && s.Length >= sc; s = s[sc..], d = d[ch..], o = o[ch..])
                {
                    PixelPair p = default;
                    p.SR = s[0];
                    if (sourceColors >= 3 && colors > 1) (p.SG, p.SB) = (s[1], s[2]); else p.SG = p.SB = p.SR;
                    if (sourceColors == 4 && colors == 4) p.SK = s[3];
                    p.SA = sourceAlpha ? Quantum.Scale * s[sourceColors] : 1.0;
                    p.DR = d[0];
                    if (colors >= 3) (p.DG, p.DB) = (d[1], d[2]); else p.DG = p.DB = p.DR;
                    if (colors == 4) p.DK = d[3];
                    p.DA = alpha ? Quantum.Scale * d[colors] : 1.0;
                    if (TBlend.NeedsIntensity)
                    {
                        Colorspace space = image.Colorspace;
                        p.SI = sourceSingle ? p.SR : ColorMath.Intensity(source.Attributes.Intensity, space, p.SR, p.SG, p.SB);
                        p.DI = canvasSingle ? p.DR : ColorMath.Intensity(image.Attributes.Intensity, space, p.DR, p.DG, p.DB);
                    }
                    (p.R, p.G, p.B, p.K, p.A) = (p.DR, p.DG, p.DB, p.DK, Quantum.Range * p.DA);
                    TBlend.Blend(ref p, context);
                    o[0] = update[0] ? Finish(p.R, clamp) : d[0];
                    if (colors >= 3)
                    {
                        o[1] = update[1] ? Finish(p.G, clamp) : d[1];
                        o[2] = update[2] ? Finish(p.B, clamp) : d[2];
                        if (colors == 4) o[3] = update[3] ? Finish(p.K, clamp) : d[3];
                    }
                    if (alpha) o[colors] = update[colors] ? Finish(p.A, clamp) : d[colors];
                }
            }
        });
    }

    /// <summary>
    /// GetPixelIntensity() over a row of <paramref name="source"/>, seen as an image of colorspace <paramref name="space"/>.
    /// </summary>
    internal static void IntensityRow(Image source, Colorspace space, ReadOnlySpan<float> s, Span<double> intensity)
    {
        int sc = source.Channels;
        bool gray = Image.ColorChannelCount(space) == 1, single = gray && !source.HasAlpha && !source.HasHiddenChannels;
        bool color = source.ColorChannels >= 3 && !gray;
        PixelIntensity method = source.Attributes.Intensity;
        for (int i = 0; i < intensity.Length; i++, s = s[sc..])
        {
            double r = s[0];
            intensity[i] = single ? r
                : color ? ColorMath.Intensity(method, space, r, s[1], s[2]) : ColorMath.Intensity(method, space, r, r, r);
        }
    }
}
