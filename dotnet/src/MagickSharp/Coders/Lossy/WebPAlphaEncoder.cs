using System.Buffers;
using System.Numerics.Tensors;

namespace MagickSharp.Coders.Lossy;

/// <summary>Codes the alpha plane of lossy images; port of enc/alpha_enc.c, utils/filters_utils.c and utils/quant_levels_utils.c.</summary>
internal static class WebPAlphaEncoder
{
    private const int None = 0, Horizontal = 1, Vertical = 2, Gradient = 3;

    /// <summary>Returns the payload of an ALPH chunk.</summary>
    internal static byte[] Encode(ReadOnlySpan<byte> source, int width, int height, WebPConfig config)
    {
        if (config.AlphaCompression > 1) throw new MagickException("unable to encode image file: invalid WebP options");
        int size = width * height;
        byte[] alpha = ArrayPool<byte>.Shared.Rent(size), filtered = ArrayPool<byte>.Shared.Rent(size);
        uint[] argb = ArrayPool<uint>.Shared.Rent(size);
        source[..size].CopyTo(alpha);
        int quality = config.AlphaQuality;
        bool reduced = quality < 100;
        if (reduced) QuantizeLevels(alpha.AsSpan(0, size), quality <= 70 ? 2 + quality / 5 : 16 + (quality - 70) * 8);

        byte[]? best = null;
        for (int filter = 0, map = FilterMap(alpha.AsSpan(0, size), width, height, config); map != 0; filter++, map >>= 1)
        {
            if ((map & 1) == 0) continue;
            Filter(filter, alpha, width, height, filtered);
            byte[] data = EncodeFiltered(filtered.AsSpan(0, size), argb.AsMemory(0, size), width, height, config, filter << 2 | (reduced ? 1 << 4 : 0));
            if (best == null || data.Length < best.Length) best = data;
        }
        ArrayPool<uint>.Shared.Return(argb);
        ArrayPool<byte>.Shared.Return(filtered);
        ArrayPool<byte>.Shared.Return(alpha);
        return best!;
    }

    private static byte[] EncodeFiltered(ReadOnlySpan<byte> plane, Memory<uint> argb, int width, int height, WebPConfig config, int header)
    {
        byte[] result;
        if (config.AlphaCompression != 0)
        {
            Span<uint> pixels = argb.Span;
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (uint)plane[i] << 8;
            int effort = config.Method, quality = config.AlphaQuality == 100 && effort == 6 ? 100 : 8 * effort;
            using Vp8LBitWriter writer = new(plane.Length / 8);
            Vp8LEncoder.EncodeStream(writer, argb, width, height, new Vp8LEncoder.Options(quality, effort, Exact: true, UseCache: false));
            ReadOnlySpan<byte> data = writer.Finish();
            if (data.Length <= plane.Length)
            {
                result = new byte[data.Length + 1];
                data.CopyTo(result.AsSpan(1));
                result[0] = (byte)(header | 1);
                return result;
            }
        }
        result = new byte[plane.Length + 1];
        plane.CopyTo(result.AsSpan(1));
        result[0] = (byte)header;
        return result;
    }

    /// <summary>Bit mask of the filters to try.</summary>
    private static int FilterMap(ReadOnlySpan<byte> alpha, int width, int height, WebPConfig config)
    {
        if (config.AlphaCompression == 0 || config.AlphaFiltering == 0) return 1 << None;
        if (config.AlphaFiltering > 1) return 15;
        Span<bool> used = stackalloc bool[256];
        used.Clear();
        foreach (byte a in alpha) used[a] = true;
        int colours = used.Count(true);
        int map = 1 << (colours <= 16 ? None : EstimateFilter(alpha, width, height));
        return config.Method > 3 || colours > 192 ? map | 1 << None : map;
    }

    private static int EstimateFilter(ReadOnlySpan<byte> alpha, int width, int height)
    {
        Span<int> bins = stackalloc int[4];
        bins.Clear();
        for (int y = 2; y < height - 1; y += 2)
        {
            ReadOnlySpan<byte> row = alpha.Slice(y * width, width), above = alpha.Slice((y - 1) * width, width);
            int mean = row[0];
            for (int x = 2; x < width - 1; x += 2)
            {
                int p = row[x];
                bins[None] |= 1 << (Math.Abs(p - mean) >> 4);
                bins[Horizontal] |= 1 << (Math.Abs(p - row[x - 1]) >> 4);
                bins[Vertical] |= 1 << (Math.Abs(p - above[x]) >> 4);
                bins[Gradient] |= 1 << (Math.Abs(p - Math.Clamp(row[x - 1] + above[x] - above[x - 1], 0, 255)) >> 4);
                mean = (3 * mean + p + 2) >> 2;
            }
        }
        int best = None, bestScore = int.MaxValue;
        for (int filter = None; filter <= Gradient; filter++)
        {
            int score = 0;
            for (int i = 0; i < 16; i++) if ((bins[filter] >> i & 1) != 0) score += i;
            if (score < bestScore) (best, bestScore) = (filter, score);
        }
        return best;
    }

    private static void Filter(int filter, ReadOnlySpan<byte> source, int width, int height, Span<byte> target)
    {
        if (filter == None)
        {
            source[..(width * height)].CopyTo(target);
            return;
        }
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = source.Slice(y * width, width);
            Span<byte> result = target.Slice(y * width, width);
            if (y == 0 || filter == Horizontal)
            {
                result[0] = (byte)(row[0] - (y == 0 ? 0 : source[(y - 1) * width]));
                TensorPrimitives.Subtract(row[1..], row[..^1], result[1..]);
                continue;
            }
            ReadOnlySpan<byte> above = source.Slice((y - 1) * width, width);
            if (filter == Vertical)
            {
                TensorPrimitives.Subtract(row, above, result);
                continue;
            }
            result[0] = (byte)(row[0] - above[0]);
            for (int x = 1; x < width; x++) result[x] = (byte)(row[x] - Math.Clamp(row[x - 1] + above[x] - above[x - 1], 0, 255));
        }
    }

    /// <summary>Reduces the number of different values by k-means.</summary>
    private static void QuantizeLevels(Span<byte> data, int levels)
    {
        int[] frequency = new int[256], slots = new int[256];
        foreach (byte b in data) frequency[b]++;
        if (256 - frequency.AsSpan().Count(0) <= levels) return;
        int min = Array.FindIndex(frequency, f => f > 0), max = Array.FindLastIndex(frequency, f => f > 0);
        double[] centers = new double[256], sums = new double[256], counts = new double[256];
        for (int i = 0; i < levels; i++) centers[i] = min + (double)(max - min) * i / (levels - 1);
        double last = 1e38;
        for (int pass = 0; pass < 6; pass++)
        {
            Array.Clear(sums);
            Array.Clear(counts);
            for (int s = min, slot = 0; s <= max; s++)
            {
                while (slot < levels - 1 && 2 * s > centers[slot] + centers[slot + 1]) slot++;
                sums[slot] += (double)s * frequency[s];
                counts[slot] += frequency[s];
                slots[s] = slot;
            }
            for (int slot = 1; slot < levels - 1; slot++) if (counts[slot] > 0) centers[slot] = sums[slot] / counts[slot];
            double error = 0;
            for (int s = min; s <= max; s++)
            {
                double e = s - centers[slots[s]];
                error += frequency[s] * e * e;
            }
            if (last - error < 1e-4 * data.Length) break;
            last = error;
        }
        byte[] map = new byte[256];
        for (int s = min; s <= max; s++) map[s] = (byte)(centers[slots[s]] + 0.5);
        foreach (ref byte b in data) b = map[b];
    }
}
