using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>The transforms that prepare an image for entropy coding: port of enc/predictor_enc.c and near_lossless_enc.c.</summary>
internal static class Vp8LTransforms
{
    private const uint Black = 0xFF000000;

    internal static int Tiles(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    internal static void SubtractGreen(uint[] argb, int size) => RowParallel.ForRange((size + 4095) / 4096, 4096, (from, to) =>
    {
        Span<uint> p = argb.AsSpan(0, size)[(from * 4096)..Math.Min(to * 4096, size)];
        int x = 0;
        for (; x <= p.Length - 16; x += 16)
        {
            Vector512<uint> v = Vector512.Create(p.Slice(x, 16)), green = v >> 8 & Vector512.Create(0xFFu);
            (v.AsByte() - (green | green << 16).AsByte()).AsUInt32().CopyTo(p.Slice(x, 16));
        }
        for (; x < p.Length; x++)
        {
            uint green = p[x] >> 8 & 0xFF;
            p[x] = Subtract(p[x], green << 16 | green);
        }
    });

    internal static uint Subtract(uint a, uint b)
        => (0x00FF00FF + (a & 0xFF00FF00) - (b & 0xFF00FF00) & 0xFF00FF00) | (0xFF00FF00 + (a & 0xFF00FF) - (b & 0xFF00FF) & 0xFF00FF);

    private static uint Add(uint a, uint b)
        => ((a & 0xFF00FF00) + (b & 0xFF00FF00) & 0xFF00FF00) | ((a & 0xFF00FF) + (b & 0xFF00FF) & 0xFF00FF);

    // ---- Prediction ----

    private interface IPredictor
    {
        static abstract Vector512<byte> Predict(Vector512<byte> left, Vector512<byte> above, Vector512<byte> aboveRight, Vector512<byte> aboveLeft);
    }

    private static Vector512<byte> Average(Vector512<byte> a, Vector512<byte> b)
        => (a & b) + (((a ^ b) & Vector512.Create((byte)0xFE)).AsUInt16() >> 1).AsByte();

    private static Vector512<uint> Distance(Vector512<byte> a, Vector512<byte> b)
    {
        Vector512<uint> d = (Vector512.Max(a, b) - Vector512.Min(a, b)).AsUInt32();
        d = (d & Vector512.Create(0xFF00FFu)) + (d >> 8 & Vector512.Create(0xFF00FFu));
        return (d & Vector512.Create(0xFFFFu)) + (d >> 16);
    }

    private static Vector512<byte> Half(Vector512<byte> v) => (v.AsUInt16() >> 1).AsByte() & Vector512.Create((byte)0x7F);

    private readonly struct P0 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Vector512.Create(Black).AsByte(); }
    private readonly struct P1 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => l; }
    private readonly struct P2 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => t; }
    private readonly struct P3 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => r; }
    private readonly struct P4 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => c; }
    private readonly struct P5 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(Average(l, r), t); }
    private readonly struct P6 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(l, c); }
    private readonly struct P7 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(l, t); }
    private readonly struct P8 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(c, t); }
    private readonly struct P9 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(t, r); }
    private readonly struct P10 : IPredictor { public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c) => Average(Average(l, c), Average(t, r)); }
    private readonly struct P11 : IPredictor
    {
        // The neighbour whose colour is nearer to left + above - aboveLeft.
        public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c)
            => Vector512.ConditionalSelect(Vector512.LessThanOrEqual(Distance(l, c).AsInt32(), Distance(t, c).AsInt32()).AsByte(), t, l);
    }
    private readonly struct P12 : IPredictor
    {
        // clamp(left + above - aboveLeft)
        public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c)
        {
            Vector512<byte> high = Vector512.Max(l, t), low = Vector512.Min(l, t);
            return Vector512.AddSaturate(Vector512.SubtractSaturate(high, Vector512.SubtractSaturate(c, low)), Vector512.SubtractSaturate(low, c));
        }
    }
    private readonly struct P13 : IPredictor
    {
        // clamp(a + (a - aboveLeft) / 2) with the average a
        public static Vector512<byte> Predict(Vector512<byte> l, Vector512<byte> t, Vector512<byte> r, Vector512<byte> c)
        {
            Vector512<byte> a = Average(l, t);
            return Vector512.SubtractSaturate(Vector512.AddSaturate(a, Half(Vector512.SubtractSaturate(a, c))), Half(Vector512.SubtractSaturate(c, a)));
        }
    }

    private static uint Predict(int mode, uint left, uint above, uint aboveRight, uint aboveLeft)
    {
        Vector512<byte> l = Vector512.CreateScalar(left).AsByte(), t = Vector512.CreateScalar(above).AsByte();
        Vector512<byte> r = Vector512.CreateScalar(aboveRight).AsByte(), c = Vector512.CreateScalar(aboveLeft).AsByte();
        return (mode switch
        {
            0 => P0.Predict(l, t, r, c),
            1 => l,
            2 => t,
            3 => r,
            4 => c,
            5 => P5.Predict(l, t, r, c),
            6 => P6.Predict(l, t, r, c),
            7 => P7.Predict(l, t, r, c),
            8 => P8.Predict(l, t, r, c),
            9 => P9.Predict(l, t, r, c),
            10 => P10.Predict(l, t, r, c),
            11 => P11.Predict(l, t, r, c),
            12 => P12.Predict(l, t, r, c),
            _ => P13.Predict(l, t, r, c),
        }).AsUInt32().ToScalar();
    }

    /// <summary>Residuals of count pixels from position at; those in the first row and column are not for this.</summary>
    private static void Residuals<T>(ReadOnlySpan<uint> argb, int width, int at, Span<uint> output) where T : IPredictor
    {
        ReadOnlySpan<uint> current = argb.Slice(at, output.Length), left = argb.Slice(at - 1, output.Length);
        ReadOnlySpan<uint> above = argb.Slice(at - width - 1, output.Length + 2);
        int x = 0;
        for (; x <= output.Length - 16; x += 16)
            Step(current.Slice(x, 16), left.Slice(x, 16), above.Slice(x, 18), output.Slice(x, 16));
        if (x == output.Length) return;
        int rest = output.Length - x;
        Span<uint> c = stackalloc uint[16], l = stackalloc uint[16], a = stackalloc uint[18], o = stackalloc uint[16];
        current[x..].CopyTo(c);
        left[x..].CopyTo(l);
        above[x..].CopyTo(a);
        Step(c, l, a, o);
        o[..rest].CopyTo(output[x..]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Step(ReadOnlySpan<uint> current, ReadOnlySpan<uint> left, ReadOnlySpan<uint> above, Span<uint> output)
        {
            Vector512<byte> p = T.Predict(Vector512.Create(left).AsByte(), Vector512.Create(above.Slice(1, 16)).AsByte(),
                Vector512.Create(above.Slice(2, 16)).AsByte(), Vector512.Create(above[..16]).AsByte());
            (Vector512.Create(current).AsByte() - p).AsUInt32().CopyTo(output);
        }
    }

    private static void Residuals(int mode, ReadOnlySpan<uint> argb, int width, int x, int y, Span<uint> output)
    {
        int at = y * width + x;
        if (x == 0)
        {
            output[0] = Subtract(argb[at], y == 0 ? Black : argb[at - width]);
            output = output[1..];
            at++;
        }
        if (output.IsEmpty) return;
        if (y == 0)
        {
            for (int i = 0; i < output.Length; i++) output[i] = Subtract(argb[at + i], argb[at + i - 1]);
            return;
        }
        switch (mode)
        {
            case 0: Residuals<P0>(argb, width, at, output); break;
            case 1: Residuals<P1>(argb, width, at, output); break;
            case 2: Residuals<P2>(argb, width, at, output); break;
            case 3: Residuals<P3>(argb, width, at, output); break;
            case 4: Residuals<P4>(argb, width, at, output); break;
            case 5: Residuals<P5>(argb, width, at, output); break;
            case 6: Residuals<P6>(argb, width, at, output); break;
            case 7: Residuals<P7>(argb, width, at, output); break;
            case 8: Residuals<P8>(argb, width, at, output); break;
            case 9: Residuals<P9>(argb, width, at, output); break;
            case 10: Residuals<P10>(argb, width, at, output); break;
            case 11: Residuals<P11>(argb, width, at, output); break;
            case 12: Residuals<P12>(argb, width, at, output); break;
            default: Residuals<P13>(argb, width, at, output); break;
        }
    }

    /// <summary>
    /// Residuals where the pixel values may change: transparent pixels take the predicted colour, and near-lossless
    /// coding rounds the residuals. Rows have width + 1 entries, the last is the first pixel of the row below.
    /// </summary>
    private readonly ref struct LossyRows(int width, int height, int quantization, bool exact, bool subtractedGreen)
    {
        internal void Residuals(int mode, Span<uint> above, Span<uint> current, ReadOnlySpan<byte> differences, int x, int y, Span<uint> output)
        {
            for (int i = 0; i < output.Length; i++, x++)
            {
                uint prediction = y == 0 ? x == 0 ? Black : current[x - 1]
                    : x == 0 ? above[0] : Predict(mode, current[x - 1], above[x], above[x + 1], above[x - 1]);
                uint residual;
                if (quantization == 1 || mode == 0 || y == 0 || y == height - 1 || x == 0 || x == width - 1) residual = Subtract(current[x], prediction);
                else
                {
                    residual = Round(current[x], prediction, differences[x]);
                    current[x] = Add(prediction, residual);
                }
                if (!exact && (current[x] & Black) == 0)
                {
                    residual &= Black;
                    current[x] = prediction & ~Black;
                    if (x == 0 && y != 0) above[width] = current[0];
                }
                output[i] = residual;
            }
        }

        private uint Round(uint value, uint prediction, int difference)
        {
            if (difference <= 2) return Subtract(value, prediction);
            int step = quantization;
            while (step >= difference) step >>= 1;
            uint alpha = value >> 24;
            int a = alpha is 0 or 255 ? (byte)(alpha - (prediction >> 24)) : Component((int)alpha, (int)(prediction >> 24), 255, step);
            int g = Component((byte)(value >> 8), (byte)(prediction >> 8), 255, step), newGreen = 0, greenChange = 0;
            if (subtractedGreen)
            {
                newGreen = (byte)((prediction >> 8) + g);
                greenChange = (byte)(newGreen - (value >> 8));
            }
            int r = Component((byte)((value >> 16) - greenChange), (byte)(prediction >> 16), 255 - newGreen, step);
            int b = Component((byte)(value - greenChange), (byte)prediction, 255 - newGreen, step);
            return (uint)(a << 24 | r << 16 | g << 8 | b);
        }

        private static int Component(int value, int prediction, int boundary, int step)
        {
            int residual = value - prediction & 255, boundaryResidual = boundary - prediction & 255;
            int lower = residual & ~(step - 1), upper = lower + step;
            int bias = (boundary - value & 255) < boundaryResidual ? 1 : 0;
            if (residual - lower < upper - residual + bias)
                return residual > boundaryResidual && lower <= boundaryResidual ? lower + (step >> 1) : lower;
            return residual <= boundaryResidual && upper > boundaryResidual ? lower + (step >> 1) : upper & 255;
        }

        /// <summary>Largest difference of each pixel to its four neighbours.</summary>
        internal void Differences(ReadOnlySpan<uint> argb, int at, Span<byte> output)
        {
            for (int x = 1; x < output.Length - 1; x++)
            {
                uint c = Green(argb[at + x]);
                output[x] = (byte)Math.Max(Math.Max(Largest(c, Green(argb[at + x - width])), Largest(c, Green(argb[at + x + width]))),
                    Math.Max(Largest(c, Green(argb[at + x - 1])), Largest(c, Green(argb[at + x + 1]))));
            }
        }

        private uint Green(uint v)
        {
            if (!subtractedGreen) return v;
            uint green = v >> 8 & 0xFF;
            return Add(v, green << 16 | green);
        }

        private static int Largest(uint a, uint b)
        {
            Vector128<byte> x = Vector128.CreateScalar(a).AsByte(), y = Vector128.CreateScalar(b).AsByte();
            uint d = (Vector128.Max(x, y) - Vector128.Min(x, y)).AsUInt32().ToScalar();
            return (int)Math.Max(Math.Max(d >> 24, d >> 16 & 255), Math.Max(d >> 8 & 255, d & 255));
        }
    }

    private const int Modes = 14;

    /// <summary>
    /// Replaces the image by prediction residuals and returns the mode of each tile, coded as a pixel.
    /// </summary>
    internal static uint[] Predict(uint[] argb, int width, int height, int bits, bool lowEffort, int nearLossless, bool exact, bool subtractedGreen)
    {
        int tilesX = Tiles(width, bits), tilesY = Tiles(height, bits), size = width * height;
        uint[] modes = new uint[tilesX * tilesY];
        int quantization = 1 << (5 - nearLossless / 20);
        // Only fully transparent pixels change in lossless coding.
        bool direct = quantization == 1 && (exact || !HasTransparent(argb.AsSpan(0, size)));
        if (lowEffort) modes.AsSpan().Fill(Black | 11 << 8);
        else ChooseModes(argb, width, height, bits, quantization, exact, subtractedGreen, direct, tilesX, modes);

        if (direct || lowEffort)
        {
            uint[] source = ArrayPool<uint>.Shared.Rent(size);
            argb.AsSpan(0, size).CopyTo(source);
            RowParallel.For(height, width * 2, y =>
            {
                for (int x = 0; x < width; x += 1 << bits)
                {
                    int mode = (int)(modes[(y >> bits) * tilesX + (x >> bits)] >> 8 & 0xFF);
                    Residuals(mode, source.AsSpan(0, size), width, x, y, argb.AsSpan(y * width + x, Math.Min(1 << bits, width - x)));
                }
            });
            ArrayPool<uint>.Shared.Return(source);
            return modes;
        }

        uint[] above = new uint[width + 1], current = new uint[width + 1];
        byte[] differences = new byte[width], below = new byte[width];
        LossyRows rows = new(width, height, quantization, exact, subtractedGreen);
        for (int y = 0; y < height; y++)
        {
            (above, current) = (current, above);
            argb.AsSpan(y * width, y + 1 < height ? width + 1 : width).CopyTo(current);
            if (quantization > 1)
            {
                // Of the row below, while the rows around it still hold pixels.
                (differences, below) = (below, differences);
                if (y + 2 < height) rows.Differences(argb, (y + 1) * width, below);
            }
            for (int x = 0; x < width; x += 1 << bits)
            {
                int mode = (int)(modes[(y >> bits) * tilesX + (x >> bits)] >> 8 & 0xFF);
                rows.Residuals(mode, above, current, differences, x, y, argb.AsSpan(y * width + x, Math.Min(1 << bits, width - x)));
            }
        }
        return modes;
    }

    private static bool HasTransparent(ReadOnlySpan<uint> argb)
    {
        int x = 0;
        for (; x <= argb.Length - 16; x += 16)
            if (Vector512.LessThanAny(Vector512.Create(argb.Slice(x, 16)), Vector512.Create(0x1000000u))) return true;
        for (; x < argb.Length; x++) if (argb[x] < 0x1000000) return true;
        return false;
    }

    private static void ChooseModes(uint[] argb, int width, int height, int bits, int quantization, bool exact, bool subtractedGreen, bool direct, int tilesX, uint[] modes)
    {
        // The histograms of all modes of a batch of tiles are made in parallel; the choice depends on the tiles before.
        const int PerTile = Modes * 1024;
        int batch = Math.Min(8 * RowParallel.ThreadCount(modes.Length, PerTile * 8L), modes.Length);
        uint[] histograms = ArrayPool<uint>.Shared.Rent(batch * PerTile);
        float[] fixedCosts = new float[batch * Modes * 4];
        uint[] total = new uint[1024];
        for (int first = 0; first < modes.Length; first += batch)
        {
            int count = Math.Min(batch, modes.Length - first);
            RowParallel.For(count, PerTile * 8L, i =>
            {
                Span<uint> h = histograms.AsSpan(i * PerTile, PerTile);
                h.Clear();
                (int tileY, int tileX) = Math.DivRem(first + i, tilesX);
                Count(argb.AsSpan(0, width * height), width, height, tileX << bits, tileY << bits, 1 << bits, h, new LossyRows(width, height, quantization, exact, subtractedGreen), direct, quantization > 1);
                for (int mode = 0; mode < Modes; mode++)
                    for (int k = 0; k < 4; k++) fixedCosts[(i * 4 + k) * Modes + mode] = Spatial(h.Slice(mode * 1024 + k * 256, 256), 1, 0.94f);
            });
            for (int i = 0; i < count; i++)
            {
                int tile = first + i, best = 0;
                uint left = tile % tilesX > 0 ? modes[tile - 1] >> 8 & 0xFF : 0xFF, above = tile >= tilesX ? modes[tile - tilesX] >> 8 & 0xFF : 0xFF;
                float bestCost = float.MaxValue;
                ReadOnlySpan<uint> h = histograms.AsSpan(i * PerTile, PerTile);
                for (int four = 0; four < Modes; four += 4)
                {
                    Vector128<float> costs = default;
                    for (int k = 0; k < 4; k++)
                    {
                        // The last four are two, twice.
                        int a = four, b = four + 1, c = four + 2 < Modes ? four + 2 : a, d = four + 3 < Modes ? four + 3 : b;
                        ReadOnlySpan<float> f = fixedCosts.AsSpan((i * 4 + k) * Modes, Modes);
                        costs += Vector128.Create(f[a], f[b], f[c], f[d]);
                        costs += Vp8LEntropy.CombinedShannon(Of(h, a, k), Of(h, b, k), Of(h, c, k), Of(h, d, k), total.AsSpan(k * 256, 256));
                    }
                    for (int mode = four; mode < Math.Min(four + 4, Modes); mode++)
                    {
                        float cost = costs[mode - four];
                        if (mode == left) cost -= 15;
                        if (mode == above) cost -= 15;
                        if (cost < bestCost) (bestCost, best) = (cost, mode);
                    }
                }
                System.Numerics.Tensors.TensorPrimitives.Add<uint>(total, histograms.AsSpan(i * PerTile + best * 1024, 1024), total);
                modes[tile] = Black | (uint)best << 8;
            }
        }
        ArrayPool<uint>.Shared.Return(histograms);

        static ReadOnlySpan<uint> Of(ReadOnlySpan<uint> h, int mode, int channel) => h.Slice(mode * 1024 + channel * 256, 256);
    }

    private static float Spatial(ReadOnlySpan<uint> counts, int zeroWeight, float weight)
    {
        float bits = zeroWeight * counts[0];
        for (int i = 1; i < 16; i++)
        {
            bits += weight * (counts[i] + counts[256 - i]);
            weight *= 0.6f;
        }
        return (float)(-0.1 * bits);
    }

    private static void Count(ReadOnlySpan<uint> argb, int width, int height, int left, int top, int tile, Span<uint> histograms, LossyRows rows, bool direct, bool rounded)
    {
        int columns = Math.Min(tile, width - left), lines = Math.Min(tile, height - top);
        Span<uint> residuals = stackalloc uint[64];
        residuals = residuals[..columns];
        uint[] above = [], current = [];
        byte[] differences = [];
        if (!direct)
        {
            above = ArrayPool<uint>.Shared.Rent(width + 1);
            current = ArrayPool<uint>.Shared.Rent(width + 1);
            differences = ArrayPool<byte>.Shared.Rent(width);
        }
        int from = Math.Max(left - 1, 0), length = left - from + columns + 1;
        for (int mode = 0; mode < Modes; mode++)
        {
            Span<uint> h = histograms.Slice(mode * 1024, 1024);
            if (!direct && top > 0) argb.Slice((top - 1) * width + from, length).CopyTo(current.AsSpan(from));
            for (int y = top; y < top + lines; y++)
            {
                if (direct) Residuals(mode, argb, width, left, y, residuals);
                else
                {
                    (above, current) = (current, above);
                    argb.Slice(y * width + from, y + 1 < height ? length : length - 1).CopyTo(current.AsSpan(from));
                    int last = Math.Min(left + columns + 1, width);
                    if (rounded && y >= 1 && y + 1 < height) rows.Differences(argb, y * width + from, differences.AsSpan(from, last - from));
                    rows.Residuals(mode, above, current, differences, left, y, residuals);
                }
                foreach (uint r in residuals)
                {
                    h[(int)(r >> 24)]++;
                    h[256 + (int)(r >> 16 & 255)]++;
                    h[512 + (int)(r >> 8 & 255)]++;
                    h[768 + (int)(r & 255)]++;
                }
            }
        }
        if (direct) return;
        ArrayPool<uint>.Shared.Return(above);
        ArrayPool<uint>.Shared.Return(current);
        ArrayPool<byte>.Shared.Return(differences);
    }

    // ---- Cross colour ----

    /// <summary>Removes the correlation between the channels tile by tile; returns the multipliers, coded as pixels.</summary>
    internal static uint[] CrossColor(uint[] argb, int width, int height, int bits, int quality)
    {
        int tilesX = Tiles(width, bits), tilesY = Tiles(height, bits), tile = 1 << bits;
        uint[] codes = new uint[tilesX * tilesY];
        uint[] totalRed = new uint[256], totalBlue = new uint[256];
        short[] green = new short[tile * tile], red = new short[tile * tile], blue = new short[tile * tile];
        uint previousX = 0;
        for (int i = 0; i < codes.Length; i++)
        {
            int left = i % tilesX * tile, top = i / tilesX * tile, columns = Math.Min(tile, width - left), lines = Math.Min(tile, height - top);
            uint previousY = i >= tilesX ? codes[i - tilesX] : 0;
            for (int y = 0, n = 0; y < lines; y++)
                foreach (uint p in argb.AsSpan((top + y) * width + left, columns))
                {
                    (green[n], red[n], blue[n]) = ((sbyte)(p >> 8), (sbyte)(p >> 16), (sbyte)p);
                    n++;
                }
            int count = columns * lines;
            int g2r = BestGreenToRed(green.AsSpan(0, count), red.AsSpan(0, count), previousX, previousY, quality, totalRed);
            (int g2b, int r2b) = BestToBlue(green.AsSpan(0, count), red.AsSpan(0, count), blue.AsSpan(0, count), previousX, previousY, quality, totalBlue);
            previousX = codes[i] = Black | (uint)(byte)r2b << 16 | (uint)(byte)g2b << 8 | (byte)g2r;
            for (int y = top; y < top + lines; y++)
            {
                int at = y * width + left;
                Transform(argb.AsSpan(at, columns), (sbyte)g2r, (sbyte)g2b, (sbyte)r2b);
                for (int end = at + columns; at < end; at++)
                {
                    uint p = argb[at];
                    if (at >= 2 && p == argb[at - 1] && p == argb[at - 2]) continue;
                    if (at >= width + 2 && p == argb[at - width] && argb[at - 1] == argb[at - width - 1] && argb[at - 2] == argb[at - width - 2]) continue;
                    totalRed[p >> 16 & 255]++;
                    totalBlue[p & 255]++;
                }
            }
        }
        return codes;
    }

    private static void Transform(Span<uint> argb, int greenToRed, int greenToBlue, int redToBlue)
    {
        int x = 0;
        Vector512<int> g2r = Vector512.Create(greenToRed), g2b = Vector512.Create(greenToBlue), r2b = Vector512.Create(redToBlue), low = Vector512.Create(255);
        for (; x <= argb.Length - 16; x += 16)
        {
            Vector512<int> p = Vector512.Create(argb.Slice(x, 16)).AsInt32(), green = p << 16 >> 24, red = p << 8 >> 24;
            Vector512<int> newRed = (p >> 16) - (g2r * green >> 5), newBlue = p - (g2b * green >> 5) - (r2b * red >> 5);
            ((p & Vector512.Create(unchecked((int)0xFF00FF00))) | (newRed & low) << 16 | newBlue & low).AsUInt32().CopyTo(argb.Slice(x, 16));
        }
        for (; x < argb.Length; x++)
        {
            int p = (int)argb[x], green = (sbyte)(p >> 8), red = (sbyte)(p >> 16);
            int newRed = (p >> 16) - (greenToRed * green >> 5), newBlue = p - (greenToBlue * green >> 5) - (redToBlue * red >> 5);
            argb[x] = argb[x] & 0xFF00FF00 | (uint)(newRed & 255) << 16 | (uint)(newBlue & 255);
        }
    }

    /// <summary>Counts value - a*x/32 - b*y/32.</summary>
    private static void CountTrial(ReadOnlySpan<short> value, ReadOnlySpan<short> x, int a, ReadOnlySpan<short> y, int b, Span<uint> h, Span<ushort> results)
    {
        h.Clear();
        Vector512<short> va = Vector512.Create((short)(sbyte)a), vb = Vector512.Create((short)(sbyte)b);
        int i = 0;
        for (; i <= value.Length - 32; i += 32)
        {
            Vector512<short> v = Vector512.Create(value.Slice(i, 32)) - (va * Vector512.Create(x.Slice(i, 32)) >> 5);
            if (!y.IsEmpty) v -= vb * Vector512.Create(y.Slice(i, 32)) >> 5;
            (v & Vector512.Create((short)255)).AsUInt16().CopyTo(results);
            foreach (ushort r in results) h[r]++;
        }
        for (; i < value.Length; i++)
        {
            int v = value[i] - ((sbyte)a * x[i] >> 5);
            if (!y.IsEmpty) v -= (sbyte)b * y[i] >> 5;
            h[v & 255]++;
        }
    }

    /// <summary>
    /// Goes through offsets from the best factors so far. An offset that improves moves the start of those after it, which is
    /// rare: so four are tried at a time, and those after an improvement again.
    /// </summary>
    private ref struct Trials(ReadOnlySpan<short> value, ReadOnlySpan<short> x, ReadOnlySpan<short> y, uint previousX, uint previousY, ReadOnlySpan<uint> total, Span<uint> counts, Span<ushort> results)
    {
        internal const int Counts = 4 * 256, Results = 32;
        private readonly ReadOnlySpan<short> _value = value, _x = x, _y = y;
        private readonly ReadOnlySpan<uint> _total = total;
        private readonly Span<uint> _counts = counts;
        private readonly Span<ushort> _results = results;
        /// <summary>The best factors: of x, and of y.</summary>
        internal int A = 0, B = 0;
        private float _cost = float.MaxValue;

        /// <summary>Offsets in pairs, for A and B, to be multiplied by step.</summary>
        internal void Try(ReadOnlySpan<sbyte> offsets, int step)
        {
            while (!offsets.IsEmpty)
            {
                int n = Math.Min(offsets.Length / 2, 4);
                for (int k = 0; k < n; k++) CountTrial(_value, _x, A + offsets[2 * k] * step, _y, B + offsets[2 * k + 1] * step, Of(k), _results);
                Vector128<float> costs = Vp8LEntropy.CombinedShannon(Of(0), Of(n > 1 ? 1 : 0), Of(n > 2 ? 2 : 0), Of(n > 3 ? 3 : 0), _total);
                int done = 0;
                while (done < n)
                {
                    int k = done++, a = A + offsets[2 * k] * step, b = B + offsets[2 * k + 1] * step;
                    float cost = costs[k] + Spatial(Of(k), 3, 2.4f);
                    // One after the other, as the original rounds each difference.
                    if ((byte)a == (byte)previousX) cost -= 3;
                    if ((byte)a == (byte)previousY) cost -= 3;
                    if (!_y.IsEmpty)
                    {
                        if ((byte)b == (byte)(previousX >> 8)) cost -= 3;
                        if ((byte)b == (byte)(previousY >> 8)) cost -= 3;
                    }
                    if (a == 0) cost -= 3;
                    if (b == 0 && !_y.IsEmpty) cost -= 3;
                    if (cost >= _cost) continue;
                    (_cost, A, B) = (cost, a, b);
                    break;
                }
                offsets = offsets[(2 * done)..];
            }
        }

        private readonly Span<uint> Of(int k) => _counts.Slice(k * 256, 256);
    }

    private static int BestGreenToRed(ReadOnlySpan<short> green, ReadOnlySpan<short> red, uint previousX, uint previousY, int quality, ReadOnlySpan<uint> total)
    {
        int rounds = 4 + (7 * quality >> 8);
        Trials t = new(red, green, [], previousX, previousY, total, stackalloc uint[Trials.Counts], stackalloc ushort[Trials.Results]);
        t.Try([0, 0], 0);
        for (int round = 0; round < rounds; round++) t.Try([-1, 0, 1, 0], 32 >> round);
        return t.A;
    }

    private static ReadOnlySpan<sbyte> Directions => [0, -1, 0, 1, -1, 0, 1, 0, -1, -1, -1, 1, 1, -1, 1, 1];
    private static ReadOnlySpan<byte> Steps => [16, 16, 8, 4, 2, 2, 2];

    private static (int GreenToBlue, int RedToBlue) BestToBlue(ReadOnlySpan<short> green, ReadOnlySpan<short> red, ReadOnlySpan<short> blue, uint previousX, uint previousY, int quality, ReadOnlySpan<uint> total)
    {
        int rounds = quality < 25 ? 1 : quality > 50 ? 7 : 4;
        // The codes hold the factor of red for blue above that of green.
        Trials t = new(blue, green, red, previousX >> 8, previousY >> 8, total, stackalloc uint[Trials.Counts], stackalloc ushort[Trials.Results]);
        t.Try([0, 0], 0);
        foreach (byte step in Steps[..rounds])
        {
            t.Try(Directions, step);
            if (step == 2 && t.A == 0 && t.B == 0) break;
        }
        return (t.A, t.B);
    }

    // ---- Near-lossless without prediction ----

    /// <summary>Rounds the pixels that are not in smooth areas.</summary>
    internal static void NearLossless(uint[] argb, int width, int height, int quality)
    {
        int limitBits = 5 - quality / 20;
        if ((width < 64 && height < 64) || height < 3) return;
        uint[] previous = new uint[width], current = new uint[width];
        for (int bits = limitBits; bits > 0; bits--)
        {
            int limit = 1 << bits;
            argb.AsSpan(0, width).CopyTo(current);
            for (int y = 1; y < height - 1; y++)
            {
                (previous, current) = (current, previous);
                Span<uint> row = argb.AsSpan(y * width, width);
                ReadOnlySpan<uint> next = argb.AsSpan((y + 1) * width, width);
                row.CopyTo(current);
                for (int x = 1; x < width - 1; x++)
                {
                    uint c = current[x];
                    if (!(Near(c, current[x - 1], limit) && Near(c, current[x + 1], limit) && Near(c, previous[x], limit) && Near(c, next[x], limit)))
                        row[x] = Rounded(c >> 24, bits) << 24 | Rounded(c >> 16 & 255, bits) << 16 | Rounded(c >> 8 & 255, bits) << 8 | Rounded(c & 255, bits);
                }
            }
        }

        static uint Rounded(uint v, int bits)
        {
            uint mask = (1u << bits) - 1, biased = v + (mask >> 1) + (v >> bits & 1);
            return biased > 255 ? 255 : biased & ~mask;
        }

        static bool Near(uint a, uint b, int limit)
        {
            for (int k = 0; k < 32; k += 8) if (Math.Abs((int)(a >> k & 255) - (int)(b >> k & 255)) >= limit) return false;
            return true;
        }
    }
}
