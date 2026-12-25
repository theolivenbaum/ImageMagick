using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector128<float>;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// DXT1 and DXT5 blocks as coders/dds.c makes them (after libsquish). Single precision and the order of the operations
/// matter: the result must be the same bytes. Multiplications are fused with additions where a compiler for processors
/// with FMA does so in the original; other builds of the original differ in about one block of a thousand.
/// </summary>
internal static class DdsEncoder
{
    private static readonly V Grid = Vector128.Create(31f, 63f, 31f, 0f), GridInverse = Vector128.Create(1f / 31f, 1f / 63f, 1f / 31f, 0f);
    private static readonly V Half = Vector128.Create(0.5f);

    public static void Encode(Image image, IBufferWriter<byte> output, bool dxt5, bool cluster, bool weigh)
    {
        int size = dxt5 ? 16 : 8, across = (image.Width + 3) / 4, down = (image.Height + 3) / 4, row = across * size;
        int band = Math.Max(1, (1 << 20) / row);
        byte[] data = ArrayPool<byte>.Shared.Rent(band * row);
        try
        {
            for (int top = 0; top < down; top += band)
            {
                int rows = Math.Min(band, down - top);
                RowParallel.ForRange(rows, across * (cluster ? 20000L : 1000L), (from, to) =>
                {
                    byte[] colors = ArrayPool<byte>.Shared.Rent(across * 64);
                    for (int y = from; y < to; y++) EncodeRow(image, top + y, data.AsSpan(y * row, row), colors, dxt5, cluster, weigh);
                    ArrayPool<byte>.Shared.Return(colors);
                });
                output.Write(data.AsSpan(0, rows * row));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    private static void EncodeRow(Image image, int by, Span<byte> target, byte[] pixels, bool dxt5, bool cluster, bool weigh)
    {
        int width = image.Width, rows = Math.Min(4, image.Height - 4 * by), stride = (width + 3) / 4 * 16, size = dxt5 ? 16 : 8;
        for (int y = 0; y < rows; y++) SampleConversion.PackRow(image, 4 * by + y, pixels.AsSpan(y * stride, width * 4), SampleLayout.Rgba, SampleFormat.UInt8);
        Span<V> points = stackalloc V[16];
        Span<uint> colors = stackalloc uint[16];
        Span<float> weights = stackalloc float[16];
        Span<sbyte> map = stackalloc sbyte[16];
        Span<short> alphas = stackalloc short[16];
        Span<byte> indices = stackalloc byte[16];
        for (int bx = 0; 4 * bx < width; bx++, target = target[size..])
        {
            int columns = Math.Min(4, width - 4 * bx), count = 0, max5 = 0, max7 = 0, min5 = 255, min7 = 255;
            map.Fill(-1);
            alphas.Fill(-1);
            for (int y = 0; y < rows; y++)
            {
                ReadOnlySpan<byte> s = pixels.AsSpan(y * stride + 16 * bx, 16);
                for (int x = 0; x < columns; x++)
                {
                    uint color = BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * x)..]);
                    int alpha = 255;
                    if (dxt5)
                    {
                        alpha = (int)(color >> 24);
                        min7 = Math.Min(min7, alpha);
                        max7 = Math.Max(max7, alpha);
                        if (alpha != 0) min5 = Math.Min(min5, alpha);
                        if (alpha != 255) max5 = Math.Max(max5, alpha);
                    }
                    alphas[4 * y + x] = (short)alpha;
                    color &= 0xffffff;
                    float weight = weigh ? (alpha + 1) / 256f : 1f;
                    int i = 0;
                    while (i < count && colors[i] != color) i++;
                    if (i == count)
                    {
                        colors[count] = color;
                        weights[count++] = 0;
                    }
                    weights[i] += weight;
                    map[4 * y + x] = (sbyte)i;
                }
            }
            for (int i = 0; i < count; i++)
            {
                uint c = colors[i];
                points[i] = Vector128.Create((c & 255) / 255f, (c >> 8 & 255) / 255f, (c >> 16) / 255f, MathF.Sqrt(weights[i]));
            }
            Span<byte> t = target;
            if (dxt5)
            {
                Alphas(alphas, min5, max5, min7, max7, t);
                t = t[8..];
            }
            V start = V.Zero, end = V.Zero;
            if (count == 1) SingleColor(colors[0], map, indices, out start, out end);
            else
            {
                V axis = Principal(points[..count]);
                if (cluster) ClusterFit(points[..count], map, axis, ref start, ref end, indices);
                else RangeFit(points[..count], map, axis, ref start, ref end, indices);
            }
            Indices(start, end, indices, t);
        }
    }

    private static void Alphas(ReadOnlySpan<short> alphas, int min5, int max5, int min7, int max7, Span<byte> t)
    {
        Span<byte> index5 = stackalloc byte[16], index7 = stackalloc byte[16];
        FixRange(ref min5, ref max5, 5);
        int error5 = Fit(min5, max5, 5, alphas, index5);
        FixRange(ref min7, ref max7, 7);
        if (Fit(min7, max7, 7, alphas, index7) < error5)
        {
            for (int i = 0; i < 16; i++) index5[i] = (byte)(index7[i] switch { 0 => 1, 1 => 0, var v => 9 - v });
            (min5, max5) = (max7, min7);
        }
        ulong bits = 0;
        for (int i = 15; i >= 0; i--) bits = bits << 3 | index5[i];
        BinaryPrimitives.WriteUInt64LittleEndian(t, bits << 16 | (uint)max5 << 8 | (uint)min5);

        static void FixRange(ref int min, ref int max, int steps)
        {
            if (min > max) min = max;
            if (max - min < steps) max = Math.Min(min + steps, 255);
            if (max - min < steps) min = Math.Max(0, max - steps);
        }

        static int Fit(int min, int max, int steps, ReadOnlySpan<short> alphas, Span<byte> indices)
        {
            Span<int> codes = stackalloc int[8];
            codes.Clear();
            (codes[0], codes[1]) = (min, max);
            for (int i = 1; i < steps; i++) codes[i + 1] = ((steps - i) * min + i * max) / steps;
            // With seven steps both of these are overwritten above by the interpolated values in the original as well.
            if (steps == 5) (codes[6], codes[7]) = (0, 255);
            int error = 0;
            for (int i = 0; i < 16; i++)
            {
                indices[i] = 0;
                if (alphas[i] < 0) continue;
                int least = int.MaxValue;
                for (int j = 0; j < 8; j++)
                {
                    int d = alphas[i] - codes[j];
                    if (d * d >= least) continue;
                    least = d * d;
                    indices[i] = (byte)j;
                }
                error += least;
            }
            return error;
        }
    }

    private static void Remap(ReadOnlySpan<sbyte> map, ReadOnlySpan<byte> source, Span<byte> target)
    {
        for (int i = 0; i < 16; i++) target[i] = map[i] < 0 ? (byte)3 : source[map[i]];
    }

    private static void SingleColor(uint color, ReadOnlySpan<sbyte> map, Span<byte> indices, out V start, out V end)
    {
        start = end = V.Zero;
        int least = int.MaxValue, r = 6 * (int)(color & 255), g = 6 * (int)(color >> 8 & 255), b = 6 * (int)(color >> 16);
        byte index = 0;
        ReadOnlySpan<byte> five = DdsTables.Lookup5, six = DdsTables.Lookup6;
        for (int i = 0; i < 2; i++, r += 3, g += 3, b += 3)
        {
            int error = five[r + 2] * five[r + 2] + six[g + 2] * six[g + 2] + five[b + 2] * five[b + 2];
            if (error > least) continue;
            start = Vector128.Create(five[r] / 31f, six[g] / 63f, five[b] / 31f, 0);
            end = Vector128.Create(five[r + 1] / 31f, six[g + 1] / 63f, five[b + 1] / 31f, 0);
            index = (byte)(2 * i);
            least = error;
        }
        Span<byte> all = stackalloc byte[16];
        all.Fill(index);
        Remap(map, all, indices);
    }

    private static int To565(V p)
    {
        return Limit(31f * p[0], 31) << 11 | Limit(63f * p[1], 63) << 5 | Limit(31f * p[2], 31);

        static int Limit(float v, int limit) => !(v > 0) ? 0 : v >= limit ? limit : (int)(v + 0.5f);
    }

    private static void Indices(V start, V end, ReadOnlySpan<byte> indices, Span<byte> t)
    {
        int a = To565(start), b = To565(end);
        uint bits = 0, flip = a < b ? 1u : 0;
        if (a != b) for (int i = 15; i >= 0; i--) bits = bits << 2 | (indices[i] ^ flip) & 3;
        if (a < b) (a, b) = (b, a);
        BinaryPrimitives.WriteUInt16LittleEndian(t, (ushort)a);
        BinaryPrimitives.WriteUInt16LittleEndian(t[2..], (ushort)b);
        BinaryPrimitives.WriteUInt32LittleEndian(t[4..], bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Dot(V a, V b) => MathF.FusedMultiplyAdd(a[2], b[2], MathF.FusedMultiplyAdd(a[0], b[0], a[1] * b[1]));

    /// <summary>ComputeWeightedCovariance() and ComputePrincipleComponent(): the main axis of the colours.</summary>
    private static V Principal(ReadOnlySpan<V> points)
    {
        float total = 0;
        V center = V.Zero;
        foreach (V p in points)
        {
            total += p[3];
            center = Fused(p, Vector128.Create(p[3]), center);
        }
        if (total > 1.192092896e-07F) center /= Vector128.Create(total);
        V row0 = V.Zero, row1 = V.Zero;
        float zz = 0;
        foreach (V p in points)
        {
            V a = p - center, b = Vector128.Create(p[3]) * a;
            row0 = Fused(Vector128.Create(a[0]), b, row0);
            row1 = Fused(Vector128.Create(a[1]), b, row1);
            zz = MathF.FusedMultiplyAdd(a[2], b[2], zz);
        }
        float xy = row0[1], xz = row0[2], yz = row1[2];
        row0 = row0.WithElement(3, 0);
        row1 = Vector128.Create(xy, row1[1], yz, 0);
        V row2 = Vector128.Create(xz, yz, zz, 0), v = Vector128.Create(1f);
        for (int i = 0; i < 8; i++)
        {
            V w = row0 * Vector128.Create(v[0]);
            w = Fused(row1, Vector128.Create(v[1]), w);
            w = Fused(row2, Vector128.Create(v[2]), w);
            v = w * Vector128.Create((float)Quantum.SafeReciprocal(Math.Max(w[0], Math.Max(w[1], w[2]))));
        }
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Fused(V a, V b, V c) => Vector128.FusedMultiplyAdd(a, b, c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Snap(V p) => Vector128.Truncate(Fused(Grid, Vector128.Min(Vector128.Create(1f), Vector128.Max(V.Zero, p)), Half)) * GridInverse;

    private static void RangeFit(ReadOnlySpan<V> points, ReadOnlySpan<sbyte> map, V axis, ref V start, ref V end, Span<byte> indices)
    {
        start = end = points[0];
        float min = Dot(points[0], axis), max = min;
        for (int i = 1; i < points.Length; i++)
        {
            float v = Dot(points[i], axis);
            if (v < min) (start, min) = (points[i], v);
            else if (v > max) (end, max) = (points[i], v);
        }
        start = Snap(start);
        end = Snap(end);
        V two = Vector128.Create(2f / 3f), one = Vector128.Create(1f / 3f), code2 = Fused(start, two, end * one), code3 = Fused(start, one, end * two);
        Span<byte> closest = stackalloc byte[16];
        for (int i = 0; i < points.Length; i++)
        {
            V p = points[i], d0 = p - start, d1 = p - end, d2 = p - code2, d3 = p - code3;
            float best = 1e+37f;
            byte at = 0;
            float d = Dot(d0, d0);
            if (d < best) (best, at) = (d, 0);
            d = Dot(d1, d1);
            if (d < best) (best, at) = (d, 1);
            d = Dot(d2, d2);
            if (d < best) (best, at) = (d, 2);
            d = Dot(d3, d3);
            if (d < best) at = 3;
            closest[i] = at;
        }
        Remap(map, closest, indices);
    }

    private static bool Order(ReadOnlySpan<V> points, V axis, Span<V> weighted, ref V sum, Span<byte> order, int iteration)
    {
        Span<float> dots = stackalloc float[16];
        Span<byte> o = order.Slice(16 * iteration, points.Length);
        for (int i = 0; i < points.Length; i++)
        {
            float d = Dot(points[i], axis);
            int j = i;
            for (; j > 0 && d < dots[j - 1]; j--) (dots[j], o[j]) = (dots[j - 1], o[j - 1]);
            (dots[j], o[j]) = (d, (byte)i);
        }
        for (int i = 0; i < iteration; i++) if (o.SequenceEqual(order.Slice(16 * i, points.Length))) return false;
        sum = V.Zero;
        for (int i = 0; i < o.Length; i++)
        {
            V p = points[o[i]];
            V w = Vector128.Create(p[3]) * p.WithElement(3, 1f);
            weighted[i] = w;
            sum += w;
        }
        return true;
    }

    private static void ClusterFit(ReadOnlySpan<V> points, ReadOnlySpan<sbyte> map, V axis, ref V start, ref V end, Span<byte> indices)
    {
        V oneThird = Vector128.Create(1f / 3f, 1f / 3f, 1f / 3f, 1f / 9f), twoThirds = Vector128.Create(2f / 3f, 2f / 3f, 2f / 3f, 4f / 9f);
        V twoNinths = Vector128.Create(2f / 9f), two = Vector128.Create(2f), sum = V.Zero;
        Span<V> w = stackalloc V[16];
        Span<byte> order = stackalloc byte[128], unordered = stackalloc byte[16];
        order.Clear();
        int count = points.Length, bestI = 0, bestJ = 0, bestK = 0, bestIteration = 0;
        float bestError = 1e+37f;
        Order(points, axis, w, ref sum, order, 0);
        for (int iteration = 0; ;)
        {
            V part0 = V.Zero;
            for (int i = 0; i < count; i++)
            {
                V part1 = V.Zero;
                for (int j = i; ; j++)
                {
                    V part2 = j == 0 ? w[0] : V.Zero;
                    for (int k = j == 0 ? 1 : j; ; k++)
                    {
                        V part3 = sum - part2 - part1 - part0;
                        V alphax = Fused(part2, oneThird, Fused(part1, twoThirds, part0)), betax = Fused(part1, oneThird, Fused(part2, twoThirds, part3));
                        V alpha2 = Vector128.Create(alphax[3]), beta2 = Vector128.Create(betax[3]);
                        V alphaBeta = twoNinths * Vector128.Create((part1 + part2)[3]);
                        V factor = Vector128.Create(1f) / Fused(alpha2, beta2, -(alphaBeta * alphaBeta));
                        V a = Snap(Fused(alphax, beta2, -(betax * alphaBeta)) * factor), b = Snap(Fused(betax, alpha2, -(alphax * alphaBeta)) * factor);
                        V e1 = Fused(b * b, beta2, a * a * alpha2);
                        V e2 = Fused(-b, betax, Fused(a * b, alphaBeta, -(a * alphax)));
                        e2 = Fused(two, e2, e1);
                        float error = e2[0] + e2[1] + e2[2];
                        if (error < bestError) (start, end, bestError, bestI, bestJ, bestK, bestIteration) = (a, b, error, i, j, k, iteration);
                        if (k == count) break;
                        part2 += w[k];
                    }
                    if (j == count) break;
                    part1 += w[j];
                }
                part0 = w[i] + part0;
            }
            if (bestIteration != iteration || ++iteration == 8 || !Order(points, end - start, w, ref sum, order, iteration)) break;
        }
        ReadOnlySpan<byte> o = order[(16 * bestIteration)..];
        for (int i = 0; i < count; i++) unordered[o[i]] = (byte)(i < bestI ? 0 : i < bestJ ? 2 : i < bestK ? 3 : 1);
        Remap(map, unordered, indices);
    }
}
