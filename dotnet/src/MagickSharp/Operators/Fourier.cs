using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    private static void RegisterFourier(OperatorTable table)
    {
        table.List("-fft", 0, static (context, a) => context.ReplaceImages(Fourier.Forward(context.Images[0], polar: true)));
        table.List("+fft", 0, static (context, a) => context.ReplaceImages(Fourier.Forward(context.Images[0], polar: false)));
        table.List("-ift", 0, static (context, a) => Inverse(context, polar: true));
        table.List("+ift", 0, static (context, a) => Inverse(context, polar: false));
        table.List("-complex", 1, static (context, a) =>
            context.ReplaceImages(ComplexOperations.Apply(context.Images, ComplexOperations.Parse(a[0]))));

        static void Inverse(PipelineContext context, bool polar)
        {
            if (context.Images.Count < 2) throw new MagickException("image sequence is required `-ift'");
            context.ReplaceImages([Fourier.Inverse(context.Images[0], context.Images[1], polar)]);
        }
    }
}

/// <summary>
/// -fft and -ift of MagickCore/fourier.c. The transform is our own; the original uses FFTW. The zero frequency is at
/// (width/2, height/2). Polar form is magnitude and phase, with the phase from -pi..pi mapped to 0..1; the other form is the
/// real and imaginary part. The forward transform is divided by the number of pixels unless "fourier:normalize" says
/// otherwise.
/// </summary>
internal static class Fourier
{
    private const string Normalize = "fourier:normalize";

    public static Image[] Forward(Image image, bool polar)
    {
        int width = checked(image.Width + (image.Width & 1)), height = checked(image.Height + (image.Height & 1));
        int channels = image.Channels;
        Image first = Transform.NewCanvas(image, width, height), second = Transform.NewCanvas(image, width, height);
        first.Attributes.Depth = second.Attributes.Depth = 32;
        // Only colours, black and alpha are transformed.
        first.SetMetaChannels(image.MetaChannels);
        second.SetMetaChannels(image.MetaChannels);
        bool scale = !image.Attributes.Artifacts.TryGetValue(Normalize, out string? value) || value.Equals("forward", StringComparison.OrdinalIgnoreCase);
        double gamma = scale ? 1.0 / ((double)width * height) : 1.0;
        using RealFft2D fft = new(width, height);
        for (int channel = 0; channel < channels; channel++)
        {
            int c = channel;
            fft.Forward((y, row) =>
            {
                if (y >= image.Height) return;
                ReadOnlySpan<float> p = image.Row(y);
                for (int x = 0, i = c; x < row.Length && i < p.Length; x++, i += channels) row[x] = Quantum.Scale * p[i];
            });
            RowParallel.ForRange(height, width * (polar ? 16L : 2L), (from, to) =>
            {
                double[] scratch = ArrayPool<double>.Shared.Rent(fft.Center);
                Span<double> t = scratch.AsSpan(0, fft.Center);
                for (int y = from; y < to; y++)
                {
                    Span<double> re = fft.Real(y), im = fft.Imaginary(y);
                    if (gamma != 1.0)
                    {
                        TensorPrimitives.Multiply(re, gamma, re);
                        TensorPrimitives.Multiply(im, gamma, im);
                    }
                    if (!polar) continue;
                    TensorPrimitives.Hypot<double>(re, im, t);
                    TensorPrimitives.Atan2<double>(im, re, im);
                    t.CopyTo(re);
                }
                ArrayPool<double>.Shared.Return(scratch);
            });
            RowParallel.For(height, width * 2L, y =>
            {
                int target = (y + height / 2) % height, mirror = (height - y) % height;
                Swap(fft.Real(y), fft.Real(mirror), first.MutableRow(target), c, channels, 1.0, 0.0, 1.0);
                (double factor, double offset) = polar ? (1.0 / (2.0 * Math.PI), 0.5) : (1.0, 0.0);
                Swap(fft.Imaginary(y), fft.Imaginary(mirror), second.MutableRow(target), c, channels, factor, offset, -1.0);
            });
        }
        return [first, second];
    }

    /// <summary>
    /// ForwardQuadrantSwap() for a row: the left half of the spectrum goes to the right, and the other half follows from the
    /// symmetry of the transform of real data.
    /// </summary>
    private static void Swap(ReadOnlySpan<double> row, ReadOnlySpan<double> mirror, Span<float> output, int channel, int channels,
        double factor, double offset, double sign)
    {
        int width = output.Length / channels, half = width / 2;
        for (int x = 0, o = half * channels + channel; x < half; x++, o += channels)
            output[o] = Quantum.FromDouble(Quantum.Range * (row[x] * factor + offset));
        output[channel] = Quantum.FromDouble(Quantum.Range * (row[half] * factor + offset));
        for (int x = half + 1, o = channels + channel; x < width; x++, o += channels)
            output[o] = Quantum.FromDouble(Quantum.Range * (sign * mirror[width - x] * factor + offset));
    }

    public static Image Inverse(Image first, Image second, bool polar)
    {
        if (first.Width != second.Width || first.Height != second.Height) throw new MagickException($"image size differs `{first.Attributes.FileName}'");
        int width = first.Width, height = first.Height, channels = first.Channels;
        Image result = first.CloneEmpty(width, height);
        result.SetMetaChannels(first.MetaChannels);
        bool scale = first.Attributes.Artifacts.TryGetValue(Normalize, out string? value) && value.Equals("inverse", StringComparison.OrdinalIgnoreCase);
        double gamma = scale ? 1.0 / ((double)width * height) : 1.0;
        using RealFft2D fft = new(width, height);
        for (int channel = 0; channel < channels; channel++)
        {
            int c = channel;
            // GetPixelRed() and so on of the second image: absent colours are the first sample, absent alpha is opaque.
            bool isAlpha = c == first.AlphaIndex, opaque = isAlpha && !second.HasAlpha;
            bool zero = !isAlpha && c == 3 && second.ColorChannels < 4;
            // The original transforms red, green and blue in turn, all into the only channel of a gray image, so blue remains.
            int c2 = isAlpha ? second.AlphaIndex : first.ColorChannels == 1 && second.ColorChannels >= 3 ? 2 : c < second.ColorChannels ? c : 0;
            RowParallel.ForRange(height, width * (polar ? 16L : 2L), (from, to) =>
            {
                double[] scratch = ArrayPool<double>.Shared.Rent(2 * fft.Center);
                Span<double> sin = scratch.AsSpan(0, fft.Center), cos = scratch.AsSpan(fft.Center, fft.Center);
                for (int y = from; y < to; y++)
                {
                    Span<double> re = fft.Real(y), im = fft.Imaginary(y);
                    ReadOnlySpan<float> p = first.Row((y + height / 2) % height), q = second.Row((y + height / 2) % height);
                    for (int x = 0; x < re.Length; x++)
                    {
                        int s = (x + width / 2) % width;
                        re[x] = Quantum.Scale * p[s * channels + c];
                        im[x] = opaque ? 1.0 : zero ? 0.0 : Quantum.Scale * q[s * second.Channels + c2];
                    }
                    if (polar)
                    {
                        TensorPrimitives.Subtract(im, 0.5, im);
                        TensorPrimitives.Multiply(im, 2.0 * Math.PI, im);
                        TensorPrimitives.SinCos(im, sin, cos);
                        TensorPrimitives.Multiply(re, sin, im);
                        TensorPrimitives.Multiply(re, cos, re);
                    }
                    if (gamma == 1.0) continue;
                    TensorPrimitives.Multiply(re, gamma, re);
                    TensorPrimitives.Multiply(im, gamma, im);
                }
                ArrayPool<double>.Shared.Return(scratch);
            });
            fft.Inverse((y, row) =>
            {
                Span<float> d = result.MutableRow(y);
                for (int x = 0, i = c; x < row.Length && i < d.Length; x++, i += channels) d[i] = Quantum.FromDouble(Quantum.Range * row[x]);
            });
        }
        return result;
    }
}

/// <summary>What -complex calculates.</summary>
public enum ComplexOperator { Conjugate, Add, Divide, MagnitudePhase, Multiply, RealImaginary, Subtract }

/// <summary>ComplexImages(): arithmetic on pairs of images that hold real and imaginary parts.</summary>
internal static class ComplexOperations
{
    public static ComplexOperator Parse(string text)
        => Enum.TryParse(text.Replace("-", "").Replace("_", ""), ignoreCase: true, out ComplexOperator op) && !char.IsAsciiDigit(text[0]) ? op
            : throw new MagickException($"unrecognized complex operator '{text}'");

    public static List<Image> Apply(IReadOnlyList<Image> images, ComplexOperator op)
    {
        if (images.Count < 2) throw new MagickException("-complex needs a sequence of images");
        Image ar = images[0], ai = images[1];
        (Image br, Image bi) = images.Count > 3 ? (images[2], images[3]) : (ar, ai);
        double snr = ar.Attributes.Artifacts.TryGetValue("complex:snr", out string? text) ? OptionParser.Number(text) : 0.0;
        Image cr = ar.Clone(), ci = ai.Clone();
        cr.Attributes.Depth = ci.Attributes.Depth = 32;
        int channels = Math.Min(Math.Min(Count(ar), Count(ai)), Math.Min(Count(br), Count(bi)));
        int columns = Math.Min(ar.Width, ai.Width), rows = Math.Min(ar.Height, ai.Height), n = columns * channels;
        if (op is ComplexOperator.Add or ComplexOperator.Subtract or ComplexOperator.Multiply or ComplexOperator.Divide
            && images.Take(4).All(i => i.ChannelsWithMasks == channels && i.Channels == channels && i.Width == columns && i.Height == rows))
        {
            cr.ReplacePixels(ar.CloneEmpty(columns, rows));
            ci.ReplacePixels(ai.CloneEmpty(columns, rows));
            RowParallel.For(rows, n * 2L, y => Combine(ar.Row(y), ai.Row(y), br.Row(y), bi.Row(y), cr.MutableRow(y), ci.MutableRow(y), op, snr));
            return [cr, ci];
        }
        _ = cr.MutablePixels;
        _ = ci.MutablePixels;
        RowParallel.ForRange(rows, n * (op is ComplexOperator.MagnitudePhase or ComplexOperator.RealImaginary ? 16L : 6L), (from, to) =>
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(n * 7);
            float[] outside = ArrayPool<float>.Shared.Rent(columns * 6);
            Span<double> a = scratch.AsSpan(0, n), b = scratch.AsSpan(n, n), c = scratch.AsSpan(2 * n, n), d = scratch.AsSpan(3 * n, n);
            Span<double> r = scratch.AsSpan(4 * n, n), i = scratch.AsSpan(5 * n, n), t = scratch.AsSpan(6 * n, n);
            for (int y = from; y < to; y++)
            {
                Read(ar, y, columns, channels, outside, a);
                Read(ai, y, columns, channels, outside, b);
                if (op is ComplexOperator.Add or ComplexOperator.Subtract or ComplexOperator.Multiply or ComplexOperator.Divide)
                {
                    Read(br, y, columns, channels, outside, c);
                    Read(bi, y, columns, channels, outside, d);
                }
                switch (op)
                {
                    case ComplexOperator.Add:
                        TensorPrimitives.Add(a, c, r);
                        TensorPrimitives.Add(b, d, i);
                        break;
                    case ComplexOperator.Subtract:
                        TensorPrimitives.Subtract(a, c, r);
                        TensorPrimitives.Subtract(b, d, i);
                        break;
                    case ComplexOperator.Multiply:
                        for (int k = 0; k < r.Length; k++)
                        {
                            r[k] = a[k] * c[k] - b[k] * d[k];
                            i[k] = b[k] * c[k] + a[k] * d[k];
                        }
                        break;
                    case ComplexOperator.Divide:
                        for (int k = 0; k < r.Length; k++)
                        {
                            double g = Quantum.SafeReciprocal(c[k] * c[k] + d[k] * d[k] + snr);
                            r[k] = g * (a[k] * c[k] + b[k] * d[k]);
                            i[k] = g * (b[k] * c[k] - a[k] * d[k]);
                        }
                        break;
                    case ComplexOperator.MagnitudePhase:
                        TensorPrimitives.Multiply(a, a, t);
                        TensorPrimitives.MultiplyAdd(b, b, t, t);
                        TensorPrimitives.Sqrt(t, r);
                        TensorPrimitives.Atan2<double>(b, a, i);
                        TensorPrimitives.Divide(i, 2.0 * Math.PI, i);
                        TensorPrimitives.Add(i, 0.5, i);
                        break;
                    case ComplexOperator.RealImaginary:
                        TensorPrimitives.Subtract(b, 0.5, t);
                        TensorPrimitives.Multiply(t, 2.0 * Math.PI, t);
                        TensorPrimitives.SinCos(t, i, r);
                        TensorPrimitives.Multiply(i, a, i);
                        TensorPrimitives.Multiply(r, a, r);
                        break;
                    default:
                        a.CopyTo(r);
                        TensorPrimitives.Negate(b, i);
                        break;
                }
                Write(r, channels, cr, y);
                Write(i, channels, ci, y);
            }
            ArrayPool<double>.Shared.Return(scratch);
            ArrayPool<float>.Shared.Return(outside);
        });
        cr.LoseMetaUnderMask(Math.Max(channels - FirstMeta(cr), 0));
        ci.LoseMetaUnderMask(Math.Max(channels - FirstMeta(ci), 0));
        return [cr, ci];

        // Channels correspond by position: the images may have different ones there.
        static int Count(Image image) => image.ChannelsWithMasks;
    }

    /// <summary>The arithmetic operators for rows of the same layout.</summary>
    private static void Combine(ReadOnlySpan<float> ar, ReadOnlySpan<float> ai, ReadOnlySpan<float> br, ReadOnlySpan<float> bi,
        Span<float> cr, Span<float> ci, ComplexOperator op, double snr)
    {
        const int size = 16;
        Span<float> rest = stackalloc float[6 * size];
        while (cr.Length > 0)
        {
            if (cr.Length < size)
            {
                rest.Clear();
                ar.CopyTo(rest);
                ai.CopyTo(rest[size..]);
                br.CopyTo(rest[(2 * size)..]);
                bi.CopyTo(rest[(3 * size)..]);
                Step(rest, rest[size..], rest[(2 * size)..], rest[(3 * size)..], rest[(4 * size)..], rest[(5 * size)..], op, snr);
                rest.Slice(4 * size, cr.Length).CopyTo(cr);
                rest.Slice(5 * size, ci.Length).CopyTo(ci);
                return;
            }
            Step(ar, ai, br, bi, cr, ci, op, snr);
            ar = ar[size..];
            ai = ai[size..];
            br = br[size..];
            bi = bi[size..];
            cr = cr[size..];
            ci = ci[size..];
        }

        static void Step(ReadOnlySpan<float> ar, ReadOnlySpan<float> ai, ReadOnlySpan<float> br, ReadOnlySpan<float> bi,
            Span<float> cr, Span<float> ci, ComplexOperator op, double snr)
        {
            (Vector512<double> a0, Vector512<double> a1) = Load(ar);
            (Vector512<double> b0, Vector512<double> b1) = Load(ai);
            (Vector512<double> c0, Vector512<double> c1) = Load(br);
            (Vector512<double> d0, Vector512<double> d1) = Load(bi);
            (Vector512<double> r0, Vector512<double> i0) = Compute(a0, b0, c0, d0, op, snr);
            (Vector512<double> r1, Vector512<double> i1) = Compute(a1, b1, c1, d1, op, snr);
            Store(r0, r1, cr);
            Store(i0, i1, ci);
        }

        static (Vector512<double>, Vector512<double>) Load(ReadOnlySpan<float> s)
        {
            (Vector512<double> low, Vector512<double> high) = Vector512.Widen(Vector512.Create(s));
            return (low * Quantum.Scale, high * Quantum.Scale);
        }

        static void Store(Vector512<double> low, Vector512<double> high, Span<float> d)
        {
            Vector512<float> v = Vector512.Narrow(low * Quantum.Range, high * Quantum.Range);
            (v & Vector512.Equals(v, v)).CopyTo(d);
        }

        static (Vector512<double>, Vector512<double>) Compute(Vector512<double> a, Vector512<double> b, Vector512<double> c, Vector512<double> d,
            ComplexOperator op, double snr)
        {
            switch (op)
            {
                case ComplexOperator.Add: return (a + c, b + d);
                case ComplexOperator.Subtract: return (a - c, b - d);
                case ComplexOperator.Multiply: return (a * c - b * d, b * c + a * d);
            }
            // The sum of squares may be negative through the noise ratio: MagickSafeReciprocal() keeps the sign.
            Vector512<double> g = c * c + d * d + Vector512.Create(snr), tiny = Vector512.Create(Quantum.Epsilon);
            Vector512<double> least = Vector512.ConditionalSelect(Vector512.LessThan(g, Vector512<double>.Zero), -tiny, tiny);
            g = Vector512<double>.One / Vector512.ConditionalSelect(Vector512.LessThan(Vector512.Abs(g), tiny), least, g);
            return (g * (a * c + b * d), g * (b * c - a * d));
        }
    }

    private static int FirstMeta(Image image) => image.ChannelsWithMasks - image.MetaChannels;

    /// <summary>The first <paramref name="channels"/> samples of each pixel, 0..1; beyond the image, its edge or -virtual-pixel.</summary>
    private static void Read(Image image, int y, int columns, int channels, Span<float> outside, Span<double> d)
    {
        int n = image.Channels;
        ReadOnlySpan<float> p;
        // Masks sit between the pixels and the meta channels.
        int first = FirstMeta(image), read = image.Masks?.Read is null ? -1 : n, write = image.Masks?.Write is null ? -1 : read < 0 ? n : n + 1;
        for (int c = n; c < first && c < channels; c++)
        {
            float[] mask = c == read ? image.Masks!.Read! : c == write ? image.Masks!.Write! : image.Masks!.Composite!;
            for (int x = 0, o = c, at = Math.Min(y, image.Height - 1) * image.Width; x < columns; x++, o += channels)
                d[o] = Quantum.Scale * mask[at + Math.Min(x, image.Width - 1)];
        }
        for (int m = 0; first + m < channels; m++)
        {
            p = image.MetaRow(m, Math.Min(y, image.Height - 1));
            if (y >= image.Height || columns > image.Width)
            {
                using Image plane = MetaPlanes.Plane(image, m, withAlpha: false);
                VirtualPixels.CopyRow(plane, 0, y, columns, outside);
                p = outside;
            }
            for (int x = 0, o = first + m; x < columns; x++, o += channels) d[o] = Quantum.Scale * p[x];
        }
        if (y < image.Height && columns <= image.Width) p = image.Row(y)[..(columns * n)];
        else
        {
            VirtualPixels.CopyRow(image, 0, y, columns, outside);
            p = outside[..(columns * n)];
        }
        if (n == channels)
        {
            TensorPrimitives.ConvertTruncating(p, d);
            TensorPrimitives.Multiply(d, Quantum.Scale, d);
            return;
        }
        for (int i = 0, o = 0; o < d.Length; i += n, o += channels)
            for (int c = 0; c < channels && c < n; c++) d[o + c] = Quantum.Scale * p[i + c];
    }

    private static void Write(Span<double> s, int channels, Image image, int y)
    {
        int n = image.Channels;
        Span<float> d = image.MutableRow(y);
        for (int m = 0, first = FirstMeta(image); first + m < channels; m++)
        {
            Span<float> plane = image.MutableMetaRow(m, y);
            for (int i = first + m, x = 0; i < s.Length; i += channels, x++) plane[x] = Quantum.FromDouble(Quantum.Range * s[i]);
        }
        if (n == channels)
        {
            TensorPrimitives.Multiply(s, Quantum.Range, s);
            TensorPrimitives.ConvertTruncating<double, float>(s, d);
            if (TensorPrimitives.IsNaNAny<float>(d[..s.Length]))
                foreach (ref float v in d[..s.Length]) if (float.IsNaN(v)) v = 0f;
            return;
        }
        for (int i = 0, o = 0; i < s.Length; i += channels, o += n)
            for (int c = 0; c < channels && c < n; c++) d[o + c] = Quantum.FromDouble(Quantum.Range * s[i + c]);
    }
}
