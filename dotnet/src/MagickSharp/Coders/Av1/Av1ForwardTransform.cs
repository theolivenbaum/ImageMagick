using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Forward transforms in floating point, orthonormal, for all bit depths. The coefficients lie as the bitstream numbers them:
/// columns of up to 32 one after the other. Holds working memory: one per thread.
/// </summary>
internal sealed class Av1ForwardTransform
{
    private const float HalfRoot = 0.70710678f;

    private readonly Vector256<float>[] _line = new Vector256<float>[128];
    /// <summary>What the columns gave, by kind of transform, and for which kinds that is still valid.</summary>
    private readonly float[][] _middles = [new float[64 * 64], new float[64 * 64], new float[64 * 64]];
    private int _valid;

    /// <summary>To be called when the differences change: columns that are transformed already are not done again.</summary>
    internal void Reset() => _valid = 0;

    /// <summary>1 / (2 cos((2 i + 1) pi / 2 n)), at n / 2 + i.</summary>
    private static readonly float[] s_secants = BuildSecants();

    /// <summary>Sine transforms as matrices [frequency * n + sample] for 4, 8 and 16.</summary>
    private static readonly float[][] s_sines = [BuildSines(4), BuildSines(8), BuildSines(16)];

    private static float[] BuildSecants()
    {
        var s = new float[64];
        for (int n = 2; n <= 64; n *= 2)
            for (int i = 0; i < n / 2; i++) s[n / 2 + i] = (float)(0.5 / Math.Cos((2 * i + 1) * Math.PI / (2 * n)));
        return s;
    }

    private static float[] BuildSines(int n)
    {
        var s = new float[n * n];
        for (int k = 0; k < n; k++)
            for (int i = 0; i < n; i++)
                s[k * n + i] = (float)(n == 4 ? 2.0 / 3 * Math.Sin((i + 1) * (2 * k + 1) * Math.PI / 9)
                    : Math.Sqrt(2.0 / n) * Math.Sin((2 * i + 1) * (2 * k + 1) * Math.PI / (4 * n)));
        return s;
    }

    /// <summary>
    /// Transforms w x h differences (rows <paramref name="stride"/> apart). 0 DCT, 1 ADST, 3 identity in either direction. Of
    /// 64 frequencies only the lower 32 are given.
    /// </summary>
    internal void Run(ReadOnlySpan<short> s, int stride, int w, int h, int horizontal, int vertical, Span<float> d)
    {
        int keptW = Math.Min(w, 32), keptH = Math.Min(h, 32);
        Span<Vector256<float>> v = _line.AsSpan(0, 64);
        int slot = vertical == 3 ? 2 : vertical;
        Span<float> middle = _middles[slot];
        bool valid = (_valid >> slot & 1) != 0;
        _valid |= 1 << slot;
        for (int x = 0; x < w && !valid; x += 8)
        {
            for (int y = 0; y < h; y++)
                v[y] = Vector256.ConvertToSingle(w == 4 ? Vector256.WidenLower(Vector64.Create(s[(y * stride)..]).ToVector128().ToVector256())
                    : Widen(Vector128.Create(s[(y * stride + x)..])));
            Line(v, h, vertical);
            for (int y = 0; y < keptH; y += 8) Turn(v.Slice(y, 8), middle[(x * 64 + y)..]);
        }
        for (int y = 0; y < keptH; y += 8)
        {
            for (int x = 0; x < w; x++) v[x] = Vector256.Create<float>(middle[(x * 64 + y)..]);
            Line(v, w, horizontal);
            if (keptH == 4)
                for (int x = 0; x < keptW; x++) v[x].GetLower().CopyTo(d[(x * 4)..]);
            else
                for (int x = 0; x < keptW; x++) v[x].CopyTo(d[(x * keptH + y)..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(Vector128<short> v)
        => Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));

    /// <summary>Stores 8 x 8 values turned: lane i of vector k goes to row i, column k; rows are 64 apart.</summary>
    private static void Turn(Span<Vector256<float>> v, Span<float> d)
    {
        v = v[..8];
        d = d[..(7 * 64 + 8)];
        Vector256<float> a0 = Low(v[0], v[1]), a1 = High(v[0], v[1]), a2 = Low(v[2], v[3]), a3 = High(v[2], v[3]);
        Vector256<float> a4 = Low(v[4], v[5]), a5 = High(v[4], v[5]), a6 = Low(v[6], v[7]), a7 = High(v[6], v[7]);
        Vector256<float> b0 = Low2(a0, a2), b1 = High2(a0, a2), b2 = Low2(a1, a3), b3 = High2(a1, a3);
        Vector256<float> b4 = Low2(a4, a6), b5 = High2(a4, a6), b6 = Low2(a5, a7), b7 = High2(a5, a7);
        Vector256.Create(b0.GetLower(), b4.GetLower()).CopyTo(d);
        Vector256.Create(b1.GetLower(), b5.GetLower()).CopyTo(d[64..]);
        Vector256.Create(b2.GetLower(), b6.GetLower()).CopyTo(d[128..]);
        Vector256.Create(b3.GetLower(), b7.GetLower()).CopyTo(d[192..]);
        Vector256.Create(b0.GetUpper(), b4.GetUpper()).CopyTo(d[256..]);
        Vector256.Create(b1.GetUpper(), b5.GetUpper()).CopyTo(d[320..]);
        Vector256.Create(b2.GetUpper(), b6.GetUpper()).CopyTo(d[384..]);
        Vector256.Create(b3.GetUpper(), b7.GetUpper()).CopyTo(d[448..]);

        static Vector256<float> Low(Vector256<float> a, Vector256<float> b) => Avx.IsSupported ? Avx.UnpackLow(a, b)
            : Vector256.Create(a[0], b[0], a[1], b[1], a[4], b[4], a[5], b[5]);
        static Vector256<float> High(Vector256<float> a, Vector256<float> b) => Avx.IsSupported ? Avx.UnpackHigh(a, b)
            : Vector256.Create(a[2], b[2], a[3], b[3], a[6], b[6], a[7], b[7]);
        static Vector256<float> Low2(Vector256<float> a, Vector256<float> b) => Avx.IsSupported ? Avx.UnpackLow(a.AsDouble(), b.AsDouble()).AsSingle()
            : Vector256.Create(a[0], a[1], b[0], b[1], a[4], a[5], b[4], b[5]);
        static Vector256<float> High2(Vector256<float> a, Vector256<float> b) => Avx.IsSupported ? Avx.UnpackHigh(a.AsDouble(), b.AsDouble()).AsSingle()
            : Vector256.Create(a[2], a[3], b[2], b[3], a[6], a[7], b[6], b[7]);
    }

    private void Line(Span<Vector256<float>> v, int n, int kind)
    {
        if (kind == 3) return;
        if (kind == 1)
        {
            ReadOnlySpan<float> m = s_sines[n >> 3];
            Span<Vector256<float>> o = _line.AsSpan(64, n);
            v = v[..n];
            for (int k = 0; k < o.Length; k++)
            {
                ReadOnlySpan<float> row = m.Slice(k * n, n);
                Vector256<float> sum = v[0] * row[0];
                for (int i = 1; i < v.Length && i < row.Length; i++) sum = Vector256.MultiplyAddEstimate(v[i], Vector256.Create(row[i]), sum);
                o[k] = sum;
            }
            o.CopyTo(v);
            return;
        }
        Cosines(v, n);
        Vector256<float> scale = Vector256.Create(n switch { 4 => HalfRoot, 8 => 0.5f, 16 => 0.35355339f, 32 => 0.25f, _ => 0.17677670f });
        v[0] *= scale * HalfRoot;
        int kept = Math.Min(n, 32);
        for (int k = 1; k < kept; k++) v[k] *= scale;
    }

    /// <summary>sum x[i] cos((2 i + 1) k pi / 2 n), by halving: Lee's algorithm.</summary>
    private void Cosines(Span<Vector256<float>> v, int n)
    {
        if (n == 4)
        {
            v = v[..4];
            Vector256<float> a = v[0] + v[3], b = v[1] + v[2], c = v[0] - v[3], d = v[1] - v[2];
            v[0] = a + b;
            v[2] = (a - b) * HalfRoot;
            v[1] = c * 0.92387953f + d * 0.38268343f;
            v[3] = c * 0.38268343f - d * 0.92387953f;
            return;
        }
        if (n == 8)
        {
            Cosines8(v);
            return;
        }
        int half = n / 2;
        ReadOnlySpan<float> secants = s_secants.AsSpan(half, half);
        Vector256<float>[] work = _work[n == 64 ? 0 : n == 32 ? 1 : 2];
        Span<Vector256<float>> even = work.AsSpan(0, half), odd = work.AsSpan(half, half);
        for (int i = 0; i < even.Length; i++)
        {
            Vector256<float> a = v[i], b = v[n - 1 - i];
            even[i] = a + b;
            odd[i] = (a - b) * secants[i];
        }
        Cosines(even, half);
        Cosines(odd, half);
        for (int i = 0; i < half - 1; i++)
        {
            v[2 * i] = even[i];
            v[2 * i + 1] = odd[i] + odd[i + 1];
        }
        v[n - 2] = even[half - 1];
        v[n - 1] = odd[half - 1];
    }

    private readonly Vector256<float>[][] _work = [new Vector256<float>[64], new Vector256<float>[32], new Vector256<float>[16]];

    private static void Cosines8(Span<Vector256<float>> v)
    {
        v = v[..8];
        Vector256<float> a0 = v[0] + v[7], a1 = v[1] + v[6], a2 = v[2] + v[5], a3 = v[3] + v[4];
        Vector256<float> b0 = (v[0] - v[7]) * 0.50979558f, b1 = (v[1] - v[6]) * 0.60134489f, b2 = (v[2] - v[5]) * 0.89997622f,
            b3 = (v[3] - v[4]) * 2.56291545f;
        Vector256<float> c0 = a0 + a3, c1 = a1 + a2, c2 = a0 - a3, c3 = a1 - a2;
        v[0] = c0 + c1;
        v[4] = (c0 - c1) * HalfRoot;
        v[2] = c2 * 0.92387953f + c3 * 0.38268343f;
        v[6] = c2 * 0.38268343f - c3 * 0.92387953f;
        c0 = b0 + b3;
        c1 = b1 + b2;
        c2 = b0 - b3;
        c3 = b1 - b2;
        Vector256<float> o0 = c0 + c1, o2 = (c0 - c1) * HalfRoot, o1 = c2 * 0.92387953f + c3 * 0.38268343f, o3 = c2 * 0.38268343f - c3 * 0.92387953f;
        v[1] = o0 + o1;
        v[3] = o1 + o2;
        v[5] = o2 + o3;
        v[7] = o3;
    }

    /// <summary>The lossless transform of 4x4 differences, in the units of the bitstream.</summary>
    internal static void WalshHadamard(ReadOnlySpan<short> s, int stride, Span<int> d)
    {
        Span<int> t = stackalloc int[16];
        for (int x = 0; x < 4; x++)
        {
            (int a, int b, int c, int e) = Four(s[x], s[stride + x], s[2 * stride + x], s[3 * stride + x]);
            (t[4 * x], t[4 * x + 1], t[4 * x + 2], t[4 * x + 3]) = (a, b, c, e);
        }
        for (int y = 0; y < 4; y++) (d[y], d[4 + y], d[8 + y], d[12 + y]) = Four(t[y], t[4 + y], t[8 + y], t[12 + y]);

        static (int, int, int, int) Four(int a, int b, int c, int d)
        {
            a += b;
            d -= c;
            int e = (a - d) >> 1;
            b = e - b;
            c = e - c;
            return (a - c, c, d + b, b);
        }
    }
}
