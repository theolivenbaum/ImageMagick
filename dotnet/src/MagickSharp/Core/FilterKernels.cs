using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp;

/// <summary>
/// Weighted sums of rows and pixels for separable resampling. The overloads with alpha weight colours by their alpha and
/// work in double precision like the original: where positive and negative lobes cancel, single precision is not enough.
/// </summary>
internal static class FilterKernels
{
    /// <summary>Samples a horizontal kernel may read past the last pixel; its source row needs that much padding.</summary>
    internal const int Padding = 8;

    /// <summary>
    /// d[i] = sum over j of weights[j] * source[j * stride + i]. Works in vertical strips so that sums stay in registers.
    /// </summary>
    public static void Rows(ReadOnlySpan<float> source, int stride, ReadOnlySpan<float> weights, Span<float> d)
    {
        int x = 0, wide = 4 * Vector512<float>.Count;
        for (; x + wide <= d.Length; x += wide) Strip4(source[x..], stride, weights, d.Slice(x, wide));
        for (; x + Vector512<float>.Count <= d.Length; x += Vector512<float>.Count) Strip(source[x..], stride, weights, d[x..]);
        if (x == d.Length) return;
        if (d.Length >= Vector512<float>.Count)
        {
            x = d.Length - Vector512<float>.Count;
            Strip(source[x..], stride, weights, d[x..]);
            return;
        }
        for (; x < d.Length; x++)
        {
            float sum = 0;
            for (int j = 0; j < weights.Length; j++) sum += weights[j] * source[j * stride + x];
            d[x] = sum;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Strip4(ReadOnlySpan<float> s, int stride, ReadOnlySpan<float> weights, Span<float> d)
    {
        Vector512<float> a = Vector512<float>.Zero, b = a, c = a, e = a;
        for (int j = 0, o = 0; j < weights.Length; j++, o += stride)
        {
            ReadOnlySpan<float> p = s.Slice(o, 64);
            Vector512<float> w = Vector512.Create(weights[j]);
            a = Vector512.MultiplyAddEstimate(w, Vector512.Create(p), a);
            b = Vector512.MultiplyAddEstimate(w, Vector512.Create(p.Slice(16, 16)), b);
            c = Vector512.MultiplyAddEstimate(w, Vector512.Create(p.Slice(32, 16)), c);
            e = Vector512.MultiplyAddEstimate(w, Vector512.Create(p.Slice(48, 16)), e);
        }
        d = d[..64];
        a.CopyTo(d);
        b.CopyTo(d.Slice(16, 16));
        c.CopyTo(d.Slice(32, 16));
        e.CopyTo(d.Slice(48, 16));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Strip(ReadOnlySpan<float> s, int stride, ReadOnlySpan<float> weights, Span<float> d)
    {
        Vector512<float> a = Vector512<float>.Zero;
        for (int j = 0, o = 0; j < weights.Length; j++, o += stride)
            a = Vector512.MultiplyAddEstimate(Vector512.Create(weights[j]), Vector512.Create(s.Slice(o, 16)), a);
        a.CopyTo(d);
    }

    /// <summary>The vertical kernel for pixels whose last channel is alpha.</summary>
    public static void RowsAlpha(ReadOnlySpan<float> source, int stride, ReadOnlySpan<double> weights, Span<float> d, int channels)
    {
        int x = 0;
        if (channels is 2 or 4)
        {
            // Two registers of eight doubles: four RGBA or eight gray+alpha pixels.
            for (; x + 16 <= d.Length; x += 16) StripAlpha(source[x..], stride, weights, d.Slice(x, 16), channels);
            if (x < d.Length && d.Length >= 16)
            {
                x = d.Length - 16;
                StripAlpha(source[x..], stride, weights, d.Slice(x, 16), channels);
                return;
            }
        }
        for (; x < d.Length; x += channels) PixelAlpha(source[x..], stride, weights, d.Slice(x, channels));
    }

    /// <summary>One output pixel from taps <paramref name="step"/> samples apart; the last channel is alpha.</summary>
    private static void PixelAlpha(ReadOnlySpan<float> s, int step, ReadOnlySpan<double> weights, Span<float> d)
    {
        int alpha = d.Length - 1;
        Span<double> sum = stackalloc double[8];
        sum.Clear();
        double gamma = 0;
        for (int j = 0, o = 0; j < weights.Length; j++, o += step)
        {
            ReadOnlySpan<float> p = s.Slice(o, d.Length);
            double w = weights[j], a = w * Quantum.Scale * p[alpha];
            gamma += a;
            for (int c = 0; c < alpha; c++) sum[c] += a * p[c];
            sum[alpha] += w * p[alpha];
        }
        gamma = Quantum.SafeReciprocal(gamma);
        for (int c = 0; c < alpha; c++) d[c] = Quantum.FromDouble(gamma * sum[c]);
        d[alpha] = Quantum.FromDouble(sum[alpha]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StripAlpha(ReadOnlySpan<float> s, int stride, ReadOnlySpan<double> weights, Span<float> d, int channels)
    {
        Vector512<long> alphaOf = AlphaIndices(channels);
        Vector512<double> isAlpha = AlphaMask(channels);
        // The alpha sums g and h are kept apart from the alpha channel: where they nearly cancel, their rounding shows.
        Vector512<double> a = Vector512<double>.Zero, b = a, g = a, h = a;
        for (int j = 0, o = 0; j < weights.Length; j++, o += stride)
        {
            (Vector512<double> p, Vector512<double> q) = Vector512.Widen(Vector512.Create(s.Slice(o, 16)));
            Vector512<double> w = Vector512.Create(weights[j]), scaled = Vector512.Create(weights[j] * Quantum.Scale);
            Vector512<double> u = scaled * Vector512.Shuffle(p, alphaOf), v = scaled * Vector512.Shuffle(q, alphaOf);
            g += u;
            h += v;
            a = Vector512.MultiplyAddEstimate(Vector512.ConditionalSelect(isAlpha, w, u), p, a);
            b = Vector512.MultiplyAddEstimate(Vector512.ConditionalSelect(isAlpha, w, v), q, b);
        }
        Vector512.Narrow(Unweight(a, g, isAlpha), Unweight(b, h, isAlpha)).CopyTo(d);
    }

    private static Vector512<long> AlphaIndices(int channels)
        => channels == 4 ? Vector512.Create(3L, 3, 3, 3, 7, 7, 7, 7) : Vector512.Create(1L, 1, 3, 3, 5, 5, 7, 7);

    private static Vector512<double> AlphaMask(int channels)
        => (channels == 4 ? Vector512.Create(0L, 0, 0, -1, 0, 0, 0, -1) : Vector512.Create(0L, -1, 0, -1, 0, -1, 0, -1)).AsDouble();

    /// <summary>Divides colour sums by the alpha sum of their pixel, like MagickSafeReciprocal(); NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<double> Unweight(Vector512<double> sum, Vector512<double> gamma, Vector512<double> isAlpha)
    {
        Vector512<double> tiny = Vector512.LessThan(Vector512.Abs(gamma), Vector512.Create(Quantum.Epsilon));
        Vector512<double> saturated = Vector512.ConditionalSelect(Vector512.LessThan(gamma, Vector512<double>.Zero),
            Vector512.Create(-Quantum.Epsilon), Vector512.Create(Quantum.Epsilon));
        gamma = Vector512.ConditionalSelect(tiny, saturated, gamma);
        Vector512<double> r = Vector512.ConditionalSelect(isAlpha, sum, sum * (Vector512<double>.One / gamma));
        return Vector512.ConditionalSelect(Vector512.Equals(r, r), r, Vector512<double>.Zero);
    }

    /// <summary>
    /// The horizontal kernel. Output pixel x is the sum of <c>counts[x]</c> pixels from <c>starts[x]</c>, with weights at
    /// <c>x * taps</c>. The source needs <see cref="Padding"/> readable samples after its last pixel.
    /// </summary>
    public static void Columns(ReadOnlySpan<float> s, Span<float> d, int channels, ReadOnlySpan<int> starts,
        ReadOnlySpan<int> counts, ReadOnlySpan<float> weights, int taps)
    {
        counts = counts[..starts.Length];
        if (channels == 1)
        {
            d = d[..starts.Length];
            for (int x = 0; x < starts.Length; x++)
                d[x] = Dot(s.Slice(starts[x], counts[x]), weights.Slice(x * taps, counts[x]));
            return;
        }
        for (int x = 0; x < starts.Length; x++)
        {
            ReadOnlySpan<float> w = weights.Slice(x * taps, counts[x]), p = s[(starts[x] * channels)..];
            Vector128<float> sum = Vector128<float>.Zero, more = sum;
            int n = 2 * channels;
            for (; w.Length >= 2 && p.Length >= 2 * n; w = w[2..], p = p[n..])
            {
                sum = Vector128.MultiplyAddEstimate(Vector128.Create(w[0]), Vector128.Create(p), sum);
                more = Vector128.MultiplyAddEstimate(Vector128.Create(w[1]), Vector128.Create(p[channels..]), more);
            }
            sum += more;
            for (; w.Length > 0; w = w[1..], p = p[channels..])
                sum = Vector128.MultiplyAddEstimate(Vector128.Create(w[0]), Vector128.Create(p), sum);
            Span<float> q = d.Slice(x * channels, channels);
            if (channels == 4) sum.CopyTo(q);
            else
            {
                q[2] = sum.GetElement(2);
                q[1] = sum.GetElement(1);
                q[0] = sum.GetElement(0);
            }
        }
    }

    private static float Dot(ReadOnlySpan<float> p, ReadOnlySpan<float> w)
    {
        float sum = 0;
        if (p.Length >= Vector256<float>.Count)
        {
            Vector256<float> v = Vector256<float>.Zero;
            for (; p.Length >= Vector256<float>.Count && w.Length >= Vector256<float>.Count; p = p[8..], w = w[8..])
                v = Vector256.MultiplyAddEstimate(Vector256.Create(p), Vector256.Create(w), v);
            sum = Vector256.Sum(v);
        }
        if (p.Length >= 4 && w.Length >= 4)
        {
            sum += Vector128.Dot(Vector128.Create(p), Vector128.Create(w));
            p = p[4..];
            w = w[4..];
        }
        for (int i = 0; i < p.Length && i < w.Length; i++) sum += p[i] * w[i];
        return sum;
    }

    /// <summary>The horizontal kernel for pixels whose last channel is alpha.</summary>
    public static void ColumnsAlpha(ReadOnlySpan<float> s, Span<float> d, int channels, ReadOnlySpan<int> starts,
        ReadOnlySpan<int> counts, ReadOnlySpan<double> weights, int taps)
    {
        if (channels != 4)
        {
            for (int x = 0; x < starts.Length; x++)
                PixelAlpha(s[(starts[x] * channels)..], channels, weights.Slice(x * taps, counts[x]), d.Slice(x * channels, channels));
            return;
        }
        Vector256<double> isAlpha = Vector256.Create(0L, 0, 0, -1).AsDouble();
        counts = counts[..starts.Length];
        for (int x = 0; x < starts.Length; x++)
        {
            ReadOnlySpan<double> w = weights.Slice(x * taps, counts[x]);
            ReadOnlySpan<float> p = s.Slice(starts[x] * 4, counts[x] * 4);
            Vector256<double> sum = Vector256<double>.Zero;
            Vector128<double> gammas = Vector128<double>.Zero;
            for (; w.Length >= 1 && p.Length >= 4; w = w[1..], p = p[4..])
            {
                Vector256<double> v = Vector256.WidenLower(Vector128.Create(p).ToVector256());
                Vector256<double> a = Vector256.Shuffle(v, Vector256.Create(3L, 3, 3, 3)) * (w[0] * Quantum.Scale);
                gammas += a.GetLower();
                sum = Vector256.MultiplyAddEstimate(Vector256.ConditionalSelect(isAlpha, Vector256.Create(w[0]), a), v, sum);
            }
            double gamma = Quantum.SafeReciprocal(gammas.ToScalar());
            sum = Vector256.ConditionalSelect(isAlpha, sum, sum * gamma);
            sum = Vector256.ConditionalSelect(Vector256.Equals(sum, sum), sum, Vector256<double>.Zero);
            Vector256.Narrow(sum, sum).GetLower().CopyTo(d.Slice(x * 4, 4));
        }
    }

    /// <summary>
    /// A weighted sum of rows with the channels in <paramref name="blend"/> multiplied by alpha (the last channel) and
    /// left that way, in full precision, for <see cref="ColumnsPremultiplied"/>.
    /// </summary>
    public static void RowsPremultiplied(ReadOnlySpan<float> s, int stride, ReadOnlySpan<double> weights, Span<double> d,
        ReadOnlySpan<bool> blend)
    {
        int x = 0, channels = blend.Length;
        d.Clear();
        if (channels is 2 or 4)
        {
            Vector512<long> alphaOf = AlphaIndices(channels);
            Vector512<double> one = Vector512<double>.One, scale = Vector512.Create(Quantum.Scale), blended = Vector512<double>.Zero;
            for (int i = 0; i < 8; i++) if (blend[i % channels]) blended = blended.WithElement(i, BitConverter.Int64BitsToDouble(-1));
            for (; x + 8 <= d.Length; x += 8)
            {
                Vector512<double> sum = Vector512<double>.Zero;
                for (int j = 0, o = x; j < weights.Length; j++, o += stride)
                {
                    Vector512<double> p = Vector512.WidenLower(Vector256.Create(s.Slice(o, 8)).ToVector512());
                    Vector512<double> a = Vector512.ConditionalSelect(blended, scale * Vector512.Shuffle(p, alphaOf), one);
                    sum = Vector512.MultiplyAddEstimate(Vector512.Create(weights[j]), a * p, sum);
                }
                sum.CopyTo(d[x..]);
            }
        }
        for (; x < d.Length; x += channels)
        {
            Span<double> q = d.Slice(x, channels);
            for (int j = 0, o = x; j < weights.Length; j++, o += stride)
            {
                ReadOnlySpan<float> p = s.Slice(o, channels);
                double a = Quantum.Scale * p[channels - 1];
                for (int c = 0; c < channels; c++)
                    q[c] = Math.FusedMultiplyAdd(weights[j], blend[c] ? a * p[c] : p[c], q[c]);
            }
        }
    }

    /// <summary>Horizontal sums of premultiplied pixels, divided by the resulting alpha.</summary>
    public static void ColumnsPremultiplied(ReadOnlySpan<double> s, Span<float> d, ReadOnlySpan<bool> blend, Contributions columns)
    {
        int channels = blend.Length, taps = columns.Taps;
        ReadOnlySpan<int> starts = columns.Starts, counts = columns.Counts;
        ReadOnlySpan<double> weights = columns.PreciseWeights;
        Span<double> sum = stackalloc double[8];
        for (int x = 0; x < starts.Length; x++)
        {
            ReadOnlySpan<double> w = weights.Slice(x * taps, counts[x]), p = s.Slice(starts[x] * channels, counts[x] * channels);
            if (channels == 4)
            {
                Vector256<double> v = Vector256<double>.Zero;
                for (; w.Length >= 1 && p.Length >= 4; w = w[1..], p = p[4..])
                    v = Vector256.MultiplyAddEstimate(Vector256.Create(w[0]), Vector256.Create(p), v);
                v.CopyTo(sum);
            }
            else
            {
                sum.Clear();
                for (; w.Length > 0; w = w[1..], p = p[channels..])
                    for (int c = 0; c < channels; c++) sum[c] = Math.FusedMultiplyAdd(w[0], p[c], sum[c]);
            }
            double alpha = Quantum.SafeReciprocal(Quantum.Scale * sum[channels - 1]);
            Span<float> q = d.Slice(x * channels, channels);
            for (int c = 0; c < q.Length; c++) q[c] = Quantum.FromDouble(blend[c] ? alpha * sum[c] : sum[c]);
        }
    }
}

/// <summary>Which source samples contribute to each output sample along one axis, and how much.</summary>
internal sealed class Contributions : IDisposable
{
    private readonly int[] _starts, _counts, _nearest;
    private readonly float[] _weights;
    private readonly double[] _precise;
    private readonly int _size;

    /// <summary>Weights reserved per output sample.</summary>
    public int Taps { get; }

    /// <summary>The support in source samples; above 0.5 the output has colours the input did not.</summary>
    public double Support { get; }

    public ReadOnlySpan<int> Starts => _starts.AsSpan(0, _size);
    public ReadOnlySpan<int> Counts => _counts.AsSpan(0, _size);
    /// <summary>The source sample that protected channels are copied from.</summary>
    public ReadOnlySpan<int> Nearest => _nearest.AsSpan(0, _size);
    public ReadOnlySpan<float> Weights => _weights.AsSpan(0, _size * Taps);
    public ReadOnlySpan<double> PreciseWeights => _precise.AsSpan(0, _size * Taps);
    public ReadOnlySpan<float> WeightsAt(int i) => _weights.AsSpan(i * Taps, _counts[i]);
    public ReadOnlySpan<double> PreciseWeightsAt(int i) => _precise.AsSpan(i * Taps, _counts[i]);

    public Contributions(ResizeFilter filter, int sourceSize, int size, double factor)
    {
        filter.SetMagnification(factor);
        double scale = Math.Max(1.0 / factor + Quantum.Epsilon, 1.0), support = scale * filter.Support;
        Support = support;
        // Support too small even for nearest neighbour: reduce to point sampling.
        if (support < 0.5) (support, scale) = (0.5, 1.0);
        Taps = support < sourceSize ? (int)Math.Min(2.0 * support + 3.0, sourceSize + 1.0) : sourceSize;
        (_size, _starts, _counts, _nearest, _weights, _precise) = Rent(size, Taps);
        scale = Quantum.SafeReciprocal(scale);
        for (int i = 0; i < size; i++)
        {
            double bisect = (i + 0.5) / factor + Quantum.Epsilon;
            int start = (int)Math.Max(bisect - support + 0.5, 0.0), stop = (int)Math.Min(bisect + support + 0.5, sourceSize);
            int n = Math.Max(stop - start, 0);
            Span<double> w = _precise.AsSpan(i * Taps, n);
            double density = 0;
            for (int j = 0; j < n; j++) density += w[j] = filter.Weight(scale * (start + j - bisect + 0.5));
            if (density != 0.0 && density != 1.0)
            {
                density = Quantum.SafeReciprocal(density);
                for (int j = 0; j < n; j++) w[j] *= density;
            }
            for (int j = 0; j < n; j++) _weights[i * Taps + j] = (float)w[j];
            _starts[i] = start;
            _counts[i] = n;
            _nearest[i] = Math.Clamp((int)(Math.Min(Math.Max(bisect, start), stop - 1.0) + 0.5), 0, sourceSize - 1);
        }
    }

    /// <summary>
    /// The area averaging of ScaleImage(): each output sample covers an equal share of the source, whole and partial
    /// samples alike. The original keeps running remainders, differently for the two axes; the rounding residue matters
    /// where alpha is zero, so both are followed to the letter.
    /// </summary>
    public Contributions(int sourceSize, int size, bool horizontal)
    {
        double ratio = (double)size / sourceSize;
        Support = 1.0;
        Taps = (int)Math.Min((long)Math.Ceiling(1.0 / ratio) + 3, sourceSize + 2L);
        (_size, _starts, _counts, _nearest, _weights, _precise) = Rent(size, Taps);
        _counts.AsSpan(0, size).Clear();
        _precise.AsSpan(0, size * Taps).Clear();
        if (horizontal) AccumulateColumns(sourceSize, ratio);
        else AccumulateRows(sourceSize, ratio);
        for (int i = 0; i < size * Taps; i++) _weights[i] = (float)_precise[i];
        _starts.AsSpan(0, size).CopyTo(_nearest);
    }

    private void AccumulateRows(int sourceSize, double ratio)
    {
        double scale = ratio;
        int row = -1;
        bool next = true;
        for (int i = 0; i < _size; i++)
        {
            double span = 1.0;
            while (scale < span)
            {
                if (next && row < sourceSize - 1) row++;
                Add(i, row, scale);
                span -= scale;
                scale = ratio;
                next = true;
            }
            if (next && row < sourceSize - 1) { row++; next = false; }
            Add(i, row, span);
            scale -= span;
            if (scale <= 0) { scale = ratio; next = true; }
        }
    }

    private void AccumulateColumns(int sourceSize, double ratio)
    {
        double span = 1.0;
        int t = 0;
        bool next = false;
        for (int x = 0; x < sourceSize; x++)
        {
            double scale = ratio;
            while (scale >= span)
            {
                if (next) t++;
                Add(t, x, span);
                scale -= span;
                span = 1.0;
                next = true;
            }
            if (scale > 0)
            {
                if (next) { next = false; t++; }
                Add(t, x, scale);
                span -= scale;
            }
        }
        if (span > 0 && !next) Add(t, sourceSize - 1, span);
    }

    private void Add(int output, int source, double weight)
    {
        if (output >= _size) return;
        if (_counts[output] == 0) _starts[output] = source;
        int j = source - _starts[output];
        if (j >= Taps) return;
        _counts[output] = j + 1;
        _precise[output * Taps + j] += weight;
    }

    private static (int, int[], int[], int[], float[], double[]) Rent(int size, int taps)
    {
        long total = (long)taps * size;
        if (total > Array.MaxLength) throw new MagickException("filter support is too large for this image");
        return (size, ArrayPool<int>.Shared.Rent(size), ArrayPool<int>.Shared.Rent(size), ArrayPool<int>.Shared.Rent(size),
            ArrayPool<float>.Shared.Rent((int)total), ArrayPool<double>.Shared.Rent((int)total));
    }

    public void Dispose()
    {
        ArrayPool<int>.Shared.Return(_starts);
        ArrayPool<int>.Shared.Return(_counts);
        ArrayPool<int>.Shared.Return(_nearest);
        ArrayPool<float>.Shared.Return(_weights);
        ArrayPool<double>.Shared.Return(_precise);
    }
}
