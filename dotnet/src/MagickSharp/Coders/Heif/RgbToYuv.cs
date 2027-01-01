using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Heif;

/// <summary>How chroma is reduced (heic:chroma-downsampling).</summary>
internal enum ChromaDownsampling
{
    /// <summary>What the original does when it is not told: means of RGB for 4:2:0, every other sample for 4:2:2.</summary>
    Default,
    /// <summary>Means of the rounded chroma samples.</summary>
    Average,
    /// <summary>For RGB the same as the default.</summary>
    Nearest,
}

/// <summary>Images to the planes that an encoder takes, with the formulas and the rounding of the original.</summary>
internal static class RgbToYuv
{
    /// <summary>Limited range, by measurement: not 219 / 255 and 224 / 255.</summary>
    private const float LumaScale = 219 / 256f, ChromaScale = 224 / 256f;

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
    /// An image whose three channels already are Y'CbCr. The original hands it over with every other chroma sample of every
    /// other row, unless the file is to be lossless; the library below it then makes the chroma format of the file of that.
    /// </summary>
    public static YuvPicture FromYCbCr(Image image, ChromaFormat chroma, bool thinned, NclxColor color, ChromaDownsampling downsampling)
    {
        ChromaFormat given = thinned ? ChromaFormat.Yuv420 : ChromaFormat.Yuv444;
        YuvPicture picture = new(image.Width, image.Height, given, 8, 8);
        int width = image.Width, n = image.Channels, shift = picture.ShiftX;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<ushort> luma = picture.Row(0, y);
                for (int x = 0; x < width; x++) luma[x] = Quantum.ToByte(s[x * n]);
                if ((y & (1 << shift) - 1) != 0) continue;
                Span<ushort> u = picture.Row(1, y >> shift), v = picture.Row(2, y >> shift);
                for (int x = 0; x < u.Length; x++)
                {
                    int at = (x << shift) * n;
                    (u[x], v[x]) = (Quantum.ToByte(s[at + 1]), Quantum.ToByte(s[at + 2]));
                }
            }
        });
        if (chroma == given) return picture;
        using (picture)
        {
            if (chroma == ChromaFormat.Yuv444 || given == ChromaFormat.Yuv444 && downsampling != ChromaDownsampling.Nearest) return Resample(picture, chroma);
            // For these the library has no direct way: it goes through 8-bit RGB, which loses what is out of gamut.
            using Image rgb = new(image.Width, image.Height, Colorspace.sRGB, false, clear: false);
            new YuvToRgb(picture, color, ChromaUpsampling.Nearest).Convert(0, 0, rgb, 0, 0, rgb.Width, rgb.Height);
            return FromRgb(rgb, chroma, 8, color, downsampling, exactMeans: true);
        }
    }

    /// <summary>
    /// Changes the chroma format as the library of the original does: interpolation from 4:2:0 to full size, and means from
    /// there down.
    /// </summary>
    private static YuvPicture Resample(YuvPicture source, ChromaFormat chroma)
    {
        YuvPicture picture = new(source.Width, source.Height, chroma, source.LumaDepth, source.ChromaDepth);
        int width = source.Width, height = source.Height, rowsPerStep = 1 << picture.ShiftY;
        RowParallel.ForRange(picture.ChromaHeight, width * 3L * rowsPerStep, (from, to) =>
        {
            int stride = width + YuvToRgb.RowSlack;
            ushort[] scratch = ArrayPool<ushort>.Shared.Rent(stride);
            for (int c = from; c < to; c++)
            {
                int y = c * rowsPerStep;
                for (int i = y; i < Math.Min(y + rowsPerStep, height); i++) source.Row(0, i).CopyTo(picture.Row(0, i));
                for (int plane = 1; plane < 3; plane++)
                {
                    Span<ushort> target = picture.Row(plane, c);
                    if (chroma == ChromaFormat.Yuv444) YuvToRgb.ChromaRow(source, plane, y, ChromaUpsampling.Bilinear, scratch)[..width].CopyTo(target);
                    // An odd last column or row counts twice. With a single row per step this is the mean of two samples.
                    else Mean(source.Row(plane, y), source.Row(plane, Math.Min(y + rowsPerStep - 1, height - 1)), target);
                }
            }
            ArrayPool<ushort>.Shared.Return(scratch);
        });
        return picture;
    }

    private static void Mean(ReadOnlySpan<ushort> first, ReadOnlySpan<ushort> second, Span<ushort> target)
    {
        for (int x = 0; x < target.Length; x++)
        {
            int a = 2 * x, b = Math.Min(a + 1, first.Length - 1);
            target[x] = (ushort)(first[a] + first[b] + second[a] + second[b] + 2 >> 2);
        }
    }

    /// <summary>The first three channels of an image, or its gray channel three times.</summary>
    /// <param name="exactMeans">Whether means of 8-bit RGB samples keep their fraction, as they do on the way from Y'CbCr.</param>
    public static YuvPicture FromRgb(Image image, ChromaFormat chroma, int depth, NclxColor color, ChromaDownsampling downsampling, bool exactMeans = false)
    {
        if (color.Matrix is 8 or 3 or 11 or >= 14) throw new MagickException("Unsupported feature: Unsupported color conversion");
        if (color.Matrix == 0 && chroma != ChromaFormat.Yuv444) throw new MagickException("Unsupported feature: Unsupported color conversion");
        YuvPicture picture = new(image.Width, image.Height, chroma, depth, depth);
        int width = image.Width, height = image.Height, n = image.Channels, rowsPerStep = 1 << picture.ShiftY;
        (float kr, float kb) = YuvToRgb.Weights(color);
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
                    Copy(Line(buffer, 0, 2, stride), u, k.LumaOffset, color.FullRange ? 1 : ChromaScale);
                    Copy(Line(buffer, 0, 0, stride), v, k.LumaOffset, color.FullRange ? 1 : ChromaScale);
                }
                else if (chroma == ChromaFormat.Yuv444) k.Chroma(Line(buffer, 0, 0, stride), Line(buffer, 0, 1, stride), Line(buffer, 0, 2, stride), u, v);
                else if (downsampling == ChromaDownsampling.Average) Average(buffer, stride, width, rowsPerStep, k, u, v);
                else
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        Span<float> a = Line(buffer, 0, channel, stride);
                        if (rowsPerStep == 1) Thin(a, width);
                        else Mean(a, Line(buffer, 1, channel, stride), width, depth == 8 && !exactMeans);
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

    private readonly struct Kernel
    {
        /// <summary>Weights of red, green and blue in Y', Cb and Cr.</summary>
        private readonly float _yr, _yg, _yb, _ur, _ug, _ub, _vr, _vg, _vb;
        private readonly float _chromaUnit, _center, _max;
        public readonly float LumaUnit, LumaOffset;

        public Kernel(float kr, float kb, int depth, bool fullRange)
        {
            if (kr == 0) (kr, kb) = (0.299f, 0.114f);
            float kg = 1 - kr - kb;
            (_yr, _yg, _yb) = (kr, kg, kb);
            (_ur, _ug, _ub) = (-kr / (1 - kb) / 2, -kg / (1 - kb) / 2, 0.5f);
            (_vr, _vg, _vb) = (0.5f, -kg / (1 - kr) / 2, -kb / (1 - kr) / 2);
            (_center, _max) = (1 << depth - 1, (1 << depth) - 1);
            (LumaUnit, _chromaUnit, LumaOffset) = fullRange ? (1, 1, 0) : (depth == 8 ? 0.85547f : LumaScale, ChromaScale, 16 << depth - 8);
        }

        public void Luma(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<ushort> target)
            => Run(r, g, b, _yr, _yg, _yb, LumaUnit, LumaOffset, target);

        public void Chroma(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<ushort> u, Span<ushort> v)
        {
            Run(r, g, b, _ur, _ug, _ub, _chromaUnit, _center, u);
            Run(r, g, b, _vr, _vg, _vb, _chromaUnit, _center, v);
        }

        private void Run(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, float red, float green, float blue, float unit, float offset, Span<ushort> target)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; i <= target.Length - 8; i += 8)
                {
                    Vector256<float> v = Vector256.Create(r.Slice(i, 8)) * red + Vector256.Create(g.Slice(i, 8)) * green + Vector256.Create(b.Slice(i, 8)) * blue;
                    v = v * unit + Vector256.Create(offset) + Vector256.Create(0.5f);
                    Vector256<int> w = Vector256.ConvertToInt32(Vector256.Min(Vector256.Max(v, Vector256<float>.Zero), Vector256.Create(_max)));
                    Vector128.Narrow(w.GetLower(), w.GetUpper()).AsUInt16().CopyTo(target.Slice(i, 8));
                }
            for (; i < target.Length; i++)
                target[i] = (ushort)MathF.Min(MathF.Max((r[i] * red + g[i] * green + b[i] * blue) * unit + offset + 0.5f, 0), _max);
        }
    }
}
