using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp;

/// <summary>
/// Two-dimensional Fourier transforms of complex planes with power-of-two sides, for convolution. The spectrum comes out
/// in scrambled order, which does not matter for multiplying spectra, and saves the unscrambling.
/// </summary>
internal sealed class PlaneTransform(int width, int height)
{
    /// <summary>Columns transformed together, one vector each way for real and imaginary parts.</summary>
    private const int Lanes = 16;

    private readonly (double[] Cos, double[] Sin) _across = Twiddles(width), _down = Twiddles(height);

    public int Width => width;
    public int Height => height;
    public int Length => width * height;

    /// <summary>Transforms from <paramref name="re"/> and <paramref name="im"/> in place, using scratch planes of the same size.</summary>
    public void Forward(double[] re, double[] im, double[] scratchRe, double[] scratchIm, bool parallel)
    {
        Pass(re, im, scratchRe, scratchIm, width, height, _down, false, parallel);
        Pass(scratchRe, scratchIm, re, im, height, width, _across, false, parallel);
    }

    /// <summary>Undoes <see cref="Forward"/>, but leaves values multiplied by <see cref="Length"/>.</summary>
    public void Inverse(double[] re, double[] im, double[] scratchRe, double[] scratchIm, bool parallel)
    {
        Pass(re, im, scratchRe, scratchIm, width, height, _down, true, parallel);
        Pass(scratchRe, scratchIm, re, im, height, width, _across, true, parallel);
    }

    private static (double[], double[]) Twiddles(int n)
    {
        double[] c = new double[n], s = new double[n];
        for (int i = 0; i < n; i++) (s[i], c[i]) = Math.SinCos(-2.0 * Math.PI * i / n);
        return (c, s);
    }

    /// <summary>
    /// Transforms the columns of one plane and writes them as rows of the other; doing so twice restores the orientation.
    /// </summary>
    private static void Pass(double[] re, double[] im, double[] outRe, double[] outIm, int count, int n,
        (double[] Cos, double[] Sin) table, bool inverse, bool parallel)
    {
        int blocks = (count + Lanes - 1) / Lanes;
        if (parallel) RowParallel.ForRange(blocks, (long)n * Lanes * 8, Run);
        else Run(0, blocks);

        void Run(int from, int to)
        {
            int size = n * Lanes;
            double[] r = ArrayPool<double>.Shared.Rent(size), i = ArrayPool<double>.Shared.Rent(size);
            for (int b = from; b < to; b++)
            {
                int first = b * Lanes, lanes = Math.Min(Lanes, count - first);
                if (lanes < Lanes)
                {
                    r.AsSpan(0, size).Clear();
                    i.AsSpan(0, size).Clear();
                }
                Gather(re, r, first, lanes, n, count);
                Gather(im, i, first, lanes, n, count);
                if (inverse) Backward(r.AsSpan(0, size), i.AsSpan(0, size), n, table.Cos, table.Sin);
                else Onward(r.AsSpan(0, size), i.AsSpan(0, size), n, table.Cos, table.Sin);
                Scatter(r, outRe, first, lanes, n);
                Scatter(i, outIm, first, lanes, n);
            }
            ArrayPool<double>.Shared.Return(r);
            ArrayPool<double>.Shared.Return(i);
        }

        static void Gather(double[] from, double[] to, int first, int lanes, int n, int stride)
        {
            for (int y = 0; y < n; y++) from.AsSpan(y * stride + first, lanes).CopyTo(to.AsSpan(y * Lanes, lanes));
        }

        static void Scatter(double[] from, double[] to, int first, int lanes, int n)
        {
            for (int y0 = 0; y0 < n; y0 += 32)
                for (int x = 0; x < lanes; x++)
                {
                    Span<double> row = to.AsSpan((first + x) * n, n);
                    for (int y = y0, end = Math.Min(y0 + 32, n); y < end; y++) row[y] = from[y * Lanes + x];
                }
        }
    }

    private static void Onward(Span<double> re, Span<double> im, int n, double[] cos, double[] sin)
    {
        int length = n;
        for (; length >= 4; length >>= 2)
        {
            int quarter = length / 4, step = n / length;
            for (int k = 0; k < quarter; k++)
            {
                double c1 = cos[k * step], s1 = sin[k * step], c2 = cos[2 * k * step], s2 = sin[2 * k * step];
                double c3 = cos[3 * k * step], s3 = sin[3 * k * step];
                for (int start = k; start < n; start += length)
                {
                    int a = start * Lanes, b = a + quarter * Lanes, c = b + quarter * Lanes, d = c + quarter * Lanes;
                    for (int half = 0; half < Lanes; half += 8, a += 8, b += 8, c += 8, d += 8)
                    {
                        Vector512<double> ar = Vector512.Create<double>(re.Slice(a, 8)), ai = Vector512.Create<double>(im.Slice(a, 8));
                        Vector512<double> br = Vector512.Create<double>(re.Slice(b, 8)), bi = Vector512.Create<double>(im.Slice(b, 8));
                        Vector512<double> cr = Vector512.Create<double>(re.Slice(c, 8)), ci = Vector512.Create<double>(im.Slice(c, 8));
                        Vector512<double> dr = Vector512.Create<double>(re.Slice(d, 8)), di = Vector512.Create<double>(im.Slice(d, 8));
                        Vector512<double> t0r = ar + cr, t0i = ai + ci, t1r = ar - cr, t1i = ai - ci;
                        Vector512<double> t2r = br + dr, t2i = bi + di, t3r = bi - di, t3i = dr - br;
                        (t0r + t2r).CopyTo(re.Slice(a, 8));
                        (t0i + t2i).CopyTo(im.Slice(a, 8));
                        Turn(t0r - t2r, t0i - t2i, c2, s2, re.Slice(b, 8), im.Slice(b, 8));
                        Turn(t1r + t3r, t1i + t3i, c1, s1, re.Slice(c, 8), im.Slice(c, 8));
                        Turn(t1r - t3r, t1i - t3i, c3, s3, re.Slice(d, 8), im.Slice(d, 8));
                    }
                }
            }
        }
        if (length == 2) Pairs(re, im);
    }

    private static void Backward(Span<double> re, Span<double> im, int n, double[] cos, double[] sin)
    {
        int length = 1;
        if ((System.Numerics.BitOperations.Log2((uint)n) & 1) != 0)
        {
            Pairs(re, im);
            length = 2;
        }
        while (length < n)
        {
            int quarter = length;
            length *= 4;
            int step = n / length;
            for (int k = 0; k < quarter; k++)
            {
                double c1 = cos[k * step], s1 = -sin[k * step], c2 = cos[2 * k * step], s2 = -sin[2 * k * step];
                double c3 = cos[3 * k * step], s3 = -sin[3 * k * step];
                for (int start = k; start < n; start += length)
                {
                    int a = start * Lanes, b = a + quarter * Lanes, c = b + quarter * Lanes, d = c + quarter * Lanes;
                    for (int half = 0; half < Lanes; half += 8, a += 8, b += 8, c += 8, d += 8)
                    {
                        Vector512<double> ar = Vector512.Create<double>(re.Slice(a, 8)), ai = Vector512.Create<double>(im.Slice(a, 8));
                        (Vector512<double> br, Vector512<double> bi) = Turned(re.Slice(b, 8), im.Slice(b, 8), c2, s2);
                        (Vector512<double> cr, Vector512<double> ci) = Turned(re.Slice(c, 8), im.Slice(c, 8), c1, s1);
                        (Vector512<double> dr, Vector512<double> di) = Turned(re.Slice(d, 8), im.Slice(d, 8), c3, s3);
                        Vector512<double> s0r = ar + br, s0i = ai + bi, s1r = ar - br, s1i = ai - bi;
                        Vector512<double> s2r = cr + dr, s2i = ci + di, s3r = di - ci, s3i = cr - dr;
                        (s0r + s2r).CopyTo(re.Slice(a, 8));
                        (s0i + s2i).CopyTo(im.Slice(a, 8));
                        (s1r + s3r).CopyTo(re.Slice(b, 8));
                        (s1i + s3i).CopyTo(im.Slice(b, 8));
                        (s0r - s2r).CopyTo(re.Slice(c, 8));
                        (s0i - s2i).CopyTo(im.Slice(c, 8));
                        (s1r - s3r).CopyTo(re.Slice(d, 8));
                        (s1i - s3i).CopyTo(im.Slice(d, 8));
                    }
                }
            }
        }
    }

    private static void Turn(Vector512<double> r, Vector512<double> i, double c, double s, Span<double> re, Span<double> im)
    {
        (r * c - i * s).CopyTo(re);
        (r * s + i * c).CopyTo(im);
    }

    private static (Vector512<double>, Vector512<double>) Turned(ReadOnlySpan<double> re, ReadOnlySpan<double> im, double c, double s)
    {
        Vector512<double> r = Vector512.Create(re), i = Vector512.Create(im);
        return (r * c - i * s, r * s + i * c);
    }

    private static void Pairs(Span<double> re, Span<double> im)
    {
        for (; re.Length >= 2 * Lanes && im.Length >= 2 * Lanes; re = re[(2 * Lanes)..], im = im[(2 * Lanes)..])
        {
            for (int o = 0; o < Lanes; o += 8)
            {
                Vector512<double> a = Vector512.Create<double>(re.Slice(o, 8)), b = Vector512.Create<double>(re.Slice(o + Lanes, 8));
                (a + b).CopyTo(re.Slice(o, 8));
                (a - b).CopyTo(re.Slice(o + Lanes, 8));
                a = Vector512.Create<double>(im.Slice(o, 8));
                b = Vector512.Create<double>(im.Slice(o + Lanes, 8));
                (a + b).CopyTo(im.Slice(o, 8));
                (a - b).CopyTo(im.Slice(o + Lanes, 8));
            }
        }
    }
}
