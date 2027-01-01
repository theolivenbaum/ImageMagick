using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public enum NoiseType { Undefined, Uniform, Gaussian, Multiplicative, Impulse, Laplacian, Poisson, Random }

internal static partial class BuiltinOperators
{
    static partial void RegisterVisual(OperatorTable table)
    {
        RegisterFx(table);
        RegisterFourier(table);
        RegisterVision(table);
        table.Each("-blue-shift", 1, static (image, a) => Visual.BlueShift(image, Angle(a[0])));
        // The argument is not looked at.
        table.Each("+blue-shift", 1, static (image, _) => Visual.BlueShift(image, 1.5));
        table.Each("-charcoal", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Visual.Charcoal(image, g.Rho, g.Sigma);
        });
        table.Each("-colorize", 1, static (image, a) => Visual.Colorize(image, a[0], a.Settings.Fill ?? DefaultFill));
        table.Each("-tint", 1, static (image, a) => Visual.Tint(image, a[0], a.Settings.Fill ?? new PixelColor(0, 0, 0)));
        table.Each("+tint", 1, static (image, a) => Visual.Tint(image, a[0], a.Settings.Fill ?? new PixelColor(0, 0, 0)));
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
        table.Each("-sketch", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Visual.Sketch(image, g.Rho, g.Sigma, g.Xi, a.Settings);
        });
        table.Each("-polaroid", 1, static (image, a) => Polaroid(image, a, Angle(a[0])));
        table.Each("+polaroid", 0, static (image, a) => Polaroid(image, a, 22.5 * (FilterRandom.FromSettings(a.Settings).Next() - 0.5)));
        table.Each("-swirl", 1, static (image, a) => Warp.Swirl(image, Angle(a[0])));
        table.Each("-implode", 1, static (image, a) => Warp.Implode(image, Angle(a[0])));
        table.Each("-wave", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out _);
            Warp.Wave(image, g.Rho, g.Sigma);
        });
        table.Each("-vignette", 1, static (image, a) =>
        {
            GeometryInfo g = RadiusSigma(a[0], out GeometryFlags f);
            bool percent = (f & GeometryFlags.Percent) != 0;
            double x = (f & GeometryFlags.Xi) == 0 ? 0.1 * image.Width : percent ? g.Xi * image.Width / 100.0 : g.Xi;
            double y = (f & GeometryFlags.Psi) == 0 ? 0.1 * image.Height : percent ? g.Psi * image.Height / 100.0 : g.Psi;
            TwoImageEffects.Vignette(image, g.Rho, g.Sigma, (int)Math.Ceiling(x - 0.5), (int)Math.Ceiling(y - 0.5));
        });
        table.List("-morph", 1, static (context, a) =>
        {
            if (Geometry.Parse(a[0], out _) == 0) throw new MagickException($"invalid argument for option -morph '{a[0]}'");
            if (context.Images.Count == 0) return;
            context.ReplaceImages(TwoImageEffects.Morph(context.Images, (int)Math.Clamp(OptionParser.Number(a[0]), 0.0, 1e6)));
        });
        table.Each("-random-threshold", 1, static (image, a) =>
        {
            GeometryFlags f = RequireFlags(a[0], GeometryFlags.Rho | GeometryFlags.Sigma, out GeometryInfo g);
            if ((f & GeometryFlags.Sigma) == 0) g.Sigma = g.Rho;
            double scale = (f & GeometryFlags.Percent) != 0 ? 0.01 * Quantum.Range : 1.0;
            Visual.RandomThreshold(image, scale * g.Rho, scale * g.Sigma, a.Settings);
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

    private static void Polaroid(Image image, OperatorArguments a, double angle)
        => Visual.Polaroid(image, CreateDrawInfo(a.Settings), image.Attributes.Properties.GetValueOrDefault("caption"), angle);
}

/// <summary>Per-pixel effects of MagickCore/visual-effects.c.</summary>
public static partial class Visual
{
    /// <summary>BlueShiftImage(): the colours of a moonlit scene. Alpha and the channel mask play no part.</summary>
    public static void BlueShift(Image image, double factor)
    {
        int ch = image.Channels;
        bool gray = image.IsGray;
        if (image.Masks is { Active: true } masks)
        {
            BlueShiftMasked(image, masks, factor);
            return;
        }
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> row = image.MutableRow(y);
            if (!gray)
            {
                // The fourth lane, alpha or black or the next pixel's red, is written back as it was.
                Vector128<float> low = Vector128.Create((float)(0.25 * factor)), high = Vector128.Create((float)(0.5 * factor)),
                    quarter = Vector128.Create(0.25f), color = Vector128.Create(-1, -1, -1, 0).AsSingle();
                // Each load happens before the store it overlaps, which the CPU could not forward from.
                Vector128<float> next = row.Length > ch ? Vector128.Create<float>(row) : default;
                for (; row.Length > ch; row = row[ch..])
                {
                    Vector128<float> v = next, g = Vector128.Shuffle(v, Vector128.Create(1, 2, 0, 3)),
                        b = Vector128.Shuffle(v, Vector128.Create(2, 0, 1, 3));
                    Vector128<float> r = quarter * v + low * Vector128.MinNative(Vector128.MinNative(v, g), b)
                        + high * Vector128.MaxNative(Vector128.MaxNative(v, g), b);
                    if (row.Length > 2 * ch) next = Vector128.Create<float>(row[ch..]);
                    Vector128.ConditionalSelect(color, r, v).CopyTo(row);
                }
            }
            for (; row.Length >= ch; row = row[ch..])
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

    /// <summary>
    /// With a mask the rows pass through a buffer of which only the colours are written. The rest is what the row before left
    /// there, so that the original's alpha and black depend on how rows are given to threads; this is what one thread does.
    /// </summary>
    private static void BlueShiftMasked(Image image, PixelMasks masks, double factor)
    {
        int ch = image.Channels, green = image.IsGray ? 0 : 1, blue = image.IsGray ? 0 : 2;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        image.Synchronize();
        float[] buffer = new float[image.Stride];
        float[][] meta = [.. Enumerable.Range(0, image.MetaChannels).Select(_ => new float[image.Width])];
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> s = image.Row(y);
            for (int i = 0; i < s.Length; i += ch)
            {
                float r = s[i], g = s[i + green], b = s[i + blue];
                double shift = 0.25 * factor * Math.Min(Math.Min(r, g), b) + 0.5 * factor * Math.Max(Math.Max(r, g), b);
                buffer[i] = Quantum.FromDouble(0.25 * r + shift);
                buffer[i + green] = Quantum.FromDouble(0.25 * g + shift);
                buffer[i + blue] = Quantum.FromDouble(0.25 * b + shift);
            }
            for (int m = 0; m < meta.Length; m++)
            {
                if (image.UpdatesMeta(m)) masks.ApplyToMeta(image.MetaRow(m, y), meta[m], s, buffer, 0, y, ch, image.AlphaIndex);
                meta[m].CopyTo(image.MutableMetaRow(m, y));
            }
            masks.Apply(s, buffer, 0, y, ch, image.AlphaIndex, update);
            buffer.CopyTo(image.MutableRow(y));
        }
        image.Settle();
        image.Masks = masks.Unwritten();
    }

    public static void Charcoal(Image image, double radius, double sigma)
    {
        Effect.Edge(image, radius);
        image.RemoveAlphaChannel();
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        MapSamples(image, update, static v => Quantum.ClampPixel(v));
        Effect.Blur(image, radius, sigma, precise: true);
        HistogramOperations.Normalize(image);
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
        if (image.MetaChannels > 0) MetaPlanes.UpdateRows(image, (_, _, row) => { foreach (ref float v in row) v = map(v); });
        image.Synchronize();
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
        if (image.IsMasked) ColorspaceTransform.Assign(image, gray.Colorspace);
        image.ReplacePixels(gray);
        image.Attributes.Type = ImageType.Grayscale;
    }

    /// <summary>ColorizeImage(): blends with a colour by a percentage per channel, "r[,g[,b[,a]]]".</summary>
    public static void Colorize(Image image, string blend, in PixelColor color)
    {
        GeometryFlags flags = Geometry.Parse(blend, out GeometryInfo g);
        if (image.IsGray && !color.IsGray) ColorspaceTransform.Assign(image, Colorspace.sRGB);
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
        if (image.ChannelsWithMasks > ch)
        {
            ColorizeMasked(image, [red, green, blue, black, alpha], [color.Red, color.Green, color.Blue, color.Black, color.Alpha]);
            return;
        }
        int count = cmyk ? ch : Math.Min(ch, cc == 1 ? 2 : 3);
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        double[] factor = new double[ch], offset = new double[ch];
        Array.Fill(factor, 1.0);
        for (int c = 0; c < count; c++)
            if (update[c]) (factor[c], offset[c]) = ((100.0 - percent[c]) / 100.0, target[c] * percent[c] / 100.0);
        if (cc == 1 && ch == 2)
        {
            // Likewise position 1 of a gray image with alpha is "green", an alias of its only colour channel, so the blended
            // alpha ends up as the gray value.
            if (!update[0]) return;
            (double keep, double add) = ((100.0 - percent[1]) / 100.0, target[1] * percent[1] / 100.0);
            RowParallel.For(image.Height, image.Stride, y =>
            {
                for (Span<float> row = image.MutableRow(y); row.Length >= 2; row = row[2..])
                    row[0] = Quantum.FromDouble(row[1] * keep + add);
            });
            return;
        }
        float[] factors = FilterSimd.Pattern(factor), offsets = FilterSimd.Pattern(offset);
        RowParallel.For(image.Height, image.Stride, y => FilterSimd.Linear(image.MutableRow(y), factors, offsets));
    }

    /// <summary>
    /// The same for images with mask or meta channels: positions count these as well, so that one can become alpha or take part as
    /// green or blue.
    /// </summary>
    private static void ColorizeMasked(Image image, double[] percent, double[] target)
    {
        image.Synchronize();
        int ch = image.Channels, cc = image.ColorChannels;
        float[][] masks = image.Masks is { } m ? [.. new[] { m.Read, m.Write, m.Composite }.OfType<float[]>()] : [];
        int beyond = image.ChannelsWithMasks;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        // Where position i, taken as a channel number, is stored.
        int[] offsets = new int[Math.Min(beyond, 5)];
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = i switch { 4 => image.AlphaIndex, 3 => cc == 4 ? 3 : -1, _ => cc == 1 ? 0 : i };
            if (offsets[i] >= 0 && !update[offsets[i]]) offsets[i] = -1;
        }
        RowParallel.For(image.Height, image.Stride * 4L, y =>
        {
            Span<float> row = image.MutableRow(y);
            for (int x = 0; x < image.Width; x++)
            {
                Span<float> q = row.Slice(x * ch, ch);
                for (int i = 0; i < offsets.Length; i++)
                {
                    if (offsets[i] < 0) continue;
                    double v = i < ch ? q[i] : i - ch < masks.Length ? masks[i - ch][y * image.Width + x] : image.MetaRow(i - ch - masks.Length, y)[x];
                    q[offsets[i]] = Quantum.FromDouble((v * (100.0 - percent[i]) + target[i] * percent[i]) / 100.0);
                }
            }
        });
        image.Synchronize();
    }

    /// <summary>TintImage(): adds a colour, most strongly to the midtones.</summary>
    public static void Tint(Image image, string blend, in PixelColor color)
    {
        GeometryFlags flags = Geometry.Parse(blend, out GeometryInfo g);
        if (image.IsGray && !color.IsGray) ColorspaceTransform.Assign(image, Colorspace.sRGB);
        double intensity = FilterIntensity.Pixel(color.Red, color.Green, color.Blue, Colorspace.sRGB, PixelIntensity.Undefined);
        double red = g.Rho, green = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho,
            blue = (flags & GeometryFlags.Xi) != 0 ? g.Xi : g.Rho, black = (flags & GeometryFlags.Psi) != 0 ? g.Psi : g.Rho;
        double[] vector = [red * color.Red / 100.0 - intensity, green * color.Green / 100.0 - intensity,
            blue * color.Blue / 100.0 - intensity, black * color.Black / 100.0 - intensity, 0.0];
        // In a gray image the blue result is written last.
        if (image.IsGray) vector[0] = vector[2];
        if (image.HasAlpha) vector[image.AlphaIndex] = 0.0;
        float[] add = FilterSimd.Pattern(vector.AsSpan(0, image.Channels));
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> row = image.MutableRow(y);
            Vector512<float> scale = Vector512.Create((float)Quantum.Scale), half = Vector512.Create(0.5f),
                four = Vector512.Create(4f), one = Vector512<float>.One;
            int at = 0;
            for (; row.Length >= 16; row = row[16..])
            {
                Vector512<float> v = Vector512.Create<float>(row), weight = v * scale - half;
                (v + Vector512.Create(add.AsSpan(at)) * (one - four * weight * weight)).CopyTo(row);
                at = at + 16 == add.Length ? 0 : at + 16;
            }
            for (int i = 0; i < row.Length; i++)
            {
                float weight = row[i] * (float)Quantum.Scale - 0.5f;
                row[i] += add[at + i] * (1f - 4f * weight * weight);
            }
        });
        image.LoseMetaUnderMask();
        image.LoseMaskSamples();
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
        image.Synchronize();
        HistogramOperations.Normalize(image);
        Enhancement.Contrast(image, sharpen: true);
    }

    /// <summary>SolarizeImage(): negates samples above the threshold.</summary>
    public static void Solarize(Image image, double threshold)
    {
        if (image.IsGray) ColorspaceTransform.Assign(image, Colorspace.sRGB);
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
        if (image.MetaChannels > 0)
            MetaPlanes.UpdateRows(image, (_, _, row) => { foreach (ref float v in row) if (v > limit) v = Quantum.Range - v; });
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
        Image shadow = image.CloneEmpty(width, height, colorspace, hasAlpha: true);
        shadow.Attributes.AlphaTrait = AlphaTrait.Blend;
        Span<bool> update = stackalloc bool[5];
        shadow.GetUpdateFlags(update);
        // Without the alpha channel nothing of the image gets onto the transparent border.
        bool visible = update[shadow.AlphaIndex];
        // The original composites the image on its border, which clamps.
        bool clamp = !image.Attributes.Artifacts.TryGetValue("compose:clamp", out string? text) || Compositor.IsTrue(text);
        if (visible) RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = mask.MutableRow(y + border).Slice(border, image.Width);
            for (int x = 0; x < d.Length; x++) 
            {
                double v = a < 0 ? Quantum.Opaque : s[x * ch + a];
                d[x] = (float)((clamp ? Quantum.ClampPixel(v) : v) * alpha / 100.0);
            }
        });
        Effect.Blur(mask, 0.0, sigma);
        shadow.SetMetaChannels(image.MetaChannels);
        for (int m = 0; m < image.MetaChannels; m++)
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> s = image.MetaRow(m, y), own = image.Row(y);
                Span<float> d = shadow.MutableMetaRow(m, y + border)[border..];
                for (int x = 0; x < s.Length; x++)
                {
                    // Composed over the transparent border.
                    double cover = a < 0 ? 1.0 : Quantum.Scale * own[x * ch + a], v = Quantum.SafeReciprocal(cover) * cover * s[x];
                    d[x] = (float)(clamp ? Quantum.ClampPixel(v) : v);
                }
            }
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
    /// AddNoiseImage(). With -seed the samples use one generator in order, which is what the original does on one thread (on
    /// several, each of its threads repeats the same sequence).
    /// </summary>
    internal static void AddNoise(Image image, NoiseType type, double attenuate, MagickSettings settings, bool clamp = false)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        // Samples take a fixed number of values from the generator, except for Poisson noise.
        int perSample = type is NoiseType.Gaussian or NoiseType.Multiplicative ? 2 : 1;
        long cost = image.Stride * (type is NoiseType.Gaussian or NoiseType.Multiplicative or NoiseType.Laplacian ? 16L : 2L);
        int[] meta = UpdatedMeta(image);
        long draws = type == NoiseType.Poisson ? -1 : (long)(update.Count(static u => u) + meta.Length) * image.Width * perSample;
        bool plain = type is NoiseType.Uniform or NoiseType.Undefined && meta.Length == 0 && !update.AsSpan().Contains(false);
        FilterRandom.Rows(settings, image.Height, cost, draws, (random, from, to) =>
        {
            double[]? values = plain ? ArrayPool<double>.Shared.Rent(image.Stride) : null;
            for (int y = from; y < to; y++)
            {
                if (values is null) Row(random, y);
                else AddUniform(random, image.MutableRow(y), values.AsSpan(0, image.Stride), attenuate, clamp);
            }
            if (values is not null) ArrayPool<double>.Shared.Return(values);
        });

        void Row(FilterRandom source, int y)
        {
            Span<float> row = image.MutableRow(y);
            for (int i = 0, c = 0; i < row.Length; i++)
            {
                if (update[c])
                {
                    double v = Noise(source, row[i], type, attenuate);
                    row[i] = clamp ? Quantum.ClampPixel(v) : Quantum.FromDouble(v);
                }
                if (++c != update.Length) continue;
                c = 0;
                foreach (int m in meta)
                {
                    ref float q = ref image.MutableMetaRow(m, y)[i / update.Length];
                    double v = Noise(source, q, type, attenuate);
                    q = clamp ? Quantum.ClampPixel(v) : Quantum.FromDouble(v);
                }
            }
        }
    }

    /// <summary>The default noise for whole rows.</summary>
    private static void AddUniform(FilterRandom random, Span<float> row, Span<double> values, double attenuate, bool clamp)
    {
        random.Next(values);
        double scale = Quantum.Range * (attenuate * 0.015625);
        int i = 0;
        for (; i + 16 <= row.Length; i += 16)
        {
            (Vector512<double> p0, Vector512<double> p1) = Vector512.Widen(Vector512.Create(row.Slice(i, 16)));
            p0 += Vector512.Create(scale) * (Vector512.Create(values.Slice(i, 8)) - Vector512.Create(0.5));
            p1 += Vector512.Create(scale) * (Vector512.Create(values.Slice(i + 8, 8)) - Vector512.Create(0.5));
            Vector512<float> v = Vector512.Narrow(p0, p1);
            v &= Vector512.Equals(v, v);
            if (clamp) v = Vector512.Min(Vector512.Max(v, Vector512<float>.Zero), Vector512.Create((float)Quantum.Range));
            v.CopyTo(row[i..]);
        }
        for (; i < row.Length; i++)
        {
            double v = row[i] + scale * (values[i] - 0.5);
            row[i] = clamp ? Quantum.ClampPixel(v) : Quantum.FromDouble(v);
        }
    }

    private static int[] UpdatedMeta(Image image) => image.MetaChannels == 0 ? [] : [.. Enumerable.Range(0, image.MetaChannels).Where(image.UpdatesMeta)];

    /// <summary>
    /// RandomThresholdImage(): compares each sample with a random level, or with the nearest limit when it lies outside
    /// them. Seeded results equal the original's on one thread.
    /// </summary>
    internal static void RandomThreshold(Image image, double low, double high, MagickSettings settings)
    {
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        int[] meta = UpdatedMeta(image);
        FilterRandom.Rows(settings, image.Height, image.Stride * 2L, Draws, Rows);

        // Samples outside the limits take no value.
        long Draws(int y)
        {
            ReadOnlySpan<float> row = image.Row(y);
            long n = 0;
            for (int c = 0; c < update.Length; c++)
                if (update[c]) for (int i = c; i < row.Length; i += update.Length) n += row[i] < low || row[i] > high ? 0 : 1;
            foreach (int m in meta) foreach (float v in image.MetaRow(m, y)) n += v < low || v > high ? 0 : 1;
            return n;
        }

        void Rows(FilterRandom random, int from, int to)
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int i = 0, c = 0; i < row.Length; i++)
                {
                    if (update[c])
                    {
                        double v = row[i];
                        double threshold = v < low ? low : v > high ? high : Quantum.Range * random.Next();
                        row[i] = v <= threshold ? 0f : Quantum.Range;
                    }
                    if (++c != update.Length) continue;
                    c = 0;
                    foreach (int m in meta)
                    {
                        ref float q = ref image.MutableMetaRow(m, y)[i / update.Length];
                        double threshold = q < low ? low : q > high ? high : Quantum.Range * random.Next();
                        q = q <= threshold ? 0f : Quantum.Range;
                    }
                }
            }
        }
    }

    /// <summary>GenerateDifferentialNoise() of gem.c.</summary>
    internal static double Noise(FilterRandom random, double pixel, NoiseType type, double attenuate)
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
