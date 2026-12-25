using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// DespeckleImage (effect.c): Crimmins speckle removal. The original filters one plane at a time; the rule is the same for
/// every sample, so here whole interleaved rows are filtered at once.
/// </summary>
internal static class Despeckle
{
    /// <summary>One 8-bit level, the step of the filter.</summary>
    private const float Level = 257f;

    public static void Apply(Image image)
    {
        if (image.MetaChannels > 0 && image.IsMasked)
        {
            // Every channel is a pass that blends all of them.
            Image filtered = image.Clone();
            filtered.Masks = null;
            Apply(filtered);
            image.ReplaceChannels(filtered);
            filtered.Dispose();
            return;
        }
        if (MetaPlanes.Split(image, plane => Apply(plane))) return;
        int ch = image.Channels, stride = checked((image.Width + 2) * ch), length = checked(stride * (image.Height + 2));
        float[] pixels = ArrayPool<float>.Shared.Rent(length), buffer = ArrayPool<float>.Shared.Rent(length);
        // Both start with a black border; only the inside is ever written.
        pixels.AsSpan(0, length).Clear();
        buffer.AsSpan(0, length).Clear();
        RowParallel.For(image.Height, image.Stride, y => image.Row(y).CopyTo(pixels.AsSpan((y + 1) * stride + ch)));

        ReadOnlySpan<(int X, int Y)> directions = [(0, 1), (1, 0), (1, 1), (-1, 1)];
        foreach ((int x, int y) in directions)
        {
            int offset = y * stride + x * ch;
            Hull(image, pixels, buffer, stride, offset, 1f);
            Hull(image, pixels, buffer, stride, -offset, 1f);
            Hull(image, pixels, buffer, stride, -offset, -1f);
            Hull(image, pixels, buffer, stride, offset, -1f);
        }

        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> d = result.MutableRow(y);
            pixels.AsSpan((y + 1) * stride + ch, d.Length).CopyTo(d);
            if (update.Contains(false)) Convolution.RestoreChannels(image.Row(y), d, update);
        });
        ArrayPool<float>.Shared.Return(pixels);
        ArrayPool<float>.Shared.Return(buffer);
        image.ReplaceChannels(result);
    }

    /// <summary>
    /// Moves samples one level towards their neighbours in one direction. Working on sign * value turns the darkening case
    /// into the brightening one.
    /// </summary>
    private static void Hull(Image image, float[] pixels, float[] buffer, int stride, int offset, float sign)
    {
        int ch = image.Channels, count = image.Stride;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            int start = (y + 1) * stride + ch;
            Raise(pixels.AsSpan(start, count), pixels.AsSpan(start + offset, count), buffer.AsSpan(start, count), sign);
        });
        RowParallel.For(image.Height, image.Stride, y =>
        {
            int start = (y + 1) * stride + ch;
            RaiseBetween(buffer.AsSpan(start, count), buffer.AsSpan(start - offset, count), buffer.AsSpan(start + offset, count),
                pixels.AsSpan(start, count), sign);
        });
    }

    /// <summary>
    /// x >= a + b with the exact sum, as in double precision: ties are common in images made from bytes. The rounding
    /// error of the sum (Knuth's TwoSum) decides them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> AtLeast(Vector512<float> x, Vector512<float> a, Vector512<float> b)
    {
        Vector512<float> sum = a + b, t = sum - a, error = (a - (sum - t)) + (b - t);
        return Vector512.GreaterThan(x, sum)
            | Vector512.Equals(x, sum) & Vector512.LessThanOrEqual(error, Vector512<float>.Zero);
    }

    private static void Raise(ReadOnlySpan<float> v, ReadOnlySpan<float> r, Span<float> target, float sign)
    {
        r = r[..v.Length];
        target = target[..v.Length];
        Vector512<float> level = Vector512.Create(sign * Level), two = level + level, flip = Vector512.Create(sign);
        for (; v.Length >= 16; v = v[16..], r = r[16..], target = target[16..])
        {
            Vector512<float> a = Vector512.Create(v);
            Vector512<float> far = AtLeast(Vector512.Create(r) * flip, a * flip, two * flip);
            (a + (level & far)).CopyTo(target);
        }
        for (int i = 0; i < v.Length; i++)
            target[i] = (double)r[i] * sign >= (double)v[i] * sign + 2.0 * Level ? v[i] + sign * Level : v[i];
    }

    private static void RaiseBetween(ReadOnlySpan<float> v, ReadOnlySpan<float> s, ReadOnlySpan<float> r, Span<float> target,
        float sign)
    {
        s = s[..v.Length];
        r = r[..v.Length];
        target = target[..v.Length];
        Vector512<float> level = Vector512.Create(sign * Level), two = level + level, flip = Vector512.Create(sign);
        for (; v.Length >= 16; v = v[16..], s = s[16..], r = r[16..], target = target[16..])
        {
            Vector512<float> a = Vector512.Create(v);
            Vector512<float> far = AtLeast(Vector512.Create(s) * flip, a * flip, two * flip)
                & Vector512.GreaterThan(Vector512.Create(r) * flip, a * flip);
            (a + (level & far)).CopyTo(target);
        }
        for (int i = 0; i < v.Length; i++)
        {
            bool far = (double)s[i] * sign >= (double)v[i] * sign + 2.0 * Level && r[i] * sign > v[i] * sign;
            target[i] = far ? v[i] + sign * Level : v[i];
        }
    }
}
