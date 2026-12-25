namespace MagickSharp;

/// <summary>
/// Pixels outside the image, resolved by <see cref="ImageAttributes.VirtualPixel"/> (default: Edge). Port of the
/// virtual-pixel lookup in MagickCore/cache.c.
/// </summary>
public static class VirtualPixels
{
    /// <summary>
    /// Copies <paramref name="width"/> pixels starting at (<paramref name="x"/>, <paramref name="y"/>), any of which may
    /// lie outside the image, into <paramref name="destination"/> (width * Channels samples).
    /// </summary>
    public static void CopyRow(Image image, int x, int y, int width, Span<float> destination)
    {
        int ch = image.Channels, w = image.Width;
        destination = destination[..(width * ch)];
        if ((uint)y < (uint)image.Height)
        {
            int left = Math.Clamp(-x, 0, width), right = Math.Clamp(x + width - w, 0, width - left);
            int inside = width - left - right;
            if (inside > 0) image.Row(y).Slice((x + left) * ch, inside * ch).CopyTo(destination[(left * ch)..]);
            for (int i = 0; i < left; i++) CopyPixel(image, x + i, y, destination.Slice(i * ch, ch));
            for (int i = width - right; i < width; i++) CopyPixel(image, x + i, y, destination.Slice(i * ch, ch));
            return;
        }
        if (image.Attributes.VirtualPixel is VirtualPixelMethod.Undefined or VirtualPixelMethod.Edge)
        {
            CopyRow(image, x, y < 0 ? 0 : image.Height - 1, width, destination);
            return;
        }
        for (int i = 0; i < width; i++) CopyPixel(image, x + i, y, destination.Slice(i * ch, ch));
    }

    /// <summary>Copies one pixel, in or out of bounds.</summary>
    public static void CopyPixel(Image image, int x, int y, Span<float> destination)
    {
        if (TryResolve(image, ref x, ref y)) image.Row(y).Slice(x * image.Channels, image.Channels).CopyTo(destination);
        else FillConstant(image, destination);
    }

    /// <summary>
    /// Maps coordinates to a real pixel, or returns false when the method yields a constant colour there (see
    /// <see cref="FillConstant"/>).
    /// </summary>
    public static bool TryResolve(Image image, ref int x, ref int y)
    {
        int w = image.Width, h = image.Height;
        if ((uint)x < (uint)w && (uint)y < (uint)h) return true;
        switch (image.Attributes.VirtualPixel)
        {
            case VirtualPixelMethod.Tile: x = Modulo(x, w); y = Modulo(y, h); return true;
            case VirtualPixelMethod.Mirror: x = Mirror(x, w); y = Mirror(y, h); return true;
            case VirtualPixelMethod.HorizontalTile:
                x = Modulo(x, w);
                return (uint)y < (uint)h;
            case VirtualPixelMethod.VerticalTile:
                y = Modulo(y, h);
                return (uint)x < (uint)w;
            case VirtualPixelMethod.HorizontalTileEdge: x = Modulo(x, w); y = Math.Clamp(y, 0, h - 1); return true;
            case VirtualPixelMethod.VerticalTileEdge: x = Math.Clamp(x, 0, w - 1); y = Modulo(y, h); return true;
            case VirtualPixelMethod.CheckerTile:
            {
                int qx = (int)Math.Floor((double)x / w), qy = (int)Math.Floor((double)y / h);
                x = Modulo(x, w);
                y = Modulo(y, h);
                return ((qx ^ qy) & 1) == 0;
            }
            case VirtualPixelMethod.Random: (x, y) = image.RandomPosition(); return true;
            case VirtualPixelMethod.Dither: x = Dither(x, w); y = Dither(y, h); return true;
            case VirtualPixelMethod.Background or VirtualPixelMethod.Transparent or VirtualPixelMethod.Mask
                or VirtualPixelMethod.Black or VirtualPixelMethod.Gray or VirtualPixelMethod.White:
                return false;
            default: x = Math.Clamp(x, 0, w - 1); y = Math.Clamp(y, 0, h - 1); return true;
        }
    }

    /// <summary>The colour used where <see cref="TryResolve"/> returns false.</summary>
    public static void FillConstant(Image image, Span<float> pixel)
    {
        float level = image.Attributes.VirtualPixel switch
        {
            VirtualPixelMethod.Black or VirtualPixelMethod.Transparent => 0f,
            VirtualPixelMethod.Gray => Quantum.Range / 2f,
            VirtualPixelMethod.White or VirtualPixelMethod.Mask => Quantum.Range,
            _ => float.NaN,
        };
        if (float.IsNaN(level))
        {
            image.SetPixel(pixel, image.Attributes.Background);
            // The original writes red, green and blue in turn, all into the gray channel.
            if (image.IsGray) pixel[0] = Quantum.FromDouble(image.Attributes.Background.Blue);
            return;
        }
        pixel[..image.ColorChannels].Fill(level);
        if (image.HasAlpha)
            pixel[image.AlphaIndex] = image.Attributes.VirtualPixel == VirtualPixelMethod.Transparent ? 0f : Quantum.Range;
    }

    private static int Modulo(int a, int n)
    {
        int r = a % n;
        return r < 0 ? r + n : r;
    }

    /// <summary>First row of the original's dither matrix.</summary>
    private static ReadOnlySpan<byte> DitherOffsets => [0, 48, 12, 60, 3, 51, 15, 63];

    private static int Dither(int a, int n) => (int)Math.Clamp((long)a + DitherOffsets[a & 7] - 32, 0, n - 1);

    private static int Mirror(int a, int n)
    {
        int m = Modulo(a, 2 * n);
        return m < n ? m : 2 * n - 1 - m;
    }
}
