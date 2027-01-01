using System.Globalization;
using System.Numerics.Tensors;

namespace MagickSharp.Operators;

/// <summary>Measures of the difference between two images (MetricType), named as for -metric.</summary>
public enum Metric { Undefined, AE, DPC, DSSIM, Fuzz, MAE, MEPP, MSE, NCC, PAE, PDC, PHASE, PHASH, PSNR, RMSE, SSIM }

/// <summary>
/// Port of MagickCore/compare.c. Only channels both images have and may update (-channel) count; colours are weighted
/// by alpha. Where the sizes differ the common area is compared, or with the "compare:virtual-pixels" artifact the
/// larger one.
/// </summary>
public static partial class ImageComparison
{
    /// <summary>GetImageDistortion(): 0 for equal images, except that PSNR is highest then.</summary>
    public static double GetDistortion(Image a, Image b, Metric metric) => Measure(a, b, metric)[^1];

    /// <summary>GetImageDistortions(): one value for each channel of <paramref name="a"/>.</summary>
    public static double[] GetChannelDistortions(Image a, Image b, Metric metric) => Measure(a, b, metric)[..^1];

    /// <summary>
    /// CompareImages(): <paramref name="a"/> overlaid with the "compare:highlight-color" where the images differ by
    /// more than their fuzz, else with the "compare:lowlight-color". The "distortion" property of
    /// <paramref name="a"/> is set to the metric.
    /// </summary>
    public static Image Compare(Image a, Image b, Metric metric, out double distortion)
    {
        distortion = GetDistortion(a, b, metric);
        a.Attributes.Properties["distortion"] = distortion.ToString("G6", CultureInfo.InvariantCulture).ToLowerInvariant();
        using ChannelPairs pairs = new(a, b);
        ComposeOperator compose = ComposeOperators.Parse(a.Attributes.Compose);
        Image result = Extend(a, pairs.Width, pairs.Height, compose);
        PixelColor highlight = Color("compare:highlight-color", 0xf1, 0x00, 0x1e), lowlight = Color("compare:lowlight-color", 0xff, 0xff, 0xff),
            masked = Color("compare:masklight-color", 0x88, 0x88, 0x88);
        using Image overlay = a.CloneEmpty(pairs.Width, pairs.Height, hasAlpha: true);
        overlay.SetMetaChannels(a.MetaChannels);
        int ch = overlay.Channels;
        float[] different = Samples(overlay, highlight), same = Samples(overlay, lowlight), hidden = Samples(overlay, masked);
        double fuzz = FuzzyColor.Distance(a, b);
        double limit = (fuzz > 0.0 ? fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);
        RowParallel.ForRange(pairs.Height, pairs.Width * 16L, (from, to) =>
        {
            using RowReader reader = new(pairs);
            byte[] marks = new byte[pairs.Width];
            for (int y = from; y < to; y++)
            {
                reader.Load(y);
                marks.AsSpan().Clear();
                foreach (ChannelPair pair in pairs.Channels) MarkSignificant(reader.Errors(pair), limit, marks);
                for (int x = 0; pairs.IsMasked && x < marks.Length; x++) if (!reader.IsReadable(x)) marks[x] = 2;
                Span<float> d = overlay.MutableRow(y);
                for (int x = 0; x < marks.Length;)
                {
                    // Runs of one colour fill much faster than single pixels.
                    int end = marks.AsSpan(x).IndexOfAnyExcept(marks[x]);
                    end = end < 0 ? marks.Length : x + end;
                    Canvas.Repeat(marks[x] switch { 0 => same, 1 => different, _ => hidden }, d[(x * ch)..(end * ch)]);
                    x = end;
                }
            }
        });
        Compositor.Composite(result, overlay, compose, true, 0, 0);
        return result;

        PixelColor Color(string key, byte red, byte green, byte blue)
            => a.Attributes.Artifacts.TryGetValue(key, out string? text) ? ColorParser.Parse(text) : PixelColor.FromBytes(red, green, blue, 0xcc);
    }

    /// <summary>What <see cref="Metric.MEPP"/> leaves in image->error: mean per pixel, mean of the squares and largest difference.</summary>
    internal static (double Mean, double Squares, double Maximum) MeasureError(Image a, Image b)
    {
        ChannelPairs pairs = new(a, b);
        using RowReader reader = new(pairs);
        double maximum = 0, squares = 0;
        for (int y = 0; y < pairs.Height; y++)
        {
            reader.Load(y);
            foreach (ChannelPair c in pairs.Channels)
            {
                ReadOnlySpan<double> errors = reader.Errors(c);
                maximum = Math.Max(maximum, Math.Abs(TensorPrimitives.MaxMagnitude(errors)));
                squares += TensorPrimitives.SumOfSquares(errors);
            }
        }
        double area = (double)pairs.Width * pairs.Height;
        return (Quantum.Range * GetDistortion(a, b, Metric.MEPP), squares * Quantum.Scale * Quantum.Scale / area, maximum * Quantum.Scale);
    }

    /// <summary>IsImagesEqual(): whether all common samples are equal, whatever the fuzz.</summary>
    public static bool AreEqual(Image a, Image b)
    {
        using ChannelPairs pairs = new(a, b);
        using RowReader reader = new(pairs);
        for (int y = 0; y < pairs.Height; y++)
        {
            reader.Load(y);
            foreach (ChannelPair c in pairs.Channels)
            {
                if (c.Meta >= 0)
                {
                    float[] first = reader.Meta(c, false)[..pairs.Width].ToArray();
                    ReadOnlySpan<float> second = reader.Meta(c, true);
                    for (int x = 0; x < first.Length; x++) if (!(Math.Abs((double)first[x] - second[x]) < Quantum.Epsilon)) return false;
                    continue;
                }
                for (int x = 0; x < pairs.Width; x++)
                    if (!(Math.Abs((double)reader.A[x * pairs.ChannelsA + c.A] - reader.B[x * pairs.ChannelsB + c.B]) < Quantum.Epsilon)) return false;
            }
        }
        return true;
    }

    /// <summary>ExtentImage() to the compared area, then opaque alpha.</summary>
    private static Image Extend(Image image, int width, int height, ComposeOperator compose)
    {
        Image result;
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        if (compose == ComposeOperator.Over && !image.HasAlpha && !image.IsMasked && image.Width == width && image.Height == height
            && !update[..image.Channels].Contains(false) && image.UpdatesAllMeta
            && !(image.Attributes.Artifacts.TryGetValue("compose:clamp", out string? clamp) && Compositor.IsTrue(clamp))) result = image.Clone();
        else
        {
            result = Canvas.Create(image, width, height, image.Attributes.Background);
            result.Attributes.Artifacts.TryAdd("compose:clamp", "off");
            Compositor.Composite(result, image, compose, true, 0, 0);
        }
        // ExtentImage() leaves this on its result, so that the marks do not clamp the picture under them.
        result.Attributes.Artifacts.TryAdd("compose:clamp", "off");
        result.Attributes.Page = default;
        if (!result.HasAlpha) result.AddAlpha();
        else
        {
            int ch = result.Channels, alpha = result.AlphaIndex;
            RowParallel.For(result.Height, result.Stride, y =>
            {
                Span<float> row = result.MutableRow(y);
                for (int i = alpha; i < row.Length; i += ch) row[i] = Quantum.Opaque;
            });
        }
        return result;
    }

    private static float[] Samples(Image image, in PixelColor c)
    {
        float alpha = c.HasAlpha ? (float)c.Alpha : Quantum.Opaque;
        return image.ColorChannels switch
        {
            1 => [(float)c.Blue, alpha],
            4 => [(float)c.Red, (float)c.Green, (float)c.Blue, (float)c.Black, alpha],
            _ => [(float)c.Red, (float)c.Green, (float)c.Blue, alpha],
        };
    }
}
