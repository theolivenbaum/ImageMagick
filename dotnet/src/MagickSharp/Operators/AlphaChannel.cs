using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

public enum AlphaChannelOption
{
    Undefined, Activate, Associate, Background, Copy, Deactivate, Discrete, Disassociate, Extract, Off, OffIfOpaque, On,
    Opaque, Remove, Set, Shape, Reset = Set, Transparent = Shape + 1,
}

/// <summary>-alpha: port of SetImageAlphaChannel (MagickCore/channel.c).</summary>
public static class AlphaChannel
{
    public static void Apply(Image image, AlphaChannelOption option)
    {
        ImageAttributes a = image.Attributes;
        bool blends = image.HasAlpha && a.AlphaTrait == AlphaTrait.Blend;
        if (option is AlphaChannelOption.Associate or AlphaChannelOption.Disassociate or AlphaChannelOption.Copy
            or AlphaChannelOption.Extract or AlphaChannelOption.Shape) a.StorageClass = StorageClass.Direct;
        switch (option)
        {
            case AlphaChannelOption.Activate:
                // Unlike On, a new channel is not initialised to opaque: the pixel cache leaves it zero.
                image.AddAlpha(0f);
                a.AlphaTrait = AlphaTrait.Blend;
                break;
            case AlphaChannelOption.Associate:
                if (image.HasAlpha) Scale(image, associate: true);
                image.AddAlpha(0f);
                image.Attributes.AlphaTrait = AlphaTrait.Copy;
                break;
            case AlphaChannelOption.Disassociate:
                image.AddAlpha(0f);
                a.AlphaTrait = AlphaTrait.Blend;
                Scale(image, associate: false);
                break;
            case AlphaChannelOption.Background:
                if (blends) FillTransparent(image);
                break;
            case AlphaChannelOption.Copy:
                CopyIntensity(image);
                a.Type = ImageType.Undefined;
                break;
            case AlphaChannelOption.Deactivate:
                if (!blends) Set(image, Quantum.Opaque);
                a.AlphaTrait = AlphaTrait.Copy;
                break;
            case AlphaChannelOption.Discrete:
                if (!blends) Set(image, Quantum.Opaque);
                a.AlphaTrait = AlphaTrait.Update;
                break;
            case AlphaChannelOption.Extract:
                Extract(image);
                break;
            case AlphaChannelOption.Off:
                if (blends) image.RemoveAlphaChannel();
                break;
            case AlphaChannelOption.OffIfOpaque:
                if (blends && IsOpaque(image)) image.RemoveAlphaChannel();
                break;
            case AlphaChannelOption.On or AlphaChannelOption.Set:
                if (!blends) Set(image, Quantum.Opaque);
                break;
            case AlphaChannelOption.Opaque:
                Set(image, Quantum.Opaque);
                break;
            case AlphaChannelOption.Transparent:
                Set(image, Quantum.Transparent);
                break;
            case AlphaChannelOption.Remove:
                if (blends) Flatten(image);
                break;
            case AlphaChannelOption.Shape:
                Shape(image);
                break;
        }
    }

    /// <summary>SetImageAlpha(): every pixel gets this alpha, adding the channel when missing.</summary>
    public static void Set(Image image, float alpha)
    {
        image.Attributes.AlphaTrait = AlphaTrait.Blend;
        if (!image.HasAlpha) image.AddAlpha(alpha);
        else if (image.Masks is null) PointMap.Apply(image, new Constant(alpha), 1 << image.AlphaIndex, 1);
        else
        {
            image.Synchronize();
            image.FillAlphaUnderMask(alpha);
        }
    }

    /// <summary>Whether every pixel is opaque; true without an alpha channel.</summary>
    public static bool IsOpaque(Image image)
    {
        if (!image.HasAlpha) return true;
        ReadOnlySpan<float> p = image.Pixels;
        for (int i = image.AlphaIndex; i < p.Length; i += image.Channels)
            if (p[i] != Quantum.Opaque) return false;
        return true;
    }

    /// <summary>
    /// ConformPixelInfo(): expresses a colour in the image's terms. A coloured background turns a gray image into sRGB,
    /// and a colour with alpha gives the image an alpha channel, as in the original.
    /// </summary>
    internal static PixelColor Conform(Image image, in PixelColor source)
    {
        PixelColor c = ColorspaceTransform.Conform(source, image.Colorspace, image);
        if (image.IsGray && !image.Attributes.Background.IsGray) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        if (c.HasAlpha) Require(image);
        return c;
    }

    /// <summary>
    /// What the original does before it writes alpha: an image whose alpha does not blend, as after "-alpha copy", starts
    /// again with an opaque one.
    /// </summary>
    internal static void Require(Image image)
    {
        if (!image.Blends) Set(image, Quantum.Opaque);
    }

    /// <summary>IssRGBCompatibleColorspace().</summary>
    internal static bool IsSrgbCompatible(Colorspace c) => ColorspaceTransform.IsRgbCompatible(c);

    private static void Scale(Image image, bool associate)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        MetaPlanes.UpdateRows(image, (_, y, row) =>
        {
            ReadOnlySpan<float> p = image.Row(y);
            for (int x = 0, i = image.AlphaIndex; x < row.Length; x++, i += image.Channels)
            {
                double gamma = Quantum.Scale * p[i];
                row[x] = Quantum.FromDouble((associate ? gamma : Quantum.SafeReciprocal(gamma)) * row[x]);
            }
        });
        PixelMap.Apply(image, new ScaleKernel(associate, new(update, image)), 3);
    }

    private static void FillTransparent(Image image)
    {
        PixelColor c = Conform(image, image.Attributes.Background);
        PixelMap.Apply(image, new FillTransparentKernel(c, image.IsGray), 2);
    }

    private static void CopyIntensity(Image image)
    {
        IntensityKernel intensity = IntensityKernel.For(image);
        if (image.IsMasked)
        {
            image.AddAlpha(0f);
            image.Attributes.AlphaTrait = AlphaTrait.Update;
        }
        if (image.HasAlpha) PixelMap.Apply(image, new ShapeKernel(intensity, default, false, false, true), 3);
        else
        {
            // GetPixelIntensity of a lone gray channel is the sample itself, but by now C has added the alpha channel.
            Image result = image.CloneEmpty(image.Width, image.Height, hasAlpha: true);
            PixelMap.Apply(image, result, new ShapeKernel(intensity, default, false, false, true), 3);
            image.ReplacePixels(result);
        }
        image.Attributes.AlphaTrait = AlphaTrait.Update;
    }

    private static void Shape(Image image)
    {
        PixelColor c = Conform(image, image.Attributes.Background);
        ShapeKernel kernel = new(IntensityKernel.For(image), c, true, image.IsGray, false);
        if (image.IsMasked) image.AddAlpha(0f);
        Image result = image.CloneEmpty(image.Width, image.Height, hasAlpha: true);
        PixelMap.Apply(image, result, kernel, 3);
        image.ReplacePixels(result);
        image.Attributes.AlphaTrait = AlphaTrait.Blend;
    }

    private static void Extract(Image image)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        ExtractKernel kernel = new(new(update, image));
        MetaPlanes.UpdateRows(image, (_, y, row) =>
        {
            ReadOnlySpan<float> p = image.Row(y);
            for (int x = 0, i = image.AlphaIndex; x < row.Length; x++, i += image.Channels)
                row[x] = image.HasAlpha ? Quantum.ClampPixel(p[i]) : Quantum.Opaque;
        });
        if (image.IsMasked)
        {
            PixelMap.Apply(image, kernel, 1);
            image.RemoveAlphaChannel();
            return;
        }
        Image result = image.CloneEmpty(image.Width, image.Height, hasAlpha: false);
        PixelMap.Apply(image, result, kernel, 1);
        image.ReplacePixels(result);
    }

    private static void Flatten(Image image)
    {
        PixelColor c = Conform(image, image.Attributes.Background);
        bool keepAlpha = image.Attributes.Background.HasAlpha;
        FlattenKernel kernel = new(c, image.IsGray);
        if (keepAlpha || image.IsMasked)
        {
            PixelMap.Apply(image, kernel, 3);
            if (!keepAlpha) image.RemoveAlphaChannel();
            return;
        }
        Image result = image.CloneEmpty(image.Width, image.Height, hasAlpha: false);
        PixelMap.Apply(image, result, kernel, 3);
        image.ReplacePixels(result);
    }

    private readonly struct Constant(float value) : IPointOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<float> Invoke(Vector512<float> sample) => Vector512.Create(value);
    }

    private readonly struct ScaleKernel(bool associate, LaneMask mask) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V gamma = a * Quantum.Scale;
            if (!associate) gamma = SafeReciprocal(gamma);
            r = Select(mask.Red, r * gamma, r);
            g = Select(mask.Green, g * gamma, g);
            b = Select(mask.Blue, b * gamma, b);
            k = Select(mask.Black, k * gamma, k);
        }
    }

    private readonly struct FillTransparentKernel(PixelColor color, bool gray) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V clear = Vector512.Equals(a, V.Zero);
            r = Select(clear, Vector512.Create(gray ? color.Blue : color.Red), r);
            g = Select(clear, Vector512.Create(color.Green), g);
            b = Select(clear, Vector512.Create(color.Blue), b);
            k = Select(clear, Vector512.Create(color.Black), k);
        }
    }

    /// <summary>Alpha becomes the pixel intensity; colours become the background or stay.</summary>
    private readonly struct ShapeKernel(IntensityKernel intensity, PixelColor color, bool fill, bool gray, bool clamp) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V x = r, y = g, z = b;
            intensity.Invoke(ref x, ref y, ref z, ref k, ref a);
            a = clamp ? Vector512.Min(Vector512.Max(x, V.Zero), Vector512.Create(65535.0)) : x;
            if (!fill) return;
            r = Vector512.Create(gray ? color.Blue : color.Red);
            g = Vector512.Create(color.Green);
            b = Vector512.Create(color.Blue);
            k = Vector512.Create(color.Black);
        }
    }

    private readonly struct ExtractKernel(LaneMask mask) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V v = Vector512.Min(Vector512.Max(a, V.Zero), Vector512.Create(65535.0));
            r = Select(mask.Red, v, r);
            g = Select(mask.Green, v, g);
            b = Select(mask.Blue, v, b);
            k = Select(mask.Black, v, k);
        }
    }

    /// <summary>FlattenPixelInfo(): composes the pixel over a background colour.</summary>
    private readonly struct FlattenKernel(PixelColor color, bool gray) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            double sa = Quantum.Scale * color.Alpha;
            V da = a * Quantum.Scale;
            V sum = Fma(da, 1.0 - sa, Vector512.Create(sa));
            V gamma = SafeReciprocal(sum);
            V under = (V.One - da) * sa * gamma, over = da * gamma;
            r = Fma(r, over, under * (gray ? color.Blue : color.Red));
            g = Fma(g, over, under * color.Green);
            b = Fma(b, over, under * color.Blue);
            k = Fma(k, over, under * color.Black);
            a = sum * 65535.0;
        }
    }
}

/// <summary>The -channel selection as whole-lane masks for pixel kernels. Gray images use the red flag throughout.</summary>
internal readonly struct LaneMask
{
    public readonly V Red, Green, Blue, Black, Alpha;

    public LaneMask(ReadOnlySpan<bool> update, Image image)
    {
        bool gray = image.IsGray;
        Red = Lane(update[0]);
        Green = Lane(update[gray ? 0 : 1]);
        Blue = Lane(update[gray ? 0 : 2]);
        Black = Lane(image.ColorChannels == 4 && update[3]);
        Alpha = Lane(image.HasAlpha && update[image.AlphaIndex]);
    }

    private static V Lane(bool on) => on ? V.AllBitsSet : V.Zero;
}
