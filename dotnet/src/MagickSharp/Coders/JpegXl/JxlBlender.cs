// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;

namespace MagickSharp.Coders.JpegXl;

internal enum JxlPatchMode { None, Replace, Add, Multiply, BlendAbove, BlendBelow, WeightedAddAbove, WeightedAddBelow }

/// <summary>PatchBlending: how one channel (or the three colours) of a layer goes onto what is below.</summary>
internal readonly record struct JxlPatchBlending(JxlPatchMode Mode, int Alpha, bool Clamp)
{
    internal static JxlPatchBlending From(JxlBlending b) => new(b.Mode switch
    {
        JxlBlendMode.Add => JxlPatchMode.Add,
        JxlBlendMode.Blend => JxlPatchMode.BlendAbove,
        JxlBlendMode.AlphaWeightedAdd => JxlPatchMode.WeightedAddAbove,
        JxlBlendMode.Multiply => JxlPatchMode.Multiply,
        _ => JxlPatchMode.Replace,
    }, b.Alpha, b.Clamp);
}

/// <summary>PerformBlending() for one row of all channels at a time. Rows lie one after another in flat buffers.</summary>
internal sealed class JxlBlender(JxlExtraChannel[] extras)
{
    private readonly bool _hasAlpha = Array.Exists(extras, static e => e.Type == JxlExtraChannelType.Alpha);

    /// <summary>
    /// Blends <paramref name="n"/> samples of <paramref name="fg"/> onto <paramref name="bg"/>. Channel c starts at c * stride
    /// in both; the result replaces <paramref name="result"/>, which may be either of them.
    /// </summary>
    internal void Blend(ReadOnlySpan<float> bg, ReadOnlySpan<float> fg, Span<float> result, int stride, int n, ReadOnlySpan<JxlPatchBlending> modes)
    {
        int channels = 3 + extras.Length;
        float[] rented = ArrayPool<float>.Shared.Rent(channels * n);
        Span<float> o = rented.AsSpan(0, channels * n);
        for (int i = 0; i < extras.Length; i++)
        {
            JxlPatchBlending m = modes[1 + i];
            ReadOnlySpan<float> b = bg.Slice((3 + i) * stride, n), f = fg.Slice((3 + i) * stride, n);
            ReadOnlySpan<float> ba = bg.Slice((3 + m.Alpha) * stride, n), fa = fg.Slice((3 + m.Alpha) * stride, n);
            Span<float> t = o.Slice((3 + i) * n, n);
            switch (m.Mode)
            {
                case JxlPatchMode.None: b.CopyTo(t); break;
                case JxlPatchMode.Replace: f.CopyTo(t); break;
                case JxlPatchMode.Add: Add(b, f, t); break;
                case JxlPatchMode.Multiply: Multiply(b, f, t, m.Clamp); break;
                case JxlPatchMode.BlendAbove: Alpha(b, ba, f, fa, t, i == m.Alpha, extras[m.Alpha].IsPremultiplied, m.Clamp); break;
                case JxlPatchMode.BlendBelow: Alpha(f, fa, b, ba, t, i == m.Alpha, extras[m.Alpha].IsPremultiplied, m.Clamp); break;
                case JxlPatchMode.WeightedAddAbove: AddWeighted(b, f, fa, t, i == m.Alpha); break;
                default: AddWeighted(f, b, ba, t, i == m.Alpha); break;
            }
        }
        JxlPatchBlending color = modes[0];
        JxlPatchMode mode = color.Mode;
        if (!_hasAlpha)
        {
            if (mode is JxlPatchMode.WeightedAddAbove or JxlPatchMode.WeightedAddBelow) mode = JxlPatchMode.Add;
            else if (mode is JxlPatchMode.BlendAbove or JxlPatchMode.BlendBelow) mode = JxlPatchMode.Replace;
        }
        if (mode is JxlPatchMode.BlendAbove or JxlPatchMode.BlendBelow)
        {
            bool below = mode == JxlPatchMode.BlendBelow;
            ReadOnlySpan<float> b = below ? fg : bg, f = below ? bg : fg;
            ReadOnlySpan<float> ba = b.Slice((3 + color.Alpha) * stride, n), fa = f.Slice((3 + color.Alpha) * stride, n);
            for (int c = 0; c < 3; c++) Colors(b.Slice(c * stride, n), ba, f.Slice(c * stride, n), fa, o.Slice(c * n, n), extras[color.Alpha].IsPremultiplied, color.Clamp);
            Span<float> alpha = o.Slice((3 + color.Alpha) * n, n);
            for (int x = 0; x < n; x++) alpha[x] = 1f - (1f - (color.Clamp ? Clamp(fa[x]) : fa[x])) * (1f - ba[x]);
        }
        else
        {
            for (int c = 0; c < 3; c++)
            {
                ReadOnlySpan<float> b = bg.Slice(c * stride, n), f = fg.Slice(c * stride, n);
                Span<float> t = o.Slice(c * n, n);
                switch (mode)
                {
                    case JxlPatchMode.None: b.CopyTo(t); break;
                    case JxlPatchMode.Add: Add(b, f, t); break;
                    case JxlPatchMode.Multiply: Multiply(b, f, t, color.Clamp); break;
                    case JxlPatchMode.WeightedAddAbove: AddWeighted(b, f, fg.Slice((3 + color.Alpha) * stride, n), t, false); break;
                    case JxlPatchMode.WeightedAddBelow: AddWeighted(f, b, bg.Slice((3 + color.Alpha) * stride, n), t, false); break;
                    default: f.CopyTo(t); break;
                }
            }
        }
        for (int c = 0; c < channels; c++) o.Slice(c * n, n).CopyTo(result[(c * stride)..]);
        ArrayPool<float>.Shared.Return(rented);
    }

    private static float Clamp(float x) => Math.Max(Math.Min(1f, x), 0f);

    private static void Add(ReadOnlySpan<float> b, ReadOnlySpan<float> f, Span<float> o)
        => System.Numerics.Tensors.TensorPrimitives.Add(b, f, o);

    private static void Multiply(ReadOnlySpan<float> b, ReadOnlySpan<float> f, Span<float> o, bool clamp)
    {
        for (int x = 0; x < o.Length; x++) o[x] = b[x] * (clamp ? Clamp(f[x]) : f[x]);
    }

    private static void AddWeighted(ReadOnlySpan<float> b, ReadOnlySpan<float> f, ReadOnlySpan<float> fa, Span<float> o, bool isAlpha)
    {
        if (isAlpha) b.CopyTo(o);
        else for (int x = 0; x < o.Length; x++) o[x] = b[x] + f[x] * Clamp(fa[x]);
    }

    /// <summary>One extra channel. The original clamps when it is told not to, and the other way round.</summary>
    private static void Alpha(ReadOnlySpan<float> b, ReadOnlySpan<float> ba, ReadOnlySpan<float> f, ReadOnlySpan<float> fa, Span<float> o, bool isAlpha,
        bool premultiplied, bool clamp)
    {
        if (!isAlpha) Colors(b, ba, f, fa, o, premultiplied, !clamp);
        else for (int x = 0; x < o.Length; x++) o[x] = 1f - (1f - (clamp ? fa[x] : Clamp(fa[x]))) * (1f - ba[x]);
    }

    private static void Colors(ReadOnlySpan<float> b, ReadOnlySpan<float> ba, ReadOnlySpan<float> f, ReadOnlySpan<float> fa, Span<float> o,
        bool premultiplied, bool clamp)
    {
        for (int x = 0; x < o.Length; x++)
        {
            float a = clamp ? Clamp(fa[x]) : fa[x];
            if (premultiplied)
            {
                o[x] = f[x] + b[x] * (1f - a);
                continue;
            }
            float result = 1f - (1f - a) * (1f - ba[x]), scale = result > 0 ? 1f / result : 0f;
            o[x] = (f[x] * a + b[x] * ba[x] * (1f - a)) * scale;
        }
    }
}
