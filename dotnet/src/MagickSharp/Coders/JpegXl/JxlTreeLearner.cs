// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Samples in these channels and streams are multiples of a number (ModularMultiplierInfo).</summary>
internal readonly record struct JxlMultiplier(int ChannelFrom, int ChannelTo, int StreamFrom, int StreamTo, int Value);

/// <summary>A sample of the pixels of some streams, with the residual of each predictor and the quantised properties (TreeSamples).</summary>
internal sealed class JxlTreeSamples(JxlPredictor[] predictors, int[] properties) : IDisposable
{
    internal const int PropertyRange = 511;
    private const int Clamp = 512;
    private static readonly JxlUintConfig Config = new(4, 1, 2);

    internal readonly JxlPredictor[] Predictors = predictors;
    internal readonly int[] Properties = properties;
    internal byte[][] Tokens = NewColumns(predictors.Length), ExtraBits = NewColumns(predictors.Length), Values = NewColumns(properties.Length);
    internal ushort[] Counts = [];
    /// <summary>Distinct samples, and all of them.</summary>
    internal int Count, Total;
    internal long Pixels;
    /// <summary>A property is above threshold i when its quantised value is above i.</summary>
    internal int[][] Thresholds = [];
    private byte[][] _mapping = [];
    private int[] _table = [];

    private static byte[][] NewColumns(int n)
    {
        byte[][] c = new byte[n][];
        c.AsSpan().Fill([]);
        return c;
    }

    public void Dispose()
    {
        foreach (byte[][] columns in (ReadOnlySpan<byte[][]>)[Tokens, ExtraBits, Values])
        {
            foreach (byte[] c in columns) if (c.Length > 0) ArrayPool<byte>.Shared.Return(c);
            columns.AsSpan().Fill([]);
        }
        if (Counts.Length > 0) ArrayPool<ushort>.Shared.Return(Counts);
        if (_table.Length > 0) ArrayPool<int>.Shared.Return(_table);
        (Counts, _table) = ([], []);
    }

    private void Allocate(int size)
    {
        foreach (byte[][] columns in (ReadOnlySpan<byte[][]>)[Tokens, ExtraBits, Values])
            foreach (ref byte[] c in columns.AsSpan()) c = ArrayPool<byte>.Shared.Rent(size);
        Counts = ArrayPool<ushort>.Shared.Rent(size);
    }

    // ---- Quantisation of the properties ----

    /// <summary>Statistics of a few pixels, to choose the thresholds with (CollectPixelSamples).</summary>
    internal sealed class Statistics
    {
        internal readonly int[] Pixels = new int[Clamp * 2 + 1], Differences = new int[Clamp * 2 + 1];
        internal readonly Dictionary<int, long> Channels = [], Streams = [];

        internal void Add(JxlModularImage image, int stream, float repeats, int maxSize)
        {
            if (repeats <= 0) return;
            // Every n-th pixel, but never the same columns in each row.
            int step = Math.Max(1, (int)(1 / Math.Min(repeats * 0.1f, 0.99f))) | 1, skip = 0;
            for (int i = 0; i < image.Channels.Count; i++)
            {
                JxlChannel c = image.Channels[i];
                if (c.Width <= 1 || c.Height == 0) continue;
                if (i >= image.MetaChannels && (c.Width > maxSize || c.Height > maxSize)) break;
                long size = (long)c.Width * c.Height;
                Channels[i] = Channels.GetValueOrDefault(i) + size;
                Streams[stream] = Streams.GetValueOrDefault(stream) + size;
                for (int y = 0; y < c.Height; y++)
                {
                    ReadOnlySpan<int> row = c.Row(y);
                    int x = skip;
                    for (; x < row.Length; x += step)
                    {
                        Pixels[Math.Clamp(row[x], -Clamp, Clamp) + Clamp]++;
                        Differences[(int)Math.Clamp((long)row[x] - row[x == 0 ? 1 : x - 1], -Clamp, Clamp) + Clamp]++;
                    }
                    skip = (x - row.Length) % step;
                }
            }
        }

        internal void Add(Statistics other)
        {
            for (int i = 0; i < Pixels.Length; i++)
            {
                Pixels[i] += other.Pixels[i];
                Differences[i] += other.Differences[i];
            }
            foreach ((int k, long v) in other.Channels) Channels[k] = Channels.GetValueOrDefault(k) + v;
            foreach ((int k, long v) in other.Streams) Streams[k] = Streams.GetValueOrDefault(k) + v;
        }
    }

    /// <summary>QuantizeHistogram(): thresholds that divide the values into about equal parts.</summary>
    private static int[] Divide(ReadOnlySpan<long> histogram, int parts, int offset)
    {
        List<int> thresholds = [];
        long sum = 0, seen = 0, part = 0;
        foreach (long h in histogram) sum += h;
        for (int i = 0; i + 1 < histogram.Length; i++)
        {
            seen += histogram[i];
            if (seen <= (part + 1) * sum / parts) continue;
            thresholds.Add(i + offset);
            while (seen >= (part + 1) * sum / parts) part++;
        }
        return thresholds.ToArray();
    }

    private static int[] Divide(int[] values, bool absolute, int parts)
    {
        long[] h = new long[values.Length];
        for (int i = 0; i < values.Length; i++) h[absolute ? Math.Abs(i - Clamp) + Clamp : i] += values[i];
        int first = h.AsSpan().IndexOfAnyExcept(0);
        return first < 0 ? [] : Divide(h.AsSpan(first), parts, first - Clamp);
    }

    private static int[] Divide(Dictionary<int, long> counts, int parts)
    {
        long[] h = new long[counts.Count == 0 ? 0 : counts.Keys.Max() + 1];
        foreach ((int k, long v) in counts) h[k] = v;
        return Divide(h, parts, 0);
    }

    private static readonly int[] WeightedSmall = [-127, -63, -31, -15, -7, -3, -1, 0, 1, 3, 7, 15, 31, 63, 127];
    private static readonly int[] WeightedMedium =
        [-255, -191, -127, -95, -63, -47, -31, -23, -15, -11, -7, -5, -3, -1, 0, 1, 3, 5, 7, 11, 15, 23, 31, 47, 63, 95, 127, 191, 255];
    private static readonly int[] WeightedLarge =
    [
        -255, -223, -191, -159, -127, -111, -95, -79, -63, -55, -47, -39, -31, -27, -23, -19, -15, -13, -11, -9, -7, -6, -5, -4, -3, -2, -1, 0,
        1, 2, 3, 4, 5, 6, 7, 9, 11, 13, 15, 19, 23, 27, 31, 39, 47, 55, 63, 79, 95, 111, 127, 159, 191, 223, 255,
    ];

    /// <summary>PreQuantizeProperties().</summary>
    internal void ChooseThresholds(Statistics s, int maxValues, ReadOnlySpan<JxlMultiplier> multipliers, int channels, int streamFrom, int streamTo)
    {
        SortedSet<int> channelBounds = [], streamBounds = [];
        foreach (JxlMultiplier m in multipliers)
        {
            if (m.ChannelFrom != 0) channelBounds.Add(m.ChannelFrom - 1);
            if (m.ChannelTo != channels) channelBounds.Add(m.ChannelTo - 1);
            if (m.StreamFrom != streamFrom) streamBounds.Add(m.StreamFrom - 1);
            if (m.StreamTo != streamTo) streamBounds.Add(m.StreamTo - 1);
        }
        int[] coordinates = new int[maxValues - 1];
        for (int i = 0; i < coordinates.Length; i++) coordinates[i] = (i + 1) * 256 / maxValues - 1;
        Thresholds = new int[Properties.Length][];
        _mapping = new byte[Properties.Length][];
        for (int i = 0; i < Properties.Length; i++)
        {
            int p = Properties[i], reference = (p - JxlTree.FixedProperties) % JxlTree.PropertiesPerReference;
            bool own = p < JxlTree.FixedProperties;
            int[] t = p switch
            {
                0 => channelBounds.Count > 0 ? channelBounds.ToArray() : Divide(s.Channels, maxValues),
                1 => streamBounds.Count > 0 ? streamBounds.ToArray() : Divide(s.Streams, maxValues),
                2 or 3 => coordinates,
                JxlTree.WeightedProperty => maxValues < 32 ? WeightedSmall : maxValues < 64 ? WeightedMedium : WeightedLarge,
                _ when p is 6 or 7 or 8 || !own && reference == 1 => Divide(s.Pixels, false, maxValues),
                _ when p is 4 or 5 || !own && reference == 0 => Divide(s.Pixels, true, maxValues),
                _ when !own && reference == 2 => Divide(s.Differences, true, maxValues),
                _ => Divide(s.Differences, false, maxValues),
            };
            if (t.Length > 255) t = t[..255];
            byte[] map = new byte[PropertyRange * 2 + 1];
            for (int j = 0, mapped = 0; j < map.Length; j++)
            {
                while (mapped < t.Length && j - PropertyRange > t[mapped]) mapped++;
                map[j] = (byte)mapped;
            }
            (Thresholds[i], _mapping[i]) = (t, map);
        }
    }

    internal byte Quantize(int property, int value)
    {
        int n = 0;
        foreach (int t in Thresholds[property]) if (value > t) n++;
        return (byte)n;
    }

    // ---- Collecting ----

    /// <summary>GatherTreeData() for the channels of one stream.</summary>
    internal void Gather(JxlModularImage image, int stream, float repeats, int maxSize, JxlTreeSamples quantized)
    {
        _mapping = [.. quantized._mapping];
        for (int i = 0; i < _mapping.Length; i++)
        {
            // Constant for the whole stream, and maybe out of the range of the table.
            if (Properties[i] != 1) continue;
            _mapping[i] = new byte[PropertyRange * 2 + 1];
            _mapping[i].AsSpan().Fill(quantized.Quantize(i, stream));
        }
        long pixels = 0, size = 0;
        int last = 0;
        for (; last < image.Channels.Count; last++)
        {
            JxlChannel c = image.Channels[last];
            if (last >= image.MetaChannels && (c.Width > maxSize || c.Height > maxSize)) break;
            long n = (long)c.Width * c.Height;
            pixels += n;
            size += (long)(Math.Max(Math.Min(repeats, 1), Math.Min(1, 1024.0 / Math.Max(n, 1))) * n * 1.05) + 1024;
        }
        if (pixels == 0) return;
        size = Math.Min(size, pixels);
        Allocate(CoderSupport.Size(size));
        int tableSize = (int)BitOperations.RoundUpToPowerOf2((ulong)(size * 3 / 2));
        _table = ArrayPool<int>.Shared.Rent(tableSize);
        _table.AsSpan(0, tableSize).Fill(-1);
        for (int i = 0; i < last; i++)
            if (image.Channels[i].Width > 0 && image.Channels[i].Height > 0) Gather(image, i, stream, repeats, (int)size, tableSize - 1);
        ArrayPool<int>.Shared.Return(_table);
        _table = [];
    }

    private void Gather(JxlModularImage image, int index, int stream, float repeats, int capacity, int mask)
    {
        JxlChannel c = image.Channels[index];
        double fraction = Math.Min(repeats, 1);
        if (fraction > 0) fraction = Math.Max(fraction, Math.Min(1, 1024.0 / ((double)c.Width * c.Height)));
        ulong threshold = (ulong)(uint.MaxValue * fraction), s0 = 0x94D049BB133111EB, s1 = 0xBF58476D1CE4E5B9;
        int references = Math.Max(0, Properties.Max() + 1 - JxlTree.FixedProperties + 3) / JxlTree.PropertiesPerReference;
        int perPixel = references * JxlTree.PropertiesPerReference;
        int[] extra = references > 0 ? ArrayPool<int>.Shared.Rent(CoderSupport.Size((long)c.Width * perPixel)) : [];
        Span<int> p = new int[JxlTree.FixedProperties + perPixel];
        (p[0], p[1]) = (index, stream);
        bool weighted = Predictors.Contains(JxlPredictor.Weighted) || Properties.Contains(JxlTree.WeightedProperty);
        JxlWeighted state = new(image.Weighted, c.Width);
        Span<byte> key = stackalloc byte[64 + 28];
        key = key[..(Properties.Length + Predictors.Length * 2)];
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            ReadOnlySpan<int> above = y > 0 ? c.Row(y - 1) : row, above2 = y > 1 ? c.Row(y - 2) : above;
            (p[2], p[9]) = (y, 0);
            if (references > 0) image.PrepareReferences(index, y, extra, perPixel);
            state.StartRow(y);
            for (int x = 0; x < row.Length; x++)
            {
                long left = x > 0 ? row[x - 1] : y > 0 ? above[x] : 0, top = y > 0 ? above[x] : left;
                long topLeft = x > 0 && y > 0 ? above[x - 1] : left, topRight = y > 0 && x + 1 < row.Length ? above[x + 1] : top;
                long topTop = y > 1 ? above2[x] : top, leftLeft = x > 1 ? row[x - 2] : left;
                JxlModularImage.SetProperties(p, x, left, top, topLeft, topRight, topTop, leftLeft);
                long guess = 0;
                if (weighted)
                {
                    guess = state.Predict(x, top, left, topRight, topLeft, topTop);
                    p[15] = state.Property;
                    state.Update(row[x], x);
                }
                ulong a = s0, b = s1, random = a + b;
                s0 = b;
                a ^= a << 23;
                s1 = a ^ b ^ a >> 18 ^ b >> 5;
                Pixels++;
                if (random >> 32 > threshold || Count >= capacity) continue;
                Total++;
                if (perPixel > 0) extra.AsSpan(x * perPixel, perPixel).CopyTo(p[16..]);
                int n = 0;
                ulong hash = 0x1e35a7bd;
                for (int i = 0; i < _mapping.Length; i++)
                {
                    byte q = _mapping[i][Math.Clamp(p[Properties[i]], -PropertyRange, PropertyRange) + PropertyRange];
                    key[n++] = q;
                    hash = hash * 0x1e35a7bd1e35a7bd ^ q;
                }
                foreach (JxlPredictor predictor in Predictors)
                {
                    long prediction = predictor == JxlPredictor.Weighted ? guess
                        : JxlModularImage.PredictOne(predictor, left, top, topTop, topLeft, topRight, leftLeft, x + 2 < row.Length && y > 0 ? above[x + 2] : topRight, 0);
                    Config.Encode(JxlBitWriter.PackSigned((int)(row[x] - prediction)), out uint token, out int bits, out _);
                    key[n++] = (byte)token;
                    key[n++] = (byte)bits;
                    hash = (hash * 0x1e35a7bd1e35a7bd ^ token) * 0x1e35a7bd ^ (uint)bits;
                }
                Add(key, (int)(hash * 0x9E3779B97F4A7C15 >> 32) & mask);
            }
        }
        state.Dispose();
        if (references > 0) ArrayPool<int>.Shared.Return(extra);
    }

    /// <summary>Adds a sample, or counts it with an equal one.</summary>
    private void Add(ReadOnlySpan<byte> key, int slot)
    {
        ref int entry = ref _table[slot];
        if (entry >= 0 && Counts[entry] < ushort.MaxValue && IsSame(entry, key))
        {
            Counts[entry]++;
            return;
        }
        if (entry < 0) entry = Count;
        int n = 0;
        foreach (byte[] v in Values) v[Count] = key[n++];
        for (int i = 0; i < Tokens.Length; i++)
        {
            Tokens[i][Count] = key[n++];
            ExtraBits[i][Count] = key[n++];
        }
        Counts[Count++] = 1;
    }

    private bool IsSame(int at, ReadOnlySpan<byte> key)
    {
        int n = 0;
        foreach (byte[] v in Values) if (v[at] != key[n++]) return false;
        for (int i = 0; i < Tokens.Length; i++)
        {
            if (Tokens[i][at] != key[n++]) return false;
            if (ExtraBits[i][at] != key[n++]) return false;
        }
        return true;
    }

    /// <summary>Takes the samples of all parts, and disposes them.</summary>
    internal void Join(JxlTreeSamples[] parts)
    {
        long size = 0;
        foreach (JxlTreeSamples p in parts) size += p.Count;
        if (size > 0) Allocate(CoderSupport.Size(size));
        foreach (JxlTreeSamples p in parts)
        {
            Append(p.Values, Values, p.Count);
            Append(p.Tokens, Tokens, p.Count);
            Append(p.ExtraBits, ExtraBits, p.Count);
            p.Counts.AsSpan(0, p.Count).CopyTo(Counts.AsSpan(Count));
            Count += p.Count;
            Total += p.Total;
            Pixels += p.Pixels;
            p.Dispose();
        }

        void Append(byte[][] from, byte[][] to, int count)
        {
            for (int i = 0; i < to.Length; i++) if (count > 0) from[i].AsSpan(0, count).CopyTo(to[i].AsSpan(Count));
        }
    }

    /// <summary>Puts the samples with a value up to <paramref name="value"/> first.</summary>
    internal void Partition(int from, int to, int property, byte value)
    {
        byte[] v = Values[property];
        int[] pairs = ArrayPool<int>.Shared.Rent(to - from + 1);
        int n = 0;
        for (int i = from, j = to - 1; ; i++, j--)
        {
            while (i < j && v[i] <= value) i++;
            while (i < j && v[j] > value) j--;
            if (i >= j) break;
            pairs[n++] = i;
            pairs[n++] = j;
        }
        ReadOnlySpan<int> swaps = pairs.AsSpan(0, n);
        foreach (byte[] c in Values) Swap(c, swaps);
        foreach (byte[] c in Tokens) Swap(c, swaps);
        foreach (byte[] c in ExtraBits) Swap(c, swaps);
        Swap(Counts, swaps);
        ArrayPool<int>.Shared.Return(pairs);

        static void Swap<T>(T[] c, ReadOnlySpan<int> pairs)
        {
            for (; pairs.Length >= 2; pairs = pairs[2..]) (c[pairs[0]], c[pairs[1]]) = (c[pairs[1]], c[pairs[0]]);
        }
    }
}

/// <summary>Finds the tree that codes samples with the fewest bits (enc_ma.cc).</summary>
internal static class JxlTreeLearner
{
    private const int ParallelSamples = 1 << 15;

    private struct Split()
    {
        internal int Property, Value, Position;
        internal float Left = float.MaxValue, Right = float.MaxValue;
        internal JxlPredictor LeftPredictor, RightPredictor;

        internal readonly float Cost => Left + Right;
    }

    private sealed class Node
    {
        internal int From, To;
        internal ulong Used;
        internal (int ChannelFrom, int ChannelTo, int StreamFrom, int StreamTo) Range;
        internal JxlPredictor Predictor;
        internal int Multiplier = 1;
        internal int Property = -1, SplitValue;
        /// <summary>Above lies left of the split in the tree: values above it.</summary>
        internal Node? Above, Below;
    }

    /// <summary>ComputeBestTree().</summary>
    internal static List<JxlTreeNode> Learn(JxlTreeSamples samples, float threshold, JxlMultiplier[] multipliers, (int, int, int, int) range, float fastDecode)
    {
        Node root = new() { To = samples.Count, Predictor = samples.Predictors[0], Range = range };
        List<Node> level = [root];
        while (level.Count > 0)
        {
            List<Node> small = [], next = [];
            foreach (Node n in level)
            {
                if (n.From == n.To) continue;
                Cancellation.Check();
                if (n.To - n.From > ParallelSamples) Improve(samples, n, threshold, multipliers, fastDecode, true);
                else small.Add(n);
                Children(n, next);
            }
            long work = 0;
            foreach (Node n in small) work += n.To - n.From;
            // Small nodes are finished with all that is below them.
            RowParallel.For(small.Count, small.Count == 0 ? 0 : work / small.Count * samples.Properties.Length * 16, i =>
            {
                Stack<Node> stack = new([small[i]]);
                List<Node> children = [];
                while (stack.TryPop(out Node? n))
                {
                    if (n.From == n.To) continue;
                    Improve(samples, n, threshold, multipliers, fastDecode, false);
                    Children(n, children);
                    foreach (Node c in children) stack.Push(c);
                    children.Clear();
                }
            });
            level = next;
        }
        return Flatten(root);

        static void Children(Node n, List<Node> to)
        {
            if (n.Property < 0) return;
            to.Add(n.Above!);
            to.Add(n.Below!);
        }
    }

    private static List<JxlTreeNode> Flatten(Node root)
    {
        List<JxlTreeNode> nodes = [];
        Queue<Node> queue = [];
        queue.Enqueue(root);
        while (queue.TryDequeue(out Node? n))
        {
            if (n.Property < 0)
            {
                nodes.Add(new() { Property = -1, Predictor = n.Predictor, Multiplier = n.Multiplier });
                continue;
            }
            int child = nodes.Count + queue.Count + 1;
            nodes.Add(new() { Property = n.Property, SplitValue = n.SplitValue, Left = child, Right = child + 1, Multiplier = 1 });
            queue.Enqueue(n.Above!);
            queue.Enqueue(n.Below!);
        }
        return nodes;
    }

    /// <summary>EstimateBits(): entropy, where rare symbols cost as if they had the least frequency.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EstimateBits(ReadOnlySpan<int> counts, int total)
    {
        if (total == 0) return 0;
        Vector512<int> min = Vector512.Create(total + JxlHistograms.TableSize - 1 >> JxlHistograms.LogTableSize), sum = Vector512<int>.Zero;
        for (ReadOnlySpan<int> a = counts; a.Length >= 16; a = a[16..])
        {
            Vector512<int> c = Vector512.Create(a);
            sum += Vector512.AndNot(Vector512.Max(c, min), Vector512.Equals(c, Vector512<int>.Zero));
        }
        int rounded = Vector512.Sum(sum);
        Vector512<float> inverse = Vector512.Create(1f / rounded), bits = Vector512<float>.Zero;
        Vector512<int> all = Vector512.Create(rounded);
        for (ReadOnlySpan<int> a = counts; a.Length >= 16; a = a[16..])
        {
            Vector512<int> c = Vector512.Create(a), r = Vector512.Max(c, min);
            Vector512<float> cost = Vector512.ConvertToSingle(c) * JxlColor.Log2(Vector512.ConvertToSingle(r) * inverse);
            bits -= Vector512.AndNot(cost, (Vector512.Equals(c, Vector512<int>.Zero) | Vector512.Equals(r, all)).AsSingle());
        }
        return Vector512.Sum(bits);
    }

    /// <summary>FindBestSplit() for one node: splits it if that saves more than the threshold.</summary>
    private static void Improve(JxlTreeSamples samples, Node node, float threshold, JxlMultiplier[] multipliers, float fastDecode, bool parallel)
    {
        int from = node.From, count = node.To - from, predictors = samples.Predictors.Length, properties = samples.Properties.Length;
        int symbols = 0;
        foreach (byte[] t in samples.Tokens) symbols = Math.Max(symbols, Max(t.AsSpan(from, count)) + 1);
        symbols = symbols + 15 & ~15;
        int[] counts = ArrayPool<int>.Shared.Rent(symbols * predictors);
        counts.AsSpan(0, symbols * predictors).Clear();
        Span<long> extra = stackalloc long[predictors];
        int total = 0;
        for (int p = 0; p < predictors; p++)
        {
            Span<int> c = counts.AsSpan(p * symbols, symbols);
            ReadOnlySpan<byte> tokens = samples.Tokens[p].AsSpan(from, count), bits = samples.ExtraBits[p].AsSpan(from, count);
            ReadOnlySpan<ushort> times = samples.Counts.AsSpan(from, count);
            long sum = 0;
            total = 0;
            for (int i = 0; i < tokens.Length; i++)
            {
                int n = times[i];
                c[tokens[i]] += n;
                sum += bits[i] * n;
                total += n;
            }
            extra[p] = sum;
        }
        int own = Array.IndexOf(samples.Predictors, node.Predictor);
        float baseBits = EstimateBits(counts.AsSpan(own * symbols, symbols), total) + extra[own];

        Split best = new();
        bool forced = false;
        foreach (JxlMultiplier m in multipliers)
        {
            if (!Intersect(node.Range, m, out int axis, out int value)) continue;
            if (axis < 0)
            {
                node.Multiplier = m.Value;
                break;
            }
            forced = true;
            best = new()
            {
                Property = axis, Value = samples.Quantize(axis, value), Left = baseBits / 2 - threshold, Right = baseBits / 2 - threshold,
                LeftPredictor = node.Predictor, RightPredictor = node.Predictor,
            };
            break;
        }
        if (!forced && baseBits > threshold)
        {
            Split[] found = new Split[properties * 2];
            long[] extras = extra.ToArray();
            RowParallel.For(properties, parallel ? (long)count * predictors * 2 : 0, p => Scan(samples, node, p, counts, extras, total, symbols, threshold, found.AsSpan(p * 2, 2)));
            // Splits by channel or stream, those that make a side cost nothing, those that need the weighted predictor, and the others.
            Split constant = new(), fixedSplit = new(), weighted = new(), other = new();
            for (int p = 0; p < properties; p++)
            {
                if (samples.Properties[p] < JxlTree.StaticProperties)
                {
                    if (found[p * 2].Cost < constant.Cost) constant = found[p * 2];
                    if (found[p * 2 + 1].Cost < fixedSplit.Cost) fixedSplit = found[p * 2 + 1];
                }
                else
                {
                    if (found[p * 2].Cost < weighted.Cost) weighted = found[p * 2];
                    if (found[p * 2 + 1].Cost < other.Cost) other = found[p * 2 + 1];
                }
            }
            best = weighted;
            if (other.Cost + threshold < baseBits && other.Cost <= fastDecode * best.Cost) best = other;
            if (fixedSplit.Cost + threshold < baseBits && fixedSplit.Cost <= fastDecode * best.Cost) best = fixedSplit;
            if (constant.Cost + threshold < baseBits) best = constant;
        }
        ArrayPool<int>.Shared.Return(counts);
        if (!forced && !(best.Cost + threshold < baseBits)) return;

        int position = from;
        foreach (byte v in samples.Values[best.Property].AsSpan(from, count)) if (v <= best.Value) position++;
        if (!forced && (position == from || position == node.To)) return;
        int property = samples.Properties[best.Property], split = samples.Thresholds[best.Property][best.Value];
        samples.Partition(from, node.To, best.Property, (byte)best.Value);
        ulong used = node.Used | (property >= JxlTree.StaticProperties ? 1ul << best.Property : 0);
        var below = node.Range;
        var above = node.Range;
        if (property == 0) below.ChannelTo = above.ChannelFrom = split + 1;
        if (property == 1) below.StreamTo = above.StreamFrom = split + 1;
        (node.Property, node.SplitValue) = (property, split);
        node.Below = new() { From = from, To = position, Used = used, Range = below, Predictor = best.LeftPredictor };
        node.Above = new() { From = position, To = node.To, Used = used, Range = above, Predictor = best.RightPredictor };
        // A side without samples still may need its multiplier.
        if (forced) foreach (Node n in (ReadOnlySpan<Node>)[node.Below, node.Above])
            if (n.From == n.To) foreach (JxlMultiplier m in multipliers)
                if (Intersect(n.Range, m, out int axis, out _) && axis < 0) n.Multiplier = m.Value;
    }

    private static int Max(ReadOnlySpan<byte> v)
    {
        Vector512<byte> max = Vector512<byte>.Zero;
        for (; v.Length >= 64; v = v[64..]) max = Vector512.Max(max, Vector512.Create(v));
        int m = 0;
        for (int i = 0; i < 64; i++) m = Math.Max(m, max[i]);
        foreach (byte b in v) m = Math.Max(m, b);
        return m;
    }

    /// <summary>BoxIntersects(). False if the ranges have nothing in common. The axis is -1 if the multiplier covers the node.</summary>
    private static bool Intersect((int ChannelFrom, int ChannelTo, int StreamFrom, int StreamTo) node, JxlMultiplier m, out int axis, out int value)
    {
        (axis, value) = (-1, 0);
        return One(0, node.ChannelFrom, node.ChannelTo, m.ChannelFrom, m.ChannelTo, ref axis, ref value)
            && One(1, node.StreamFrom, node.StreamTo, m.StreamFrom, m.StreamTo, ref axis, ref value);

        static bool One(int which, int from, int to, int f, int t, ref int axis, ref int value)
        {
            if (f >= to || t <= from) return false;
            if (f <= from && t >= to) return true;
            (axis, value) = (which, f > from ? f - 1 : t - 1);
            return true;
        }
    }

    /// <summary>The best splits by one property: [0] one that is special, [1] one that is not.</summary>
    private static void Scan(JxlTreeSamples samples, Node node, int p, int[] counts, long[] extra, int total, int symbols, float threshold, Span<Split> found)
    {
        found[0] = new();
        found[1] = new();
        int from = node.From, count = node.To - from, values = samples.Thresholds[p].Length + 1, predictors = samples.Predictors.Length;
        if (values < 2) return;
        ReadOnlySpan<byte> v = samples.Values[p].AsSpan(from, count);
        ReadOnlySpan<ushort> times = samples.Counts.AsSpan(from, count);
        int size = values * symbols;
        int[] rented = ArrayPool<int>.Shared.Rent(size + symbols * 2);
        Span<int> byValue = rented.AsSpan(0, size), above = rented.AsSpan(size, symbols), below = rented.AsSpan(size + symbols, symbols);
        Span<long> extraByValue = stackalloc long[256];
        Span<bool> used = stackalloc bool[256];
        Span<float> bestLeft = stackalloc float[256], bestRight = stackalloc float[256], leftPenalty = stackalloc float[256], rightPenalty = stackalloc float[256];
        Span<JxlPredictor> left = stackalloc JxlPredictor[256], right = stackalloc JxlPredictor[256];
        used.Clear();
        bestLeft.Fill(float.MaxValue);
        bestRight.Fill(float.MaxValue);
        leftPenalty.Clear();
        rightPenalty.Clear();
        foreach (byte b in v) used[b] = true;
        int first = used.IndexOf(true), last = used.LastIndexOf(true);
        float changePenalty = 800f / (100f + threshold);
        for (int k = 0; k < predictors && last > first; k++)
        {
            JxlPredictor predictor = samples.Predictors[k];
            byValue.Clear();
            extraByValue.Clear();
            ReadOnlySpan<byte> tokens = samples.Tokens[k].AsSpan(from, count), bits = samples.ExtraBits[k].AsSpan(from, count);
            for (int i = 0; i < tokens.Length; i++)
            {
                int n = times[i], value = v[i];
                byValue[value * symbols + tokens[i]] += n;
                extraByValue[value] += bits[i] * n;
            }
            counts.AsSpan(k * symbols, symbols).CopyTo(above);
            below.Clear();
            float penalty = predictor != node.Predictor && node.Predictor != JxlPredictor.Weighted ? changePenalty : 0;
            if (predictor == JxlPredictor.Weighted) penalty += 1e-8f;
            if (predictor == JxlPredictor.Zero) penalty -= 1e-8f;
            long extraBelow = 0;
            int totalBelow = 0;
            for (int i = first; i < last; i++)
            {
                if (!used[i]) continue;
                extraBelow += extraByValue[i];
                ReadOnlySpan<int> here = byValue.Slice(i * symbols, symbols);
                Span<int> a = above, b = below;
                Vector512<int> moved = Vector512<int>.Zero;
                for (; here.Length >= 16; here = here[16..], a = a[16..], b = b[16..])
                {
                    Vector512<int> h = Vector512.Create(here);
                    moved += h;
                    (Vector512.Create<int>(a) - h).CopyTo(a);
                    (Vector512.Create<int>(b) + h).CopyTo(b);
                }
                totalBelow += Vector512.Sum(moved);
                float r = EstimateBits(above, total - totalBelow) + (extra[k] - extraBelow), l = EstimateBits(below, totalBelow) + extraBelow;
                if (r + penalty < bestRight[i] + rightPenalty[i]) (bestRight[i], rightPenalty[i], right[i]) = (r, penalty, predictor);
                if (l + penalty < bestLeft[i] + leftPenalty[i]) (bestLeft[i], leftPenalty[i], left[i]) = (l, penalty, predictor);
            }
        }
        ArrayPool<int>.Shared.Return(rented);

        int property = samples.Properties[p];
        for (int i = first; i < last; i++)
        {
            if (!used[i]) continue;
            float l = bestLeft[i], r = bestRight[i];
            bool special = property < JxlTree.StaticProperties ? l == 0 || r == 0
                : property == JxlTree.WeightedProperty && (node.Used & 1ul << p) == 0
                    || (left[i] == JxlPredictor.Weighted || right[i] == JxlPredictor.Weighted) && node.Predictor != JxlPredictor.Weighted;
            ref Split best = ref found[special ? 0 : 1];
            if (l + r < best.Cost)
                best = new() { Property = p, Value = i, Left = l, Right = r, LeftPredictor = left[i], RightPredictor = right[i] };
        }
    }
}
