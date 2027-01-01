using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>-clut and -hald-clut.</summary>
public static class LookupTables
{
    private const int Bins = 65536;

    /// <summary>ClutImage(): each channel is looked up along the diagonal of <paramref name="clut"/>.</summary>
    public static void Clut(Image image, Image clut, InterpolateMethod method)
    {
        if (image.IsGray && !clut.IsGray) ColorspaceTransform.Assign(image, Colorspace.sRGB);
        int n = image.Channels, adjust = method == InterpolateMethod.Integer ? 0 : 1;
        float[] maps = ArrayPool<float>.Shared.Rent(n * Bins);
        RowParallel.ForRange(Bins, 40, (from, to) =>
        {
            for (int i = from; i < to; i++)
            {
                V p = Interpolation.SampleColor(clut, method, (double)i * ((double)clut.Width - adjust) / 65535.0,
                    (double)i * ((double)clut.Height - adjust) / 65535.0);
                for (int c = 0; c < n; c++) maps[c * Bins + i] = Quantum.FromDouble(p[c == image.AlphaIndex ? 4 : c]);
            }
        });
        HistogramOperations.ApplyMaps(image, maps, UpdateBits(image), shared: false);
        ArrayPool<float>.Shared.Return(maps);
    }

    /// <summary>The channels to change. -channel does not rule the blue of a gray image, which is written last.</summary>
    private static int UpdateBits(Image image) => PointMap.UpdateBits(image) | (image.IsGray ? 1 : 0);

    /// <summary>HaldClutImage(): r, g, b index a colour cube unrolled into <paramref name="hald"/>.</summary>
    public static void HaldClut(Image image, Image hald)
    {
        if (!image.HasAlpha || image.Attributes.AlphaTrait != AlphaTrait.Blend) AlphaChannel.Set(image, Quantum.Opaque);
        ColorspaceTransform.Assign(image, hald.Colorspace);
        int level = 2, length = Math.Min(hald.Width, hald.Height);
        while (level * level * level < length) level++;
        level *= level;
        double cube = (double)level * level, width = hald.Width, scale = Quantum.Scale * (level - 1.0);
        InterpolateMethod method = hald.Attributes.Interpolate;
        bool nearest = method == InterpolateMethod.Nearest;
        int n = image.Channels, bits = UpdateBits(image);
        RowParallel.ForRange(image.Height, (long)image.Width * 100, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int i = 0; i + n <= row.Length; i += n)
                {
                    Span<float> q = row.Slice(i, n);
                    double r = scale * q[0], g = r, b = r;
                    if (n >= 3) (g, b) = (scale * q[1], scale * q[2]);
                    double gf = Math.Floor(g), bf = Math.Floor(b);
                    double offset = r + level * gf + cube * bf;
                    double areaY = g - gf, areaZ = b - bf;
                    if (nearest) (areaY, areaZ) = (areaY < 0.5 ? 0.0 : 1.0, areaZ < 0.5 ? 0.0 : 1.0);
                    V low = AreaBlend(At(offset), At(offset + level), areaY);
                    offset += cube;
                    V high = AreaBlend(At(offset), At(offset + level), areaY);
                    V p = AreaBlend(low, high, areaZ);
                    if (bits == 0xF && n == 4 && image.HasAlpha)
                    {
                        q[0] = Quantum.FromDouble(p[0]);
                        q[1] = Quantum.FromDouble(p[1]);
                        q[2] = Quantum.FromDouble(p[2]);
                        q[3] = Quantum.FromDouble(p[4]);
                        continue;
                    }
                    for (int c = 0; c < n; c++)
                        if ((bits >> c & 1) != 0) q[c] = Quantum.FromDouble(p[c == image.AlphaIndex ? 4 : image.IsGray ? 2 : c]);
                }
            }
        });

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        V At(double offset)
        {
            double line = Math.Floor(offset / width);
            return Interpolation.SampleColor(hald, method, offset - line * width, line);
        }
    }

    /// <summary>CompositePixelInfoAreaBlend(): mixes two colours weighted by alpha and area.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V AreaBlend(V p, V q, double area)
    {
        double sa = Quantum.Scale * ((1.0 - area) * p[4]), da = Quantum.Scale * (area * q[4]);
        double sum = Math.Clamp(sa + da, 0.0, 1.0), gamma = Quantum.SafeReciprocal(sum);
        return (p * (gamma * sa) + q * (gamma * da)).WithElement(4, 65535.0 * sum);
    }
}
