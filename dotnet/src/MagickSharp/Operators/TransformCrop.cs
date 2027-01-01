using MagickSharp.Coders;

namespace MagickSharp.Operators;

public static partial class Transform
{
    /// <summary>
    /// CropImage(): keeps a rectangle given in virtual canvas coordinates. A rectangle that misses the image gives a
    /// transparent pixel; one that merely touches it returns false and changes nothing.
    /// </summary>
    public static bool Crop(Image image, Rect geometry) => Crop(image, geometry, quiet: false);

    internal static bool Crop(Image image, Rect geometry, bool quiet)
    {
        Rect canvas = image.Attributes.Page;
        if (canvas.Width == 0 || canvas.Height == 0) (canvas.Width, canvas.Height) = (image.Width, image.Height);
        long bx = canvas.X, by = canvas.Y, x = geometry.X, y = geometry.Y;
        long w = geometry.Width != 0 ? geometry.Width : canvas.Width;
        long h = geometry.Height != 0 ? geometry.Height : canvas.Height;
        if (bx - x >= w || by - y >= h || x - bx > image.Width || y - by > image.Height)
        {
            if (!quiet) Session.Notify($"geometry does not contain image (\"{geometry.Width}x{geometry.Height}{CFormat.Signed(geometry.X)}{CFormat.Signed(geometry.Y)}\") `{image.Attributes.FileName}'");
            ReplaceWithTransparentPixel(image);
            image.Attributes.Page = canvas with { X = -1, Y = -1 };
            if (image.Attributes.Dispose == DisposeMethod.Background) image.Attributes.Dispose = DisposeMethod.None;
            return true;
        }
        ClipToImage(ref x, ref w, bx, image.Width, geometry.Width);
        ClipToImage(ref y, ref h, by, image.Height, geometry.Height);
        if (w <= 0 || h <= 0) return false;
        Rect page = image.Attributes.Page;
        Rect placed = canvas with { X = (int)(bx + x), Y = (int)(by + y) };
        if ((long)placed.X + placed.Width > page.Width || (long)placed.Y + placed.Height > page.Height) page = placed;
        page.X = placed.X;
        page.Y = placed.Y;
        int left = (int)x * image.Channels, top = (int)y;
        Image result = image.CloneEmpty((int)w, (int)h);
        RowParallel.ForRange(result.Height, result.Stride, (from, to) =>
        {
            for (int i = from; i < to; i++) image.Row(top + i).Slice(left, result.Stride).CopyTo(result.MutableRow(i));
        });
        result.CropMetaChannels(image, (int)x, top);
        Renew(image, result, mask => Crop(mask, new((int)x, (int)y, (int)w, (int)h)));
        image.Attributes.Page = page;
        return true;
    }

    /// <summary>Turns canvas coordinates on one axis into image coordinates and clips them.</summary>
    private static void ClipToImage(ref long start, ref long length, long imageStart, int imageLength, int requested)
    {
        if (start < 0 && imageStart >= 0) length = Math.Max(length + start - imageStart, 0);
        else length = Math.Max(length - (imageStart - start), 0);
        start = start < 0 && imageStart >= 0 ? 0 : Math.Max(start - imageStart, 0);
        if (start + length > imageLength) length = imageLength - start;
        if (requested != 0 && length > requested) length = requested;
    }

    private static void ReplaceWithTransparentPixel(Image image)
    {
        PixelColor clear = image.Attributes.Background with { Alpha = Quantum.Transparent, HasAlpha = true };
        Rect page = image.Attributes.Page;
        Image pixel = NewBackground(image, 1, 1, ref clear);
        pixel.SetMetaChannels(image.MetaChannels);
        Renew(image, pixel);
        image.Attributes.Background = clear;
        image.Attributes.Page = page;
    }

    /// <summary>CropImageToTiles(): interprets -crop arguments, tiles included. Empty when nothing could be cropped.</summary>
    public static List<Image> CropToTiles(Image image, string argument)
    {
        GeometryFlags flags = ImageGeometry.ParseGravity(image, argument, out Rect g);
        if ((flags & GeometryFlags.Area) != 0) return CropToGrid(image, g, (flags & GeometryFlags.Aspect) != 0);
        List<Image> result = [];
        if ((g.Width == 0 && g.Height == 0) || (flags & (GeometryFlags.X | GeometryFlags.Y)) != 0)
        {
            if (!TryAddCrop(result, image, g)) return result;
            if ((flags & GeometryFlags.Aspect) != 0)
            {
                Rect page = result[0].Attributes.Page;
                result[0].Attributes.Page = new(page.X - g.X, page.Y - g.Y, g.Width, g.Height);
            }
            return result;
        }
        if (image.Width <= g.Width && image.Height <= g.Height) return [image.Clone()];
        Rect canvas = image.Attributes.Page;
        if (canvas.Width == 0) canvas.Width = image.Width;
        if (canvas.Height == 0) canvas.Height = image.Height;
        int width = g.Width != 0 ? g.Width : canvas.Width, height = g.Height != 0 ? g.Height : canvas.Height;
        for (long y = 0; y < canvas.Height; y += height)
            for (long x = 0; x < canvas.Width; x += width)
                if (!TryAddCrop(result, image, new((int)x, (int)y, width, height))) return result;
        return result;
    }

    /// <summary>The NxM@ form: equal tiles, overlapping by the offset (or with '!' extending past the edges).</summary>
    private static List<Image> CropToGrid(Image image, Rect g, bool extend)
    {
        List<Image> result = [];
        Rect page = image.Attributes.Page;
        int overlapX = Math.Abs(g.X), overlapY = Math.Abs(g.Y);
        double width = extend ? (double)image.Width + overlapX : (double)image.Width - overlapX;
        double height = extend ? (double)image.Height + overlapY : (double)image.Height - overlapY;
        // The original computes these unsigned: an overlap beyond the image wraps to a size that only the first tile can use.
        if (width < 0) width += 18446744073709551616.0;
        if (height < 0) height += 18446744073709551616.0;
        // With one or two tiles, the first is then too large for the original to create, and is left out. So is a tile that
        // ends before it starts.
        double tooLong = Math.ScaleB(1.0, 63);
        double dx = Math.Max(width / Math.Max(g.Width, 1), 1.0), dy = Math.Max(height / Math.Max(g.Height, 1), 1.0);
        for (double y = 0; y < height;)
        {
            bool tall = y == 0 && dy >= tooLong;
            (int top, int tileHeight) = Tile(ref y, dy, g.Y, extend, extend && g.Y == -1);
            tall |= tileHeight < 0;
            for (double x = 0; x < width;)
            {
                bool wide = x == 0 && dx >= tooLong;
                (int left, int tileWidth) = Tile(ref x, dx, g.X, extend, false);
                // A negative size is one that the original cannot create either.
                if ((tall || wide || tileWidth < 0 || tileHeight < 0) && left <= image.Width && top <= image.Height) continue;
                TryAddCrop(result, image, new(left + page.X, top + page.Y, Math.Max(tileWidth, 0), Math.Max(tileHeight, 0)), quiet: true);
            }
        }
        return result;
    }

    private static (int Start, int Length) Tile(ref double position, double step, int offset, bool extend, bool ignoreEnd)
    {
        int start = Round(extend ? position - Math.Max(offset, 0) : position - Math.Min(offset, 0));
        position += step;
        int end = Round(extend ? position + (ignoreEnd ? 0 : Math.Min(offset, 0)) : position + Math.Max(offset, 0));
        return (start, end - start);

        static int Round(double v)
            => (int)Math.Clamp(v - Math.Floor(v) < Math.Ceiling(v) - v ? Math.Floor(v) : Math.Ceiling(v), -(1 << 29), 1 << 29);
    }

    private static bool TryAddCrop(List<Image> list, Image image, Rect r, bool quiet = false)
    {
        Image tile = image.Clone();
        if (Crop(tile, r, quiet)) { list.Add(tile); return true; }
        tile.Dispose();
        return false;
    }

    /// <summary>TrimImage(): crops to the bounding box of what differs from the corner colours.</summary>
    /// <param name="background">The -background setting, which "trim:percent-background" compares edges with.</param>
    public static void Trim(Image image, PixelColor? background = null)
    {
        Rect box = BoundingBox.Find(image, background);
        int columns = image.Width, rows = image.Height;
        if (box.Width == 0 || box.Height == 0)
        {
            ReplaceWithTransparentPixel(image);
            image.Attributes.Page = new(-1, -1, columns, rows);
            return;
        }
        if (image.Attributes.Artifacts.TryGetValue("trim:minSize", out string? minimum)) GrowToMinimum(image, minimum, ref box);
        box.X += image.Attributes.Page.X;
        box.Y += image.Attributes.Page.Y;
        if (!Crop(image, box)) return;
        Coders.Metadata.PhotoshopResources.MoveClipPaths(image, columns, rows, box);
        Rect page = image.Attributes.Page;
        image.Attributes.Page = new(page.X == 0 ? box.X : page.X, page.Y == 0 ? box.Y : page.Y, columns, rows);
    }

    private static void GrowToMinimum(Image image, string text, ref Rect box)
    {
        Rect minimum = box;
        Geometry.ParseRect(text, ref minimum);
        if (box.Width >= minimum.Width && box.Height >= minimum.Height) return;
        int dx = Math.Max(minimum.Width - box.Width, 0), dy = Math.Max(minimum.Height - box.Height, 0);
        switch (image.Attributes.Gravity)
        {
            case Gravity.NorthWest or Gravity.West or Gravity.SouthWest: box.X -= dx; break;
            case Gravity.North or Gravity.Center or Gravity.South: box.X -= dx / 2; break;
        }
        switch (image.Attributes.Gravity)
        {
            case Gravity.NorthWest or Gravity.North or Gravity.NorthEast: box.Y -= dy; break;
            case Gravity.West or Gravity.Center or Gravity.East: box.Y -= dy / 2; break;
        }
        box.Width = Math.Min(Math.Max(box.Width, minimum.Width), image.Width);
        box.Height = Math.Min(Math.Max(box.Height, minimum.Height), image.Height);
        box.X = Math.Min(Math.Max(box.X, 0), image.Width - box.Width);
        box.Y = Math.Min(Math.Max(box.Y, 0), image.Height - box.Height);
    }
}
