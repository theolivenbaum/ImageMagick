using System.Runtime.Intrinsics;

namespace MagickSharp.Operators.Drawing;

/// <summary>Image being drawn on, with the facts the painters need: whether it is opaque, and its masks.</summary>
internal sealed class DrawSurface
{
    public readonly Image Image;

    /// <summary>True while every alpha sample is known to be fully opaque.</summary>
    public bool Opaque;

    /// <summary>One sample per pixel: where it is set, drawing keeps the old pixel. Null when absent.</summary>
    public float[]? WriteMask, CompositeMask;

    /// <summary>MagickCore's mask_trait: masks are stored but idle unless the last mask call set one.</summary>
    public bool MaskActive;

    public readonly PolygonRasterizer Rasterizer = new();
    public readonly StrokeTracer Stroker = new();

    public DrawSurface(Image image)
    {
        Image = image;
        if (!image.HasAlpha)
        {
            image.AddAlpha();
            Opaque = true;
            return;
        }
        Opaque = true;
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

    public bool Masked => MaskActive && (WriteMask ?? CompositeMask) is not null;

    /// <summary>As in SetImageMask(), taking the write mask away also takes the composite mask away.</summary>
    public void SetWriteMask(float[]? mask)
    {
        (WriteMask, MaskActive) = (mask, mask is not null);
        if (mask is null) CompositeMask = null;
    }

    public void SetCompositeMask(float[]? mask) => (CompositeMask, MaskActive) = (mask, mask is not null);

    /// <summary>Gray images turn into sRGB before anything coloured is drawn on them.</summary>
    public void EnsureColor()
    {
        Image image = Image;
        if (!image.IsGray) return;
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

    /// <summary>
    /// Blends a row written over (<paramref name="old"/>) with what was there, as the cache does when synchronising
    /// under a mask. Both spans hold the same pixels starting at column <paramref name="x"/>.
    /// </summary>
    public void ApplyMasks(ReadOnlySpan<float> old, Span<float> row, int x, int y)
    {
        int channels = Image.Channels, a = Image.AlphaIndex;
        if (WriteMask is { } write)
        {
            ReadOnlySpan<float> m = write.AsSpan(y * Image.Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double mask = m[k];
                if (Math.Abs(mask) < Quantum.Epsilon) continue;
                double maskAlpha = Quantum.Scale * mask * old[i + a], destinationAlpha = row[i + a];
                for (int c = 0; c < a; c++) row[i + c] = Quantum.FromDouble(Over(old[i + c], maskAlpha, row[i + c], destinationAlpha));
                row[i + a] = old[i + a];
            }
        }
        if (CompositeMask is { } composite)
        {
            ReadOnlySpan<float> m = composite.AsSpan(y * Image.Width + x);
            for (int i = 0, k = 0; i < row.Length; i += channels, k++)
            {
                double alpha = m[k], beta = old[i + a];
                if (Math.Abs(alpha) < Quantum.Epsilon)
                {
                    old.Slice(i, channels).CopyTo(row[i..]);
                    continue;
                }
                double gamma = Quantum.SafeReciprocal(Quantum.Scale * alpha + Quantum.Scale * beta
                    - Quantum.Scale * Quantum.Scale * alpha * beta);
                for (int c = 0; c < channels; c++)
                    row[i + c] = Quantum.FromDouble(gamma * Over(row[i + c], alpha, old[i + c], beta));
            }
        }
    }

    /// <summary>MagickOver_().</summary>
    internal static double Over(double p, double alpha, double q, double beta)
    {
        double sa = Quantum.Scale * alpha, da = Quantum.Scale * beta;
        return Math.FusedMultiplyAdd(sa, p, da * q * (1.0 - sa));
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
