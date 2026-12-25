// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>What the user asked for (CompressParams).</summary>
internal readonly record struct JxlEncoderSettings(float Distance = 1, int Effort = 7, int DecodingSpeed = 0)
{
    internal bool IsLossless => Distance == 0;
}

internal enum JxlTreeKind { Learn, WeightedDc, GradientDc, Metadata, MetadataFast }

/// <summary>Writes the modular parts of a frame (ModularFrameEncoder): all of it, or the lowest frequencies, parameters and alpha of a lossy one.</summary>
internal sealed class JxlModularEncoder : IDisposable
{
    private const int QuantTables = 17;

    private sealed class Stream(JxlModularImage image) : IDisposable
    {
        internal readonly JxlModularImage Image = image;
        internal readonly JxlTokens Tokens = new();
        /// <summary>For each channel its position in the picture; -1 for those that belong to the stream only.</summary>
        internal readonly List<int> Source = [];
        internal JxlTreeKind Kind;
        internal int MaxSize = 0xFFFFFF;
        internal int Width;

        public void Dispose()
        {
            Image.Release();
            Tokens.Dispose();
        }
    }

    private readonly JxlEncoderSettings _settings;
    private readonly JxlFrameSize _size;
    private readonly Stream?[] _streams;
    /// <summary>First streams of the parts that get a tree of their own.</summary>
    private readonly int[] _parts;
    private readonly bool _isModular;
    private bool _squeezed;
    private readonly List<JxlMultiplier> _multipliers = [];
    private JxlTree? _tree;
    private readonly JxlTokens _treeTokens = new();
    private JxlEntropyCode? _code;

    internal JxlModularEncoder(JxlEncoderSettings settings, JxlFrameSize size, bool modular)
    {
        (_settings, _size, _isModular, _squeezed) = (settings, size, modular, !modular);
        _streams = new Stream?[ModularAc(size.Groups)];
        _parts = modular ? [0, _streams.Length] : [0, VarDctDc(0), ModularDc(0), Metadata(0), Metadata(size.DcGroups), ModularAc(0), _streams.Length];
    }

    internal int VarDctDc(int group) => 1 + group;
    internal int ModularDc(int group) => 1 + _size.DcGroups + group;
    internal int Metadata(int group) => 1 + 2 * _size.DcGroups + group;
    internal int ModularAc(int group) => 1 + 3 * _size.DcGroups + QuantTables + group;

    public void Dispose()
    {
        foreach (Stream? s in _streams) s?.Dispose();
        _treeTokens.Dispose();
        _code?.Dispose();
    }

    /// <summary>The number of colors that a palette may have.</summary>
    private const int PaletteColors = 1024;

    /// <summary>Adds the lowest frequencies, or the parameters, of a lossy frame.</summary>
    internal void Add(int stream, JxlModularImage image, JxlTreeKind kind)
    {
        Stream s = new(image) { Kind = kind };
        for (int i = 0; i < image.Channels.Count; i++) s.Source.Add(-1);
        _streams[stream] = s;
    }

    // ---- The picture ----

    /// <summary>ComputeEncodingData(): takes the channels of the picture, of which the first may be colors, and gives them to the streams.</summary>
    internal void AddPicture(JxlModularImage image, int colors, int depth, bool isFloat)
    {
        int effort = _settings.Effort;
        bool lossless = _settings.IsLossless;
        long pixels = (long)_size.Width * _size.Height;
        int maxDepth = depth + (isFloat ? 0 : 1);
        if (lossless)
        {
            if (effort >= 4 && image.Channels.Count > 1)
                JxlTransform.Index(image, 0, image.Channels.Count, (int)Math.Min(Math.Min(200, pixels / 8), PaletteColors / 16));
            if (effort >= 2 || colors > 0 && depth > 8)
            {
                int count = image.Channels.Count - image.MetaChannels, whole = maxDepth;
                maxDepth = 0;
                for (int i = 0; i < count; i++)
                {
                    JxlChannel c = image.Channels[image.MetaChannels + i];
                    (int min, int max) = JxlTransform.Range(c.Data.AsSpan(0, c.Width * c.Height));
                    bool indexed = JxlTransform.Index(image, image.MetaChannels + i, 1, (int)Math.Min(pixels / 16, (long)(0.95f * ((long)max - min + 1))));
                    maxDepth = indexed ? Math.Max(maxDepth, JxlBitWriter.CeilLog2(image.Channels[0].Width - 1)) : whole;
                }
            }
            if (effort >= 4)
            {
                int limit = (int)Math.Min(pixels / 8, PaletteColors);
                if (image.Channels.Count - image.MetaChannels > 1) JxlTransform.Index(image, image.MetaChannels, image.Channels.Count - image.MetaChannels, limit);
                if (image.Channels.Count - image.MetaChannels > 3) JxlTransform.Index(image, image.MetaChannels, image.Channels.Count - image.MetaChannels - 1, limit);
            }
        }
        // The other colour transforms are chosen by group.
        bool colorize = colors == 3 && image.Channels.Count - image.MetaChannels >= 3 && maxDepth + 1 < 32;
        if (colorize && effort < 5) JxlTransform.Colorize(image, image.MetaChannels, 6, true);

        // The bits of floats can not be averaged.
        _squeezed &= !isFloat;
        Split(image, colorize && effort >= 5, false);
    }

    private static readonly float[] LowSteps = [1f / 32768, 1f / 2048, 1f / 2048];

    /// <summary>The factors for the lowest frequencies in the frame that holds them.</summary>
    internal static void WriteLowSteps(JxlBitWriter w)
    {
        w.Write(false);
        foreach (float step in LowSteps) w.F16(step * 128);
    }

    /// <summary>Adds a picture of X, Y and B that a following frame uses as its lowest frequencies.</summary>
    internal void AddLowFrequencies(JxlPlane[] planes, int extras, int depth)
    {
        _squeezed = true;
        JxlModularImage image = new(depth);
        for (int i = 0; i < 3 + extras; i++)
        {
            image.Channels.Add(new(_size.Width, _size.Height));
            image.Channels[i].Allocate();
            // The other channels of this frame are not used.
            if (i >= 3) image.Channels[i].Data.AsSpan(0, _size.Width * _size.Height).Clear();
        }
        for (int y = 0; y < _size.Height; y++)
        {
            Span<int> luma = image.Channels[0].Row(y);
            for (int c = 0; c < 2; c++)
            {
                Span<int> o = image.Channels[1 - c].Row(y);
                ReadOnlySpan<float> from = planes[c].Row(y)[..o.Length];
                float inverse = 1f / LowSteps[c];
                for (int x = 0; x < o.Length; x++) o[x] = (int)(from[x] * inverse + (from[x] < 0 ? -0.5f : 0.5f));
            }
            Span<int> last = image.Channels[2].Row(y);
            ReadOnlySpan<float> b = planes[2].Row(y)[..last.Length];
            for (int x = 0; x < last.Length; x++) last[x] = ((int)(b[x] * (1f / LowSteps[2]) + 0.5f) - luma[x]) / 2 * 2;
        }
        Split(image, false, true);
    }

    /// <summary>Distributes the channels among the streams, after the squeeze and its quantisation where wanted.</summary>
    private void Split(JxlModularImage image, bool tryColors, bool isXyb)
    {
        List<int> steps = [];
        if (_squeezed)
        {
            int count = image.Channels.Count;
            JxlTransform.Squeeze(image);
            Quantize(image, steps, isXyb ? count : 0);
        }

        Stream global = new(image) { MaxSize = _size.GroupDim };
        for (int i = 0; i < image.Channels.Count; i++) global.Source.Add(i);
        _streams[0] = global;
        bool single = _size.Groups == 1 && _size.DcGroups == 1;
        if (single) Prepare(global, tryColors);
        else
        {
            int first = image.MetaChannels;
            while (first < image.Channels.Count && image.Channels[first].Width <= _size.GroupDim && image.Channels[first].Height <= _size.GroupDim) first++;
            int dim = _size.GroupDim;
            RowParallel.For(_size.DcGroups, 1L << 20, i => Cut(ModularDc(i), i % _size.DcGroupsX, i / _size.DcGroupsX, dim * 8, 3, 1000, false));
            RowParallel.For(_size.Groups, 1L << 20, i => Cut(ModularAc(i), i % _size.GroupsX, i / _size.GroupsX, dim, 0, 2, tryColors));
            for (int i = first; i < image.Channels.Count; i++) image.Channels[i].Release();

            void Cut(int stream, int gx, int gy, int groupDim, int minShift, int maxShift, bool tryColors)
            {
                Stream s = new(new(image.BitDepth));
                for (int i = first; i < image.Channels.Count; i++)
                {
                    JxlChannel c = image.Channels[i];
                    int shift = Math.Min(c.HShift, c.VShift);
                    if (shift < minShift || shift > maxShift) continue;
                    int x = gx * groupDim >> c.HShift, y = gy * groupDim >> c.VShift;
                    JxlChannel part = new(Math.Min(groupDim >> c.HShift, c.Width - x), Math.Min(groupDim >> c.VShift, c.Height - y), c.HShift, c.VShift);
                    if (part.Width <= 0 || part.Height <= 0) continue;
                    part.Allocate();
                    for (int row = 0; row < part.Height; row++) c.Row(y + row).Slice(x, part.Width).CopyTo(part.Row(row));
                    s.Image.Channels.Add(part);
                    s.Source.Add(i);
                }
                if (s.Image.Channels.Count == 0) return;
                Prepare(s, tryColors);
                _streams[stream] = s;
            }
        }
        if (steps.Count > 0) AddMultipliers(steps);
    }

    private static readonly float[] LumaSteps = [163.84f, 81.92f, 40.96f, 20.48f, 10.24f, 5.12f, 2.56f, 1.28f, 0.64f, 0.32f, 0.16f, 0.08f, 0.04f, 0.02f, 0.01f, 0.005f];

    private static readonly float[] XSteps = [1024, 512, 256, 128, 64, 32, 16, 8, 4, 2, 1, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f];
    private static readonly float[] BSteps = [2048, 1024, 512, 256, 128, 64, 32, 16, 8, 4, 2, 1, 0.5f, 0.5f, 0.5f, 0.5f];

    /// <summary>The fine differences of alpha, or of X, Y and B if <paramref name="components"/> is not 0, lose precision.</summary>
    private void Quantize(JxlModularImage image, List<int> steps, int components)
    {
        float alpha = 0.25f * _settings.Distance * 0.35f * 1.1f, color = 0.25f * _settings.Distance * 2.4f;
        for (int i = 0; i < image.Channels.Count; i++)
        {
            JxlChannel c = image.Channels[i];
            int shift = Math.Clamp(c.HShift + c.VShift - 1, 0, 15);
            int component = components == 0 ? 3 : i >= image.Channels.Count - 4 ? 1 : i % components;
            int q = Math.Max(1, (int)(component switch { 0 => color * LumaSteps[shift], 1 => color * XSteps[shift], 2 => color * BSteps[shift], _ => alpha * LumaSteps[shift] }));
            steps.Add(q);
            if (q == 1) continue;
            foreach (ref int v in c.Data.AsSpan(0, c.Width * c.Height)) v = v < 0 ? -((-v + q / 2) / q * q) : (v + q / 2) / q * q;
        }
    }

    private void AddMultipliers(List<int> steps)
    {
        for (int stream = 0; stream < _streams.Length; stream++)
        {
            if (_streams[stream] is not { } s) continue;
            for (int i = 0; i < s.Image.Channels.Count; i++)
            {
                if (s.Source[i] < 0 || stream == 0 && (s.Image.Channels[i].Width > s.MaxSize || s.Image.Channels[i].Height > s.MaxSize)) continue;
                int q = steps[s.Source[i]];
                if (_multipliers.Count > 0 && _multipliers[^1] is var last && last.StreamFrom == stream && last.Value == q && last.ChannelTo == i)
                    _multipliers[^1] = last with { ChannelTo = i + 1 };
                else _multipliers.Add(new(i, i + 1, stream, stream + 1, q));
            }
        }
        _multipliers.Sort(static (a, b) => (a.ChannelFrom, a.ChannelTo, a.StreamFrom).CompareTo((b.ChannelFrom, b.ChannelTo, b.StreamFrom)));
        int n = 0;
        foreach (JxlMultiplier m in _multipliers.ToArray())
        {
            if (n > 0 && _multipliers[n - 1] is var p && p.ChannelFrom == m.ChannelFrom && p.ChannelTo == m.ChannelTo && p.Value == m.Value && p.StreamTo == m.StreamFrom)
                _multipliers[n - 1] = p with { StreamTo = m.StreamTo };
            else _multipliers[n++] = m;
        }
        _multipliers.RemoveRange(n, _multipliers.Count - n);
    }

    private static ReadOnlySpan<byte> ColorTypes => [0, 6, 5, 10, 26, 40, 12, 19, 8, 4, 9, 15, 16, 17, 32, 33, 2, 1, 3];

    /// <summary>PrepareStreamParams(): palettes, colour transform and predictor settings of one stream.</summary>
    private void Prepare(Stream s, bool tryColors)
    {
        JxlModularImage image = s.Image;
        int effort = _settings.Effort;
        if (_settings.IsLossless && effort >= 5 && s != _streams[0])
        {
            int count = image.Channels.Count - image.MetaChannels;
            if (count > 1) JxlTransform.Index(image, image.MetaChannels, count, PaletteColors);
            count = image.Channels.Count - image.MetaChannels;
            if (count > 3) JxlTransform.Index(image, image.MetaChannels, count - 1, PaletteColors);
            count = image.Channels.Count - image.MetaChannels;
            for (int i = 0; i < count; i++)
            {
                JxlChannel c = image.Channels[image.MetaChannels + i];
                (int min, int max) = JxlTransform.Range(c.Data.AsSpan(0, c.Width * c.Height));
                JxlTransform.Index(image, image.MetaChannels + i, 1, (int)Math.Min((long)c.Width * c.Height * 4 / 5, (long)(0.8f * ((long)max - min + 1))));
            }
        }
        if (_settings.IsLossless && tryColors && image.Channels.Count - image.MetaChannels >= 3) ChooseColors(image);
        if (_settings.IsLossless && effort >= 8 && _settings.DecodingSpeed < 2)
        {
            float best = float.MaxValue;
            int bestMode = 0, modes = effort >= 9 ? 5 : 2;
            for (int mode = 0; mode < modes; mode++)
            {
                float cost = WeightedCost(image, mode);
                if (cost < best) (best, bestMode) = (cost, mode);
            }
            image.Weighted = JxlWeightedHeader.Mode(bestMode);
        }
        while (s.Source.Count < image.Channels.Count) s.Source.Add(-1);
    }

    private void ChooseColors(JxlModularImage image)
    {
        int first = image.MetaChannels, tries = _settings.Effort switch { 5 => 4, 6 => 5, 7 => 7, 8 => 9, _ => ColorTypes.Length };
        JxlChannel c = image.Channels[first];
        for (int i = 1; i < 3; i++) if (image.Channels[first + i].Width != c.Width || image.Channels[first + i].Height != c.Height) return;
        float best = float.MaxValue;
        int bestType = 0;
        JxlChannel[] trial = [new(c.Width, c.Height), new(c.Width, c.Height), new(c.Width, c.Height)];
        foreach (JxlChannel t in trial) t.Allocate();
        int size = c.Width * c.Height;
        foreach (byte type in ColorTypes[..tries])
        {
            JxlTransform.Colorize(image.Channels, first, type, 0, size, trial[0].Data, trial[1].Data, trial[2].Data);
            float cost = GradientCost(trial[0]) + GradientCost(trial[1]) + GradientCost(trial[2]);
            if (cost < best) (best, bestType) = (cost, type);
        }
        foreach (JxlChannel t in trial) t.Release();
        JxlTransform.Colorize(image, first, bestType, false);
    }

    /// <summary>For small residuals: the token and its extra bits.</summary>
    private static readonly ushort[] TokenTable = MakeTokenTable();

    private static ushort[] MakeTokenTable()
    {
        ushort[] t = new ushort[4096];
        JxlUintConfig config = new(4, 2, 0);
        for (int i = 0; i < t.Length; i++)
        {
            config.Encode((uint)i, out uint token, out int bits, out _);
            t[i] = (ushort)(token | (uint)bits << 8);
        }
        return t;
    }

    private static readonly byte[] DifferenceContexts = MakeContexts([0, 1, 3, 5, 7, 11, 15, 23, 31, 47, 63, 95, 127, 191, 255, 392, 500], 0, 512, static (c, v) => c > v);
    private static readonly byte[] WeightedContexts = MakeContexts(
        [-500, -392, -255, -191, -127, -95, -63, -47, -31, -23, -15, -11, -7, -4, -3, -1, 0, 1, 3, 5, 7, 11, 15, 23, 31, 47, 63, 95, 127, 191, 255, 392, 500],
        -512, 512, static (c, v) => c >= v);

    private static byte[] MakeContexts(int[] cutoffs, int from, int to, Func<int, int, bool> test)
    {
        byte[] t = new byte[to - from];
        for (int i = 0; i < t.Length; i++) t[i] = (byte)cutoffs.Count(c => test(c, i + from));
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Token(uint packed, out int bits)
    {
        if (packed < TokenTable.Length)
        {
            int e = TokenTable[(int)packed];
            bits = e >> 8;
            return e & 255;
        }
        new JxlUintConfig(4, 2, 0).Encode(packed, out uint token, out bits, out _);
        return (int)token;
    }

    private const int CostSymbols = 144;

    private static float Entropy(ReadOnlySpan<int> counts)
    {
        float cost = 0;
        for (; counts.Length >= CostSymbols; counts = counts[CostSymbols..])
        {
            ReadOnlySpan<int> h = counts[..CostSymbols];
            int total = 0;
            foreach (int c in h) total += c;
            if (total == 0) continue;
            Vector512<float> inverse = Vector512.Create(1f / total), sum = Vector512<float>.Zero;
            for (; h.Length >= 16; h = h[16..])
            {
                Vector512<float> c = Vector512.ConvertToSingle(Vector512.Create(h));
                sum -= Vector512.AndNot(c * JxlColor.Log2(c * inverse), Vector512.Equals(c, Vector512<float>.Zero));
            }
            cost += Math.Max(0, Vector512.Sum(sum));
        }
        return cost;
    }

    /// <summary>EstimateCost(): bits with the gradient predictor.</summary>
    private static float GradientCost(JxlChannel c)
    {
        Span<int> counts = stackalloc int[18 * CostSymbols];
        counts.Clear();
        long extra = 0;
        Span<int> residuals = stackalloc int[16], differences = stackalloc int[16];
        for (int y = 0; y < c.Height; y++)
        {
            ReadOnlySpan<int> row = c.Row(y), above = y > 0 ? c.Row(y - 1) : row;
            int x = 0;
            if (y > 0)
            {
                Count(row[0], above[0], above[0], above[0], counts, ref extra);
                x = 1;
                for (; x + 16 <= row.Length; x += 16)
                {
                    Vector512<int> l = Vector512.Create(row[(x - 1)..]), t = Vector512.Create(above[x..]), d = Vector512.Create(above[(x - 1)..]), v = Vector512.Create(row[x..]);
                    Vector512<int> lo = Vector512.Min(l, t), hi = Vector512.Max(l, t);
                    // Clamping is the same as the choices of ClampedGradient().
                    Vector512<int> guess = Vector512.Min(Vector512.Max(l + t - d, lo), hi), r = v - guess;
                    (r << 1 ^ r >> 31).CopyTo(residuals);
                    Vector512.Min(Vector512.Max(hi, d) - Vector512.Min(lo, d), Vector512.Create(511)).CopyTo(differences);
                    for (int i = 0; i < 16; i++)
                    {
                        int token = Token((uint)residuals[i], out int bits);
                        counts[DifferenceContexts[differences[i] & 511] * CostSymbols + token]++;
                        extra += bits;
                    }
                }
            }
            for (; x < row.Length; x++)
            {
                int left = x > 0 ? row[x - 1] : 0, top = y > 0 ? above[x] : left;
                Count(row[x], left, top, y > 0 ? above[x - 1] : left, counts, ref extra);
            }
        }
        return Entropy(counts) + extra;

        static void Count(int v, int left, int top, int topLeft, Span<int> counts, ref long extra)
        {
            int difference = (int)Math.Min(511, (long)Math.Max(Math.Max(left, top), topLeft) - Math.Min(Math.Min(left, top), topLeft));
            int token = Token(JxlBitWriter.PackSigned(v - JxlModularImage.ClampedGradient(top, left, topLeft)), out int bits);
            counts[DifferenceContexts[difference] * CostSymbols + token]++;
            extra += bits;
        }
    }

    /// <summary>EstimateWPCost().</summary>
    private static float WeightedCost(JxlModularImage image, int mode)
    {
        Span<int> counts = stackalloc int[34 * CostSymbols];
        float cost = 0;
        foreach (JxlChannel c in image.Channels)
        {
            if (c.Width == 0) continue;
            counts.Clear();
            long extra = 0;
            JxlWeighted state = new(JxlWeightedHeader.Mode(mode), c.Width);
            for (int y = 0; y < c.Height; y++)
            {
                ReadOnlySpan<int> row = c.Row(y);
                state.StartRow(y);
                for (int x = 0; x < row.Length; x++)
                {
                    JxlModularImage.Neighbours(c, row, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
                    long guess = state.Predict(x, top, left, topRight, topLeft, topTop);
                    int token = Token(JxlBitWriter.PackSigned((int)(row[x] - guess)), out int bits);
                    counts[WeightedContexts[Math.Clamp(state.Property, -512, 511) + 512] * CostSymbols + token]++;
                    extra += bits;
                    state.Update(row[x], x);
                }
            }
            state.Dispose();
            cost += Entropy(counts) + extra;
        }
        return cost;
    }

    // ---- Trees ----

    private static JxlTreeNode Leaf(JxlPredictor p) => new() { Property = -1, Predictor = p, Multiplier = 1 };
    private static JxlTreeNode Decide(int property, int value, int child) => new() { Property = property, SplitValue = value, Left = child, Right = child + 1, Multiplier = 1 };

    private static readonly int[] Cutoffs =
        [-500, -392, -255, -191, -127, -95, -63, -47, -31, -23, -15, -11, -7, -4, -3, -1, 0, 1, 3, 5, 7, 11, 15, 23, 31, 47, 63, 95, 127, 191, 255, 392, 500];

    /// <summary>MakeFixedTree().</summary>
    private static List<JxlTreeNode> FixedTree(int property, JxlPredictor predictor, long pixels)
    {
        int log = BitOperations.Log2((ulong)Math.Max(pixels * 2 - 1, 1)), gap = log < 14 ? 8 * (14 - log) : 0;
        List<JxlTreeNode> tree = [Leaf(predictor)];
        Queue<(int From, int To, int Node)> queue = [];
        queue.Enqueue((0, Cutoffs.Length, 0));
        while (queue.TryDequeue(out var q))
        {
            if (q.From + gap >= q.To) continue;
            int split = (q.From + q.To) / 2;
            tree[q.Node] = Decide(property, Cutoffs[split], tree.Count);
            queue.Enqueue((split + 1, q.To, tree.Count));
            queue.Enqueue((q.From, split, tree.Count + 1));
            tree.Add(Leaf(predictor));
            tree.Add(Leaf(predictor));
        }
        return tree;
    }

    private static List<JxlTreeNode> PredefinedTree(JxlTreeKind kind, long pixels)
    {
        const JxlPredictor Left = JxlPredictor.Left, Zero = JxlPredictor.Zero, Gradient = JxlPredictor.Gradient;
        return kind switch
        {
            JxlTreeKind.WeightedDc => FixedTree(JxlTree.WeightedProperty, JxlPredictor.Weighted, pixels),
            JxlTreeKind.GradientDc => FixedTree(JxlTree.GradientProperty, Gradient, pixels),
            _ when kind == JxlTreeKind.MetadataFast || pixels < 1024 => [Leaf(Left)],
            _ =>
            [
                Decide(0, 1, 1), Decide(0, 2, 3), Decide(0, 0, 5), Decide(6, 0, 21), Decide(2, 0, 7), Leaf(Gradient), Leaf(Gradient), Decide(7, 5, 9), Decide(7, 5, 15),
                Decide(7, 11, 11), Decide(7, 3, 13), Leaf(Left), Leaf(Left), Leaf(Left), Leaf(Left), Decide(7, 11, 17), Decide(7, 3, 19), Leaf(Zero), Leaf(Zero),
                Leaf(Zero), Leaf(Zero), Decide(7, 0, 23), Decide(7, 0, 25), Leaf(Zero), Leaf(Zero), Leaf(Zero), Leaf(Zero),
            ],
        };
    }

    /// <summary>MergeTrees(): joins the trees of the parts by the number of the stream.</summary>
    private static int Merge(List<List<JxlTreeNode>> trees, List<int> starts, int from, int to, List<JxlTreeNode> all)
    {
        int at = all.Count;
        if (to == from + 1)
        {
            foreach (JxlTreeNode n in trees[from]) all.Add(n.Property < 0 ? n : n with { Left = n.Left + at, Right = n.Right + at });
            return at;
        }
        int mid = (from + to) / 2;
        all.Add(default);
        int left = Merge(trees, starts, mid, to, all), right = Merge(trees, starts, from, mid, all);
        all[at] = new() { Property = 1, SplitValue = starts[mid] - 1, Left = left, Right = right, Multiplier = 1 };
        return at;
    }

    /// <summary>TokenizeTree(): the tree in the order of the file, with numbered leaves.</summary>
    private static JxlTreeNode[] Order(List<JxlTreeNode> tree, JxlTokens tokens)
    {
        List<JxlTreeNode> output = [];
        Queue<int> queue = [];
        queue.Enqueue(0);
        int leaves = 0;
        while (queue.TryDequeue(out int at))
        {
            JxlTreeNode n = tree[at];
            tokens.Add(1, (uint)(n.Property + 1));
            if (n.Property < 0)
            {
                int log = BitOperations.TrailingZeroCount(n.Multiplier);
                tokens.Add(2, (uint)n.Predictor);
                tokens.Add(3, JxlBitWriter.PackSigned((int)n.Offset));
                tokens.Add(4, (uint)log);
                tokens.Add(5, (uint)((n.Multiplier >> log) - 1));
                output.Add(n with { Left = leaves++ });
                continue;
            }
            int child = output.Count + queue.Count + 1;
            output.Add(n with { Left = child, Right = child + 1 });
            queue.Enqueue(n.Left);
            queue.Enqueue(n.Right);
            tokens.Add(0, JxlBitWriter.PackSigned(n.SplitValue));
        }
        return output.ToArray();
    }

    private List<JxlTreeNode> Learn(int from, int to)
    {
        int effort = _settings.Effort, speed = _settings.IsLossless ? _settings.DecodingSpeed : 0;
        JxlPredictor[] predictors = _squeezed ? [JxlPredictor.Zero] : speed >= 4 ? [JxlPredictor.Zero] : speed >= 2 ? [JxlPredictor.Gradient] : speed == 1 ? [JxlPredictor.Weighted]
            : effort >= 9 ? [JxlPredictor.Weighted, JxlPredictor.Gradient, JxlPredictor.Top, JxlPredictor.Average0, JxlPredictor.Select, JxlPredictor.Left, JxlPredictor.Zero,
                JxlPredictor.TopRight, JxlPredictor.TopLeft, JxlPredictor.LeftLeft, JxlPredictor.Average1, JxlPredictor.Average2, JxlPredictor.Average3, JxlPredictor.Average4]
            : [JxlPredictor.Weighted, JxlPredictor.Gradient];
        if (speed >= 3) return [Leaf(predictors[0])];
        (int count, int maxValues) = effort switch { <= 6 => (6, 16), 7 => (8, 32), 8 => (10, 64), _ => (16, 256) };
        int[] order = _squeezed ? [0, 1, 4, 5, 6, 7, 8, 15, 9, 10, 11, 12, 13, 14, 2, 3] : [0, 1, 15, 9, 10, 11, 12, 13, 14, 2, 3, 4, 5, 6, 7, 8];
        int[] properties = speed == 1 ? [JxlTree.WeightedProperty] : speed == 2 ? [JxlTree.GradientProperty] : order[..count];
        float threshold = effort >= 6 ? 96 : 192, repeats = 0.5f;

        List<int> used = [];
        long pixels = 0;
        int channels = 0;
        for (int i = from; i < to; i++)
        {
            if (_streams[i] is not { } s) continue;
            used.Add(i);
            channels = Math.Max(channels, s.Image.Channels.Count);
            foreach (JxlChannel c in s.Image.Channels) pixels += (long)c.Width * c.Height;
        }
        (from, to) = (used[0], used[^1] + 1);
        long cost = pixels / used.Count;
        JxlTreeSamples.Statistics[] statistics = new JxlTreeSamples.Statistics[used.Count];
        RowParallel.For(used.Count, cost, i =>
        {
            Stream s = _streams[used[i]]!;
            statistics[i] = new();
            statistics[i].Add(s.Image, used[i], repeats, s.MaxSize);
        });
        for (int i = 1; i < statistics.Length; i++) statistics[0].Add(statistics[i]);
        using JxlTreeSamples samples = new(predictors, properties);
        JxlMultiplier[] multipliers = _multipliers.ToArray();
        multipliers = multipliers.Where(m => m.StreamTo > from && m.StreamFrom < to)
            .Select(m => m with { StreamFrom = Math.Max(m.StreamFrom, from), StreamTo = Math.Min(m.StreamTo, to) }).ToArray();
        samples.ChooseThresholds(statistics[0], maxValues, multipliers, channels, from, to);
        JxlTreeSamples[] parts = new JxlTreeSamples[used.Count];
        RowParallel.For(used.Count, cost * 16, i =>
        {
            Stream s = _streams[used[i]]!;
            parts[i] = new(predictors, properties);
            parts[i].Gather(s.Image, used[i], repeats, s.MaxSize, samples);
        });
        samples.Join(parts);
        if (samples.Count == 0) return [Leaf(predictors[0])];
        float required = samples.Total * 0.9f / samples.Pixels + 0.1f;
        return JxlTreeLearner.Learn(samples, threshold * required, multipliers, (0, channels, from, to), 1.01f);
    }

    /// <summary>PrepareEncoding(): chooses the tree, and makes the tokens of all streams.</summary>
    internal void Prepare()
    {
        List<List<JxlTreeNode>> trees = [];
        List<int> starts = [];
        for (int p = 0; p + 1 < _parts.Length; p++)
        {
            Stream? first = null;
            long pixels = 0;
            for (int i = _parts[p]; i < _parts[p + 1]; i++)
            {
                first ??= _streams[i];
                if (_streams[i] is { } s) foreach (JxlChannel c in s.Image.Channels) pixels += (long)c.Width * c.Height;
            }
            if (first is null) continue;
            starts.Add(_parts[p]);
            int effort = _settings.Effort;
            trees.Add(first.Kind != JxlTreeKind.Learn ? PredefinedTree(first.Kind, pixels)
                : _isModular && effort <= 3 ? effort switch
                {
                    3 => PredefinedTree(JxlTreeKind.WeightedDc, pixels),
                    2 => PredefinedTree(JxlTreeKind.GradientDc, pixels),
                    _ => [Leaf(JxlPredictor.Gradient)],
                }
                : Learn(_parts[p], _parts[p + 1]));
        }
        if (trees.Count == 0) return;
        List<JxlTreeNode> merged = [];
        Merge(trees, starts, 0, trees.Count, merged);
        _tree = new(Order(merged, _treeTokens), null);
        RowParallel.For(_streams.Length, 1L << 18, i =>
        {
            if (_streams[i] is { } s) MakeTokens(s, i, _tree);
        });
    }

    // ---- Tokens ----

    private static void MakeTokens(Stream s, int number, JxlTree tree)
    {
        JxlModularImage image = s.Image;
        int count = 0, last = 0;
        for (; last < image.Channels.Count; last++)
        {
            JxlChannel c = image.Channels[last];
            if (c.Width == 0 || c.Height == 0) continue;
            if (last >= image.MetaChannels && (c.Width > s.MaxSize || c.Height > s.MaxSize)) break;
            count += c.Width * c.Height;
            s.Width = Math.Max(s.Width, c.Width);
        }
        s.Tokens.Reserve(count);
        for (int i = 0; i < last; i++) if (image.Channels[i].Width > 0 && image.Channels[i].Height > 0) MakeTokens(image, i, number, tree, s.Tokens);
        for (int i = 0; i < last; i++) image.Channels[i].Release();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Residual(int value, long guess, int multiplier)
    {
        int r = (int)(value - guess);
        if (multiplier == 1) return JxlBitWriter.PackSigned(r);
        if (r % multiplier != 0) throw new MagickException("JPEG XL: a sample does not suit its quantisation");
        return JxlBitWriter.PackSigned(r / multiplier);
    }

    /// <summary>EncodeModularChannelMAANS().</summary>
    private static void MakeTokens(JxlModularImage image, int index, int group, JxlTree tree, JxlTokens tokens)
    {
        JxlChannel c = image.Channels[index];
        Span<JxlToken> output = tokens.Items.AsSpan(tokens.Count, c.Width * c.Height);
        tokens.Count += output.Length;
        JxlFlatNode[] nodes = tree.Flatten(index, group, out int count, out int references, out bool usesWeighted, out bool weightedOnly, out bool gradientOnly);
        ReadOnlySpan<JxlFlatNode> flat = nodes.AsSpan(0, count);
        JxlFlatNode[]? pooled = weightedOnly || gradientOnly ? JxlModularImage.MakeLookup(flat, weightedOnly ? JxlTree.WeightedProperty : JxlTree.GradientProperty, 0) : null;
        ReadOnlySpan<JxlFlatNode> table = pooled;
        if (table.Length > 0 && gradientOnly)
        {
            for (int y = 0; y < c.Height; y++)
            {
                ReadOnlySpan<int> row = c.Row(y), above = y > 0 ? c.Row(y - 1) : row;
                Span<JxlToken> o = output.Slice(y * c.Width, row.Length);
                int left = y > 0 ? above[0] : 0, topLeft = left;
                for (int x = 0; x < o.Length; x++)
                {
                    int top = y > 0 ? above[x] : left;
                    if (y == 0) topLeft = left;
                    ref readonly JxlFlatNode leaf = ref table[JxlModularImage.LookupRange + Math.Clamp(top + left - topLeft, -JxlModularImage.LookupRange, JxlModularImage.LookupRange - 1)];
                    o[x] = new(leaf.Child, Residual(row[x], leaf.Offset + JxlModularImage.ClampedGradient(top, left, topLeft), leaf.Multiplier));
                    topLeft = top;
                    left = row[x];
                }
            }
            ArrayPool<JxlFlatNode>.Shared.Return(pooled!);
            ArrayPool<JxlFlatNode>.Shared.Return(nodes);
            return;
        }
        JxlWeighted state = usesWeighted ? new(image.Weighted, c.Width) : default;
        int perPixel = references * JxlTree.PropertiesPerReference;
        int[] extra = references > 0 ? ArrayPool<int>.Shared.Rent(CoderSupport.Size((long)c.Width * perPixel)) : [];
        Span<int> p = new int[JxlTree.FixedProperties + perPixel];
        (p[0], p[1]) = (index, group);
        for (int y = 0; y < c.Height; y++)
        {
            ReadOnlySpan<int> row = c.Row(y);
            Span<JxlToken> o = output.Slice(y * c.Width, row.Length);
            if (usesWeighted) state.StartRow(y);
            (p[2], p[9]) = (y, 0);
            if (references > 0) image.PrepareReferences(index, y, extra, perPixel);
            for (int x = 0; x < o.Length; x++)
            {
                JxlModularImage.Neighbours(c, row, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
                long weighted = 0;
                if (usesWeighted)
                {
                    weighted = state.Predict(x, top, left, topRight, topLeft, topTop);
                    state.Update(row[x], x);
                }
                if (table.Length > 0)
                {
                    ref readonly JxlFlatNode l = ref table[JxlModularImage.LookupRange + Math.Clamp(state.Property, -JxlModularImage.LookupRange, JxlModularImage.LookupRange - 1)];
                    o[x] = new(l.Child, Residual(row[x], l.Offset + weighted, l.Multiplier));
                    continue;
                }
                long leftLeft = x > 1 ? row[x - 2] : left;
                JxlModularImage.SetProperties(p, x, left, top, topLeft, topRight, topTop, leftLeft);
                p[15] = state.Property;
                if (perPixel > 0) extra.AsSpan(x * perPixel, perPixel).CopyTo(p[16..]);
                ref readonly JxlFlatNode leaf = ref JxlTree.Lookup(flat, p);
                long guess = leaf.Predictor switch
                {
                    JxlPredictor.Weighted => weighted,
                    JxlPredictor.Gradient => JxlModularImage.ClampedGradient((int)left, (int)top, (int)topLeft),
                    _ => JxlModularImage.PredictOne(leaf.Predictor, left, top, topTop, topLeft, topRight, leftLeft,
                        x + 2 < row.Length && y > 0 ? c.Data[(y - 1) * c.Width + x + 2] : topRight, 0),
                };
                o[x] = new(leaf.Child, Residual(row[x], leaf.Offset + guess, leaf.Multiplier));
            }
        }
        if (usesWeighted) state.Dispose();
        ArrayPool<JxlFlatNode>.Shared.Return(nodes);
        if (pooled is not null) ArrayPool<JxlFlatNode>.Shared.Return(pooled);
        if (references > 0) ArrayPool<int>.Shared.Return(extra);
    }

    // ---- Output ----

    /// <summary>EncodeGlobalInfo(): the tree and the entropy code of all streams.</summary>
    internal void WriteGlobal(JxlBitWriter w)
    {
        w.Write(_tree is not null);
        if (_tree is null) return;
        int effort = _settings.Effort, speed = _settings.DecodingSpeed;
        JxlEntropyOptions options = new()
        {
            Clustering = effort < 8 ? JxlClustering.Fast : JxlClustering.Best,
            Search = effort < 8 ? effort < 2 ? JxlHistogramSearch.Fast : JxlHistogramSearch.Approximate : JxlHistogramSearch.Precise,
            Copies = effort >= 8 ? JxlCopies.Matches : speed >= 3 && _isModular ? effort <= 3 ? JxlCopies.Runs : JxlCopies.Matches : JxlCopies.None,
            Uints = effort >= 8 ? JxlUintChoice.Best : _isModular && effort > 4 ? JxlUintChoice.Fast : JxlUintChoice.None,
            MaxHistograms = speed >= 1 ? 12 : int.MaxValue,
        };
        using (JxlEntropyCode code = JxlEntropyCode.Build(options, 6, [_treeTokens], w, out _)) code.Write(_treeTokens.Span, w);
        List<JxlTokens> tokens = [];
        List<int> widths = [];
        foreach (Stream? s in _streams)
        {
            if (s is null) continue;
            tokens.Add(s.Tokens);
            widths.Add(s.Width);
        }
        _code = JxlEntropyCode.Build(options with { Widths = widths.ToArray() }, (_tree.Nodes.Length + 1) / 2, tokens.ToArray(), w, out _);
    }

    /// <summary>EncodeStream().</summary>
    internal void WriteStream(int stream, JxlBitWriter w)
    {
        if (_streams[stream] is not { } s) return;
        w.Write(true);
        s.Image.Weighted.Write(w);
        w.U32((uint)s.Image.Transforms.Count, 0, 0, 1, 0, 2, 4, 18, 8);
        foreach (JxlTransform t in s.Image.Transforms) t.Write(w);
        if (s.Width > 0) _code!.Write(s.Tokens.Span, w);
    }
}
