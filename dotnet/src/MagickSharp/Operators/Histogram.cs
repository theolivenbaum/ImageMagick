using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>Histogram-based operators of MagickCore/enhance.c. A bin is one 16-bit level (MaxMap = 65535).</summary>
public static class HistogramOperations
{
    private const int Bins = 65536;

    /// <summary>ScaleQuantumToMap().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Bin(float q) => q > 0f ? q >= 65535f ? 65535 : (int)(q + 0.5f) : 0;

    /// <summary>Counts pixel intensities into <see cref="Bins"/> bins of a pooled array.</summary>
    internal static uint[] IntensityHistogram(Image image) => Count(image, 1, static (image, y, counts, scratch) =>
    {
        Span<float> values = scratch.AsSpan(0, image.Width);
        Intensity.Row(image, image.Row(y), values);
        Span<uint> c = counts.AsSpan(0, Bins);
        foreach (float v in values) c[Bin(v)]++;
    });

    /// <summary>Intensity counts in 256 bins, rounded as ScaleQuantumToChar does.</summary>
    internal static uint[] IntensityHistogram256(Image image)
    {
        uint[] total = new uint[256];
        Lock gate = new();
        RowParallel.ForRange(image.Height, (long)image.Stride * 2, (from, to) =>
        {
            uint[] counts = new uint[256];
            float[] values = ArrayPool<float>.Shared.Rent(image.Width + PixelLanes.Pixels);
            for (int y = from; y < to; y++)
            {
                Intensity.Row(image, image.Row(y), values);
                foreach (float v in values.AsSpan(0, image.Width)) counts[Quantum.ToByte(v)]++;
            }
            ArrayPool<float>.Shared.Return(values);
            lock (gate)
                for (int i = 0; i < 256; i++) total[i] += counts[i];
        });
        return total;
    }

    /// <summary>Counts each channel on its own; channel c occupies bins [c*65536, (c+1)*65536).</summary>
    internal static uint[] ChannelHistograms(Image image) => Count(image, image.Channels, static (image, y, counts, _) =>
    {
        int n = image.Channels;
        ReadOnlySpan<float> row = image.Row(y);
        for (int c = 0; c < n; c++)
        {
            Span<uint> bins = counts.AsSpan(c * Bins, Bins);
            for (int i = c; i < row.Length; i += n) bins[Bin(row[i])]++;
        }
    });

    private static uint[] Count(Image image, int planes, Action<Image, int, uint[], float[]> addRow)
    {
        int size = planes * Bins;
        uint[] total = ArrayPool<uint>.Shared.Rent(size);
        total.AsSpan(0, size).Clear();
        // Each worker needs its own table, so small images are counted in one go.
        long perRow = (long)image.Stride * 2;
        if (perRow * image.Height < 8L * size)
        {
            Rows(0, image.Height, total);
            return total;
        }
        Lock gate = new();
        int parts = Math.Min(RowParallel.ThreadCount(image.Height, perRow), image.Height);
        RowParallel.For(parts, perRow * image.Height / parts, i =>
        {
            int from = (int)((long)image.Height * i / parts), to = (int)((long)image.Height * (i + 1) / parts);
            if (parts == 1)
            {
                Rows(from, to, total);
                return;
            }
            uint[] counts = ArrayPool<uint>.Shared.Rent(size);
            counts.AsSpan(0, size).Clear();
            Rows(from, to, counts);
            lock (gate) System.Numerics.Tensors.TensorPrimitives.Add(total.AsSpan(0, size), counts.AsSpan(0, size), total.AsSpan(0, size));
            ArrayPool<uint>.Shared.Return(counts);
        });
        return total;

        void Rows(int from, int to, uint[] counts)
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(image.Width + PixelLanes.Pixels);
            for (int y = from; y < to; y++) addRow(image, y, counts, scratch);
            ArrayPool<float>.Shared.Return(scratch);
        }
    }

    /// <summary>NormalizeImage(): contrast stretch dropping 2% of the dark and 1% of the light pixels.</summary>
    public static void Normalize(Image image)
        => ContrastStretch(image, 0.02 * image.Width * image.Height, 0.99 * image.Width * image.Height);

    /// <summary>
    /// ContrastStretchImage(). All channels share the levels of the intensity histogram unless -channel was given.
    /// </summary>
    public static void ContrastStretch(Image image, double blackPoint, double whitePoint)
    {
        // IdentifyImageType() calls no CMYK image gray, whatever -type said.
        if (image.Colorspace != Colorspace.CMYK && ImageTypes.IdentifyGray(image) != ImageType.Undefined)
            ColorspaceTransform.Assign(image, Colorspace.Gray);
        int n = image.Channels, bits = PointMap.UpdateBits(image);
        bool shared = image.Attributes.ChannelMask == ChannelMask.Default;
        uint[] histogram = shared ? IntensityHistogram(image) : ChannelHistograms(image);
        double total = (double)image.Width * image.Height;
        float[] black = new float[n], white = new float[n];
        double[] scale = new double[n];
        for (int c = 0; c < n; c++)
        {
            (black[c], white[c], scale[c]) = Limits(histogram.AsSpan(shared ? 0 : c * Bins, Bins));
            if (black[c] == white[c]) bits &= ~(1 << c);
        }
        ArrayPool<uint>.Shared.Return(histogram);
        image.Attributes.Properties["histogram:contrast-stretch"] =
            $"{CFormat.G(100.0 * Quantum.Scale * Level(black))}x{CFormat.G(100.0 * Quantum.Scale * Level(white))}%";
        MetaPlanes.Update(image, plane =>
        {
            (float Black, float White, double Scale) limits = (black[0], white[0], scale[0]);
            if (!shared)
            {
                uint[] own = ChannelHistograms(plane);
                limits = Limits(own.AsSpan(0, Bins));
                ArrayPool<uint>.Shared.Return(own);
            }
            if (limits.Black != limits.White) StretchRows(plane, [limits.Black], [limits.White], [limits.Scale], 1);
        });
        // The colormap is not spared where black and white are equal.
        if (!Colormaps.Apply(image, map => StretchRows(map, black, white, scale, PointMap.UpdateBits(map)), Run, syncs: false)) Run(image);

        void Run(Image image)
        {
            if (bits != 0) StretchRows(image, black, white, scale, bits);
        }

        double Level(float[] v) => image.ColorChannels == 1 ? v[0]
            : ColorMath.Intensity(image.Attributes.Intensity, image.Colorspace, v[0], v[1], v[2]);

        (float Black, float White, double Scale) Limits(ReadOnlySpan<uint> bins)
        {
            int low = 0, high = Bins - 1;
            double sum = 0.0;
            for (; low < Bins; low++)
            {
                sum += bins[low];
                if (sum > blackPoint) break;
            }
            sum = 0.0;
            for (; high != 0; high--)
            {
                sum += bins[high];
                if (sum > total - whitePoint) break;
            }
            return (low, high, 65535.0 * Quantum.SafeReciprocal((double)high - low));
        }
    }

    private static void StretchRows(Image image, float[] black, float[] white, double[] scale, int bits)
    {
        int n = image.Channels;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            // Lane patterns for the interleaved channels, one vector per phase.
            Span<F> masks = stackalloc F[5], blacks = stackalloc F[5], whites = stackalloc F[5];
            Span<V> scales = stackalloc V[10];
            PointMap.BuildMasks(bits, masks[..n]);
            Interleave(black, blacks);
            Interleave(white, whites);
            for (int i = 0; i < 2 * n; i++)
            {
                V v = V.Zero;
                for (int j = 0; j < V.Count; j++) v = v.WithElement(j, scale[(i * V.Count + j) % n]);
                scales[i] = v;
            }
            Span<float> tail = stackalloc float[F.Count];
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                int phase = 0;
                while (row.Length >= F.Count)
                {
                    Stretch(Vector512.Create<float>(row), masks[phase], blacks[phase], whites[phase], scales[2 * phase], scales[2 * phase + 1]).CopyTo(row);
                    row = row[F.Count..];
                    if (++phase == n) phase = 0;
                }
                if (row.IsEmpty) continue;
                tail.Clear();
                row.CopyTo(tail);
                Stretch(Vector512.Create<float>(tail), masks[phase], blacks[phase], whites[phase], scales[2 * phase], scales[2 * phase + 1]).CopyTo(tail);
                tail[..row.Length].CopyTo(row);
            }
        });
        image.Synchronize();
    }

    private static void Interleave(float[] values, Span<F> lanes)
    {
        Span<float> t = stackalloc float[F.Count];
        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < t.Length; j++) t[j] = values[(i * F.Count + j) % values.Length];
            lanes[i] = Vector512.Create<float>(t);
        }
    }

    /// <summary>stretch_map[ScaleQuantumToMap(q)] without the table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static F Stretch(F q, F mask, F black, F white, V low, V high)
    {
        F range = Vector512.Create(65535f);
        F level = Vector512.ConditionalSelect(Vector512.GreaterThan(q, F.Zero), q, F.Zero);
        level = Vector512.Min(Vector512.Truncate(level + Vector512.Create(0.5f)), range);
        // The product is rounded to single precision only once.
        (V a, V b) = Vector512.Widen(level - black);
        F v = Vector512.Min(Vector512.Max(Vector512.Narrow(a * low, b * high), F.Zero), range);
        v = Vector512.ConditionalSelect(Vector512.LessThan(level, black), F.Zero, v);
        v = Vector512.ConditionalSelect(Vector512.GreaterThan(level, white) & Vector512.GreaterThanOrEqual(level, black), range, v);
        return Vector512.ConditionalSelect(mask, v, q);
    }

    /// <summary>LinearStretchImage(): LevelImage between the levels where the cumulative counts reach the two points.</summary>
    public static void LinearStretch(Image image, double blackPoint, double whitePoint)
    {
        uint[] histogram = IntensityHistogram(image);
        int black = 0, white = Bins - 1;
        double sum = 0.0;
        for (; black < Bins - 1; black++)
        {
            sum += histogram[black];
            if (sum >= blackPoint) break;
        }
        sum = 0.0;
        for (; white != 0; white--)
        {
            sum += histogram[white];
            if (sum >= whitePoint) break;
        }
        ArrayPool<uint>.Shared.Return(histogram);
        Enhancement.Level(image, black, white, 1.0);
    }

    /// <summary>EqualizeImage(). With the default channel mask the intensity histogram serves every channel.</summary>
    public static void Equalize(Image image)
    {
        int n = image.Channels, bits = PointMap.UpdateBits(image);
        bool shared = (image.Attributes.ChannelMask & ChannelMask.Sync) != 0;
        uint[] histogram = shared ? IntensityHistogram(image) : ChannelHistograms(image);
        int maps = shared ? 1 : n;
        float[] map = ArrayPool<float>.Shared.Rent(maps * Bins);
        int varied = ~0;
        for (int c = 0; c < maps; c++)
        {
            ReadOnlySpan<uint> bins = histogram.AsSpan(c * Bins, Bins);
            Span<float> m = map.AsSpan(c * Bins, Bins);
            double black = bins[0], white = 0.0, sum = 0.0;
            foreach (uint b in bins) white += b;
            if (black == white)
            {
                varied &= shared ? 0 : ~(1 << c);
                continue;
            }
            for (int j = 0; j < m.Length; j++)
            {
                sum += bins[j];
                m[j] = (float)(65535.0 * (sum - black) / (white - black));
            }
        }
        ArrayPool<uint>.Shared.Return(histogram);
        bits &= varied;
        if (!shared || bits != 0)
            MetaPlanes.Update(image, plane =>
            {
                if (shared) ApplyMaps(plane, map, 1, shared);
                else Equalize(plane);
            });
        // (For alpha, and for gray with alpha, the original reads limits that it never set.)
        if (!Colormaps.Apply(image, Run, Run, syncs: false)) Run(image);
        ArrayPool<float>.Shared.Return(map);

        void Run(Image image)
        {
            int selected = PointMap.UpdateBits(image) & varied;
            if (selected != 0) ApplyMaps(image, map, selected, shared);
        }
    }

    /// <summary>Looks each selected sample up in a 65536-entry table, one for all channels or one per channel.</summary>
    internal static void ApplyMaps(Image image, float[] map, int bits, bool shared)
    {
        int n = image.Channels;
        RowParallel.ForRange(image.Height, (long)image.Stride * 2, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                if (shared && bits == (1 << n) - 1)
                {
                    ReadOnlySpan<float> m = map.AsSpan(0, Bins);
                    for (int i = 0; i < row.Length; i++) row[i] = m[Bin(row[i])];
                    continue;
                }
                for (int c = 0; c < n; c++)
                {
                    if ((bits >> c & 1) == 0) continue;
                    ReadOnlySpan<float> m = map.AsSpan(shared ? 0 : c * Bins, Bins);
                    for (int i = c; i < row.Length; i += n) row[i] = m[Bin(row[i])];
                }
            }
        });
        image.Synchronize();
    }

    /// <summary>CLAHEImage(): contrast limited adaptive histogram equalisation of Lab lightness.</summary>
    public static void Clahe(Image image, int width, int height, int bins, double clipLimit)
    {
        int tileWidth = Math.Max(width == 0 ? image.Width >> 3 : width, 2);
        int tileHeight = Math.Max(height == 0 ? image.Height >> 3 : height, 2);
        int padX = (tileWidth - image.Width % tileWidth) % tileWidth, padY = (tileHeight - image.Height % tileHeight) % tileHeight;
        int fullWidth = image.Width + padX, fullHeight = image.Height + padY;
        int columns = fullWidth / tileWidth, rows = fullHeight / tileHeight;
        bins = bins == 0 ? 128 : bins < 0 ? 256 : Math.Min(bins, 256); // a negative count wraps to a huge size_t
        Colorspace colorspace = image.Colorspace;
        ColorspaceTransform.Convert(image, Colorspace.Lab);

        ushort[] pixels = ArrayPool<ushort>.Shared.Rent(fullWidth * fullHeight);
        RowParallel.ForRange(fullHeight, (long)fullWidth * 4, (from, to) =>
        {
            int n = image.Channels;
            float[] row = ArrayPool<float>.Shared.Rent(fullWidth * n);
            for (int y = from; y < to; y++)
            {
                VirtualPixels.CopyRow(image, -(padX >> 1), y - (padY >> 1), fullWidth, row);
                Span<ushort> d = pixels.AsSpan(y * fullWidth, fullWidth);
                for (int x = 0; x < d.Length; x++) d[x] = Quantum.ToUInt16(row[x * n]);
            }
            ArrayPool<float>.Shared.Return(row);
        });
        if (clipLimit != 1.0)
        {
            // Scale [0, 65535] to [0, bins-1].
            ushort delta = (ushort)(65535 / bins + 1);
            byte[] lut = new byte[Bins];
            for (int i = 0; i < lut.Length; i++) lut[i] = (byte)(i / delta);
            long[] tiles = ArrayPool<long>.Shared.Rent(columns * rows * bins);
            long limit = Math.Max((long)(clipLimit * ((double)tileWidth * tileHeight) / bins), 1);
            RowParallel.For(rows, (long)fullWidth * tileHeight, ty =>
            {
                for (int tx = 0; tx < columns; tx++)
                {
                    Span<long> histogram = tiles.AsSpan((ty * columns + tx) * bins, bins);
                    histogram.Clear();
                    for (int y = 0; y < tileHeight; y++)
                        foreach (ushort p in pixels.AsSpan((ty * tileHeight + y) * fullWidth + tx * tileWidth, tileWidth))
                            histogram[lut[p]]++;
                    ClipHistogram(limit, histogram);
                    double scale = 65535.0 / ((long)tileWidth * tileHeight), sum = 0.0;
                    for (int i = 0; i < histogram.Length; i++)
                    {
                        sum += histogram[i];
                        histogram[i] = Math.Min((long)(scale * sum), 65535);
                    }
                }
            });
            // Bands run from tile centre to tile centre; the outer half tiles use one row (or column) of tiles twice.
            RowParallel.For(rows + 1, (long)fullWidth * tileHeight * 4, band =>
            {
                int top = band == 0 ? 0 : (tileHeight >> 1) + (band - 1) * tileHeight;
                int h = band == 0 ? tileHeight >> 1 : band == rows ? tileHeight + 1 >> 1 : tileHeight;
                int upper = Math.Max(band - 1, 0), lower = Math.Min(band, rows - 1);
                int left = 0;
                for (int column = 0; column <= columns; column++)
                {
                    int w = column == 0 ? tileWidth >> 1 : column == columns ? tileWidth + 1 >> 1 : tileWidth;
                    int a = Math.Max(column - 1, 0), b = Math.Min(column, columns - 1);
                    ReadOnlySpan<long> q12 = tiles.AsSpan((upper * columns + a) * bins, bins), q22 = tiles.AsSpan((upper * columns + b) * bins, bins);
                    ReadOnlySpan<long> q11 = tiles.AsSpan((lower * columns + a) * bins, bins), q21 = tiles.AsSpan((lower * columns + b) * bins, bins);
                    double scale = Quantum.SafeReciprocal((double)w * h);
                    for (int y = h; y > 0; y--)
                    {
                        Span<ushort> row = pixels.AsSpan((top + h - y) * fullWidth + left, w);
                        for (int i = 0; i < row.Length; i++)
                        {
                            int x = w - i, v = lut[row[i]];
                            row[i] = (ushort)(int)(scale * (y * ((double)x * q12[v] + ((double)w - x) * q22[v])
                                + ((double)h - y) * ((double)x * q11[v] + ((double)w - x) * q21[v])));
                        }
                    }
                    left += w;
                }
            });
            ArrayPool<long>.Shared.Return(tiles);
        }
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            int n = image.Channels;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<ushort> s = pixels.AsSpan((y + padY / 2) * fullWidth + padX / 2, image.Width);
                Span<float> d = image.MutableRow(y);
                for (int x = 0, i = 0; x < s.Length && i < d.Length; x++, i += n) d[i] = s[x];
            }
        });
        ArrayPool<ushort>.Shared.Return(pixels);
        image.Synchronize();
        ColorspaceTransform.Convert(image, colorspace);
    }

    /// <summary>ClipCLAHEHistogram(): cuts bins at the limit and hands the excess to the others.</summary>
    private static void ClipHistogram(long limit, Span<long> histogram)
    {
        long excess = 0;
        foreach (long h in histogram)
            if (h > limit) excess += h - limit;
        long step = excess / histogram.Length, ceiling = limit - step;
        foreach (ref long h in histogram)
        {
            if (h > limit) h = limit;
            else if (h > ceiling)
            {
                excess -= h - ceiling;
                h = limit;
            }
            else
            {
                excess -= step;
                h += step;
            }
        }
        long previous;
        do
        {
            previous = excess;
            // The outer scan of the original restarts from wherever the inner one stopped.
            long p = 0;
            while (excess != 0 && p < histogram.Length)
            {
                step = Math.Max(histogram.Length / excess, 1);
                for (p = 0; p < histogram.Length && excess != 0; p += step)
                {
                    if (histogram[(int)p] >= limit) continue;
                    histogram[(int)p]++;
                    excess--;
                }
                p++;
            }
        } while (excess != 0 && excess < previous);
    }
}
