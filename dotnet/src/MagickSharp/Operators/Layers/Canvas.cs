namespace MagickSharp.Operators;

/// <summary>Builds solid-colour images that inherit another image's attributes.</summary>
internal static class Canvas
{
    /// <summary>
    /// CloneImage() followed by SetImageBackgroundColor(): a canvas of the given size filled with
    /// <paramref name="background"/>, which also becomes its background colour. A colour with alpha gives the canvas an
    /// alpha channel, and a colour that is not gray turns a gray canvas into sRGB.
    /// </summary>
    public static Image Create(Image template, int width, int height, in PixelColor background, bool alpha = false)
    {
        Colorspace space = template.IsGray && !background.IsGray ? Colorspace.sRGB : template.Colorspace;
        Image canvas = template.CloneEmpty(width, height, space, template.HasAlpha || background.HasAlpha || alpha);
        if (space != template.Colorspace) canvas.Attributes.Describe(space);
        if (background.HasAlpha) canvas.Attributes.AlphaTrait = AlphaTrait.Blend;
        canvas.DropMasks();
        canvas.Attributes.Background = background;
        canvas.Attributes.StorageClass = StorageClass.Direct;
        Fill(canvas, background);
        canvas.SetMetaChannels(template.MetaChannels);
        return canvas;
    }

    /// <summary>CloneImage() scales the page along with the size.</summary>
    public static Rect ScalePage(Image image, int width, int height)
    {
        Rect p = image.Attributes.Page;
        double sx = (double)width / image.Width, sy = (double)height / image.Height;
        (int w, int h) = ((int)Math.Floor(sx * p.Width + 0.5), (int)Math.Floor(sy * p.Height + 0.5));
        // Offsets keep their ratio unless the axes scale very differently.
        if (Math.Abs(sx - sy) < 2.0) sx = sy = Math.Min(sx, sy);
        return new((int)Math.Ceiling(sx * p.X - 0.5), (int)Math.Ceiling(sy * p.Y - 0.5), w, h);
    }

    /// <summary>Sets every pixel to one colour, converted to the image's colour model.</summary>
    public static void Fill(Image image, in PixelColor color)
    {
        float[] pixel = new float[image.Channels];
        image.SetPixel(pixel, ColorspaceTransform.Conform(color, image.Colorspace, image));
        RowParallel.ForRange(image.Height, image.Stride, (from, to) => Repeat(pixel, image.MutablePixels[(from * image.Stride)..(to * image.Stride)]));
    }

    /// <summary>
    /// The image part of ConformPixelInfo(): a gray image whose background colour is not gray becomes sRGB, and a colour
    /// with alpha gives the image an alpha channel.
    /// </summary>
    public static void ConformImage(Image image, in PixelColor color)
    {
        if (image.IsGray && !image.Attributes.Background.IsGray)
        {
            if (image.Colorspace == Colorspace.Gray) RetagAsRgb(image);
            else ColorspaceTransform.Convert(image, Colorspace.sRGB);
        }
        if (color.HasAlpha) AlphaChannel.Require(image);
    }

    /// <summary>SetImageColorspace(sRGB) on a gray image: the gray level is repeated, without any conversion.</summary>
    public static void RetagAsRgb(Image image)
    {
        if (!image.IsGray) return;
        Image rgb = image.CloneEmpty(image.Width, image.Height, Colorspace.sRGB);
        RowParallel.ForRange(rgb.Height, rgb.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) LayoutConverter.Convert(image.Row(y), 1, image.HasAlpha, rgb.MutableRow(y), 3, image.HasAlpha);
        });
        image.ReplacePixels(rgb);
    }

    /// <summary>Fills a span with copies of one pixel, doubling the filled part each time.</summary>
    public static void Repeat(ReadOnlySpan<float> pixel, Span<float> d)
    {
        if (d.IsEmpty) return;
        if (!pixel.ContainsAnyExcept(pixel[0])) { d.Fill(pixel[0]); return; }
        pixel.CopyTo(d);
        // Blocks beyond a few KB would only push the source out of the L1 cache.
        for (int n = pixel.Length; n < d.Length;)
        {
            int count = Math.Min(Math.Min(n, 4096 / pixel.Length * pixel.Length), d.Length - n);
            d[..count].CopyTo(d[n..]);
            n += count;
        }
    }
}
