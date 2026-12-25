using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Heif;

/// <summary>How chroma is reduced (heic:chroma-downsampling).</summary>
internal enum ChromaDownsampling
{
    /// <summary>What the original does when it is not told: means of RGB for 4:2:0, every other sample for 4:2:2.</summary>
    Default,
    /// <summary>Means of the rounded chroma samples.</summary>
    Average,
}

/// <summary>Images to the planes that an encoder takes, with the formulas and the rounding of the original.</summary>
internal static class RgbToYuv
{
    private const float LumaScale = 1.1689f, ChromaScale = 1.1429f;

    /// <summary>ScaleQuantumToChar(), or ScaleQuantumToShort() cut to the depth.</summary>
    private static void Quantize(ReadOnlySpan<float> source, Span<float> target, int depth)
    {
        if (depth == 8)
        {
            for (int i = 0; i < target.Length; i++) target[i] = Quantum.ToByte(source[i]);
            return;
        }
        int shift = 16 - depth;
        for (int i = 0; i < target.Length; i++) target[i] = Quantum.ToUInt16(source[i]) >> shift;
    }

    /// <summary>One channel as a picture without chroma.</summary>
    public static YuvPicture FromChannel(Image image, int channel, int depth)
    {
        YuvPicture picture = new(image.Width, image.Height, ChromaFormat.Monochrome, depth, depth);
        int shift = 16 - depth;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y)[channel..];
                Span<ushort> d = picture.Row(0, y);
                int n = image.Channels;
                for (int x = 0, i = 0; x < d.Length; x++, i += n)
                    d[x] = depth == 8 ? Quantum.ToByte(s[i]) : (ushort)(Quantum.ToUInt16(s[i]) >> shift);
            }
        });
        return picture;
    }

    /// <summary>
    /// An image whose three channels already are Y'CbCr. The original first thins out the chroma of 8-bit samples,
    /// unless the file is to be lossless.
    /// </summary>
    public static YuvPicture FromYCbCr(Image image, ChromaFormat chroma, bool thinned)
    {
        YuvPicture picture = new(image.Width, image.Height, chroma, 8, 8);
        int width = image.Width, n = image.Channels, sx = picture.ShiftX, sy = picture.ShiftY;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<ushort> luma = picture.Row(0, y);
                for (int x = 0; x < width; x++) luma[x] = Quantum.ToByte(s[x * n]);
                if ((y & (1 << sy) - 1) != 0) continue;
                Span<ushort> u = picture.Row(1, y >> sy), v = picture.Row(2, y >> sy);
                if (thinned) s = image.Row(y & ~1);
                for (int x = 0; x < u.Length; x++)
                {
                    int at = (thinned ? x << sx & ~1 : x << sx) * n;
                    (u[x], v[x]) = (Quantum.ToByte(s[at + 1]), Quantum.ToByte(s[at + 2]));
                }
            }
        });
        return picture;
    }

    /// <summary>The first three channels of an image, or its gray channel three times.</summary>
    public static YuvPicture FromRgb(Image image, ChromaFormat chroma, int depth, NclxColor color, ChromaDownsampling downsampling)
    {
        if (color.Matrix is 8 or 3 or 11 or >= 14) throw new MagickException("Unsupported feature: Unsupported color conversion");
        if (color.Matrix == 0 && chroma != ChromaFormat.Yuv444) throw new MagickException("Unsupported feature: Unsupported color conversion");
        YuvPicture picture = new(image.Width, image.Height, chroma, depth, depth);
        int width = image.Width, height = image.Height, n = image.Channels, rowsPerStep = 1 << picture.ShiftY;
        (float kr, float kb) = YuvToRgb.Weights(color);
        if (kr == 0) (kr, kb) = (0.299f, 0.114f);
        Kernel k = new(kr, kb, depth, color.FullRange);
        RowParallel.ForRange(picture.ChromaHeight, image.Stride * 6L * rowsPerStep, (from, to) =>
        {
            int stride = width + 8;
            float[] buffer = ArrayPool<float>.Shared.Rent(stride * 8);
            Span<float> row = buffer.AsSpan(6 * stride, width);
            for (int c = from; c < to; c++)
            {
                for (int i = 0; i < rowsPerStep; i++)
                {
                    // An odd last row counts twice.
                    int y = Math.Min(c * rowsPerStep + i, height - 1);
                    ReadOnlySpan<float> s = image.Row(y);
                    for (int channel = 0; channel < 3; channel++)
                    {
                        if (n >= 3) for (int x = 0, at = channel; x < row.Length; x++, at += n) row[x] = s[at];
                        else for (int x = 0, at = 0; x < row.Length; x++, at += n) row[x] = s[at];
                        Quantize(row, Line(buffer, i, channel, stride)[..width], depth);
                    }
                    if (c * rowsPerStep + i >= height) continue;
                    if (color.Matrix == 0) Copy(Line(buffer, i, 1, stride), picture.Row(0, y), k.LumaOffset, k.LumaUnit);
                    else k.Luma(Line(buffer, i, 0, stride), Line(buffer, i, 1, stride), Line(buffer, i, 2, stride), picture.Row(0, y));
                }
                Span<ushort> u = picture.Row(1, c), v = picture.Row(2, c);
                if (color.Matrix == 0)
                {
                    Copy(Line(buffer, 0, 2, stride), u, k.LumaOffset, color.FullRange ? 1 : 1 / ChromaScale);
                    Copy(Line(buffer, 0, 0, stride), v, k.LumaOffset, color.FullRange ? 1 : 1 / ChromaScale);
                }
                else if (chroma == ChromaFormat.Yuv444) k.Chroma(Line(buffer, 0, 0, stride), Line(buffer, 0, 1, stride), Line(buffer, 0, 2, stride), u, v);
                else if (downsampling == ChromaDownsampling.Average) Average(buffer, stride, width, rowsPerStep, k, u, v);
                else
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        Span<float> a = Line(buffer, 0, channel, stride);
                        if (rowsPerStep == 1) Thin(a, width);
                        else Mean(a, Line(buffer, 1, channel, stride), width, depth == 8);
                    }
                    k.Chroma(Line(buffer, 0, 0, stride), Line(buffer, 0, 1, stride), Line(buffer, 0, 2, stride), u, v);
                }
            }
            ArrayPool<float>.Shared.Return(buffer);
        });
        return picture;
    }

    private static Span<float> Line(float[] buffer, int row, int channel, int stride) => buffer.AsSpan((row * 3 + channel) * stride, stride);

    private static void Copy(ReadOnlySpan<float> source, Span<ushort> target, float offset, float unit)
    {
        for (int i = 0; i < target.Length; i++) target[i] = (ushort)(source[i] * unit + offset + 0.5f);
    }

    /// <summary>Every other sample.</summary>
    private static void Thin(Span<float> a, int width)
    {
        for (int x = 0; 2 * x < width; x++) a[x] = a[2 * x];
    }

    /// <summary>Means of 2x2 samples, in place. With 8 bits they are rounded down.</summary>
    private static void Mean(Span<float> a, ReadOnlySpan<float> b, int width, bool whole)
    {
        for (int x = 0; 2 * x < width; x++)
        {
            int second = Math.Min(2 * x + 1, width - 1);
            float sum = a[2 * x] + a[second] + b[2 * x] + b[second];
            a[x] = whole ? (int)sum >> 2 : sum / 4;
        }
    }

    private static void Average(float[] buffer, int stride, int width, int rows, in Kernel k, Span<ushort> u, Span<ushort> v)
    {
        ushort[] full = ArrayPool<ushort>.Shared.Rent(width * 4);
        for (int i = 0; i < rows; i++)
            k.Chroma(Line(buffer, i, 0, stride), Line(buffer, i, 1, stride), Line(buffer, i, 2, stride), full.AsSpan(2 * i * width, width), full.AsSpan((2 * i + 1) * width, width));
        for (int plane = 0; plane < 2; plane++)
        {
            Span<ushort> target = plane == 0 ? u : v;
            for (int x = 0; x < target.Length; x++)
            {
                int sum = 0, second = Math.Min(2 * x + 1, width - 1);
                for (int i = 0; i < rows; i++) sum += full[(2 * i + plane) * width + 2 * x] + full[(2 * i + plane) * width + second];
                target[x] = (ushort)(sum + rows >> rows);
            }
        }
        ArrayPool<ushort>.Shared.Return(full);
    }

    private readonly struct Kernel(float kr, float kb, int depth, bool fullRange)
    {
        private readonly float _kr = kr, _kg = 1 - kr - kb, _kb = kb;
        private readonly float _cb = 0.5f / (1 - kb), _cr = 0.5f / (1 - kr);
        private readonly float _chromaUnit = fullRange ? 1 : 1 / ChromaScale;
        private readonly float _center = 1 << depth - 1, _max = (1 << depth) - 1;
        public readonly float LumaUnit = fullRange ? 1 : 1 / LumaScale, LumaOffset = fullRange ? 0 : 16 << depth - 8;

        public void Luma(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<ushort> target)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; i <= target.Length - 8; i += 8)
                {
                    Vector256<float> y = _kr * Vector256.Create(r.Slice(i, 8)) + _kg * Vector256.Create(g.Slice(i, 8)) + _kb * Vector256.Create(b.Slice(i, 8));
                    Store(y * LumaUnit + Vector256.Create(LumaOffset + 0.5f), target.Slice(i, 8));
                }
            for (; i < target.Length; i++) target[i] = Clamp((_kr * r[i] + _kg * g[i] + _kb * b[i]) * LumaUnit + (LumaOffset + 0.5f));
        }

        public void Chroma(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<ushort> u, Span<ushort> v)
        {
            int i = 0;
            v = v[..u.Length];
            if (Vector256.IsHardwareAccelerated)
                for (; i <= u.Length - 8; i += 8)
                {
                    Vector256<float> red = Vector256.Create(r.Slice(i, 8)), blue = Vector256.Create(b.Slice(i, 8));
                    Vector256<float> y = _kr * red + _kg * Vector256.Create(g.Slice(i, 8)) + _kb * blue, half = Vector256.Create(_center + 0.5f);
                    Store((blue - y) * _cb * _chromaUnit + half, u.Slice(i, 8));
                    Store((red - y) * _cr * _chromaUnit + half, v.Slice(i, 8));
                }
            for (; i < u.Length; i++)
            {
                float y = _kr * r[i] + _kg * g[i] + _kb * b[i];
                u[i] = Clamp((b[i] - y) * _cb * _chromaUnit + (_center + 0.5f));
                v[i] = Clamp((r[i] - y) * _cr * _chromaUnit + (_center + 0.5f));
            }
        }

        private void Store(Vector256<float> v, Span<ushort> target)
        {
            Vector256<int> i = Vector256.ConvertToInt32(Vector256.Min(Vector256.Max(v, Vector256<float>.Zero), Vector256.Create(_max)));
            Vector128.Narrow(i.GetLower(), i.GetUpper()).AsUInt16().CopyTo(target);
        }

        private ushort Clamp(float v) => (ushort)MathF.Min(MathF.Max(v, 0), _max);
    }
}
