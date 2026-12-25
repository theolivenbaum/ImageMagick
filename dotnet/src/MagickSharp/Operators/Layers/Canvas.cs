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
        canvas.Attributes.Background = background;
        Fill(canvas, background);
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
        image.SetPixel(pixel, Conform(image.Colorspace, color));
        RowParallel.ForRange(image.Height, image.Stride, (from, to) => Repeat(pixel, image.MutablePixels[(from * image.Stride)..(to * image.Stride)]));
    }

    /// <summary>The colour part of ConformPixelInfo(): RGB to CMYK or back, whichever the image needs.</summary>
    public static PixelColor Conform(Colorspace target, in PixelColor color)
    {
        if (target == Colorspace.CMYK && color.Colorspace != Colorspace.CMYK)
        {
            if (!AlphaChannel.IsSrgbCompatible(color.Colorspace)) return Conform(target, ColorspaceTransform.Convert(color, Colorspace.sRGB));
            bool encoded = color.Colorspace == Colorspace.sRGB;
            double r = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Red) : color.Red);
            double g = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Green) : color.Green);
            double b = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Blue) : color.Blue);
            if (Math.Abs(r) < Quantum.Epsilon && Math.Abs(g) < Quantum.Epsilon && Math.Abs(b) < Quantum.Epsilon)
                return new(0, 0, 0, color.Alpha, Quantum.Range, Colorspace.CMYK, color.HasAlpha);
            double c = 1.0 - r, m = 1.0 - g, y = 1.0 - b, k = Math.Min(Math.Min(c, m), y);
            double scale = Quantum.SafeReciprocal(1.0 - k) * Quantum.Range;
            return new(scale * (c - k), scale * (m - k), scale * (y - k), color.Alpha, Quantum.Range * k, Colorspace.CMYK, color.HasAlpha);
        }
        if (target != Colorspace.CMYK && color.Colorspace == Colorspace.CMYK)
        {
            double k = color.Black, left = Quantum.Range - k;
            return color with
            {
                Red = Quantum.Range - (Quantum.Scale * color.Red * left + k),
                Green = Quantum.Range - (Quantum.Scale * color.Green * left + k),
                Blue = Quantum.Range - (Quantum.Scale * color.Blue * left + k),
                Black = 0, Colorspace = Colorspace.sRGB,
            };
        }
        if (color.Colorspace != target && color.Colorspace != Colorspace.CMYK && !AlphaChannel.IsSrgbCompatible(color.Colorspace))
            return ColorspaceTransform.Convert(color, AlphaChannel.IsSrgbCompatible(target) ? Colorspace.sRGB : target);
        return color;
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
        if (color.HasAlpha) image.AddAlpha();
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
