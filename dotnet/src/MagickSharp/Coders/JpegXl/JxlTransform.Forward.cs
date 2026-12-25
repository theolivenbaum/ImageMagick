// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

internal sealed partial class JxlTransform
{
    internal void Write(JxlBitWriter w)
    {
        w.Write(2, (uint)Kind);
        if (Kind != JxlTransformKind.Squeeze) WriteChannel((uint)First);
        if (Kind == JxlTransformKind.Colors) w.U32((uint)ColorType, 6, 0, 0, 2, 2, 4, 10, 6);
        else if (Kind == JxlTransformKind.Palette)
        {
            w.U32((uint)Count, 1, 0, 3, 0, 4, 0, 1, 13);
            w.U32((uint)Colors, 0, 8, 256, 10, 1280, 12, 5376, 16);
            w.U32((uint)Deltas, 0, 0, 1, 8, 257, 10, 1281, 16);
            w.Write(4, (uint)Predictor);
        }
        else
        {
            w.U32((uint)Squeezes.Count, 0, 0, 1, 4, 9, 6, 41, 8);
            foreach (JxlSqueeze s in Squeezes)
            {
                w.Write(s.Horizontal);
                w.Write(s.InPlace);
                WriteChannel((uint)s.First);
                w.U32((uint)s.Count, 1, 0, 2, 0, 3, 0, 4, 4);
            }
        }

        void WriteChannel(uint c) => w.U32(c, 0, 3, 8, 6, 72, 10, 1096, 13);
    }

    // ---- Colours ----

    /// <summary>FwdRCT().</summary>
    internal static void Colorize(JxlModularImage image, int first, int type, bool parallel)
    {
        if (type == 0) return;
        List<JxlChannel> channels = image.Channels;
        int width = channels[first].Width, height = channels[first].Height;
        RowParallel.ForRange(height, parallel ? width * 3 : 0, (from, to) =>
        {
            int at = from * width, count = (to - from) * width;
            Colorize(channels, first, type, at, count, channels[first].Data.AsSpan(at, count), channels[first + 1].Data.AsSpan(at, count), channels[first + 2].Data.AsSpan(at, count));
        });
        image.Transforms.Add(new() { Kind = JxlTransformKind.Colors, First = first, ColorType = type });
    }

    /// <summary>Transforms a range of samples. The output may be the input.</summary>
    internal static void Colorize(List<JxlChannel> channels, int first, int type, int at, int count, Span<int> o0, Span<int> o1, Span<int> o2)
    {
        int permutation = type / 7, custom = type % 7, second = custom >> 1;
        bool third = (custom & 1) != 0;
        ReadOnlySpan<int> i0 = channels[first + permutation % 3].Data.AsSpan(at, count);
        ReadOnlySpan<int> i1 = channels[first + (permutation + 1 + permutation / 3) % 3].Data.AsSpan(at, count);
        ReadOnlySpan<int> i2 = channels[first + (permutation + 2 - permutation / 3) % 3].Data.AsSpan(at, count);
        while (i0.Length >= 8)
        {
            Vector256<int> a = Vector256.Create(i0), b = Vector256.Create(i1), c = Vector256.Create(i2);
            if (custom == 6)
            {
                Vector256<int> co = a - c, t = c + (co >> 1), cg = b - t;
                (a, b, c) = (t + (cg >> 1), co, cg);
            }
            else
            {
                if (second == 1) b -= a;
                else if (second == 2) b -= a + c >> 1;
                if (third) c -= a;
            }
            a.CopyTo(o0);
            b.CopyTo(o1);
            c.CopyTo(o2);
            i0 = i0[8..];
            i1 = i1[8..];
            i2 = i2[8..];
            o0 = o0[8..];
            o1 = o1[8..];
            o2 = o2[8..];
        }
        for (int i = 0; i < i0.Length; i++)
        {
            int a = i0[i], b = i1[i], c = i2[i];
            if (custom == 6)
            {
                int co = a - c, t = c + (co >> 1), cg = b - t;
                (a, b, c) = (t + (cg >> 1), co, cg);
            }
            else
            {
                if (second == 1) b -= a;
                else if (second == 2) b -= a + c >> 1;
                if (third) c -= a;
            }
            (o0[i], o1[i], o2[i]) = (a, b, c);
        }
    }

    // ---- Palettes ----

    /// <summary>FwdPaletteIteration() without loss: replaces channels by indices if they have at most that many colors.</summary>
    internal static bool Index(JxlModularImage image, int first, int count, int maxColors)
    {
        if (maxColors <= 0) return false;
        List<JxlChannel> channels = image.Channels;
        JxlChannel index = channels[first];
        for (int i = 1; i < count; i++)
        {
            JxlChannel c = channels[first + i];
            if (c.Width != index.Width || c.Height != index.Height || c.HShift != index.HShift || c.VShift != index.VShift) return false;
        }
        if (index.Width == 0 || index.Height == 0) return false;
        JxlChannel? palette = count == 1 ? IndexOne(index, maxColors) : count <= 4 ? IndexMany(channels, first, count, maxColors) : null;
        if (palette is null) return false;
        for (int i = 1; i < count; i++) channels[first + i].Release();
        channels.RemoveRange(first + 1, count - 1);
        channels.Insert(0, palette);
        image.MetaChannels++;
        image.Transforms.Add(new() { Kind = JxlTransformKind.Palette, First = first, Count = count, Colors = palette.Width });
        return true;
    }

    private static JxlChannel? IndexOne(JxlChannel c, int maxColors)
    {
        const int MaxRange = 1 << 16;
        Span<int> data = c.Data.AsSpan(0, c.Width * c.Height);
        (int min, int max) = Range(data);
        if ((long)max - min >= MaxRange) return IndexSparse(c, maxColors);
        int[] map = ArrayPool<int>.Shared.Rent(max - min + 1);
        try
        {
            Span<int> m = map.AsSpan(0, max - min + 1);
            m.Clear();
            int colors = 0;
            foreach (int v in data)
            {
                ref int seen = ref m[v - min];
                if (seen != 0) continue;
                seen = 1;
                if (++colors > maxColors) return null;
            }
            JxlChannel palette = new(colors, 1, -1);
            palette.Allocate();
            int n = 0;
            for (int i = 0; i < m.Length; i++)
            {
                if (m[i] == 0) continue;
                palette.Data[n] = i + min;
                m[i] = n++;
            }
            foreach (ref int v in data) v = m[v - min];
            return palette;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(map);
        }
    }

    /// <summary>As above, for the wide ranges of floats.</summary>
    private static JxlChannel? IndexSparse(JxlChannel c, int maxColors)
    {
        Span<int> data = c.Data.AsSpan(0, c.Width * c.Height);
        HashSet<int> seen = [];
        foreach (int v in data) if (seen.Add(v) && seen.Count > maxColors) return null;
        int[] colors = [.. seen];
        Array.Sort(colors);
        JxlChannel palette = new(colors.Length, 1, -1);
        palette.Allocate();
        colors.CopyTo(palette.Data, 0);
        Dictionary<int, int> map = new(colors.Length);
        for (int i = 0; i < colors.Length; i++) map.Add(colors[i], i);
        foreach (ref int v in data) v = map[v];
        return palette;
    }

    internal static (int Min, int Max) Range(ReadOnlySpan<int> data)
    {
        int min = int.MaxValue, max = int.MinValue;
        if (data.Length >= 16)
        {
            Vector512<int> lo = Vector512.Create(min), hi = Vector512.Create(max);
            for (; data.Length >= 16; data = data[16..])
            {
                Vector512<int> v = Vector512.Create(data);
                (lo, hi) = (Vector512.Min(lo, v), Vector512.Max(hi, v));
            }
            for (int i = 0; i < 16; i++) (min, max) = (Math.Min(min, lo[i]), Math.Max(max, hi[i]));
        }
        foreach (int v in data) (min, max) = (Math.Min(min, v), Math.Max(max, v));
        return (min, max);
    }

    private static JxlChannel? IndexMany(List<JxlChannel> channels, int first, int count, int maxColors)
    {
        int size = channels[first].Width * channels[first].Height, tableSize = (int)BitOperations.RoundUpToPowerOf2((uint)maxColors * 4 + 16);
        // Samples have at most 17 bits with their sign; those of alpha at most 16.
        ulong[] keys = ArrayPool<ulong>.Shared.Rent(tableSize), colors = ArrayPool<ulong>.Shared.Rent(maxColors);
        int[] numbers = ArrayPool<int>.Shared.Rent(tableSize);
        try
        {
            numbers.AsSpan(0, tableSize).Fill(-1);
            ReadOnlySpan<int> a = channels[first].Data.AsSpan(0, size), b = channels[first + 1].Data.AsSpan(0, size);
            ReadOnlySpan<int> c = count > 2 ? channels[first + 2].Data.AsSpan(0, size) : default, d = count > 3 ? channels[first + 3].Data.AsSpan(0, size) : default;
            int used = 0;
            ulong last = ulong.MaxValue;
            for (int i = 0; i < size; i++)
            {
                if (!Key(a, b, c, d, i, out ulong key)) return null;
                if (key == last && i > 0) continue;
                last = key;
                int slot = Slot(key);
                if (numbers[slot] >= 0) continue;
                if (used == maxColors) return null;
                (keys[slot], numbers[slot], colors[used++]) = (key, 0, key);
            }
            Span<ulong> sorted = colors.AsSpan(0, used);
            sorted.Sort();
            JxlChannel palette = new(used, count, -1);
            palette.Allocate();
            for (int i = 0; i < used; i++)
            {
                numbers[Slot(sorted[i])] = i;
                for (int j = 0; j < count; j++) palette.Data[j * used + i] = (int)(sorted[i] >> 48 - j * 16 & 0xFFFF);
            }
            Span<int> output = channels[first].Data.AsSpan(0, size);
            last = ulong.MaxValue;
            int number = 0;
            for (int i = 0; i < size; i++)
            {
                Key(a, b, c, d, i, out ulong key);
                if (key != last || i == 0) (last, number) = (key, numbers[Slot(key)]);
                output[i] = number;
            }
            return palette;

            int Slot(ulong key)
            {
                int s = (int)(key * 0x9E3779B97F4A7C15 >> 40) & tableSize - 1;
                while (numbers[s] >= 0 && keys[s] != key) s = s + 1 & tableSize - 1;
                return s;
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(keys);
            ArrayPool<ulong>.Shared.Return(colors);
            ArrayPool<int>.Shared.Return(numbers);
        }

        static bool Key(ReadOnlySpan<int> a, ReadOnlySpan<int> b, ReadOnlySpan<int> c, ReadOnlySpan<int> d, int i, out ulong key)
        {
            int x = a[i], y = b[i], z = c.Length > 0 ? c[i] : 0, w = d.Length > 0 ? d[i] : 0;
            key = (ulong)(ushort)x << 48 | (ulong)(ushort)y << 32 | (ulong)(ushort)z << 16 | (ushort)w;
            return ((x | y | z | w) & ~0xFFFF) == 0;
        }
    }

    // ---- Squeeze ----

    /// <summary>FwdSqueeze() with the default steps.</summary>
    internal static void Squeeze(JxlModularImage image)
    {
        JxlTransform t = new() { Kind = JxlTransformKind.Squeeze };
        t.AddDefaultSqueezes(image);
        if (t.Squeezes.Count == 0) return;
        foreach (JxlSqueeze s in t.Squeezes)
        {
            int offset = s.InPlace ? s.First + s.Count : image.Channels.Count;
            for (int i = 0; i < s.Count; i++)
            {
                JxlChannel c = image.Channels[s.First + i];
                (JxlChannel average, JxlChannel residual) = s.Horizontal ? SqueezeRows(c) : SqueezeColumns(c);
                c.Release();
                image.Channels[s.First + i] = average;
                image.Channels.Insert(offset + i, residual);
            }
        }
        // The decoder knows the default steps.
        t.Squeezes.Clear();
        image.Transforms.Add(t);
    }

    private static int Average(int a, int b) => a + b + (a > b ? 1 : 0) >> 1;

    private static (JxlChannel, JxlChannel) SqueezeRows(JxlChannel c)
    {
        JxlChannel average = new((c.Width + 1) / 2, c.Height, c.HShift + 1, c.VShift), residual = new(c.Width / 2, c.Height, c.HShift + 1, c.VShift);
        average.Allocate();
        residual.Allocate();
        RowParallel.For(c.Height, c.Width * 4L, y =>
        {
            ReadOnlySpan<int> s = c.Row(y);
            Span<int> a = average.Row(y), r = residual.Row(y);
            if ((s.Length & 1) != 0) a[^1] = s[^1];
            for (int x = r.Length - 1; x >= 0; x--)
            {
                int v = Average(s[2 * x], s[2 * x + 1]);
                a[x] = v;
                r[x] = (int)(s[2 * x] - s[2 * x + 1] - Tendency(x > 0 ? s[2 * x - 1] : v, v, x + 1 < a.Length ? a[x + 1] : v));
            }
        });
        return (average, residual);
    }

    private static (JxlChannel, JxlChannel) SqueezeColumns(JxlChannel c)
    {
        JxlChannel average = new(c.Width, (c.Height + 1) / 2, c.HShift, c.VShift + 1), residual = new(c.Width, c.Height / 2, c.HShift, c.VShift + 1);
        average.Allocate();
        residual.Allocate();
        RowParallel.For(average.Height, c.Width * 2L, y =>
        {
            Span<int> a = average.Row(y);
            ReadOnlySpan<int> s0 = c.Row(2 * y);
            if (2 * y + 1 == c.Height)
            {
                s0.CopyTo(a);
                return;
            }
            ReadOnlySpan<int> s1 = c.Row(2 * y + 1);
            for (int x = 0; x < a.Length; x++) a[x] = Average(s0[x], s1[x]);
        });
        RowParallel.For(residual.Height, c.Width * 4L, y =>
        {
            Span<int> r = residual.Row(y);
            ReadOnlySpan<int> s0 = c.Row(2 * y), s1 = c.Row(2 * y + 1), a = average.Row(y);
            ReadOnlySpan<int> top = y > 0 ? c.Row(2 * y - 1) : a, next = y + 1 < average.Height ? average.Row(y + 1) : a;
            for (int x = 0; x < r.Length; x++) r[x] = (int)(s0[x] - s1[x] - Tendency(top[x], a[x], next[x]));
        });
        return (average, residual);
    }
}
