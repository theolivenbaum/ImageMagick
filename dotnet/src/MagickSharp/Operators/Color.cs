using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterColor(OperatorTable table)
    {
        table.Each("-colorspace", 1, static (image, args) => ColorspaceTransform.Convert(image, OptionParser.Enum<Colorspace>(args[0])));
        table.Each("+colorspace", 0, static (image, _) => ColorspaceTransform.Convert(image, Colorspace.sRGB));
        table.Each("-alpha", 1, static (image, args) => AlphaChannel.Apply(image, OptionParser.Enum<AlphaChannelOption>(args[0])));
        table.List("-separate", 0, static (context, _) => context.ReplaceImages(context.Images.SelectMany(ColorOperations.Separate).ToList()));
        table.List("-combine", 0, static (context, _) => Combine(context, null));
        table.List("+combine", 1, static (context, args) => Combine(context, OptionParser.Enum<Colorspace>(args[0])));
        table.Each("-negate", 0, static (image, _) => ColorOperations.Negate(image, onlyGray: false));
        table.Each("+negate", 0, static (image, _) => ColorOperations.Negate(image, onlyGray: true));
        table.Each("-modulate", 1, static (image, args) => ColorOperations.Modulate(image, args[0]));
        table.Each("-grayscale", 1, static (image, args) => ColorOperations.Grayscale(image,
            args[0].Equals("Mean", StringComparison.OrdinalIgnoreCase) ? PixelIntensity.Average : OptionParser.Enum<PixelIntensity>(args[0])));
        table.Each("+grayscale", 1, static (image, args) => ColorOperations.Grayscale(image,
            args[0].Equals("Mean", StringComparison.OrdinalIgnoreCase) ? PixelIntensity.Average : OptionParser.Enum<PixelIntensity>(args[0])));
        table.Each("-color-matrix", 1, static (image, args) => ColorOperations.ColorMatrix(image, args[0]));
        table.Each("-recolor", 1, static (image, args) => ColorOperations.ColorMatrix(image, args[0]));
    }

    private static void Combine(PipelineContext context, Colorspace? colorspace)
    {
        if (context.Images.Count == 0) return;
        Image first = context.Images[0];
        context.ReplaceImages([ColorOperations.Combine(context.Images,
            colorspace ?? (first.ChannelsWithMasks < context.Images.Count ? Colorspace.sRGB : first.Colorspace))]);
    }
}

/// <summary>Colour operators from channel.c, enhance.c and visual-effects.c that work on whole pixels.</summary>
public static class ColorOperations
{
    /// <summary>SeparateImages(): one gray image per selected channel, or a single black one when none is selected.</summary>
    public static List<Image> Separate(Image image)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        List<Image> images = [];
        for (int c = 0; c < image.Channels; c++)
            if (update[c]) images.Add(ExtractChannel(image, c));
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            images.Add(ExtractChannel(image, 0, m));
        }
        if (images.Count == 0) images.Add(ExtractChannel(image, -1));
        return images;
    }

    private static Image ExtractChannel(Image image, int channel, int meta = -1)
    {
        Image gray = image.CloneEmpty(image.Width, image.Height, Colorspace.Gray, hasAlpha: false, clear: channel < 0);
        gray.Attributes.ChannelMask = ChannelMask.Default;
        if (image.Colorspace != Colorspace.Gray)
        {
            gray.Attributes.Describe(Colorspace.Gray);
            gray.Attributes.Gamma = image.Attributes.Gamma;
        }
        gray.Attributes.Type = ImageType.Grayscale;
        if (channel < 0) return gray;
        int n = image.Channels;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = gray.MutableRow(y);
                switch (n)
                {
                    case 1: s.CopyTo(d); break;
                    case 2: Pick<GrayAlphaLayout>(ref s, ref d, channel); break;
                    case 3: Pick<RgbLayout>(ref s, ref d, channel); break;
                    case 4: Pick<RgbAlphaLayout>(ref s, ref d, channel); break;
                }
                if (n == 1) continue;
                for (int x = 0, i = channel; x < d.Length && i < s.Length; x++, i += n) d[x] = s[i];
            }
        });
        if (meta >= 0) image.MetaPixels(meta).CopyTo(gray.MutablePixels);
        if (image.Masks is not null)
        {
            // Written over the first channel, which is what remains of the clone when it becomes gray.
            Image first = image.Clone();
            first.RemoveAlphaChannel();
            first.SetMetaChannels(0);
            ColorspaceTransform.Assign(first, Colorspace.Gray);
            gray.DropMasks();
            first.ReplacePixels(gray);
            first.LoseMaskSamples();
            first.Attributes = gray.Attributes;
            return first;
        }
        return gray;
    }

    private static void Pick<TLayout>(ref ReadOnlySpan<float> s, ref Span<float> d, int channel) where TLayout : struct, IPixelLayout
    {
        int step = PixelLanes.Count<TLayout>() * PixelLanes.Pixels;
        while (s.Length >= step && d.Length >= PixelLanes.Pixels)
        {
            PixelLanes.Load<TLayout>(s, out var c0, out var c1, out var c2, out var c3, out _);
            (channel switch { 0 => c0, 1 => c1, 2 => c2, _ => c3 }).CopyTo(d);
            s = s[step..];
            d = d[PixelLanes.Pixels..];
        }
    }

    /// <summary>CombineImages(): the intensity of each image becomes one channel.</summary>
    public static Image Combine(IReadOnlyList<Image> images, Colorspace colorspace)
    {
        Image first = images[0];
        if (colorspace == Colorspace.Undefined)
            colorspace = Math.Abs(first.Attributes.Gamma - 1.0) <= Quantum.Epsilon ? Colorspace.RGB : Colorspace.sRGB;
        int colors = Image.ColorChannelCount(colorspace);
        Image result = first.Clone();
        result.Attributes.StorageClass = StorageClass.Direct;
        ColorspaceTransform.Assign(result, colorspace);
        if (images.Count > colors) result.AddAlpha(0f);
        if (images.Count > colors + 1) result.SetMetaChannels(images.Count - colors - 1);
        int n = result.Channels, used = Math.Min(n, images.Count), meta = Math.Min(images.Count - used, result.MetaChannels), width = result.Width;
        _ = result.MutablePixels;
        RowParallel.ForRange(result.Height, (long)result.Stride * 4, (from, to) =>
        {
            float[] buffer = System.Buffers.ArrayPool<float>.Shared.Rent(images.Max(static i => i.Width) + PixelLanes.Pixels);
            for (int y = from; y < to; y++)
            {
                Span<float> q = result.MutableRow(y);
                for (int c = 0; c < used; c++)
                {
                    Image source = images[c];
                    int count = Math.Min(width, source.Width);
                    Intensity.Row(source, source.Row(Math.Min(y, source.Height - 1)), buffer);
                    ReadOnlySpan<float> values = buffer.AsSpan(0, count);
                    for (int x = 0, i = c; x < values.Length && i < q.Length; x++, i += n) q[i] = values[x];
                }
                for (int m = 0; m < meta; m++)
                {
                    Image source = images[used + m];
                    Intensity.Row(source, source.Row(Math.Min(y, source.Height - 1)), buffer);
                    buffer.AsSpan(0, Math.Min(width, source.Width)).CopyTo(result.MutableMetaRow(m, y));
                }
            }
            System.Buffers.ArrayPool<float>.Shared.Return(buffer);
        });
        return result;
    }

    /// <summary>NegateImage(). With <paramref name="onlyGray"/> only pixels whose components are equal change.</summary>
    public static void Negate(Image image, bool onlyGray)
    {
        // The alpha values of a colormap are forgotten.
        if (!Colormaps.Apply(image, Run, Run, syncs: false, keepsAlpha: true)) Run(image);

        void Run(Image image) => NegatePixels(image, onlyGray);
    }

    private static void NegatePixels(Image image, bool onlyGray)
    {
        if (!onlyGray || image.IsGray)
        {
            PointMap.Apply(image, default(NegateSample));
            return;
        }
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        if (image.MetaChannels > 0)
            MetaPlanes.UpdateRows(image, (_, y, row) =>
            {
                ReadOnlySpan<float> s = image.Row(y);
                for (int x = 0, i = 0; x < row.Length; x++, i += image.Channels)
                    if (Math.Abs((double)s[i] - s[i + 1]) < Quantum.Epsilon && Math.Abs((double)s[i + 1] - s[i + 2]) < Quantum.Epsilon) row[x] = Quantum.Range - row[x];
            });
        PixelMap.Apply(image, new NegateGrayKernel(new(update, image)), 2);
    }

    /// <summary>GrayscaleImage().</summary>
    public static void Grayscale(Image image, PixelIntensity method)
    {
        Colormaps.Resolve(image);
        bool luminance = method is PixelIntensity.Rec601Luminance or PixelIntensity.Rec709Luminance;
        bool luma = method is PixelIntensity.Rec601Luma or PixelIntensity.Rec709Luma or PixelIntensity.Undefined;
        GrayscaleKernel kernel = new(method, luma && image.Colorspace == Colorspace.RGB, luminance && image.Colorspace == Colorspace.sRGB);
        Colorspace target = luminance ? Colorspace.LinearGray : Colorspace.Gray;
        if (image.IsGray) PixelMap.Apply(image, kernel, 3);
        else
        {
            Image result = image.CloneEmpty(image.Width, image.Height, target);
            PixelMap.Apply(image, result, kernel, 3);
            // The gray values are written over red, which becomes the gray channel.
            if (image.IsMasked) ColorspaceTransform.Assign(image, target);
            image.ReplacePixels(result);
        }
        ColorspaceTransform.Assign(image, target);
        image.Attributes.Type = ImageType.Grayscale;
        image.Attributes.Gamma = luminance ? 1.0 : 1.0 / 2.2;
        image.Attributes.Intensity = method;
        image.Attributes.Type = ImageType.Grayscale;
    }

    /// <summary>ColorMatrixImage(): up to 6x6, rows and columns R G B K A and a constant.</summary>
    public static void ColorMatrix(Image image, string text)
    {
        double[] matrix = ParseMatrix(text, out int height);
        PixelMap.Apply(image, new ColorMatrixKernel(matrix, height, image), 4);
    }

    private static double[] ParseMatrix(string text, out int height)
    {
        int end = text.IndexOf(';');
        if (end >= 0) text = text[..end];
        int colon = text.IndexOf(':');
        double[] values = OptionParser.Numbers(text[(colon + 1)..].Replace('\'', ' '));
        int width;
        if (colon >= 0)
        {
            GeometryFlags f = Geometry.Parse(text[..colon], out GeometryInfo g);
            if ((f & GeometryFlags.Width) == 0) g.Rho = g.Sigma;
            if (g.Rho < 1.0) g.Rho = 1.0;
            if (g.Sigma < 1.0) g.Sigma = g.Rho;
            if (g.Rho > 1024 || g.Sigma > 1024) throw new MagickException($"invalid color matrix '{text}'");
            (width, height) = ((int)g.Rho, (int)g.Sigma);
        }
        else width = height = (int)Math.Sqrt(values.Length + 1.0);
        if (values.Length != width * height) throw new MagickException($"invalid color matrix '{text}'");
        double[] matrix = new double[36];
        for (int i = 0; i < 6; i++) matrix[i * 7] = 1.0;
        for (int v = 0; v < Math.Min(height, 6); v++)
            for (int u = 0; u < Math.Min(width, 6); u++) matrix[v * 6 + u] = values[v * width + u];
        return matrix;
    }

    /// <summary>ModulateImage(): brightness[,saturation[,hue]] in percent, in the space of -define modulate:colorspace.</summary>
    public static void Modulate(Image image, string text)
    {
        if (!AlphaChannel.IsSrgbCompatible(image.Colorspace)) ColorspaceTransform.Assign(image, Colorspace.sRGB);
        GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
        double brightness = (f & GeometryFlags.Rho) != 0 ? g.Rho : 100.0;
        double saturation = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : 100.0;
        double hue = (f & GeometryFlags.Xi) != 0 ? g.Xi : 100.0;
        Colorspace space = Colorspace.HSL;
        if (image.Attributes.Artifacts.TryGetValue("modulate:colorspace", out string? name)) OptionParser.TryEnum(name, out space);
        ColorspaceParameters p = ColorspaceParameters.For(image);
        double shift = (hue - 100.0) % 200.0 / 200.0;
        (double, double, double) cylinder = (0.01 * saturation, 0.01 * brightness, shift);
        if (!Colormaps.Apply(image, Run, Run, syncs: false)) Run(image);

        void Run(Image image) => ModulatePixels(image, space, p, cylinder);
    }

    private static void ModulatePixels(Image image, Colorspace space, ColorspaceParameters p, (double, double, double) cylinder)
    {
        bool gray = image.IsGray;
        switch (space)
        {
            case Colorspace.HCL: PixelMap.Apply(image, new ModulateKernel<Hcl>(p, cylinder, false, gray), 8); break;
            case Colorspace.HCLp: PixelMap.Apply(image, new ModulateKernel<Hclp>(p, cylinder, false, gray), 8); break;
            case Colorspace.HSB: PixelMap.Apply(image, new ModulateKernel<Hsb>(p, cylinder, false, gray), 8); break;
            case Colorspace.HSI: PixelMap.Apply(image, new ModulateKernel<Hsi>(p, cylinder, false, gray), 14); break;
            case Colorspace.HSV: PixelMap.Apply(image, new ModulateKernel<Hsv>(p, cylinder, false, gray), 8); break;
            case Colorspace.HWB: PixelMap.Apply(image, new ModulateKernel<Hwb>(p, cylinder, false, gray), 8); break;
            case Colorspace.LCH or Colorspace.LCHab: PixelMap.Apply(image, new ModulateKernel<LchAb>(p, cylinder, true, gray), 28); break;
            case Colorspace.LCHuv: PixelMap.Apply(image, new ModulateKernel<LchUv>(p, cylinder, true, gray), 28); break;
            default: PixelMap.Apply(image, new ModulateKernel<Hsl>(p, cylinder, false, gray), 8); break;
        }
    }

    private readonly struct NegateSample : IPointOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<float> Invoke(Vector512<float> sample) => Vector512.Create(Quantum.Range) - sample;
    }

    private readonly struct NegateGrayKernel(LaneMask mask) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V range = Vector512.Create(65535.0);
            V gray = ColorFormulas.NearZero(r - g) & ColorFormulas.NearZero(g - b);
            r = Select(gray & mask.Red, range - r, r);
            g = Select(gray & mask.Green, range - g, g);
            b = Select(gray & mask.Blue, range - b, b);
            k = Select(gray & mask.Black, range - k, k);
            a = Select(gray & mask.Alpha, range - a, a);
        }
    }

    private readonly struct GrayscaleKernel(PixelIntensity method, bool encode, bool decode) : IPixelKernel
    {
        public static bool UsesAlpha => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            // Unlike GetPixelIntensity, MS is not scaled back to the quantum range.
            r = g = b = method == PixelIntensity.MS ? Fma(b, b, Fma(g, g, r * r)) / 3.0
                : Intensity.Compute(method, encode, decode, r, g, b);
        }
    }

    private readonly struct ColorMatrixKernel(double[] m, int height, Image image) : IPixelKernel
    {
        private readonly bool _black = image.ColorChannels == 4, _alpha = image.HasAlpha, _gray = image.IsGray;

        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private V RowSum(int row, V r, V g, V b, V k, V a)
        {
            ReadOnlySpan<double> c = m.AsSpan(row * 6, 6);
            V sum = Dot(r, g, b, c[0], c[1], c[2]) + Vector512.Create(65535.0 * c[5]);
            if (_black) sum = Fma(k, c[3], sum);
            if (_alpha) sum = Fma(a, c[4], sum);
            return sum;
        }

        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            V x = RowSum(0, r, g, b, k, a);
            V y = height > 1 ? RowSum(1, r, g, b, k, a) : g;
            V z = height > 2 ? RowSum(2, r, g, b, k, a) : b;
            V w = height > 3 ? RowSum(3, r, g, b, k, a) : k;
            if (height > 4) a = RowSum(4, r, g, b, k, a);
            // On gray images all three results land on the one channel; blue is stored last.
            (r, g, b, k) = (_gray ? z : x, y, z, w);
        }
    }

    private readonly struct ModulateKernel<T>(ColorspaceParameters p, (double Chroma, double Luma, double Hue) amount, bool hueLast, bool gray)
        : IPixelKernel where T : struct, IColorspace
    {
        public static bool UsesAlpha => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            T.FromRgb(p, ref r, ref g, ref b);
            g *= amount.Chroma;
            if (hueLast)
            {
                r *= amount.Luma;
                b += Vector512.Create(amount.Hue);
            }
            else
            {
                r += Vector512.Create(amount.Hue);
                b *= amount.Luma;
            }
            T.ToRgb(p, ref r, ref g, ref b);
            if (gray) r = b;
        }
    }
}
