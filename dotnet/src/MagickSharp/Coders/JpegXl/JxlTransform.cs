// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

internal enum JxlTransformKind { Colors, Palette, Squeeze }

/// <summary>A step that halves channels into averages and differences.</summary>
internal readonly record struct JxlSqueeze(bool Horizontal, bool InPlace, int First, int Count);

/// <summary>A reversible transform of the channels of a modular image.</summary>
internal sealed partial class JxlTransform
{
    private const int MaxPreviewSize = 8;

    internal JxlTransformKind Kind;
    internal int First, ColorType, Count, Colors, Deltas;
    internal JxlPredictor Predictor;
    internal List<JxlSqueeze> Squeezes = [];

    internal static JxlTransform Read(ref JxlBitReader br)
    {
        uint kind = br.Read(2);
        if (kind > 2) throw CoderSupport.Corrupt("transform");
        JxlTransform t = new() { Kind = (JxlTransformKind)kind };
        if (t.Kind != JxlTransformKind.Squeeze) t.First = (int)br.U32(0, 3, 8, 6, 72, 10, 1096, 13);
        if (t.Kind == JxlTransformKind.Colors)
        {
            t.ColorType = (int)br.U32(6, 0, 0, 2, 2, 4, 10, 6);
            if (t.ColorType >= 42) throw CoderSupport.Corrupt("color transform");
        }
        else if (t.Kind == JxlTransformKind.Palette)
        {
            t.Count = (int)br.U32(1, 0, 3, 0, 4, 0, 1, 13);
            t.Colors = (int)br.U32(0, 8, 256, 10, 1280, 12, 5376, 16);
            t.Deltas = (int)br.U32(0, 0, 1, 8, 257, 10, 1281, 16);
            t.Predictor = (JxlPredictor)br.Read(4);
            if (t.Predictor > JxlPredictor.Average4) throw CoderSupport.Corrupt("predictor");
        }
        else
        {
            uint count = br.U32(0, 0, 1, 4, 9, 6, 41, 8);
            for (uint i = 0; i < count; i++)
            {
                bool horizontal = br.Bool(), inPlace = br.Bool();
                int first = (int)br.U32(0, 3, 8, 6, 72, 10, 1096, 13);
                t.Squeezes.Add(new(horizontal, inPlace, first, (int)br.U32(1, 0, 2, 0, 3, 0, 4, 4)));
            }
        }
        return t;
    }

    /// <summary>MetaApply(): the channels the encoder had after this transform.</summary>
    internal void ApplyToLayout(JxlModularImage image)
    {
        switch (Kind)
        {
            case JxlTransformKind.Colors: image.RequireEqual(First, First + 2); break;
            case JxlTransformKind.Palette:
                image.RequireEqual(First, First + Count - 1);
                if (First >= image.MetaChannels) image.MetaChannels++;
                else image.MetaChannels += 2 - Count;
                image.Channels.RemoveRange(First + 1, Count - 1);
                image.Channels.Insert(0, new(Colors + Deltas, Count, -1));
                break;
            default: ApplySqueeze(image); break;
        }
    }

    internal void Undo(JxlModularImage image, bool parallel)
    {
        switch (Kind)
        {
            case JxlTransformKind.Colors: UndoColors(image, parallel); break;
            case JxlTransformKind.Palette: UndoPalette(image, parallel); break;
            default: UndoSqueeze(image, parallel); break;
        }
    }

    // ---- Colour transforms ----

    private void UndoColors(JxlModularImage image, bool parallel)
    {
        image.RequireEqual(First, First + 2);
        if (ColorType == 0) return;
        List<JxlChannel> channels = image.Channels;
        int permutation = ColorType / 7, type = ColorType % 7;
        JxlChannel c0 = channels[First], c1 = channels[First + 1], c2 = channels[First + 2];
        if (type != 0)
        {
            int width = c0.Width;
            int[] a = c0.Data, b = c1.Data, c = c2.Data;
            RowParallel.ForRange(c0.Height, parallel ? width * 3 : 0, (from, to) =>
            {
                int at = from * width, count = (to - from) * width;
                UndoColors(a.AsSpan(at, count), b.AsSpan(at, count), c.AsSpan(at, count), type);
            });
        }
        channels[First + permutation % 3] = c0;
        channels[First + (permutation + 1 + permutation / 3) % 3] = c1;
        channels[First + (permutation + 2 - permutation / 3) % 3] = c2;
    }

    private static void UndoColors(Span<int> a, Span<int> b, Span<int> c, int type)
    {
        bool third = (type & 1) != 0;
        int second = type >> 1;
        while (a.Length >= Vector256<int>.Count)
        {
            Vector256<int> x = Vector256.Create<int>(a), y = Vector256.Create<int>(b), z = Vector256.Create<int>(c);
            if (type == 6)
            {
                Vector256<int> t = x - (z >> 1), blue = t - (y >> 1);
                (x, y, z) = (blue + y, z + t, blue);
            }
            else
            {
                if (third) z += x;
                if (second == 1) y += x;
                else if (second == 2) y += x + z >> 1;
            }
            x.CopyTo(a);
            y.CopyTo(b);
            z.CopyTo(c);
            a = a[Vector256<int>.Count..];
            b = b[Vector256<int>.Count..];
            c = c[Vector256<int>.Count..];
        }
        for (int i = 0; i < a.Length; i++)
        {
            int x = a[i], y = b[i], z = c[i];
            if (type == 6)
            {
                int t = x - (z >> 1), blue = t - (y >> 1);
                (x, y, z) = (blue + y, z + t, blue);
            }
            else
            {
                if (third) z += x;
                if (second == 1) y += x;
                else if (second == 2) y += x + z >> 1;
            }
            (a[i], b[i], c[i]) = (x, y, z);
        }
    }

    // ---- Palettes ----

    private const int SmallCube = 4, SmallCubeSize = 64, LargeCube = 5;

    private static ReadOnlySpan<short> DeltaPalette =>
    [
        0, 0, 0, 4, 4, 4, 11, 0, 0, 0, 0, -13, 0, -12, 0, -10, -10, -10, -18, -18, -18, -27, -27, -27, -18, -18, 0, 0, 0, -32, -32, 0, 0, -37, -37, -37,
        0, -32, -32, 24, 24, 45, 50, 50, 50, -45, -24, -24, -24, -45, -45, 0, -24, -24, -34, -34, 0, -24, 0, -24, -45, -45, -24, 64, 64, 64, -32, 0, -32, 0, -32, 0,
        -32, 0, 32, -24, -45, -24, 45, 24, 45, 24, -24, -45, -45, -24, 24, 80, 80, 80, 64, 0, 0, 0, 0, -64, 0, -64, -64, -24, -24, 45, 96, 96, 96, 64, 64, 0,
        45, -24, -24, 34, -34, 0, 112, 112, 112, 24, -45, -45, 45, 45, -24, 0, -32, 32, 24, -24, 45, 0, 96, 96, 45, -24, 24, 24, -45, -24, -24, -45, 24, 0, -64, 0,
        96, 0, 0, 128, 128, 128, 64, 0, 64, 144, 144, 144, 96, 96, 0, -36, -36, 36, 45, -24, -45, 45, -45, -24, 0, 0, -96, 0, 128, 128, 0, 96, 0, 45, 24, -45,
        -128, 0, 0, 24, -45, 24, -45, 24, -45, 64, 0, -64, 64, -64, -64, 96, 0, 96, 45, -45, 24, 24, 45, -45, 64, 64, -64, 128, 128, 0, 0, 0, -128, -24, 45, -45,
    ];

    /// <summary>GetPaletteValue(): a stored color, or one of the implicit ones around them.</summary>
    private static int PaletteValue(ReadOnlySpan<int> palette, int index, int c, int size, int bitDepth)
    {
        if ((uint)index < (uint)size) return palette[c * size + index];
        if (c >= 3) return 0;
        if (index < 0)
        {
            index = -(index + 1) % 143;
            int v = DeltaPalette[(index + 1 >> 1) * 3 + c];
            if ((index & 1) == 0) v = -v;
            return bitDepth > 8 ? v * (1 << bitDepth - 8) : v;
        }
        index -= size;
        if (index < SmallCubeSize) return Scale((index >> c * 2) % SmallCube, bitDepth) + (1 << Math.Max(0, bitDepth - 3));
        index -= SmallCubeSize;
        index /= c switch { 0 => 1, 1 => LargeCube, _ => LargeCube * LargeCube };
        return Scale(index % LargeCube, bitDepth);

        static int Scale(int value, int bitDepth) => (int)((ulong)value * ((1ul << bitDepth) - 1) >> 2);
    }

    private void UndoPalette(JxlModularImage image, bool parallel)
    {
        List<JxlChannel> channels = image.Channels;
        int first = First + 1;
        if (image.MetaChannels < 1 || first >= channels.Count) throw CoderSupport.Corrupt("palette");
        JxlChannel palette = channels[0], index = channels[first];
        int count = palette.Height, width = index.Width, height = index.Height, size = palette.Width, depth = Math.Min(image.BitDepth, 24);
        if (count < 1) throw CoderSupport.Corrupt("palette");
        for (int i = 1; i < count; i++)
        {
            JxlChannel next = new(width, height, index.HShift, index.VShift);
            next.Allocate();
            channels.Insert(first + i, next);
        }
        int[] colors = palette.Data;
        if (width == 0 || height == 0) { }
        else if (Deltas == 0 && Predictor == JxlPredictor.Zero)
        {
            int[][] planes = new int[count][];
            for (int i = 0; i < count; i++) planes[i] = channels[first + i].Data;
            RowParallel.ForRange(height, parallel ? (long)width * count : 0, (from, to) =>
            {
                Span<int> source = planes[0].AsSpan(from * width, (to - from) * width);
                if (count == 1)
                {
                    // A lone channel has no implicit colors.
                    if (size > 0) for (int i = 0; i < source.Length; i++) source[i] = colors[Math.Clamp(source[i], 0, size - 1)];
                    else for (int i = 0; i < source.Length; i++) source[i] = 0;
                    return;
                }
                // The first plane holds the indices, and goes last.
                for (int c = count - 1; c >= 0; c--)
                {
                    Span<int> d = planes[c].AsSpan(from * width, source.Length);
                    ReadOnlySpan<int> all = colors, one = colors.AsSpan(c * size, size);
                    for (int i = 0; i < d.Length; i++)
                    {
                        int k = source[i];
                        d[i] = (uint)k < (uint)one.Length ? one[k] : PaletteValue(all, k, c, size, depth);
                    }
                }
            });
        }
        else
        {
            JxlChannel indices = new(width, height);
            indices.Allocate();
            index.Data.AsSpan(0, width * height).CopyTo(indices.Data);
            RowParallel.For(count, parallel ? (long)width * height * 16 : 0, c => UndoDeltas(channels[first + c], indices, colors, c, size, depth, image.Weighted));
            indices.Release();
        }
        if (first >= image.MetaChannels) image.MetaChannels--;
        else image.MetaChannels -= 2 - count;
        channels.RemoveAt(0);
        palette.Release();
    }

    private void UndoDeltas(JxlChannel d, JxlChannel indices, int[] colors, int c, int size, int depth, in JxlWeightedHeader header)
    {
        bool weighted = Predictor == JxlPredictor.Weighted;
        JxlWeighted state = weighted ? new(header, d.Width) : default;
        for (int y = 0; y < d.Height; y++)
        {
            Span<int> row = d.Row(y);
            ReadOnlySpan<int> index = indices.Row(y), above = y > 0 ? d.Row(y - 1) : row, above2 = y > 1 ? d.Row(y - 2) : above;
            if (weighted) state.StartRow(y);
            for (int x = 0; x < row.Length; x++)
            {
                long v = PaletteValue(colors, index[x], c, size, depth);
                if (index[x] < Deltas)
                {
                    if (weighted)
                    {
                        long left = x > 0 ? row[x - 1] : y > 0 ? above[0] : 0, top = y > 0 ? above[x] : left;
                        long topLeft = x > 0 && y > 0 ? above[x - 1] : left, topRight = y > 0 && x + 1 < row.Length ? above[x + 1] : top;
                        v += state.Predict(x, top, left, topRight, topLeft, y > 1 ? above2[x] : top);
                    }
                    else v += JxlModularImage.PredictAt(d, row, x, y, Predictor);
                }
                row[x] = (int)v;
                if (weighted) state.Update(row[x], x);
            }
        }
        if (weighted) state.Dispose();
    }

    // ---- Squeeze ----

    /// <summary>DefaultSqueezeParameters().</summary>
    private void AddDefaultSqueezes(JxlModularImage image)
    {
        int first = image.MetaChannels, count = image.Channels.Count - first;
        if (count < 1) throw CoderSupport.Corrupt("squeeze");
        JxlChannel c = image.Channels[first];
        int w = c.Width, h = c.Height;
        bool wide = w > h;
        if (count > 2 && image.Channels[first + 1].Width == w && image.Channels[first + 1].Height == h)
        {
            Squeezes.Add(new(true, false, first + 1, 2));
            Squeezes.Add(new(false, false, first + 1, 2));
        }
        if (!wide && h > MaxPreviewSize)
        {
            Squeezes.Add(new(false, true, first, count));
            h = (h + 1) / 2;
        }
        while (w > MaxPreviewSize || h > MaxPreviewSize)
        {
            if (w > MaxPreviewSize)
            {
                Squeezes.Add(new(true, true, first, count));
                w = (w + 1) / 2;
            }
            if (h > MaxPreviewSize)
            {
                Squeezes.Add(new(false, true, first, count));
                h = (h + 1) / 2;
            }
        }
    }

    private void ApplySqueeze(JxlModularImage image)
    {
        if (Squeezes.Count == 0) AddDefaultSqueezes(image);
        List<JxlChannel> channels = image.Channels;
        foreach (JxlSqueeze s in Squeezes)
        {
            int last = s.First + s.Count - 1;
            if (last >= channels.Count) throw CoderSupport.Corrupt("squeeze");
            if (s.First < image.MetaChannels)
            {
                if (last >= image.MetaChannels || !s.InPlace) throw CoderSupport.Corrupt("squeeze");
                image.MetaChannels += s.Count;
            }
            int offset = s.InPlace ? last + 1 : channels.Count;
            for (int i = 0; i < s.Count; i++)
            {
                JxlChannel c = channels[s.First + i];
                if (c.HShift > 30 || c.VShift > 30) throw CoderSupport.Corrupt("squeeze");
                int w = c.Width, h = c.Height;
                if (s.Horizontal)
                {
                    c.Width = (w + 1) / 2;
                    c.HShift++;
                    w /= 2;
                }
                else
                {
                    c.Height = (h + 1) / 2;
                    c.VShift++;
                    h /= 2;
                }
                channels.Insert(offset + i, new(w, h, c.HShift, c.VShift));
            }
        }
    }

    private void UndoSqueeze(JxlModularImage image, bool parallel)
    {
        List<JxlChannel> channels = image.Channels;
        for (int k = Squeezes.Count - 1; k >= 0; k--)
        {
            JxlSqueeze s = Squeezes[k];
            int last = s.First + s.Count - 1;
            if (last >= channels.Count) throw CoderSupport.Corrupt("squeeze");
            int offset = s.InPlace ? last + 1 : channels.Count - s.Count;
            if (s.First < image.MetaChannels) image.MetaChannels -= s.Count;
            for (int i = 0; i < s.Count; i++)
            {
                int at = offset + i;
                if (at >= channels.Count) throw CoderSupport.Corrupt("squeeze");
                JxlChannel average = channels[s.First + i], residual = channels[at];
                if (average.Width < residual.Width || average.Height < residual.Height) throw CoderSupport.Corrupt("squeeze");
                channels[s.First + i] = s.Horizontal ? UndoHorizontal(average, residual, parallel) : UndoVertical(average, residual, parallel);
            }
            for (int i = 0; i < s.Count; i++) channels[offset + i].Release();
            channels.RemoveRange(offset, s.Count);
        }
    }

    private static long Tendency(long b, long a, long n)
    {
        long d = 0;
        if (b >= a && a >= n)
        {
            d = (4 * b - 3 * n - a + 6) / 12;
            if (d - (d & 1) > 2 * (b - a)) d = 2 * (b - a) + 1;
            if (d + (d & 1) > 2 * (a - n)) d = 2 * (a - n);
        }
        else if (b <= a && a <= n)
        {
            d = (4 * b - 3 * n - a - 6) / 12;
            if (d + (d & 1) < 2 * (b - a)) d = 2 * (b - a) - 1;
            if (d - (d & 1) < 2 * (a - n)) d = 2 * (a - n);
        }
        return d;
    }

    private static JxlChannel UndoHorizontal(JxlChannel average, JxlChannel residual, bool parallel)
    {
        if (residual.Width == 0)
        {
            average.HShift--;
            return average;
        }
        JxlChannel result = new(average.Width + residual.Width, average.Height, average.HShift - 1, average.VShift);
        result.Allocate();
        RowParallel.For(residual.Height, parallel ? result.Width * 4L : 0, y =>
        {
            ReadOnlySpan<int> r = residual.Row(y), a = average.Row(y);
            Span<int> d = result.Row(y);
            for (int x = 0; x < r.Length; x++)
            {
                long v = a[x], next = x + 1 < a.Length ? a[x + 1] : v, left = x > 0 ? d[2 * x - 1] : v;
                long diff = r[x] + Tendency(left, v, next), first = v + diff / 2;
                d[2 * x] = (int)first;
                d[2 * x + 1] = (int)(first - diff);
            }
            if ((d.Length & 1) != 0) d[^1] = a[^1];
        });
        average.Release();
        return result;
    }

    private static JxlChannel UndoVertical(JxlChannel average, JxlChannel residual, bool parallel)
    {
        if (residual.Height == 0)
        {
            average.VShift--;
            return average;
        }
        JxlChannel result = new(average.Width, average.Height + residual.Height, average.HShift, average.VShift - 1);
        result.Allocate();
        const int Slice = 64;
        RowParallel.For((average.Width + Slice - 1) / Slice, parallel ? result.Height * Slice * 4L : 0, slice =>
        {
            int x0 = slice * Slice, count = Math.Min(Slice, average.Width - x0);
            for (int y = 0; y < residual.Height; y++)
            {
                ReadOnlySpan<int> r = residual.Row(y).Slice(x0, count), a = average.Row(y).Slice(x0, count);
                ReadOnlySpan<int> next = average.Row(Math.Min(y + 1, average.Height - 1)).Slice(x0, count);
                ReadOnlySpan<int> top = y > 0 ? result.Row(2 * y - 1).Slice(x0, count) : a;
                Span<int> d0 = result.Row(2 * y).Slice(x0, count), d1 = result.Row(2 * y + 1).Slice(x0, count);
                for (int x = 0; x < r.Length; x++)
                {
                    long diff = r[x] + Tendency(top[x], a[x], next[x]), first = a[x] + diff / 2;
                    d0[x] = (int)first;
                    d1[x] = (int)(first - diff);
                }
            }
            if ((result.Height & 1) != 0) average.Row(average.Height - 1).Slice(x0, count).CopyTo(result.Row(result.Height - 1)[x0..]);
        });
        average.Release();
        return result;
    }
}
