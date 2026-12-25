using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>
/// Reads the samples of one image as if it had the channel layout of another. Follows what SetImageColorspace does to a
/// source before compositing: gray replicates into RGB, RGB seen as gray is its first channel, a missing black is 0.
/// </summary>
internal static class LayoutConverter
{
    /// <summary>Index of the source sample feeding colour channel <paramref name="c"/>, or -1 for constant 0.</summary>
    public static int SourceChannel(int sourceColors, int c)
        => sourceColors == 1 ? (c < 3 ? 0 : -1) : c < sourceColors ? c : -1;

    /// <summary>
    /// Converts whole pixels. A destination alpha slot receives the source alpha, or opaque when it has none.
    /// </summary>
    public static void Convert(ReadOnlySpan<float> s, int sourceColors, bool sourceAlpha, Span<float> d, int colors, bool alpha)
    {
        int sc = sourceColors + (sourceAlpha ? 1 : 0), dc = colors + (alpha ? 1 : 0);
        if (sourceColors == colors && sourceAlpha == alpha) { s.CopyTo(d); return; }
        int pixels = s.Length / sc;
        if (sourceColors == 3 && colors == 3)
        {
            if (alpha) RgbToRgba(s, d, pixels); else RgbaToRgb(s, d, pixels);
            return;
        }
        for (int c = 0; c < colors; c++)
        {
            int from = SourceChannel(sourceColors, c);
            if (from < 0) for (int o = c; o < d.Length; o += dc) d[o] = 0f;
            else for (int i = from, o = c; (uint)o < (uint)d.Length && (uint)i < (uint)s.Length; i += sc, o += dc) d[o] = s[i];
        }
        if (!alpha) return;
        if (!sourceAlpha) for (int o = colors; o < d.Length; o += dc) d[o] = Quantum.Opaque;
        else for (int i = sourceColors, o = colors; (uint)o < (uint)d.Length && (uint)i < (uint)s.Length; i += sc, o += dc) d[o] = s[i];
    }

    private static void RgbToRgba(ReadOnlySpan<float> s, Span<float> d, int pixels)
    {
        int i = 0, o = 0;
        Vector512<int> expand = Vector512.Create(0, 1, 2, 16, 3, 4, 5, 16, 6, 7, 8, 16, 9, 10, 11, 16);
        Vector512<float> opaque = Vector512.Create(Quantum.Opaque);
        for (; i + 16 <= s.Length && o + 16 <= d.Length; i += 12, o += 16)
        {
            Vector512<float> v = Vector512.Shuffle(Vector512.Create(s.Slice(i, 16)), expand);
            Vector512.ConditionalSelect(AlphaSlots4, opaque, v).CopyTo(d.Slice(o, 16));
        }
        for (; o < pixels * 4; i += 3, o += 4)
        {
            d[o] = s[i]; d[o + 1] = s[i + 1]; d[o + 2] = s[i + 2]; d[o + 3] = Quantum.Opaque;
        }
    }

    private static void RgbaToRgb(ReadOnlySpan<float> s, Span<float> d, int pixels)
    {
        int i = 0, o = 0;
        Vector512<int> pack = Vector512.Create(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 15, 15, 15, 15);
        for (; i + 16 <= s.Length && o + 16 <= d.Length; i += 16, o += 12)
            Vector512.Shuffle(Vector512.Create(s.Slice(i, 16)), pack).CopyTo(d.Slice(o, 16));
        for (; o < pixels * 3; i += 4, o += 3)
        {
            d[o] = s[i]; d[o + 1] = s[i + 1]; d[o + 2] = s[i + 2];
        }
    }

    /// <summary>All-ones in the alpha lanes of four RGBA pixels.</summary>
    public static Vector512<float> AlphaSlots4
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1).AsSingle();
    }

    /// <summary>
    /// Repeats the alpha of each source pixel over the <paramref name="channels"/> samples of a destination pixel.
    /// </summary>
    public static void SpreadAlpha(ReadOnlySpan<float> s, int sourceChannels, int alphaIndex, Span<float> d, int channels)
    {
        int i = 0, o = 0;
        if (sourceChannels == 4 && alphaIndex == 3)
        {
            if (channels == 4)
            {
                Vector512<int> spread = Vector512.Create(3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
                for (; i + 16 <= s.Length && o + 16 <= d.Length; i += 16, o += 16)
                    Vector512.Shuffle(Vector512.Create(s.Slice(i, 16)), spread).CopyTo(d.Slice(o, 16));
            }
            else if (channels == 3)
            {
                Vector512<int> spread = Vector512.Create(3, 3, 3, 7, 7, 7, 11, 11, 11, 15, 15, 15, 15, 15, 15, 15);
                for (; i + 16 <= s.Length && o + 16 <= d.Length; i += 16, o += 12)
                    Vector512.Shuffle(Vector512.Create(s.Slice(i, 16)), spread).CopyTo(d.Slice(o, 16));
            }
        }
        for (; o + channels <= d.Length && i + alphaIndex < s.Length; i += sourceChannels, o += channels)
            d.Slice(o, channels).Fill(s[i + alphaIndex]);
    }
}
