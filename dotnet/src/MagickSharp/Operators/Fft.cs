using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>
/// Forward discrete Fourier transform of eight sequences at a time, one per vector lane, for any length: mixed radix 2, 3, 4,
/// 5 and small primes (self-sorting, Stockham), Bluestein's algorithm for other lengths. Real and imaginary parts are
/// separate. The inverse transform (unscaled) is the same with the two parts swapped, on input and output.
/// </summary>
internal sealed class Fft
{
    private const int LargestRadix = 13;

    private readonly int[] _radices = [];
    private readonly double[] _cos, _sin;

    // Bluestein: a convolution with a chirp, by transforms of a convenient length.
    private readonly Fft? _inner;
    private readonly double[] _chirpRe = [], _chirpIm = [], _filterRe = [], _filterIm = [];

    public Fft(int length)
    {
        Length = length;
        _cos = new double[length];
        _sin = new double[length];
        for (int i = 0; i < length; i++) (_sin[i], _cos[i]) = Math.SinCos(-2.0 * Math.PI * i / length);
        List<int> radices = [];
        int rest = length;
        foreach (int r in (ReadOnlySpan<int>)[4, 2, 3, 5, 7, 11, LargestRadix])
            for (; rest % r == 0; rest /= r) radices.Add(r);
        if (rest == 1)
        {
            _radices = [.. radices];
            return;
        }
        int m = 1;
        while (m < 2L * length - 1) m = checked(m * 2);
        _inner = new(m);
        _chirpRe = new double[length];
        _chirpIm = new double[length];
        V[] re = new V[m], im = new V[m], sr = new V[m], si = new V[m];
        for (int i = 0; i < length; i++)
        {
            (_chirpIm[i], _chirpRe[i]) = Math.SinCos(-Math.PI * ((long)i * i % (2L * length)) / length);
            re[i] = Vector512.Create(_chirpRe[i]);
            im[i] = Vector512.Create(-_chirpIm[i]);
            if (i > 0) (re[m - i], im[m - i]) = (re[i], im[i]);
        }
        _inner.Run(re, im, sr, si);
        _filterRe = Array.ConvertAll(re, v => v[0] / m);
        _filterIm = Array.ConvertAll(im, v => v[0] / m);
    }

    public int Length { get; }

    /// <summary>Vectors of scratch space needed for each of the two parts.</summary>
    public int Scratch => _inner is null ? Length : 2 * _inner.Length;

    /// <summary>Transforms in place.</summary>
    public void Run(Span<V> re, Span<V> im, Span<V> scratchRe, Span<V> scratchIm)
    {
        re = re[..Length];
        im = im[..Length];
        if (_inner is not null)
        {
            Bluestein(_inner, re, im, scratchRe, scratchIm);
            return;
        }
        Span<V> sr = re, si = im, dr = scratchRe[..Length], di = scratchIm[..Length];
        int n = Length, s = 1;
        foreach (int r in _radices)
        {
            int m = n / r;
            switch (r)
            {
                case 4 when s == 1: First4(sr, si, dr, di, m); break;
                case 4: Radix4(sr, si, dr, di, m, s); break;
                case 2: Radix2(sr, si, dr, di, m, s); break;
                case 3: Radix3(sr, si, dr, di, m, s); break;
                case 5: Radix5(sr, si, dr, di, m, s); break;
                default: RadixAny(r, sr, si, dr, di, m, s); break;
            }
            n = m;
            s *= r;
            Span<V> t = sr;
            sr = dr;
            dr = t;
            t = si;
            si = di;
            di = t;
        }
        if ((_radices.Length & 1) == 0) return;
        sr.CopyTo(re);
        si.CopyTo(im);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Fma(V a, V b, V c) => Vector512.FusedMultiplyAdd(a, b, c);

    /// <summary>Stores (re, im) * (c + i s).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(ref V dr, ref V di, V re, V im, V c, V s)
    {
        dr = Fma(re, c, -(im * s));
        di = Fma(re, s, im * c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Twiddle(int index, out V c, out V s)
    {
        c = Vector512.Create(_cos[index]);
        s = Vector512.Create(_sin[index]);
    }

    /// <summary>The first radix 4 pass, where every butterfly has its own factors.</summary>
    private void First4(ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m)
    {
        ReadOnlySpan<V> r0 = sr[..m], r1 = sr.Slice(m, m), r2 = sr.Slice(2 * m, m), r3 = sr.Slice(3 * m, m);
        ReadOnlySpan<V> i0 = si[..m], i1 = si.Slice(m, m), i2 = si.Slice(2 * m, m), i3 = si.Slice(3 * m, m);
        for (int p = 0; p < r0.Length; p++)
        {
            Span<V> a = dr.Slice(4 * p, 4), b = di.Slice(4 * p, 4);
            V tr0 = r0[p] + r2[p], ti0 = i0[p] + i2[p], tr1 = r0[p] - r2[p], ti1 = i0[p] - i2[p];
            V tr2 = r1[p] + r3[p], ti2 = i1[p] + i3[p], tr3 = i1[p] - i3[p], ti3 = r3[p] - r1[p];
            Twiddle(p, out V c1, out V s1);
            Twiddle(2 * p, out V c2, out V s2);
            Twiddle(3 * p, out V c3, out V s3);
            a[0] = tr0 + tr2;
            b[0] = ti0 + ti2;
            Put(ref a[1], ref b[1], tr1 + tr3, ti1 + ti3, c1, s1);
            Put(ref a[2], ref b[2], tr0 - tr2, ti0 - ti2, c2, s2);
            Put(ref a[3], ref b[3], tr1 - tr3, ti1 - ti3, c3, s3);
        }
    }

    private void Radix4(ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m, int s)
    {
        for (int p = 0; p < m; p++)
        {
            ReadOnlySpan<V> r0 = sr.Slice(s * p, s), r1 = sr.Slice(s * (p + m), s), r2 = sr.Slice(s * (p + 2 * m), s), r3 = sr.Slice(s * (p + 3 * m), s);
            ReadOnlySpan<V> i0 = si.Slice(s * p, s), i1 = si.Slice(s * (p + m), s), i2 = si.Slice(s * (p + 2 * m), s), i3 = si.Slice(s * (p + 3 * m), s);
            Span<V> a0 = dr.Slice(s * 4 * p, s), a1 = dr.Slice(s * (4 * p + 1), s), a2 = dr.Slice(s * (4 * p + 2), s), a3 = dr.Slice(s * (4 * p + 3), s);
            Span<V> b0 = di.Slice(s * 4 * p, s), b1 = di.Slice(s * (4 * p + 1), s), b2 = di.Slice(s * (4 * p + 2), s), b3 = di.Slice(s * (4 * p + 3), s);
            Twiddle(p * s, out V c1, out V s1);
            Twiddle(2 * p * s, out V c2, out V s2);
            Twiddle(3 * p * s, out V c3, out V s3);
            for (int q = 0; q < r0.Length; q++)
            {
                V tr0 = r0[q] + r2[q], ti0 = i0[q] + i2[q], tr1 = r0[q] - r2[q], ti1 = i0[q] - i2[q];
                V tr2 = r1[q] + r3[q], ti2 = i1[q] + i3[q], tr3 = i1[q] - i3[q], ti3 = r3[q] - r1[q];
                a0[q] = tr0 + tr2;
                b0[q] = ti0 + ti2;
                Put(ref a1[q], ref b1[q], tr1 + tr3, ti1 + ti3, c1, s1);
                Put(ref a2[q], ref b2[q], tr0 - tr2, ti0 - ti2, c2, s2);
                Put(ref a3[q], ref b3[q], tr1 - tr3, ti1 - ti3, c3, s3);
            }
        }
    }

    private void Radix2(ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m, int s)
    {
        for (int p = 0; p < m; p++)
        {
            ReadOnlySpan<V> r0 = sr.Slice(s * p, s), r1 = sr.Slice(s * (p + m), s), i0 = si.Slice(s * p, s), i1 = si.Slice(s * (p + m), s);
            Span<V> a0 = dr.Slice(s * 2 * p, s), a1 = dr.Slice(s * (2 * p + 1), s), b0 = di.Slice(s * 2 * p, s), b1 = di.Slice(s * (2 * p + 1), s);
            Twiddle(p * s, out V c1, out V s1);
            for (int q = 0; q < r0.Length; q++)
            {
                V xr = r0[q], xi = i0[q], yr = r1[q], yi = i1[q];
                a0[q] = xr + yr;
                b0[q] = xi + yi;
                Put(ref a1[q], ref b1[q], xr - yr, xi - yi, c1, s1);
            }
        }
    }

    private void Radix3(ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m, int s)
    {
        V half = Vector512.Create(-0.5), h = Vector512.Create(Math.Sqrt(3.0) / 2.0);
        for (int p = 0; p < m; p++)
        {
            ReadOnlySpan<V> r0 = sr.Slice(s * p, s), r1 = sr.Slice(s * (p + m), s), r2 = sr.Slice(s * (p + 2 * m), s);
            ReadOnlySpan<V> i0 = si.Slice(s * p, s), i1 = si.Slice(s * (p + m), s), i2 = si.Slice(s * (p + 2 * m), s);
            Span<V> a0 = dr.Slice(s * 3 * p, s), a1 = dr.Slice(s * (3 * p + 1), s), a2 = dr.Slice(s * (3 * p + 2), s);
            Span<V> b0 = di.Slice(s * 3 * p, s), b1 = di.Slice(s * (3 * p + 1), s), b2 = di.Slice(s * (3 * p + 2), s);
            Twiddle(p * s, out V c1, out V s1);
            Twiddle(2 * p * s, out V c2, out V s2);
            for (int q = 0; q < r0.Length; q++)
            {
                V xr = r0[q], xi = i0[q], tr = r1[q] + r2[q], ti = i1[q] + i2[q];
                V ur = (i1[q] - i2[q]) * h, ui = (r2[q] - r1[q]) * h, mr = Fma(tr, half, xr), mi = Fma(ti, half, xi);
                a0[q] = xr + tr;
                b0[q] = xi + ti;
                Put(ref a1[q], ref b1[q], mr + ur, mi + ui, c1, s1);
                Put(ref a2[q], ref b2[q], mr - ur, mi - ui, c2, s2);
            }
        }
    }

    private void Radix5(ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m, int s)
    {
        V k1 = Vector512.Create(Math.Cos(0.4 * Math.PI)), k2 = Vector512.Create(Math.Cos(0.8 * Math.PI));
        V l1 = Vector512.Create(Math.Sin(0.4 * Math.PI)), l2 = Vector512.Create(Math.Sin(0.8 * Math.PI));
        for (int p = 0; p < m; p++)
        {
            ReadOnlySpan<V> r0 = sr.Slice(s * p, s), r1 = sr.Slice(s * (p + m), s), r2 = sr.Slice(s * (p + 2 * m), s), r3 = sr.Slice(s * (p + 3 * m), s), r4 = sr.Slice(s * (p + 4 * m), s);
            ReadOnlySpan<V> i0 = si.Slice(s * p, s), i1 = si.Slice(s * (p + m), s), i2 = si.Slice(s * (p + 2 * m), s), i3 = si.Slice(s * (p + 3 * m), s), i4 = si.Slice(s * (p + 4 * m), s);
            Span<V> a0 = dr.Slice(s * 5 * p, s), a1 = dr.Slice(s * (5 * p + 1), s), a2 = dr.Slice(s * (5 * p + 2), s), a3 = dr.Slice(s * (5 * p + 3), s), a4 = dr.Slice(s * (5 * p + 4), s);
            Span<V> b0 = di.Slice(s * 5 * p, s), b1 = di.Slice(s * (5 * p + 1), s), b2 = di.Slice(s * (5 * p + 2), s), b3 = di.Slice(s * (5 * p + 3), s), b4 = di.Slice(s * (5 * p + 4), s);
            Twiddle(p * s, out V c1, out V s1);
            Twiddle(2 * p * s, out V c2, out V s2);
            Twiddle(3 * p * s, out V c3, out V s3);
            Twiddle(4 * p * s, out V c4, out V s4);
            for (int q = 0; q < r0.Length; q++)
            {
                V xr = r0[q], xi = i0[q];
                V tr1 = r1[q] + r4[q], ti1 = i1[q] + i4[q], tr2 = r2[q] + r3[q], ti2 = i2[q] + i3[q];
                V ur1 = i1[q] - i4[q], ui1 = r4[q] - r1[q], ur2 = i2[q] - i3[q], ui2 = r3[q] - r2[q];
                V pr1 = Fma(tr2, k2, Fma(tr1, k1, xr)), pi1 = Fma(ti2, k2, Fma(ti1, k1, xi));
                V pr2 = Fma(tr2, k1, Fma(tr1, k2, xr)), pi2 = Fma(ti2, k1, Fma(ti1, k2, xi));
                V qr1 = Fma(ur1, l1, ur2 * l2), qi1 = Fma(ui1, l1, ui2 * l2);
                V qr2 = Fma(ur1, l2, -(ur2 * l1)), qi2 = Fma(ui1, l2, -(ui2 * l1));
                a0[q] = xr + tr1 + tr2;
                b0[q] = xi + ti1 + ti2;
                Put(ref a1[q], ref b1[q], pr1 + qr1, pi1 + qi1, c1, s1);
                Put(ref a2[q], ref b2[q], pr2 + qr2, pi2 + qi2, c2, s2);
                Put(ref a3[q], ref b3[q], pr2 - qr2, pi2 - qi2, c3, s3);
                Put(ref a4[q], ref b4[q], pr1 - qr1, pi1 - qi1, c4, s4);
            }
        }
    }

    private void RadixAny(int r, ReadOnlySpan<V> sr, ReadOnlySpan<V> si, Span<V> dr, Span<V> di, int m, int s)
    {
        int step = Length / r;
        Span<V> xr = stackalloc V[LargestRadix], xi = stackalloc V[LargestRadix];
        xr = xr[..r];
        xi = xi[..r];
        for (int p = 0; p < m; p++)
        {
            for (int q = 0; q < s; q++)
            {
                for (int j = 0; j < xr.Length; j++)
                {
                    xr[j] = sr[q + s * (p + j * m)];
                    xi[j] = si[q + s * (p + j * m)];
                }
                for (int k = 0; k < r; k++)
                {
                    V re = xr[0], im = xi[0];
                    for (int j = 1; j < xr.Length; j++)
                    {
                        Twiddle(j * k % r * step, out V c, out V n);
                        re = Fma(xr[j], c, Fma(-xi[j], n, re));
                        im = Fma(xr[j], n, Fma(xi[j], c, im));
                    }
                    int o = q + s * (r * p + k);
                    Twiddle(p * k * s, out V wc, out V ws);
                    Put(ref dr[o], ref di[o], re, im, wc, ws);
                }
            }
        }
    }

    private void Bluestein(Fft inner, Span<V> re, Span<V> im, Span<V> scratchRe, Span<V> scratchIm)
    {
        int m = inner.Length;
        Span<V> ar = scratchRe[..m], ai = scratchIm[..m], tr = scratchRe.Slice(m, m), ti = scratchIm.Slice(m, m);
        for (int i = 0; i < re.Length; i++)
            Put(ref ar[i], ref ai[i], re[i], im[i], Vector512.Create(_chirpRe[i]), Vector512.Create(_chirpIm[i]));
        ar[re.Length..].Clear();
        ai[re.Length..].Clear();
        inner.Run(ar, ai, tr, ti);
        for (int i = 0; i < ar.Length; i++)
            Put(ref ar[i], ref ai[i], ar[i], ai[i], Vector512.Create(_filterRe[i]), Vector512.Create(_filterIm[i]));
        inner.Run(ai, ar, ti, tr);
        for (int i = 0; i < re.Length; i++)
            Put(ref re[i], ref im[i], ar[i], ai[i], Vector512.Create(_chirpRe[i]), Vector512.Create(_chirpIm[i]));
    }

    /// <summary>Exchanges rows and columns of an 8 by 8 block.</summary>
    public static void Transpose(Span<V> v)
    {
        v = v[..8];
        for (int i = 0; i < 8; i += 2)
        {
            V a = v[i], b = v[i + 1];
            v[i] = Vector512.ConditionalSelect(Vector512.Create(-1L, 0, -1, 0, -1, 0, -1, 0).AsDouble(), a, Vector512.Shuffle(b, Vector512.Create(0L, 0, 2, 2, 4, 4, 6, 6)));
            v[i + 1] = Vector512.ConditionalSelect(Vector512.Create(-1L, 0, -1, 0, -1, 0, -1, 0).AsDouble(), Vector512.Shuffle(a, Vector512.Create(1L, 1, 3, 3, 5, 5, 7, 7)), b);
        }
        for (int i = 0; i < 8; i += 4)
            for (int j = i; j < i + 2; j++)
            {
                V a = v[j], b = v[j + 2];
                v[j] = Vector512.ConditionalSelect(Vector512.Create(-1L, -1, 0, 0, -1, -1, 0, 0).AsDouble(), a, Vector512.Shuffle(b, Vector512.Create(0L, 1, 0, 1, 4, 5, 4, 5)));
                v[j + 2] = Vector512.ConditionalSelect(Vector512.Create(-1L, -1, 0, 0, -1, -1, 0, 0).AsDouble(), Vector512.Shuffle(a, Vector512.Create(2L, 3, 2, 3, 6, 7, 6, 7)), b);
            }
        for (int j = 0; j < 4; j++)
        {
            V a = v[j], b = v[j + 4];
            v[j] = Vector512.Create(a.GetLower(), b.GetLower());
            v[j + 4] = Vector512.Create(a.GetUpper(), b.GetUpper());
        }
    }
}

/// <summary>Two-dimensional transforms of real data, laid out as FFTW's r2c and c2r: width / 2 + 1 columns.</summary>
internal sealed class RealFft2D : IDisposable
{
    private const int Lanes = 8, Batch = 2 * Lanes;

    private readonly Fft _rows, _columns;
    private readonly double[] _re, _im;
    private readonly bool _parallel;

    public RealFft2D(int width, int height) : this(new Fft(width), height == width ? null : new Fft(height), true) { }

    /// <summary>With transforms made before, for rows and (null: the same) columns, on one thread if so asked.</summary>
    public RealFft2D(Fft rows, Fft? columns, bool parallel)
    {
        (_rows, _columns, _parallel) = (rows, columns ?? rows, parallel);
        (int width, int height) = (rows.Length, _columns.Length);
        (Width, Height, Center) = (width, height, width / 2 + 1);
        Stride = Center + Lanes - 1 & -Lanes;
        // Rows are handled in batches of 16.
        long length = (long)Stride * (height + Batch - 1 & -Batch);
        if (length > Array.MaxLength / 2) throw new MagickException($"image of {width}x{height} is too large for a Fourier transform");
        _re = ArrayPool<double>.Shared.Rent((int)length);
        _im = ArrayPool<double>.Shared.Rent((int)length);
    }

    public int Width { get; }
    public int Height { get; }
    public int Center { get; }

    /// <summary>s += p * conj(this), for spectra of the same size: the correlation of p with this.</summary>
    public void Correlate(RealFft2D p, RealFft2D s)
    {
        ReadOnlySpan<double> pr = p._re.AsSpan(0, Height * Stride), pi = p._im.AsSpan(0, Height * Stride);
        ReadOnlySpan<double> qr = _re.AsSpan(0, Height * Stride), qi = _im.AsSpan(0, Height * Stride);
        Span<double> sr = s._re.AsSpan(0, Height * Stride), si = s._im.AsSpan(0, Height * Stride);
        for (; sr.Length >= Lanes; pr = pr[Lanes..], pi = pi[Lanes..], qr = qr[Lanes..], qi = qi[Lanes..], sr = sr[Lanes..], si = si[Lanes..])
        {
            V a = Vector512.Create(pr), b = Vector512.Create(pi), c = Vector512.Create(qr), d = Vector512.Create(qi);
            (Vector512.Create<double>(sr) + a * c + b * d).CopyTo(sr);
            (Vector512.Create<double>(si) + b * c - a * d).CopyTo(si);
        }
    }

    public void Clear()
    {
        _re.AsSpan(0, Height * Stride).Clear();
        _im.AsSpan(0, Height * Stride).Clear();
    }

    /// <summary>Distance between rows of the spectrum.</summary>
    public int Stride { get; }

    /// <summary>One row of the spectrum.</summary>
    public Span<double> Real(int y) => _re.AsSpan(y * Stride, Center);
    public Span<double> Imaginary(int y) => _im.AsSpan(y * Stride, Center);

    public void Dispose()
    {
        ArrayPool<double>.Shared.Return(_re);
        ArrayPool<double>.Shared.Return(_im);
    }

    public delegate void RowAccess(int y, Span<double> row);

    private void Schedule(int count, long cost, Action<int, int> body)
    {
        if (_parallel) RowParallel.ForRange(count, cost, body);
        else body(0, count);
    }

    /// <summary>
    /// Transforms the rows that <paramref name="read"/> supplies into the spectrum. It gets cleared rows, and only the
    /// first <paramref name="used"/>; the others are zero.
    /// </summary>
    public void Forward(RowAccess read, int used = int.MaxValue)
    {
        int width = Width, height = Math.Min(Height, used), padded = width + Lanes - 1 & -Lanes, batches = (height + Batch - 1) / Batch;
        int filled = Math.Min(batches * Batch, Height) * Stride, all = Height * Stride;
        _re.AsSpan(filled, all - filled).Clear();
        _im.AsSpan(filled, all - filled).Clear();
        Schedule(batches, width * (long)Batch * 8, (from, to) =>
        {
            int scratch = _rows.Scratch;
            double[] input = ArrayPool<double>.Shared.Rent(padded * Batch);
            V[] work = ArrayPool<V>.Shared.Rent(2 * padded + 2 * scratch);
            try
            {
                Span<V> re = work.AsSpan(0, padded), im = work.AsSpan(padded, padded), block = stackalloc V[Lanes];
                for (int b = from; b < to; b++)
                {
                    input.AsSpan(0, padded * Batch).Clear();
                    int rows = Math.Min(Batch, height - b * Batch);
                    for (int l = 0; l < rows; l++) read(b * Batch + l, input.AsSpan(l * padded, width));
                    for (int part = 0; part < 2; part++)
                    {
                        Span<V> target = part == 0 ? re : im;
                        for (int x = 0; x < padded; x += Lanes)
                        {
                            for (int l = 0; l < Lanes; l++) block[l] = Vector512.Create(input.AsSpan((l + part * Lanes) * padded + x));
                            Fft.Transpose(block);
                            block.CopyTo(target[x..]);
                        }
                    }
                    _rows.Run(re, im, work.AsSpan(2 * padded, scratch), work.AsSpan(2 * padded + scratch, scratch));
                    // Two rows were transformed as one complex row: separate them.
                    for (int x = 0; x < Stride; x += Lanes)
                    {
                        for (int part = 0; part < 4; part++)
                        {
                            for (int l = 0; l < Lanes; l++)
                            {
                                int k = x + l;
                                if (k >= Center) { block[l] = V.Zero; continue; }
                                int o = k == 0 ? 0 : width - k;
                                block[l] = 0.5 * part switch { 0 => re[k] + re[o], 1 => im[k] - im[o], 2 => im[k] + im[o], _ => re[o] - re[k] };
                            }
                            Fft.Transpose(block);
                            double[] d = (part & 1) == 0 ? _re : _im;
                            for (int l = 0; l < Lanes; l++) block[l].CopyTo(d.AsSpan((b * Batch + l + (part >> 1) * Lanes) * Stride + x));
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<double>.Shared.Return(input);
                ArrayPool<V>.Shared.Return(work);
            }
        });
        Columns(inverse: false);
        // Real by symmetry. Rounding noise would make the phase of a negative value -pi or pi at random; FFTW has pi.
        foreach (int y in (ReadOnlySpan<int>)[0, Height / 2])
            if (y == 0 || 2 * y == Height)
            {
                _im[y * Stride] = 0.0;
                if ((width & 1) == 0) _im[y * Stride + width / 2] = 0.0;
            }
    }

    /// <summary>
    /// Transforms the spectrum, which is destroyed, back to rows, without scaling. The imaginary part of the first and, for an
    /// even width, last column has no effect after the vertical transform, as in FFTW.
    /// Only the first <paramref name="wanted"/> rows are written.
    /// </summary>
    public void Inverse(RowAccess write, int wanted = int.MaxValue)
    {
        Columns(inverse: true);
        int width = Width, height = Math.Min(Height, wanted), padded = width + Lanes - 1 & -Lanes;
        Schedule((height + Batch - 1) / Batch, width * (long)Batch * 8, (from, to) =>
        {
            int scratch = _rows.Scratch;
            double[] output = ArrayPool<double>.Shared.Rent(padded * Batch);
            V[] work = ArrayPool<V>.Shared.Rent(2 * padded + 2 * scratch);
            try
            {
                Span<V> re = work.AsSpan(0, padded), im = work.AsSpan(padded, padded), block = stackalloc V[Lanes];
                Span<V> parts = stackalloc V[4 * Lanes];
                for (int b = from; b < to; b++)
                {
                    int rows = Math.Min(Batch, height - b * Batch);
                    for (int x = 0; x < Stride; x += Lanes)
                    {
                        for (int part = 0; part < 4; part++)
                        {
                            double[] s = (part & 1) == 0 ? _re : _im;
                            for (int l = 0; l < Lanes; l++)
                            {
                                int row = l + (part >> 1) * Lanes;
                                block[l] = row < rows ? Vector512.Create(s.AsSpan((b * Batch + row) * Stride + x)) : V.Zero;
                            }
                            Fft.Transpose(block);
                            block.CopyTo(parts[(part * Lanes)..]);
                        }
                        for (int l = 0; l < Lanes && x + l < Center; l++)
                        {
                            int k = x + l;
                            V ar = parts[l], ai = parts[Lanes + l], br = parts[2 * Lanes + l], bi = parts[3 * Lanes + l];
                            if (k == 0 || 2 * k == width)
                            {
                                (re[k], im[k]) = (ar, br);
                                continue;
                            }
                            (re[k], im[k]) = (ar - bi, ai + br);
                            (re[width - k], im[width - k]) = (ar + bi, br - ai);
                        }
                    }
                    _rows.Run(im, re, work.AsSpan(2 * padded, scratch), work.AsSpan(2 * padded + scratch, scratch));
                    for (int part = 0; part < 2; part++)
                    {
                        ReadOnlySpan<V> source = part == 0 ? re : im;
                        for (int x = 0; x < padded; x += Lanes)
                        {
                            source.Slice(x, Lanes).CopyTo(block);
                            Fft.Transpose(block);
                            for (int l = 0; l < Lanes; l++) block[l].CopyTo(output.AsSpan((l + part * Lanes) * padded + x));
                        }
                    }
                    for (int l = 0; l < rows; l++) write(b * Batch + l, output.AsSpan(l * padded, width));
                }
            }
            finally
            {
                ArrayPool<double>.Shared.Return(output);
                ArrayPool<V>.Shared.Return(work);
            }
        });
    }

    private void Columns(bool inverse)
    {
        int height = Height, stride = Stride;
        Schedule(stride / Lanes, height * (long)Batch * 8, (from, to) =>
        {
            int scratch = _columns.Scratch;
            V[] work = ArrayPool<V>.Shared.Rent(2 * height + 2 * scratch);
            try
            {
                Span<V> re = work.AsSpan(0, height), im = work.AsSpan(height, height);
                Span<V> sr = work.AsSpan(2 * height, scratch), si = work.AsSpan(2 * height + scratch, scratch);
                for (int b = from; b < to; b++)
                {
                    for (int y = 0, o = b * Lanes; y < re.Length; y++, o += stride)
                    {
                        re[y] = Vector512.Create(_re.AsSpan(o));
                        im[y] = Vector512.Create(_im.AsSpan(o));
                    }
                    if (inverse) _columns.Run(im, re, si, sr);
                    else _columns.Run(re, im, sr, si);
                    for (int y = 0, o = b * Lanes; y < re.Length; y++, o += stride)
                    {
                        re[y].CopyTo(_re.AsSpan(o));
                        im[y].CopyTo(_im.AsSpan(o));
                    }
                }
            }
            finally { ArrayPool<V>.Shared.Return(work); }
        });
    }
}
