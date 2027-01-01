using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Heif;

/// <summary>How chroma becomes as large as luma (heic:chroma-upsampling).</summary>
internal enum ChromaUpsampling { Nearest, Bilinear }

/// <summary>
/// Y'CbCr pictures to quanta. The formulas are those of ITU-T H.273; that calculation is in single precision and rounds to the
/// depth of the picture before scaling, and the constants for limited range, were found by measuring the output of the
/// original.
/// </summary>
internal sealed class YuvToRgb
{
    private const float LumaScale = 1.1689f, ChromaScale = 1.1429f;

    private readonly YuvPicture _picture;
    private readonly bool _identity;
    private readonly ChromaUpsampling _upsampling;
    private readonly float _offset, _scale, _center, _scaleC, _red, _greenU, _greenV, _blue, _max, _quantum, _quantumLow;

    public YuvToRgb(YuvPicture picture, NclxColor color, ChromaUpsampling upsampling)
    {
        _picture = picture;
        _upsampling = upsampling;
        int depth = picture.LumaDepth;
        _max = (1 << depth) - 1;
        // The original scales in double precision; the second part makes a fused multiplication round to the same float.
        double quantum = (double)Quantum.Range / _max;
        (_quantum, _quantumLow) = ((float)quantum, (float)(quantum - (float)quantum));
        if (picture.IsMonochrome) return;
        bool limited = !color.FullRange;
        _offset = limited ? 16 << depth - 8 : 0;
        _scale = limited ? LumaScale : 1;
        _center = 1 << picture.ChromaDepth - 1;
        _scaleC = limited ? ChromaScale : 1;
        // Not something that the original reads.
        if (picture.ChromaDepth != depth) _scaleC *= MathF.ScaleB(1, depth - picture.ChromaDepth);
        switch (color.Matrix)
        {
            case 0:
                _identity = true;
                _center = limited ? 16 << picture.ChromaDepth - 8 : 0;
                break;
            case 8:
                // YCgCo: the range is ignored, and more than 8 bits are cut off.
                (_offset, _scale, _scaleC) = (0, 1, 1);
                (_red, _greenU, _greenV, _blue) = (1, 1, 0, -1);
                _max = 255;
                break;
            case 3 or 11 or 14 or > 14: throw new MagickException("Unsupported feature: Unsupported color conversion");
            default:
                (_red, _greenU, _greenV, _blue) = Coefficients(color);
                break;
        }
        IsYCgCo = color.Matrix == 8;
    }

    private bool IsYCgCo { get; }

    /// <summary>Weights of Cr in red, Cb and Cr in green, Cb in blue.</summary>
    public static (float, float, float, float) Coefficients(NclxColor color)
    {
        (float kr, float kb) = Weights(color);
        if (kr == 0) return (1.402f, -0.344136f, -0.714136f, 1.772f);
        return (2 * (1 - kr), -2 * kb * (1 - kb) / (1 - kb - kr), -2 * kr * (1 - kr) / (1 - kb - kr), 2 * (1 - kb));
    }

    /// <summary>Parts of red and blue in luma; zeros when unknown.</summary>
    public static (float Red, float Blue) Weights(NclxColor color) => color.Matrix switch
    {
        1 => (0.2126f, 0.0722f),
        4 => (0.30f, 0.11f),
        5 or 6 => (0.299f, 0.114f),
        7 => (0.212f, 0.087f),
        9 or 10 => (0.2627f, 0.0593f),
        12 or 13 => FromPrimaries(color.Primaries),
        _ => default,
    };

    /// <summary>The weights that follow from the primaries (H.273, equations 32 to 37).</summary>
    private static (float, float) FromPrimaries(int primaries)
    {
        (float gx, float gy, float bx, float by, float rx, float ry, float wx, float wy) = primaries switch
        {
            1 => (0.300f, 0.600f, 0.150f, 0.060f, 0.640f, 0.330f, 0.3127f, 0.3290f),
            4 => (0.21f, 0.71f, 0.14f, 0.08f, 0.67f, 0.33f, 0.310f, 0.316f),
            5 => (0.29f, 0.60f, 0.15f, 0.06f, 0.64f, 0.33f, 0.3127f, 0.3290f),
            6 or 7 => (0.310f, 0.595f, 0.155f, 0.070f, 0.630f, 0.340f, 0.3127f, 0.3290f),
            8 => (0.243f, 0.692f, 0.145f, 0.049f, 0.681f, 0.319f, 0.310f, 0.316f),
            9 => (0.170f, 0.797f, 0.131f, 0.046f, 0.708f, 0.292f, 0.3127f, 0.3290f),
            11 => (0.265f, 0.690f, 0.150f, 0.060f, 0.680f, 0.320f, 0.314f, 0.351f),
            12 => (0.265f, 0.690f, 0.150f, 0.060f, 0.680f, 0.320f, 0.3127f, 0.3290f),
            22 => (0.295f, 0.605f, 0.155f, 0.077f, 0.630f, 0.340f, 0.3127f, 0.3290f),
            _ => default,
        };
        if (gx == 0) return default;
        float rz = 1 - (rx + ry), gz = 1 - (gx + gy), bz = 1 - (bx + by), wz = 1 - (wx + wy);
        float d = wy * (rx * (gy * bz - by * gz) + gx * (by * rz - ry * bz) + bx * (ry * gz - gy * rz));
        if (d == 0) return default;
        return (ry * (wx * (gy * bz - by * gz) + wy * (bx * gz - gx * bz) + wz * (gx * by - bx * gy)) / d,
            by * (wx * (ry * gz - gy * rz) + wy * (gx * rz - rx * gz) + wz * (rx * gy - gx * ry)) / d);
    }

    /// <summary>
    /// Writes the part of the picture at (<paramref name="sourceX"/>, <paramref name="sourceY"/>) to an RGB or RGBA image,
    /// or its luma to a gray one. Alpha becomes opaque.
    /// </summary>
    public void Convert(int sourceX, int sourceY, Image target, int targetX, int targetY, int width, int height)
    {
        RowParallel.ForRange(height, width * 6L, (from, to) =>
        {
            int channels = target.Channels;
            bool gray = channels == 1;
            const int slack = RowSlack;
            int pictureWidth = _picture.Width, stride = pictureWidth + slack;
            ushort[] chroma = ArrayPool<ushort>.Shared.Rent(gray || _picture.IsMonochrome ? 0 : stride * 2);
            float[] rows = ArrayPool<float>.Shared.Rent(gray ? 0 : (width + slack) * 3);
            Span<float> r = gray ? default : rows.AsSpan(0, width), g = gray ? default : rows.AsSpan(width + slack, width), b = gray ? default : rows.AsSpan(2 * (width + slack), width);
            for (int y = from; y < to; y++)
            {
                int line = sourceY + y;
                Span<float> output = target.MutableRow(targetY + y).Slice(targetX * channels, width * channels);
                ReadOnlySpan<ushort> luma = _picture.Row(0, line).Slice(sourceX, width);
                if (gray) { Scale(luma, output); continue; }
                if (_picture.IsMonochrome)
                {
                    Scale(luma, r);
                    Interleave(r, r, r, output, channels);
                    continue;
                }
                ReadOnlySpan<ushort> u = ChromaRow(_picture, 1, line, _upsampling, chroma.AsSpan(0, stride)), v = ChromaRow(_picture, 2, line, _upsampling, chroma.AsSpan(stride, stride));
                u = u.Slice(sourceX, width);
                v = v.Slice(sourceX, width);
                if (_identity) Identity(luma, u, v, r, g, b);
                else Matrix(luma, u, v, r, g, b);
                Interleave(r, g, b, output, channels);
            }
            ArrayPool<ushort>.Shared.Return(chroma);
            ArrayPool<float>.Shared.Return(rows);
        });
    }

    private void Scale(ReadOnlySpan<ushort> source, Span<float> target)
    {
        target = target[..source.Length];
        int i = 0;
        for (; i <= source.Length - 16; i += 16)
        {
            (Vector256<uint> a, Vector256<uint> b) = Vector256.Widen(Vector256.Create(source.Slice(i, 16)));
            Span<float> t = target.Slice(i, 16);
            ToQuantum(Vector256.ConvertToSingle(a.AsInt32())).CopyTo(t);
            ToQuantum(Vector256.ConvertToSingle(b.AsInt32())).CopyTo(t[8..]);
        }
        for (; i < source.Length; i++) target[i] = ToQuantum(source[i]);
    }

    private void Matrix(ReadOnlySpan<ushort> luma, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v, Span<float> r, Span<float> g, Span<float> b)
    {
        int n = luma.Length, i = 0;
        u = u[..n]; v = v[..n]; r = r[..n]; g = g[..n]; b = b[..n];
        // For YCgCo, Cb holds Cg and Cr holds Co: red and blue also lose Cg.
        float cross = IsYCgCo ? -1 : 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= n - 8; i += 8)
            {
                Vector256<float> y = (Load(luma, i) - Vector256.Create(_offset)) * _scale;
                Vector256<float> cb = (Load(u, i) - Vector256.Create(_center)) * _scaleC, cr = (Load(v, i) - Vector256.Create(_center)) * _scaleC;
                Vector256<float> red = y + _red * cr, green = y + _greenU * cb + _greenV * cr, blue = y + _blue * cb;
                if (cross != 0) (red, blue) = (y - cb + cr, y - cb - cr);
                Finish(red).CopyTo(r.Slice(i, 8));
                Finish(green).CopyTo(g.Slice(i, 8));
                Finish(blue).CopyTo(b.Slice(i, 8));
            }
        }
        for (; i < n; i++)
        {
            float y = (luma[i] - _offset) * _scale, cb = (u[i] - _center) * _scaleC, cr = (v[i] - _center) * _scaleC;
            r[i] = Finish(cross != 0 ? y - cb + cr : y + _red * cr);
            g[i] = Finish(y + _greenU * cb + _greenV * cr);
            b[i] = Finish(cross != 0 ? y - cb - cr : y + _blue * cb);
        }
    }

    private void Identity(ReadOnlySpan<ushort> luma, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v, Span<float> r, Span<float> g, Span<float> b)
    {
        for (int i = 0; i < luma.Length; i++)
        {
            r[i] = Finish((v[i] - _center) * _scaleC);
            g[i] = Finish((luma[i] - _offset) * _scale);
            b[i] = Finish((u[i] - _center) * _scaleC);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<ushort> s, int i)
        => Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.Create(s.Slice(i, 8)).ToVector256()).AsInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<float> Finish(Vector256<float> v)
        => ToQuantum(Vector256.Min(Vector256.Max(Vector256.Floor(v + Vector256.Create(0.5f)), Vector256<float>.Zero), Vector256.Create(_max)));

    private float Finish(float v) => ToQuantum(MathF.Min(MathF.Max(MathF.Floor(v + 0.5f), 0), _max));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector256<float> ToQuantum(Vector256<float> v) => Vector256.FusedMultiplyAdd(v, Vector256.Create(_quantum), v * _quantumLow);

    private float ToQuantum(float v) => MathF.FusedMultiplyAdd(v, _quantum, v * _quantumLow);

    /// <summary>What the scratch row of <see cref="ChromaRow"/> has to be longer than the picture.</summary>
    public const int RowSlack = 16;

    /// <summary>A row of chroma at the full width of the picture.</summary>
    public static ReadOnlySpan<ushort> ChromaRow(YuvPicture p, int plane, int y, ChromaUpsampling upsampling, Span<ushort> scratch)
    {
        if (p.Chroma == ChromaFormat.Yuv444) return p.Row(plane, y);
        ReadOnlySpan<ushort> near = p.Row(plane, y >> p.ShiftY);
        if (upsampling == ChromaUpsampling.Bilinear)
        {
            if (p.Chroma == ChromaFormat.Yuv422) Bilinear(near, near, scratch, p.Width);
            else Bilinear420(p, plane, y, near, scratch);
            return scratch;
        }
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= near.Length - 8; i += 8)
            {
                Vector128<ushort> c = Vector128.Create(near.Slice(i, 8));
                Vector256<uint> w = Vector256.WidenLower(c.ToVector256());
                // The scratch row is longer than the picture, so that a last pair may be written whole.
                (w | w << 16).AsUInt16().CopyTo(scratch.Slice(2 * i, 16));
            }
        }
        for (; i < near.Length; i++) scratch[2 * i] = scratch[2 * i + 1] = near[i];
        return scratch;
    }

    /// <summary>
    /// Samples between the chroma centres: 9/16, 3/16, 3/16, 1/16 of the four nearest ones; beyond the outermost centres the
    /// nearest are repeated.
    /// </summary>
    private static void Bilinear(ReadOnlySpan<ushort> near, ReadOnlySpan<ushort> far, Span<ushort> row, int width)
    {
        far = far[..near.Length];
        for (int x = 0; x < width; x++)
        {
            int c = x >> 1, d = Math.Clamp((x & 1) == 0 ? c - 1 : c + 1, 0, near.Length - 1);
            // With near == far these are the weights 3 and 1 with their usual rounding.
            row[x] = (ushort)(9 * near[c] + 3 * near[d] + 3 * far[c] + far[d] + 8 >> 4);
        }
    }

    private static void Bilinear420(YuvPicture p, int plane, int y, ReadOnlySpan<ushort> near, Span<ushort> row)
    {
        int width = p.Width, height = p.Height, other = Math.Clamp((y & 1) == 0 ? (y >> 1) - 1 : (y >> 1) + 1, 0, p.ChromaHeight - 1);
        ReadOnlySpan<ushort> far = p.Row(plane, other);
        // Along the four edges the original takes the pairs from half their position. Kept, so that the output is the same.
        if (y == 0 || y == height - 1 && (height & 1) == 0)
        {
            for (int x = 0; x < width - 1; x++) row[x] = EdgeValue(near, x);
            row[width - 1] = (width & 1) == 0 ? near[^1] : EdgeValue(near, width - 1);
            return;
        }
        Bilinear(near, far, row, width);
        row[0] = Side(0);
        if ((width & 1) == 0) row[width - 1] = Side(p.ChromaWidth - 1);

        ushort Side(int c)
        {
            if (y == height - 1 && (height & 1) == 0) return p.Row(plane, p.ChromaHeight - 1)[c];
            int i = y - 1 >> 2;
            int a = p.Row(plane, i)[c], b = p.Row(plane, Math.Min(i + 1, p.ChromaHeight - 1))[c];
            return (ushort)((y & 1) != 0 ? 3 * a + b + 2 >> 2 : a + 3 * b + 2 >> 2);
        }

        static ushort EdgeValue(ReadOnlySpan<ushort> line, int x)
        {
            if (x == 0) return line[0];
            int i = x - 1 >> 2, a = line[i], b = line[Math.Min(i + 1, line.Length - 1)];
            return (ushort)((x & 1) != 0 ? 3 * a + b + 2 >> 2 : a + 3 * b + 2 >> 2);
        }
    }

    private static void Interleave(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<float> output, int channels)
    {
        int n = r.Length, i = 0;
        g = g[..n];
        b = b[..n];
        if (channels == 3)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<int> second = Vector256.Create(0, -1, 0, 0, -1, 0, 0, -1), third = Vector256.Create(0, 0, -1, 0, 0, -1, 0, 0);
                for (; i <= n - 8; i += 8)
                {
                    // Each vector takes its samples from fixed places: r0 g0 b0 r1 g1 b1 r2 g2 | b2 r3 ... | g5 b5 r6 ...
                    Vector256<float> x = Vector256.Shuffle(Vector256.Create(r.Slice(i, 8)), Vector256.Create(0, 3, 6, 1, 4, 7, 2, 5));
                    Vector256<float> y = Vector256.Shuffle(Vector256.Create(g.Slice(i, 8)), Vector256.Create(5, 0, 3, 6, 1, 4, 7, 2));
                    Vector256<float> z = Vector256.Shuffle(Vector256.Create(b.Slice(i, 8)), Vector256.Create(2, 5, 0, 3, 6, 1, 4, 7));
                    Vector256<float> s = second.AsSingle(), t = third.AsSingle();
                    Span<float> o = output.Slice(i * 3, 24);
                    Vector256.ConditionalSelect(t, z, Vector256.ConditionalSelect(s, y, x)).CopyTo(o);
                    Vector256.ConditionalSelect(t, y, Vector256.ConditionalSelect(s, x, z)).CopyTo(o[8..]);
                    Vector256.ConditionalSelect(t, x, Vector256.ConditionalSelect(s, z, y)).CopyTo(o[16..]);
                }
            }
            for (; i < n; i++)
            {
                output[3 * i + 2] = b[i];
                output[3 * i + 1] = g[i];
                output[3 * i] = r[i];
            }
            return;
        }
        if (Sse.IsSupported)
        {
            Vector128<float> opaque = Vector128.Create(Quantum.Opaque);
            for (; i <= n - 4; i += 4)
            {
                Vector128<float> x = Vector128.Create(r.Slice(i, 4)), y = Vector128.Create(g.Slice(i, 4)), z = Vector128.Create(b.Slice(i, 4));
                Vector128<float> rg = Sse.UnpackLow(x, y), ba = Sse.UnpackLow(z, opaque), rgh = Sse.UnpackHigh(x, y), bah = Sse.UnpackHigh(z, opaque);
                Span<float> o = output.Slice(i * 4, 16);
                Sse.MoveLowToHigh(rg, ba).CopyTo(o);
                Sse.MoveHighToLow(ba, rg).CopyTo(o[4..]);
                Sse.MoveLowToHigh(rgh, bah).CopyTo(o[8..]);
                Sse.MoveHighToLow(bah, rgh).CopyTo(o[12..]);
            }
        }
        for (; i < n; i++)
        {
            output[4 * i + 3] = Quantum.Opaque;
            output[4 * i + 2] = b[i];
            output[4 * i + 1] = g[i];
            output[4 * i] = r[i];
        }
    }
}
