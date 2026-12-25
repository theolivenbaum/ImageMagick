// Ported from OpenJPEG 2.5.0 (mct.c, tcd.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Component transforms and level shift over runs of samples.</summary>
internal static class SampleMath
{
    /// <summary>Undoes the reversible component transform: Y, U, V to R, G, B.</summary>
    public static void InverseReversible(Span<int> a, Span<int> b, Span<int> c)
    {
        for (; a.Length >= 8; a = a[8..], b = b[8..], c = c[8..])
        {
            Vector256<int> y = Vector256.Create<int>(a), u = Vector256.Create<int>(b), v = Vector256.Create<int>(c);
            Vector256<int> g = y - (u + v >> 2);
            (v + g).CopyTo(a);
            g.CopyTo(b);
            (u + g).CopyTo(c);
        }
        for (int i = 0; i < a.Length; i++)
        {
            int u = b[i], v = c[i], g = a[i] - (u + v >> 2);
            (a[i], b[i], c[i]) = (v + g, g, u + g);
        }
    }

    /// <summary>Undoes the irreversible component transform: Y, Cb, Cr to R, G, B.</summary>
    public static void InverseIrreversible(Span<float> a, Span<float> b, Span<float> c)
    {
        for (; a.Length >= 8; a = a[8..], b = b[8..], c = c[8..])
        {
            Vector256<float> y = Vector256.Create<float>(a), u = Vector256.Create<float>(b), v = Vector256.Create<float>(c);
            (y + v * Vector256.Create(1.402f)).CopyTo(a);
            (y - u * Vector256.Create(0.34413f) - v * Vector256.Create(0.71414f)).CopyTo(b);
            (y + u * Vector256.Create(1.772f)).CopyTo(c);
        }
        for (int i = 0; i < a.Length; i++)
        {
            float y = a[i], u = b[i], v = c[i];
            a[i] = y + v * 1.402f;
            b[i] = y - u * 0.34413f - v * 0.71414f;
            c[i] = y + u * 1.772f;
        }
    }

    /// <summary>Adds the level shift and clamps.</summary>
    public static void Shift(Span<int> samples, (int Shift, int Min, int Max) limits)
    {
        Vector256<int> shift = Vector256.Create(limits.Shift), min = Vector256.Create(limits.Min), max = Vector256.Create(limits.Max);
        for (; samples.Length >= 8; samples = samples[8..])
            Vector256.Min(Vector256.Max(Vector256.Create<int>(samples) + shift, min), max).CopyTo(samples);
        foreach (ref int v in samples) v = Math.Min(Math.Max(v + limits.Shift, limits.Min), limits.Max);
    }

    /// <summary>Rounds to the nearest integer, to even in the middle, then adds the level shift and clamps.</summary>
    public static void Round(ReadOnlySpan<float> source, Span<int> destination, (int Shift, int Min, int Max) limits)
    {
        destination = destination[..source.Length];
        if (limits.Max <= 1 << 28)
        {
            // Far outside the range of the samples, but far enough from overflow for the shift.
            Vector256<float> low = Vector256.Create(-(float)(1 << 30)), high = Vector256.Create((float)(1 << 30));
            Vector256<int> shift = Vector256.Create(limits.Shift), min = Vector256.Create(limits.Min), max = Vector256.Create(limits.Max);
            for (; source.Length >= 8; source = source[8..], destination = destination[8..])
            {
                Vector256<int> v = ToInt32(Vector256.Min(Vector256.Max(Vector256.Create(source), low), high));
                Vector256.Min(Vector256.Max(v + shift, min), max).CopyTo(destination);
            }
        }
        for (int i = 0; i < source.Length; i++)
        {
            float v = source[i];
            destination[i] = v > int.MaxValue ? limits.Max : v < int.MinValue ? limits.Min
                : (int)Math.Clamp((long)MathF.Round(v) + limits.Shift, limits.Min, limits.Max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ToInt32(Vector256<float> v)
        => Avx.IsSupported ? Avx.ConvertToVector256Int32(v) : Vector256.ConvertToInt32(Vector256.Round(v));

    /// <summary>opj_mct_encode(): R, G, B to Y, U, V.</summary>
    public static void ForwardReversible(Span<int> a, Span<int> b, Span<int> c)
    {
        for (; a.Length >= 8; a = a[8..], b = b[8..], c = c[8..])
        {
            Vector256<int> red = Vector256.Create<int>(a), green = Vector256.Create<int>(b), blue = Vector256.Create<int>(c);
            (red + green + green + blue >> 2).CopyTo(a);
            (blue - green).CopyTo(b);
            (red - green).CopyTo(c);
        }
        for (int i = 0; i < a.Length; i++)
        {
            int red = a[i], green = b[i], blue = c[i];
            (a[i], b[i], c[i]) = (red + green * 2 + blue >> 2, blue - green, red - green);
        }
    }

    /// <summary>opj_mct_encode_real(): R, G, B to Y, Cb, Cr.</summary>
    public static void ForwardIrreversible(Span<float> a, Span<float> b, Span<float> c)
    {
        for (; a.Length >= 8; a = a[8..], b = b[8..], c = c[8..])
        {
            Vector256<float> red = Vector256.Create<float>(a), green = Vector256.Create<float>(b), blue = Vector256.Create<float>(c);
            (red * Vector256.Create(0.299f) + green * Vector256.Create(0.587f) + blue * Vector256.Create(0.114f)).CopyTo(a);
            (red * Vector256.Create(-0.16875f) + green * Vector256.Create(-0.331260f) + blue * Vector256.Create(0.5f)).CopyTo(b);
            (red * Vector256.Create(0.5f) + green * Vector256.Create(-0.41869f) + blue * Vector256.Create(-0.08131f)).CopyTo(c);
        }
        for (int i = 0; i < a.Length; i++)
        {
            float red = a[i], green = b[i], blue = c[i];
            a[i] = 0.299f * red + 0.587f * green + 0.114f * blue;
            b[i] = -0.16875f * red + -0.331260f * green + 0.5f * blue;
            c[i] = 0.5f * red + -0.41869f * green + -0.08131f * blue;
        }
    }
}
