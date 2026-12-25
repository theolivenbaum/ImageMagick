namespace MagickSharp;

/// <summary>sRGB transfer functions, numerically identical to MagickCore's Chebyshev approximations.</summary>
public static class PixelGamma
{
    private static ReadOnlySpan<double> DecodeCoefficients =>
    [
        1.7917488588043277509, 0.82045614371976854984, 0.027694100686325412819, -0.00094244335181762134018,
        0.000064355540911469709545, -5.7224404636060757485e-06, 5.8767669437311184313e-07,
        -6.6139920053589721168e-08, 7.9323242696227458163e-09,
    ];

    private static ReadOnlySpan<double> DecodePowers =>
        [1.0, 2.6390158215457883983, 6.9644045063689921093, 1.8379173679952558018e+01, 4.8502930128332728543e+01];

    private static ReadOnlySpan<double> EncodeCoefficients =>
    [
        1.1758200232996901923, 0.16665763094889061230, -0.0083154894939042125035, 0.00075187976780420279038,
        -0.000083240178519391795367, 0.000010229209410070008679, -1.3400466409860246e-06,
        1.8333422241635376682e-07, -2.5878596761348859722e-08,
    ];

    private static ReadOnlySpan<double> EncodePowers =>
    [
        1.0, 1.3348398541700343678, 1.7817974362806785482, 2.3784142300054420538, 3.1748021039363991669,
        4.2378523774371812394, 5.6568542494923805819, 7.5509945014535482244, 1.0079368399158985525e1,
        1.3454342644059433809e1, 1.7959392772949968275e1, 2.3972913230026907883e1,
    ];

    /// <summary>sRGB to linear, in quantum units.</summary>
    public static double Decode(double pixel) => pixel <= 0.0404482362771076 * Quantum.Range
        ? pixel / 12.92
        : Quantum.Range * DecodeGamma((Quantum.Scale * pixel + 0.055) / 1.055);

    /// <summary>Linear to sRGB, in quantum units.</summary>
    public static double Encode(double pixel) => pixel <= 0.0031306684425005883 * Quantum.Range
        ? 12.92 * pixel
        : Quantum.Range * (1.055 * EncodeGamma(Quantum.Scale * pixel) - 0.055);

    private static double DecodeGamma(double x)
    {
        double m = FrExp(x, out int e);
        double p = Chebyshev(DecodeCoefficients, 4.0 * m - 3.0);
        (int q, int r) = FloorDiv(e - 1, 5);
        return x * Math.ScaleB(DecodePowers[r] * p, 7 * q);
    }

    private static double EncodeGamma(double x)
    {
        double m = FrExp(x, out int e);
        double p = Chebyshev(EncodeCoefficients, 4.0 * m - 3.0);
        (int q, int r) = FloorDiv(e - 1, 12);
        return Math.ScaleB(EncodePowers[r] * p, 5 * q);
    }

    private static double Chebyshev(ReadOnlySpan<double> c, double t)
    {
        double previous = 1.0, current = t, sum = c[0] + c[1] * t;
        for (int i = 2; i < c.Length; i++)
        {
            (previous, current) = (current, 2.0 * t * current - previous);
            sum += c[i] * current;
        }
        return sum;
    }

    private static (int Quotient, int Remainder) FloorDiv(int a, int b)
    {
        (int q, int r) = Math.DivRem(a, b);
        return r < 0 ? (q - 1, r + b) : (q, r);
    }

    private static double FrExp(double x, out int exponent)
    {
        if (x == 0 || !double.IsFinite(x)) { exponent = 0; return x; }
        exponent = Math.ILogB(x) + 1;
        return Math.ScaleB(x, -exponent);
    }
}
