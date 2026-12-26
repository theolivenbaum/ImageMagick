using System.Runtime.Intrinsics;
using MagickSharp.Coders;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterProperty(OperatorTable table)
    {
        table.Each("-strip", 0, static (image, _) =>
        {
            ImageAttributes a = image.Attributes;
            a.Profiles.Clear();
            foreach (string name in (ReadOnlySpan<string>)["comment", "date:create", "date:modify", "date:timestamp"]) a.Properties.Remove(name);
            a.Artifacts["png:exclude-chunk"] = "bKGD,caNv,cHRM,eXIf,gAMA,iCCP,iTXt,pHYs,sRGB,tEXt,zCCP,zTXt,date";
        });
        table.List("-type", 1, static (context, args) =>
        {
            context.Settings.Type = args[0];
            ImageType type = OptionParser.Enum<ImageType>(args[0]);
            foreach (Image image in context.Images) ImageTypes.SetType(image, type, args.Settings);
        });
        table.List("+type", 0, static (context, _) =>
        {
            context.Settings.Type = null;
            foreach (Image image in context.Images) image.Attributes.Type = ImageType.Undefined;
        });
        table.Each("-monochrome", 0, static (image, args) => ImageTypes.SetType(image, ImageType.Bilevel, args.Settings));
        table.List("-depth", 1, static (context, args) => SetDepth(context, OptionParser.Integer(args[0])));
        table.List("+depth", 0, static (context, _) => SetDepth(context, 16));
    }

    private static void SetDepth(PipelineContext context, int depth)
    {
        context.Settings.Depth = depth;
        foreach (Image image in context.Images) ImageTypes.SetDepth(image, depth, context.Settings.Dither);
    }
}

/// <summary>
/// The image type functions of attribute.c and colorspace.c. <see cref="ImageAttributes.Type"/> is what an earlier step
/// established about the pixels: when it names a gray type nobody looks at the pixels again.
/// </summary>
public static class ImageTypes
{
    public static bool IsGray(ImageType type) => type is ImageType.Bilevel or ImageType.Grayscale or ImageType.GrayscaleAlpha;

    /// <summary>The option name of a type. "Matte" is the older spelling of "Alpha".</summary>
    internal static string Name(ImageType type) => type.ToString().Replace("Matte", "Alpha");

    /// <summary>GetImageDepth(): the fewest bits per sample that hold the updatable channels exactly.</summary>
    public static int IdentifyDepth(Image image)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        int depth = 1;
        for (int m = 0; m < image.MetaChannels; m++)
            if (image.UpdatesMeta(m) && image.Attributes.StorageClass != StorageClass.Pseudo)
                foreach (float v in image.MetaPixels(m)) Raise(v);
        if (image.Attributes is { StorageClass: StorageClass.Pseudo, Colormap: { } map } && !image.HasAlpha)
        {
            bool gray = image.ColorChannels == 1;
            foreach (PixelColor c in map)
            {
                if (update[0]) Raise((float)c.Red);
                if (update[gray ? 0 : 1]) Raise((float)c.Green);
                if (update[gray ? 0 : 2]) Raise((float)c.Blue);
            }
            return depth;
        }
        for (int y = 0; y < image.Height && depth < 16; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            for (int i = 0, c = 0; i < row.Length; i++)
            {
                if (update[c]) Raise(row[i]);
                if (++c == update.Length) c = 0;
            }
        }
        return depth;

        void Raise(float v)
        {
            while (depth < 16 && new DepthRounding((1 << depth) - 1).Round(v) != v) depth++;
        }
    }

    /// <summary>GetImageType(): the type by metadata only.</summary>
    public static ImageType GetType(Image image)
    {
        bool alpha = image.HasAlpha;
        ImageAttributes a = image.Attributes;
        if (image.Colorspace == Colorspace.CMYK) return alpha ? ImageType.ColorSeparationAlpha : ImageType.ColorSeparation;
        if (a.Type == ImageType.Bilevel) return ImageType.Bilevel;
        if (IsGray(a.Type)) return alpha ? ImageType.GrayscaleAlpha : ImageType.Grayscale;
        if (a.StorageClass == StorageClass.Pseudo) return alpha ? ImageType.PaletteAlpha : ImageType.Palette;
        return alpha ? ImageType.TrueColorAlpha : ImageType.TrueColor;
    }

    /// <summary>IdentifyImageGray(): a gray type, or Undefined when the image holds colours.</summary>
    public static ImageType IdentifyGray(Image image)
    {
        if (IsGray(image.Attributes.Type)) return image.Attributes.Type;
        if (!AlphaChannel.IsSrgbCompatible(image.Colorspace)) return ImageType.Undefined;
        return CoderSupport.IdentifyGray(image) switch
        {
            GrayKind.Color => ImageType.Undefined,
            GrayKind.Bilevel => ImageType.Bilevel,
            _ => image.HasAlpha ? ImageType.GrayscaleAlpha : ImageType.Grayscale,
        };
    }

    /// <summary>IdentifyImageMonochrome(): whether every pixel is black or white.</summary>
    public static bool IdentifyMonochrome(Image image)
        => image.Attributes.Type == ImageType.Bilevel
            || AlphaChannel.IsSrgbCompatible(image.Colorspace) && CoderSupport.IdentifyGray(image) == GrayKind.Bilevel;

    /// <summary>IdentifyImageType(): the simplest type that can hold the pixels.</summary>
    public static ImageType Identify(Image image)
    {
        bool alpha = image.HasAlpha;
        if (image.Colorspace == Colorspace.CMYK) return alpha ? ImageType.ColorSeparationAlpha : ImageType.ColorSeparation;
        ImageType gray = IdentifyGray(image);
        if (gray != ImageType.Undefined) return gray;
        if (HoldsPalette(image)) return alpha ? ImageType.PaletteAlpha : ImageType.Palette;
        return alpha ? ImageType.TrueColorAlpha : ImageType.TrueColor;
    }

    /// <summary>IdentifyPaletteImage(): at most 256 colours.</summary>
    public static bool HoldsPalette(Image image)
    {
        if (IsIndexed(image)) return image.Attributes.Colormap!.Length <= 256;
        using ColorSet colors = new(image, 256);
        return colors.Count <= 256;
    }

    /// <summary>SetImageGray(): re-tags an image that holds only grays as gray.</summary>
    public static bool TrySetGray(Image image)
    {
        if (IsGray(image.Attributes.Type)) return true;
        if (!AlphaChannel.IsSrgbCompatible(image.Colorspace)) return false;
        if (image.Attributes.Properties.TryGetValue("colorspace:auto-grayscale", out string? auto)
            && auto.ToLowerInvariant() is "false" or "no" or "off" or "0") return false;
        ImageType type = IdentifyGray(image);
        if (type == ImageType.Undefined) return false;
        ColorspaceTransform.Assign(image, Colorspace.Gray);
        image.Attributes.Type = type;
        return true;
    }

    /// <summary>SetImageMonochrome(): re-tags an image that is only black and white as gray.</summary>
    public static bool TrySetMonochrome(Image image)
    {
        if (image.Attributes.Type == ImageType.Bilevel) return true;
        if (!IdentifyMonochrome(image)) return false;
        ColorspaceTransform.Assign(image, Colorspace.Gray);
        image.Attributes.Type = ImageType.Bilevel;
        return true;
    }

    /// <summary>SetImageStorageClass(DirectClass).</summary>
    internal static void SetDirect(Image image)
    {
        ImageAttributes a = image.Attributes;
        if (a.StorageClass != StorageClass.Pseudo) return;
        a.StorageClass = StorageClass.Direct;
        a.Type = ImageType.Undefined;
    }

    /// <summary>
    /// Whether the image is still indexed. Operators change pixels without looking at the colormap, where the original
    /// makes the image direct; this catches up.
    /// </summary>
    internal static bool IsIndexed(Image image)
    {
        if (image.Attributes.StorageClass != StorageClass.Pseudo) return false;
        if (Quantization.HasColormap(image)) return true;
        SetDirect(image);
        return false;
    }

    /// <summary>SetImageType(): converts the image so that it has the given type.</summary>
    public static void SetType(Image image, ImageType type, MagickSettings settings)
    {
        QuantizeSettings quantize = new(256, 0, BuiltinOperators.GetQuantizeSettings(settings).Dither, Colorspace.Undefined);
        switch (type)
        {
            case ImageType.Bilevel:
                if (!IsGray(image.Attributes.Type)) ColorspaceTransform.Convert(image, Colorspace.Gray);
                HistogramOperations.Normalize(image);
                Thresholds.Bilevel(image, Quantum.Range / 2.0);
                Quantization.Quantize(image, quantize with { Colors = 2, Colorspace = Colorspace.Gray });
                image.RemoveAlphaChannel();
                break;
            case ImageType.Grayscale:
                if (!IsGray(image.Attributes.Type)) ColorspaceTransform.Convert(image, Colorspace.Gray);
                image.RemoveAlphaChannel();
                break;
            case ImageType.GrayscaleAlpha:
                if (!IsGray(image.Attributes.Type)) ColorspaceTransform.Convert(image, Colorspace.Gray);
                image.AddAlpha();
                break;
            case ImageType.Palette:
                ToRgb(image);
                if (!IsIndexed(image) || image.Attributes.Colormap!.Length > 256) Quantization.Quantize(image, quantize);
                image.RemoveAlphaChannel();
                break;
            case ImageType.PaletteBilevelAlpha:
            {
                ToRgb(image);
                image.AddAlpha();
                ChannelMask mask = image.Attributes.ChannelMask;
                image.Attributes.ChannelMask = ChannelMask.Alpha;
                Thresholds.Bilevel(image, Quantum.Range / 2.0);
                image.Attributes.ChannelMask = mask;
                Quantization.Quantize(image, quantize);
                break;
            }
            case ImageType.PaletteAlpha:
                ToRgb(image);
                image.AddAlpha();
                Quantization.Quantize(image, quantize);
                break;
            case ImageType.TrueColor or ImageType.TrueColorAlpha:
                ToRgb(image);
                SetDirect(image);
                if (type == ImageType.TrueColor) image.RemoveAlphaChannel(); else image.AddAlpha();
                break;
            case ImageType.ColorSeparation or ImageType.ColorSeparationAlpha:
                ColorspaceTransform.Convert(image, Colorspace.CMYK);
                SetDirect(image);
                if (type == ImageType.ColorSeparation) image.RemoveAlphaChannel(); else image.AddAlpha();
                break;
        }
        image.Attributes.Type = type;
    }

    private static void ToRgb(Image image)
    {
        if (!AlphaChannel.IsSrgbCompatible(image.Colorspace)) ColorspaceTransform.Convert(image, Colorspace.sRGB);
    }

    // ---- depth

    /// <summary>
    /// SetImageDepth(): rounds the samples to <paramref name="depth"/> bits, with error diffusion after
    /// -dither FloydSteinberg. Depths of 16 and more only set the attribute.
    /// </summary>
    public static void SetDepth(Image image, int depth, string? dither = null)
    {
        if (depth is < 0 or > 64) throw new MagickException($"invalid depth {depth}");
        if (depth < 16)
        {
            // GetQuantumRange(0) is 0: every sample becomes 0.
            double range = (1 << depth) - 1;
            if ("FloydSteinberg".Equals(dither, StringComparison.OrdinalIgnoreCase)) DiffuseDepth(image, range);
            else RoundToDepth(image, range);
        }
        image.Attributes.Depth = depth;
    }

    private static void RoundToDepth(Image image, double range)
    {
        Span<bool> flags = stackalloc bool[5];
        image.GetUpdateFlags(flags);
        int n = image.Channels;
        bool all = !flags[..n].Contains(false);
        ulong bits = 0;
        for (int c = 0; c < n; c++) if (flags[c]) bits |= 1ul << c;
        DepthRounding rounding = new(range);
        MetaPlanes.UpdateRows(image, (_, _, row) => rounding.Apply(row));
        _ = image.MutablePixels;
        RowParallel.ForRange(image.Height, (long)image.Stride * 2, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                if (all) rounding.Apply(row);
                else
                    for (int c = 0; c < n; c++)
                        if ((bits >> c & 1) != 0)
                            for (int i = c; i < row.Length; i += n) row[i] = rounding.Round(row[i]);
            }
        });
        if (image.Attributes is not { StorageClass: StorageClass.Pseudo, Colormap: { } map }) return;
        PixelColor[] rounded = new PixelColor[map.Length];
        for (int i = 0; i < map.Length; i++)
        {
            PixelColor c = map[i];
            // A gray image has one channel, but the original's three aliases of it all count as updatable.
            bool gray = image.ColorChannels == 1;
            rounded[i] = c with
            {
                Red = flags[0] ? rounding.Round((float)c.Red) : c.Red,
                Green = flags[gray ? 0 : 1] ? rounding.Round((float)c.Green) : c.Green,
                Blue = flags[gray ? 0 : 2] ? rounding.Round((float)c.Blue) : c.Blue,
                Alpha = image.HasAlpha && flags[image.AlphaIndex] ? rounding.Round((float)c.Alpha) : c.Alpha,
            };
        }
        image.Attributes.Colormap = rounded;
    }

    private static void DiffuseDepth(Image image, double range)
    {
        SetDirect(image);
        int n = image.Channels;
        bool[] update = new bool[n];
        image.GetUpdateFlags(update);
        DepthRounding rounding = new(range);
        MetaPlanes.UpdateRows(image, (_, _, row) => rounding.DiffuseChannel(row, 0, 1), cost: 12);
        _ = image.MutablePixels;
        // The original also passes errors to the next row, but clears them when it gets there. So only the 7/16 to the
        // right have an effect, and rows are independent.
        RowParallel.ForRange(image.Height, image.Stride * 12L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                if (n is 3 or 4 && !update.Contains(false)) rounding.Diffuse(image.MutableRow(y), n);
                else for (int c = 0; c < n; c++) if (update[c]) rounding.DiffuseChannel(image.MutableRow(y), c, n);
            }
        });
    }
}

/// <summary>ScaleAnyToQuantum(ScaleQuantumToAny(x)): the nearest level of a sample depth.</summary>
internal readonly struct DepthRounding(double range)
{
    private readonly double _step = Quantum.SafeReciprocal(range);

    public float Round(float value)
    {
        if (!(value > 0f)) return 0f;
        double level = value >= Quantum.Range ? range : Math.Min(Math.Floor(range * value / 65535.0 + 0.5), range);
        return (float)(65535.0 * (level * _step));
    }

    public void DiffuseChannel(Span<float> row, int first, int step)
    {
        double error = 0;
        for (int i = first; i < row.Length; i += step)
        {
            double pixel = row[i] + 7.0 * error / 16.0;
            row[i] = Round((float)pixel);
            error = pixel - row[i];
        }
    }

    /// <summary>The same for all of 3 or 4 channels at once.</summary>
    public void Diffuse(Span<float> row, int n)
    {
        Vector256<double> levels = Vector256.Create(range), white = Vector256.Create(65535.0), half = Vector256.Create(0.5),
            step = Vector256.Create(_step), share = Vector256.Create(7.0 / 16.0), error = default;
        for (; row.Length >= n; row = row[n..])
        {
            Vector128<float> s = n == 4 ? Vector128.Create<float>(row) : Vector128.Create(row[0], row[1], row[2], 0f);
            Vector256<double> pixel = Vector256.WidenLower(s.ToVector256()) + share * error;
            Vector128<float> narrow = Vector256.Narrow(pixel, pixel).GetLower();
            narrow = Vector128.Min(Vector128.ConditionalSelect(Vector128.GreaterThan(narrow, default), narrow, default), Vector128.Create(Quantum.Range));
            Vector256<double> level = Vector256.Min(Vector256.Floor(levels * Vector256.WidenLower(narrow.ToVector256()) / white + half), levels) * step;
            level *= white;
            Vector128<float> result = Vector256.Narrow(level, level).GetLower();
            error = pixel - Vector256.WidenLower(result.ToVector256());
            if (n == 4) result.CopyTo(row);
            else (row[0], row[1], row[2]) = (result[0], result[1], result[2]);
        }
    }

    public void Apply(Span<float> row)
    {
        V scale = Vector512.Create(range), white = Vector512.Create(65535.0), half = Vector512.Create(0.5), step = Vector512.Create(_step);
        while (row.Length >= F.Count)
        {
            F v = Vector512.Create<float>(row);
            v = Vector512.ConditionalSelect(Vector512.GreaterThan(v, F.Zero), v, F.Zero);
            (V a, V b) = Vector512.Widen(v);
            a = white * (Vector512.Min(Vector512.Floor(scale * a / white + half), scale) * step);
            b = white * (Vector512.Min(Vector512.Floor(scale * b / white + half), scale) * step);
            Vector512.Narrow(a, b).CopyTo(row);
            row = row[F.Count..];
        }
        for (int i = 0; i < row.Length; i++) row[i] = Round(row[i]);
    }
}
