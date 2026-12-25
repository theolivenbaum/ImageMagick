using System.Buffers;
using System.Numerics.Tensors;

namespace MagickSharp.Operators;

/// <summary>
/// The tone adjustments of MagickCore/enhance.c that filters apply as a step of their own work (auto-level, equalize,
/// normalize, contrast) plus gray conversion. The options of the same name belong to the enhance port.
/// </summary>
internal static class FilterTone
{
    private const int MapSize = 65536;

    /// <summary>TransformImageColorspace(image, GRAYColorspace).</summary>
    public static void ToGray(Image image)
    {
        if (image.Colorspace == Colorspace.Gray) return;
        if (image.Colorspace != Colorspace.sRGB)
        {
            ColorspaceTransform.Convert(image, Colorspace.Gray);
            return;
        }
        Image gray = image.CloneEmpty(image.Width, image.Height, Colorspace.Gray);
        RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = gray.MutableRow(y);
            int ch = image.Channels, step = gray.Channels;
            for (; s.Length >= ch && d.Length >= step; s = s[ch..], d = d[step..])
            {
                d[0] = (float)(0.212656 * s[0] + 0.715158 * s[1] + 0.072186 * s[2]);
                if (step == 2) d[1] = s[3];
            }
        });
        image.ReplacePixels(gray);
    }

    /// <summary>Expands gray images to sRGB and leaves others alone.</summary>
    public static void ToRgbIfGray(Image image)
    {
        if (image.IsGray) ToRgb(image);
    }

    /// <summary>TransformImageColorspace(image, sRGBColorspace).</summary>
    public static void ToRgb(Image image)
    {
        if (image.Colorspace == Colorspace.sRGB) return;
        if (image.Colorspace != Colorspace.Gray)
        {
            ColorspaceTransform.Convert(image, Colorspace.sRGB);
            return;
        }
        Image rgb = image.CloneEmpty(image.Width, image.Height, Colorspace.sRGB);
        RowParallel.For(image.Height, rgb.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = rgb.MutableRow(y);
            int ch = image.Channels, step = rgb.Channels;
            for (; s.Length >= ch && d.Length >= step; s = s[ch..], d = d[step..])
            {
                d[0] = d[1] = d[2] = s[0];
                if (step == 4) d[3] = s[1];
            }
        });
        image.ReplacePixels(rgb);
    }

    /// <summary>AutoLevelImage(): stretches the sample range to 0..QuantumRange.</summary>
    public static void AutoLevel(Image image)
    {
        int ch = image.Channels;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        float[] low = new float[ch], high = new float[ch];
        Array.Fill(low, float.PositiveInfinity);
        Array.Fill(high, float.NegativeInfinity);
        bool together = image.Attributes.ChannelMask == ChannelMask.All;
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            Span<float> lo = stackalloc float[ch], hi = stackalloc float[ch];
            lo.Fill(float.PositiveInfinity);
            hi.Fill(float.NegativeInfinity);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                if (together)
                {
                    lo[0] = Math.Min(lo[0], TensorPrimitives.MinNumber(row));
                    hi[0] = Math.Max(hi[0], TensorPrimitives.MaxNumber(row));
                    continue;
                }
                for (; row.Length >= ch; row = row[ch..])
                {
                    for (int c = 0; c < lo.Length; c++)
                    {
                        if (row[c] < lo[c]) lo[c] = row[c];
                        if (row[c] > hi[c]) hi[c] = row[c];
                    }
                }
            }
            lock (gate)
            {
                for (int c = 0; c < ch; c++)
                {
                    low[c] = Math.Min(low[c], lo[c]);
                    high[c] = Math.Max(high[c], hi[c]);
                }
            }
        });
        if (together)
        {
            low.AsSpan(1).Fill(low[0]);
            high.AsSpan(1).Fill(high[0]);
        }
        double[] scale = new double[ch];
        bool any = false;
        for (int c = 0; c < ch; c++)
        {
            update[c] &= Math.Abs((double)low[c] - high[c]) >= Quantum.Epsilon;
            any |= update[c];
            scale[c] = Quantum.SafeReciprocal((double)high[c] - low[c]);
        }
        if (!any) return;
        RowParallel.For(image.Height, image.Stride * 2, y =>
        {
            Span<float> row = image.MutableRow(y);
            for (; row.Length >= ch; row = row[ch..])
                for (int c = 0; c < update.Length; c++)
                    if (update[c]) row[c] = Quantum.ClampPixel(Quantum.Range * (scale[c] * ((double)row[c] - low[c])));
        });
    }

    /// <summary>
    /// Counts samples per 16-bit level (ScaleQuantumToMap). One histogram per channel, or a single one of the pixel
    /// intensities.
    /// </summary>
    private static long[][] Histogram(Image image, bool intensity)
    {
        int ch = image.Channels, count = intensity ? 1 : ch;
        long[][] total = new long[count][];
        for (int c = 0; c < count; c++) total[c] = new long[MapSize];
        Lock gate = new();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            int[] local = ArrayPool<int>.Shared.Rent(count * MapSize);
            local.AsSpan(0, count * MapSize).Clear();
            double[] line = ArrayPool<double>.Shared.Rent(image.Width);
            for (int y = from; y < to; y++)
            {
                if (intensity)
                {
                    FilterIntensity.Row(image, y, line);
                    foreach (double v in line.AsSpan(0, image.Width)) local[Quantum.ToUInt16((float)v)]++;
                    continue;
                }
                ReadOnlySpan<float> row = image.Row(y);
                for (int i = 0, c = 0; i < row.Length; i++)
                {
                    local[c * MapSize + Quantum.ToUInt16(row[i])]++;
                    if (++c == ch) c = 0;
                }
            }
            lock (gate)
            {
                for (int c = 0; c < count; c++)
                {
                    long[] t = total[c];
                    ReadOnlySpan<int> l = local.AsSpan(c * MapSize, MapSize);
                    for (int i = 0; i < t.Length && i < l.Length; i++) t[i] += l[i];
                }
            }
            ArrayPool<double>.Shared.Return(line);
            ArrayPool<int>.Shared.Return(local);
        });
        return total;
    }

    /// <summary>Sends every updatable sample through its channel's 65536-entry map; a null map keeps the channel.</summary>
    private static void ApplyMaps(Image image, float[]?[] maps)
    {
        int ch = image.Channels;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        RowParallel.For(image.Height, image.Stride * 2, y =>
        {
            Span<float> row = image.MutableRow(y);
            for (int c = 0; c < ch; c++)
            {
                if (!update[c] || maps[Math.Min(c, maps.Length - 1)] is not { } map) continue;
                for (int i = c; i < row.Length; i += ch) row[i] = map[Quantum.ToUInt16(row[i])];
            }
        });
    }

    /// <summary>EqualizeImage().</summary>
    public static void Equalize(Image image)
    {
        long[][] histograms = Histogram(image, (image.Attributes.ChannelMask & ChannelMask.Sync) != 0);
        float[]?[] maps = new float[histograms.Length][];
        for (int c = 0; c < maps.Length; c++)
        {
            long[] h = histograms[c];
            for (int i = 1; i < h.Length; i++) h[i] += h[i - 1];
            double black = h[0], white = h[^1];
            if (black == white) continue;
            float[] map = maps[c] = new float[MapSize];
            for (int i = 0; i < map.Length; i++)
                map[i] = Quantum.ClampPixel(65535.0 * (h[i] - black) / (white - black));
        }
        ApplyMaps(image, maps);
    }

    /// <summary>NormalizeImage(): a contrast stretch that saturates 2% of the pixels to black and 1% to white.</summary>
    public static void Normalize(Image image)
    {
        double count = (double)image.Width * image.Height;
        double blackPoint = 0.02 * count, whitePoint = 0.99 * count;
        if (image.ColorChannels == 3 && IsGray(image)) ToGray(image);
        long[][] histograms = Histogram(image, image.Attributes.ChannelMask == ChannelMask.All);
        float[]?[] maps = new float[histograms.Length][];
        for (int c = 0; c < maps.Length; c++)
        {
            long[] h = histograms[c];
            double sum = 0;
            int low = 0, high = MapSize - 1;
            for (; low < MapSize; low++) if ((sum += h[low]) > blackPoint) break;
            sum = 0;
            for (; high != 0; high--) if ((sum += h[high]) > count - whitePoint) break;
            if (low == high) continue;
            double gamma = Quantum.SafeReciprocal((double)high - low);
            float[] map = maps[c] = new float[MapSize];
            for (int i = 0; i < map.Length; i++)
                map[i] = i < low ? 0f : i > high ? Quantum.Range : Quantum.ClampPixel(65535.0 * gamma * (i - low));
        }
        ApplyMaps(image, maps);
    }

    private static bool IsGray(Image image)
    {
        int ch = image.Channels;
        for (int y = 0; y < image.Height; y++)
            for (ReadOnlySpan<float> row = image.Row(y); row.Length >= ch; row = row[ch..])
                if (row[0] != row[1] || row[1] != row[2]) return false;
        return true;
    }

    /// <summary>ContrastImage(): a sigmoid on HSB brightness. Ignores the channel mask, as the original does.</summary>
    public static void Contrast(Image image, bool sharpen)
    {
        double sign = sharpen ? 1.0 : -1.0;
        int ch = image.Channels;
        bool gray = image.IsGray;
        RowParallel.For(image.Height, image.Stride * 16, y =>
        {
            for (Span<float> row = image.MutableRow(y); row.Length >= ch; row = row[ch..])
            {
                double r = row[0], g = gray ? r : row[1], b = gray ? r : row[2];
                double max = Math.Max(Math.Max(r, g), b), min = Math.Min(Math.Min(r, g), b);
                double brightness = Math.Abs(max) < Quantum.Epsilon ? 0.0 : Quantum.Scale * max;
                double target = brightness + 0.5 * sign * (0.5 * (Math.Sin(Math.PI * (brightness - 0.5)) + 1.0) - brightness);
                target = Quantum.Range * Math.Clamp(target, 0.0, 1.0);
                // HSB keeps hue and saturation, so each channel scales with brightness.
                double scale = brightness == 0.0 ? 0.0 : target / max;
                if (brightness == 0.0 || Math.Abs(max - min) < Quantum.Epsilon)
                {
                    row[0] = (float)target;
                    if (!gray) row[1] = row[2] = (float)target;
                    continue;
                }
                row[0] = Quantum.FromDouble(r * scale);
                row[1] = Quantum.FromDouble(g * scale);
                row[2] = Quantum.FromDouble(b * scale);
            }
        });
    }
}
