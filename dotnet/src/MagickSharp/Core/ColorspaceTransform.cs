using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp;

/// <summary>Colorspace conversion (MagickCore/colorspace.c). Owned by the Color area.</summary>
public static class ColorspaceTransform
{
    /// <summary>
    /// Converts pixels in place to <paramref name="target"/>, changing the channel count when needed
    /// (TransformImageColorspace). No-op when already there. As in the original, everything goes through sRGB, ICC
    /// profiles are dropped, -channel is ignored and alpha is untouched.
    /// </summary>
    public static void Convert(Image image, Colorspace target)
    {
        Colorspace source = image.Colorspace;
        if (source == target) return;
        Coders.Metadata.ProfileReader.Remove(image.Attributes, "icc");
        image.Attributes.Profiles.Remove("icm");
        // TransformImageColorspace() goes through sRGB, and looks at the colormap on both ways.
        if (image.Attributes.StorageClass == StorageClass.Pseudo && target != Colorspace.Undefined)
        {
            if (UsesTables(source))
            {
                ConvertIndexed(image, source, Colorspace.sRGB);
                source = Colorspace.sRGB;
            }
            if (UsesTables(target) && IsSrgb(source)) ConvertIndexed(image, source, target);
            else if (source != target) Operators.Colormaps.Resolve(image);
            if (image.Colorspace == target) return;
        }
        ImageType type = image.Attributes.Type;
        ConvertPixels(image, source, target);
        image.Attributes.Type = target switch
        {
            Colorspace.Gray or Colorspace.LinearGray => ImageType.Grayscale,
            Colorspace.CMYK => image.HasAlpha ? ImageType.ColorSeparationAlpha : ImageType.ColorSeparation,
            _ => type,
        };
    }

    private static bool IsSrgb(Colorspace c) => c is Colorspace.sRGB or Colorspace.Transparent;

    /// <summary>A conversion that changes only the colormap, if there is one, and then gives the pixels its colours.</summary>
    private static void ConvertIndexed(Image image, Colorspace source, Colorspace target)
    {
        ImageType type = image.Attributes.Type;
        if (Operators.Colormaps.Apply(image, map => ConvertPixels(map, source, target), null, syncs: true)) Assign(image, target);
        else ConvertPixels(image, source, target);
        image.Attributes.Type = type;
    }

    private static void ConvertPixels(Image image, Colorspace source, Colorspace target)
    {
        if (target == Colorspace.Undefined)
        {
            Assign(image, target);
            return;
        }
        if (target is Colorspace.sRGB or Colorspace.Transparent)
        {
            ToSrgb(image);
            return;
        }
        // A gray image reads as r = g = b, so the widening pass can be skipped.
        if (source is not (Colorspace.sRGB or Colorspace.Transparent) && (source != Colorspace.Gray || image.Masks is not null)) ToSrgb(image);
        FromSrgb(image, target);
    }

    /// <summary>
    /// Converts a single colour. As ConvertRGBToCMYK does for a colour tagged sRGB (but not for sRGB images), sRGB to CMYK
    /// goes through linear light. Gray results carry the gray value in all three components.
    /// </summary>
    public static PixelColor Convert(in PixelColor color, Colorspace target) => Convert(color, target, ColorspaceParameters.Default);

    private static PixelColor Convert(in PixelColor color, Colorspace target, in ColorspaceParameters p)
    {
        if (color.Colorspace == target) return color;
        V r = Vector512.Create(color.Red), g = Vector512.Create(color.Green), b = Vector512.Create(color.Blue);
        V k = Vector512.Create(color.Black), a = V.Zero;
        if (color.Colorspace is not (Colorspace.sRGB or Colorspace.Transparent or Colorspace.Gray))
        {
            SingleColor visitor = new(r, g, b, k);
            VisitToRgb(color.Colorspace, p, null, ref visitor);
            (r, g, b, k) = (visitor.Red, visitor.Green, visitor.Blue, visitor.Black);
        }
        if (target is not (Colorspace.sRGB or Colorspace.Transparent))
        {
            if (target == Colorspace.CMYK) (r, g, b) = (Decode(r), Decode(g), Decode(b));
            SingleColor visitor = new(r, g, b, k);
            VisitFromRgb(target, p, null, ref visitor);
            (r, g, b, k) = (visitor.Red, visitor.Green, visitor.Blue, visitor.Black);
        }
        if (target is Colorspace.Gray or Colorspace.LinearGray) g = b = r;
        return color with
        {
            Red = r[0], Green = g[0], Blue = b[0], Black = target == Colorspace.CMYK ? k[0] : 0,
            Colorspace = target == Colorspace.Transparent ? Colorspace.sRGB : target,
        };
    }

    /// <summary>
    /// The colour part of ConformPixelInfo(): a colour in the terms of an image in colorspace <paramref name="target"/>.
    /// Colours of the RGB kind, gray ones included, are converted for CMYK images only; any other image takes their values
    /// as they are. <paramref name="settings"/> is the image that says which illuminant and white luminance to use.
    /// </summary>
    internal static PixelColor Conform(in PixelColor color, Colorspace target, Image settings)
    {
        PixelColor c = ConformColorspace(color, target, settings);
        if (target == Colorspace.CMYK) return IsRgbCompatible(c.Colorspace) ? ToCmyk(c) : c;
        return c.Colorspace == Colorspace.CMYK && IsRgbCompatible(target) ? FromCmyk(c) : c;
    }

    /// <summary>ConformPixelInfoColorspace(): <see cref="Conform"/> without conversions between RGB and CMYK.</summary>
    internal static PixelColor ConformColorspace(in PixelColor color, Colorspace target, Image settings)
    {
        PixelColor c = color;
        if (c.Colorspace != target && c.Colorspace != Colorspace.CMYK && !IsRgbCompatible(c.Colorspace))
        {
            // Clamping to quanta means single precision.
            ColorspaceParameters p = ColorspaceParameters.For(settings);
            c = IsGeneric(c.Colorspace) ? Convert(c, Colorspace.sRGB, p) : c with { Colorspace = Colorspace.sRGB };
            if (target != Colorspace.CMYK && !IsRgbCompatible(target))
                c = IsGeneric(target) ? Convert(c, target, p) : c with { Colorspace = target };
            c = c with { Red = (float)c.Red, Green = (float)c.Green, Blue = (float)c.Blue };
        }
        return c;
    }

    /// <summary>Conversions of the original that look up tables, and of an indexed image convert only the colormap.</summary>
    private static bool UsesTables(Colorspace c) => c is Colorspace.OHTA or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr or Colorspace.YCC;

    /// <summary>Whether ConvertGenericToRGB() and ConvertRGBToGeneric() know the colorspace; others pass through them unchanged.</summary>
    private static bool IsGeneric(Colorspace c) => c is not (Colorspace.Undefined or Colorspace.OHTA or Colorspace.Rec601YCbCr
        or Colorspace.Rec709YCbCr or Colorspace.YCC or Colorspace.Log);

    /// <summary>IssRGBCompatibleColorspace().</summary>
    internal static bool IsRgbCompatible(Colorspace c) => c is Colorspace.sRGB or Colorspace.RGB or Colorspace.Adobe98
        or Colorspace.ProPhoto or Colorspace.DisplayP3 or Colorspace.scRGB or Colorspace.Transparent or Colorspace.Gray
        or Colorspace.LinearGray;

    /// <summary>ConvertRGBToCMYK(): only a colour tagged sRGB is decoded to linear light.</summary>
    private static PixelColor ToCmyk(in PixelColor color)
    {
        bool encoded = color.Colorspace == Colorspace.sRGB;
        double r = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Red) : color.Red);
        double g = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Green) : color.Green);
        double b = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Blue) : color.Blue);
        if (Math.Abs(r) < Quantum.Epsilon && Math.Abs(g) < Quantum.Epsilon && Math.Abs(b) < Quantum.Epsilon)
            return color with { Red = 0, Green = 0, Blue = 0, Black = Quantum.Range, Colorspace = Colorspace.CMYK };
        double c = 1.0 - r, m = 1.0 - g, y = 1.0 - b, k = Math.Min(c, Math.Min(m, y)), scale = Quantum.SafeReciprocal(1.0 - k);
        return color with
        {
            Red = Quantum.Range * (scale * (c - k)), Green = Quantum.Range * (scale * (m - k)), Blue = Quantum.Range * (scale * (y - k)),
            Black = Quantum.Range * k, Colorspace = Colorspace.CMYK,
        };
    }

    /// <summary>ConvertCMYKToRGB()</summary>
    private static PixelColor FromCmyk(in PixelColor color)
    {
        double k = color.Black, left = Quantum.Range - k;
        return color with
        {
            Red = Quantum.Range - (Quantum.Scale * color.Red * left + k), Green = Quantum.Range - (Quantum.Scale * color.Green * left + k),
            Blue = Quantum.Range - (Quantum.Scale * color.Blue * left + k), Black = 0, Colorspace = Colorspace.sRGB,
        };
    }

    /// <summary>
    /// Re-tags the image without converting (SetImageColorspace). When the channel count changes, samples move the way the
    /// original's pixel cache moves them: gray is copied to R, G and B, colour keeps only R, a new black channel is zero.
    /// </summary>
    public static void Assign(Image image, Colorspace target)
    {
        if (image.Colorspace == target) return;
        ImageType type = target is Colorspace.Gray or Colorspace.LinearGray ? ImageType.Grayscale : image.Attributes.Type;
        if (Image.ColorChannelCount(target) == image.ColorChannels) image.Colorspace = target;
        else
        {
            Image result = image.CloneEmpty(image.Width, image.Height, target);
            PixelMap.Apply(image, result, default(CopyKernel), 1);
            image.ReplaceLayout(result);
        }
        image.Attributes.Type = type;
        image.Attributes.Describe(image.Colorspace);
    }

    /// <summary>The option name of a colorspace.</summary>
    internal static string Name(Colorspace colorspace) => colorspace == Colorspace.Lab ? "CIELab" : colorspace.ToString();

    /// <summary>TransformsRGBImage: any colorspace to sRGB.</summary>
    private static void ToSrgb(Image image)
    {
        ImagePass pass = new(image, Colorspace.sRGB);
        VisitToRgb(image.Colorspace, ColorspaceParameters.For(image), image, ref pass);
    }

    /// <summary>sRGBTransformImage: sRGB (or gray read as sRGB) to any colorspace.</summary>
    private static void FromSrgb(Image image, Colorspace target)
    {
        ImagePass pass = new(image, target);
        VisitFromRgb(target, ColorspaceParameters.For(image), image, ref pass);
    }

    /// <summary>Receives the kernel chosen for a colorspace, as a concrete type so that it is inlined.</summary>
    private interface IKernelVisitor
    {
        void Visit<TKernel>(TKernel kernel, int cost) where TKernel : struct, IPixelKernel;
    }

    private readonly struct ImagePass(Image image, Colorspace target) : IKernelVisitor
    {
        public void Visit<TKernel>(TKernel kernel, int cost) where TKernel : struct, IPixelKernel
        {
            if (Image.ColorChannelCount(target) == image.ColorChannels)
            {
                PixelMap.Apply(image, kernel, cost);
                image.Colorspace = target;
            }
            else
            {
                Image result = image.CloneEmpty(image.Width, image.Height, target);
                PixelMap.Apply(image, result, kernel, cost);
                // A mask keeps the samples as they are; they only move to the new layout.
                if (image.Masks is not null) Assign(image, target);
                image.ReplacePixels(result);
            }
            image.Attributes.Describe(image.Colorspace);
        }
    }

    private struct SingleColor(V r, V g, V b, V k) : IKernelVisitor
    {
        public V Red = r, Green = g, Blue = b, Black = k;

        public void Visit<TKernel>(TKernel kernel, int cost) where TKernel : struct, IPixelKernel
        {
            V a = V.Zero;
            kernel.Invoke(ref Red, ref Green, ref Blue, ref Black, ref a);
        }
    }

    private static void VisitToRgb<TVisitor>(Colorspace source, in ColorspaceParameters p, Image? image, ref TVisitor v)
        where TVisitor : struct, IKernelVisitor, allows ref struct
    {
        switch (source)
        {
            case Colorspace.CMYK: v.Visit(default(CmykToRgbKernel), 2); break;
            case Colorspace.Gray: v.Visit(default(CopyKernel), 1); break;
            case Colorspace.LinearGray: v.Visit(default(LinearGrayToRgbKernel), 4); break;
            case Colorspace.RGB or Colorspace.scRGB: v.Visit(default(EncodeKernel), 4); break;
            case Colorspace.CMY: v.Visit(new ToRgbKernel<Cmy>(p), 2); break;
            case Colorspace.HCL: v.Visit(new ToRgbKernel<Hcl>(p), 4); break;
            case Colorspace.HCLp: v.Visit(new ToRgbKernel<Hclp>(p), 4); break;
            case Colorspace.HSB: v.Visit(new ToRgbKernel<Hsb>(p), 4); break;
            case Colorspace.HSI: v.Visit(new ToRgbKernel<Hsi>(p), 8); break;
            case Colorspace.HSL: v.Visit(new ToRgbKernel<Hsl>(p), 4); break;
            case Colorspace.HSV: v.Visit(new ToRgbKernel<Hsv>(p), 4); break;
            case Colorspace.HWB: v.Visit(new ToRgbKernel<Hwb>(p), 4); break;
            case Colorspace.Lab: v.Visit(new ToRgbKernel<Lab>(p), 8); break;
            case Colorspace.LCH or Colorspace.LCHab: v.Visit(new ToRgbKernel<LchAb>(p), 12); break;
            case Colorspace.LCHuv: v.Visit(new ToRgbKernel<LchUv>(p), 12); break;
            case Colorspace.Luv: v.Visit(new ToRgbKernel<Luv>(p), 8); break;
            case Colorspace.LMS or Colorspace.CAT02LMS: v.Visit(new ToRgbKernel<Lms>(p), 6); break;
            case Colorspace.XYZ: v.Visit(new ToRgbKernel<Xyz>(p), 6); break;
            case Colorspace.xyY: v.Visit(new ToRgbKernel<Xyy>(p), 6); break;
            case Colorspace.Adobe98: v.Visit(new ToRgbKernel<Adobe98>(p), 8); break;
            case Colorspace.DisplayP3: v.Visit(new ToRgbKernel<DisplayP3>(p), 8); break;
            case Colorspace.ProPhoto: v.Visit(new ToRgbKernel<ProPhoto>(p), 8); break;
            case Colorspace.Jzazbz: v.Visit(new ToRgbKernel<Jzazbz>(p), 24); break;
            case Colorspace.Oklab: v.Visit(new ToRgbKernel<Oklab>(p), 6); break;
            case Colorspace.Oklch: v.Visit(new ToRgbKernel<Oklch>(p), 10); break;
            case Colorspace.YCbCr or Colorspace.YPbPr: v.Visit(new ToRgbKernel<Ypbpr>(p), 2); break;
            case Colorspace.YDbDr: v.Visit(new ToRgbKernel<Ydbdr>(p), 2); break;
            case Colorspace.YIQ: v.Visit(new ToRgbKernel<Yiq>(p), 2); break;
            case Colorspace.YUV: v.Visit(new ToRgbKernel<Yuv>(p), 2); break;
            case Colorspace.OHTA:
                v.Visit(new MatrixKernel(1, 1, -0.66668, 1, 0, 1.33333, 1, -1, -0.66668, 0, 32767.5, 32767.5, 0), 2);
                break;
            case Colorspace.Rec601YCbCr:
                v.Visit(new MatrixKernel(0.99999999999914679361, -1.2188941887145875e-06, 1.4019995886561440468,
                    0.99999975910502514331, -0.34413567816504303521, -0.71413649331646789076,
                    1.00000124040004623180, 1.77200006607230409200, 2.1453384174593273e-06, 0, 32767.5, 32767.5, 0), 2);
                break;
            case Colorspace.Rec709YCbCr:
                v.Visit(new MatrixKernel(1, 0, 1.574800, 1, -0.187324, -0.468124, 1, 1.855600, 0, 0, 32767.5, 32767.5, 0), 2);
                break;
            case Colorspace.YCC: v.Visit(default(YccToRgbKernel), 4); break;
            case Colorspace.Log:
            {
                float[] map = BuildLogMap(LogParameters.For(image), toLog: false);
                v.Visit(new LogKernel(map, false), 6);
                ArrayPool<float>.Shared.Return(map);
                break;
            }
            // sRGB and untagged images: the identity tables, which round and clamp.
            default: v.Visit(new MatrixKernel(1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0), 2); break;
        }
    }

    private static void VisitFromRgb<TVisitor>(Colorspace target, in ColorspaceParameters p, Image? image, ref TVisitor v)
        where TVisitor : struct, IKernelVisitor, allows ref struct
    {
        switch (target)
        {
            case Colorspace.CMYK: v.Visit(default(RgbToCmykKernel), 3); break;
            case Colorspace.Gray: v.Visit(default(GrayKernel), 1); break;
            case Colorspace.LinearGray: v.Visit(default(LinearGrayKernel), 4); break;
            case Colorspace.RGB or Colorspace.scRGB: v.Visit(default(DecodeKernel), 4); break;
            case Colorspace.CMY: v.Visit(new FromRgbKernel<Cmy>(p), 2); break;
            case Colorspace.HCL: v.Visit(new FromRgbKernel<Hcl>(p), 4); break;
            case Colorspace.HCLp: v.Visit(new FromRgbKernel<Hclp>(p), 4); break;
            case Colorspace.HSB: v.Visit(new FromRgbKernel<Hsb>(p), 4); break;
            case Colorspace.HSI: v.Visit(new FromRgbKernel<Hsi>(p), 6); break;
            case Colorspace.HSL: v.Visit(new FromRgbKernel<Hsl>(p), 4); break;
            case Colorspace.HSV: v.Visit(new FromRgbKernel<Hsv>(p), 4); break;
            case Colorspace.HWB: v.Visit(new FromRgbKernel<Hwb>(p), 4); break;
            case Colorspace.Lab: v.Visit(new FromRgbKernel<Lab>(p), 12); break;
            case Colorspace.LCH or Colorspace.LCHab: v.Visit(new FromRgbKernel<LchAb>(p), 14); break;
            case Colorspace.LCHuv: v.Visit(new FromRgbKernel<LchUv>(p), 12); break;
            case Colorspace.Luv: v.Visit(new FromRgbKernel<Luv>(p), 8); break;
            case Colorspace.LMS or Colorspace.CAT02LMS: v.Visit(new FromRgbKernel<Lms>(p), 6); break;
            case Colorspace.XYZ: v.Visit(new FromRgbKernel<Xyz>(p), 6); break;
            case Colorspace.xyY: v.Visit(new FromRgbKernel<Xyy>(p), 6); break;
            case Colorspace.Adobe98: v.Visit(new FromRgbKernel<Adobe98>(p), 8); break;
            case Colorspace.DisplayP3: v.Visit(new FromRgbKernel<DisplayP3>(p), 8); break;
            case Colorspace.ProPhoto: v.Visit(new FromRgbKernel<ProPhoto>(p), 8); break;
            case Colorspace.Jzazbz: v.Visit(new FromRgbKernel<Jzazbz>(p), 24); break;
            case Colorspace.Oklab: v.Visit(new FromRgbKernel<Oklab>(p), 12); break;
            case Colorspace.Oklch: v.Visit(new FromRgbKernel<Oklch>(p), 14); break;
            case Colorspace.YCbCr or Colorspace.YPbPr: v.Visit(new FromRgbKernel<Ypbpr>(p), 2); break;
            case Colorspace.YDbDr: v.Visit(new FromRgbKernel<Ydbdr>(p), 2); break;
            case Colorspace.YIQ: v.Visit(new FromRgbKernel<Yiq>(p), 2); break;
            case Colorspace.YUV: v.Visit(new FromRgbKernel<Yuv>(p), 2); break;
            case Colorspace.OHTA:
                v.Visit(new MatrixKernel(0.33333, 0.33334, 0.33333, 0.5, 0, -0.5, -0.25, 0.5, -0.25, 0, 0, 0, 32768), 2);
                break;
            case Colorspace.Rec601YCbCr:
                v.Visit(new MatrixKernel(0.298839, 0.586811, 0.114350, -0.1687367, -0.331264, 0.5, 0.5, -0.418688, -0.081312,
                    0, 0, 0, 32768), 2);
                break;
            case Colorspace.Rec709YCbCr:
                v.Visit(new MatrixKernel(0.212656, 0.715158, 0.072186, -0.114572, -0.385428, 0.5, 0.5, -0.454153, -0.045847,
                    0, 0, 0, 32768), 2);
                break;
            case Colorspace.YCC: v.Visit(default(RgbToYccKernel), 3); break;
            case Colorspace.Log:
            {
                float[] map = BuildLogMap(LogParameters.For(image), toLog: true);
                v.Visit(new LogKernel(map, true), 6);
                ArrayPool<float>.Shared.Return(map);
                break;
            }
            default: throw new MagickException($"cannot convert to colorspace {target}");
        }
    }

    /// <summary>ScaleQuantumToMap: clamp to 0..65535 and round half up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V MapIndex(V v) => Vector512.Floor(ClampRange(v) + Vector512.Create(0.5));

    /// <summary>Clamp to 0..65535 with NaN as 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V ClampRange(V v)
        => Vector512.MinNative(Select(Vector512.GreaterThan(v, V.Zero), v, V.Zero), Vector512.Create(65535.0));

    private readonly struct CopyKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a) { }
    }

    private readonly struct EncodeKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            r = Encode(r);
            g = Encode(g);
            b = Encode(b);
        }
    }

    private readonly struct DecodeKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            r = Decode(r);
            g = Decode(g);
            b = Decode(b);
        }
    }

    private readonly struct LinearGrayToRgbKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a) => r = g = b = Encode(r);
    }

    private readonly struct GrayKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a) => r = g = b = Dot(r, g, b, 0.212656, 0.715158, 0.072186);
    }

    private readonly struct LinearGrayKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
            => r = g = b = Dot(Decode(r), Decode(g), Decode(b), 0.212656, 0.715158, 0.072186);
    }

    private readonly struct CmykToRgbKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V range = Vector512.Create(65535.0), white = (range - k) * -Quantum.Scale, bias = range - k;
            r = Fma(r, white, bias);
            g = Fma(g, white, bias);
            b = Fma(b, white, bias);
        }
    }

    private readonly struct RgbToCmykKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V eps = Vector512.Create(Quantum.Epsilon);
            r *= Quantum.Scale;
            g *= Quantum.Scale;
            b *= Quantum.Scale;
            V black = Vector512.LessThan(Vector512.Abs(r), eps) & Vector512.LessThan(Vector512.Abs(g), eps)
                & Vector512.LessThan(Vector512.Abs(b), eps);
            V c = V.One - r, m = V.One - g, y = V.One - b;
            V min = Vector512.MinNative(c, Vector512.MinNative(m, y));
            V scale = Vector512.AndNot(SafeReciprocal(V.One - min) * 65535.0, black);
            r = (c - min) * scale;
            g = (m - min) * scale;
            b = (y - min) * scale;
            k = Select(black, Vector512.Create(65535.0), min * 65535.0);
        }
    }

    /// <summary>
    /// The 65536-entry x/y/z tables of colorspace.c, evaluated directly: inputs are rounded and clamped like a table index,
    /// then multiplied by a matrix, and results are clamped.
    /// </summary>
    private readonly struct MatrixKernel(double m00, double m01, double m02, double m10, double m11, double m12,
        double m20, double m21, double m22, double inX, double inY, double inZ, double chromaOffset) : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V x = MapIndex(r) - Vector512.Create(inX), y = MapIndex(g) - Vector512.Create(inY), z = MapIndex(b) - Vector512.Create(inZ);
            V offset = Vector512.Create(chromaOffset);
            r = ClampRange(Dot(x, y, z, m00, m01, m02));
            g = ClampRange(Dot(x, y, z, m10, m11, m12) + offset);
            b = ClampRange(Dot(x, y, z, m20, m21, m22) + offset);
        }
    }

    private readonly struct RgbToYccKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V x = MapIndex(r), y = MapIndex(g), z = MapIndex(b);
            // Up to 0.018 the tables hold other, already combined, constants.
            V lx = x, ly = y, lz = z, zero = V.Zero;
            V limit = Vector512.Create(1179.0);
            V sx = Vector512.LessThanOrEqual(x, limit), sy = Vector512.LessThanOrEqual(y, limit), sz = Vector512.LessThanOrEqual(z, limit);
            lx &= sx;
            ly &= sy;
            lz &= sz;
            V bias = Vector512.Create(-0.099);
            x = Select(sx, zero, Fma(x, 1.099, bias));
            y = Select(sy, zero, Fma(y, 1.099, bias));
            z = Select(sz, zero, Fma(z, 1.099, bias));
            r = ClampRange(Dot(x, y, z, 0.298839, 0.586811, 0.114350) + Dot(lx, ly, lz, 0.005382, 0.010566, 0.002052));
            g = ClampRange(Dot(x, y, z, -0.298839, -0.586811, 0.88600) + Dot(lx, ly, lz, -0.003296, -0.006471, 0.009768)
                + Vector512.Create(156 * 257.0));
            b = ClampRange(Dot(x, y, z, 0.70100, -0.586811, -0.114350) + Dot(lx, ly, lz, 0.009410, -0.007880, -0.001530)
                + Vector512.Create(137 * 257.0));
        }
    }

    private readonly struct YccToRgbKernel : IPixelKernel
    {
        public static bool UsesAlpha => false;

        /// <summary>YCCMap[]: i/1388 with six decimals, indexed by the value on a 0..1024 scale.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static V Lookup(V v)
        {
            v = v * (1024.0 / 65535.0);
            v = Vector512.MinNative(Select(Vector512.GreaterThan(v, V.Zero), v, V.Zero), Vector512.Create(1388.0));
            return Vector512.Floor(v + Vector512.Create(0.5)) * (65535.0 / 1388.0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V y = MapIndex(r) * 1.3584, c1 = MapIndex(g) - Vector512.Create(156 * 257.0), c2 = MapIndex(b) - Vector512.Create(137 * 257.0);
            r = Lookup(Fma(c2, 1.8215, y));
            g = Lookup(Fma(c2, -0.9271435, Fma(c1, -0.4302726, y)));
            b = Lookup(Fma(c1, 2.2179, y));
        }
    }

    private readonly struct LogKernel(float[] map, bool toLog) : IPixelKernel
    {
        public static bool UsesAlpha => false;

        private V Lookup(V v)
        {
            Vector512<long> index = Vector512.ConvertToInt64(MapIndex(v));
            Span<double> t = stackalloc double[8];
            for (int i = 0; i < t.Length; i++) t[i] = map[(int)index[i]];
            return Vector512.Create<double>(t);
        }

        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            if (toLog)
            {
                r = Lookup(Decode(r));
                g = Lookup(Decode(g));
                b = Lookup(Decode(b));
            }
            else
            {
                r = Encode(Lookup(r));
                g = Encode(Lookup(g));
                b = Encode(Lookup(b));
            }
        }
    }

    private readonly record struct LogParameters(double Scale, double ReferenceBlack, double ReferenceWhite)
    {
        /// <summary>GetLogParameters(), from image properties.</summary>
        public static LogParameters For(Image? image)
        {
            const double Density = 1.0 / 1.7;
            double gamma = Density, value = Property(image, "gamma", 0.0);
            if (value > 0.0) gamma = Quantum.SafeReciprocal(value);
            double film = Property(image, "film-gamma", 0.6);
            if (film <= 0.0) film = 0.6;
            double black = Math.Clamp(Property(image, "reference-black", 95.0), 0.0, 1024.0);
            double white = Math.Clamp(Property(image, "reference-white", 685.0), 0.0, 1024.0);
            return new(gamma / Density * 0.002 * Quantum.SafeReciprocal(film), Math.Min(black, white), white);
        }

        private static double Property(Image? image, string key, double fallback)
        {
            if (image is null || !image.Attributes.Properties.TryGetValue(key, out string? text)) return fallback;
            double v = OptionParser.Number(text);
            return double.IsFinite(v) ? v : fallback;
        }
    }

    private static float[] BuildLogMap(LogParameters p, bool toLog)
    {
        float[] map = ArrayPool<float>.Shared.Rent(65536);
        double black = Math.Pow(10.0, (p.ReferenceBlack - p.ReferenceWhite) * p.Scale);
        if (toLog)
        {
            double inverse = Quantum.SafeReciprocal(p.Scale);
            for (int i = 0; i < 65536; i++)
            {
                map[i] = Quantum.ClampPixel(65535.0 * (p.ReferenceWhite + Math.Log10(black + i / 65535.0 * (1.0 - black)) * inverse) / 1024.0);
            }
            return map;
        }
        int low = (int)(p.ReferenceBlack * 65535.0 / 1024.0), high = (int)(p.ReferenceWhite * 65535.0 / 1024.0);
        double range = 65535.0 * Quantum.SafeReciprocal(1.0 - black);
        for (int i = 0; i < 65536; i++)
        {
            map[i] = i <= low ? 0f : i >= high ? Quantum.Range
                : Quantum.FromDouble(range * (Math.Pow(10.0, (1024.0 * i / 65535.0 - p.ReferenceWhite) * p.Scale) - black));
        }
        return map;
    }
}
