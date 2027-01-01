namespace MagickSharp.Operators;

/// <summary>Port of AppendImages() and SmushImages() (MagickCore/image.c).</summary>
public static class ImageJoiner
{
    /// <summary>Joins images top to bottom (<paramref name="stack"/>) or left to right, placed by their gravity.</summary>
    public static Image Append(IReadOnlyList<Image> images, bool stack)
    {
        Image first = images[0];
        (int width, int height) = JoinedSize(images, stack, 0);
        // Images that are all known to be bilevel keep the colorspace of the first.
        bool bilevel = images.All(static i => i.Attributes.Type == ImageType.Bilevel);
        bool mixed = !bilevel && images.Any(i => i.Colorspace != first.Colorspace), alpha = images.Any(i => i.HasAlpha);
        PixelColor back = first.Attributes.Background;
        Colorspace space = mixed || (first.IsGray && !back.IsGray) ? Colorspace.sRGB : first.Colorspace;
        Image result = first.CloneEmpty(width, height, space, alpha || back.HasAlpha);
        if (space != first.Colorspace) result.Attributes.Describe(space);
        result.SetMetaChannels(first.MetaChannels); // which stay empty
        result.Attributes.Depth = images.Max(i => i.Attributes.Depth);
        result.Attributes.StorageClass = StorageClass.Direct;
        float[] pixel = new float[result.Channels];
        result.SetPixel(pixel, ColorspaceTransform.Conform(back, space, first));

        // Rows are independent, so each one is assembled in a single pass: background, then the pieces crossing it.
        (Image Image, int X, int Y)[] pieces = new (Image, int, int)[images.Count];
        for (int i = 0, x = 0, y = 0; i < images.Count; i++)
        {
            Image next = images[i];
            Rect place = new(0, 0, width, height);
            Geometry.AdjustForGravity(next.Width, next.Height, next.Attributes.Gravity, ref place);
            pieces[i] = (next, stack ? -place.X : x, stack ? y : -place.Y);
            x += next.Width;
            y += next.Height;
        }
        int ch = result.Channels;
        RowParallel.ForRange(height, result.Stride, (from, to) =>
        {
            for (int row = from; row < to; row++)
            {
                Span<float> d = result.MutableRow(row);
                int filled = 0;
                foreach ((Image image, int x, int y) in pieces)
                {
                    if (row < y || row >= y + image.Height) continue;
                    Canvas.Repeat(pixel, d[(filled * ch)..(x * ch)]);
                    LayoutConverter.Convert(image.Row(row - y), image.ColorChannels, image.HasAlpha,
                        d.Slice(x * ch, image.Width * ch), result.ColorChannels, result.HasAlpha);
                    filled = x + image.Width;
                }
                Canvas.Repeat(pixel, d[(filled * ch)..]);
            }
        });
        return result;
    }

    /// <summary>As <see cref="Append"/>, but pushes neighbours together over transparent parts, then apart by <paramref name="offset"/>.</summary>
    public static Image Smush(IReadOnlyList<Image> images, bool stack, int offset)
    {
        Image first = images[0];
        (int width, int height) = JoinedSize(images, stack, offset);
        Image result = Canvas.Create(first, width, height, first.Attributes.Background, images.Any(i => i.HasAlpha));
        result.Attributes.Page = Canvas.ScalePage(first, width, height);
        int x = 0, y = 0;
        for (int i = 0; i < images.Count; i++)
        {
            Image image = images[i];
            Rect place = Place(image);
            int gap = i == 0 ? 0 : (stack ? RowGap(images[i - 1], image) : ColumnGap(images[i - 1], image)) - offset;
            if (stack)
            {
                y -= gap;
                Compositor.Composite(result, image, ComposeOperator.Over, true, -place.X, y);
                y += image.Height;
            }
            else
            {
                x -= gap;
                Compositor.Composite(result, image, ComposeOperator.Over, true, x, -place.Y);
                x += image.Width;
            }
        }
        // The canvas was sized for no overlap; drop what the smushing saved.
        (int w, int h) = stack ? (width, y) : (x, height);
        if (w == width && h == height) return result;
        Image cut = result.CloneEmpty(w, h, clear: true);
        for (int row = 0; row < Math.Min(h, height); row++)
            result.Row(row)[..Math.Min(cut.Stride, result.Stride)].CopyTo(cut.MutableRow(row));
        cut.SetMetaChannels(result.MetaChannels);
        for (int m = 0; m < cut.MetaChannels; m++)
            for (int row = 0; row < Math.Min(h, height); row++)
                result.MetaRow(m, row)[..Math.Min(w, width)].CopyTo(cut.MutableMetaRow(m, row));
        result.Dispose();
        return cut;

        Rect Place(Image image)
        {
            Rect r = new(0, 0, width, height);
            Geometry.AdjustForGravity(image.Width, image.Height, image.Attributes.Gravity, ref r);
            return r;
        }

        // Transparent columns between two neighbours, at the row where they come closest (SmushXGap).
        int ColumnGap(Image left, Image right)
        {
            int leftY = Place(left).Y, rightY = Place(right).Y, gap = right.Width;
            for (int row = 0; row < height; row++)
            {
                int a = left.Width - 1, b = 0;
                while (a > 0 && IsClear(left, a, leftY + row) && left.Width - a - 1 < gap) a--;
                a = left.Width - a - 1;
                while (b < right.Width && IsClear(right, b, rightY + row) && b + a < gap) b++;
                gap = Math.Min(gap, a + b);
            }
            return gap;
        }

        int RowGap(Image top, Image bottom)
        {
            int topX = Place(top).X, bottomX = Place(bottom).X, gap = bottom.Height;
            for (int column = 0; column < width; column++)
            {
                int a = top.Height - 1, b = 0;
                while (a > 0 && IsClear(top, topX + column, a) && top.Height - a - 1 < gap) a--;
                a = top.Height - a - 1;
                while (b < bottom.Height && IsClear(bottom, bottomX + column, b) && b + a < gap) b++;
                gap = Math.Min(gap, a + b);
            }
            return gap;
        }
    }

    private static bool IsClear(Image image, int x, int y)
    {
        if (!image.HasAlpha) return false;
        if (VirtualPixels.TryResolve(image, ref x, ref y)) return image.Row(y)[x * image.Channels + image.AlphaIndex] == 0f;
        Span<float> pixel = stackalloc float[image.Channels];
        VirtualPixels.FillConstant(image, pixel);
        return pixel[image.AlphaIndex] == 0f;
    }

    private static (int Width, int Height) JoinedSize(IReadOnlyList<Image> images, bool stack, int offset)
    {
        int along = 0, across = 0;
        for (int i = 0; i < images.Count; i++)
        {
            along += stack ? images[i].Height : images[i].Width;
            across = Math.Max(across, stack ? images[i].Width : images[i].Height);
            if (i > 0) along = Math.Max(along + offset, 0);
        }
        return stack ? (across, along) : (along, across);
    }
}
