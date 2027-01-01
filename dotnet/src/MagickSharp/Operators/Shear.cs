using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>Rotation, shearing and deskewing (MagickCore/shear.c, and RotateImage() from distort.c).</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterShear(OperatorTable table)
    {
        table.Each("-rotate", 1, static (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) == 0) throw new MagickException($"invalid argument '{args[0]}' for -rotate");
            if ((flags & GeometryFlags.Greater) != 0 && image.Width <= image.Height) return;
            if ((flags & GeometryFlags.Less) != 0 && image.Width >= image.Height) return;
            Shear.Rotate(image, g.Rho);
        });
        table.Each("-shear", 1, static (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) == 0) throw new MagickException($"invalid argument '{args[0]}' for -shear");
            Shear.Apply(image, g.Rho, (flags & GeometryFlags.Sigma) == 0 ? g.Rho : g.Sigma);
        });
        table.Each("-deskew", 1, static (image, args)
            => Deskew.Apply(image, OptionParser.NumberOrPercent(args[0], Quantum.Range + 1.0)));
        table.Each("+deskew", 0, static (image, _) => Deskew.Apply(image, 40.0 * Quantum.Range / 100.0));
    }
}

public static class Shear
{
    /// <summary>RotateImage(): clockwise, in degrees. The canvas grows, filled with the background colour.</summary>
    public static void Rotate(Image image, double degrees)
    {
        double angle = degrees % 360.0;
        while (angle < -45.0) angle += 360.0;
        int rotations = 0;
        for (; angle > 45.0; rotations++) angle -= 90.0;
        double radians = angle * Math.PI / 180.0;
        if (Math.Abs(Math.Tan(radians / 2.0)) < Quantum.Epsilon && Math.Abs(Math.Sin(radians)) < Quantum.Epsilon)
        {
            Transform.RotateQuarterTurns(image, rotations);
            return;
        }
        // The result keeps this setting, unless -virtual-pixel sets it again.
        Transform.UseVirtualPixel(image, VirtualPixelMethod.Background);
        Distort.Apply(image, DistortMethod.ScaleRotateTranslate, [degrees], bestFit: true);
        image.Attributes.Type = ImageType.Undefined;
    }

    /// <summary>
    /// ShearImage(): slides rows, then columns, in proportion to their distance from the centre, in degrees. The canvas
    /// grows, filled with the background colour. Meta channels stay where they are.
    /// </summary>
    public static void Apply(Image image, double degreesX, double degreesY)
    {
        if (degreesX != 0.0 && degreesX % 90.0 == 0.0 || degreesY != 0.0 && degreesY % 90.0 == 0.0)
            throw new MagickException("angle is discontinuous");
        double sx = -Math.Tan(DistortCoefficients.Radians(degreesX % 360.0)), sy = Math.Tan(DistortCoefficients.Radians(degreesY % 360.0));
        if (sx == 0.0 && sy == 0.0) return;
        int width = image.Width, height = image.Height;
        bool hadAlpha = image.HasAlpha;
        Rect page = image.Attributes.Page;
        long sheared = width + (long)Math.Floor(Math.FusedMultiplyAdd(Math.Abs(sx), height, 0.5));
        long x = (long)Math.Ceiling(width + (Math.Abs(sx) * height - width) / 2.0 - 0.5);
        long y = (long)Math.Ceiling(height + (Math.Abs(sy) * sheared - height) / 2.0 - 0.5);
        if (width + 2 * x > int.MaxValue || height + 2 * y > int.MaxValue) throw new MagickException("width or height exceeds limit");

        // The original writes the background's components into the image as they are, whatever its colorspace.
        PixelColor background = image.Attributes.Background;
        PixelColor raw = image.IsGray ? background : background with { Colorspace = image.Colorspace };
        ComposeOperator compose = ComposeOperators.Parse(image.Attributes.Compose);
        // Opaque images only need the alpha channel that the original adds where alpha can make a difference.
        if (raw.HasAlpha || compose is not (ComposeOperator.Over or ComposeOperator.SrcOver or ComposeOperator.Copy)) image.AddAlpha();
        // It also stays the border colour, as it does in the original.
        image.Attributes.BorderColor = raw;
        Decorator.Border(image, (int)x, (int)y, compose);
        ShearRows(image, sx, width, height, (int)x, (image.Height - height) / 2, raw);
        ShearColumns(image, sy, (int)sheared, height, (image.Width - (int)sheared) / 2, (int)y, raw);
        CropToFit(image, sx, sy, width, height);
        if (!hadAlpha) image.RemoveAlphaChannel();
        image.Attributes.Page = new(page.X, page.Y, 0, 0);
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Colormap = null;
    }

    /// <summary>XShearImage(): moves the rows of a region sideways, blending neighbours for the fractional part.</summary>
    private static void ShearRows(Image image, double slope, int width, int height, int left, int top, PixelColor background)
    {
        int ch = image.Channels;
        RowParallel.ForRange(height, 2L * width * ch, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent((width + 2) * ch);
            Span<float> source = rented.AsSpan(0, (width + 2) * ch); // the row between two background pixels
            image.SetPixel(source[..ch], background);
            source[..ch].CopyTo(source[((width + 1) * ch)..]);
            for (int y = from; y < to; y++)
            {
                double shift = slope * (y - height / 2.0);
                if (shift == 0.0) continue;
                Span<float> row = image.MutableRow(top + y);
                bool right = shift > 0.0;
                shift = Math.Abs(shift);
                int step = (int)Math.Floor(shift) + 1;
                float area = (float)(shift - (step - 1));
                if (step > (right ? image.Width - left - width : left)) continue;
                row.Slice(left * ch, width * ch).CopyTo(source[ch..]);
                ReadOnlySpan<float> a = source[..^ch], b = source[ch..];
                Span<float> moved = row.Slice((right ? left + step - 1 : left - step) * ch, a.Length);
                Blend(right ? b : a, right ? a : b, area, moved, image.HasAlpha, ch);
                // The original leaves out black when it blends the last pixel with a background of another colorspace.
                if (LosesBlack(image)) moved[(right ? 0 : width) * ch + 3] = moved[(right ? 1 : width - 1) * ch + 3];
                Span<float> vacated = row.Slice((right ? left : left - step + width + 1) * ch, (step - 1) * ch);
                for (; vacated.Length > 0; vacated = vacated[ch..]) source[..ch].CopyTo(vacated);
            }
            ArrayPool<float>.Shared.Return(rented);
        });
    }

    private static bool LosesBlack(Image image) => image.ColorChannels == 4 && image.Attributes.Background.Colorspace != Colorspace.CMYK;

    /// <summary>YShearImage(): the same for columns, computed row by row from a copy.</summary>
    private static void ShearColumns(Image image, double slope, int width, int height, int left, int top, PixelColor background)
    {
        if (slope == 0.0) return;
        int ch = image.Channels, stride = width * ch;
        float[] rented = ArrayPool<float>.Shared.Rent((height + 2) * stride); // the region between two background rows
        image.SetPixel(rented.AsSpan(0, ch), background);
        for (int x = ch; x < stride; x += ch) rented.AsSpan(0, ch).CopyTo(rented.AsSpan(x));
        rented.AsSpan(0, stride).CopyTo(rented.AsSpan((height + 1) * stride));
        RowParallel.ForRange(height, stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
                image.Row(top + y).Slice(left * ch, stride).CopyTo(rented.AsSpan((y + 1) * stride));
        });
        // For each column: the output row its first blend lands on, and the weight; a direction of 0 leaves it alone.
        int[] first = new int[width], direction = new int[width], vacant = new int[width];
        float[] weight = new float[width];
        for (int x = 0; x < width; x++)
        {
            double shift = slope * (x - width / 2.0);
            if (shift == 0.0) continue;
            bool down = shift > 0.0;
            shift = Math.Abs(shift);
            int step = (int)Math.Floor(shift) + 1;
            if (step > (down ? image.Height - top - height : top)) continue;
            weight[x] = (float)(shift - (step - 1));
            first[x] = down ? top + step - 1 : top - step;
            vacant[x] = step - 1;
            direction[x] = down ? 1 : -1;
        }
        RowParallel.ForRange(image.Height, 3L * stride, (from, to) =>
        {
            ReadOnlySpan<float> source = rented.AsSpan(0, (height + 2) * stride);
            Span<float> before = stackalloc float[5];
            before = before[..ch];
            bool losesBlack = LosesBlack(image);
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y).Slice(left * ch, stride);
                for (int x = 0; x < width; x++)
                {
                    int d = direction[x], j = y - first[x];
                    if (d == 0) continue;
                    Span<float> q = row.Slice(x * ch, ch);
                    if ((uint)j <= (uint)height)
                    {
                        ReadOnlySpan<float> a = source.Slice(j * stride + x * ch, ch), b = source.Slice((j + 1) * stride + x * ch, ch);
                        if (d > 0) BlendPixel(b, a, weight[x], q, image.HasAlpha);
                        else BlendPixel(a, b, weight[x], q, image.HasAlpha);
                        if (losesBlack && j == (d > 0 ? 0 : height)) // black is left out here too; repeat the one before
                        {
                            int o = (d > 0 ? 1 : height - 1) * stride + x * ch;
                            a = source.Slice(o, ch);
                            b = source.Slice(o + stride, ch);
                            BlendPixel(d > 0 ? b : a, d > 0 ? a : b, weight[x], before, image.HasAlpha);
                            q[3] = before[3];
                        }
                    }
                    else if (d > 0 ? j < 0 && j >= -vacant[x] : j > height && j <= height + vacant[x]) source[..ch].CopyTo(q);
                }
            }
        });
        ArrayPool<float>.Shared.Return(rented);
    }

    private static void Blend(ReadOnlySpan<float> p, ReadOnlySpan<float> q, float area, Span<float> d, bool alpha, int ch)
    {
        if (alpha)
        {
            for (; d.Length >= ch; p = p[ch..], q = q[ch..], d = d[ch..]) BlendPixel(p[..ch], q[..ch], area, d[..ch], true);
            return;
        }
        Vector<float> wp = new(1 - area), wq = new(area);
        for (; d.Length >= Vector<float>.Count; p = p[Vector<float>.Count..], q = q[Vector<float>.Count..], d = d[Vector<float>.Count..])
            (new Vector<float>(p) * wp + new Vector<float>(q) * wq).CopyTo(d);
        for (int i = 0; i < d.Length; i++) d[i] = p[i] * (1 - area) + q[i] * area;
    }

    /// <summary>CompositePixelInfoAreaBlend(): the alpha-weighted average of two pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixel(ReadOnlySpan<float> p, ReadOnlySpan<float> q, float area, Span<float> d, bool alpha)
    {
        float wp = 1 - area, wq = area;
        if (!alpha)
        {
            for (int k = 0; k < d.Length; k++) d[k] = p[k] * wp + q[k] * wq;
            return;
        }
        wp *= (float)Quantum.Scale * p[^1];
        wq *= (float)Quantum.Scale * q[^1];
        double gamma = Math.Clamp((double)wp + wq, 0.0, 1.0);
        float scale = (float)Quantum.SafeReciprocal(gamma), total = (float)(Quantum.Range * gamma);
        if (d.Length == 4)
        {
            Vector128<float> sum = Vector128.Create(p) * wp + Vector128.Create(q) * wq;
            (sum * scale).WithElement(3, total).CopyTo(d);
            return;
        }
        for (int k = 0; k < d.Length - 1; k++) d[k] = scale * (p[k] * wp + q[k] * wq);
        d[^1] = total;
    }

    /// <summary>CropToFitImage(): cuts the canvas to the corners of the sheared region.</summary>
    private static void CropToFit(Image image, double sx, double sy, double width, double height)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < 4; i++)
        {
            double x = (i & 1) == 0 ? -width / 2.0 : width / 2.0, y = i < 2 ? -height / 2.0 : height / 2.0;
            x = Math.FusedMultiplyAdd(sx, y, x);
            y = Math.FusedMultiplyAdd(sy, x, y);
            x += image.Width / 2.0;
            y += image.Height / 2.0;
            (minX, maxX, minY, maxY) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minY, y), Math.Max(maxY, y));
        }
        image.Attributes.Page = default;
        Transform.Crop(image, new((int)Math.Ceiling(minX - 0.5), (int)Math.Ceiling(minY - 0.5),
            (int)Math.Floor(maxX - minX + 0.5), (int)Math.Floor(maxY - minY + 0.5)));
    }
}
