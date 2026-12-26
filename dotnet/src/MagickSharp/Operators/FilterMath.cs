namespace MagickSharp.Operators;

/// <summary>Scalar maths that must round like the C library the original runs on.</summary>
internal static class FilterMath
{
    /// <summary>
    /// hypot() as computed by glibc: a square root with one correction step. double.Hypot can differ in the last bit, which
    /// decides ties when the result is rounded to a pixel offset.
    /// </summary>
    public static double Hypot(double x, double y)
    {
        (x, y) = (Math.Abs(x), Math.Abs(y));
        double a = Math.Max(x, y), b = Math.Min(x, y);
        if (!(a < 1e150) || b <= a * 1.1102230246251565e-16) return a + b;
        double h = Math.Sqrt(a * a + b * b), t1, t2;
        if (h <= 2.0 * b)
        {
            double delta = h - b;
            t1 = a * (2.0 * delta - a);
            t2 = (delta - 2.0 * (a - b)) * delta;
        }
        else
        {
            double delta = h - a;
            t1 = 2.0 * delta * (a - 2.0 * b);
            t2 = (4.0 * delta - b) * b + delta * delta;
        }
        return h - (t1 + t2) / (2.0 * h);
    }
}
