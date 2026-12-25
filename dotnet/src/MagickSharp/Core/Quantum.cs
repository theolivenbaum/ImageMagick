using System.Runtime.CompilerServices;

namespace MagickSharp;

/// <summary>
/// Quantum (sample) constants and scaling. The port matches ImageMagick's default Q16-HDRI build: every sample is a
/// <see cref="float"/> nominally in 0..65535, not clamped by default.
/// </summary>
public static class Quantum
{
    public const float Range = 65535f;
    public const double Scale = 1.0 / 65535.0;
    public const float Opaque = Range;
    public const float Transparent = 0f;
    public const double Epsilon = 1.0e-12;

    /// <summary>ScaleQuantumToChar for Q16-HDRI.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ToByte(float q)
    {
        if (!(q > 0f)) return 0;
        float s = q / 257f;
        return s >= 255f ? (byte)255 : (byte)(s + 0.5f);
    }

    /// <summary>ScaleQuantumToShort for Q16-HDRI.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ToUInt16(float q)
        => !(q > 0f) ? (ushort)0 : q >= 65535f ? (ushort)65535 : (ushort)(q + 0.5f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FromByte(byte b) => b * 257f;

    /// <summary>ClampPixel: clamp to [0, QuantumRange]; NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ClampPixel(double v) => !(v > 0.0) ? 0f : v >= Range ? Range : (float)v;

    /// <summary>ClampToQuantum for HDRI: no clamping, only NaN is mapped to 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FromDouble(double v) => double.IsNaN(v) ? 0f : (float)v;

    /// <summary>MagickSafeReciprocal: 1/x, saturating near zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SafeReciprocal(double x)
    {
        double sign = x < 0.0 ? -1.0 : 1.0;
        return sign * x >= Epsilon ? 1.0 / x : sign / Epsilon;
    }
}
