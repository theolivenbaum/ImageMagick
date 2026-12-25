using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>EnhanceImage(): a weighted mean over 5x5 pixels of those that look like the one in the middle.</summary>
public static class EnhanceFilter
{
    private const int Size = 5, Lanes = 8;
    private const double Similar = 0.069;

    /// <summary>The weights of the window, row by row.</summary>
    private static ReadOnlySpan<double> Weights => [5, 8, 10, 8, 5, 8, 20, 40, 20, 8, 10, 40, 80, 40, 10, 8, 20, 40, 20, 8, 5, 8, 10, 8, 5];

    public static void Apply(Image image)
    {
        Image result = image.CloneEmpty(image.Width, image.Height);
        int channels = image.Channels;
        RowParallel.ForRange(image.Height, (long)image.Width * channels * Size * Size, (from, to) =>
        {
            int span = image.Width + Size - 1, plane = span + Lanes;
            float[] line = ArrayPool<float>.Shared.Rent(span * channels), planes = ArrayPool<float>.Shared.Rent(plane * channels * Size);
            float[] output = ArrayPool<float>.Shared.Rent((image.Width + Lanes) * channels);
            try
            {
                planes.AsSpan().Clear();
                for (int y = from - 2; y < from + 2; y++) Load(image, y, line, planes, plane);
                for (int y = from; y < to; y++)
                {
                    Load(image, y + 2, line, planes, plane);
                    for (int x = 0; x < image.Width; x += Lanes) Pixels(image, planes, plane, x, y, output);
                    Span<float> row = result.MutableRow(y);
                    for (int c = 0; c < channels; c++)
                    {
                        ReadOnlySpan<float> s = output.AsSpan(c * (image.Width + Lanes), image.Width);
                        for (int x = 0, i = c; x < s.Length && i < row.Length; x++, i += channels) row[i] = s[x];
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(line);
                ArrayPool<float>.Shared.Return(planes);
                ArrayPool<float>.Shared.Return(output);
            }
        });
        image.ReplacePixels(result);
    }

    private static int Slot(int y) => (y + Size) % Size;

    private static void Load(Image image, int y, float[] line, float[] planes, int plane)
    {
        int channels = image.Channels, span = image.Width + Size - 1;
        VirtualPixels.CopyRow(image, -2, y, span, line);
        for (int c = 0; c < channels; c++)
        {
            Span<float> d = planes.AsSpan((Slot(y) * channels + c) * plane, span);
            for (int x = 0, i = c; x < d.Length && i < line.Length; x++, i += channels) d[x] = line[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<double> At(float[] planes, int at) => Vector512.WidenLower(Vector256.Create((ReadOnlySpan<float>)planes.AsSpan(at, Lanes)).ToVector512());

    /// <summary>
    /// Lanes pixels. The five components each have a constant k in (k +- mean) * distance^2: 4 and + for red, 7 and - for green,
    /// 5 and - for the others.
    /// </summary>
    private static void Pixels(Image image, float[] planes, int plane, int x, int y, float[] output)
    {
        int channels = image.Channels, colors = image.ColorChannels;
        // Gray counts as three equal components: (4 + m) + (7 - m) + (5 - m).
        Vector512<double> red = Center(0), green = colors >= 3 ? Center(1) : red, blue = colors >= 3 ? Center(2) : red;
        Vector512<double> black = colors > 3 ? Center(3) : default, alpha = image.HasAlpha ? Center(colors) : default;
        Vector512<double> sumRed = default, sumGreen = default, sumBlue = default, sumBlack = default, total = default;
        // The original starts the sum of alpha at opaque.
        Vector512<double> sumAlpha = Vector512.Create((double)Quantum.Opaque);
        Vector512<double> limit = Vector512.Create(Similar);
        int k = 0;
        for (int v = -2; v <= 2; v++)
        {
            int row = Slot(y + v) * channels * plane + x;
            for (int u = 0; u < Size; u++, k++)
            {
                Vector512<double> r = At(planes, row + u), g = colors >= 3 ? At(planes, row + plane + u) : r, b = colors >= 3 ? At(planes, row + 2 * plane + u) : r;
                Vector512<double> d = Term(r, red, 4.0, 0.5) + Term(g, green, 7.0, -0.5) + Term(b, blue, 5.0, -0.5), a = default, n = default;
                if (colors > 3) d += Term(n = At(planes, row + 3 * plane + u), black, 5.0, -0.5);
                if (image.HasAlpha) d += Term(a = At(planes, row + colors * plane + u), alpha, 5.0, -0.5);
                Vector512<double> weight = Vector512.LessThan(d, limit) & Vector512.Create(Weights[k]);
                sumRed += weight * r;
                sumGreen += weight * g;
                sumBlue += weight * b;
                sumBlack += weight * n;
                sumAlpha += weight * a;
                total += weight;
            }
        }
        // The pixel in the middle always counts, unless it is not a number.
        Vector512<double> used = Vector512.GreaterThan(total, Vector512.Create(Quantum.Epsilon)), half = total * 0.5;
        int width = image.Width + Lanes;
        Store(0, sumRed, red);
        if (colors >= 3)
        {
            Store(1, sumGreen, green);
            Store(2, sumBlue, blue);
        }
        if (colors > 3) Store(3, sumBlack, black);
        if (image.HasAlpha) Store(colors, sumAlpha, alpha);

        Vector512<double> Center(int c) => At(planes, (Slot(y) * channels + c) * plane + x + 2);

        void Store(int c, Vector512<double> sum, Vector512<double> old)
            => Vector512.Narrow(Vector512.ConditionalSelect(used, (sum + half) / total, old), default).GetLower().CopyTo(output.AsSpan(c * width + x, Lanes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<double> Term(Vector512<double> value, Vector512<double> center, double constant, double sign)
    {
        Vector512<double> distance = Quantum.Scale * (value - center);
        return (Vector512.Create(constant) + sign * Quantum.Scale * (value + center)) * distance * distance;
    }

    /// <summary>CycleColormapImage(): moves every pixel some entries on in the colormap, which is made when there is none.</summary>
    public static void CycleColormap(Image image, long displacement, MagickSettings settings)
    {
        if (image.Attributes.StorageClass != StorageClass.Pseudo) ImageTypes.SetType(image, ImageType.Palette, settings);
        using Coders.IndexedImage? indexed = Coders.IndexedImage.ForWriter(image);
        if (indexed is null || image.Attributes.Colormap is not { Length: > 0 } map) return;
        int shift = (int)(displacement % map.Length), width = image.Width, channels = image.Channels;
        if (shift < 0) shift += map.Length;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<byte> indices = indexed.Indices.AsSpan(y * width, width);
            Span<float> row = image.MutableRow(y);
            foreach (byte index in indices)
            {
                image.SetPixel(row, map[(index + shift) % map.Length]);
                row = row[channels..];
            }
        }
    }
}
