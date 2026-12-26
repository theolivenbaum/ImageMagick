using System.Runtime.Intrinsics;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// Image being drawn on, with the facts the painters need: whether it is opaque, and its masks. Painters blend under the masks
/// themselves, primitive by primitive, so <see cref="Image.Settle"/> has to follow before anything else looks at the image.
/// </summary>
internal sealed class DrawSurface
{
    public readonly Image Image;

    /// <summary>True while every alpha sample is known to be fully opaque.</summary>
    public bool Opaque;

    /// <summary>One sample per pixel: where it is set, drawing keeps the old pixel. Null when absent.</summary>
    public float[]? WriteMask => _masks.Write;
    public float[]? CompositeMask => _masks.Composite;

    private PixelMasks _masks;
    private static readonly bool[] _all = [true, true, true, true, true];

    public readonly PolygonRasterizer Rasterizer = new();
    public readonly StrokeTracer Stroker = new();

    public DrawSurface(Image image)
    {
        Image = image;
        _masks = image.Masks ?? new(image.Width, image.Height, null, null, null, false);
        bool added = !image.HasAlpha;
        if (added) image.AddAlpha();
        // Under a mask new alpha is not opaque everywhere.
        Opaque = !Masked;
        if (added) return;
        for (int y = 0; y < image.Height && Opaque; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            for (int i = image.AlphaIndex; i < row.Length; i += image.Channels)
            {
                if (row[i] == Quantum.Range) continue;
                Opaque = false;
                break;
            }
        }
    }

    public bool Masked => _masks.Applies;

    /// <summary>As in SetImageMask(), taking the write mask away also takes the composite mask away.</summary>
    public void SetWriteMask(float[]? mask) => SetMasks(_masks with { Write = mask, Composite = mask is null ? null : CompositeMask, Active = mask is not null });

    public void SetCompositeMask(float[]? mask) => SetMasks(_masks with { Composite = mask, Active = mask is not null });

    /// <summary>The masks stay with the image, also when drawing is done.</summary>
    private void SetMasks(PixelMasks masks)
    {
        _masks = masks;
        if (Masked) Opaque = false;
        Image.Settle();
        Image.Masks = masks;
    }

    /// <summary>Gray images turn into sRGB before anything coloured is drawn on them.</summary>
    public void EnsureColor()
    {
        Image image = Image;
        if (!image.IsGray) return;
        image.Settle();
        if (image.Colorspace != Colorspace.Gray)
        {
            ColorspaceTransform.Convert(image, Colorspace.sRGB);
            return;
        }
        GrayToColor(image);
    }

    /// <summary>Repeats the gray sample as red, green and blue; transfer curves are the same.</summary>
    internal static void GrayToColor(Image image)
    {
        Image r = image.CloneEmpty(image.Width, image.Height, Colorspace.sRGB);
        RowParallel.For(image.Height, r.Stride, y =>
        {
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = r.MutableRow(y);
            int from = image.Channels, to = r.Channels;
            for (; s.Length >= from && d.Length >= to; s = s[from..], d = d[to..])
            {
                d[0] = d[1] = d[2] = s[0];
                if (to == 4) d[3] = s[1];
            }
        });
        image.ReplacePixels(r);
    }

    /// <summary>Sample values of a colour in this image's channel order, without alpha.</summary>
    public Vector256<double> Samples(in PixelColor c) => Vector256.Create(c.Red, c.Green, c.Blue, c.Black);

    /// <summary>Applies the masks to a part of a row that starts at column <paramref name="x"/>.</summary>
    public void ApplyMasks(ReadOnlySpan<float> old, Span<float> row, int x, int y)
    {
        if (Image.MetaChannels > 0) Image.BlendMeta(_masks, old, row, x, y);
        _masks.Apply(old, row, x, y, Image.Channels, Image.AlphaIndex, _all.AsSpan(0, Image.Channels));
    }

    internal static double RoundToUnity(double v) => v > 0.0 ? v < 1.0 ? v : 1.0 : 0.0;

    /// <summary>CompositePixelOver() for one pixel (colour channels followed by alpha).</summary>
    internal static void CompositeOver(Span<float> q, Vector256<double> p, double alpha)
    {
        int a = q.Length - 1;
        double sa = Quantum.Scale * alpha, da = Quantum.Scale * q[a];
        double unity = Math.FusedMultiplyAdd(-sa, da, sa + da), gamma = Quantum.SafeReciprocal(unity);
        if (a == 3)
        {
            Vector256<double> d = Vector256.Create((double)q[0], q[1], q[2], 0.0);
            d = gamma * Vector256.FusedMultiplyAdd(Vector256.Create(sa), p, da * d * (1.0 - sa));
            q[2] = Quantum.FromDouble(d.GetElement(2));
            q[1] = Quantum.FromDouble(d.GetElement(1));
            q[0] = Quantum.FromDouble(d.GetElement(0));
        }
        else
        {
            for (int c = 0; c < a; c++) q[c] = Quantum.FromDouble(gamma * Math.FusedMultiplyAdd(sa, p.GetElement(c), da * q[c] * (1.0 - sa)));
        }
        q[a] = (float)(Quantum.Range * RoundToUnity(unity));
    }
}
