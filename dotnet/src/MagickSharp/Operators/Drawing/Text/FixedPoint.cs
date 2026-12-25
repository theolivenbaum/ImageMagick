namespace MagickSharp.Operators.Drawing;

/// <summary>FreeType's 16.16 and 26.6 arithmetic. All rounding is half away from zero, as in ftcalc.c.</summary>
internal static class FixedPoint
{
    /// <summary>FT_MulFix(): a * b / 65536.</summary>
    public static int Multiply(long a, long b)
    {
        long r = a * b;
        return (int)((r + 0x8000 + (r >> 63)) >> 16);
    }

    /// <summary>FT_DivFix(): a * 65536 / b.</summary>
    public static int Divide(long a, long b)
    {
        int sign = (a < 0) != (b < 0) ? -1 : 1;
        a = Math.Abs(a);
        b = Math.Abs(b);
        return sign * (int)Math.Min(b > 0 ? ((a << 16) + (b >> 1)) / b : int.MaxValue, int.MaxValue);
    }

    /// <summary>FT_MulDiv(): a * b / c.</summary>
    public static int MultiplyDivide(long a, long b, long c)
    {
        int sign = (a < 0) != (b < 0) != (c < 0) ? -1 : 1;
        (a, b, c) = (Math.Abs(a), Math.Abs(b), Math.Abs(c));
        return sign * (int)Math.Min(c > 0 ? (a * b + (c >> 1)) / c : int.MaxValue, int.MaxValue);
    }

    public static int Floor(int v) => v & -64;

    public static int Ceiling(int v) => (v + 63) & -64;

    public static int Round(int v) => (v + 32) & -64;
}
