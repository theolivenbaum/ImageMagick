using System.Buffers;
using System.Numerics;

namespace MagickSharp.Coders.Lossy;

/// <summary>VP8L (lossless WebP) encoder: port of enc/vp8l_enc.c. It chooses transforms, then codes with LZ77 and Huffman codes.</summary>
internal static class Vp8LEncoder
{
    private const uint Black = 0xFF000000;
    private const int PredictorTransform = 0, CrossColorTransform = 1, SubtractGreenTransform = 2, PaletteTransform = 3;
    private const int MaxTiles = 2600, MaxPalette = 256;

    /// <summary>Method 0..6 trades time for size; quality 0..100 is the effort inside a method.</summary>
    internal readonly record struct Options(int Quality, int Method, int NearLossless = 100, bool Exact = false, bool UseCache = true);

    [Flags]
    private enum Tools { None, Spatial = 1, SubtractGreen = 2, Palette = 4, Zeng = 8 }

    /// <summary>Writes the payload of a VP8L chunk.</summary>
    internal static void EncodeImage(Vp8LBitWriter writer, ReadOnlyMemory<uint> argb, int width, int height, bool hasAlpha, Options options)
    {
        writer.Put(0x2F, 8);
        writer.Put((uint)width - 1, 14);
        writer.Put((uint)height - 1, 14);
        writer.Put(hasAlpha ? 1u : 0, 1);
        writer.Put(0, 3);
        EncodeStream(writer, argb, width, height, options);
    }

    /// <summary>Writes the stream without its header, as used for alpha planes.</summary>
    internal static void EncodeStream(Vp8LBitWriter writer, ReadOnlyMemory<uint> argb, int width, int height, Options options)
    {
        int method = options.Method, quality = options.Quality;
        bool lowEffort = method == 0;
        uint[]? palette = FindPalette(argb.Span);
        int tileBits = (palette != null ? 9 : 7) - method;
        while (Vp8LTransforms.Tiles(width, tileBits) * Vp8LTransforms.Tiles(height, tileBits) > MaxTiles) tileBits++;
        tileBits = Math.Clamp(tileBits, 2, 9);
        int transformBits = Math.Min(tileBits, method < 4 ? 6 : method > 4 ? 4 : 5);

        List<Tools> plans = [];
        bool redBlueZero = false, alsoWithoutCache = false;
        if (lowEffort) plans.Add(palette != null ? Tools.Palette : Tools.Spatial | Tools.SubtractGreen);
        else
        {
            Tools best = Analyze(argb, width, height, palette, transformBits, out redBlueZero);
            if (method == 6 && quality == 100)
            {
                alsoWithoutCache = true;
                plans.AddRange([Tools.None, Tools.Spatial, Tools.SubtractGreen, Tools.Spatial | Tools.SubtractGreen]);
                if (palette != null) plans.AddRange([Tools.Palette, Tools.Palette | Tools.Zeng, Tools.Palette | Tools.Spatial, Tools.Palette | Tools.Spatial | Tools.Zeng]);
            }
            else
            {
                plans.Add(best);
                if (quality >= 75 && method == 5)
                {
                    alsoWithoutCache = true;
                    if (best == Tools.Palette) plans.Add(Tools.Palette | Tools.Spatial);
                }
            }
        }

        Vp8LBitWriter.Mark start = writer.Position;
        (byte[] Data, Vp8LBitWriter.Mark End)? smallest = null;
        foreach (Tools tools in plans)
        {
            writer.Rewind(start);
            EncodeWith(writer, argb, width, height, tools, palette, tileBits, transformBits, redBlueZero, alsoWithoutCache, options);
            if (plans.Count > 1) KeepSmallest(writer, start, ref smallest);
        }
        UseSmallest(writer, start, smallest);
    }

    private static void KeepSmallest(Vp8LBitWriter writer, Vp8LBitWriter.Mark start, ref (byte[] Data, Vp8LBitWriter.Mark End)? smallest)
    {
        if (smallest is { } s)
        {
            // Whole bytes count: the first of those with as many is kept.
            if (s.End.Length + (s.End.Used + 7 >> 3) <= writer.Position.Length + (writer.Position.Used + 7 >> 3)) return;
            ArrayPool<byte>.Shared.Return(s.Data);
        }
        smallest = writer.Capture(start);
    }

    private static void UseSmallest(Vp8LBitWriter writer, Vp8LBitWriter.Mark start, (byte[] Data, Vp8LBitWriter.Mark End)? smallest)
    {
        if (smallest is not { } s) return;
        writer.Restore(start, s);
        ArrayPool<byte>.Shared.Return(s.Data);
    }

    private static void EncodeWith(Vp8LBitWriter writer, ReadOnlyMemory<uint> source, int width, int height, Tools tools, uint[]? palette,
        int tileBits, int transformBits, bool redBlueZero, bool alsoWithoutCache, Options options)
    {
        bool lowEffort = options.Method == 0, usePalette = (tools & Tools.Palette) != 0;
        uint[] argb = ArrayPool<uint>.Shared.Rent(width * height);
        int cacheBits = options.UseCache ? 10 : 0;
        if (usePalette)
        {
            // An order with small steps makes the palette, and often the indices, cheaper.
            uint[] ordered = lowEffort ? palette! : (tools & Tools.Zeng) != 0 ? SortByNeighbours(source.Span, width, palette!) : MinimizeSteps(palette!);
            int count = ordered.Length;
            writer.Put(1 | PaletteTransform << 1, 3);
            writer.Put((uint)count - 1, 8);
            uint[] steps = new uint[count];
            steps[0] = ordered[0];
            for (int i = 1; i < count; i++) steps[i] = Vp8LTransforms.Subtract(ordered[i], ordered[i - 1]);
            EncodeSmall(writer, steps, count, 20, lowEffort);
            int packing = count <= 2 ? 3 : count <= 4 ? 2 : count <= 16 ? 1 : 0;
            ApplyPalette(source, width, height, ordered, packing, argb);
            width = Vp8LTransforms.Tiles(width, packing);
            if (options.UseCache && count < 1 << 10) cacheBits = BitOperations.Log2((uint)count) + 1;
        }
        else source.Span.CopyTo(argb);

        bool spatial = (tools & Tools.Spatial) != 0, subtractGreen = (tools & Tools.SubtractGreen) != 0;
        if (options.NearLossless < 100 && !usePalette && !spatial) Vp8LTransforms.NearLossless(argb, width, height, options.NearLossless);
        if (subtractGreen)
        {
            writer.Put(1 | SubtractGreenTransform << 1, 3);
            Vp8LTransforms.SubtractGreen(argb, width * height);
        }
        if (spatial)
        {
            uint[] modes = Vp8LTransforms.Predict(argb, width, height, transformBits, lowEffort, usePalette || options.Exact ? 100 : options.NearLossless, options.Exact, subtractGreen);
            StoreTransform(PredictorTransform, modes);
            if (!lowEffort && !usePalette && !redBlueZero)
                StoreTransform(CrossColorTransform, Vp8LTransforms.CrossColor(argb, width, height, transformBits, options.Quality));
        }
        writer.Put(0, 1);
        EncodePixels(writer, argb, width, height, tileBits, cacheBits, palette, alsoWithoutCache, options);
        ArrayPool<uint>.Shared.Return(argb);

        void StoreTransform(int kind, uint[] data)
        {
            writer.Put((uint)(1 | kind << 1), 3);
            writer.Put((uint)transformBits - 2, 3);
            EncodeSmall(writer, data, Vp8LTransforms.Tiles(width, transformBits), options.Quality, lowEffort);
        }
    }

    /// <summary>Codes the image data proper, with several Huffman groups and a colour cache.</summary>
    private static void EncodePixels(Vp8LBitWriter writer, uint[] argb, int width, int height, int tileBits, int cacheBits, uint[]? palette, bool alsoWithoutCache, Options options)
    {
        bool lowEffort = options.Method == 0;
        ReadOnlyMemory<uint> image = argb.AsMemory(0, width * height);
        uint[] matches = Vp8LReferences.FindMatches(image, width, options.Quality, lowEffort);
        int tilesX = Vp8LTransforms.Tiles(width, tileBits), tiles = tilesX * Vp8LTransforms.Tiles(height, tileBits);
        ushort[] symbols = new ushort[tiles];
        Vp8LBitWriter.Mark start = writer.Position;
        (byte[] Data, Vp8LBitWriter.Mark End)? smallest = null;
        // Images with few colours also try matches in the neighbourhood only.
        int searches = !lowEffort && palette is { Length: <= 16 } ? 2 : 1;
        for (int search = 0; search < searches; search++)
        {
            foreach ((Vp8LTokens tokens, int bits) in Vp8LReferences.Find(image, width, options.Quality, lowEffort, search == 1, cacheBits, alsoWithoutCache, matches))
            {
                writer.Rewind(start);
                List<Vp8LHistogram> groups = Vp8LClusters.Build(tokens.Items, width, tileBits, bits, options.Quality, lowEffort, symbols, tiles);
                writer.Put(bits > 0 ? 1u | (uint)bits << 1 : 0, bits > 0 ? 5 : 1);
                writer.Put(groups.Count > 1 ? 1u : 0, 1);
                if (groups.Count > 1)
                {
                    uint[] map = new uint[tiles];
                    for (int i = 0; i < tiles; i++) map[i] = (uint)symbols[i] << 8;
                    writer.Put((uint)tileBits - 2, 3);
                    EncodeSmall(writer, map, tilesX, options.Quality, lowEffort);
                }
                StoreTokens(writer, tokens.Items, width, tileBits, symbols, StoreCodes(writer, groups, bits));
                foreach (Vp8LHistogram h in groups) h.Dispose();
                tokens.Dispose();
                KeepSmallest(writer, start, ref smallest);
            }
        }
        ArrayPool<uint>.Shared.Return(matches);
        UseSmallest(writer, start, smallest);
    }

    /// <summary>Codes one of the small images that describe transforms: one Huffman group, no cache.</summary>
    private static void EncodeSmall(Vp8LBitWriter writer, uint[] argb, int width, int quality, bool lowEffort)
    {
        uint[] matches = Vp8LReferences.FindMatches(argb, width, quality, lowEffort);
        Vp8LTokens tokens = Vp8LReferences.Find(argb, width, quality, false, false, 0, false, matches)[0].Tokens;
        ArrayPool<uint>.Shared.Return(matches);
        using Vp8LHistogram histogram = new(0);
        histogram.Add(tokens.Items);
        writer.Put(0, 1);
        StoreTokens(writer, tokens.Items, width, 0, [], StoreCodes(writer, [histogram], 0));
        tokens.Dispose();
    }

    private static Vp8LHuffman[] StoreCodes(Vp8LBitWriter writer, List<Vp8LHistogram> groups, int cacheBits)
    {
        Vp8LHuffman[] codes = new Vp8LHuffman[groups.Count * 5];
        RowParallel.For(codes.Length, 5000, i =>
        {
            ReadOnlySpan<uint> counts = groups[i / 5].Alphabet(i % 5);
            // The histogram may be padded.
            if (i % 5 == 0) counts = counts[..(Vp8LHistogram.Cache + (cacheBits > 0 ? 1 << cacheBits : 0))];
            codes[i] = new Vp8LHuffman(counts, 15);
        });
        foreach (Vp8LHuffman c in codes) c.Store(writer);
        return codes;
    }

    private static void StoreTokens(Vp8LBitWriter writer, ReadOnlySpan<Vp8LToken> tokens, int width, int tileBits, ReadOnlySpan<ushort> symbols, Vp8LHuffman[] codes)
    {
        int tilesX = Vp8LTransforms.Tiles(width, tileBits), x = 0, y = 0, tile = -1;
        Vp8LHuffman green = codes[0], red = codes[1], blue = codes[2], alpha = codes[3], distance = codes[4];
        foreach (ref readonly Vp8LToken t in tokens)
        {
            if (!symbols.IsEmpty)
            {
                int here = (y >> tileBits) * tilesX + (x >> tileBits);
                if (here != tile)
                {
                    tile = here;
                    int group = symbols[here] * 5;
                    (green, red, blue, alpha, distance) = (codes[group], codes[group + 1], codes[group + 2], codes[group + 3], codes[group + 4]);
                }
            }
            if (t.IsLiteral)
            {
                uint v = t.Value;
                int g = (int)(v >> 8 & 255), r = (int)(v >> 16 & 255), b = (int)(v & 255), a = (int)(v >> 24);
                int length = green.Lengths[g];
                writer.Put(green.Codes[g] | (uint)red.Codes[r] << length, length + red.Lengths[r]);
                length = blue.Lengths[b];
                writer.Put(blue.Codes[b] | (uint)alpha.Codes[a] << length, length + alpha.Lengths[a]);
                x++;
            }
            else if (t.IsCache)
            {
                int code = Vp8LHistogram.Cache + (int)t.Value;
                writer.Put(green.Codes[code], green.Lengths[code]);
                x++;
            }
            else
            {
                int code = Vp8LHistogram.Lengths + Vp8LToken.PrefixCode(t.Length, out int bits, out int extra), length = green.Lengths[code];
                writer.Put(green.Codes[code] | (uint)extra << length, length + bits);
                code = Vp8LToken.PrefixCode((int)t.Value, out bits, out extra);
                writer.Put(distance.Codes[code], distance.Lengths[code]);
                writer.Put((uint)extra, bits);
                x += t.Length;
            }
            while (x >= width)
            {
                Cancellation.Check();
                x -= width;
                y++;
            }
        }
        foreach (Vp8LHuffman c in codes) c.Dispose();
    }

    // ---- Palette ----

    /// <summary>The colours in ascending order, or null when there are more than 256.</summary>
    private static uint[]? FindPalette(ReadOnlySpan<uint> argb)
    {
        ColorTable table = new();
        uint previous = ~argb[0];
        foreach (uint c in argb)
        {
            if (c == previous) continue;
            previous = c;
            if (!table.Add(c)) return null;
        }
        uint[] palette = table.Colors.ToArray();
        Array.Sort(palette);
        return palette;
    }

    /// <summary>Hash table from colours to their number.</summary>
    private sealed class ColorTable
    {
        private readonly uint[] _keys = new uint[1024];
        private readonly short[] _numbers = new short[1024];
        internal readonly List<uint> Colors = [];

        internal bool Add(uint color)
        {
            int slot = Find(color);
            if (_numbers[slot] > 0) return true;
            if (Colors.Count == MaxPalette) return false;
            Colors.Add(color);
            _keys[slot] = color;
            _numbers[slot] = (short)Colors.Count;
            return true;
        }

        internal int this[uint color] => _numbers[Find(color)] - 1;

        private int Find(uint color)
        {
            int slot = (int)(color * 0x9E3779B1u >> 22);
            while (_numbers[slot] > 0 && _keys[slot] != color) slot = slot + 1 & 1023;
            return slot;
        }
    }

    private static uint[] MinimizeSteps(uint[] palette)
    {
        uint[] ordered = (uint[])palette.Clone();
        // When each channel only rises or only falls the order is good already.
        uint previous = 0;
        int signs = 0;
        foreach (uint c in palette)
        {
            uint d = Vp8LTransforms.Subtract(c, previous);
            for (int k = 0; k < 3; k++)
            {
                uint v = d >> (8 * k) & 255;
                if (v != 0) signs |= (v < 128 ? 1 : 2) << (2 * k);
            }
            previous = c;
        }
        if ((signs & signs >> 1 & 0b010101) == 0) return ordered;
        previous = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            int best = i;
            uint bestDistance = uint.MaxValue;
            for (int k = i; k < ordered.Length; k++)
            {
                uint d = Vp8LTransforms.Subtract(ordered[k], previous);
                uint distance = 9 * (Size(d & 255) + Size(d >> 8 & 255) + Size(d >> 16 & 255)) + Size(d >> 24);
                if (distance < bestDistance) (best, bestDistance) = (k, distance);
            }
            (ordered[i], ordered[best]) = (ordered[best], ordered[i]);
            previous = ordered[i];
        }
        return ordered;

        static uint Size(uint v) => v <= 128 ? v : 256 - v;
    }

    /// <summary>PaletteSortModifiedZeng(): colours that are often next to each other get numbers that are close.</summary>
    private static uint[] SortByNeighbours(ReadOnlySpan<uint> argb, int width, uint[] palette)
    {
        int count = palette.Length;
        if (count <= 1) return palette;
        // How often two colours touch, in both directions.
        uint[] pairs = new uint[count * count];
        ColorTable table = new();
        foreach (uint c in palette) table.Add(c);
        byte[] above = ArrayPool<byte>.Shared.Rent(width), row = ArrayPool<byte>.Shared.Rent(width);
        uint previous = ~argb[0];
        int index = 0;
        for (int start = 0; start < argb.Length; start += width)
        {
            Cancellation.Check();
            ReadOnlySpan<uint> line = argb.Slice(start, width);
            for (int x = 0; x < line.Length; x++)
            {
                if (line[x] != previous) index = table[previous = line[x]];
                row[x] = (byte)index;
                if (x > 0) Touch(pairs, index, row[x - 1]);
                if (start > 0) Touch(pairs, index, above[x]);
            }
            (above, row) = (row, above);
        }
        ArrayPool<byte>.Shared.Return(above);
        ArrayPool<byte>.Shared.Return(row);

        // The colour with the most neighbours, and its most frequent neighbour.
        int first = 0, second = 0;
        uint most = 0;
        for (int i = 0; i < count; i++)
        {
            uint sum = 0;
            foreach (uint n in pairs.AsSpan(i * count, count)) sum += n;
            if (sum > most) (most, first) = (sum, i);
        }
        most = 0;
        for (int i = 0; i < count; i++) if (pairs[first * count + i] > most) (most, second) = (pairs[first * count + i], i);

        // A list that grows at both ends, in a ring.
        int[] order = new int[count];
        (order[0], order[1]) = (first, second);
        int from = 0, to = 1, left = count - 2, best = 0;
        (int Index, uint Sum)[] sums = new (int, uint)[Math.Max(left, 1)];
        for (int i = 0, j = 0; i < count; i++)
        {
            if (i == first || i == second) continue;
            sums[j] = (i, pairs[i * count + first] + pairs[i * count + second]);
            if (sums[j].Sum > sums[best].Sum) best = j;
            j++;
        }
        while (left > 0)
        {
            int next = sums[best].Index, n = count - left, delta = 0;
            for (int j = 0; j < n; j++) delta += (n - 1 - 2 * j) * (int)pairs[next * count + order[(from + j) % count]];
            if (delta > 0) order[from = from == 0 ? count - 1 : from - 1] = next;
            else order[++to] = next;
            sums[best] = sums[--left];
            best = 0;
            for (int i = 0; i < left; i++)
            {
                sums[i].Sum += pairs[next * count + sums[i].Index];
                if (sums[i].Sum > sums[best].Sum) best = i;
            }
        }
        uint[] sorted = new uint[count];
        for (int i = 0; i < count; i++) sorted[i] = palette[order[(from + i) % count]];
        return sorted;

        void Touch(uint[] pairs, int a, int b)
        {
            if (a == b) return;
            pairs[a * count + b]++;
            pairs[b * count + a]++;
        }
    }

    /// <summary>Replaces colours by palette indices, up to eight of which share a pixel.</summary>
    private static void ApplyPalette(ReadOnlyMemory<uint> source, int width, int height, uint[] palette, int packing, uint[] target)
    {
        ColorTable table = new();
        foreach (uint c in palette) table.Add(c);
        int packed = Vp8LTransforms.Tiles(width, packing), depth = 8 >> packing, mask = (1 << packing) - 1;
        RowParallel.For(height, width * 2, y =>
        {
            ReadOnlySpan<uint> from = source.Span.Slice(y * width, width);
            Span<uint> to = target.AsSpan(y * packed, packed);
            to.Fill(Black);
            uint previous = palette[0];
            int index = 0;
            for (int x = 0; x < from.Length; x++)
            {
                if (from[x] != previous)
                {
                    previous = from[x];
                    index = table[previous];
                }
                to[x >> packing] |= (uint)index << (8 + depth * (x & mask));
            }
        });
    }

    // ---- Choice of transforms ----

    private const int Alpha = 0, AlphaDiff = 1, Green = 2, GreenDiff = 3, Red = 4, RedDiff = 5, Blue = 6, BlueDiff = 7,
        RedLessGreen = 8, RedDiffLessGreen = 9, BlueLessGreen = 10, BlueDiffLessGreen = 11, Hashed = 12, HistogramCount = 13;

    /// <summary>Estimates the size with each set of transforms from simple histograms.</summary>
    private static Tools Analyze(ReadOnlyMemory<uint> argb, int width, int height, uint[]? palette, int transformBits, out bool redBlueZero)
    {
        redBlueZero = true;
        if (palette is { Length: <= 16 }) return Tools.Palette;
        uint[] rented = ArrayPool<uint>.Shared.Rent(HistogramCount * 256);
        Memory<uint> all = rented.AsMemory(0, HistogramCount * 256);
        all.Span.Clear();
        object gate = new();
        RowParallel.ForRange(height, width * 12L, (from, to) =>
        {
            uint[] counts = ArrayPool<uint>.Shared.Rent(HistogramCount * 256);
            Span<uint> part = counts.AsSpan(0, HistogramCount * 256);
            part.Clear();
            CountPixels(argb.Span, width, from, to, part);
            lock (gate) System.Numerics.Tensors.TensorPrimitives.Add(all.Span, part, all.Span);
            ArrayPool<uint>.Shared.Return(counts);
        });
        Span<uint> h = all.Span;
        // The first difference is always 0.
        foreach (int k in (ReadOnlySpan<int>)[RedDiffLessGreen, BlueDiffLessGreen, RedDiff, GreenDiff, BlueDiff, AlphaDiff]) h[k * 256]++;
        float[] e = new float[HistogramCount];
        for (int k = 0; k < e.Length; k++) e[k] = Vp8LEntropy.Entropy(h.Slice(k * 256, 256));
        int tiles = Vp8LTransforms.Tiles(width, transformBits) * Vp8LTransforms.Tiles(height, transformBits);
        (Tools Tools, float Cost, int Red, int Blue)[] options =
        [
            (Tools.None, e[Alpha] + e[Red] + e[Green] + e[Blue], Red, Blue),
            (Tools.Spatial, e[AlphaDiff] + e[RedDiff] + e[GreenDiff] + e[BlueDiff] + tiles * MathF.Log2(14), RedDiff, BlueDiff),
            (Tools.SubtractGreen, e[Alpha] + e[RedLessGreen] + e[Green] + e[BlueLessGreen], RedLessGreen, BlueLessGreen),
            (Tools.Spatial | Tools.SubtractGreen, e[AlphaDiff] + e[RedDiffLessGreen] + e[GreenDiff] + e[BlueDiffLessGreen] + tiles * MathF.Log2(24), RedDiffLessGreen, BlueDiffLessGreen),
            (Tools.Palette, palette != null ? e[Hashed] + palette.Length * 8 : float.MaxValue, Red, Blue),
        ];
        (Tools Tools, float Cost, int Red, int Blue) best = options[0];
        foreach ((Tools Tools, float Cost, int Red, int Blue) o in options) if (o.Cost < best.Cost) best = o;
        redBlueZero = !h.Slice(best.Red * 256 + 1, 255).ContainsAnyExcept(0u) && !h.Slice(best.Blue * 256 + 1, 255).ContainsAnyExcept(0u);
        ArrayPool<uint>.Shared.Return(rented);
        return best.Tools;
    }

    private static void CountPixels(ReadOnlySpan<uint> argb, int width, int from, int to, Span<uint> h)
    {
        uint previous = argb[Math.Max(from * width - 1, 0)];
        for (int y = from; y < to; y++)
        {
            ReadOnlySpan<uint> row = argb.Slice(y * width, width), above = y > 0 ? argb.Slice((y - 1) * width, width) : [];
            for (int x = 0; x < row.Length; x++)
            {
                uint p = row[x], d = Vp8LTransforms.Subtract(p, previous);
                previous = p;
                if (d == 0 || (!above.IsEmpty && p == above[x])) continue;
                h[Alpha * 256 + (int)(p >> 24)]++;
                h[Red * 256 + (int)(p >> 16 & 255)]++;
                h[Green * 256 + (int)(p >> 8 & 255)]++;
                h[Blue * 256 + (int)(p & 255)]++;
                h[AlphaDiff * 256 + (int)(d >> 24)]++;
                h[RedDiff * 256 + (int)(d >> 16 & 255)]++;
                h[GreenDiff * 256 + (int)(d >> 8 & 255)]++;
                h[BlueDiff * 256 + (int)(d & 255)]++;
                h[RedLessGreen * 256 + (int)((p >> 16) - (p >> 8) & 255)]++;
                h[BlueLessGreen * 256 + (int)(p - (p >> 8) & 255)]++;
                h[RedDiffLessGreen * 256 + (int)((d >> 16) - (d >> 8) & 255)]++;
                h[BlueDiffLessGreen * 256 + (int)(d - (d >> 8) & 255)]++;
                h[Hashed * 256 + (int)((uint)(((ulong)p + (p >> 19)) * 0x39c5fba7) >> 24)]++;
            }
        }
    }
}
