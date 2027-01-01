namespace MagickSharp.Operators;

/// <summary>Port of the pixel-moving parts of MagickCore/transform.c, plus IntegralRotateImage() from shear.c.</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterTransform(OperatorTable table)
    {
        table.Each("-flip", 0, static (image, _) => Transform.Flip(image));
        table.Each("-flop", 0, static (image, _) => Transform.Flop(image));
        table.Each("-transpose", 0, static (image, _) => Transform.Transpose(image));
        table.Each("-transverse", 0, static (image, _) => Transform.Transverse(image));
        table.Each("-auto-orient", 0, static (image, args) =>
        {
            if (args.Settings.Option("orient") is { } orient)
                image.Attributes.Orientation = OptionParser.Enum<Orientation>(orient);
            Transform.AutoOrient(image);
        });
        table.Each("-roll", 1, static (image, args) =>
        {
            GeometryFlags flags = ImageGeometry.ParsePage(image, args[0], out Rect r);
            if ((flags & GeometryFlags.Percent) != 0)
            {
                r.X = (int)((double)r.X * image.Width / 100.0);
                r.Y = (int)((double)r.Y * image.Height / 100.0);
            }
            Transform.Roll(image, r.X, r.Y);
        });
        table.Each("-chop", 1, static (image, args) =>
        {
            ImageGeometry.ParseGravity(image, args[0], out Rect r);
            if (!Transform.Chop(image, r)) Session.Notify($"geometry does not contain image `{image.Attributes.FileName}'");
        });
        table.Each("-shave", 1, static (image, args) =>
        {
            ImageGeometry.ParsePage(image, args[0], out Rect r);
            if (!Transform.Shave(image, r.Width, r.Height)) Session.Notify($"geometry does not contain image `{image.Attributes.FileName}'");
        });
        table.Each("-splice", 1, static (image, args) =>
        {
            ImageGeometry.ParseGravity(image, args[0], out Rect r);
            Transform.Splice(image, r);
        });
        table.Each("-extent", 1, static (image, args) =>
        {
            ImageGeometry.ParseGravity(image, args[0], out Rect r);
            if (r.Width == 0) r.Width = image.Width;
            if (r.Height == 0) r.Height = image.Height;
            Transform.Extent(image, r);
        });
        table.Each("-trim", 0, static (image, args) => Transform.Trim(image, args.Settings.Background));
        table.List("-crop", 1, static (context, args) =>
        {
            List<Image> result = [];
            foreach (Image image in context.Images)
            {
                List<Image> tiles = Transform.CropToTiles(image, args[0]);
                if (tiles.Count == 0) result.Add(image);
                else result.AddRange(tiles);
            }
            context.ReplaceImages(result);
        });
    }
}

/// <summary>
/// Operators that move pixels without resampling. Each edits the image in place; those that take a rectangle return
/// false, leaving the image alone, when the rectangle does not fit (a warning in the original).
/// </summary>
public static partial class Transform
{
    /// <summary>An uninitialised image of another size carrying everything CloneImage() copies, the scaled page included.</summary>
    internal static Image NewCanvas(Image image, int width, int height, Colorspace? colorspace = null, bool? hasAlpha = null)
    {
        Image canvas = image.CloneEmpty(width, height, colorspace, hasAlpha);
        canvas.DropMasks();
        canvas.Attributes.Page = ImageGeometry.ScalePage(image, width, height);
        return canvas;
    }

    /// <summary>
    /// Moves the pixels and page of <paramref name="result"/>, a new image made from <paramref name="image"/>, into it.
    /// Masks go, unless <paramref name="mapMask"/>, the same operator again, gives the new image its own.
    /// </summary>
    internal static void Adopt(Image image, Image result, Action<Image>? mapMask = null)
    {
        Rect page = result.Attributes.Page;
        Renew(image, result, mapMask);
        image.Attributes.Page = page;
    }

    /// <summary><see cref="Adopt"/> without the page.</summary>
    internal static void Renew(Image image, Image result, Action<Image>? mapMask = null)
    {
        PixelMasks? masks = image.Masks;
        ImageAttributes attributes = image.Attributes;
        if (masks is null)
        {
            image.ReplacePixels(result);
            return;
        }
        image.DropMasks();
        result.DropMasks();
        int width = image.Width, height = image.Height;
        image.ReplacePixels(result);
        if (mapMask is null) return;
        image.Masks = masks.Map(mask =>
        {
            Image mapped = mask.Clone();
            mapped.Attributes = attributes.Clone();
            mapped.Attributes.Page = default;
            mapped.Attributes.ChannelMask = ChannelMask.Default;
            mapMask(mapped);
            return mapped;
        });
    }

    /// <summary>FlipImage(): mirrors rows vertically.</summary>
    public static void Flip(Image image)
    {
        if (MetaPlanes.Split(image, plane => Flip(plane))) return;
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) image.Row(image.Height - 1 - y).CopyTo(result.MutableRow(y));
        });
        Renew(image, result, Flip);
        Rect page = image.Attributes.Page;
        if (page.Height != 0) page.Y = page.Height - image.Height - page.Y;
        image.Attributes.Page = page;
    }

    /// <summary>FlopImage(): mirrors columns horizontally.</summary>
    public static void Flop(Image image)
    {
        if (MetaPlanes.Split(image, plane => Flop(plane))) return;
        MirrorRows(image, flip: false);
        Rect page = image.Attributes.Page;
        if (page.Width != 0) page.X = page.Width - image.Width - page.X;
        image.Attributes.Page = page;
    }

    private static void MirrorRows(Image image, bool flip)
    {
        Image result = image.CloneEmpty(image.Width, image.Height);
        PixelLayout.Dispatch(image.Channels, new MirrorAction(image, result, flip));
        Renew(image, result, mask => MirrorRows(mask, flip));
    }

    private readonly struct MirrorAction(Image source, Image result, bool flip) : IPixelLayoutAction
    {
        public void Run<TLayout>() where TLayout : struct, ICopyLayout
        {
            Image s = source, d = result;
            bool upsideDown = flip;
            RowParallel.ForRange(s.Height, s.Stride, (from, to) =>
            {
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<float> p = s.Row(upsideDown ? s.Height - 1 - y : y);
                    Span<float> q = d.MutableRow(y);
                    int n = TLayout.Channels;
                    while (p.Length >= n && q.Length >= n)
                    {
                        int rest = p.Length - n;
                        TLayout.Copy(p[rest..], q);
                        p = p[..rest];
                        q = q[n..];
                    }
                }
            });
        }
    }

    /// <summary>TransposeImage(): mirrors along the top-left to bottom-right diagonal.</summary>
    public static void Transpose(Image image)
    {
        if (MetaPlanes.Split(image, plane => Transpose(plane))) return;
        Image result = NewCanvas(image, image.Height, image.Width);
        SwapAxes(image, result, flipColumns: false, flipRows: false);
        result.Attributes.Page = Swap(result.Attributes.Page);
        Adopt(image, result, Transpose);
    }

    /// <summary>TransverseImage(): mirrors along the bottom-left to top-right diagonal.</summary>
    public static void Transverse(Image image)
    {
        if (MetaPlanes.Split(image, plane => Transverse(plane))) return;
        Image result = NewCanvas(image, image.Height, image.Width);
        SwapAxes(image, result, flipColumns: true, flipRows: true);
        Rect page = Swap(result.Attributes.Page);
        if (page.Width != 0) page.X = page.Width - result.Width - page.X;
        if (page.Height != 0) page.Y = page.Height - result.Height - page.Y;
        result.Attributes.Page = page;
        Adopt(image, result, Transverse);
    }

    /// <summary>IntegralRotateImage(): rotates clockwise by <paramref name="rotations"/> quarter turns.</summary>
    public static void RotateQuarterTurns(Image image, int rotations)
    {
        if (MetaPlanes.Split(image, plane => RotateQuarterTurns(plane, rotations))) return;
        rotations &= 3;
        Rect page = image.Attributes.Page;
        switch (rotations)
        {
            case 0: return;
            case 2:
                MirrorRows(image, flip: true);
                if (page.Width != 0) page.X = page.Width - image.Width - page.X;
                if (page.Height != 0) page.Y = page.Height - image.Height - page.Y;
                break;
            default:
            {
                Image result = image.CloneEmpty(image.Height, image.Width);
                SwapAxes(image, result, flipColumns: rotations == 3, flipRows: rotations == 1);
                Renew(image, result, mask => RotateQuarterTurns(mask, rotations));
                page = Swap(page);
                if (rotations == 1 && page.Width != 0) page.X = page.Width - image.Width - page.X;
                if (rotations == 3 && page.Height != 0) page.Y = page.Height - image.Height - page.Y;
                break;
            }
        }
        image.Attributes.Page = page;
    }

    private static Rect Swap(Rect r) => new(r.Y, r.X, r.Height, r.Width);

    /// <summary>
    /// result(x, y) = source(column y, row x), each source axis optionally reversed. Works on tiles, because one of
    /// the two images is always walked across its rows.
    /// </summary>
    private static void SwapAxes(Image source, Image result, bool flipColumns, bool flipRows)
        => PixelLayout.Dispatch(source.Channels, new SwapAxesAction(source, result, flipColumns, flipRows));

    private readonly struct SwapAxesAction(Image source, Image result, bool flipColumns, bool flipRows) : IPixelLayoutAction
    {
        private const int TileRows = 16, TileColumns = 64;

        public void Run<TLayout>() where TLayout : struct, ICopyLayout
        {
            Image s = source, d = result;
            bool reverseColumns = flipColumns, reverseRows = flipRows;
            // Whole tiles per range, so no tile is split between threads.
            int bands = (d.Height + TileRows - 1) / TileRows;
            RowParallel.ForRange(bands, (long)d.Stride * TileRows, (from, to) =>
            {
                int width = d.Width, stride = d.Stride, n = TLayout.Channels;
                for (int band = from; band < to; band++)
                {
                    int top = band * TileRows, height = Math.Min(TileRows, d.Height - top);
                    int column = reverseColumns ? s.Width - top - height : top;
                    Span<float> target = d.MutablePixels.Slice(top * stride, height * stride);
                    for (int left = 0; left < width; left += TileColumns)
                    {
                        int right = Math.Min(left + TileColumns, width);
                        for (int x = left; x < right; x++)
                        {
                            ReadOnlySpan<float> p = s.Row(reverseRows ? s.Height - 1 - x : x).Slice(column * n, height * n);
                            int o = x * n;
                            if (reverseColumns)
                                for (; p.Length >= n; o += stride)
                                {
                                    int rest = p.Length - n;
                                    TLayout.Copy(p[rest..], target[o..]);
                                    p = p[..rest];
                                }
                            else
                                for (; p.Length >= n; o += stride, p = p[n..]) TLayout.Copy(p, target[o..]);
                        }
                    }
                }
            });
        }
    }

    /// <summary>AutoOrientImage(): undoes the orientation recorded by the camera.</summary>
    public static void AutoOrient(Image image)
    {
        switch (image.Attributes.Orientation)
        {
            case Orientation.TopRight: Flop(image); break;
            case Orientation.BottomRight: RotateQuarterTurns(image, 2); break;
            case Orientation.BottomLeft: Flip(image); break;
            case Orientation.LeftTop: Transpose(image); break;
            case Orientation.RightTop: RotateQuarterTurns(image, 1); break;
            case Orientation.RightBottom: Transverse(image); break;
            case Orientation.LeftBottom: RotateQuarterTurns(image, 3); break;
        }
        image.Attributes.Orientation = Orientation.TopLeft;
    }

    /// <summary>RollImage(): shifts pixels cyclically.</summary>
    public static void Roll(Image image, int dx, int dy)
    {
        if (MetaPlanes.Split(image, plane => Roll(plane, dx, dy))) return;
        int w = image.Width, h = image.Height, ch = image.Channels;
        dx = ((dx % w) + w) % w;
        dy = ((dy % h) + h) % h;
        if (dx == 0 && dy == 0) return;
        Image result = image.CloneEmpty(w, h);
        RowParallel.ForRange(h, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y >= dy ? y - dy : y - dy + h);
                Span<float> d = result.MutableRow(y);
                int split = (w - dx) * ch;
                s[split..].CopyTo(d);
                s[..split].CopyTo(d[(dx * ch)..]);
            }
        });
        image.ReplacePixels(result);
        // The masks roll as well, but only once the pixels are written.
        image.Masks = image.Masks?.Map(mask =>
        {
            Image rolled = mask.Clone();
            Roll(rolled, dx, dy);
            return rolled;
        });
    }

    /// <summary>ExcerptImage(): any rectangle, resolving pixels outside the image with the virtual-pixel method.</summary>
    public static void Excerpt(Image image, Rect r)
    {
        if (MetaPlanes.Split(image, plane => Excerpt(plane, r))) return;
        Image result = NewCanvas(image, r.Width, r.Height);
        RowParallel.ForRange(r.Height, result.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) VirtualPixels.CopyRow(image, r.X, r.Y + y, r.Width, result.MutableRow(y));
        });
        Adopt(image, result, mask => Excerpt(mask, r));
    }

    /// <summary>ChopImage(): removes a rectangle's columns and rows.</summary>
    public static bool Chop(Image image, Rect r)
    {
        if (MetaPlanes.Split(image, plane => Chop(plane, r))) return true;
        long x = r.X, y = r.Y, w = r.Width, h = r.Height;
        if (x < 0) { w += x; x = 0; }
        if (y < 0) { h += y; y = 0; }
        if ((r.X < 0 && w <= 0) || (r.Y < 0 && h <= 0) || x > image.Width || y > image.Height) return false;
        w = Math.Min(w, image.Width - x);
        h = Math.Min(h, image.Height - y);
        if (w >= image.Width || h >= image.Height) return false;
        int ch = image.Channels, before = (int)x * ch, after = (int)(x + w) * ch, top = (int)y, gap = (int)h;
        Image result = NewCanvas(image, image.Width - (int)w, image.Height - gap);
        RowParallel.ForRange(result.Height, result.Stride, (from, to) =>
        {
            for (int i = from; i < to; i++)
            {
                ReadOnlySpan<float> s = image.Row(i < top ? i : i + gap);
                Span<float> d = result.MutableRow(i);
                s[..before].CopyTo(d);
                s[after..].CopyTo(d[before..]);
            }
        });
        Adopt(image, result, mask => Chop(mask, r));
        return true;
    }

    /// <summary>ShaveImage(): removes a border from all four sides.</summary>
    public static bool Shave(Image image, int width, int height)
    {
        if (2L * width >= image.Width || 2L * height >= image.Height) return false;
        Rect page = image.Attributes.Page;
        if (!Crop(image, new(width + page.X, height + page.Y, image.Width - 2 * width, image.Height - 2 * height)))
            return false;
        page = image.Attributes.Page;
        image.Attributes.Page = new(page.X - width, page.Y - height, page.Width - 2 * width, page.Height - 2 * height);
        return true;
    }

    /// <summary>
    /// SetImageColorspace(sRGB) on a gray image: the same values in three channels, without converting them.
    /// </summary>
    internal static void GrayToColor(Image image)
    {
        if (!image.IsGray) return;
        Image color = image.CloneEmpty(image.Width, image.Height, Colorspace.sRGB);
        int from = image.Channels, to = color.Channels;
        RowParallel.ForRange(image.Height, color.Stride, (first, last) =>
        {
            for (int y = first; y < last; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<float> d = color.MutableRow(y);
                for (int i = 0, o = 0; i < s.Length; i += from, o += to)
                {
                    d[o] = d[o + 1] = d[o + 2] = s[i];
                    if (from == 2) d[o + 3] = s[i + 1];
                }
            }
        });
        image.ReplacePixels(color);
    }

    /// <summary>
    /// SetPixelCacheVirtualMethod(): also lets the image hold the colours found outside it.
    /// </summary>
    internal static void UseVirtualPixel(Image image, VirtualPixelMethod method)
    {
        image.Attributes.VirtualPixel = method;
        PixelColor background = image.Attributes.Background;
        // An alpha channel that is there but does not blend, e.g. after -alpha deactivate, is made opaque, too.
        if (!image.Blends && (method == VirtualPixelMethod.Transparent || method == VirtualPixelMethod.Background && background.HasAlpha))
            AlphaChannel.Set(image, Quantum.Opaque);
        if (method == VirtualPixelMethod.Background && !background.IsGray) GrayToColor(image);
    }
}
