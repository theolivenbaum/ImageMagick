namespace MagickSharp.Coders.Lossy;

/// <summary>
/// libjpeg's colour reduction with Floyd-Steinberg dithering (-define jpeg:colors): median cut over a histogram for
/// three components (jquant2.c), else equally spaced levels (jquant1.c). Replaces samples by palette indices.
/// </summary>
internal sealed class JpegColorQuantizer
{
    // 5, 6 and 5 bits; distances weigh the components 2 : 3 : 1.
    private readonly ushort[] _cells = new ushort[1 << 16];
    private readonly record struct Box(int Min0, int Max0, int Min1, int Max1, int Min2, int Max2, int Volume, int Colors);

    /// <summary>Palette entries, one array per component.</summary>
    internal byte[][] Palette { get; private set; } = [];
    internal int Count { get; private set; }

    /// <summary>Quantises interleaved samples; the result is one byte per pixel.</summary>
    internal byte[] Quantize(ReadOnlySpan<byte> samples, int width, int height, int components, int colors)
    {
        byte[] indices = new byte[width * height];
        if (components != 3) UniformLevels(samples, indices, width, components, colors);
        else
        {
            if (colors is < 8 or > 256) throw new MagickException($"cannot quantize to {colors} colors");
            for (int i = 0; i + 2 < samples.Length; i += 3)
            {
                ref ushort cell = ref _cells[Cell(samples[i], samples[i + 1], samples[i + 2])];
                if (cell != ushort.MaxValue) cell++;
            }
            SelectColors(colors);
            _cells.AsSpan().Clear();
            Dither(samples, indices, width);
        }
        return indices;
    }

    private static int Cell(int c0, int c1, int c2) => c0 >> 3 << 11 | c1 >> 2 << 5 | c2 >> 3;

    // ---- Median cut ------------------------------------------------------------------------------------------------

    private Box Shrink(int min0, int max0, int min1, int max1, int min2, int max2)
    {
        (int a0, int b0, int a1, int b1, int a2, int b2, int count) = (32, -1, 64, -1, 32, -1, 0);
        for (int c0 = min0; c0 <= max0; c0++)
            for (int c1 = min1; c1 <= max1; c1++)
                for (int c2 = min2; c2 <= max2; c2++)
                {
                    if (_cells[c0 << 11 | c1 << 5 | c2] == 0) continue;
                    count++;
                    (a0, b0, a1, b1) = (Math.Min(a0, c0), Math.Max(b0, c0), Math.Min(a1, c1), Math.Max(b1, c1));
                    (a2, b2) = (Math.Min(a2, c2), Math.Max(b2, c2));
                }
        if (count == 0) (a0, b0, a1, b1, a2, b2) = (min0, max0, min1, max1, min2, max2);
        int d0 = (b0 - a0) * 16, d1 = (b1 - a1) * 12, d2 = (b2 - a2) * 8;
        return new(a0, b0, a1, b1, a2, b2, d0 * d0 + d1 * d1 + d2 * d2, count);
    }

    private void SelectColors(int desired)
    {
        List<Box> boxes = [Shrink(0, 31, 0, 63, 0, 31)];
        while (boxes.Count < desired)
        {
            int which = -1, most = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                int size = boxes.Count * 2 <= desired ? boxes[i].Volume > 0 ? boxes[i].Colors : 0 : boxes[i].Volume;
                if (size > most) (which, most) = (i, size);
            }
            if (which < 0) break;
            Box b = boxes[which];
            int d0 = (b.Max0 - b.Min0) * 16, d1 = (b.Max1 - b.Min1) * 12, d2 = (b.Max2 - b.Min2) * 8, longest = d1, n = 1;
            if (d0 > longest) (longest, n) = (d0, 0);
            if (d2 > longest) n = 2;
            Box first = b, second = b;
            switch (n)
            {
                case 0: first = b with { Max0 = (b.Max0 + b.Min0) / 2 }; second = b with { Min0 = first.Max0 + 1 }; break;
                case 1: first = b with { Max1 = (b.Max1 + b.Min1) / 2 }; second = b with { Min1 = first.Max1 + 1 }; break;
                case 2: first = b with { Max2 = (b.Max2 + b.Min2) / 2 }; second = b with { Min2 = first.Max2 + 1 }; break;
            }
            boxes[which] = Shrink(first.Min0, first.Max0, first.Min1, first.Max1, first.Min2, first.Max2);
            boxes.Add(Shrink(second.Min0, second.Max0, second.Min1, second.Max1, second.Min2, second.Max2));
        }
        Count = boxes.Count;
        Palette = [new byte[Count], new byte[Count], new byte[Count]];
        for (int i = 0; i < Count; i++)
        {
            Box b = boxes[i];
            long total = 0, t0 = 0, t1 = 0, t2 = 0;
            for (int c0 = b.Min0; c0 <= b.Max0; c0++)
                for (int c1 = b.Min1; c1 <= b.Max1; c1++)
                    for (int c2 = b.Min2; c2 <= b.Max2; c2++)
                    {
                        long n = _cells[c0 << 11 | c1 << 5 | c2];
                        total += n;
                        t0 += ((c0 << 3) + 4) * n;
                        t1 += ((c1 << 2) + 2) * n;
                        t2 += ((c2 << 3) + 4) * n;
                    }
            if (total == 0) continue;
            Palette[0][i] = (byte)((t0 + total / 2) / total);
            Palette[1][i] = (byte)((t1 + total / 2) / total);
            Palette[2][i] = (byte)((t2 + total / 2) / total);
        }
    }

    /// <summary>Finds the nearest palette entries of the 4 x 8 x 4 cells around one cell: the first of equally near ones.</summary>
    private void FillCells(int cell)
    {
        int c0 = cell >> 11 & ~3, c1 = cell >> 5 & 63 & ~7, c2 = cell & 31 & ~3;
        for (int i0 = c0; i0 < c0 + 4; i0++)
            for (int i1 = c1; i1 < c1 + 8; i1++)
                for (int i2 = c2; i2 < c2 + 4; i2++)
                {
                    int best = int.MaxValue, index = 0;
                    for (int i = 0; i < Count; i++)
                    {
                        int d0 = ((i0 << 3) + 4 - Palette[0][i]) * 2, d1 = ((i1 << 2) + 2 - Palette[1][i]) * 3, d2 = (i2 << 3) + 4 - Palette[2][i];
                        int d = d0 * d0 + d1 * d1 + d2 * d2;
                        if (d < best) (best, index) = (d, i);
                    }
                    _cells[i0 << 11 | i1 << 5 | i2] = (ushort)(index + 1);
                }
    }

    // ---- Dithering -------------------------------------------------------------------------------------------------

    /// <summary>Errors above 16 count half, and are never more than 32.</summary>
    private static int[] BuildErrorLimit()
    {
        int[] t = new int[511];
        for (int i = 0; i < 256; i++) (t[255 + i], t[255 - i]) = i < 16 ? (i, -i) : i < 48 ? ((i + 16) / 2, -((i + 16) / 2)) : (32, -32);
        return t;
    }

    private void Dither(ReadOnlySpan<byte> samples, Span<byte> indices, int width)
    {
        int[] limit = BuildErrorLimit(), errors = new int[(width + 2) * 3];
        Span<int> current = stackalloc int[3], below = stackalloc int[3], before = stackalloc int[3];
        for (int y = 0; y * width < indices.Length; y++)
        {
            int step = (y & 1) == 0 ? 1 : -1, x = step > 0 ? 0 : width - 1, e = step > 0 ? 0 : (width + 1) * 3;
            current.Clear();
            below.Clear();
            before.Clear();
            for (int n = 0; n < width; n++, x += step, e += step * 3)
            {
                ReadOnlySpan<byte> s = samples.Slice((y * width + x) * 3, 3);
                for (int c = 0; c < 3; c++)
                    current[c] = Math.Clamp(limit[Math.Clamp(current[c] + errors[e + step * 3 + c] + 8 >> 4, -255, 255) + 255] + s[c], 0, 255);
                int cell = Cell(current[0], current[1], current[2]);
                if (_cells[cell] == 0) FillCells(cell);
                int index = _cells[cell] - 1;
                indices[y * width + x] = (byte)index;
                for (int c = 0; c < 3; c++)
                {
                    int error = current[c] - Palette[c][index];
                    errors[e + c] = before[c] + error * 3;
                    before[c] = below[c] + error * 5;
                    below[c] = error;
                    current[c] = error * 7;
                }
            }
            before.CopyTo(errors.AsSpan(e, 3));
        }
    }

    // ---- Equally spaced levels -------------------------------------------------------------------------------------

    private void UniformLevels(ReadOnlySpan<byte> samples, Span<byte> indices, int width, int components, int colors)
    {
        int root = 1;
        while (Math.Pow(root + 1, components) <= colors) root++;
        if (root < 2 || colors > 256) throw new MagickException($"cannot quantize to {colors} colors");
        int[] levels = new int[components];
        levels.AsSpan().Fill(root);
        int total = (int)Math.Pow(root, components);
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int c = 0; c < components; c++)
            {
                int more = total / levels[c] * (levels[c] + 1);
                if (more > colors) break;
                levels[c]++;
                total = more;
                changed = true;
            }
        }
        Count = total;
        Palette = new byte[components][];
        int height = indices.Length / width, block = total;
        int[] errors = new int[width + 2];
        for (int c = 0; c < components; c++)
        {
            int n = levels[c];
            block /= n;
            byte[] map = Palette[c] = new byte[total], nearest = new byte[256];
            for (int i = 0; i < total; i++) map[i] = (byte)((i / block % n * 255 + (n - 1) / 2) / (n - 1));
            for (int j = 0, v = 0; j < 256; j++)
            {
                while (j > ((2 * v + 1) * 255 + n - 1) / (2 * (n - 1))) v++;
                nearest[j] = (byte)(v * block);
            }
            errors.AsSpan().Clear();
            for (int y = 0; y < height; y++)
            {
                int step = (y & 1) == 0 ? 1 : -1, x = step > 0 ? 0 : width - 1, e = step > 0 ? 0 : width + 1;
                int current = 0, below = 0, before = 0;
                for (int k = 0; k < width; k++, x += step, e += step)
                {
                    int at = y * width + x;
                    current = Math.Clamp((current + errors[e + step] + 8 >> 4) + samples[at * components + c], 0, 255);
                    int index = nearest[current], error = current - map[index];
                    indices[at] += (byte)index;
                    errors[e] = before + error * 3;
                    before = below + error * 5;
                    below = error;
                    current = error * 7;
                }
                errors[e] = before;
            }
        }
    }
}
