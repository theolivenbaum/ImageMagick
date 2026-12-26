// Horizontal upscaling of AV1, after dav1d's mc_tmpl.c and decode.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Av1;

/// <summary>Superresolution: frames that are coded with fewer columns get their full width before restoration.</summary>
internal static class Av1Superres
{
    private static readonly short[] s_filter = BuildFilter();

    private static short[] BuildFilter()
    {
        var f = new short[Av1Tables.ResizeFilter.Length];
        for (int i = 0; i < f.Length; i++) f[i] = (short)-Av1Tables.ResizeFilter[i];
        return f;
    }

    /// <summary>
    /// Upscales a row of <paramref name="w"/> decoded samples. The plane is <paramref name="from"/> samples wide without the
    /// rounding to whole blocks.
    /// </summary>
    internal static void Row(ReadOnlySpan<ushort> s, int w, int from, Span<ushort> d, int max)
    {
        int step = ((from << 14) + (d.Length >> 1)) / d.Length, error = d.Length * step - (from << 14);
        int x0 = (-((d.Length - from) << 13) + (d.Length >> 1)) / d.Length + 128 - error / 2 & 0x3FFF;
        Span<ushort> edge = stackalloc ushort[8];
        int at = -1, phase = x0;
        for (int x = 0; x < d.Length; x++)
        {
            ReadOnlySpan<short> f = s_filter.AsSpan((phase >> 8) * 8, 8);
            Vector128<ushort> v;
            if (at - 3 >= 0 && at + 5 <= w) v = Vector128.Create(s.Slice(at - 3, 8));
            else
            {
                for (int k = 0; k < 8; k++) edge[k] = s[Math.Clamp(at - 3 + k, 0, w - 1)];
                v = Vector128.Create<ushort>(edge);
            }
            int sum = Vector128.Sum(Av1Vectors.MultiplyAddPairs(v.AsInt16(), Vector128.Create(f)));
            d[x] = (ushort)Math.Clamp((sum + 64) >> 7, 0, max);
            phase += step;
            at += phase >> 14;
            phase &= 0x3FFF;
        }
    }

    /// <summary>Upscales rows [from, to) of all planes; both pictures have the same height.</summary>
    internal static void Run(Av1Frame f, Av1Picture source, Av1Picture target, int y4, int rows4)
    {
        for (int p = 0; p < source.PlaneCount; p++)
        {
            int sx = p == 0 ? 0 : f.Sx, sy = p == 0 ? 0 : f.Sy;
            int last = Math.Min((y4 + rows4) * 4 >> sy, target.PlaneHeight(p));
            for (int y = y4 * 4 >> sy; y < last; y++)
                Row(source.Planes[p].AsSpan(source.Origins[p] + y * source.Strides[p]), f.Width4 * 4 >> sx, f.Header.Width + sx >> sx,
                    target.Row(p, y), (1 << source.BitDepth) - 1);
        }
    }
}
