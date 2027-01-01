namespace MagickSharp;

/// <summary>The parts of MagickCore/geometry.c that resolve a geometry string against an image.</summary>
public static class ImageGeometry
{
    /// <summary>ParseRegionGeometry(): the size (and offset) a -resize style argument means for this image.</summary>
    public static GeometryFlags ParseRegion(Image image, string text, out Rect region)
    {
        region = new(0, 0, image.Width, image.Height);
        GeometryFlags flags = Geometry.ParseMeta(text, ref region);
        if (flags == GeometryFlags.None) Invalid(text);
        return flags;
    }

    /// <summary>ParsePageGeometry(): like <see cref="ParseRegion"/>, relative to the virtual canvas.</summary>
    public static GeometryFlags ParsePage(Image image, string text, out Rect region)
    {
        Rect page = image.Attributes.Page;
        region = new(0, 0, page.Width != 0 ? page.Width : image.Width, page.Height != 0 ? page.Height : image.Height);
        GeometryFlags flags = Geometry.ParseRect(text, ref region);
        if (flags == GeometryFlags.None)
        {
            Invalid(text);
            return flags;
        }
        if ((flags & GeometryFlags.Percent) != 0) (region.Width, region.Height) = (image.Width, image.Height);
        flags = Geometry.ParseMeta(text, ref region);
        if ((flags & (GeometryFlags.Width | GeometryFlags.Height)) != 0
            && ((flags & GeometryFlags.Percent) != 0 || (flags & GeometryFlags.Separator) == 0))
        {
            if ((flags & GeometryFlags.Width) == 0) region.Width = region.Height;
            if ((flags & GeometryFlags.Height) == 0) region.Height = region.Width;
        }
        return flags;
    }

    /// <summary>ParseGravityGeometry(): a region placed by the image's gravity. Width or height may be 0 (not given).</summary>
    public static GeometryFlags ParseGravity(Image image, string text, out Rect region)
    {
        Rect page = image.Attributes.Page;
        int columns = image.Width, rows = image.Height;
        Gravity gravity = image.Attributes.Gravity;
        region = new(0, 0, page.Width != 0 ? page.Width : columns, page.Height != 0 ? page.Height : rows);
        GeometryFlags flags = Geometry.ParseRect(text, ref region);
        if (flags == GeometryFlags.None)
        {
            Invalid(text);
            return flags;
        }
        if ((flags & GeometryFlags.Percent) != 0)
        {
            if (gravity != Gravity.Undefined) flags |= GeometryFlags.X | GeometryFlags.Y;
            GeometryFlags status = Geometry.Parse(text, out GeometryInfo info);
            double sx = (status & GeometryFlags.Rho) == 0 ? 100.0 : info.Rho;
            double sy = (status & GeometryFlags.Sigma) == 0 ? sx : info.Sigma;
            region.Width = ToSize(sx * columns / 100.0 + 0.5);
            region.Height = ToSize(sy * rows / 100.0 + 0.5);
        }
        if ((flags & GeometryFlags.AspectRatio) != 0)
        {
            if (gravity != Gravity.Undefined) flags |= GeometryFlags.X | GeometryFlags.Y;
            Geometry.Parse(text, out GeometryInfo info);
            double wanted = info.Rho, actual = columns * Quantum.SafeReciprocal(rows);
            (region.Width, region.Height) = (columns, rows);
            bool changeHeight = (flags & GeometryFlags.Maximum) != 0 ? wanted < actual : wanted >= actual;
            if (changeHeight) region.Height = ToSize(rows * actual * Quantum.SafeReciprocal(wanted) + 0.5);
            else region.Width = ToSize(columns * wanted * Quantum.SafeReciprocal(actual) + 0.5);
        }
        int width = region.Width, height = region.Height;
        if (width == 0) region.Width = page.Width != 0 ? page.Width : columns;
        if (height == 0) region.Height = page.Height != 0 ? page.Height : rows;
        Geometry.AdjustForGravity(columns, rows, gravity, ref region);
        if (((flags & GeometryFlags.Less) != 0 && region.Width < columns && region.Height < rows)
            || ((flags & GeometryFlags.Greater) != 0 && region.Width > columns && region.Height > rows))
        {
            region = new(0, 0, columns, rows);
            return GeometryFlags.None;
        }
        (region.Width, region.Height) = (width, height);
        return flags;
    }

    /// <summary>
    /// The page CloneImage() gives a copy of another size: the canvas scales with the image, and the offset scales
    /// uniformly unless the two factors are very different.
    /// </summary>
    public static Rect ScalePage(Image image, int width, int height)
    {
        Rect page = image.Attributes.Page;
        double sx = (double)width / image.Width, sy = (double)height / image.Height;
        page.Width = (int)Math.Floor(sx * page.Width + 0.5);
        page.Height = (int)Math.Floor(sy * page.Height + 0.5);
        if (Math.Abs(sx - sy) < 2.0) sx = sy = Math.Min(sx, sy);
        page.X = (int)Math.Ceiling(sx * page.X - 0.5);
        page.Y = (int)Math.Ceiling(sy * page.Y - 0.5);
        return page;
    }

    private static int ToSize(double v) => v > 0 ? (int)Math.Min(v, int.MaxValue) : 0;

    /// <summary>The command-line programs report this and go on with the size of the image.</summary>
    private static void Invalid(string text) => Session.Fail($"invalid geometry `{text}'");
}
