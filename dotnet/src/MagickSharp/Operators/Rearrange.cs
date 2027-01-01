using System.Buffers;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterRearrange(OperatorTable table)
    {
        table.Each("-integral", 0, static (image, _) => Rearrange.Integral(image));
        table.Each("+integral", 0, static (image, _) => Rearrange.Integral(image));
        table.Each("-reshape", 1, static (image, a) =>
        {
            ImageGeometry.ParseRegion(image, a[0], out Rect r);
            Rearrange.Reshape(image, r.Width, r.Height);
        });
        table.Each("-sort-pixels", 0, static (image, _) => Rearrange.SortPixels(image));
        table.List("-copy", 2, static (context, a) =>
        {
            if (context.Images.Count == 0) return;
            Image image = context.Images[0], source = context.Images.Count > 1 ? context.Images[1] : image;
            Rect from = Region(source, a[0]), to = Region(image, a[1]);
            Rearrange.Copy(image, source, from, to.X, to.Y);

            static Rect Region(Image image, string text)
            {
                if (ImageGeometry.ParsePage(image, text, out Rect r) == GeometryFlags.None) throw new MagickException($"invalid geometry `{text}'");
                return r;
            }
        });
        table.List("-shuffle", 1, static (context, a) => ImageLists.Shuffle(context.Images, a[0], FilterRandom.FromSettings(context.Settings)));
        table.List("-process", 1, static (context, a) => ImageFilters.Run(context.Images, a[0]));
        table.Each("-cdl", 1, static (image, a) => ColorDecisionList.Apply(image, ReadWholeFile(a[0])));
        table.Each("-encipher", 1, static (image, a) => ImageCipher.Apply(image, ReadWholeFile(a[0]), encipher: true));
        table.Each("-decipher", 1, static (image, a) => ImageCipher.Apply(image, ReadWholeFile(a[0]), encipher: false));
        table.Each("-transform", 0, static (image, a) =>
        {
            Affine m = ParseAffine(a.Settings.Option("affine") ?? "");
            Distort.Apply(image, DistortMethod.AffineProjection, [m.Sx, m.Rx, m.Ry, m.Sy, m.Tx, m.Ty], bestFit: true);
        });
        table.Each("-preview", 1, static (image, a) => PreviewSheet.Apply(image, a[0]));
    }

    /// <summary>FileToStringInfo()</summary>
    internal static byte[] ReadWholeFile(string path)
    {
        if (!File.Exists(path)) throw new MagickException($"unable to read blob '{path}': {(Directory.Exists(path) ? "Is a directory" : "No such file or directory")}");
        return File.ReadAllBytes(path);
    }
}

/// <summary>Operators that move samples to other places, or sum them up.</summary>
internal static class Rearrange
{
    /// <summary>
    /// IntegralImage(): each sample becomes the sum of all above and to the left. Every result is rounded to a sample and goes
    /// into the next, so there is one order only.
    /// </summary>
    public static void Integral(Image image)
    {
        int ch = image.Channels, colors = image.ColorChannels;
        Span<bool> own = stackalloc bool[5], update = stackalloc bool[5];
        image.GetUpdateFlags(own);
        // The original looks the channels up by their place in the pixel, which is that of the colour channels only. The alpha of a
        // gray image thus counts as green, which -channel does not rule there.
        for (int c = 0; c < ch; c++) update[c] = c < colors ? own[c] : colors == 1 || colors == 4 && own[c];
        if (!update.Contains(true))
        {
            image.Rewrite();
            return;
        }
        if (image.Masks is { } masks && (masks.Write ?? masks.Composite) is not null)
        {
            // With such a mask the original reads the row above into the same buffer as the row itself, which it thus adds to itself.
            IntegralRow(image, 0, update);
            for (int y = 1; y < image.Height; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int c = 0; c < ch; c++)
                    if (update[c])
                        for (int i = c; i < row.Length; i += ch) row[i] += row[i];
            }
            return;
        }
        for (int y = 0; y < image.Height; y++) IntegralRow(image, y, update);
    }

    private static void IntegralRow(Image image, int y, ReadOnlySpan<bool> update)
    {
        int ch = image.Channels;
        Span<float> d = image.MutableRow(y);
        ReadOnlySpan<float> above = y > 0 ? image.Row(y - 1) : default;
        if (y > 0 && ch == 3 && !update[..3].Contains(false))
        {
            AddRow(d, above[..d.Length]);
            return;
        }
        for (int c = 0; c < ch; c++)
        {
            if (!update[c]) continue;
            if (y == 0)
            {
                float sum = d[c];
                for (int i = c + ch; i < d.Length; i += ch) d[i] = sum = (float)((double)d[i] + sum);
            }
            else
            {
                float up = above[c], left = (float)((double)d[c] + up);
                d[c] = left;
                for (int i = c + ch; i < d.Length && i < above.Length; i += ch)
                {
                    float next = above[i];
                    d[i] = left = (float)((double)d[i] + left + next - up);
                    up = next;
                }
            }
        }
    }

    /// <summary>The same for three channels side by side, whose chains of additions the processor then works off at once.</summary>
    private static void AddRow(Span<float> d, ReadOnlySpan<float> above)
    {
        double left0 = 0, left1 = 0, left2 = 0, up0 = 0, up1 = 0, up2 = 0;
        for (; d.Length >= 3 && above.Length >= 3; d = d[3..], above = above[3..])
        {
            double next0 = above[0], next1 = above[1], next2 = above[2];
            float v0 = (float)(d[0] + left0 + next0 - up0), v1 = (float)(d[1] + left1 + next1 - up1), v2 = (float)(d[2] + left2 + next2 - up2);
            (d[0], d[1], d[2]) = (v0, v1, v2);
            (left0, left1, left2) = (v0, v1, v2);
            (up0, up1, up2) = (next0, next1, next2);
        }
    }

    /// <summary>ReshapePixelCache(): the same pixels in rows of another length. What does not fit is lost.</summary>
    public static void Reshape(Image image, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.FileName}'");
        if ((long)width * height > (long)image.Width * image.Height) throw new MagickException($"width or height exceeds limit `{image.Attributes.FileName}'");
        if (width == image.Width && height == image.Height) return;
        using Image result = Transform.NewCanvas(image, width, height);
        image.Pixels[..(width * height * image.Channels)].CopyTo(result.MutablePixels);
        image.ReplacePixels(result);
    }

    /// <summary>SortImagePixels(): each row by the intensity of its pixels.</summary>
    public static void SortPixels(Image image)
    {
        int width = image.Width, ch = image.Channels;
        RowParallel.ForRange(image.Height, image.Stride * 16L, (from, to) =>
        {
            double[] keys = ArrayPool<double>.Shared.Rent(width);
            int[] order = ArrayPool<int>.Shared.Rent(width);
            float[] row = ArrayPool<float>.Shared.Rent(width * ch);
            try
            {
                for (int y = from; y < to; y++)
                {
                    Span<float> d = image.MutableRow(y), copy = row.AsSpan(0, width * ch);
                    d.CopyTo(copy);
                    FilterIntensity.Row(copy, ch, image.ColorChannels, image.Colorspace, image.Attributes.Intensity, keys.AsSpan(0, width),
                        image.ChannelsWithMasks > ch);
                    bool ordered = true;
                    for (int x = 0; x < width; x++)
                    {
                        if (double.IsNaN(keys[x])) keys[x] = double.MinValue;
                        order[x] = x;
                        ordered &= x == 0 || keys[x] >= keys[x - 1];
                    }
                    if (ordered) continue;
                    Array.Sort(keys, order, 0, width);
                    // Equal pixels stay in order.
                    for (int x = 0; x < width;)
                    {
                        int end = x + 1;
                        while (end < width && keys[end] == keys[x]) end++;
                        if (end - x > 1) order.AsSpan(x, end - x).Sort();
                        x = end;
                    }
                    for (int x = 0; x < width; x++) copy.Slice(order[x] * ch, ch).CopyTo(d[(x * ch)..]);
                }
            }
            finally
            {
                ArrayPool<double>.Shared.Return(keys);
                ArrayPool<int>.Shared.Return(order);
                ArrayPool<float>.Shared.Return(row);
            }
        });
    }

    /// <summary>CopyImagePixels(): a region of one image into another, or into another place of the same one.</summary>
    public static void Copy(Image image, Image source, Rect region, int left, int top)
    {
        if (left < 0 || top < 0 || (long)left + region.Width > image.Width || (long)top + region.Height > image.Height)
            throw new MagickException($"geometry does not contain image `{image.Attributes.FileName}'");
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        // Where each sample comes from. A gray image also stands for red, green and blue.
        int[] places = new int[image.Channels];
        for (int c = 0; c < places.Length; c++)
        {
            places[c] = !update[c] ? -1 : c == image.AlphaIndex ? source.AlphaIndex : c < source.ColorChannels ? c : source.ColorChannels == 1 && c < 3 ? 0 : -1;
            // All three write to the same sample, blue last.
            if (image.IsGray && c == 0 && update[c] && source.ColorChannels >= 3) places[c] = 0;
        }
        int ch = image.Channels, from = source.Channels, width = region.Width;
        if (ReferenceEquals(image, source))
        {
            CopyInside(image, update, region, left, top);
            return;
        }
        bool whole = ch == from && Array.TrueForAll(update, static u => u) && image.IsGray == source.IsGray && image.HasAlpha == source.HasAlpha;
        _ = image.MutablePixels;
        RowParallel.ForRange(region.Height, (long)width * ch * 2, (first, last) =>
        {
            float[] row = ArrayPool<float>.Shared.Rent(Math.Max(width * from, 1));
            try
            {
                for (int y = first; y < last; y++)
                {
                    Span<float> s = row.AsSpan(0, width * from), d = image.MutableRow(top + y).Slice(left * ch, width * ch);
                    VirtualPixels.CopyRow(source, region.X, region.Y + y, width, s);
                    if (whole)
                    {
                        s.CopyTo(d);
                        continue;
                    }
                    for (int c = 0; c < places.Length; c++)
                    {
                        if (places[c] < 0) continue;
                        for (int i = c, k = places[c]; i < d.Length && k < s.Length; i += ch, k += from) d[i] = s[k];
                    }
                }
            }
            finally { ArrayPool<float>.Shared.Return(row); }
        });
    }

    /// <summary>
    /// Within one image, where the original reads what it has written before if the regions overlap: row by row, and pixel by
    /// pixel in the same row.
    /// </summary>
    private static void CopyInside(Image image, bool[] update, Rect region, int left, int top)
    {
        int ch = image.Channels, width = region.Width;
        bool whole = Array.TrueForAll(update, static u => u), inside = region.X >= 0 && region.X + width <= image.Width;
        float[] row = ArrayPool<float>.Shared.Rent(Math.Max(width * ch, 1));
        try
        {
            for (int y = 0; y < region.Height; y++)
            {
                int from = region.Y + y;
                if (inside && from == top + y && left > region.X)
                {
                    Span<float> line = image.MutableRow(from).Slice(region.X * ch, (left - region.X + width) * ch);
                    int step = (left - region.X) * ch;
                    for (int i = step; i < line.Length; i++)
                        if (update[i % ch]) line[i] = line[i - step];
                    continue;
                }
                Span<float> s = row.AsSpan(0, width * ch);
                VirtualPixels.CopyRow(image, region.X, from, width, s);
                Span<float> d = image.MutableRow(top + y).Slice(left * ch, width * ch);
                if (whole) s.CopyTo(d);
                else for (int i = 0; i < d.Length && i < s.Length; i++) if (update[i % ch]) d[i] = s[i];
            }
        }
        finally { ArrayPool<float>.Shared.Return(row); }
    }
}
