namespace MagickSharp.Operators;

/// <summary>CropImage() (transform.c), needed by the relaxation blends and the layer operators.</summary>
internal static class Cropper
{
    public static Image Crop(Image image, Rect geometry)
    {
        Rect box = image.Attributes.Page;
        if (box.Width == 0 || box.Height == 0) (box.Width, box.Height) = (image.Width, image.Height);
        Rect page = geometry;
        if (page.Width == 0) page.Width = box.Width;
        if (page.Height == 0) page.Height = box.Height;
        if ((long)box.X - page.X >= page.Width || (long)box.Y - page.Y >= page.Height
            || (long)page.X - box.X > image.Width || (long)page.Y - box.Y > image.Height)
        {
            Session.Notify($"geometry does not contain image (\"{geometry.Width}x{geometry.Height}{CFormat.Signed(geometry.X)}{CFormat.Signed(geometry.Y)}\") `{image.Attributes.FileName}'");
            // Nothing in common: one transparent pixel parked outside the canvas.
            Image shell = Canvas.Create(image, 1, 1, image.Attributes.Background with { Alpha = 0, HasAlpha = true });
            shell.Attributes.Page = box with { X = -1, Y = -1 };
            if (shell.Attributes.Dispose == DisposeMethod.Background) shell.Attributes.Dispose = DisposeMethod.None;
            return shell;
        }
        (page.X, page.Width) = Axis(page.X, page.Width, box.X, image.Width, geometry.Width);
        (page.Y, page.Height) = Axis(page.Y, page.Height, box.Y, image.Height, geometry.Height);
        box.X += page.X;
        box.Y += page.Y;
        if (page.Width <= 0 || page.Height <= 0) throw new MagickException("geometry does not contain image");
        Image crop = image.CloneEmpty(page.Width, page.Height);
        crop.DropMasks();
        Rect canvas = image.Attributes.Page;
        if (box.X + box.Width > canvas.Width || box.Y + box.Height > canvas.Height) (canvas.Width, canvas.Height) = (box.Width, box.Height);
        crop.Attributes.Page = canvas with { X = box.X, Y = box.Y };
        int ch = image.Channels;
        RowParallel.ForRange(crop.Height, crop.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) image.Row(page.Y + y).Slice(page.X * ch, crop.Stride).CopyTo(crop.MutableRow(y));
        });
        crop.CropMetaChannels(image, page.X, page.Y);
        crop.Masks = image.Masks?.Map(mask => Crop(mask, page));
        return crop;
    }

    /// <summary>Resolves one axis of the crop region against the image.</summary>
    private static (int Start, int Length) Axis(int start, int length, int box, int size, int requested)
    {
        if (start < 0 && box >= 0)
        {
            length = length + start - box;
            start = 0;
        }
        else
        {
            length -= box - start;
            start = Math.Max(start - box, 0);
        }
        if ((long)start + length > size) length = size - start;
        if (requested != 0 && length > requested) length = requested;
        return (start, length);
    }
}
