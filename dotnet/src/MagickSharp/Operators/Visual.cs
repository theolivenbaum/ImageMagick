using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public enum NoiseType { Undefined, Uniform, Gaussian, Multiplicative, Impulse, Laplacian, Poisson, Random }

internal static partial class BuiltinOperators
{
    static partial void RegisterVisual(OperatorTable table)
    {
        table.Each("-blue-shift", 1, static (image, a) => Visual.BlueShift(image, Angle(a[0])));
        table.Each("-charcoal", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Visual.Charcoal(image, g.Rho, g.Sigma);
        });
        table.Each("-colorize", 1, static (image, a) => Visual.Colorize(image, a[0], a.Settings.Fill ?? new PixelColor(0, 0, 0)));
        table.Each("-tint", 1, static (image, a) => Visual.Tint(image, a[0], a.Settings.Fill ?? new PixelColor(0, 0, 0)));
        table.Each("-sepia-tone", 1, static (image, a) =>
            Visual.SepiaTone(image, OptionParser.NumberOrPercent(a[0], Quantum.Range + 1.0)));
        table.Each("-solarize", 1, static (image, a) =>
            Visual.Solarize(image, OptionParser.NumberOrPercent(a[0], Quantum.Range + 1.0)));
        table.Each("-shadow", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            Visual.Shadow(image, g.Rho, g.Sigma, (int)Math.Ceiling(((f & GeometryFlags.Xi) != 0 ? g.Xi : 4.0) - 0.5),
                (int)Math.Ceiling(((f & GeometryFlags.Psi) != 0 ? g.Psi : 4.0) - 0.5));
        });
        table.Each("-swirl", 1, static (image, a) => Warp.Swirl(image, Angle(a[0])));
        table.Each("-implode", 1, static (image, a) => Warp.Implode(image, Angle(a[0])));
        table.Each("-wave", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Warp.Wave(image, g.Rho, g.Sigma);
        });
        table.Each("-wavelet-denoise", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho, out GeometryInfo g);
            double scale = (f & GeometryFlags.Percent) != 0 ? Quantum.Range / 100.0 : 1.0;
            WaveletDenoise.Apply(image, g.Rho * scale, (f & GeometryFlags.Sigma) != 0 ? g.Sigma * scale : 0.0);
        });
        table.Each("+noise", 1, static (image, a) =>
        {
            double attenuate = a.Settings.Option("attenuate") is { } v ? OptionParser.Number(v) : 1.0;
            Visual.AddNoise(image, OptionParser.Enum<NoiseType>(a[0]), attenuate, a.Settings);
        });
    }
}

/// <summary>Per-pixel effects of MagickCore/visual-effects.c.</summary>
public static class Visual
{
    /// <summary>BlueShiftImage(): the colours of a moonlit scene. Alpha and the channel mask play no part.</summary>
    public static void BlueShift(Image image, double factor)
    {
        int ch = image.Channels;
        bool gray = image.IsGray;
        RowParallel.For(image.Height, image.Stride * 2, y =>
        {
            for (Span<float> row = image.MutableRow(y); row.Length >= ch; row = row[ch..])
            {
                if (gray)
                {
                    row[0] = Quantum.FromDouble(0.5 * (0.5 * (row[0] + factor * row[0]) + factor * row[0]));
                    continue;
                }
                float r = row[0], g = row[1], b = row[2];
                double low = 0.5 * factor * Math.Min(Math.Min(r, g), b), high = 0.5 * factor * Math.Max(Math.Max(r, g), b);
                double shift = 0.5 * low + high;
                row[0] = Quantum.FromDouble(0.25 * r + shift);
                row[1] = Quantum.FromDouble(0.25 * g + shift);
                row[2] = Quantum.FromDouble(0.25 * b + shift);
            }
        });
    }

    public static void Charcoal(Image image, double radius, double sigma)
    {
        Effect.Edge(image, radius);
        image.RemoveAlphaChannel();
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        MapSamples(image, update, static v => Quantum.ClampPixel(v));
        Effect.Blur(image, radius, sigma, precise: true);
        FilterTone.Normalize(image);
        update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        MapSamples(image, update, static v => Quantum.Range - v);
        Grayscale(image);
    }

    private static void MapSamples(Image image, bool[] update, Func<float, float> map)
    {
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> row = image.MutableRow(y);
            for (int i = 0, c = 0; i < row.Length; i++)
            {
                if (update[c]) row[i] = map(row[i]);
                if (++c == update.Length) c = 0;
            }
        });
    }

    /// <summary>GrayscaleImage() with the image's own intensity method.</summary>
    private static void Grayscale(Image image)
    {
        PixelIntensity method = image.Attributes.Intensity;
        bool linear = method is PixelIntensity.Rec601Luminance or PixelIntensity.Rec709Luminance;
        Image gray = image.CloneEmpty(image.Width, image.Height, linear ? Colorspace.LinearGray : Colorspace.Gray);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            double[] line = ArrayPool<double>.Shared.Rent(image.Width);
            int ch = image.Channels, step = gray.Channels;
            for (int y = from; y < to; y++)
            {
                FilterIntensity.Row(image, y, line);
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = gray.MutableRow(y);
                // MSPixelIntensityMethod is not normalised here, unlike in GetPixelIntensity().
                double scale = method == PixelIntensity.MS ? Quantum.Range : 1.0;
                for (int x = 0; x < image.Width; x++)
                {
                    d[x * step] = Quantum.FromDouble(scale * line[x]);
                    if (step == 2) d[x * step + 1] = s[x * ch + ch - 1];
                }
            }
            ArrayPool<double>.Shared.Return(line);
        });
        image.ReplacePixels(gray);
    }

    /// <summary>ColorizeImage(): blends with a colour by a percentage per channel, "r[,g[,b[,a]]]".</summary>
    public static void Colorize(Image image, string blend, in PixelColor color)
    {
        GeometryFlags flags = Geometry.Parse(blend, out GeometryInfo g);
        if (image.IsGray && !color.IsGray) FilterTone.ToRgb(image);
        if (color.HasAlpha) image.AddAlpha();
        bool cmyk = image.ColorChannels == 4;
        int ch = image.Channels, cc = image.ColorChannels;
        double red = g.Rho, green = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho,
            blue = (flags & GeometryFlags.Xi) != 0 ? g.Xi : g.Rho, black = g.Rho, alpha = 0.0;
        if (cmyk)
        {
            if ((flags & GeometryFlags.Psi) != 0) black = alpha = g.Psi;
            if ((flags & GeometryFlags.Chi) != 0) alpha = g.Chi;
        }
        // The original looks channels up by position, so alpha is reached only behind the black channel.
        double[] percent = cc == 1 ? [red, green] : [red, green, blue, black, alpha];
        double[] target = [color.Red, color.Green, color.Blue, color.Black, color.Alpha];
        int count = cmyk ? ch : Math.Min(ch, cc == 1 ? 2 : 3);
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        RowParallel.For(image.Height, image.Stride * 2, y =>
        {
            for (Span<float> row = image.MutableRow(y); row.Length >= ch; row = row[ch..])
            {
                for (int c = 0; c < count; c++)
                {
                    // Likewise position 1 of a gray image with alpha is "green", an alias of its only colour channel.
                    int o = cc == 1 ? 0 : c;
                    if (update[o]) row[o] = Quantum.FromDouble((row[c] * (100.0 - percent[c]) + target[c] * percent[c]) / 100.0);
                }
            }
        });
    }

    /// <summary>TintImage(): adds a colour, most strongly to the midtones.</summary>
    public static void Tint(Image image, string blend, in PixelColor color)
    {
        GeometryFlags flags = Geometry.Parse(blend, out GeometryInfo g);
        if (image.IsGray && !color.IsGray) FilterTone.ToRgb(image);
        double intensity = FilterIntensity.Pixel(color.Red, color.Green, color.Blue, Colorspace.sRGB, PixelIntensity.Undefined);
        double red = g.Rho, green = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho,
            blue = (flags & GeometryFlags.Xi) != 0 ? g.Xi : g.Rho, black = (flags & GeometryFlags.Psi) != 0 ? g.Psi : g.Rho;
        double[] vector = [red * color.Red / 100.0 - intensity, green * color.Green / 100.0 - intensity,
            blue * color.Blue / 100.0 - intensity, black * color.Black / 100.0 - intensity];
        // In a gray image the blue result is written last.
        if (image.IsGray) vector[0] = vector[2];
        int ch = image.Channels, cc = image.ColorChannels;
        RowParallel.For(image.Height, image.Stride * 2, y =>
        {
            for (Span<float> row = image.MutableRow(y); row.Length >= ch; row = row[ch..])
            {
                for (int c = 0; c < cc; c++)
                {
                    double weight = Quantum.Scale * row[c] - 0.5;
                    row[c] = Quantum.FromDouble(row[c] + vector[c] * (1.0 - 4.0 * (weight * weight)));
                }
            }
        });
    }

    public static void SepiaTone(Image image, double threshold)
    {
        int ch = image.Channels;
        bool gray = image.IsGray;
        RowParallel.ForRange(image.Height, image.Stride * 2, (from, to) =>
        {
            double[] line = ArrayPool<double>.Shared.Rent(image.Width);
            float floor = Quantum.FromDouble(threshold / 7.0);
            for (int y = from; y < to; y++)
            {
                FilterIntensity.Row(image, y, line);
                Span<float> row = image.MutableRow(y);
                for (int x = 0; row.Length >= ch; row = row[ch..], x++)
                {
                    double v = line[x];
                    float r = Quantum.FromDouble(v > threshold ? Quantum.Range : v + Quantum.Range - threshold);
                    float g = Quantum.FromDouble(v > 7.0 * threshold / 6.0 ? Quantum.Range
                        : v + Quantum.Range - 7.0 * threshold / 6.0);
                    float b = Quantum.FromDouble(v < threshold / 6.0 ? 0.0 : v - threshold / 6.0);
                    if (g < threshold / 7.0) g = floor;
                    if (b < threshold / 7.0) b = floor;
                    if (gray) { row[0] = b; continue; }
                    (row[0], row[1], row[2]) = (r, g, b);
                }
            }
            ArrayPool<double>.Shared.Return(line);
        });
        FilterTone.Normalize(image);
        FilterTone.Contrast(image, sharpen: true);
    }

    /// <summary>SolarizeImage(): negates samples above the threshold.</summary>
    public static void Solarize(Image image, double threshold)
    {
        FilterTone.ToRgbIfGray(image);
        int ch = image.Channels;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        // The largest float not above the threshold gives the same comparison in single precision.
        float limit = (float)threshold;
        if (limit > threshold) limit = MathF.BitDecrement(limit);
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> row = image.MutableRow(y);
            if (all)
            {
                Vector512<float> range = Vector512.Create(Quantum.Range), t = Vector512.Create(limit);
                for (; row.Length >= 16; row = row[16..])
                {
                    Vector512<float> v = Vector512.Create<float>(row);
                    Vector512.ConditionalSelect(Vector512.GreaterThan(v, t), range - v, v).CopyTo(row);
                }
                foreach (ref float v in row) if (v > limit) v = Quantum.Range - v;
                return;
            }
            for (int i = 0, c = 0; i < row.Length; i++)
            {
                if (update[c] && row[i] > limit) row[i] = Quantum.Range - row[i];
                if (++c == ch) c = 0;
            }
        });
    }

    /// <summary>ShadowImage(): the background colour through a blurred copy of the alpha channel, on an enlarged canvas.</summary>
    public static void Shadow(Image image, double alpha, double sigma, int offsetX, int offsetY)
    {
        double size = 2.0 * sigma + 0.5;
        if (!(size < int.MaxValue / 4)) throw new MagickException("shadow sigma too large");
        int border = (int)Math.Max(size, 0), width = checked(image.Width + 2 * border), height = checked(image.Height + 2 * border);
        Colorspace colorspace = image.IsGray ? Colorspace.sRGB : image.Colorspace;
        // Only alpha varies, so it alone is blurred.
        using Image mask = image.CloneEmpty(width, height, Colorspace.Gray, hasAlpha: false, clear: true);
        mask.Attributes.ChannelMask = ChannelMask.All;
        mask.Attributes.VirtualPixel = VirtualPixelMethod.Edge;
        int ch = image.Channels, a = image.AlphaIndex;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = mask.MutableRow(y + border).Slice(border, image.Width);
            for (int x = 0; x < d.Length; x++) d[x] = (float)((a < 0 ? Quantum.Opaque : s[x * ch + a]) * alpha / 100.0);
        });
        Effect.Blur(mask, 0.0, sigma);
        Image shadow = image.CloneEmpty(width, height, colorspace, hasAlpha: true);
        int step = shadow.Channels;
        float[] color = new float[step];
        shadow.SetPixel(color, image.Attributes.Background);
        RowParallel.For(height, shadow.Stride, y =>
        {
            ReadOnlySpan<float> s = mask.Row(y);
            Span<float> d = shadow.MutableRow(y);
            for (int x = 0; x < s.Length && d.Length >= step; x++, d = d[step..])
            {
                color.CopyTo(d);
                d[step - 1] = s[x];
            }
        });
        Rect page = image.Attributes.Page;
        image.ReplacePixels(shadow);
        image.Attributes.Page = new Rect(page.X + offsetX - border, page.Y + offsetY - border,
            (page.Width == 0 ? width : page.Width + 2 * border) + offsetX - border,
            (page.Height == 0 ? height : page.Height + 2 * border) + offsetY - border);
    }

    /// <summary>
    /// AddNoiseImage(). With -seed the image is processed in order from one generator, which is what the original does on
    /// one thread; without it, rows are free to run in parallel.
    /// </summary>
    internal static void AddNoise(Image image, NoiseType type, double attenuate, MagickSettings settings)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        if (settings.Option("seed") is not null) Rows(0, image.Height);
        else RowParallel.ForRange(image.Height, image.Stride * 16L, Rows);

        void Rows(int from, int to)
        {
            FilterRandom random = FilterRandom.FromSettings(settings);
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int i = 0, c = 0; i < row.Length; i++)
                {
                    if (update[c]) row[i] = Quantum.FromDouble(Noise(random, row[i], type, attenuate));
                    if (++c == update.Length) c = 0;
                }
            }
        }
    }

    /// <summary>GenerateDifferentialNoise() of gem.c.</summary>
    private static double Noise(FilterRandom random, double pixel, NoiseType type, double attenuate)
    {
        const double range = Quantum.Range;
        double alpha = random.Next(), beta;
        switch (type)
        {
            case NoiseType.Gaussian:
            {
                if (alpha <= Quantum.Epsilon) alpha = 1.0;
                beta = random.Next();
                double gamma = Math.Sqrt(-2.0 * Math.Log(alpha));
                double sigma = gamma * Math.Cos(2.0 * Math.PI * beta), tau = gamma * Math.Sin(2.0 * Math.PI * beta);
                return pixel + Math.Sqrt(Math.Max(pixel, 0.0)) * (attenuate * 0.015625) * sigma + range * (attenuate * 0.078125) * tau;
            }
            case NoiseType.Impulse:
            {
                double half = attenuate * 0.1 / 2.0;
                return alpha < half ? 0.0 : alpha >= 1.0 - half ? range : pixel;
            }
            case NoiseType.Laplacian:
            {
                double scale = range * (attenuate * 0.0390625);
                if (alpha <= 0.5) return alpha <= Quantum.Epsilon ? pixel - range : pixel + scale * Math.Log(2.0 * alpha) + 0.5;
                beta = 1.0 - alpha;
                return beta <= 0.5 * Quantum.Epsilon ? pixel + range : pixel - scale * Math.Log(2.0 * beta) + 0.5;
            }
            case NoiseType.Multiplicative:
            {
                double sigma = alpha > Quantum.Epsilon ? Math.Sqrt(-2.0 * Math.Log(alpha)) : 1.0;
                beta = random.Next();
                return pixel + pixel * (attenuate * 0.5) * sigma * Math.Cos(2.0 * Math.PI * beta) / 2.0;
            }
            case NoiseType.Poisson:
            {
                double sigma = attenuate * 12.5;
                if (sigma <= Quantum.Epsilon) return pixel;
                double poisson = Math.Exp(-sigma * Quantum.Scale * pixel);
                long i = 0;
                for (; alpha > poisson; i++) alpha *= random.Next();
                return range * i * Quantum.SafeReciprocal(sigma);
            }
            case NoiseType.Random: return range * attenuate * alpha;
            default: return pixel + range * (attenuate * 0.015625) * (alpha - 0.5);
        }
    }
}
