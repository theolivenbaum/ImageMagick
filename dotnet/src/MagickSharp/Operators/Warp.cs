using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>Effects of MagickCore/visual-effects.c that move pixels: swirl, implode and wave.</summary>
public static class Warp
{
    /// <summary>SwirlImage(): rotates the pixels of the largest ellipse, up to <paramref name="degrees"/> at its centre.</summary>
    public static void Swirl(Image image, double degrees)
    {
        if (MetaPlanes.Split(image, plane => Swirl(plane, degrees))) return;
        double radians = Math.PI * degrees / 180.0;
        double radius = Math.Max(image.Width / 2.0, image.Height / 2.0);
        InEllipse(image, (dx, dy, distance) =>
        {
            double factor = 1.0 - Math.Sqrt(distance) / radius;
            (double sine, double cosine) = Math.SinCos(radians * factor * factor);
            return (cosine * dx - sine * dy, sine * dx + cosine * dy);
        });
    }

    /// <summary>ImplodeImage(): pulls pixels towards the centre, or pushes them out for a negative amount.</summary>
    public static void Implode(Image image, double amount)
    {
        if (MetaPlanes.Split(image, plane => Implode(plane, amount))) return;
        double inverse = Quantum.SafeReciprocal(Math.Max(0.5 * image.Width, 0.5 * image.Height));
        InEllipse(image, (dx, dy, distance) =>
        {
            double factor = distance > 0.0 ? Math.Pow(Math.Sin(Math.PI * Math.Sqrt(distance) * inverse / 2.0), -amount) : 1.0;
            return (factor * dx, factor * dy);
        });
    }

    /// <summary>
    /// Resamples the pixels inside the ellipse that touches the image's edges. <paramref name="map"/> gets the offset from
    /// the centre, scaled so that the ellipse is a circle, and its squared length.
    /// </summary>
    private static void InEllipse(Image image, Func<double, double, double, (double X, double Y)> map)
    {
        if (image.Attributes.Background.Alpha != Quantum.Range) image.AddAlpha();
        double centerX = 0.5 * image.Width, centerY = 0.5 * image.Height, radius = Math.Max(centerX, centerY);
        double scaleX = image.Width < image.Height ? (double)image.Height / image.Width : 1.0;
        double scaleY = image.Width > image.Height ? (double)image.Width / image.Height : 1.0;
        Image result = image.CloneEmpty(image.Width, image.Height);
        (double[] columns, double[] rows) = image.Masks is null ? ([], []) : (new double[image.Width * image.Height], new double[image.Width * image.Height]);
        bool[]? update = Interpolation.UpdateFlags(image);
        RowParallel.For(image.Height, image.Stride * 16L, y =>
        {
            int ch = image.Channels;
            ReadOnlySpan<float> s = image.Row(y);
            Span<float> d = result.MutableRow(y);
            double dy = scaleY * (y - centerY);
            for (int x = 0; x < image.Width; x++)
            {
                double dx = scaleX * (x - centerX), distance = dx * dx + dy * dy;
                if (columns.Length > 0) (columns[y * image.Width + x], rows[y * image.Width + x]) = (x, y);
                if (distance < radius * radius)
                {
                    (double u, double v) = map(dx, dy, distance);
                    u = u / scaleX + centerX;
                    v = v / scaleY + centerY;
                    if (Math.Abs(u) <= 1e9 && Math.Abs(v) <= 1e9)
                    {
                        if (columns.Length > 0) (columns[y * image.Width + x], rows[y * image.Width + x]) = (u, v);
                        Interpolation.SampleChannels(image, InterpolateMethod.Undefined, u, v, d.Slice(x * ch, ch), update);
                        continue;
                    }
                }
                s.Slice(x * ch, ch).CopyTo(d[(x * ch)..]);
            }
        });
        image.ReplacePixels(result);
        if (columns.Length > 0) image.Masks = image.Masks!.Resample(image, columns, rows);
    }

    /// <summary>WaveImage(): shifts columns along a sine wave, filling with the background colour.</summary>
    public static void Wave(Image image, double amplitude, double waveLength)
    {
        if (MetaPlanes.Split(image, plane => Wave(plane, amplitude, waveLength))) return;
        if (image.Attributes.Background.Alpha != Quantum.Range) image.AddAlpha();
        double height = image.Height + 2.0 * Math.Abs(amplitude);
        if (!(height < int.MaxValue / 2)) throw new MagickException("wave amplitude too large");
        using Image canvas = image.Clone();
        canvas.Attributes.VirtualPixel = VirtualPixelMethod.Background;
        Image result = Transform.NewCanvas(image, image.Width, (int)height);
        float[] sines = ArrayPool<float>.Shared.Rent(image.Width);
        for (int i = 0; i < image.Width; i++)
        {
            sines[i] = (float)(Math.Abs(amplitude) + amplitude
                * Math.Sin(2.0 * Math.PI * i * Quantum.SafeReciprocal(waveLength)));
        }
        bool[]? update = Interpolation.UpdateFlags(canvas);
        RowParallel.For(result.Height, result.Stride * 8L, y =>
        {
            int ch = canvas.Channels;
            Span<float> d = result.MutableRow(y);
            for (int x = 0; x < canvas.Width; x++)
                Interpolation.SampleChannels(canvas, InterpolateMethod.Undefined, x, y - (double)sines[x], d.Slice(x * ch, ch), update);
        });
        ArrayPool<float>.Shared.Return(sines);
        Transform.Adopt(image, result);
    }
}
