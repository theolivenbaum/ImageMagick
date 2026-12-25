namespace MagickSharp;

/// <summary>
/// The masks of an image, one sample per pixel. Where the read mask is dark, measurements skip the pixel; where the write
/// mask or the composite mask is set, writing keeps the old pixel. Never edited, only replaced.
/// </summary>
/// <param name="Active">MagickCore's mask_trait: masks are stored but idle unless the last mask call set one.</param>
internal sealed record PixelMasks(int Width, int Height, float[]? Read, float[]? Write, float[]? Composite, bool Active)
{
    /// <summary>How many channels the masks add to a pixel; the original's channel counts include them.</summary>
    public int Count => (Read is null ? 0 : 1) + (Write is null ? 0 : 1) + (Composite is null ? 0 : 1);

    public bool Applies => Active && (Write ?? Composite) is not null;

    /// <summary>Whether measurements see a pixel (GetPixelReadMask() above half). Needs no active masks.</summary>
    public static bool IsReadable(float[]? read, int index) => read is null || read[index] > Quantum.Range / 2;

    /// <summary>The same masks after <paramref name="map"/>, which gets each as a gray image, such as mirroring it.</summary>
    public PixelMasks Map(Func<Image, Image> map)
    {
        int width = 0, height = 0;
        return new PixelMasks(0, 0, One(Read), One(Write), One(Composite), Active) with { Width = width, Height = height };

        float[]? One(float[]? mask)
        {
            if (mask is null) return null;
            using Image image = new(Width, Height, Colorspace.Gray, clear: false);
            mask.CopyTo(image.MutablePixels);
            using Image mapped = map(image);
            (width, height) = (mapped.Width, mapped.Height);
            return mapped.Pixels.ToArray();
        }
    }

    /// <summary>The masks as gray images, in the order of their channels.</summary>
    public IEnumerable<Image> Images()
    {
        foreach (float[]? mask in new[] { Read, Write, Composite })
        {
            if (mask is null) continue;
            Image image = new(Width, Height, Colorspace.Gray, clear: false);
            mask.CopyTo(image.MutablePixels);
            yield return image;
        }
    }

    /// <summary>
    /// What becomes of the masks when an operator queues whole rows and does not write all their channels. Under a mask it
    /// writes to a buffer that starts out as zeros instead of to the image, and the buffer replaces the mask samples, too.
    /// </summary>
    public PixelMasks Unwritten() => !Active ? this : this with { Read = Zeros(Read), Write = Zeros(Write), Composite = Zeros(Composite) };

    private static float[]? Zeros(float[]? mask) => mask is null ? null : new float[mask.Length];

    /// <summary>
    /// The same masks after the pixels moved: position (x, y) takes the value interpolated at
    /// (<paramref name="columns"/>, <paramref name="rows"/>), as InterpolatePixelChannels() does for all channels.
    /// </summary>
    public PixelMasks Resample(Image image, double[] columns, double[] rows) => Map(mask =>
    {
        (mask.Attributes.VirtualPixel, mask.Attributes.Interpolate) = (image.Attributes.VirtualPixel, image.Attributes.Interpolate);
        Image result = new(mask.Width, mask.Height, Colorspace.Gray, clear: false);
        Span<float> d = result.MutablePixels;
        for (int i = 0; i < d.Length; i++)
            Interpolation.SampleChannels(mask, InterpolateMethod.Undefined, columns[i], rows[i], d.Slice(i, 1));
        return result;
    });

    /// <summary>
    /// Blends a row written over (<paramref name="old"/>) with what was there, as the cache does when synchronising
    /// under a mask (ClipPixelCacheNexus(), then MaskPixelCacheNexus()). Both spans hold the same pixels starting at column
    /// <paramref name="x"/>.
    /// </summary>
    /// <param name="alpha">Index of the alpha sample, or -1.</param>
    /// <param name="update">The samples of a pixel that -channel selects; the others stay as written.</param>
    public void Apply(ReadOnlySpan<float> old, Span<float> row, int x, int y, int channels, int alpha, ReadOnlySpan<bool> update)
    {
        int colors = alpha < 0 ? channels : alpha;
        if (Write is { } write)
        {
            ReadOnlySpan<float> m = write.AsSpan(y * Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double mask = m[k];
                if (Math.Abs(mask) < Quantum.Epsilon) continue;
                double maskAlpha = Quantum.Scale * mask * (alpha < 0 ? Quantum.Range : old[i + alpha]), destinationAlpha = alpha < 0 ? Quantum.Range : row[i + alpha];
                for (int c = 0; c < colors; c++)
                    if (update[c]) row[i + c] = Quantum.FromDouble(Over(old[i + c], maskAlpha, row[i + c], destinationAlpha));
                if (alpha >= 0) row[i + alpha] = old[i + alpha];
            }
        }
        if (Composite is { } composite)
        {
            ReadOnlySpan<float> m = composite.AsSpan(y * Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double mask = m[k], beta = alpha < 0 ? Quantum.Range : old[i + alpha];
                bool keep = Math.Abs(mask) < Quantum.Epsilon;
                double gamma = Quantum.SafeReciprocal(Quantum.Scale * mask + Quantum.Scale * beta - Quantum.Scale * Quantum.Scale * mask * beta);
                for (int c = 0; c < channels; c++)
                    if (update[c]) row[i + c] = keep ? old[i + c] : Quantum.FromDouble(gamma * Over(row[i + c], mask, old[i + c], beta));
            }
        }
    }

    /// <summary>
    /// <see cref="Apply"/> for a meta channel, which has a sample per pixel: <paramref name="old"/> and <paramref name="row"/>
    /// hold its values, the other spans the pixels before and after the pass, both not blended yet.
    /// </summary>
    public void ApplyToMeta(ReadOnlySpan<float> old, Span<float> row, ReadOnlySpan<float> pixelsBefore, ReadOnlySpan<float> pixels,
        int x, int y, int channels, int alpha)
    {
        ReadOnlySpan<bool> update = [true, false];
        if (alpha < 0)
        {
            Apply(old, row, x, y, 1, -1, update[..1]);
            return;
        }
        Span<float> p = stackalloc float[128], q = stackalloc float[128];
        for (int start = 0; start < row.Length; start += 64)
        {
            int n = Math.Min(64, row.Length - start);
            for (int i = 0, k = start * channels + alpha; i < n; i++, k += channels)
            {
                (p[2 * i], p[2 * i + 1]) = (old[start + i], pixelsBefore[k]);
                (q[2 * i], q[2 * i + 1]) = (row[start + i], pixels[k]);
            }
            Apply(p[..(2 * n)], q[..(2 * n)], x + start, y, 2, 1, update);
            for (int i = 0; i < n; i++) row[start + i] = q[2 * i];
        }
    }

    /// <summary>MagickOver_().</summary>
    private static double Over(double p, double alpha, double q, double beta)
    {
        double sa = Quantum.Scale * alpha, da = Quantum.Scale * beta;
        return Math.FusedMultiplyAdd(sa, p, da * q * (1.0 - sa));
    }
}
