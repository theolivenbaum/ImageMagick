namespace MagickSharp.Operators.Fx;

/// <summary>Bessel functions and the error function, which .NET lacks. Accurate to about 1e-11, far below one quantum.</summary>
internal static class SpecialFunctions
{
    public static double J0(double x) => Bessel(0, Math.Abs(x));

    public static double J1(double x) => x < 0 ? -Bessel(1, -x) : Bessel(1, x);

    /// <summary>Power series for small arguments, Hankel's asymptotic expansion for large ones.</summary>
    private static double Bessel(int order, double x)
    {
        if (double.IsNaN(x)) return x;
        if (double.IsInfinity(x)) return 0.0;
        if (x < 13.0)
        {
            double q = -0.25 * x * x, term = order == 0 ? 1.0 : 0.5 * x, sum = term;
            for (int k = 1; k < 80; k++)
            {
                term *= q / (k * (double)(k + order));
                sum += term;
                if (Math.Abs(term) < 1e-17 * Math.Abs(sum)) break;
            }
            return sum;
        }
        double mu = 4.0 * order * order, p = 1.0, r = 0.0, a = 1.0;
        for (int k = 1; k < 30; k++)
        {
            double next = a * (mu - (2.0 * k - 1.0) * (2.0 * k - 1.0)) / (k * 8.0 * x);
            if (Math.Abs(next) >= Math.Abs(a) || Math.Abs(next) < 1e-18) break;
            a = next;
            // Signs run + (p), + (q), - (p), - (q).
            double signed = (k & 2) == 0 ? a : -a;
            if ((k & 1) == 0) p += signed;
            else r += signed;
        }
        double phase = x - (0.5 * order + 0.25) * Math.PI;
        return Math.Sqrt(2.0 / (Math.PI * x)) * (p * Math.Cos(phase) - r * Math.Sin(phase));
    }

    public static double Erf(double x)
    {
        if (double.IsNaN(x)) return x;
        double a = Math.Abs(x);
        if (a > 6.0) return Math.Sign(x);
        if (a < 2.5)
        {
            double term = x, sum = x;
            for (int k = 1; k < 100; k++)
            {
                term *= -x * x / k;
                double add = term / (2 * k + 1);
                sum += add;
                if (Math.Abs(add) < 1e-17 * Math.Abs(sum)) break;
            }
            return 2.0 / Math.Sqrt(Math.PI) * sum;
        }
        // Continued fraction of erfc.
        double f = a;
        for (int k = 60; k > 0; k--) f = a + 0.5 * k / f;
        return Math.Sign(x) * (1.0 - Math.Exp(-a * a) / (Math.Sqrt(Math.PI) * f));
    }
}
