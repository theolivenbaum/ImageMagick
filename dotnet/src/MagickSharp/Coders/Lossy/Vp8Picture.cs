using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The 4:2:0 planes the VP8 encoder works on, extended to whole macroblocks by repeating the borders; port of
/// enc/picture_csp_enc.c, the lossy part of enc/picture_tools_enc.c, and sharpyuv.
/// </summary>
internal sealed class Vp8Picture : IDisposable
{
    internal readonly int Width, Height, MbWidth, MbHeight;
    internal readonly byte[] Y, U, V;
    /// <summary>One byte per pixel, not extended; null for opaque images.</summary>
    internal readonly byte[]? Alpha;

    internal int Stride => MbWidth * 16;
    internal int ChromaStride => MbWidth * 8;

    /// <summary>Linear light of a byte, 0..4095.</summary>
    private static readonly ushort[] ToLinear = CreateToLinear();
    /// <summary>Four times the byte of a sum of four linear values.</summary>
    private static readonly ushort[] FromLinear = CreateFromLinear();

    private static ushort[] CreateToLinear()
    {
        ushort[] table = new ushort[256];
        for (int v = 0; v < 256; v++) table[v] = (ushort)(Math.Pow(1.0 / 255 * v, 0.80) * 4095 + 0.5);
        return table;
    }

    private static ushort[] CreateFromLinear()
    {
        int[] steps = new int[33];
        for (int v = 0; v < 33; v++) steps[v] = (int)(255 * Math.Pow(128.0 / 4095 * v, 1 / 0.80) + 0.5);
        ushort[] table = new ushort[4 * 4095 + 1];
        for (int v = 0; v < table.Length; v++)
        {
            int x = v & 511;
            table[v] = (ushort)((steps[(v >> 9) + 1] * x + steps[v >> 9] * (512 - x) + 64) >> 7);
        }
        return table;
    }

    internal Vp8Picture(uint[] argb, int width, int height, bool alpha, WebPConfig config)
    {
        (Width, Height, MbWidth, MbHeight) = (width, height, (width + 15) >> 4, (height + 15) >> 4);
        Y = ArrayPool<byte>.Shared.Rent(MbWidth * MbHeight * 256);
        U = ArrayPool<byte>.Shared.Rent(MbWidth * MbHeight * 64);
        V = ArrayPool<byte>.Shared.Rent(MbWidth * MbHeight * 64);
        int rows = (height + 1) / 2;
        if (alpha)
        {
            byte[] plane = Alpha = ArrayPool<byte>.Shared.Rent(width * height);
            RowParallel.For(height, width, y => ExtractAlpha(argb.AsSpan(y * width, width), plane.AsSpan(y * width, width)));
        }
        bool sharp = config.SharpYuv || (config.Preprocessing & 4) != 0;
        if (sharp && width >= 4 && height >= 4) ConvertSharp(argb);
        else if (!sharp && (config.Preprocessing & 2) != 0)
        {
            float x = config.Quality / 100, x2 = x * x;
            ConvertDithered(argb, 1 + (0.5f - 1) * x2 * x2);
        }
        else
            RowParallel.ForRange(rows, width * 8L, (from, to) =>
            {
                ushort[] rgb = ArrayPool<ushort>.Shared.Rent((width + 1) / 2 * 3);
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<uint> first = argb.AsSpan(2 * y * width, width);
                    ReadOnlySpan<uint> second = 2 * y + 1 < height ? argb.AsSpan((2 * y + 1) * width, width) : first;
                    ConvertLuma(first, Y.AsSpan(2 * y * Stride, width));
                    if (2 * y + 1 < height) ConvertLuma(second, Y.AsSpan((2 * y + 1) * Stride, width));
                    Average(first, second, rgb);
                    ConvertChroma(rgb, U.AsSpan(y * ChromaStride, (width + 1) / 2), V.AsSpan(y * ChromaStride, (width + 1) / 2));
                }
                ArrayPool<ushort>.Shared.Return(rgb);
            });
        if (alpha && !config.Exact) CleanTransparentAreas();
        Extend(Y, Stride, width, height, MbHeight * 16);
        Extend(U, ChromaStride, (width + 1) / 2, rows, MbHeight * 8);
        Extend(V, ChromaStride, (width + 1) / 2, rows, MbHeight * 8);
    }

    private static void ExtractAlpha(ReadOnlySpan<uint> argb, Span<byte> alpha)
    {
        for (int i = 0; i < alpha.Length; i++) alpha[i] = (byte)(argb[i] >> 24);
    }

    private static void Extend(byte[] plane, int stride, int width, int height, int allRows)
    {
        if (width < stride)
            for (int y = 0; y < height; y++) plane.AsSpan(y * stride + width, stride - width).Fill(plane[y * stride + width - 1]);
        for (int y = height; y < allRows; y++) plane.AsSpan((height - 1) * stride, stride).CopyTo(plane.AsSpan(y * stride));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Luma(int r, int g, int b, int rounding) => (16839 * r + 33059 * g + 6420 * b + rounding + (16 << 16)) >> 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Chroma(int value, int rounding) => (byte)Math.Clamp((value + rounding + (128 << 18)) >> 18, 0, 255);

    private static void ConvertLuma(ReadOnlySpan<uint> argb, Span<byte> y)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<int> r = Vector256.Create(16839), g = Vector256.Create(33059), b = Vector256.Create(6420);
            Vector256<int> mask = Vector256.Create(255), start = Vector256.Create((1 << 15) + (16 << 16));
            for (; x <= y.Length - 16; x += 16)
            {
                Vector256<int> low = Convert(Vector256.Create(argb.Slice(x, 8)).AsInt32()), high = Convert(Vector256.Create(argb.Slice(x + 8, 8)).AsInt32());
                CodecSimd.ClampToBytes(Vector256.Narrow(low, high)).CopyTo(y.Slice(x, 16));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Vector256<int> Convert(Vector256<int> p) => ((p >> 16 & mask) * r + (p >> 8 & mask) * g + (p & mask) * b + start) >> 16;
        }
        for (; x < y.Length; x++)
        {
            uint p = argb[x];
            y[x] = (byte)Luma((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255), 1 << 15);
        }
    }

    /// <summary>Averages of 2x2 pixels in linear light, weighted by alpha; four times the byte value.</summary>
    private static void Average(ReadOnlySpan<uint> first, ReadOnlySpan<uint> second, Span<ushort> rgb)
    {
        int width = first.Length;
        second = second[..width];
        ReadOnlySpan<ushort> linear = ToLinear.AsSpan(0, 256), gamma = FromLinear;
        for (int x = 0, i = 0; x < width; x += 2, i += 3)
        {
            int right = Math.Min(x + 1, width - 1);
            uint a = first[x], b = first[right], c = second[x], d = second[right];
            Span<ushort> t = rgb.Slice(i, 3);
            uint both = a & b & c & d, any = a | b | c | d;
            if (both >= 0xFF000000 || any < 0x1000000)
            {
                t[0] = gamma[linear[(byte)(a >> 16)] + linear[(byte)(b >> 16)] + linear[(byte)(c >> 16)] + linear[(byte)(d >> 16)]];
                t[1] = gamma[linear[(byte)(a >> 8)] + linear[(byte)(b >> 8)] + linear[(byte)(c >> 8)] + linear[(byte)(d >> 8)]];
                t[2] = gamma[linear[(byte)a] + linear[(byte)b] + linear[(byte)c] + linear[(byte)d]];
                continue;
            }
            uint wa = a >> 24, wb = b >> 24, wc = c >> 24, wd = d >> 24, inverse = (1u << 19) / (wa + wb + wc + wd);
            for (int k = 0; k < 3; k++)
            {
                int shift = 16 - 8 * k;
                uint sum = wa * linear[(byte)(a >> shift)] + wb * linear[(byte)(b >> shift)] + wc * linear[(byte)(c >> shift)] + wd * linear[(byte)(d >> shift)];
                t[k] = gamma[(int)(sum * inverse >> 17)];
            }
        }
    }

    private static void ConvertChroma(ReadOnlySpan<ushort> rgb, Span<byte> u, Span<byte> v)
    {
        v = v[..u.Length];
        for (int x = 0; x < u.Length; x++)
        {
            ReadOnlySpan<ushort> p = rgb.Slice(x * 3, 3);
            u[x] = Chroma(-9719 * p[0] - 19081 * p[1] + 28800 * p[2], 1 << 17);
            v[x] = Chroma(28800 * p[0] - 24116 * p[1] - 4684 * p[2], 1 << 17);
        }
    }

    // ---- Dithering ----

    private sealed class Dither(float strength)
    {
        private readonly uint[] _state = Vp8EncoderTables.RandomSeeds.ToArray();
        private readonly int _amplitude = strength > 1 ? 256 : (int)(256 * strength);
        private int _first, _second = 31;

        internal int Next(int bits)
        {
            int difference = (int)(_state[_first] - _state[_second]);
            if (difference < 0) difference += int.MinValue;
            _state[_first] = (uint)difference;
            if (++_first == _state.Length) _first = 0;
            if (++_second == _state.Length) _second = 0;
            difference = difference << 1 >> (32 - bits);
            return ((difference * _amplitude) >> 8) + (1 << (bits - 1));
        }
    }

    private void ConvertDithered(uint[] argb, float strength)
    {
        Dither random = new(strength);
        ushort[] rgb = new ushort[(Width + 1) / 2 * 3];
        for (int y = 0; y < Height; y += 2)
        {
            for (int row = y; row < Math.Min(y + 2, Height); row++)
                for (int x = 0; x < Width; x++)
                {
                    uint p = argb[row * Width + x];
                    Y[row * Stride + x] = (byte)Luma((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255), random.Next(16));
                }
            Average(argb.AsSpan(y * Width, Width), argb.AsSpan(Math.Min(y + 1, Height - 1) * Width, Width), rgb);
            for (int x = 0, at = y / 2 * ChromaStride; x < (Width + 1) / 2; x++)
            {
                ReadOnlySpan<ushort> p = rgb.AsSpan(x * 3, 3);
                U[at + x] = Chroma(-9719 * p[0] - 19081 * p[1] + 28800 * p[2], random.Next(18));
                V[at + x] = Chroma(28800 * p[0] - 24116 * p[1] - 4684 * p[2], random.Next(18));
            }
        }
    }

    // ---- Transparent areas ----

    /// <summary>WebPCleanupTransparentArea: evens out what alpha hides.</summary>
    private void CleanTransparentAreas()
    {
        const int Size = 8;
        for (int y = 0; y < Height; y += Size)
        {
            int rows = Math.Min(Height - y, Size);
            (byte Y, byte U, byte V)? fill = null;
            for (int x = 0; x < Width; x += Size)
            {
                int columns = Math.Min(Width - x, Size);
                bool hidden = Smooth(x, y, columns, rows);
                if (rows < Size || columns < Size) continue;
                if (!hidden)
                {
                    fill = null;
                    continue;
                }
                int at = y * Stride + x, chroma = y / 2 * ChromaStride + x / 2;
                fill ??= (Y[at], U[chroma], V[chroma]);
                for (int i = 0; i < 8; i++) Y.AsSpan(at + i * Stride, 8).Fill(fill.Value.Y);
                for (int i = 0; i < 4; i++)
                {
                    U.AsSpan(chroma + i * ChromaStride, 4).Fill(fill.Value.U);
                    V.AsSpan(chroma + i * ChromaStride, 4).Fill(fill.Value.V);
                }
            }
        }
    }

    /// <summary>Gives hidden pixels the average of the visible ones; true when all are hidden.</summary>
    private bool Smooth(int left, int top, int columns, int rows)
    {
        int sum = 0, count = 0;
        for (int y = top; y < top + rows; y++)
            for (int x = left; x < left + columns; x++)
                if (Alpha![y * Width + x] != 0)
                {
                    count++;
                    sum += Y[y * Stride + x];
                }
        if (count == 0) return true;
        if (count == rows * columns) return false;
        byte average = (byte)(sum / count);
        for (int y = top; y < top + rows; y++)
            for (int x = left; x < left + columns; x++)
                if (Alpha![y * Width + x] == 0) Y[y * Stride + x] = average;
        return false;
    }

    // ---- Sharp conversion ----

    /// <summary>Iterative conversion that keeps the luma of the upsampled result close to that of the source.</summary>
    private void ConvertSharp(uint[] argb)
    {
        const int Max = 1023;
        int w = (Width + 1) & ~1, h = (Height + 1) & ~1, uvWidth = w / 2, uvHeight = h / 2;
        (uint[] toLinear, uint[] toGamma) = SharpTables();
        ushort[] bestY = new ushort[w * h], targetY = new ushort[w * h];
        short[] bestUv = new short[uvWidth * 3 * uvHeight], targetUv = new short[uvWidth * 3 * uvHeight];
        ushort[] pair = new ushort[w * 6], newY = new ushort[w * 2];
        short[] newUv = new short[uvWidth * 3];

        for (int y = 0; y < h; y += 2)
        {
            for (int k = 0; k < 2; k++)
            {
                Span<ushort> row = pair.AsSpan(k * 3 * w, 3 * w);
                ReadOnlySpan<uint> source = argb.AsSpan(Math.Min(y + k, Height - 1) * Width, Width);
                for (int x = 0; x < w; x++)
                {
                    uint p = source[Math.Min(x, Width - 1)];
                    row[x] = (ushort)((p >> 16 & 255) << 2);
                    row[w + x] = (ushort)((p >> 8 & 255) << 2);
                    row[2 * w + x] = (ushort)((p & 255) << 2);
                }
                for (int x = 0; x < w; x++) bestY[(y + k) * w + x] = (ushort)Gray(row[x], row[w + x], row[2 * w + x]);
                UpdateLuma(row, targetY.AsSpan((y + k) * w, w));
            }
            UpdateChroma(targetUv.AsSpan(y / 2 * 3 * uvWidth, 3 * uvWidth));
        }
        targetUv.CopyTo(bestUv, 0);

        ulong previous = ulong.MaxValue, threshold = (ulong)(3.0 * w * h);
        for (int pass = 0; pass < 4; pass++)
        {
            ulong difference = 0;
            for (int y = 0; y < uvHeight; y++)
            {
                int at = y * 3 * uvWidth;
                // The row above already has this pass's changes, as in the original.
                int above = y > 0 ? at - 3 * uvWidth : at, below = y < uvHeight - 1 ? at + 3 * uvWidth : at;
                for (int k = 0; k < 2; k++)
                    for (int c = 0; c < 3; c++)
                        Interpolate(bestUv.AsSpan(at + c * uvWidth, uvWidth), bestUv.AsSpan((k == 0 ? above : below) + c * uvWidth, uvWidth),
                            bestY.AsSpan((2 * y + k) * w, w), pair.AsSpan((k * 3 + c) * w, w));
                UpdateLuma(pair.AsSpan(0, 3 * w), newY.AsSpan(0, w));
                UpdateLuma(pair.AsSpan(3 * w, 3 * w), newY.AsSpan(w, w));
                UpdateChroma(newUv);
                for (int i = 0, t = 2 * y * w; i < 2 * w; i++)
                {
                    int d = targetY[t + i] - newY[i];
                    bestY[t + i] = (ushort)Math.Clamp(bestY[t + i] + d, 0, Max);
                    difference += (ulong)Math.Abs(d);
                }
                for (int i = 0; i < 3 * uvWidth; i++) bestUv[at + i] += (short)(targetUv[at + i] - newUv[i]);
            }
            if (pass > 0 && (difference < threshold || difference > previous)) break;
            previous = difference;
        }

        for (int y = 0; y < Height; y++)
            for (int x = 0, at = y / 2 * 3 * uvWidth; x < Width; x++)
            {
                int white = bestY[y * w + x], i = at + x / 2;
                Y[y * Stride + x] = (byte)Math.Clamp((16839 * (bestUv[i] + white) + 33059 * (bestUv[i + uvWidth] + white) + 6420 * (bestUv[i + 2 * uvWidth] + white)
                    + (16 << 18) + (1 << 17)) >> 18, 0, 255);
            }
        for (int y = 0; y < uvHeight; y++)
            for (int x = 0; x < uvWidth; x++)
            {
                int i = y * 3 * uvWidth + x, r = bestUv[i], g = bestUv[i + uvWidth], b = bestUv[i + 2 * uvWidth];
                U[y * ChromaStride + x] = Chroma(-9719 * r - 19081 * g + 28800 * b, 1 << 17);
                V[y * ChromaStride + x] = Chroma(28800 * r - 24116 * g - 4684 * b, 1 << 17);
            }

        static int Gray(long r, long g, long b) => (int)((13933 * r + 46871 * g + 4732 * b + (1 << 15)) >> 16);

        uint Gamma(uint linear)
        {
            uint at = linear >> 7, x = linear & 127, v0 = toGamma[at] >> 6, v1 = toGamma[at + 1] >> 6;
            return (ushort)(v0 + (((v1 - v0) * x + 64) >> 7));
        }

        void UpdateLuma(ReadOnlySpan<ushort> rgb, Span<ushort> luma)
        {
            for (int x = 0; x < luma.Length; x++) luma[x] = (ushort)Gamma((uint)Gray(toLinear[rgb[x]], toLinear[rgb[w + x]], toLinear[rgb[2 * w + x]]));
        }

        void UpdateChroma(Span<short> uv)
        {
            for (int x = 0; x < uvWidth; x++)
            {
                int r = Down(2 * x), g = Down(w + 2 * x), b = Down(2 * w + 2 * x), white = Gray(r, g, b);
                uv[x] = (short)(r - white);
                uv[uvWidth + x] = (short)(g - white);
                uv[2 * uvWidth + x] = (short)(b - white);
            }

            int Down(int i) => (int)Gamma((toLinear[pair[i]] + toLinear[pair[i + 1]] + toLinear[pair[3 * w + i]] + toLinear[pair[3 * w + i + 1]] + 2) >> 2);
        }

        static void Interpolate(ReadOnlySpan<short> near, ReadOnlySpan<short> far, ReadOnlySpan<ushort> luma, Span<ushort> target)
        {
            int n = near.Length;
            target[0] = Clip(luma[0] + ((near[0] * 3 + far[0] + 2) >> 2));
            for (int i = 0; i < n - 1; i++)
            {
                target[2 * i + 1] = Clip(luma[2 * i + 1] + ((near[i] * 9 + near[i + 1] * 3 + far[i] * 3 + far[i + 1] + 8) >> 4));
                target[2 * i + 2] = Clip(luma[2 * i + 2] + ((near[i + 1] * 9 + near[i] * 3 + far[i + 1] * 3 + far[i] + 8) >> 4));
            }
            target[2 * n - 1] = Clip(luma[2 * n - 1] + ((near[n - 1] * 3 + far[n - 1] + 2) >> 2));

            static ushort Clip(int v) => (ushort)Math.Clamp(v, 0, Max);
        }
    }

    private static (uint[] ToLinear, uint[] ToGamma) SharpTables()
    {
        const double A = 0.09929682680944, Threshold = 0.018053968510807, Power = 1 / 0.45;
        uint[] linear = new uint[1024], gamma = new uint[514];
        for (int v = 0; v < linear.Length; v++)
        {
            double g = 1.0 / 1024 * v;
            linear[v] = (uint)((g <= Threshold * 4.5 ? g / 4.5 : Math.Pow(1 / (1 + A) * (g + A), Power)) * 65536 + 0.5);
        }
        for (int v = 0; v <= 512; v++)
        {
            double g = 1.0 / 512 * v;
            gamma[v] = (uint)(65536 * (g <= Threshold ? 4.5 * g : (1 + A) * Math.Pow(g, 1 / Power) - A) + 0.5);
        }
        gamma[513] = gamma[512];
        return (linear, gamma);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(Y);
        ArrayPool<byte>.Shared.Return(U);
        ArrayPool<byte>.Shared.Return(V);
        if (Alpha != null) ArrayPool<byte>.Shared.Return(Alpha);
    }
}
