namespace MagickSharp.Operators;

/// <summary>
/// Runs operators on images with meta channels. The original's kernels treat a meta channel like a colour channel that is
/// independent of the others, so an operator that does the same here runs once on the picture and then once on each meta
/// channel, as a gray image with the alpha channel of the picture. Operators that change only colours leave
/// meta channels alone (<see cref="Image.ReplacePixels"/> keeps them), and some handle them on their own.
/// </summary>
internal static class MetaPlanes
{
    /// <summary>The bit of the first meta channel in a <see cref="ChannelMask"/> (MetaPixelChannels).</summary>
    public const int FirstChannel = 10;

    /// <summary>
    /// For an operator that treats channels alike and independently: false if the image has no meta channels. Otherwise runs
    /// <paramref name="run"/>, the operator itself, on the picture and on each meta channel as an image, and returns true.
    /// </summary>
    internal static bool Split(Image image, Action<Image> run)
    {
        int count = image.MetaChannels;
        if (count == 0) return false;
        using Image source = image.Clone();
        image.SetMetaChannels(0);
        image.Guide = source;
        run(image);
        image.Synchronize();
        image.Guide = null;
        for (int m = 0; m < count; m++)
        {
            using Image plane = Plane(source, m);
            run(plane);
            plane.Synchronize();
            image.SetMetaPlane(m, plane);
        }
        image.Settle();
        return true;
    }

    /// <summary>
    /// Runs <paramref name="run"/> on each meta channel that the channel mask selects, as a gray image without alpha whose
    /// pixels are then written back. Masks apply.
    /// </summary>
    internal static void Update(Image image, Action<Image> run)
    {
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            using Image plane = Unmasked(image, m);
            run(plane);
            plane.Synchronize();
            image.SetMetaPlane(m, plane);
        }
    }

    internal delegate void RowAction(int channel, int y, Span<float> row);

    /// <summary>
    /// <see cref="Update"/> row by row, for operators in which the picture decides about the meta channels. Called before the
    /// picture changes.
    /// </summary>
    internal static void UpdateRows(Image image, RowAction action, int cost = 4)
    {
        for (int m = 0; m < image.MetaChannels; m++)
        {
            if (!image.UpdatesMeta(m)) continue;
            int channel = m;
            using Image plane = Unmasked(image, m);
            RowParallel.For(plane.Height, (long)plane.Width * cost, y => action(channel, y, plane.MutableRow(y)));
            plane.Synchronize();
            image.SetMetaPlane(m, plane);
        }
    }

    /// <summary>A meta channel whose writes are not blended under a mask; that happens with those of the picture.</summary>
    internal static Image Unmasked(Image image, int m, bool withAlpha = false)
    {
        Image plane = Plane(image, m, withAlpha);
        if (image.IsMasked) plane.Masks = image.Masks! with { Write = null, Composite = null };
        return plane;
    }

    /// <summary>All meta channels as images of their own, which the caller disposes.</summary>
    internal static Image[] All(Image source, bool withAlpha = true)
    {
        if (source.MetaChannels == 0) return [];
        Image[] planes = new Image[source.MetaChannels];
        for (int m = 0; m < planes.Length; m++) planes[m] = Plane(source, m, withAlpha);
        return planes;
    }

    /// <summary>A meta channel as an image to run an operator on: gray, with the alpha channel, masks and settings of the picture.</summary>
    internal static Image Plane(Image source, int index, bool withAlpha = true)
    {
        Image plane = source.MetaPlane(index, withAlpha);
        ChannelMask mask = source.Attributes.ChannelMask;
        plane.Attributes.ChannelMask = mask & (ChannelMask.Alpha | ChannelMask.Sync) | (source.UpdatesMeta(index) ? ChannelMask.Red : 0);
        plane.Masks = source.Masks;
        plane.Attributes.Background = Black(plane.Attributes.Background);
        plane.Attributes.BorderColor = Black(plane.Attributes.BorderColor);
        plane.Attributes.MatteColor = Black(plane.Attributes.MatteColor);
        plane.Attributes.VirtualPixel = Outside(plane.Attributes.VirtualPixel);
        plane.Guide = source;
        return plane;
    }

    private static PixelColor Black(PixelColor color) => new(0, 0, 0, color.Alpha, 0, color.Colorspace, color.HasAlpha);

    private static VirtualPixelMethod Outside(VirtualPixelMethod method)
        => method is VirtualPixelMethod.White or VirtualPixelMethod.Gray or VirtualPixelMethod.Mask ? VirtualPixelMethod.Black : method;
}
