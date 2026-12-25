using System.Runtime.Intrinsics;

namespace MagickSharp.Icc;

/// <summary>cmsToneCurve: a table of 16-bit samples, or one of the parametric functions of the ICC specification.</summary>
internal sealed class ToneCurve
{
    public const double Infinity = 1E22;
    private const double Tolerance = 0.0001;
    private const int ReverseEntries = 4096;

    private readonly ushort[]? _table;
    private readonly int _type;
    private readonly double[] _p = [];
    private readonly Segment[]? _segments;
    private float[]? _every;

    public ToneCurve(ushort[] table) => _table = table;

    /// <summary>Types 1 to 5 are those of the specification (counted from 1); a negative type is the inverse function.</summary>
    public ToneCurve(int type, double[] parameters) => (_type, _p) = (type, parameters);

    /// <summary>A part of a curve for inputs above one bound up to another: a function, or evenly spaced samples (type 0).</summary>
    public readonly record struct Segment(float From, float To, int Type, double[] Parameters, float[] Samples);

    public ToneCurve(Segment[] segments)
    {
        _segments = segments;
        // The first sample of a segment is where the one before ends.
        foreach (Segment s in segments) if (s.Type == 0) s.Samples[0] = (float)Evaluate(segments, s.From);
    }

    /// <summary>cmsReverseToneCurve()</summary>
    public ToneCurve Reverse()
    {
        if (_table is not { } t) return new(-_type, _p);
        ushort[] result = new ushort[ReverseEntries];
        bool ascending = t[0] <= t[^1];
        double a = 0, b = 0;
        for (int i = 0; i < result.Length; i++)
        {
            double y = i * 65535.0 / (ReverseEntries - 1);
            int j = Interval(t, y);
            if (j >= 0)
            {
                double x1 = t[j], x2 = t[j + 1], y1 = j * 65535.0 / (t.Length - 1), y2 = (j + 1) * 65535.0 / (t.Length - 1);
                if (x1 == x2)
                {
                    result[i] = IccFixed.Saturate(ascending ? y2 : y1);
                    continue;
                }
                a = (y2 - y1) / (x2 - x1);
                b = y2 - a * x2;
            }
            result[i] = IccFixed.Saturate(a * y + b);
        }
        return new(result);
    }

    /// <summary>GetInterval(): the segment that contains the value, the last one of a rising curve, or -1.</summary>
    private static int Interval(ushort[] t, double value)
    {
        if (t.Length < 2) return -1;
        if (t[0] < t[^1])
        {
            for (int i = t.Length - 2; i >= 0; i--) if (Contains(t[i], t[i + 1], value)) return i;
        }
        else
        {
            for (int i = 0; i < t.Length - 1; i++) if (Contains(t[i], t[i + 1], value)) return i;
        }
        return -1;

        static bool Contains(int a, int b, double v) => a <= b ? v >= a && v <= b : v >= b && v <= a;
    }

    /// <summary>LinLerp1D()</summary>
    private int Interpolate(int v)
    {
        ushort[] t = _table!;
        if (v == 0xffff || t.Length == 1) return t[^1];
        int x = IccFixed.ToFixedDomain((t.Length - 1) * v), cell = x >> 16, rest = x & 0xffff;
        int y0 = t[cell], y1 = t[cell + 1];
        return (ushort)((((y1 - y0) * rest + 0x8000) >> 16) + y0);
    }

    /// <summary>Tabulates the curve for all 16-bit inputs, when it is going to be used that often.</summary>
    public void Expand()
    {
        if (_table is null || _every is not null) return;
        float[] every = new float[65536];
        for (int i = 0; i < every.Length; i++) every[i] = (float)(Interpolate(i) / 65535.0);
        _every = every;
    }

    /// <summary>cmsEvalToneCurveFloat() for samples of a multiple of 16; tables see the input rounded to 16 bits.</summary>
    public void Run(ReadOnlySpan<float> s, Span<float> d, Span<int> scratch)
    {
        if (_segments is { } segments)
        {
            for (int i = 0; i < d.Length && i < s.Length; i++) d[i] = (float)Evaluate(segments, s[i]);
            return;
        }
        if (_table is null)
        {
            if (_type == 1 && _p[0] == 1.0) s.CopyTo(d);
            else for (int i = 0; i < d.Length && i < s.Length; i++) d[i] = (float)Math.Clamp(Evaluate(_type, _p, s[i]), -Infinity, Infinity);
            return;
        }
        IccFixed.ToWords(s, scratch);
        if (_every is { } every)
        {
            for (int i = 0; i < d.Length && i < scratch.Length; i++) d[i] = every[scratch[i] & 0xffff];
        }
        else for (int i = 0; i < d.Length && i < scratch.Length; i++) d[i] = (float)(Interpolate(scratch[i] & 0xffff) / 65535.0);
    }

    /// <summary>EvalSegmentedFn()</summary>
    private static double Evaluate(Segment[] segments, double r)
    {
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            Segment s = segments[i];
            if (!(r > s.From && r <= s.To)) continue;
            double v = s.Type == 0 ? Interpolate(s.Samples, (float)(r - s.From) / (s.To - s.From)) : Evaluate(s.Type, s.Parameters, r);
            return double.IsInfinity(v) ? Math.CopySign(Infinity, v) : v;
        }
        return -Infinity;
    }

    /// <summary>LinLerp1Dfloat()</summary>
    private static float Interpolate(float[] t, float v)
    {
        v = FloatClutStage.Clamp(v);
        if (v == 1f || t.Length == 1) return t[^1];
        v *= t.Length - 1;
        int cell = (int)MathF.Floor(v);
        float low = t[cell], high = t[(int)MathF.Ceiling(v)];
        return low + (high - low) * (v - cell);
    }

    /// <summary>DefaultEvalParametricFn()</summary>
    private static double Evaluate(int type, double[] p, double r)
    {
        double g = p[0], a = p.Length > 1 ? p[1] : 1, b = p.Length > 2 ? p[2] : 0, e, limit;
        bool degenerate = Math.Abs(g) < Tolerance || Math.Abs(a) < Tolerance;
        switch (type)
        {
            case 1:
                return r < 0 ? Math.Abs(g - 1.0) < Tolerance ? r : 0 : Math.Pow(r, g);
            case -1:
                if (r < 0) return Math.Abs(g - 1.0) < Tolerance ? r : 0;
                return Math.Abs(g) < Tolerance ? Infinity : Math.Pow(r, 1 / g);
            case 2:
                if (Math.Abs(a) < Tolerance || r < -b / a) return 0;
                e = a * r + b;
                return e > 0 ? Math.Pow(e, g) : 0;
            case -2:
                return degenerate || r < 0 ? 0 : Math.Max((Math.Pow(r, 1.0 / g) - b) / a, 0);
            case 3:
                if (Math.Abs(a) < Tolerance) return 0;
                if (r < Math.Max(-b / a, 0)) return p[3];
                e = a * r + b;
                return e > 0 ? Math.Pow(e, g) + p[3] : 0;
            case -3:
                if (degenerate) return 0;
                if (r < p[3]) return -b / a;
                e = r - p[3];
                return e > 0 ? (Math.Pow(e, 1 / g) - b) / a : 0;
            case 4:
                if (r < p[4]) return r * p[3];
                e = a * r + b;
                return e > 0 ? Math.Pow(e, g) : 0;
            case -4:
                e = a * p[4] + b;
                limit = e < 0 ? 0 : Math.Pow(e, g);
                if (r >= limit) return degenerate ? 0 : (Math.Pow(r, 1.0 / g) - b) / a;
                return Math.Abs(p[3]) < Tolerance ? 0 : r / p[3];
            case 5:
                if (r < p[4]) return r * p[3] + p[6];
                e = a * r + b;
                return e > 0 ? Math.Pow(e, g) + p[5] : p[5];
            case -5:
                if (r >= p[3] * p[4] + p[6])
                {
                    e = r - p[5];
                    return e < 0 || degenerate ? 0 : (Math.Pow(e, 1.0 / g) - b) / a;
                }
                return Math.Abs(p[3]) < Tolerance ? 0 : (r - p[6]) / p[3];
            case 6:
                e = a * r + b;
                return e < 0 ? p[3] : Math.Pow(e, g) + p[3];
            case 7:
                e = b * Math.Pow(r, g) + p[3];
                return e <= 0 ? p[4] : a * Math.Log10(e) + p[4];
            case 8:
                return g * Math.Pow(a, b * r + p[3]) + p[4];
            default: return 0;
        }
    }
}
