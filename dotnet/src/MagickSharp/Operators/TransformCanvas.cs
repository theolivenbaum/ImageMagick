using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>Operators that add background area around or inside the image.</summary>
public static partial class Transform
{
    /// <summary>
    /// SetImageBackgroundColor() on a fresh canvas. The canvas gains alpha when the colour has it, and a gray image
    /// becomes sRGB when the colour is not gray. <paramref name="color"/> is converted to the canvas colorspace.
    /// </summary>
    internal static Image NewBackground(Image image, int width, int height, ref PixelColor color)
    {
        Colorspace space = image.IsGray && !color.IsGray ? Colorspace.sRGB : image.Colorspace;
        Image canvas = NewCanvas(image, width, height, space, image.HasAlpha || color.HasAlpha);
        color = Conform(color, space);
        float[] row = ArrayPool<float>.Shared.Rent(canvas.Stride);
        try
        {
            Span<float> pixel = row.AsSpan(0, canvas.Channels);
            canvas.SetPixel(pixel, color.HasAlpha ? color : color with { Alpha = Quantum.Opaque });
            for (int x = canvas.Channels; x < canvas.Stride; x += canvas.Channels) pixel.CopyTo(row.AsSpan(x));
            int stride = canvas.Stride;
            RowParallel.ForRange(height, stride, (from, to) =>
            {
                for (int y = from; y < to; y++) row.AsSpan(0, stride).CopyTo(canvas.MutableRow(y));
            });
        }
        finally { ArrayPool<float>.Shared.Return(row); }
        return canvas;
    }

    /// <summary>
    /// ConformPixelInfo(): RGB colours are only converted for CMYK images; any other image receives their values as is.
    /// </summary>
    internal static PixelColor Conform(in PixelColor color, Colorspace target)
    {
        if (target == Colorspace.CMYK) return color.Colorspace == Colorspace.CMYK ? color : ToCmyk(color);
        return color.Colorspace is Colorspace.sRGB or Colorspace.RGB || color.Colorspace == target
            ? color : ColorspaceTransform.Convert(color, target);
    }

    /// <summary>ConvertRGBToCMYK()</summary>
    private static PixelColor ToCmyk(in PixelColor color)
    {
        bool encoded = color.Colorspace == Colorspace.sRGB;
        double r = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Red) : color.Red);
        double g = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Green) : color.Green);
        double b = Quantum.Scale * (encoded ? PixelGamma.Decode(color.Blue) : color.Blue);
        if (Math.Abs(r) < Quantum.Epsilon && Math.Abs(g) < Quantum.Epsilon && Math.Abs(b) < Quantum.Epsilon)
            return color with { Red = 0, Green = 0, Blue = 0, Black = Quantum.Range, Colorspace = Colorspace.CMYK };
        double c = 1.0 - r, m = 1.0 - g, y = 1.0 - b, k = Math.Min(c, Math.Min(m, y)), scale = Quantum.SafeReciprocal(1.0 - k);
        return color with
        {
            Red = Quantum.Range * (scale * (c - k)),
            Green = Quantum.Range * (scale * (m - k)),
            Blue = Quantum.Range * (scale * (y - k)),
            Black = Quantum.Range * k,
            Colorspace = Colorspace.CMYK,
        };
    }

    /// <summary>ExtentImage(): sets the canvas size, compositing the image over the background colour.</summary>
    public static void Extent(Image image, Rect r)
    {
        ComposeOperator compose = ComposeOperators.Parse(image.Attributes.Compose);
        PixelColor background = image.Attributes.Background;
        Image canvas = NewBackground(image, r.Width, r.Height, ref background);
        if (compose is not (ComposeOperator.Over or ComposeOperator.SrcOver))
        {
            // DisableCompositeClampUnlessSpecified()
            bool clampByDefault = canvas.Attributes.Artifacts.TryAdd("compose:clamp", "off");
            Compositor.Composite(canvas, image, compose, true, -Math.Max(r.X, -int.MaxValue), -Math.Max(r.Y, -int.MaxValue));
            if (clampByDefault) canvas.Attributes.Artifacts.Remove("compose:clamp");
            Adopt(image, canvas);
            return;
        }
        long x = -(long)r.X, y = -(long)r.Y;
        int left = (int)Math.Clamp(x, 0, canvas.Width), right = (int)Math.Clamp(x + image.Width, left, canvas.Width);
        int top = (int)Math.Clamp(y, 0, canvas.Height), bottom = (int)Math.Clamp(y + image.Height, top, canvas.Height);
        if (right > left && bottom > top)
        {
            // The canvas is one colour here, so "over" only depends on the source pixel.
            RowParallel.ForRange(bottom - top, (long)(right - left) * canvas.Channels * (image.HasAlpha ? 4 : 1), (from, to) =>
            {
                Span<double> under = stackalloc double[4];
                under[0] = background.Red;
                under[1] = background.Green;
                under[2] = background.Blue;
                under[3] = background.Black;
                double canvasAlpha = background.HasAlpha ? Quantum.Scale * background.Alpha : 1.0;
                for (int i = from; i < to; i++)
                {
                    ReadOnlySpan<float> s = image.Row((int)(top + i - y))
                        .Slice((int)(left - x) * image.Channels, (right - left) * image.Channels);
                    Span<float> d = canvas.MutableRow(top + i).Slice(left * canvas.Channels, (right - left) * canvas.Channels);
                    if (!image.HasAlpha) CopyOpaque(s, image.Channels, d, canvas.ColorChannels, canvas.Channels);
                    else CompositeOver(s, image.ColorChannels, d, canvas.ColorChannels, under, canvasAlpha);
                }
            });
        }
        int columns = image.Width, rows = image.Height;
        Adopt(image, canvas);
        Coders.Metadata.PhotoshopResources.MoveClipPaths(image, columns, rows, r);
    }

    /// <summary>Copies pixels without alpha into a canvas that may be RGB instead of gray and may have alpha.</summary>
    private static void CopyOpaque(ReadOnlySpan<float> s, int sourceChannels, Span<float> d, int colors, int channels)
    {
        if (sourceChannels == channels) { s.CopyTo(d); return; }
        for (int i = 0, o = 0; o < d.Length; i += sourceChannels, o += channels)
        {
            if (sourceChannels == colors) s.Slice(i, colors).CopyTo(d[o..]);
            else d.Slice(o, colors).Fill(s[i]);
            if (channels > colors) d[o + colors] = Quantum.Opaque;
        }
    }

    private static void CompositeOver(ReadOnlySpan<float> s, int sourceColors, Span<float> d, int colors,
        ReadOnlySpan<double> under, double da)
    {
        int step = sourceColors == colors ? 1 : 0;
        for (int i = 0, o = 0; o + colors < d.Length; i += sourceColors + 1, o += colors + 1)
        {
            double sa = Quantum.Scale * s[i + sourceColors], alpha = sa + da - sa * da;
            double k = Quantum.Range * Quantum.SafeReciprocal(alpha), rest = 1.0 - sa;
            for (int c = 0; c < colors; c++)
                d[o + c] = Quantum.FromDouble(k * (Quantum.Scale * sa * s[i + c * step] + Quantum.Scale * da * under[c] * rest));
            d[o + colors] = (float)(Quantum.Range * alpha);
        }
    }

    /// <summary>SpliceImage(): inserts a background-coloured cross of columns and rows.</summary>
    public static void Splice(Image image, Rect r)
    {
        long width = (long)image.Width + r.Width, height = (long)image.Height + r.Height;
        if (width > int.MaxValue || height > int.MaxValue) throw new MagickException("image size limit exceeded");
        PixelColor background = image.Attributes.Background;
        Image canvas = NewBackground(image, (int)width, (int)height, ref background);
        long x = r.X, y = r.Y;
        x += image.Attributes.Gravity switch
        {
            Gravity.North or Gravity.Center or Gravity.South => r.Width / 2,
            Gravity.NorthEast or Gravity.East or Gravity.SouthEast => r.Width,
            _ => 0,
        };
        y += image.Attributes.Gravity switch
        {
            Gravity.West => r.Width / 2, // sic: the original uses the width here
            Gravity.Center or Gravity.East => r.Height / 2,
            Gravity.SouthWest or Gravity.South or Gravity.SouthEast => r.Height,
            _ => 0,
        };
        int columns = (int)Math.Clamp(x, 0, width), rows = (int)Math.Clamp(y, 0, height);
        // Pixel index after which the second run of columns starts; it cannot start before the first run ended.
        int resume = (int)Math.Clamp(x + r.Width, columns, width);
        RowParallel.ForRange((int)height, canvas.Stride, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent((int)width * image.Channels);
            try
            {
                for (int i = from; i < to; i++)
                {
                    long sourceRow = i < rows ? i : i - r.Height;
                    if (i >= rows && i < y + r.Height) continue;
                    // Splicing beyond the right or bottom edge reads virtual pixels, as the original does.
                    int count = columns + (int)width - resume;
                    Span<float> s = scratch.AsSpan(0, count * image.Channels);
                    VirtualPixels.CopyRow(image, 0, (int)sourceRow, count, s);
                    Span<float> d = canvas.MutableRow(i);
                    Place(s[..(columns * image.Channels)], d);
                    Place(s[(columns * image.Channels)..], d[(resume * canvas.Channels)..]);
                }
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
        });
        Adopt(image, canvas);

        void Place(ReadOnlySpan<float> s, Span<float> d)
        {
            int n = s.Length / image.Channels;
            d = d[..(n * canvas.Channels)];
            if (image.HasAlpha && image.Channels != canvas.Channels)
                for (int k = 0; k < n; k++)
                {
                    d.Slice(k * canvas.Channels, canvas.ColorChannels).Fill(s[k * image.Channels]);
                    d[k * canvas.Channels + canvas.ColorChannels] = s[k * image.Channels + image.ColorChannels];
                }
            else CopyOpaque(s, image.Channels, d, canvas.ColorChannels, canvas.Channels);
        }
    }
}
