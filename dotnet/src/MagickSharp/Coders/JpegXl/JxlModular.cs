// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.JpegXl;

/// <summary>One plane of integers of a modular image.</summary>
internal sealed class JxlChannel(int width, int height, int hshift = 0, int vshift = 0)
{
    internal int Width = width, Height = height, HShift = hshift, VShift = vshift;
    internal int[] Data = [];

    /// <summary>Gives the channel (unspecified) samples of its present size.</summary>
    internal void Allocate(bool clear = false)
    {
        long size = (long)Width * Height;
        if (Data.Length < size || Data.Length == 0)
        {
            Release();
            Data = size > 0 ? ArrayPool<int>.Shared.Rent(CoderSupport.Size(size)) : [];
        }
        if (clear) Data.AsSpan(0, (int)size).Clear();
    }

    internal void Release()
    {
        if (Data.Length > 0) ArrayPool<int>.Shared.Return(Data);
        Data = [];
    }

    internal Span<int> Row(int y) => Data.AsSpan(y * Width, Width);
}

internal enum JxlPredictor
{
    Zero, Left, Top, Average0, Select, Gradient, Weighted, TopRight, TopLeft, LeftLeft, Average1, Average2, Average3, Average4,
}

/// <summary>A node of the tree that picks predictor and context (PropertyDecisionNode). Leaves have property -1.</summary>
internal struct JxlTreeNode
{
    internal int Property, SplitValue, Left, Right, Multiplier;
    internal JxlPredictor Predictor;
    internal long Offset;
}

/// <summary>Two levels of the tree in one node (FlatDecisionNode); without the properties that are constant in a channel.</summary>
internal struct JxlFlatNode
{
    internal int Property, Split, Child, Property0, Property1, Split0, Split1, Multiplier;
    internal JxlPredictor Predictor;
    internal long Offset;
}

/// <summary>A tree with the entropy code of its leaves.</summary>
internal sealed class JxlTree(JxlTreeNode[] nodes, JxlHistograms? code)
{
    internal const int StaticProperties = 2, WeightedProperty = 15, FixedProperties = 16, GradientProperty = 9, PropertiesPerReference = 4;
    private const int Contexts = 6, MaxSize = 1 << 22;

    internal readonly JxlTreeNode[] Nodes = nodes;
    /// <summary>Missing while encoding: then leaves name contexts, not histograms.</summary>
    internal JxlHistograms Code => code!;

    internal static JxlTree Decode(ref JxlBitReader br, long sizeLimit)
    {
        JxlTreeNode[] nodes = DecodeNodes(ref br, Math.Min(sizeLimit, MaxSize));
        return new(nodes, JxlHistograms.Decode(ref br, (nodes.Length + 1) / 2));
    }

    private static JxlTreeNode[] DecodeNodes(ref JxlBitReader br, long limit)
    {
        JxlHistograms code = JxlHistograms.Decode(ref br, Contexts);
        JxlSymbolReader reader = new(code, ref br);
        List<JxlTreeNode> nodes = [];
        int leaves = 0;
        for (int left = 1; left > 0;)
        {
            br.Check();
            if (nodes.Count > limit) throw CoderSupport.Corrupt("tree size");
            left--;
            uint property = reader.Read(1, ref br);
            if (property > 256) throw CoderSupport.Corrupt("tree property");
            if (property == 0)
            {
                uint predictor = reader.Read(2, ref br);
                if (predictor > (uint)JxlPredictor.Average4) throw CoderSupport.Corrupt("predictor");
                int offset = JxlBitReader.UnpackSigned(reader.Read(3, ref br));
                uint log = reader.Read(4, ref br);
                if (log >= 31) throw CoderSupport.Corrupt("multiplier");
                uint bits = reader.Read(5, ref br);
                if (bits + 1 >= 1u << (int)(31 - log)) throw CoderSupport.Corrupt("multiplier");
                nodes.Add(new() { Property = -1, Left = leaves++, Predictor = (JxlPredictor)predictor, Offset = offset, Multiplier = (int)(bits + 1 << (int)log) });
                continue;
            }
            int split = JxlBitReader.UnpackSigned(reader.Read(0, ref br));
            nodes.Add(new() { Property = (int)property - 1, SplitValue = split, Left = nodes.Count + left + 1, Right = nodes.Count + left + 2, Multiplier = 1 });
            left += 2;
        }
        reader.Finish();
        JxlTreeNode[] result = nodes.ToArray();
        Validate(result);
        return result;
    }

    /// <summary>Every split must divide the values its property can still have there.</summary>
    private static void Validate(JxlTreeNode[] nodes)
    {
        int[] low = new int[256], high = new int[256];
        Array.Fill(low, int.MinValue);
        Array.Fill(high, int.MaxValue);
        Stack<(int Node, int Stage, int Low, int High)> stack = [];
        stack.Push((0, 0, 0, 0));
        while (stack.TryPop(out var t))
        {
            ref readonly JxlTreeNode n = ref nodes[t.Node];
            if (n.Property < 0) continue;
            int p = n.Property, v = n.SplitValue;
            if (t.Stage == 0)
            {
                if (low[p] > v || high[p] <= v) throw CoderSupport.Corrupt("tree");
                stack.Push((t.Node, 1, low[p], high[p]));
                low[p] = v + 1;
                stack.Push((n.Left, 0, 0, 0));
            }
            else if (t.Stage == 1)
            {
                (low[p], high[p]) = (t.Low, v);
                stack.Push((t.Node, 2, t.Low, t.High));
                stack.Push((n.Right, 0, 0, 0));
            }
            else (low[p], high[p]) = (t.Low, t.High);
        }
    }

    [ThreadStatic] private static List<JxlFlatNode>? s_output;
    [ThreadStatic] private static Queue<int>? s_queue;

    /// <summary>FilterTree(): the tree of one channel of one group. The array is pooled.</summary>
    internal JxlFlatNode[] Flatten(int channel, int group, out int count, out int references, out bool usesWeighted, out bool weightedOnly, out bool gradientOnly)
    {
        JxlTreeNode[] nodes = Nodes;
        int properties = 0;
        bool weighted = false, other = false, gradient = true;
        List<JxlFlatNode> output = s_output ??= [];
        Queue<int> queue = s_queue ??= [];
        output.Clear();
        queue.Clear();
        queue.Enqueue(0);
        while (queue.TryDequeue(out int at))
        {
            at = Resolve(at);
            ref readonly JxlTreeNode n = ref nodes[at];
            JxlFlatNode flat = default;
            if (n.Property < 0)
            {
                (flat.Property, flat.Child, flat.Predictor, flat.Offset, flat.Multiplier) = (-1, code is null ? n.Left : code.ContextMap[n.Left], n.Predictor, n.Offset, n.Multiplier);
                gradient &= n.Predictor == JxlPredictor.Gradient;
                if (n.Predictor == JxlPredictor.Weighted) weighted = true;
                else other = true;
                output.Add(flat);
                continue;
            }
            (flat.Property, flat.Split, flat.Child) = (n.Property, n.SplitValue, output.Count + queue.Count + 1);
            Mark(n.Property);
            Child(n.Left, ref flat.Property0, ref flat.Split0);
            Child(n.Right, ref flat.Property1, ref flat.Split1);
            output.Add(flat);
        }
        references = Math.Max(0, properties - FixedProperties + PropertiesPerReference - 1) / PropertiesPerReference;
        usesWeighted = weighted;
        weightedOnly = weighted && !other;
        gradientOnly = gradient;
        count = output.Count;
        JxlFlatNode[] result = ArrayPool<JxlFlatNode>.Shared.Rent(count);
        output.CopyTo(result);
        return result;

        int Resolve(int at)
        {
            while (nodes[at].Property is >= 0 and < StaticProperties)
                at = (nodes[at].Property == 0 ? channel : group) > nodes[at].SplitValue ? nodes[at].Left : nodes[at].Right;
            return at;
        }

        void Child(int at, ref int property, ref int split)
        {
            at = Resolve(at);
            if (nodes[at].Property < 0)
            {
                (property, split) = (0, 0);
                queue.Enqueue(at);
                queue.Enqueue(at);
                return;
            }
            (property, split) = (nodes[at].Property, nodes[at].SplitValue);
            Mark(property);
            queue.Enqueue(nodes[at].Left);
            queue.Enqueue(nodes[at].Right);
        }

        void Mark(int property)
        {
            properties = Math.Max(properties, property + 1);
            if (property == WeightedProperty) weighted = true;
            else other = true;
            if (property != GradientProperty) gradient = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref readonly JxlFlatNode Lookup(ReadOnlySpan<JxlFlatNode> tree, ReadOnlySpan<int> properties)
    {
        int at = 0;
        while (true)
        {
            ref readonly JxlFlatNode n = ref tree[at];
            if (n.Property < 0) return ref n;
            int next = properties[n.Property] <= n.Split
                ? properties[n.Property1] <= n.Split1 ? 3 : 2
                : properties[n.Property0] <= n.Split0 ? 1 : 0;
            at = n.Child + next;
        }
    }
}

/// <summary>Parameters of the predictor that weighs four others by their past errors.</summary>
internal record struct JxlWeightedHeader
{
    internal int P1, P2, P3A, P3B, P3C, P3D, P3E;
    internal uint W0, W1, W2, W3;

    internal static readonly JxlWeightedHeader Default = new() { P1 = 16, P2 = 10, P3A = 7, P3B = 7, P3C = 7, W0 = 13, W1 = 12, W2 = 12, W3 = 12 };

    /// <summary>PredictorMode(): settings that suit other pictures.</summary>
    internal static JxlWeightedHeader Mode(int mode) => mode switch
    {
        1 => new() { P1 = 8, P2 = 8, P3A = 4, P3B = 0, P3C = 3, P3D = 23, P3E = 2, W0 = 13, W1 = 12, W2 = 12, W3 = 11 },
        2 => new() { P1 = 10, P2 = 9, P3A = 7, P3B = 0, P3C = 0, P3D = 16, P3E = 9, W0 = 13, W1 = 12, W2 = 13, W3 = 12 },
        3 => new() { P1 = 16, P2 = 8, P3A = 0, P3B = 16, P3C = 0, P3D = 23, P3E = 0, W0 = 13, W1 = 13, W2 = 12, W3 = 12 },
        4 => new() { P1 = 10, P2 = 10, P3A = 5, P3B = 5, P3C = 5, P3D = 12, P3E = 4, W0 = 13, W1 = 12, W2 = 12, W3 = 12 },
        _ => Default,
    };

    internal readonly void Write(JxlBitWriter w)
    {
        bool isDefault = Equals(Default);
        w.Write(isDefault);
        if (isDefault) return;
        foreach (int p in (ReadOnlySpan<int>)[P1, P2, P3A, P3B, P3C, P3D, P3E]) w.Write(5, (uint)p);
        foreach (uint v in (ReadOnlySpan<uint>)[W0, W1, W2, W3]) w.Write(4, v);
    }

    internal static JxlWeightedHeader Read(ref JxlBitReader br)
    {
        if (br.Bool()) return Default;
        return new()
        {
            P1 = (int)br.Read(5), P2 = (int)br.Read(5), P3A = (int)br.Read(5), P3B = (int)br.Read(5), P3C = (int)br.Read(5), P3D = (int)br.Read(5),
            P3E = (int)br.Read(5), W0 = br.Read(4), W1 = br.Read(4), W2 = br.Read(4), W3 = br.Read(4),
        };
    }
}

/// <summary>State of the weighted predictor (weighted::State). Numbers have three fraction bits.</summary>
internal ref struct JxlWeighted
{
    private static readonly uint[] Reciprocals = MakeReciprocals();

    private readonly JxlWeightedHeader _h;
    private readonly int _width;
    private readonly uint[] _errorStore;
    private readonly int[] _trueStore;
    // Four errors for each pixel, and the error of the final prediction.
    private Span<uint> _errors, _errorsAbove;
    private Span<int> _true, _trueAbove;
    private readonly ReadOnlySpan<uint> _reciprocals;
    private long _p0, _p1, _p2, _p3, _prediction;
    internal int Property;

    internal JxlWeighted(in JxlWeightedHeader header, int width)
    {
        (_h, _width) = (header, width);
        int row = width + 2;
        _errorStore = ArrayPool<uint>.Shared.Rent(row * 8);
        _trueStore = ArrayPool<int>.Shared.Rent(row * 2);
        _errorStore.AsSpan(0, row * 8).Clear();
        _trueStore.AsSpan(0, row * 2).Clear();
        _reciprocals = Reciprocals;
    }

    private static uint[] MakeReciprocals()
    {
        uint[] r = new uint[64];
        for (int i = 0; i < r.Length; i++) r[i] = (1u << 24) / (uint)(i + 1);
        return r;
    }

    internal readonly void Dispose()
    {
        ArrayPool<uint>.Shared.Return(_errorStore);
        ArrayPool<int>.Shared.Return(_trueStore);
    }

    internal void StartRow(int y)
    {
        int row = _width + 2, current = (y & 1) != 0 ? 0 : row, above = row - current;
        _errors = _errorStore.AsSpan(current * 4, row * 4);
        _errorsAbove = _errorStore.AsSpan(above * 4, row * 4);
        _true = _trueStore.AsSpan(current, row);
        _trueAbove = _trueStore.AsSpan(above, row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly uint Weight(uint error, uint max)
    {
        int shift = Math.Max(BitOperations.Log2((ulong)error + 1) - 5, 0);
        return 4 + (max * _reciprocals[(int)((ulong)error >> shift) & 63] >> shift);
    }

    /// <summary>The prediction, rounded to an integer. Sets <see cref="Property"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long Predict(int x, long n, long w, long ne, long nw, long nn)
    {
        int xe = x < _width - 1 ? x + 1 : x, xw = x > 0 ? x - 1 : x;
        ReadOnlySpan<uint> en = _errorsAbove.Slice(x * 4, 4), ee = _errorsAbove.Slice(xe * 4, 4), ew = _errorsAbove.Slice(xw * 4, 4);
        uint w0 = Weight(en[0] + ee[0] + ew[0], _h.W0), w1 = Weight(en[1] + ee[1] + ew[1], _h.W1);
        uint w2 = Weight(en[2] + ee[2] + ew[2], _h.W2), w3 = Weight(en[3] + ee[3] + ew[3], _h.W3);

        n <<= 3;
        w <<= 3;
        ne <<= 3;
        nw <<= 3;
        nn <<= 3;
        long tw = x == 0 ? 0 : _true[x - 1], tn = _trueAbove[x], tnw = _trueAbove[xw], tne = _trueAbove[xe], sum = tn + tw;
        long p = tw;
        if (Math.Abs(tn) > Math.Abs(p)) p = tn;
        if (Math.Abs(tnw) > Math.Abs(p)) p = tnw;
        if (Math.Abs(tne) > Math.Abs(p)) p = tne;
        Property = (int)p;

        _p0 = w + ne - n;
        _p1 = n - ((sum + tne) * _h.P1 >> 5);
        _p2 = w - ((sum + tnw) * _h.P2 >> 5);
        _p3 = n - (tnw * _h.P3A + tn * _h.P3B + tne * _h.P3C + (nn - n) * _h.P3D + (nw - w) * _h.P3E >> 5);

        int log = BitOperations.Log2(w0 + w1 + w2 + w3) - 4;
        w0 >>= log;
        w1 >>= log;
        w2 >>= log;
        w3 >>= log;
        uint total = w0 + w1 + w2 + w3;
        long average = (total >> 1) - 1 + _p0 * w0 + _p1 * w1 + _p2 * w2 + _p3 * w3;
        long prediction = average * _reciprocals[(int)total - 1 & 63] >> 24;
        // Unless the errors around have the same sign, stay within the neighbours.
        if (((tn ^ tw) | (tn ^ tnw)) <= 0) prediction = Math.Max(Math.Min(w, Math.Min(ne, n)), Math.Min(Math.Max(w, Math.Max(ne, n)), prediction));
        _prediction = prediction;
        return prediction + 3 >> 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Update(long value, int x)
    {
        value <<= 3;
        _true[x] = (int)(_prediction - value);
        Span<uint> e = _errors.Slice(x * 4, 4), next = _errorsAbove.Slice(x * 4 + 4, 4);
        uint e0 = (uint)(Math.Abs(_p0 - value) + 3 >> 3), e1 = (uint)(Math.Abs(_p1 - value) + 3 >> 3);
        uint e2 = (uint)(Math.Abs(_p2 - value) + 3 >> 3), e3 = (uint)(Math.Abs(_p3 - value) + 3 >> 3);
        (e[0], e[1], e[2], e[3]) = (e0, e1, e2, e3);
        next[0] += e0;
        next[1] += e1;
        next[2] += e2;
        next[3] += e3;
    }
}

/// <summary>A set of integer channels, coded with trees, predictors and reversible transforms.</summary>
internal sealed class JxlModularImage(int bitDepth)
{
    internal const int LookupRange = 512;

    internal int BitDepth = bitDepth;
    internal List<JxlChannel> Channels = [];
    internal List<JxlTransform> Transforms = [];
    internal int MetaChannels;
    internal JxlWeightedHeader Weighted = JxlWeightedHeader.Default;

    internal void Release()
    {
        foreach (JxlChannel c in Channels) c.Release();
        Channels.Clear();
    }

    /// <summary>
    /// ModularDecode(): reads channels up to <paramref name="maxSize"/> samples wide and high; the transforms stay to be undone.
    /// </summary>
    internal void Decode(ref JxlBitReader br, int group, JxlTree? global, int maxSize = 0xFFFFFF, int groupDim = 0x1FFFFFFF)
    {
        if (Channels.Count == 0) return;
        bool useGlobal = br.Bool();
        Weighted = JxlWeightedHeader.Read(ref br);
        uint count = br.U32(0, 0, 1, 0, 2, 4, 18, 8);
        for (uint i = 0; i < count; i++) Transforms.Add(JxlTransform.Read(ref br));
        br.Check();
        foreach (JxlTransform t in Transforms) t.ApplyToLayout(this);
        CheckSizes(groupDim);

        int multiplier = 0, last = 0;
        long samples = 0;
        for (; last < Channels.Count; last++)
        {
            JxlChannel c = Channels[last];
            if (c.Width == 0 || c.Height == 0) continue;
            if (last >= MetaChannels && (c.Width > maxSize || c.Height > maxSize)) break;
            multiplier = Math.Max(multiplier, c.Width);
            samples += (long)c.Width * c.Height;
        }
        if (multiplier == 0) return;
        JxlTree tree;
        if (useGlobal) tree = global ?? throw CoderSupport.Corrupt("global tree");
        else tree = JxlTree.Decode(ref br, Math.Min(1 << 20, 1024 + samples));
        JxlSymbolReader reader = new(tree.Code, ref br, multiplier);
        for (int i = 0; i < last; i++)
        {
            JxlChannel c = Channels[i];
            if (c.Width == 0 || c.Height == 0) continue;
            c.Allocate();
            DecodeChannel(ref br, ref reader, tree, i, group);
            br.Check();
        }
        reader.Finish();
    }

    private void CheckSizes(int groupDim)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            bool dc = pass == 0;
            long dim = (long)groupDim * (dc ? 8 : 1);
            int c = MetaChannels;
            while (c < Channels.Count && Channels[c].Width <= groupDim && Channels[c].Height <= groupDim) c++;
            for (; c < Channels.Count; c++)
            {
                JxlChannel ch = Channels[c];
                if (ch.Width == 0 || ch.Height == 0 || Math.Min(ch.HShift, ch.VShift) >= 3 != dc) continue;
                if (dim >> Math.Max(ch.HShift, ch.VShift) == 0) throw CoderSupport.Corrupt("transforms");
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ClampedGradient(int n, int w, int l)
    {
        int m = Math.Min(n, w), M = Math.Max(n, w), g = n + w - l;
        g = l < m ? M : g;
        return l > M ? m : g;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pixel(uint v, int multiplier, long guess) => (int)((long)JxlBitReader.UnpackSigned(v) * multiplier + guess);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long PredictOne(JxlPredictor p, long left, long top, long topTop, long topLeft, long topRight, long leftLeft, long topRightRight, long weighted) => p switch
    {
        JxlPredictor.Left => left,
        JxlPredictor.Top => top,
        JxlPredictor.Select => Math.Abs(top - topLeft) < Math.Abs(left - topLeft) ? left : top,
        JxlPredictor.Weighted => weighted,
        JxlPredictor.Gradient => ClampedGradient((int)left, (int)top, (int)topLeft),
        JxlPredictor.TopLeft => topLeft,
        JxlPredictor.TopRight => topRight,
        JxlPredictor.LeftLeft => leftLeft,
        JxlPredictor.Average0 => (left + top) / 2,
        JxlPredictor.Average1 => (left + topLeft) / 2,
        JxlPredictor.Average2 => (topLeft + top) / 2,
        JxlPredictor.Average3 => (top + topRight) / 2,
        JxlPredictor.Average4 => (6 * top - 2 * topTop + 7 * left + leftLeft + topRightRight + 3 * topRight + 8) / 16,
        _ => 0,
    };

    private void DecodeChannel(ref JxlBitReader br, ref JxlSymbolReader reader, JxlTree tree, int index, int group)
    {
        JxlFlatNode[] nodes = tree.Flatten(index, group, out int count, out int references, out bool usesWeighted, out bool weightedOnly, out bool gradientOnly);
        DecodeChannel(ref br, ref reader, tree, index, group, nodes.AsSpan(0, count), references, usesWeighted, weightedOnly, gradientOnly);
        ArrayPool<JxlFlatNode>.Shared.Return(nodes);
    }

    private void DecodeChannel(ref JxlBitReader br, ref JxlSymbolReader reader, JxlTree tree, int index, int group, ReadOnlySpan<JxlFlatNode> flat,
        int references, bool usesWeighted, bool weightedOnly, bool gradientOnly)
    {
        JxlChannel c = Channels[index];
        if (flat.Length == 1)
        {
            DecodeSingle(ref br, ref reader, c, flat[0]);
            return;
        }
        if (gradientOnly || weightedOnly)
        {
            JxlFlatNode[]? table = MakeLookup(flat, weightedOnly ? JxlTree.WeightedProperty : JxlTree.GradientProperty, tree.Nodes.Length);
            if (table is not null)
            {
                if (weightedOnly) DecodeWeighted(ref br, ref reader, c, table);
                else DecodeGradient(ref br, ref reader, c, table);
                ArrayPool<JxlFlatNode>.Shared.Return(table);
                return;
            }
        }
        int[] extra = [];
        if (references > 0) extra = ArrayPool<int>.Shared.Rent(CoderSupport.Size((long)c.Width * references * JxlTree.PropertiesPerReference));
        if (usesWeighted) DecodeTree(ref br, ref reader, index, group, flat, extra, references);
        else DecodeTreeUnweighted(ref br, ref reader, index, group, flat, extra, references);
        if (references > 0) ArrayPool<int>.Shared.Return(extra);
    }

    /// <summary>One leaf for each value of the only property, if that is possible. The table is pooled.</summary>
    internal static JxlFlatNode[]? MakeLookup(ReadOnlySpan<JxlFlatNode> tree, int property, int size)
    {
        foreach (JxlFlatNode n in tree)
        {
            if (n.Property < 0) continue;
            if (n.Property != property || !Fits(n.Split) || !Fits(n.Split0) || !Fits(n.Split1)) return null;
        }
        Span<int> properties = stackalloc int[JxlTree.FixedProperties];
        properties.Clear();
        JxlFlatNode[] table = ArrayPool<JxlFlatNode>.Shared.Rent(LookupRange * 2);
        for (int i = 0; i < LookupRange * 2; i++)
        {
            properties[property] = i - LookupRange;
            table[i] = JxlTree.Lookup(tree, properties);
        }
        return table;

        static bool Fits(int split) => split is >= -LookupRange and < LookupRange - 1;
    }

    private void DecodeSingle(ref JxlBitReader br, ref JxlSymbolReader reader, JxlChannel c, in JxlFlatNode leaf)
    {
        int context = leaf.Child, multiplier = leaf.Multiplier, width = c.Width;
        long offset = leaf.Offset;
        JxlPredictor predictor = leaf.Predictor;
        if (predictor == JxlPredictor.Zero)
        {
            if (reader.TryReadConstant(context, out uint value, (int)Math.Min(int.MaxValue, (long)width * c.Height)))
            {
                c.Data.AsSpan(0, width * c.Height).Fill(Pixel(value, multiplier, offset));
                return;
            }
            for (int y = 0; y < c.Height; y++)
            {
                Span<int> row = c.Row(y);
                for (int x = 0; x < row.Length; x++) row[x] = Pixel(reader.ReadClustered(context, ref br), multiplier, offset);
            }
            return;
        }
        if (predictor == JxlPredictor.Gradient)
        {
            for (int y = 0; y < c.Height; y++)
            {
                Span<int> row = c.Row(y);
                ReadOnlySpan<int> above = y > 0 ? c.Row(y - 1) : row;
                int left = y > 0 ? above[0] : 0, topLeft = left;
                for (int x = 0; x < row.Length; x++)
                {
                    int top = y > 0 ? above[x] : left;
                    int guess = ClampedGradient(top, left, y > 0 ? topLeft : left);
                    topLeft = top;
                    row[x] = left = Pixel(reader.ReadClustered(context, ref br), multiplier, guess + offset);
                }
            }
            return;
        }
        if (predictor == JxlPredictor.Weighted)
        {
            JxlWeighted state = new(Weighted, width);
            for (int y = 0; y < c.Height; y++)
            {
                Span<int> row = c.Row(y);
                state.StartRow(y);
                for (int x = 0; x < row.Length; x++)
                {
                    Neighbours(c, row, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
                    long guess = state.Predict(x, top, left, topRight, topLeft, topTop) + offset;
                    row[x] = Pixel(reader.ReadClustered(context, ref br), multiplier, guess);
                    state.Update(row[x], x);
                }
            }
            state.Dispose();
            return;
        }
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            for (int x = 0; x < row.Length; x++)
            {
                long guess = PredictAt(c, row, x, y, predictor) + offset;
                row[x] = Pixel(reader.ReadClustered(context, ref br), multiplier, guess);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Neighbours(JxlChannel c, ReadOnlySpan<int> row, int x, int y, out long left, out long top, out long topLeft, out long topRight, out long topTop)
    {
        if (y == 0)
        {
            left = top = topLeft = topRight = topTop = x > 0 ? row[x - 1] : 0;
            return;
        }
        ReadOnlySpan<int> above = c.Row(y - 1);
        top = above[x];
        left = x > 0 ? row[x - 1] : top;
        topLeft = x > 0 ? above[x - 1] : left;
        topRight = x + 1 < above.Length ? above[x + 1] : top;
        topTop = y > 1 ? c.Data[(y - 2) * c.Width + x] : top;
    }

    /// <summary>PredictNoTreeNoWP().</summary>
    internal static long PredictAt(JxlChannel c, ReadOnlySpan<int> row, int x, int y, JxlPredictor predictor)
    {
        Neighbours(c, row, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
        long leftLeft = x > 1 ? row[x - 2] : left;
        long topRightRight = x + 2 < row.Length && y > 0 ? c.Data[(y - 1) * c.Width + x + 2] : topRight;
        return PredictOne(predictor, left, top, topTop, topLeft, topRight, leftLeft, topRightRight, 0);
    }

    private static void DecodeGradient(ref JxlBitReader br, ref JxlSymbolReader reader, JxlChannel c, ReadOnlySpan<JxlFlatNode> table)
    {
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            ReadOnlySpan<int> above = y > 0 ? c.Row(y - 1) : row;
            int left = y > 0 ? above[0] : 0, topLeft = left;
            for (int x = 0; x < row.Length; x++)
            {
                int top = y > 0 ? above[x] : left;
                if (y == 0) topLeft = left;
                ref readonly JxlFlatNode leaf = ref table[LookupRange + Math.Clamp(top + left - topLeft, -LookupRange, LookupRange - 1)];
                int guess = ClampedGradient(top, left, topLeft);
                topLeft = top;
                row[x] = left = Pixel(reader.ReadClustered(leaf.Child, ref br), leaf.Multiplier, leaf.Offset + guess);
            }
        }
    }

    private void DecodeWeighted(ref JxlBitReader br, ref JxlSymbolReader reader, JxlChannel c, ReadOnlySpan<JxlFlatNode> table)
    {
        JxlWeighted state = new(Weighted, c.Width);
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            state.StartRow(y);
            if (y == 0)
            {
                for (int x = 0; x < row.Length; x++)
                {
                    Neighbours(c, row, x, y, out long l, out long t, out long tl, out long tr, out long tt);
                    long guess = state.Predict(x, t, l, tr, tl, tt);
                    ref readonly JxlFlatNode leaf = ref table[LookupRange + Math.Clamp(state.Property, -LookupRange, LookupRange - 1)];
                    row[x] = Pixel(reader.ReadClustered(leaf.Child, ref br), leaf.Multiplier, leaf.Offset + guess);
                    state.Update(row[x], x);
                }
                continue;
            }
            ReadOnlySpan<int> above = c.Row(y - 1)[..row.Length], above2 = c.Row(y > 1 ? y - 2 : 0)[..row.Length];
            int left = above[0], top = left, topLeft = left;
            for (int x = 0; x < row.Length; x++)
            {
                int topRight = x + 1 < above.Length ? above[x + 1] : top;
                long guess = state.Predict(x, top, left, topRight, topLeft, above2[x]);
                ref readonly JxlFlatNode leaf = ref table[LookupRange + Math.Clamp(state.Property, -LookupRange, LookupRange - 1)];
                row[x] = left = Pixel(reader.ReadClustered(leaf.Child, ref br), leaf.Multiplier, leaf.Offset + guess);
                state.Update(left, x);
                (topLeft, top) = (top, topRight);
            }
        }
        state.Dispose();
    }

    private void DecodeTree(ref JxlBitReader br, ref JxlSymbolReader reader, int index, int group, ReadOnlySpan<JxlFlatNode> tree, int[] extra, int references)
    {
        JxlChannel c = Channels[index];
        int perPixel = references * JxlTree.PropertiesPerReference;
        Span<int> p = new int[JxlTree.FixedProperties + perPixel];
        (p[0], p[1]) = (index, group);
        JxlWeighted state = new(Weighted, c.Width);
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            (p[2], p[9]) = (y, 0);
            if (references > 0) PrepareReferences(index, y, extra, perPixel);
            state.StartRow(y);
            ReadOnlySpan<int> above = c.Row(y > 0 ? y - 1 : 0)[..row.Length], above2 = c.Row(y > 1 ? y - 2 : 0)[..row.Length];
            // The neighbours move along: only two of them are read for each pixel.
            int left = y > 0 ? above[0] : 0, top = left, topLeft = left, leftLeft = left, topRight = y > 0 && above.Length > 1 ? above[1] : top;
            for (int x = 0; x < row.Length; x++)
            {
                int topRightRight = x + 2 < above.Length ? above[x + 2] : topRight, topTop = above2[x];
                if (y == 0) topTop = top = topLeft = topRight = topRightRight = left;
                if (x < 2) leftLeft = left;
                SetProperties(p, x, left, top, topLeft, topRight, topTop, leftLeft);
                long weighted = state.Predict(x, top, left, topRight, topLeft, topTop);
                p[15] = state.Property;
                if (perPixel > 0) extra.AsSpan(x * perPixel, perPixel).CopyTo(p[16..]);
                ref readonly JxlFlatNode leaf = ref JxlTree.Lookup(tree, p);
                long guess = leaf.Offset + PredictOne(leaf.Predictor, left, top, topTop, topLeft, topRight, leftLeft, topRightRight, weighted);
                int value = Pixel(reader.ReadClustered(leaf.Child, ref br), leaf.Multiplier, guess);
                row[x] = value;
                state.Update(value, x);
                (leftLeft, left, topLeft, top, topRight) = (left, value, top, topRight, topRightRight);
            }
        }
        state.Dispose();
    }

    private void DecodeTreeUnweighted(ref JxlBitReader br, ref JxlSymbolReader reader, int index, int group, ReadOnlySpan<JxlFlatNode> tree, int[] extra, int references)
    {
        JxlChannel c = Channels[index];
        int perPixel = references * JxlTree.PropertiesPerReference;
        Span<int> p = new int[JxlTree.FixedProperties + perPixel];
        (p[0], p[1]) = (index, group);
        for (int y = 0; y < c.Height; y++)
        {
            Span<int> row = c.Row(y);
            (p[2], p[9]) = (y, 0);
            if (references > 0) PrepareReferences(index, y, extra, perPixel);
            for (int x = 0; x < row.Length; x++)
            {
                Neighbours(c, row, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
                long leftLeft = x > 1 ? row[x - 2] : left;
                long topRightRight = x + 2 < row.Length && y > 0 ? c.Data[(y - 1) * c.Width + x + 2] : topRight;
                SetProperties(p, x, left, top, topLeft, topRight, topTop, leftLeft);
                if (perPixel > 0) extra.AsSpan(x * perPixel, perPixel).CopyTo(p[16..]);
                ref readonly JxlFlatNode leaf = ref JxlTree.Lookup(tree, p);
                long guess = leaf.Offset + PredictOne(leaf.Predictor, left, top, topTop, topLeft, topRight, leftLeft, topRightRight, 0);
                row[x] = Pixel(reader.ReadClustered(leaf.Child, ref br), leaf.Multiplier, guess);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SetProperties(Span<int> p, int x, long left, long top, long topLeft, long topRight, long topTop, long leftLeft)
    {
        p = p[..16];
        p[14] = (int)(left - leftLeft);
        p[13] = (int)(top - topTop);
        p[12] = (int)(top - topRight);
        p[11] = (int)(topLeft - top);
        p[10] = (int)(left - topLeft);
        p[8] = (int)(left - p[9]);
        p[9] = (int)(left + top - topLeft);
        p[7] = (int)left;
        p[6] = (int)top;
        p[5] = (int)Math.Abs(left);
        p[4] = (int)Math.Abs(top);
        p[3] = x;
    }

    /// <summary>PrecomputeReferences(): properties of the same pixels in earlier channels of the same size.</summary>
    internal void PrepareReferences(int index, int y, int[] extra, int perPixel)
    {
        JxlChannel c = Channels[index];
        extra.AsSpan(0, c.Width * perPixel).Clear();
        int offset = 0;
        for (int j = index - 1; j >= 0 && offset < perPixel; j--)
        {
            JxlChannel o = Channels[j];
            if (o.Width != c.Width || o.Height != c.Height || o.HShift != c.HShift || o.VShift != c.VShift) continue;
            ReadOnlySpan<int> row = o.Row(y), above = o.Row(Math.Max(0, y - 1));
            Span<int> d = extra.AsSpan(offset);
            for (int x = 0; x < row.Length; x++)
            {
                int v = row[x], left = x > 0 ? row[x - 1] : 0, top = y > 0 ? above[x] : left, topLeft = x > 0 && y > 0 ? above[x - 1] : left;
                long delta = (long)v - ClampedGradient(left, top, topLeft);
                Span<int> r = d.Slice(x * perPixel, 4);
                r[0] = (int)Math.Abs((long)v);
                r[1] = v;
                r[2] = (int)Math.Abs(delta);
                r[3] = (int)delta;
            }
            offset += JxlTree.PropertiesPerReference;
        }
    }

    internal void UndoTransforms(bool parallel)
    {
        for (int i = Transforms.Count - 1; i >= 0; i--) Transforms[i].Undo(this, parallel);
        Transforms.Clear();
    }

    /// <summary>CheckEqualChannels().</summary>
    internal void RequireEqual(int from, int to)
    {
        if (from > Channels.Count || to >= Channels.Count || to < from || from < MetaChannels && to >= MetaChannels) throw CoderSupport.Corrupt("transform channels");
        JxlChannel a = Channels[from];
        for (int i = from + 1; i <= to; i++)
        {
            JxlChannel b = Channels[i];
            if (a.Width != b.Width || a.Height != b.Height || a.HShift != b.HShift || a.VShift != b.VShift) throw CoderSupport.Corrupt("transform channels");
        }
    }
}
