using System.Buffers;
using System.Globalization;
using System.Runtime.Intrinsics;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

/// <summary>Operators of MagickCore/visual-effects.c that combine images: vignette, stereo, stegano and morph.</summary>
public static class TwoImageEffects
{
    /// <summary>VignetteImage(): fades the edges to the background colour through a blurred oval.</summary>
    public static void Vignette(Image image, double radius, double sigma, int x, int y)
    {
        Colorspace space = image.Colorspace;
        using Image canvas = image.Clone();
        canvas.AddAlpha(0f);
        using (Image oval = Canvas.Create(canvas, canvas.Width, canvas.Height, new PixelColor(0, 0, 0)))
        {
            PixelColor white = PixelColor.FromBytes(255, 255, 255);
            DrawInfo info = new() { Fill = white, Stroke = white };
            info.Primitive = string.Create(CultureInfo.InvariantCulture,
                $"ellipse {image.Width / 2.0},{image.Height / 2.0},{image.Width / 2.0 - x},{image.Height / 2.0 - y},0.0,360.0");
            MvgInterpreter.Draw(oval, info);
            Effect.Blur(oval, radius, sigma);
            oval.RemoveAlphaChannel();
            PixelIntensity method = oval.Attributes.Intensity;
            if ((oval.Colorspace == Colorspace.LinearGray || oval.IsGray && method != PixelIntensity.Undefined) && !oval.HasHiddenChannels)
            {
                // The original drops only the alpha flag, so GetPixelIntensity() does not see a one-channel image and applies its formula.
                foreach (ref float v in oval.MutablePixels) v = (float)FilterIntensity.Pixel(v, v, v, oval.Colorspace, method);
            }
            Compositor.Composite(canvas, oval, ComposeOperator.Intensity, clipToSelf: true, 0, 0);
        }
        Image flat = ImageLayers.Merge([canvas], MergeMethod.Flatten)!;
        ColorspaceTransform.Convert(flat, space);
        image.Attributes.Page = flat.Attributes.Page;
        image.DropMasks();
        image.ReplacePixels(flat);
    }

    /// <summary>
    /// StereoAnaglyphImage(): red from the left image, shifted by the offset, green and blue from the right one. Alpha is
    /// the left image's.
    /// </summary>
    public static Image Stereo(Image left, Image right, int offsetX = 0, int offsetY = 0)
    {
        if (left.Width != right.Width || left.Height != right.Height) throw new MagickException($"left and right image sizes differ `{left.Attributes.FileName}'");
        Image result = left.CloneEmpty(left.Width, left.Height, Colorspace.sRGB);
        RowParallel.ForRange(left.Height, (long)left.Stride * 4, (from, to) =>
        {
            float[] line = ArrayPool<float>.Shared.Rent(left.Stride);
            int green = right.IsGray ? 0 : 1, blue = right.IsGray ? 0 : 2;
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(left, -offsetX, y - offsetY, left.Width, line);
                ReadOnlySpan<float> l = line, r = right.Row(y), own = left.Row(y);
                Span<float> d = result.MutableRow(y);
                for (int x = 0; x < left.Width; x++, d = d[result.Channels..])
                {
                    d[0] = l[x * left.Channels];
                    d[1] = r[x * right.Channels + green];
                    d[2] = r[x * right.Channels + blue];
                    if (result.HasAlpha) d[3] = own[x * left.Channels + left.AlphaIndex];
                }
            }
            ArrayPool<float>.Shared.Return(line);
        });
        return result;
    }

    /// <summary>
    /// SteganoImage(): hides the bits of the watermark's intensity, highest first, in the low bits of the image, starting
    /// at pixel <paramref name="offset"/>.
    /// </summary>
    public static Image Stegano(Image image, Image watermark, int offset)
    {
        const int depth = 16;
        if (offset < 0) throw new MagickException($"invalid steganography offset {offset}");
        Image result = image.Clone();
        ImageTypes.SetDirect(result);
        // Less would lose the watermark when the image is written.
        result.Attributes.Depth = depth;
        Span<float> pixels = result.MutablePixels;
        int ch = image.Channels, wch = watermark.Channels;
        int green = watermark.IsGray ? 0 : 1, blue = watermark.IsGray ? 0 : 2;
        // The original wraps at columns * columns, not at the number of pixels.
        long wrap = (long)image.Width * image.Width, area = (long)image.Width * image.Height, k = offset;
        int channel = 0, target = 0;
        for (int bit = depth - 1; bit >= 0 && target < depth; bit--)
        {
            for (int y = 0; y < watermark.Height && target < depth; y++)
            {
                ReadOnlySpan<float> w = watermark.Row(y);
                for (int x = 0; x < watermark.Width && target < depth; x++)
                {
                    if (k >= area) return result;
                    double intensity = FilterIntensity.Pixel(w[x * wch], w[x * wch + green], w[x * wch + blue], watermark.Colorspace,
                        image.Attributes.Intensity);
                    int at = (int)k * ch + (image.IsGray ? 0 : channel);
                    long value = (long)pixels[at], mask = 1L << target;
                    pixels[at] = ((long)intensity >> bit & 1) != 0 ? value | mask : value & ~mask;
                    channel = channel == 2 ? 0 : channel + 1;
                    if (++k == wrap) k = 0;
                    if (k == offset) target++;
                }
            }
        }
        return result;
    }

    /// <summary>MorphImages(): inserts <paramref name="frames"/> blended images between each pair.</summary>
    public static List<Image> Morph(IReadOnlyList<Image> images, int frames)
    {
        List<Image> result = [images[0].Clone()];
        if (images.Count == 1)
        {
            for (int i = 1; i < frames; i++) result.Add(images[0].Clone());
            return result;
        }
        for (int i = 0; i + 1 < images.Count; i++)
        {
            Image a = images[i], b = images[i + 1];
            for (int n = 0; n < frames; n++)
            {
                double beta = (n + 1.0) / (frames + 1.0), alpha = 1.0 - beta;
                Image frame = a.Clone();
                Resize.Apply(frame, (int)(alpha * a.Width + beta * b.Width + 0.5), (int)(alpha * a.Height + beta * b.Height + 0.5),
                    a.Attributes.Filter);
                frame.Attributes.StorageClass = StorageClass.Direct;
                using Image other = b.Clone();
                Resize.Apply(other, frame.Width, frame.Height, b.Attributes.Filter);
                Blend(frame, other, alpha, beta);
                result.Add(frame);
            }
            result.Add(b.Clone());
        }
        return result;
    }

    /// <summary>frame = alpha * frame + beta * other for the channels both have, matched by name.</summary>
    private static void Blend(Image frame, Image other, double alpha, double beta)
    {
        int ch = frame.Channels, step = other.Channels;
        bool[] update = new bool[ch];
        frame.GetUpdateFlags(update);
        int[] source = new int[ch];
        for (int c = 0; c < ch; c++)
            source[c] = c == frame.AlphaIndex ? other.AlphaIndex : c == 3 ? (other.ColorChannels == 4 ? 3 : -1) : other.IsGray ? 0 : c;
        RowParallel.For(frame.Height, frame.Stride * 2, y =>
        {
            Span<float> d = frame.MutableRow(y);
            ReadOnlySpan<float> s = other.Row(y);
            if (ch == step && !update.Contains(false) && frame.ColorChannels == other.ColorChannels)
            {
                // Double precision: the sum is rounded once, as in the original.
                Vector512<double> va = Vector512.Create(alpha), vb = Vector512.Create(beta);
                for (; d.Length >= 16; d = d[16..], s = s[16..])
                {
                    (Vector512<double> a0, Vector512<double> a1) = Vector512.Widen(Vector512.Create<float>(d));
                    (Vector512<double> b0, Vector512<double> b1) = Vector512.Widen(Vector512.Create(s));
                    Vector512.Narrow(a0 * va + b0 * vb, a1 * va + b1 * vb).CopyTo(d);
                }
                for (int i = 0; i < d.Length; i++) d[i] = Quantum.FromDouble(alpha * d[i] + beta * s[i]);
                return;
            }
            for (; d.Length >= ch; d = d[ch..], s = s[step..])
                for (int c = 0; c < ch; c++)
                    if (source[c] >= 0) d[c] = update[c] ? Quantum.FromDouble(alpha * d[c] + beta * s[source[c]]) : s[source[c]];
        });
        for (int m = 0; m < Math.Min(frame.MetaChannels, other.MetaChannels); m++)
        {
            bool blend = frame.UpdatesMeta(m);
            for (int y = 0; y < frame.Height; y++)
            {
                Span<float> d = frame.MutableMetaRow(m, y);
                ReadOnlySpan<float> s = other.MetaRow(m, y);
                for (int x = 0; x < d.Length; x++) d[x] = blend ? Quantum.FromDouble(alpha * d[x] + beta * s[x]) : s[x];
            }
        }
    }
}
