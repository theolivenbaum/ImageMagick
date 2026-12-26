using System.Runtime.CompilerServices;

namespace MagickSharp.Operators.Fx;

/// <summary>The functions and operators that depend on their arguments only.</summary>
internal static class FxArithmetic
{
    /// <summary>
    /// Whether <see cref="Evaluate"/> handles the element. The rest needs the image, the random generator or user symbols.
    /// </summary>
    public static bool IsPure(FxOp op) => op is >= FxOp.Add and < FxOp.Null
        or >= FxOp.Abs and < FxOp.Do and not (FxOp.Channel or FxOp.Debug or FxOp.MagickTime or FxOp.Rand);

    public static double Evaluate(FxOp op, double a, double b)
    {
        switch (op)
        {
            case FxOp.Add: return a + b;
            case FxOp.Subtract: return a - b;
            case FxOp.Multiply: return a * b;
            case FxOp.Divide: return Divide(a, b);
            case FxOp.Modulus:
            {
                double m = Math.Abs(Math.Floor(b + 0.5));
                return m < Quantum.Epsilon ? throw DivideByZero() : a % m;
            }
            case FxOp.UnaryMinus: return -a;
            case FxOp.ShiftLeft: return (double)(ToSize(a) << Shift(b));
            case FxOp.ShiftRight: return (double)(ToSize(a) >> Shift(b));
            case FxOp.Eq: return Math.Abs(a - b) < Quantum.Epsilon ? 1.0 : 0.0;
            case FxOp.NotEq: return Math.Abs(a - b) >= Quantum.Epsilon ? 1.0 : 0.0;
            case FxOp.LessEq: return a <= b ? 1.0 : 0.0;
            case FxOp.GreaterEq: return a >= b ? 1.0 : 0.0;
            case FxOp.Less: return a < b ? 1.0 : 0.0;
            case FxOp.Greater: return a > b ? 1.0 : 0.0;
            case FxOp.LogicalAnd: return a <= 0 ? 0.0 : b > 0 ? 1.0 : 0.0;
            case FxOp.LogicalOr: return a > 0 || b > 0 ? 1.0 : 0.0;
            case FxOp.LogicalNot: return a == 0 ? 1.0 : 0.0;
            case FxOp.BitAnd: return (double)(ToSize(a) & ToSize(b));
            case FxOp.BitOr: return (double)(ToSize(a) | ToSize(b));
            case FxOp.BitNot: return (double)~ToSize(a);
            case FxOp.Pow or FxOp.Power: return Math.Pow(a, b);
            case FxOp.Abs: return Math.Abs(a);
            case FxOp.Acosh: return Math.Acosh(a);
            case FxOp.Acos: return Math.Acos(a);
            case FxOp.Airy:
            {
                if (a == 0) return 1.0;
                double gamma = 2.0 * SpecialFunctions.J1(Math.PI * a) / (Math.PI * a);
                return gamma * gamma;
            }
            case FxOp.Alt: return ((long)a & 1) != 0 ? -1.0 : 1.0;
            case FxOp.Asinh: return Math.Asinh(a);
            case FxOp.Asin: return Math.Asin(a);
            case FxOp.Atanh: return Math.Atanh(a);
            case FxOp.Atan2: return Math.Atan2(a, b);
            case FxOp.Atan: return Math.Atan(a);
            case FxOp.Ceil: return Math.Ceiling(a);
            case FxOp.Clamp: return a < 0 ? 0.0 : a > 1.0 ? 1.0 : a;
            case FxOp.Cosh: return Math.Cosh(a);
            case FxOp.Cos: return Math.Cos(a);
            case FxOp.Drc: return a / (b * (a - 1.0) + 1.0);
            case FxOp.Erf: return SpecialFunctions.Erf(a);
            case FxOp.Exp: return Math.Exp(a);
            case FxOp.Floor or FxOp.Int: return Math.Floor(a);
            case FxOp.Gauss: return Math.Exp(-a * a / 2.0) / Math.Sqrt(2.0 * Math.PI);
            case FxOp.Gcd: return double.IsNaN(a) ? a : Gcd(Math.Abs(a), Math.Abs(b));
            case FxOp.Hypot: return double.Hypot(a, b);
            case FxOp.IsNan: return double.IsNaN(a) ? 1.0 : 0.0;
            case FxOp.J0: return SpecialFunctions.J0(a);
            case FxOp.J1: return SpecialFunctions.J1(a);
            case FxOp.Jinc: return a == 0 ? 1.0 : 2.0 * SpecialFunctions.J1(Math.PI * a) / (Math.PI * a);
            case FxOp.Ln: return Math.Log(a);
            case FxOp.Log2: return Math.Log2(a);
            case FxOp.Log: return Math.Log10(a);
            case FxOp.Max: return a > b ? a : b;
            case FxOp.Min: return a < b ? a : b;
            case FxOp.Mod: return Math.Abs(b) < Quantum.Epsilon ? 0.0 : a - Math.Floor(a / b) * b;
            case FxOp.Not: return a < Quantum.Epsilon ? 1.0 : 0.0;
            case FxOp.Round: return Math.Floor(a + 0.5);
            case FxOp.Sign: return a < 0 ? -1.0 : 1.0;
            case FxOp.Sinc: return Math.Abs(a) < Quantum.Epsilon ? 1.0 : Math.Sin(Math.PI * a) / (Math.PI * a);
            case FxOp.Sinh: return Math.Sinh(a);
            case FxOp.Sin: return Math.Sin(a);
            case FxOp.Sqrt: return Math.Sqrt(a);
            case FxOp.Squish: return 1.0 / (1.0 + Math.Exp(-a));
            case FxOp.Tanh: return Math.Tanh(a);
            case FxOp.Tan: return Math.Tan(a);
            case FxOp.Trunc: return a >= 0 ? Math.Floor(a) : Math.Ceiling(a);
            default: return a;
        }
    }

    public static MagickException DivideByZero() => new("fx: divide by zero");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Divide(double a, double b) => Math.Abs(b) < Quantum.Epsilon ? throw DivideByZero() : a / b;

    /// <summary>CastDoubleToSizeT(), rounding to nearest.</summary>
    private static ulong ToSize(double v)
    {
        v += 0.5;
        return !(v > 0.0) ? 0 : v >= 18446744073709551616.0 ? ulong.MaxValue : (ulong)v;
    }

    private static int Shift(double v)
        => v < -0.5 || ToSize(v) >= 64 ? throw new MagickException($"fx: undefined shift {v}") : (int)ToSize(v);

    private static double Gcd(double x, double y)
    {
        for (int depth = 0; ; depth++)
        {
            if (x < y) (x, y) = (y, x);
            else if (Math.Abs(y) < 0.001 || depth >= 200) return x;
            else (x, y) = (y, x - y * Math.Floor(x / y));
        }
    }

    /// <summary>One component of ConvertRGBToHSL(), from components in 0..1.</summary>
    public static double Hsl(int channel, double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), c = max - min, lightness = (max + min) / 2.0;
        if (channel == FxChannel.Lightness) return lightness;
        if (c <= 0.0) return 0.0;
        if (channel == FxChannel.Saturation)
            return c * Quantum.SafeReciprocal(lightness <= 0.5 ? 2.0 * lightness : 2.0 - 2.0 * lightness);
        double hue;
        if (Math.Abs(max - r) < Quantum.Epsilon) hue = (g - b) / c + (g < b ? 6.0 : 0.0);
        else if (Math.Abs(max - g) < Quantum.Epsilon) hue = 2.0 + (b - r) / c;
        else hue = 4.0 + (r - g) / c;
        return hue * (60.0 / 360.0);
    }
}
