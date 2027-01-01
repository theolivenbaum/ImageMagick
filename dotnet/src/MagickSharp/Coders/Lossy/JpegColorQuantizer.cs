using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// libjpeg's colour reduction with Floyd-Steinberg dithering (-define jpeg:colors): median cut over a histogram for
/// three components (jquant2.c), else equally spaced levels (jquant1.c). Replaces samples by palette indices.
/// </summary>
internal sealed class JpegColorQuantizer
{
    // 5, 6 and 5 bits; distances weigh the components 2 : 3 : 1.
    private readonly ushort[] _cells = new ushort[1 << 16];
    private readonly int[] _palette0 = new int[256], _palette1 = new int[256], _palette2 = new int[256];
    private readonly record struct Box(int Min0, int Max0, int Min1, int Max1, int Min2, int Max2, int Volume, int Colors);

    /// <summary>Palette entries, one array per component.</summary>
    internal byte[][] Palette { get; private set; } = [];
    internal int Count { get; private set; }

    /// <summary>Quantises interleaved samples, which need a spare byte at the end, to one byte per pixel.</summary>
    internal void Quantize(ReadOnlySpan<byte> samples, Span<byte> indices, int width, int components, int colors)
    {
        if (components != 3) UniformLevels(samples, indices, width, components, colors);
        else
        {
            if (colors is < 8 or > 256) throw new MagickException(colors < 8 ? "Cannot quantize to fewer than 8 colors" : "Cannot quantize to more than 256 colors");
            for (int i = 0; i < samples.Length - 3; i += 3)
            {
                ref ushort cell = ref _cells[Cell(samples[i], samples[i + 1], samples[i + 2])];
                if (cell != ushort.MaxValue) cell++;
            }
            SelectColors(colors);
            _cells.AsSpan().Clear();
            Dither(samples, indices, width);
        }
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
        // Distances to 8 entries at a time; the missing ones of the last 8 are far away.
        Span<int> distances = stackalloc int[256];
        for (int i0 = c0; i0 < c0 + 4; i0++)
            for (int i1 = c1; i1 < c1 + 8; i1++)
                for (int i2 = c2; i2 < c2 + 4; i2++)
                {
                    Vector256<int> v0 = Vector256.Create((i0 << 3) + 4), v1 = Vector256.Create((i1 << 2) + 2), v2 = Vector256.Create((i2 << 3) + 4), least = Vector256.Create(int.MaxValue);
                    int used = 0;
                    for (; used < Count; used += 8)
                    {
                        Vector256<int> d0 = (v0 - Vector256.Create(_palette0.AsSpan(used, 8))) * 2, d1 = (v1 - Vector256.Create(_palette1.AsSpan(used, 8))) * 3,
                            d2 = v2 - Vector256.Create(_palette2.AsSpan(used, 8)), d = d0 * d0 + d1 * d1 + d2 * d2;
                        d.CopyTo(distances[used..]);
                        least = Vector256.Min(least, d);
                    }
                    Vector128<int> half = Vector128.Min(least.GetLower(), least.GetUpper());
                    int best = Math.Min(Math.Min(half[0], half[1]), Math.Min(half[2], half[3]));
                    _cells[i0 << 11 | i1 << 5 | i2] = (ushort)(distances[..used].IndexOf(best) + 1);
                }
    }

    // ---- Dithering -------------------------------------------------------------------------------------------------

    private void Dither(ReadOnlySpan<byte> samples, Span<byte> indices, int width)
    {
        const int Far = 10000;
        foreach (int[] p in (ReadOnlySpan<int[]>)[_palette0, _palette1, _palette2]) p.AsSpan().Fill(Far);
        Vector128<short>[] colors = new Vector128<short>[256];
        for (int i = 0; i < Count; i++)
        {
            (_palette0[i], _palette1[i], _palette2[i]) = (Palette[0][i], Palette[1][i], Palette[2][i]);
            colors[i] = Vector128.Create(Palette[0][i], Palette[1][i], Palette[2][i], 0, 0, 0, 0, 0);
        }
        // Vectors of the three components; every pixel waits for the one before, so the chain of dependent steps is short.
        Vector128<short>[] errors = ArrayPool<Vector128<short>>.Shared.Rent(width + 2);
        errors.AsSpan(0, width + 2).Clear();
        Vector128<short> half = Vector128.Create((short)8), sixteen = Vector128.Create((short)16), most = Vector128.Create((short)32), white = Vector128.Create((short)255);
        Vector128<byte> reversed = Vector128.Create(4, 2, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255);
        ushort[] cells = _cells;
        for (int y = 0; y * width < indices.Length; y++)
        {
            int step = (y & 1) == 0 ? 1 : -1, x = step > 0 ? 0 : width - 1, e = step > 0 ? 0 : width + 1;
            ReadOnlySpan<byte> s = samples.Slice(y * width * 3, width * 3 + 1);
            Span<byte> target = indices.Slice(y * width, width);
            Vector128<short> current = default, below = default, before = default;
            for (; (uint)x < (uint)target.Length; x += step, e += step)
            {
                Vector128<short> error = current + (errors[e + step] + half) >> 4, sign = error >> 15, size = Vector128.Abs(error);
                // Errors above 16 count half, and are never more than 32.
                size = Vector128.Min(Vector128.Min(size, size + sixteen >> 1), most);
                Vector128<short> sample = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(x * 3, 4))).AsByte()).AsInt16();
                current = Vector128.Min(Vector128.Max((size ^ sign) + (sample - sign), Vector128<short>.Zero), white);
                uint packed = Vector128.Shuffle(current.AsByte(), reversed).AsUInt32().ToScalar();
                int cell = Bmi2.IsSupported ? (ushort)Bmi2.ParallelBitExtract(packed, 0xF8FCF8) : Cell((int)(packed >> 16), (int)(packed >> 8 & 255), (int)(packed & 255));
                if (cells[cell] == 0) FillCells(cell);
                int index = cells[cell] - 1;
                target[x] = (byte)index;
                error = current - colors[index];
                Vector128<short> twice = error + error;
                errors[e] = before + twice + error;
                before = below + (twice + twice) + error;
                below = error;
                current = (error << 3) - error;
            }
            errors[e] = before;
        }
        ArrayPool<Vector128<short>>.Shared.Return(errors);
    }

    // ---- Equally spaced levels -------------------------------------------------------------------------------------

    private void UniformLevels(ReadOnlySpan<byte> samples, Span<byte> indices, int width, int components, int colors)
    {
        int root = 1;
        while (Math.Pow(root + 1, components) <= colors) root++;
        if (root < 2 || colors > 256) throw new MagickException(colors > 256 ? "Cannot quantize to more than 256 colors" : $"Cannot quantize to fewer than {(1 << components)} colors");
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
        indices.Clear();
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
