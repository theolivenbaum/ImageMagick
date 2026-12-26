using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>Small vector helpers shared by the neighbourhood operators.</summary>
internal static class FilterSimd
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> MultiplyAdd<T>(Vector512<T> a, Vector512<T> b, Vector512<T> c)
        => typeof(T) == typeof(float)
            ? Vector512.FusedMultiplyAdd(a.AsSingle(), b.AsSingle(), c.AsSingle()).As<float, T>()
            : Vector512.FusedMultiplyAdd(a.AsDouble(), b.AsDouble(), c.AsDouble()).As<double, T>();

    /// <summary>All-ones in the lanes holding alpha, for 2 or 4 interleaved channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> AlphaLanes<T>(int channels)
        => typeof(T) == typeof(float)
            ? (channels == 2
                ? Vector512.Create(0, -1, 0, -1, 0, -1, 0, -1, 0, -1, 0, -1, 0, -1, 0, -1)
                : Vector512.Create(0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1)).As<int, T>()
            : (channels == 2
                ? Vector512.Create(0L, -1, 0, -1, 0, -1, 0, -1)
                : Vector512.Create(0L, 0, 0, -1, 0, 0, 0, -1)).As<long, T>();

    /// <summary>Copies each pixel's alpha over all its lanes, for 2 or 4 interleaved channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> SplatAlpha<T>(Vector512<T> v, int channels)
    {
        if (typeof(T) == typeof(float))
        {
            return (channels == 2
                ? Vector512.Shuffle(v.AsSingle(), Vector512.Create(1, 1, 3, 3, 5, 5, 7, 7, 9, 9, 11, 11, 13, 13, 15, 15))
                : Vector512.Shuffle(v.AsSingle(), Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15)))
                .As<float, T>();
        }
        return (channels == 2
            ? Vector512.Shuffle(v.AsDouble(), Vector512.Create(1L, 1, 3, 3, 5, 5, 7, 7))
            : Vector512.Shuffle(v.AsDouble(), Vector512.Create(3L, 3, 3, 3, 7, 7, 7, 7))).As<double, T>();
    }

    /// <summary>Repeats one value per channel over as many vectors as there are channels, for use along interleaved rows.</summary>
    public static float[] Pattern(ReadOnlySpan<double> channels)
    {
        float[] pattern = new float[Vector512<float>.Count * channels.Length];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = (float)channels[i % channels.Length];
        return pattern;
    }

    /// <summary>row = row * factor + offset, with patterns from <see cref="Pattern"/>.</summary>
    public static void Linear(Span<float> row, ReadOnlySpan<float> factor, ReadOnlySpan<float> offset)
    {
        int at = 0;
        for (; row.Length >= 16; row = row[16..])
        {
            Vector512<float> v = Vector512.Create<float>(row);
            Vector512.FusedMultiplyAdd(v, Vector512.Create(factor[at..]), Vector512.Create(offset[at..])).CopyTo(row);
            at = at + 16 == factor.Length ? 0 : at + 16;
        }
        for (int i = 0; i < row.Length; i++) row[i] = row[i] * factor[at + i] + offset[at + i];
    }

    /// <summary>Converts float to double.</summary>
    public static void Widen(ReadOnlySpan<float> source, Span<double> target)
    {
        target = target[..source.Length];
        for (; source.Length >= 16; source = source[16..], target = target[16..])
        {
            (Vector512<double> lo, Vector512<double> hi) = Vector512.Widen(Vector512.Create(source));
            lo.CopyTo(target);
            hi.CopyTo(target[8..]);
        }
        for (int i = 0; i < source.Length; i++) target[i] = source[i];
    }

    /// <summary>ClampToQuantum over a row: NaN becomes 0.</summary>
    public static void ToQuantum(ReadOnlySpan<double> source, Span<float> target)
    {
        source = source[..target.Length];
        for (; source.Length >= 16; source = source[16..], target = target[16..])
        {
            Vector512<float> v = Vector512.Narrow(Vector512.Create(source), Vector512.Create(source[8..]));
            (v & Vector512.Equals(v, v)).CopyTo(target);
        }
        for (int i = 0; i < source.Length; i++) target[i] = Quantum.FromDouble(source[i]);
    }

    /// <inheritdoc cref="ToQuantum(ReadOnlySpan{double}, Span{float})"/>
    public static void ToQuantum(ReadOnlySpan<float> source, Span<float> target)
    {
        source = source[..target.Length];
        for (; source.Length >= 16; source = source[16..], target = target[16..])
        {
            Vector512<float> v = Vector512.Create(source);
            (v & Vector512.Equals(v, v)).CopyTo(target);
        }
        for (int i = 0; i < source.Length; i++) target[i] = float.IsNaN(source[i]) ? 0f : source[i];
    }
}
