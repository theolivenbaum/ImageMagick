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
        table.Each("-cdl", 1, static (image, a) => ColorDecisionList.Apply(image, a[0]));
        table.Each("-encipher", 1, static (image, a) => ImageCipher.Apply(image, a[0], encipher: true));
        table.Each("-decipher", 1, static (image, a) => ImageCipher.Apply(image, a[0], encipher: false));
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
        // The original looks the channels up by their place in the pixel, which is that of the colour channels only.
        for (int c = 0; c < ch; c++)
            update[c] = c < colors ? own[c] : colors == 1 ? (image.Attributes.ChannelMask & ChannelMask.Green) != 0 : colors == 4 && own[c];
        if (!update.Contains(true)) return;
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> d = image.MutableRow(y);
            ReadOnlySpan<float> above = y > 0 ? image.Row(y - 1) : default;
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
    }

    /// <summary>ReshapePixelCache(): the same pixels in rows of another length. What does not fit is lost.</summary>
    public static void Reshape(Image image, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size `{image.Attributes.SourceName}'");
        if ((long)width * height > (long)image.Width * image.Height) throw new MagickException($"width or height exceeds limit `{image.Attributes.SourceName}'");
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
            throw new MagickException($"geometry does not contain image `{image.Attributes.SourceName}'");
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
        bool same = ReferenceEquals(image, source);
        using Image original = same ? source.Clone() : source;
        int ch = image.Channels, from = original.Channels, width = region.Width;
        bool whole = ch == from && Array.TrueForAll(update, static u => u) && image.IsGray == source.IsGray && image.HasAlpha == source.HasAlpha;
        RowParallel.ForRange(region.Height, (long)width * ch * 2, (first, last) =>
        {
            float[] row = ArrayPool<float>.Shared.Rent(Math.Max(width * from, 1));
            try
            {
                for (int y = first; y < last; y++)
                {
                    Span<float> s = row.AsSpan(0, width * from), d = image.MutableRow(top + y).Slice(left * ch, width * ch);
                    VirtualPixels.CopyRow(original, region.X, region.Y + y, width, s);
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
}
