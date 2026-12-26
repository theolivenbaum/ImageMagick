using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public enum StatisticType
{
    Undefined, Gradient, Maximum, Mean, Median, Minimum, Mode, NonPeak, RootMeanSquare, StandardDeviation, Contrast,
    // Option alias.
    RMS = RootMeanSquare,
}

internal static partial class BuiltinOperators
{
    static partial void RegisterStatistic(OperatorTable table)
    {
        table.Each("-statistic", 2, static (image, a) => StatisticOption(image, OptionParser.Enum<StatisticType>(a[0]), a[1]));
        table.Each("-median", 1, static (image, a) => StatisticOption(image, StatisticType.Median, a[0]));
        table.Each("-mode", 1, static (image, a) => StatisticOption(image, StatisticType.Mode, a[0]));
        table.Each("-noise", 1, static (image, a) => StatisticOption(image, StatisticType.NonPeak, a[0]));
    }

    private static void StatisticOption(Image image, StatisticType type, string geometry)
    {
        GeometryFlags f = RequireFlags(geometry, GeometryFlags.Rho, out GeometryInfo g);
        if ((f & GeometryFlags.Sigma) == 0) g.Sigma = g.Rho;
        if (!(g.Rho is >= 0 and < int.MaxValue && g.Sigma is >= 0 and < int.MaxValue))
            throw new MagickException($"invalid argument '{geometry}'");
        Statistic.Apply(image, type, (int)g.Rho, (int)g.Sigma);
    }
}

/// <summary>StatisticImage() of MagickCore/statistic.c: replaces each sample by a statistic of its neighbourhood.</summary>
public static class Statistic
{
    /// <summary>
    /// Applies the statistic over a window of <paramref name="width"/> x <paramref name="height"/> pixels centred on each
    /// pixel. Sizes below 1 count as 1.
    /// </summary>
    public static void Apply(Image image, StatisticType type, int width, int height)
    {
        if (MetaPlanes.Split(image, plane => Apply(plane, type, width, height))) return;
        (width, height) = (Math.Max(width, 1), Math.Max(height, 1));
        if ((long)(image.Width + (long)width) * height * image.Channels > Array.MaxLength)
            throw new MagickException($"statistic window {width}x{height} is too large");
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        bool ranked = type is StatisticType.Median or StatisticType.Mode or StatisticType.NonPeak;
        long cost = (long)image.Stride * (ranked ? height * 4L + 8 : (width + height) / 4 + 1);
        RowParallel.ForRange(image.Height, cost, (from, to) =>
        {
            switch (type)
            {
                case StatisticType.Median or StatisticType.Mode or StatisticType.NonPeak:
                    Ranked(image, result, type, width, height, update, from, to);
                    break;
                case StatisticType.Contrast or StatisticType.Gradient or StatisticType.Maximum or StatisticType.Minimum:
                    Extremes(image, result, type, width, height, from, to);
                    break;
                default:
                    Sums(image, result, type, width, height, from, to);
                    break;
            }
            if (ranked || !update.Contains(false)) return;
            for (int y = from; y < to; y++) Convolution.RestoreChannels(image.Row(y), result.MutableRow(y), update);
        });
        if (image.Masks?.Write is { } mask) KeepWritable(image, result, mask);
        image.ReplacePixels(result);
    }

    /// <summary>The original leaves the pixels alone that a write mask does not protect, whether masks are active or not.</summary>
    private static void KeepWritable(Image image, Image result, float[] mask)
        => RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y), m = mask.AsSpan(y * image.Width, image.Width);
            Span<float> d = result.MutableRow(y);
            for (int x = 0, i = 0; x < m.Length; x++, i += image.Channels)
                if (m[x] <= Quantum.Range / 2) s.Slice(i, image.Channels).CopyTo(d[i..]);
        });

    private static void Extremes(Image image, Image result, StatisticType type, int width, int height, int from, int to)
    {
        const int lanes = 16;
        int ch = image.Channels, stride = image.Stride, padded = stride + (width - 1) * ch + lanes;
        using KernelRows<float> rows = new(image, width + 1, height, width / 2, height / 2);
        float[] scratch = ArrayPool<float>.Shared.Rent(2 * padded);
        Span<float> low = scratch.AsSpan(0, padded), high = scratch.AsSpan(padded, padded);
        for (int y = from; y < to; y++)
        {
            rows.MoveTo(y);
            // Down each column of the window, then across.
            ReadOnlySpan<float> first = rows.Ring.Slice(rows.RowStart(y, 0), padded);
            first.CopyTo(low);
            first.CopyTo(high);
            for (int v = 1; v < height; v++)
            {
                ReadOnlySpan<float> r = rows.Ring.Slice(rows.RowStart(y, v), padded);
                for (int i = 0; i <= padded - lanes; i += lanes)
                {
                    Vector512<float> s = Vector512.Create(r[i..]);
                    Vector512.MinNative(s, Vector512.Create<float>(low[i..])).CopyTo(low[i..]);
                    Vector512.MaxNative(s, Vector512.Create<float>(high[i..])).CopyTo(high[i..]);
                }
                for (int i = padded & -lanes; i < padded; i++)
                {
                    if (r[i] < low[i]) low[i] = r[i];
                    if (r[i] > high[i]) high[i] = r[i];
                }
            }
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < stride; x += lanes)
            {
                Vector512<float> min = Vector512.Create<float>(low[x..]), max = Vector512.Create<float>(high[x..]);
                for (int u = 1; u < width; u++)
                {
                    min = Vector512.MinNative(Vector512.Create<float>(low[(x + u * ch)..]), min);
                    max = Vector512.MaxNative(Vector512.Create<float>(high[(x + u * ch)..]), max);
                }
                Vector512<float> v = type switch
                {
                    StatisticType.Minimum => min,
                    StatisticType.Maximum => max,
                    StatisticType.Gradient => Vector512.Abs(max - min),
                    _ => Contrast(min, max),
                };
                if (stride - x >= lanes) v.CopyTo(d[x..]);
                else for (int i = 0; x + i < stride; i++) d[x + i] = v[i];
            }
        }
        ArrayPool<float>.Shared.Return(scratch);
    }

    private static Vector512<float> Contrast(Vector512<float> min, Vector512<float> max)
    {
        (Vector512<double> minLow, Vector512<double> minHigh) = Vector512.Widen(min);
        (Vector512<double> maxLow, Vector512<double> maxHigh) = Vector512.Widen(max);
        return Vector512.Narrow(Contrast(minLow, maxLow), Contrast(minHigh, maxHigh));
    }

    private static Vector512<double> Contrast(Vector512<double> min, Vector512<double> max)
    {
        // The sign of the saturated reciprocal does not matter under the absolute value.
        Vector512<double> sum = Vector512.Max(Vector512.Abs(max + min), Vector512.Create(Quantum.Epsilon));
        return Vector512.Create((double)Quantum.Range) * Vector512.Abs((max - min) / sum);
    }

    private static void Sums(Image image, Image result, StatisticType type, int width, int height, int from, int to)
    {
        const int lanes = 8;
        int ch = image.Channels, stride = image.Stride, padded = stride + (width - 1) * ch + lanes;
        bool squares = type is StatisticType.RootMeanSquare or StatisticType.StandardDeviation;
        using KernelRows<double> rows = new(image, width + 1, height, width / 2, height / 2);
        double[] scratch = ArrayPool<double>.Shared.Rent(2 * padded);
        Span<double> sums = scratch.AsSpan(0, padded), powers = scratch.AsSpan(padded, padded);
        Vector512<double> area = Vector512.Create((double)width * height);
        // Additions run in the original's order: rounding decides what remains of a deviation near zero.
        for (int y = from; y < to; y++)
        {
            rows.MoveTo(y);
            sums.Clear();
            powers.Clear();
            for (int v = 0; v < height; v++)
            {
                ReadOnlySpan<double> r = rows.Ring.Slice(rows.RowStart(y, v), padded);
                for (int i = 0; i <= padded - lanes; i += lanes)
                {
                    Vector512<double> s = Vector512.Create(r[i..]);
                    (Vector512.Create<double>(sums[i..]) + s).CopyTo(sums[i..]);
                    if (squares) (Vector512.Create<double>(powers[i..]) + s * s).CopyTo(powers[i..]);
                }
                for (int i = padded & -lanes; i < padded; i++)
                {
                    sums[i] += r[i];
                    powers[i] += r[i] * r[i];
                }
            }
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < stride; x += lanes)
            {
                Vector512<double> sum = Vector512<double>.Zero, power = Vector512<double>.Zero;
                for (int u = 0; u < width; u++)
                {
                    sum += Vector512.Create<double>(sums[(x + u * ch)..]);
                    if (squares) power += Vector512.Create<double>(powers[(x + u * ch)..]);
                }
                Vector512<double> v = type switch
                {
                    StatisticType.RootMeanSquare => Vector512.Sqrt(power / area),
                    StatisticType.StandardDeviation => Vector512.Sqrt(power / area - sum / area * sum / area),
                    _ => sum / area,
                };
                v &= Vector512.Equals(v, v);
                Vector256<float> f = Vector512.Narrow(v, v).GetLower();
                if (stride - x >= lanes) f.CopyTo(d[x..]);
                else for (int i = 0; x + i < stride; i++) d[x + i] = f[i];
            }
        }
        ArrayPool<double>.Shared.Return(scratch);
    }

    private static void Ranked(Image image, Image result, StatisticType type, int width, int height, ReadOnlySpan<bool> update,
        int from, int to)
    {
        int ch = image.Channels, padded = image.Width + width;
        // Ring of rows, one plane of 16-bit levels per channel.
        int plane = padded, rowLength = plane * ch;
        ushort[] ring = ArrayPool<ushort>.Shared.Rent(checked(rowLength * height));
        float[] line = ArrayPool<float>.Shared.Rent(rowLength);
        if (!Windows.TryTake(out RankWindow? window)) window = new();
        int next = from - height / 2;
        bool random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random;
        for (int y = from; y < to; y++)
        {
            if (random) next = y - height / 2; // every window gets pixels of its own
            for (int last = y - height / 2 + height; next < last; next++)
            {
                VirtualPixels.CopyRow(image, -(width / 2), next, padded, line);
                Span<ushort> r = ring.AsSpan(Modulo(next, height) * rowLength, rowLength);
                for (int c = 0; c < ch; c++)
                    for (int x = 0, i = c; x < plane; x++, i += ch) r[c * plane + x] = Quantum.ToUInt16(line[i]);
            }
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = result.MutableRow(y);
            for (int c = 0; c < ch; c++)
            {
                if (!update[c])
                {
                    for (int i = c; i < d.Length; i += ch) d[i] = s[i];
                    continue;
                }
                for (int v = 0; v < height; v++)
                    foreach (ushort q in ring.AsSpan(v * rowLength + c * plane, width)) window.Add(q);
                int half = width * height >> 1;
                for (int x = 0; ; x++)
                {
                    d[x * ch + c] = type switch
                    {
                        StatisticType.Median => window.Median(half),
                        StatisticType.Mode => window.Mode(),
                        _ => window.NonPeak(half),
                    };
                    if (x + 1 == image.Width) break;
                    for (int i = c * plane + x; i < rowLength * height; i += rowLength)
                    {
                        window.Add(ring[i + width]);
                        window.Remove(ring[i]);
                    }
                }
                for (int v = 0; v < height; v++)
                    foreach (ushort q in ring.AsSpan(v * rowLength + c * plane + image.Width - 1, width)) window.Remove(q);
            }
        }
        ArrayPool<float>.Shared.Return(line);
        ArrayPool<ushort>.Shared.Return(ring);
        // Every sample added was removed again, so it is empty.
        Windows.Add(window);
    }

    private static readonly ConcurrentBag<RankWindow> Windows = [];

    private static int Modulo(int a, int n)
    {
        int r = a % n;
        return r < 0 ? r + n : r;
    }

    /// <summary>
    /// A multiset of 16-bit levels that follows its median. Two levels of occupancy bits find the neighbouring level in
    /// constant time, where the original walks a skip list.
    /// </summary>
    private sealed class RankWindow
    {
        private const int Levels = 65536;
        private readonly int[] _counts = new int[Levels];
        private readonly ulong[] _occupied = new ulong[Levels / 64], _summary = new ulong[Levels / 4096];
        /// <summary>Number of levels that occur exactly n times, by n; sized on demand.</summary>
        private int[] _frequency = new int[64];
        private int _highest, _median, _below;

        public void Add(ushort level)
        {
            int n = _counts[level]++;
            if (n == 0)
            {
                _occupied[level >> 6] |= 1UL << level;
                _summary[level >> 12] |= 1UL << (level >> 6);
            }
            else
            {
                _frequency[n]--;
            }
            if (n + 1 >= _frequency.Length) Array.Resize(ref _frequency, _frequency.Length * 2);
            _frequency[n + 1]++;
            if (n + 1 > _highest) _highest = n + 1;
            if (level < _median) _below++;
        }

        public void Remove(ushort level)
        {
            int n = --_counts[level];
            _frequency[n + 1]--;
            if (n == 0)
            {
                if ((_occupied[level >> 6] &= ~(1UL << level)) == 0) _summary[level >> 12] &= ~(1UL << (level >> 6));
            }
            else
            {
                _frequency[n]++;
            }
            if (level < _median) _below--;
        }

        /// <summary>The first level whose cumulative count exceeds <paramref name="half"/>.</summary>
        public int Median(int half)
        {
            while (_below > half) _below -= _counts[_median = Previous(_median)];
            for (int n; _below + (n = _counts[_median]) <= half; _median = Next(_median)) _below += n;
            return _median;
        }

        /// <summary>The median, unless it is the lowest or highest level present and there is another one next to it.</summary>
        public int NonPeak(int half)
        {
            int m = Median(half), previous = Previous(m), next = Next(m);
            return previous < 0 && next >= 0 ? next : previous >= 0 && next < 0 ? previous : m;
        }

        /// <summary>The most frequent level, the lowest one on a tie.</summary>
        public int Mode()
        {
            while (_frequency[_highest] == 0) _highest--;
            int level = Next(-1);
            while (_counts[level] != _highest) level = Next(level);
            return level;
        }

        /// <summary>The next occupied level above, or -1.</summary>
        private int Next(int level)
        {
            if (++level >= Levels) return -1;
            int word = level >> 6;
            ulong bits = _occupied[word] >> level;
            if (bits != 0) return level + BitOperations.TrailingZeroCount(bits);
            if (++word >= Levels / 64) return -1;
            int block = word >> 6;
            bits = _summary[block] >> word << word;
            while (bits == 0)
            {
                if (++block >= _summary.Length) return -1;
                bits = _summary[block];
            }
            word = block * 64 + BitOperations.TrailingZeroCount(bits);
            return word * 64 + BitOperations.TrailingZeroCount(_occupied[word]);
        }

        /// <summary>The next occupied level below, or -1.</summary>
        private int Previous(int level)
        {
            if (--level < 0) return -1;
            int word = level >> 6;
            ulong bits = _occupied[word] << ~level;
            if (bits != 0) return level - BitOperations.LeadingZeroCount(bits);
            if (--word < 0) return -1;
            int block = word >> 6;
            bits = _summary[block] << ~word >> ~word;
            while (bits == 0)
            {
                if (--block < 0) return -1;
                bits = _summary[block];
            }
            word = block * 64 + BitOperations.Log2(bits);
            return word * 64 + BitOperations.Log2(_occupied[word]);
        }
    }
}
