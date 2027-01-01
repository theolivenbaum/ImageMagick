using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

public static partial class Compositor
{
    /// <summary>
    /// CompositeOverImage(). RGB-like layouts without channel restrictions use dedicated single-precision loops; all else
    /// goes through the generic kernel.
    /// </summary>
    private static void CompositeOver(Image image, Image source, bool clip, int x, int y, bool clamp)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        bool all = !update[..image.Channels].Contains(false);
        if (all && !source.HasAlpha && (!clamp || image.ColorChannels != 3 || source.ColorChannels != 3))
        {
            // An opaque source replaces the canvas whatever that holds; Decorator relies on it not being read.
            ForOverlay(image, source, clip ? null : Outside.Keep, x, y, clamp, 1, 1, (y0, y1, x0, x1, result) =>
            {
                int dc = image.Channels, sc = source.Channels, from = (x0 - x) * sc, pixels = x1 - x0;
                for (int row = y0; row < y1; row++)
                {
                    Span<float> o = result.MutableRow(row).Slice(x0 * dc, pixels * dc);
                    LayoutConverter.Convert(source.Row(row - y).Slice(from, pixels * sc), sc, false, o, image.ColorChannels, image.HasAlpha);
                    if (clamp) ClampCopy(o, o);
                }
            });
            return;
        }
        if (!clamp || image.ColorChannels != 3 || source.ColorChannels != 3 || !all)
        {
            CompositeChannels(image, source, ComposeOperator.Over, clip, x, y, clamp, new(1, 1, 0, 0, 0, 0, 0, 0, true));
            return;
        }
        ForOverlay(image, source, clip ? null : Outside.Keep, x, y, clamp, 1, 1, (y0, y1, x0, x1, result) =>
        {
            int dc = image.Channels, sc = source.Channels, from = (x0 - x) * sc, pixels = x1 - x0;
            for (int row = y0; row < y1; row++)
            {
                ReadOnlySpan<float> s = source.Row(row - y).Slice(from, pixels * sc), d = image.Row(row).Slice(x0 * dc, pixels * dc);
                Span<float> o = result.MutableRow(row).Slice(x0 * dc, pixels * dc);
                if (sc == 3)
                {
                    if (dc == 3) ClampCopy(s, o); else OpaqueToRgba(s, o);
                }
                else if (dc == 3) RgbaOverRgb(s, d, o);
                else RgbaOverRgba(s, d, o);
            }
        });
    }

    private static Vector512<float> FullRange
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(Quantum.Range);
    }

    /// <summary>ClampPixel; NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Clamp(Vector512<float> v)
        => Vector512.MinNative(Vector512.MaxNative(v, Vector512<float>.Zero), FullRange);

    private static void ClampCopy(ReadOnlySpan<float> s, Span<float> o)
    {
        while (s.Length >= 16 && o.Length >= 16)
        {
            Clamp(Vector512.Create(s)).CopyTo(o);
            s = s[16..];
            o = o[16..];
        }
        for (int i = 0; i < s.Length && i < o.Length; i++) o[i] = Quantum.ClampPixel(s[i]);
    }

    private static void OpaqueToRgba(ReadOnlySpan<float> s, Span<float> o)
    {
        Vector512<int> expand = Vector512.Create(0, 1, 2, 15, 3, 4, 5, 15, 6, 7, 8, 15, 9, 10, 11, 15);
        while (s.Length >= 16 && o.Length >= 16)
        {
            Vector512<float> v = Clamp(Vector512.Shuffle(Vector512.Create(s), expand));
            Vector512.ConditionalSelect(LayoutConverter.AlphaSlots4, FullRange, v).CopyTo(o);
            s = s[12..];
            o = o[16..];
        }
        for (; s.Length >= 3 && o.Length >= 4; s = s[3..], o = o[4..])
        {
            o[0] = Quantum.ClampPixel(s[0]);
            o[1] = Quantum.ClampPixel(s[1]);
            o[2] = Quantum.ClampPixel(s[2]);
            o[3] = Quantum.Opaque;
        }
    }

    /// <summary>The canvas is opaque, so the result alpha is 1 and no division is needed.</summary>
    private static void RgbaOverRgb(ReadOnlySpan<float> s, ReadOnlySpan<float> d, Span<float> o)
    {
        Vector512<int> color = Vector512.Create(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 15, 15, 15, 15);
        Vector512<int> alpha = Vector512.Create(3, 3, 3, 7, 7, 7, 11, 11, 11, 15, 15, 15, 15, 15, 15, 15);
        Vector512<float> scale = Vector512.Create((float)Quantum.Scale);
        while (s.Length >= 16 && d.Length >= 16 && o.Length >= 16)
        {
            Vector512<float> sv = Vector512.Create(s), dv = Vector512.Create(d);
            Vector512<float> c = Vector512.Shuffle(sv, color), a = Vector512.Shuffle(sv, alpha) * scale;
            Vector512<float> r = Clamp(Vector512.MultiplyAddEstimate(a, c - dv, dv));
            // Exactly 12 samples: the canvas may be the output, and the next pixel is still to be read.
            r.GetLower().CopyTo(o);
            r.GetUpper().GetLower().CopyTo(o[8..]);
            s = s[16..];
            d = d[12..];
            o = o[12..];
        }
        for (; s.Length >= 4 && d.Length >= 3 && o.Length >= 3; s = s[4..], d = d[3..], o = o[3..])
        {
            double a = Quantum.Scale * s[3];
            for (int c = 0; c < 3; c++) o[c] = Quantum.ClampPixel(d[c] + a * (s[c] - d[c]));
        }
    }

    private static void RgbaOverRgba(ReadOnlySpan<float> s, ReadOnlySpan<float> d, Span<float> o)
    {
        Vector512<float> scale = Vector512.Create((float)Quantum.Scale), one = Vector512<float>.One;
        Vector512<float> tiny = Vector512.Create((float)Quantum.Epsilon);
        while (s.Length >= 16 && d.Length >= 16 && o.Length >= 16)
        {
            Vector512<float> sv = Vector512.Create(s), dv = Vector512.Create(d);
            Vector512<float> sa = SpreadAlpha4(sv) * scale, da = SpreadAlpha4(dv) * scale;
            Vector512<float> rest = da * (one - sa), alpha = sa + rest;
            // MagickSafeReciprocal(): coverage below MagickEpsilon only happens with (almost) transparent inputs, whose colour
            // becomes (almost) 0. Resizing can leave alpha below 0, and that counts like any other.
            Vector512<float> covered = Vector512.GreaterThanOrEqual(Vector512.Abs(alpha), tiny);
            Vector512<float> c = (sa * sv + rest * dv) / Vector512.ConditionalSelect(covered, alpha, Vector512.CopySign(tiny, alpha));
            // Where only one side counts its colour passes exactly, as in the double precision original: -layers
            // optimize-transparency relies on finding equal pixels again.
            c = Vector512.ConditionalSelect(covered & Vector512.Equals(sa, Vector512<float>.Zero), dv, c);
            c = Vector512.ConditionalSelect(covered & Vector512.Equals(rest, Vector512<float>.Zero), sv, c);
            Clamp(Vector512.ConditionalSelect(LayoutConverter.AlphaSlots4, FullRange * alpha, c)).CopyTo(o);
            s = s[16..];
            d = d[16..];
            o = o[16..];
        }
        for (; s.Length >= 4 && d.Length >= 4 && o.Length >= 4; s = s[4..], d = d[4..], o = o[4..])
        {
            double sa = Quantum.Scale * s[3], rest = Quantum.Scale * d[3] * (1.0 - sa), alpha = sa + rest;
            double gamma = Quantum.SafeReciprocal(alpha);
            for (int c = 0; c < 3; c++) o[c] = Quantum.ClampPixel(gamma * (sa * s[c] + rest * d[c]));
            o[3] = Quantum.ClampPixel(Quantum.Range * alpha);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> SpreadAlpha4(Vector512<float> v)
        => Vector512.Shuffle(v, Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15));
}
