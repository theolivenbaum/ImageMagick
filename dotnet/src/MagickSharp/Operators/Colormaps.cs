using System.Buffers;
using System.Runtime.Intrinsics;
using S = System.Runtime.Intrinsics.Vector128<float>;

namespace MagickSharp.Operators;

/// <summary>
/// Operators on images with a colormap (PseudoClass). The original changes the entries of the colormap, and some operators then
/// write them over the pixels (SyncImage()). That shows wherever the two differ: the colormap keeps the alpha values it had when
/// alpha is negated, knows no black, follows other rules than the pixels for -channel, and does not know about masks.
/// </summary>
internal static class Colormaps
{
    /// <summary>
    /// Changes the colormap and, if <paramref name="syncs"/>, writes it over the pixels. Returns false when the image has none
    /// (any more); then nothing happened but that it is stored directly.
    /// </summary>
    /// <param name="change">Gets the colormap as an image of one row.</param>
    /// <param name="pixels">What the original does to the pixels themselves before it writes the colormap over them, if anything.</param>
    /// <param name="keepsAlpha">Whether the alpha values of the colormap stay as they are, whatever happens to those of the pixels.</param>
    public static bool Apply(Image image, Action<Image> change, Action<Image>? pixels, bool syncs, bool keepsAlpha = false)
    {
        ImageAttributes a = image.Attributes;
        if (a.StorageClass != StorageClass.Pseudo) return false;
        if (!Locate(image, out Image source, out byte[]? indices))
        {
            ImageTypes.SetDirect(image);
            return false;
        }
        PixelColor[] map = a.Colormap!, next = Change(image, map, change, keepsAlpha);
        bool stale = a.ColormapAlphaIsStale, masked = image.IsMasked;
        // Where there are no indexes, a picture of the colours says which entry a pixel has. It is needed if the pixels may differ:
        // on a gray image -channel rules the samples and the red of the colormap, but not its green and blue.
        bool keep = indices is null && (masked || !ReferenceEquals(source, image) || image.IsGray && (a.ChannelMask & ChannelMask.Red) == 0);
        Image? picture = null;
        if (keep || syncs && masked)
        {
            picture = source.Clone();
            picture.DropMasks();
            Write(source, indices, map, next, picture);
        }
        if (pixels is not null && (!syncs || masked || image.MetaChannels > 0))
        {
            pixels(image);
            image.Synchronize();
        }
        if (syncs && masked) image.Overwrite(picture!);
        else if (syncs) Write(source, indices, map, next, image);
        a.StorageClass = StorageClass.Pseudo;
        a.Colormap = next;
        a.ColormapAlphaIsStale = !syncs && image.HasAlpha && (stale || keepsAlpha);
        if (keep) image.KeepIndexed(picture!);
        if (indices is not null) image.AttachIndexes(indices, next);
        return true;
    }

    /// <summary>
    /// SyncImage() and SetImageStorageClass(DirectClass): the pixels take the colours of the colormap, which is then no longer
    /// used. Most often they have them already.
    /// </summary>
    public static void Resolve(Image image)
    {
        ImageAttributes a = image.Attributes;
        if (a.StorageClass != StorageClass.Pseudo) return;
        if (Locate(image, out Image source, out byte[]? indices))
        {
            if (image.IsMasked)
            {
                using Image picture = source.Clone();
                picture.DropMasks();
                Write(source, indices, a.Colormap!, a.Colormap!, picture);
                image.Overwrite(picture);
            }
            else Write(source, indices, a.Colormap!, a.Colormap!, image);
            if (indices is not null) IndexPlane.Return(indices);
        }
        ImageTypes.SetDirect(image);
    }

    /// <summary>CycleColormapImage(): gives each pixel the colour that comes <paramref name="displacement"/> entries later.</summary>
    public static void Cycle(Image image, long displacement)
    {
        ImageAttributes a = image.Attributes;
        if (a.StorageClass != StorageClass.Pseudo || a.Colormap is not { Length: > 0 } map) return;
        if (!Locate(image, out Image source, out byte[]? indices))
        {
            ImageTypes.SetDirect(image);
            return;
        }
        int shift = (int)(displacement % map.Length);
        if (shift < 0) shift += map.Length;
        PixelColor[] moved = [.. map.AsSpan(shift), .. map.AsSpan(0, shift)];
        Write(source, indices, map, moved, image);
        a.ColormapAlphaIsStale = false;
        if (indices is null) return;
        Span<byte> targets = stackalloc byte[256];
        for (int k = 0; k < map.Length; k++) targets[k] = (byte)((k + shift) % map.Length);
        foreach (ref byte index in indices.AsSpan(0, image.Width * image.Height)) index = targets[index];
        // The pass of a mask must come first: it would take the image as written once more.
        image.Synchronize();
        image.AttachIndexes(indices, map);
    }

    /// <summary>
    /// Finds out which entry each pixel has: <paramref name="indices"/>, or if the colormap is larger than 256 colours, the
    /// entries are those that <paramref name="source"/> shows.
    /// </summary>
    private static bool Locate(Image image, out Image source, out byte[]? indices)
    {
        int count = image.Width * image.Height;
        source = Take(image) ?? image;
        indices = null;
        PixelColor[]? map = image.Attributes.Colormap;
        if (map is null) return false;
        if (!image.KnowsIndexes && !Quantization.HasColormap(source)) return false;
        if (map.Length > 256) return true;
        byte[] known = (image.FindIndexes(out PixelBuffer? owner) ?? source.FindIndexes(out owner))!;
        indices = IndexPlane.Rent(count);
        known.AsSpan(0, count).CopyTo(indices);
        owner!.Release();
        return true;
    }

    /// <summary>The colours that the colormap gives to the pixels, if an operator left others in the pixels.</summary>
    private static Image? Take(Image image)
    {
        if (image.TakeIndexed() is not { } picture) return null;
        Image own = picture.Clone();
        own.Attributes.StorageClass = StorageClass.Pseudo;
        own.Attributes.Colormap = image.Attributes.Colormap;
        own.Attributes.ColormapAlphaIsStale = image.Attributes.ColormapAlphaIsStale;
        return own;
    }

    /// <summary>Runs an operator on the entries of the colormap.</summary>
    private static PixelColor[] Change(Image image, PixelColor[] map, Action<Image> change, bool keepsAlpha)
    {
        Image strip = new(map.Length, 1, image.Colorspace, image.HasAlpha) { Attributes = image.Attributes.Clone() };
        strip.Attributes.StorageClass = StorageClass.Direct;
        strip.Attributes.Colormap = null;
        if (image.IsGray) strip.Attributes.ChannelMask |= ChannelMask.Red;
        Span<float> row = strip.MutableRow(0);
        bool black = strip.Channels == 4 && !strip.HasAlpha;
        for (int k = 0; k < map.Length; k++) Quantization.Store(row, k, strip.Channels, Entry(map[k], black));
        change(strip);
        PixelColor[] next = new PixelColor[map.Length];
        S[] values = ArrayPool<S>.Shared.Rent(map.Length);
        ColorOctree.LoadRow(strip, 0, values);
        for (int k = 0; k < next.Length; k++)
        {
            S c = values[k];
            next[k] = map[k] with { Red = c[0], Green = c[1], Blue = c[2], Alpha = strip.HasAlpha && !keepsAlpha ? c[3] : map[k].Alpha };
        }
        ArrayPool<S>.Shared.Return(values);
        strip.Dispose();
        return next;
    }

    /// <summary>Gives each pixel of <paramref name="target"/> the new colour of its entry.</summary>
    private static void Write(Image source, byte[]? indices, PixelColor[] map, PixelColor[] next, Image target)
    {
        int width = source.Width, n = target.Channels;
        bool black = n == 4 && !target.HasAlpha;
        S[] colors = new S[next.Length];
        for (int k = 0; k < colors.Length; k++) colors[k] = Entry(next[k], black);
        if (indices is not null)
        {
            RowParallel.ForRange(target.Height, target.Stride, (from, to) =>
            {
                for (int y = from; y < to; y++)
                {
                    Span<float> row = target.MutableRow(y);
                    ReadOnlySpan<byte> line = indices.AsSpan(y * width, width);
                    for (int x = 0; x < line.Length; x++) Quantization.Store(row, x, n, colors[line[x]]);
                }
            });
            return;
        }
        Dictionary<S, S> entries = new(map.Length);
        for (int k = 0; k < map.Length; k++) entries.TryAdd(Quantization.Key(source, map[k]), colors[k]);
        RowParallel.ForRange(target.Height, target.Stride * 8L, (from, to) =>
        {
            S[] pixels = ArrayPool<S>.Shared.Rent(width);
            for (int y = from; y < to; y++)
            {
                Quantization.LoadKeys(source, y, pixels);
                Span<float> row = target.MutableRow(y);
                S color = default;
                for (int x = 0; x < width; x++)
                {
                    if (x == 0 || pixels[x] != pixels[x - 1]) color = entries[pixels[x]];
                    Quantization.Store(row, x, n, color);
                }
            }
            ArrayPool<S>.Shared.Return(pixels);
        });
    }

    /// <summary>A colour in the form that <see cref="Quantization.Store"/> takes. The fourth sample of CMYK is black, which colormaps lack.</summary>
    private static S Entry(PixelColor c, bool black) => Vector128.Create((float)c.Red, (float)c.Green, (float)c.Blue, black ? 0f : (float)c.Alpha);
}
