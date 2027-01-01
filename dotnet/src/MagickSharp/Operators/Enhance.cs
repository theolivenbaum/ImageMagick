using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static MagickSharp.VectorMath;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterEnhance(OperatorTable table)
    {
        table.Each("-auto-gamma", 0, static (image, _) => Enhancement.AutoGamma(image));
        table.Each("-auto-level", 0, static (image, _) => Enhancement.AutoLevel(image));
        table.Each("-enhance", 0, static (image, _) => EnhanceFilter.Apply(image));
        table.Each("-cycle", 1, static (image, args) => EnhanceFilter.CycleColormap(image, (long)OptionParser.Number(args[0]), args.Settings));
        table.Each("-gamma", 1, static (image, args) => Enhancement.Gamma(image, OptionParser.Number(args[0]), inverse: false));
        table.Each("+gamma", 1, static (image, args) => Enhancement.Gamma(image, OptionParser.Number(args[0]), inverse: true));
        table.Each("-level", 1, Level);
        table.Each("+level", 1, Level);
        table.Each("-level-colors", 1, LevelColors);
        table.Each("+level-colors", 1, LevelColors);
        table.Each("-normalize", 0, static (image, _) => HistogramOperations.Normalize(image));
        table.Each("-contrast-stretch", 1, ContrastStretch);
        table.Each("-linear-stretch", 1, LinearStretch);
        table.Each("-equalize", 0, static (image, _) => HistogramOperations.Equalize(image));
        table.Each("-clahe", 1, Clahe);
        table.Each("-brightness-contrast", 1, static (image, args) =>
        {
            GeometryInfo g = Parse(args[0], out GeometryFlags flags);
            Enhancement.BrightnessContrast(image, g.Rho, (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : 0.0);
        });
        table.Each("-contrast", 0, static (image, _) => Enhancement.Contrast(image, sharpen: true));
        table.Each("+contrast", 0, static (image, _) => Enhancement.Contrast(image, sharpen: false));
        table.Each("-sigmoidal-contrast", 1, SigmoidalContrast);
        table.Each("+sigmoidal-contrast", 1, SigmoidalContrast);
        table.Each("-white-balance", 0, static (image, _) => Enhancement.WhiteBalance(image));
        // Of more than two images only the result is left.
        table.List("-clut", 0, static (context, _) =>
        {
            List<Image> images = context.Images;
            if (images.Count < 2) throw new MagickException("image sequence is required `-clut'");
            LookupTables.Clut(images[0], images[1], images[0].Attributes.Interpolate);
            context.ReplaceImages([images[0]]);
        });
        table.List("-hald-clut", 0, static (context, _) =>
        {
            List<Image> images = context.Images;
            if (images.Count < 2) throw new MagickException("image sequence is required `-hald-clut'");
            LookupTables.HaldClut(images[0], images[context.Settings.Session.IsOlder ? 1 : ^1]);
            context.ReplaceImages([images[0]]);
        });
        table.Each("-evaluate", 2, static (image, args) => Evaluation.Evaluate(image, OptionParser.Enum<EvaluateOperator>(args[0]),
            OptionParser.NumberOrPercent(args[1], Quantum.Range + 1.0), args.Settings));
        table.Each("-function", 2, static (image, args)
            => Evaluation.Function(image, OptionParser.Enum<ImageFunction>(args[0]), OptionParser.Numbers(args[1])));
        table.List("-evaluate-sequence", 1, static (context, args) =>
        {
            if (context.Images.Count > 0)
                context.ReplaceImages([Evaluation.EvaluateSequence(context.Images, OptionParser.Enum<EvaluateOperator>(args[0]), args.Settings)]);
        });
        table.List("-poly", 1, static (context, args) =>
        {
            if (context.Images.Count > 0)
                context.ReplaceImages([Evaluation.PolynomialSum(context.Images, OptionParser.Numbers(args[0]))]);
        });
    }

    /// <summary>ParseGeometry for options that require at least the first number.</summary>
    private static GeometryInfo Parse(string text, out GeometryFlags flags)
    {
        flags = Geometry.Parse(text, out GeometryInfo info);
        return (flags & GeometryFlags.Rho) != 0 ? info : throw new MagickException($"invalid argument '{text}'");
    }

    private static void Level(Image image, OperatorArguments args)
    {
        GeometryInfo g = Parse(args[0], out GeometryFlags flags);
        double black = g.Rho, white = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : Quantum.Range;
        double gamma = (flags & GeometryFlags.Xi) != 0 ? g.Xi : 1.0;
        if ((flags & GeometryFlags.Percent) != 0)
        {
            black *= Quantum.Range / 100.0;
            white *= Quantum.Range / 100.0;
        }
        if ((flags & GeometryFlags.Sigma) == 0) white = Quantum.Range - black;
        if (args.IsPlus || (flags & GeometryFlags.Aspect) != 0) Enhancement.Levelize(image, black, white, gamma);
        else Enhancement.Level(image, black, white, gamma);
    }

    private static void LevelColors(Image image, OperatorArguments args)
    {
        // "black,white"; a lone colour serves as both, a missing one before or after the comma defaults.
        string text = args[0].Trim();
        int comma = -1;
        for (int i = 0, depth = 0; i < text.Length && comma < 0; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')') depth--;
            else if (depth == 0 && text[i] is ',' or ' ' or '-') comma = i;
        }
        PixelColor black, white;
        if (comma < 0 && text.Length > 0 && !IsColor(text)) (black, white) = (PixelColor.FromBytes(0, 0, 0), PixelColor.FromBytes(255, 255, 255));
        else if (comma < 0) black = white = Color(text);
        else
        {
            string first = text[..comma].Trim(), second = text[(comma + 1)..].Trim();
            black = IsColor(first) ? Color(first) : PixelColor.FromBytes(0, 0, 0);
            white = IsColor(second) ? Color(second) : PixelColor.FromBytes(255, 255, 255);
        }
        Enhancement.LevelColors(image, black, white, args.IsPlus);

        // Everything else stands for the default.
        static bool IsColor(string text) => text.Length > 0 && (char.IsAsciiLetter(text[0]) || text[0] == '#');

        // QueryColor() tags gray names and gray() as gray, which decides whether a gray image stays gray.
        static PixelColor Color(string text)
        {
            PixelColor color = ColorParser.Parse(text);
            return text.StartsWith("gray", StringComparison.OrdinalIgnoreCase) || text.StartsWith("grey", StringComparison.OrdinalIgnoreCase)
                ? color with { Colorspace = Colorspace.Gray } : color;
        }
    }

    private static void ContrastStretch(Image image, OperatorArguments args)
    {
        GeometryInfo g = Parse(args[0], out GeometryFlags flags);
        double total = (double)image.Width * image.Height;
        double black = g.Rho, white = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : black;
        if ((flags & GeometryFlags.Percent) != 0)
        {
            black *= total / 100.0;
            white *= total / 100.0;
        }
        HistogramOperations.ContrastStretch(image, black, total - white);
    }

    private static void LinearStretch(Image image, OperatorArguments args)
    {
        GeometryInfo g = Parse(args[0], out GeometryFlags flags);
        double total = (double)image.Width * image.Height;
        double black = g.Rho, white = (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : total;
        if ((flags & GeometryFlags.Percent) != 0)
        {
            black *= total / 100.0;
            white *= total / 100.0;
        }
        if ((flags & GeometryFlags.Sigma) == 0) white = total - black;
        HistogramOperations.LinearStretch(image, black, white);
    }

    private static void Clahe(Image image, OperatorArguments args)
    {
        Geometry.Parse(args[0], out GeometryInfo g);
        Rect r = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta(args[0], ref r);
        HistogramOperations.Clahe(image, r.Width, r.Height, r.X, g.Psi);
    }

    private static void SigmoidalContrast(Image image, OperatorArguments args)
    {
        GeometryInfo g = Parse(args[0], out GeometryFlags flags);
        double midpoint = (flags & GeometryFlags.Sigma) == 0 ? Quantum.Range / 2.0
            : (flags & GeometryFlags.Percent) != 0 ? Quantum.Range * g.Sigma / 100.0 : g.Sigma;
        Enhancement.SigmoidalContrast(image, !args.IsPlus, g.Rho, midpoint);
    }
}

/// <summary>Tone operators of MagickCore/enhance.c that need no histogram.</summary>
public static class Enhancement
{
    /// <summary>LevelImage(): maps black..white to the full range, applies gamma and clamps.</summary>
    public static void Level(Image image, double black, double white, double gamma)
    {
        double scale = Quantum.SafeReciprocal(white - black), power = Quantum.SafeReciprocal(gamma);
        if (Colormaps.Apply(image, Clamped, Open, syncs: true)) return;
        if (image.IsMasked)
        {
            // Clamping is a second pass, which can only be merged with the first when nothing is blended in between.
            Open(image);
            Thresholds.Clamp(image);
            return;
        }
        Clamped(image);

        void Open(Image image) => PointMap.ApplyDouble(image, new GammaLevel(black, scale, power, clamp: false), 12);

        void Clamped(Image image)
        {
            if (power == 1.0) PointMap.ApplyDouble(image, new LinearLevel(black, 65535.0 * scale));
            else PointMap.ApplyDouble(image, new GammaLevel(black, scale, power), 12);
        }
    }

    /// <summary>LevelizeImage(): the reverse of <see cref="Level"/>, not clamped.</summary>
    public static void Levelize(Image image, double black, double white, double gamma)
    {
        if (!Colormaps.Apply(image, Run, Run, syncs: false)) Run(image);

        void Run(Image image)
        {
            if (gamma == 1.0) PointMap.ApplyDouble(image, new Affine(Quantum.Scale * (white - black), black));
            else PointMap.ApplyDouble(image, new GammaLevelize(white - black, black, gamma), 12);
        }
    }

    /// <summary>LevelImageColors(): a separate level (or levelize) per channel, taken from two colours.</summary>
    public static void LevelColors(Image image, PixelColor black, PixelColor white, bool invert)
    {
        if (image.IsGray && !(IsGray(black) && IsGray(white)))
        {
            ColorspaceTransform.Assign(image, Colorspace.sRGB);
            image.Attributes.Type = ImageType.Undefined;
        }
        black = ColorspaceTransform.ConformColorspace(black, image.Colorspace, image);
        white = ColorspaceTransform.ConformColorspace(white, image.Colorspace, image);
        bool palette = ImageTypes.IsIndexed(image);
        if (image.IsMasked || palette)
        {
            ChannelMask mask = image.Attributes.ChannelMask;
            ReadOnlySpan<ChannelMask> channels = [ChannelMask.Red, ChannelMask.Green, ChannelMask.Blue, ChannelMask.Black, ChannelMask.Alpha];
            double[] from = Lanes(black), to = Lanes(white);
            for (int i = 0; i < channels.Length; i++)
            {
                // -channel does not rule the green and blue of a gray image, which only matter in a colormap.
                if ((mask & channels[i]) == 0 && !(palette && image.IsGray && i is 1 or 2)) continue;
                if (i == 3 && image.ColorChannels != 4 || i == 4 && !image.HasAlpha) continue;
                image.Attributes.ChannelMask = channels[i];
                if (invert) Levelize(image, from[i], to[i], 1.0);
                else Level(image, from[i], to[i], 1.0);
            }
            image.Attributes.ChannelMask = mask;
            return;
        }
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        PixelMap.Apply(image, new LevelColorsKernel(Lanes(black), Lanes(white), invert, new(update, image)), 2);

        static bool IsGray(PixelColor c) => c.Colorspace is Colorspace.Gray or Colorspace.LinearGray;
        static double[] Lanes(PixelColor c) => [c.Red, c.Green, c.Blue, c.Black, c.Alpha];
    }

    /// <summary>AutoLevelImage(): stretches the sample range to the full range, per channel when -channel is set.</summary>
    public static void AutoLevel(Image image)
    {
        if (image.Attributes.ChannelMask == ChannelMask.Default) Stretch(image);
        else PerChannel(image, Stretch);

        static void Stretch(Image image)
        {
            (float min, float max) = ChannelMeasure.Range(image, PointMap.UpdateBits(image));
            for (int m = 0; m < image.MetaChannels; m++)
            {
                if (!image.UpdatesMeta(m)) continue;
                using Image plane = image.MetaPlane(m);
                (float low, float high) = ChannelMeasure.Range(plane, 1);
                (min, max) = (Math.Min(min, low), Math.Max(max, high));
            }
            // Without channels the range is an impossible one, which still changes the blue of a gray colormap.
            if (min > max) Level(image, double.MaxValue, -double.MaxValue, 1.0);
            else if (Math.Abs((double)min - max) >= Quantum.Epsilon) Level(image, min, max, 1.0);
        }
    }

    /// <summary>AutoGammaImage(): the gamma that brings the mean to one half.</summary>
    public static void AutoGamma(Image image)
    {
        if (image.Attributes.ChannelMask == ChannelMask.Default) Correct(image);
        else PerChannel(image, Correct);

        static void Correct(Image image)
        {
            int bits = PointMap.UpdateBits(image);
            int channels = System.Numerics.BitOperations.PopCount((uint)bits);
            double mean = bits == 0 ? 0.0 : ChannelMeasure.Mean(image, bits);
            for (int m = 0; m < image.MetaChannels; m++)
            {
                if (!image.UpdatesMeta(m)) continue;
                using Image plane = image.MetaPlane(m);
                mean += (ChannelMeasure.Mean(plane, 1) - mean) / ++channels;
            }
            // Without channels the mean is 0, which still changes the blue of a gray colormap.
            Level(image, 0.0, Quantum.Range, Math.Log(mean * Quantum.Scale) / Math.Log(0.5));
        }
    }

    /// <summary>
    /// Runs an operator on each selected channel alone. The original builds the mask as 1 &lt;&lt; channel index, so the
    /// alpha of an RGBA image (index 3, the black channel's bit) is never touched; that is kept.
    /// </summary>
    private static void PerChannel(Image image, Action<Image> run)
    {
        ChannelMask mask = image.Attributes.ChannelMask;
        int bits = PointMap.UpdateBits(image);
        for (int c = 0; c < image.Channels; c++)
        {
            if ((bits >> c & 1) == 0) continue;
            image.Attributes.ChannelMask = (ChannelMask)(1 << c);
            run(image);
        }
        for (int c = image.Channels, m = 0; m < image.MetaChannels; m++, c++)
        {
            image.Attributes.ChannelMask = mask;
            if (!image.UpdatesMeta(m)) continue;
            image.Attributes.ChannelMask = (ChannelMask)(1 << c);
            run(image);
        }
        image.Attributes.ChannelMask = mask;
    }

    /// <summary>-gamma: evaluate pow with the reciprocal; +gamma uses the value itself.</summary>
    public static void Gamma(Image image, double gamma, bool inverse)
    {
        Evaluation.Evaluate(image, EvaluateOperator.Pow, inverse ? gamma : Quantum.SafeReciprocal(gamma));
        image.Attributes.Gamma *= gamma;
    }

    /// <summary>GammaImage(), which goes over a table of 65536 levels: what the older programs and MSL use.</summary>
    public static void GammaMap(Image image, double gamma)
    {
        if (gamma == 1.0) return;
        float[] map = new float[65536];
        double power = Quantum.SafeReciprocal(gamma);
        if (gamma != 0.0)
            RowParallel.ForRange(map.Length, 40, (from, to) =>
            {
                for (int i = from; i < to; i++)
                {
                    double v = 65535.0 * Math.Pow(i / 65535.0, power);
                    map[i] = double.IsNaN(v) || v <= 0.0 ? 0f : v >= 65535.0 ? 65535f : (float)v;
                }
            });
        PointMap.Apply(image, new LevelMap(map), 2);
        if (image.Attributes.Gamma != 0.0) image.Attributes.Gamma *= gamma;
    }

    /// <summary>map[ScaleQuantumToMap(ClampToQuantum(v))]</summary>
    private readonly struct LevelMap(float[] map) : IPointOperation
    {
        public Vector512<float> Invoke(Vector512<float> sample)
        {
            Span<float> lanes = stackalloc float[Vector512<float>.Count];
            sample.CopyTo(lanes);
            foreach (ref float v in lanes) v = map[v >= 65535f ? 65535 : v > 0f ? (int)(v + 0.5f) : 0];
            return Vector512.Create<float>(lanes);
        }
    }

    /// <summary>BrightnessContrastImage(), both in percent.</summary>
    public static void BrightnessContrast(Image image, double brightness, double contrast)
    {
        double slope = contrast < 0.0 ? 0.01 * contrast + 1.0 : 100.0 * Quantum.SafeReciprocal(100.0 - contrast);
        PointMap.ApplyDouble(image, new Affine(slope, 65535.0 * ((0.01 * brightness - 0.5) * slope + 0.5)));
    }

    /// <summary>ContrastImage(): an S curve on HSB brightness.</summary>
    public static void Contrast(Image image, bool sharpen)
    {
        if (!Colormaps.Apply(image, Run, Run, syncs: false)) Run(image);

        void Run(Image image) => PixelMap.Apply(image, new ContrastKernel(ColorspaceParameters.For(image), sharpen ? 0.5 : -0.5, image.IsGray), 10);
    }

    /// <summary>SigmoidalContrastImage() or, without <paramref name="sharpen"/>, its inverse.</summary>
    public static void SigmoidalContrast(Image image, bool sharpen, double contrast, double midpoint)
    {
        if (!(contrast >= Quantum.Epsilon)) return;
        double b = Quantum.Scale * midpoint;
        double low = Math.Tanh(0.5 * contrast * (0.0 - b)), high = Math.Tanh(0.5 * contrast * (1.0 - b));
        if (!Colormaps.Apply(image, Run, Run, syncs: false)) Run(image);

        void Run(Image image)
        {
            if (sharpen)
                PointMap.ApplyDouble(image, new Sigmoid(0.5 * contrast * Quantum.Scale, 0.5 * contrast * b, low,
                    65535.0 * Quantum.SafeReciprocal(high - low)), 8);
            else
                PointMap.ApplyDouble(image, new InverseSigmoid((high - low) * Quantum.Scale, low, 65535.0 * 2.0 / contrast, 65535.0 * b), 8);
        }
    }

    /// <summary>WhiteBalanceImage(): shifts Lab a and b by their mean, more for lighter pixels. The result is sRGB.</summary>
    public static void WhiteBalance(Image image)
    {
        ColorspaceTransform.Convert(image, Colorspace.Lab);
        double a = Quantum.Scale * ChannelMeasure.Mean(image, 1 << 1) - 0.5, b = Quantum.Scale * ChannelMeasure.Mean(image, 1 << 2) - 0.5;
        PixelMap.Apply(image, new WhiteBalanceKernel(1.1 * a, 1.1 * b), 2);
        if (image.Attributes.Artifacts.TryGetValue("white-balance:vibrance", out string? vibrance))
        {
            GeometryFlags flags = Geometry.Parse(vibrance, out GeometryInfo g);
            double black = (flags & GeometryFlags.Rho) != 0 ? g.Rho : 0.0;
            if ((flags & GeometryFlags.Percent) != 0) black *= Quantum.Range / 100.0;
            ChannelMask mask = image.Attributes.ChannelMask;
            image.Attributes.ChannelMask = ChannelMask.a | ChannelMask.b;
            Level(image, black, Quantum.Range - black, 1.0);
            image.Attributes.ChannelMask = mask;
        }
        ColorspaceTransform.Convert(image, Colorspace.sRGB);
    }

    private readonly struct LinearLevel(double black, double scale) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => ClampPixel((sample - Vector512.Create(black)) * scale);
    }

    private readonly struct GammaLevel(double black, double scale, double power, bool clamp = true) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V v = GammaPow((sample - Vector512.Create(black)) * scale, power) * 65535.0;
            return clamp ? ClampPixel(v) : v;
        }
    }

    private readonly struct Affine(double scale, double offset) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => Fma(sample, scale, Vector512.Create(offset));
    }

    private readonly struct GammaLevelize(double scale, double offset, double power) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => Fma(GammaPow(sample * Quantum.Scale, power), scale, Vector512.Create(offset));
    }

    /// <summary>gamma_pow(): negative values are passed through.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V GammaPow(V value, double power)
        => Select(Vector512.LessThan(value, V.Zero), value, power == 0.0 ? Vector512.Create(1.0) : Pow(value, power)); // pow(0, 0) is 1

    private readonly struct Sigmoid(double slope, double offset, double low, double scale) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample) => (Tanh(sample * slope - Vector512.Create(offset)) - Vector512.Create(low)) * scale;
    }

    private readonly struct InverseSigmoid(double slope, double low, double scale, double offset) : IDoubleOperation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V limit = Vector512.Create(1.0 - Quantum.Epsilon);
            V argument = Vector512.Min(Vector512.Max(sample * slope + Vector512.Create(low), -limit), limit);
            return Fma(Atanh(argument), scale, Vector512.Create(offset));
        }
    }

    private readonly struct LevelColorsKernel(double[] black, double[] white, bool invert, LaneMask mask) : IPixelKernel
    {
        public static bool UsesAlpha => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private V Lane(V x, int i)
        {
            double b = black[i], w = white[i];
            return invert ? Fma(x, Quantum.Scale * (w - b), Vector512.Create(b))
                : ClampPixel((x - Vector512.Create(b)) * Quantum.SafeReciprocal(w - b) * 65535.0);
        }

        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            r = Select(mask.Red, Lane(r, 0), r);
            g = Select(mask.Green, Lane(g, 1), g);
            b = Select(mask.Blue, Lane(b, 2), b);
            k = Select(mask.Black, Lane(k, 3), k);
            a = Select(mask.Alpha, Lane(a, 4), a);
        }
    }

    private readonly struct ContrastKernel(ColorspaceParameters p, double amount, bool gray) : IPixelKernel
    {
        public static bool UsesAlpha => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V r, ref V g, ref V b, ref V k, ref V a)
        {
            Hsb.FromRgb(p, ref r, ref g, ref b);
            V curve = Fma(Vector512.Sin((b - Vector512.Create(0.5)) * Math.PI), 0.5, Vector512.Create(0.5));
            b = Vector512.Min(Vector512.Max(Fma(curve - b, amount, b), V.Zero), V.One);
            Hsb.ToRgb(p, ref r, ref g, ref b);
            if (gray) r = b;
        }
    }

    private readonly struct WhiteBalanceKernel(double a, double b) : IPixelKernel
    {
        public static bool UsesAlpha => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(ref V red, ref V green, ref V blue, ref V black, ref V alpha)
        {
            green = Fma(red, -a, green);
            blue = Fma(red, -b, blue);
        }
    }
}
