using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using P = System.Runtime.Intrinsics.Vector256<double>;
using S = System.Runtime.Intrinsics.Vector128<float>;

namespace MagickSharp;

/// <summary>How the quantization error is spread over neighbouring pixels.</summary>
public enum DitherMethod { Undefined, None, Riemersma, FloydSteinberg }

/// <summary>QuantizeInfo: what a quantization aims for.</summary>
public readonly record struct QuantizeSettings(int Colors = 256, int TreeDepth = 0, DitherMethod Dither = DitherMethod.Riemersma,
    Colorspace Colorspace = Colorspace.Undefined, bool MeasureError = false);

/// <summary>
/// The colour tree of quantize.c (QCubeInfo). It classifies pixels into cubes of the (r, g, b[, alpha]) space, merges the
/// cubes that matter least until few enough colours are left, and finds the closest remaining colour of a pixel.
/// Dithering feeds each choice back into the next one, so all arithmetic keeps the original's precision and order.
/// The reference build contracts a * b + c into one fused operation, hence the MultiplyAddEstimate calls.
/// Pixels are handled as (r, g, b, alpha) vectors.
/// </summary>
internal sealed class ColorOctree : IDisposable
{
    internal const int MaxDepth = 8;
    internal const int MaxColormap = 65536;
    private const int MaxNodes = 266817;
    private const int BlockShift = 9;
    /// <summary>Colormap arrays leave room for one whole vector past the end.</summary>
    private const int Padding = 8;

    [InlineArray(16)]
    private struct Children
    {
        private int _first;
    }

    private struct Node
    {
        public Children Child;      // 0 = none, the root is never a child
        public P Total;
        public double Error;
        public long Unique;
        public int Parent, Id, Level;
        public int FirstColor, LastColor;
    }

    private static readonly uint[] Spread = BuildSpread();
    private static readonly P[] Steps = BuildSteps();

    private Node[] _nodes = ArrayPool<Node>.Shared.Rent(4096);
    private int _used;
    private int _live;              // C "nodes"
    private int _depth;
    private int _reached;           // C "colors": leaves at the depth limit
    private double _pruningThreshold, _nextThreshold;

    private double[] _palette = [];
    private int _stride;
    private P[] _associated = [];

    private int[] _cacheBlocks = [];
    private int[] _cache = [];
    private int _cacheUsed;

    /// <summary>Colours the tree may keep.</summary>
    public int MaximumColors { get; }

    public QuantizeSettings Settings { get; set; }

    /// <summary>Whether colours are weighted by alpha. Taken from the last classified image, as in the original.</summary>
    public bool AssociateAlpha { get; private set; }

    /// <summary>Set when some image of a sequence has alpha.</summary>
    public bool SequenceAlpha { get; set; }

    public int Colors => _reached;

    /// <summary>The colormap in (r, g, b, alpha) order, once <see cref="DefineColormap()"/> ran.</summary>
    public S[] Colormap { get; private set; } = [];

    public int ColormapLength { get; private set; }

    public ColorOctree(in QuantizeSettings settings, int depth, int maximumColors)
    {
        Settings = settings;
        MaximumColors = maximumColors;
        _depth = Math.Clamp(depth, 2, MaxDepth);
        AddNode(0, 0, 0);
    }

    public void Dispose()
    {
        ArrayPool<Node>.Shared.Return(_nodes);
        _nodes = [];
        ReleaseColormap();
        if (_cacheBlocks.Length != 0) ArrayPool<int>.Shared.Return(_cacheBlocks);
        if (_cache.Length != 0) ArrayPool<int>.Shared.Return(_cache);
        _cacheBlocks = _cache = [];
    }

    private void ReleaseColormap()
    {
        if (_palette.Length != 0) ArrayPool<double>.Shared.Return(_palette);
        if (_associated.Length != 0) ArrayPool<P>.Shared.Return(_associated);
        _palette = [];
        _associated = [];
    }

    private static uint[] BuildSpread()
    {
        uint[] t = new uint[256];
        for (int v = 0; v < 256; v++)
            for (int bit = 0; bit < 8; bit++) t[v] |= (uint)(v >> bit & 1) << (4 * bit);
        return t;
    }

    /// <summary>Offset from the centre of a cube to the centre of child id, for each level.</summary>
    private static P[] BuildSteps()
    {
        P[] t = new P[16 * (MaxDepth + 1)];
        double bisect = 32768.0;
        for (int level = 1; level <= MaxDepth; level++)
        {
            bisect *= 0.5;
            for (int id = 0; id < 16; id++)
                t[16 * level + id] = Vector256.Create((id & 1) != 0 ? bisect : -bisect, (id & 2) != 0 ? bisect : -bisect,
                    (id & 4) != 0 ? bisect : -bisect, (id & 8) != 0 ? bisect : -bisect);
        }
        return t;
    }

    private int AddNode(int parent, int id, int level)
    {
        if (_used == _nodes.Length)
        {
            Node[] larger = ArrayPool<Node>.Shared.Rent(_used * 2);
            _nodes.AsSpan(0, _used).CopyTo(larger);
            ArrayPool<Node>.Shared.Return(_nodes);
            _nodes = larger;
        }
        _nodes[_used] = new Node { Parent = parent, Id = id, Level = level };
        _live++;
        return _used++;
    }

    // ---- pixel helpers

    /// <summary>Reads pixel <paramref name="x"/> of a row as (r, g, b, alpha); gray fills all three colours.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static S Load(ReadOnlySpan<float> row, int x, int channels)
    {
        int i = x * channels;
        switch (channels)
        {
            case 4 when i + 4 <= row.Length: return Vector128.Create<float>(row.Slice(i, 4));
            case 3:
            {
                ReadOnlySpan<float> p = row.Slice(i, 3);
                return Vector128.Create(p[0], p[1], p[2], Quantum.Opaque);
            }
            case 1: return Vector128.Create(row[i]).WithElement(3, Quantum.Opaque);
            default: return Vector128.Create(row[i]).WithElement(3, row[i + 1]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static P Widen(S v)
    {
        if (Avx.IsSupported) return Avx.ConvertToVector256Double(v);
        (Vector128<double> low, Vector128<double> high) = Vector128.Widen(v);
        return Vector256.Create(low, high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static S Narrow(P v)
        => Avx.IsSupported ? Avx.ConvertToVector128Single(v) : Vector128.Narrow(v.GetLower(), v.GetUpper());

    /// <summary>ClampPixel() of all four components; NaN becomes 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static P Clamp(P v)
        => Vector256.ConditionalSelect(Vector256.GreaterThan(v, P.Zero),
            Vector256.ConditionalSelect(Vector256.LessThan(v, Vector256.Create(65535.0)), v, Vector256.Create(65535.0)), P.Zero);

    /// <summary>ScaleQuantumToChar() of clamped samples, one byte per component.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ToBytes(S clamped)
    {
        Vector128<int> b = Vector128.ConvertToInt32(clamped / Vector128.Create(257f) + Vector128.Create(0.5f));
        Vector128<short> w = Vector128.Narrow(b, b);
        return Vector128.Narrow(w, w).AsUInt32().ToScalar();
    }

    /// <summary>ColorToQNodePath(): the child to take at each level, four bits per level.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Path(uint bytes, bool alpha)
    {
        uint[] t = Spread;
        uint path = t[(byte)bytes] | t[(byte)(bytes >> 8)] << 1 | t[(byte)(bytes >> 16)] << 2;
        return alpha ? path | t[bytes >> 24] << 3 : path;
    }

    /// <summary>AssociateAlphaPixel(): weights the colour of a translucent pixel by its alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static P Associate(S pixel, bool associate)
    {
        P v = Widen(pixel);
        if (!associate || pixel.GetElement(3) == Quantum.Opaque) return v;
        double alpha = Quantum.Scale * v.GetElement(3);
        return v * Vector256.Create(alpha, alpha, alpha, 1.0);
    }

    // ---- classification

    /// <summary>ClassifyImageColors(). Converts <paramref name="image"/> to the colorspace to quantize in.</summary>
    public void Classify(Image image)
    {
        QuantizeSettings settings = Settings;
        AssociateAlpha = (image.HasAlpha || SequenceAlpha)
            && !(settings.Colors == 2 && (settings.Colorspace is Colorspace.Gray or Colorspace.LinearGray));
        if (settings.Colorspace != image.Colorspace)
        {
            if (settings.Colorspace is not (Colorspace.Undefined or Colorspace.CMYK))
                ColorspaceTransform.Convert(image, settings.Colorspace);
            else if (!Operators.AlphaChannel.IsSrgbCompatible(image.Colorspace))
                ColorspaceTransform.Convert(image, Colorspace.sRGB);
        }
        int width = image.Width;
        Vector128<float>[] pixels = ArrayPool<S>.Shared.Rent(width);
        bool first = true;
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            LoadRow(image, y, pixels);
            if (_live > MaxNodes)
            {
                PruneLevel(0);
                _depth--;
            }
            ClassifyRow(image, y, pixels.AsSpan(0, width), first ? MaxDepth : _depth);
            if (first && _reached > MaximumColors)
            {
                PruneToDepth(0);
                first = false;
            }
        }
        ArrayPool<S>.Shared.Return(pixels);
    }

    internal static void LoadRow(Image image, int y, Span<S> pixels)
    {
        ReadOnlySpan<float> row = image.Row(y);
        int n = image.Channels;
        pixels = pixels[..image.Width];
        if (image.ColorChannels == 4)
        {
            // Black takes no part; K sits where alpha would be.
            for (int x = 0; x < pixels.Length; x++)
                pixels[x] = Vector128.Create<float>(row.Slice(x * n, 4)).WithElement(3, n == 5 ? row[x * n + 4] : Quantum.Opaque);
            return;
        }
        for (int x = 0; x < pixels.Length; x++) pixels[x] = Load(row, x, n);
    }

    /// <summary>IsPixelRun(): pixels from <paramref name="x"/> on that count as the same colour.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int RunLength(Image image, int y, ReadOnlySpan<S> pixels, int x)
    {
        S p = pixels[x];
        int next = x + 1;
        if (next >= pixels.Length) return 1;
        bool transparent = image.HasAlpha && p.GetElement(3) == 0f;
        if (!transparent && pixels[next] != p) return 1;
        for (; next < pixels.Length; next++)
        {
            S q = pixels[next];
            if (transparent ? q.GetElement(3) != 0f : q != p) break;
            if (image.ColorChannels == 4 && !transparent)
            {
                ReadOnlySpan<float> row = image.Row(y);
                if (row[x * image.Channels + 3] != row[next * image.Channels + 3]) break;
            }
        }
        return next - x;
    }

    private void ClassifyRow(Image image, int y, ReadOnlySpan<S> pixels, int depth)
    {
        bool associate = AssociateAlpha;
        P scale = associate ? Vector256.Create(Quantum.Scale) : Vector256.Create(Quantum.Scale, Quantum.Scale, Quantum.Scale, 0.0);
        ReadOnlySpan<P> steps = Steps;
        double rootError = _nodes[0].Error;
        int count;
        for (int x = 0; x < pixels.Length; x += count)
        {
            count = RunLength(image, y, pixels, x);
            P pixel = Associate(pixels[x], associate);
            P clamped = Widen(Narrow(Clamp(pixel)));
            uint path = Path(ToBytes(Narrow(clamped)), associate);
            P middle = Vector256.Create(32767.5);
            double weight = count;
            int node = 0;
            for (int level = 1; level <= depth; level++)
            {
                int id = (int)(path >> (4 * (MaxDepth - level))) & 15;
                middle += steps[16 * level + id];
                int child = _nodes[node].Child[id];
                if (child == 0)
                {
                    child = AddNode(node, id, level);
                    _nodes[node].Child[id] = child;
                    if (level == depth) _reached++;
                }
                node = child;
                P e = scale * (pixel - middle);
                double distance = Math.Sqrt(SumOfSquares(e));
                if (double.IsNaN(distance)) distance = 0.0;
                ref Node n = ref _nodes[node];
                n.Error = double.MultiplyAddEstimate(weight, distance, n.Error);
                rootError += n.Error;
            }
            ref Node leaf = ref _nodes[node];
            leaf.Unique += count;
            P opaque = associate ? clamped : clamped.WithElement(3, Quantum.Range);
            leaf.Total = Vector256.MultiplyAddEstimate(Vector256.Create(weight * Quantum.Scale), opaque, leaf.Total);
        }
        _nodes[0].Error = rootError;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumOfSquares(P v)
    {
        Vector128<double> low = v.GetLower(), high = v.GetUpper();
        double sum = low.ToScalar() * low.ToScalar();
        sum = double.MultiplyAddEstimate(low.GetElement(1), low.GetElement(1), sum);
        sum = double.MultiplyAddEstimate(high.ToScalar(), high.ToScalar(), sum);
        return double.MultiplyAddEstimate(high.GetElement(1), high.GetElement(1), sum);
    }

    // ---- reduction

    private int ChildCount => AssociateAlpha ? 16 : 8;

    private void PruneChild(int index)
    {
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) PruneChild(child);
        }
        if (_live <= MaximumColors) return;
        ref Node node = ref _nodes[index];
        ref Node parent = ref _nodes[node.Parent];
        parent.Unique += node.Unique;
        parent.Total += node.Total;
        parent.Child[node.Id] = 0;
        _live--;
    }

    private void PruneLevel(int index)
    {
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) PruneLevel(child);
        }
        if (_nodes[index].Level == _depth) PruneChild(index);
    }

    private void PruneToDepth(int index)
    {
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) PruneToDepth(child);
        }
        if (_nodes[index].Level > _depth) PruneChild(index);
    }

    private void CollectErrors(int index, Span<double> errors, ref int length)
    {
        errors[length++] = _nodes[index].Error;
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) CollectErrors(child, errors, ref length);
        }
    }

    private void ReduceNode(int index)
    {
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) ReduceNode(child);
        }
        double error = _nodes[index].Error;
        if (error <= _pruningThreshold)
        {
            PruneChild(index);
            return;
        }
        if (_nodes[index].Unique > 0) _reached++;
        if (error < _nextThreshold) _nextThreshold = error;
    }

    /// <summary>ReduceImageColors(): merges the cubes with the least error until the colours fit.</summary>
    public void Reduce()
    {
        _nextThreshold = 0.0;
        if (_reached <= MaximumColors) return;
        double[] errors = ArrayPool<double>.Shared.Rent(_used);
        int length = 0;
        CollectErrors(0, errors, ref length);
        long keep = 110L * (MaximumColors + 1) / 100;
        if (length > keep)
        {
            errors.AsSpan(0, length).Sort();
            _nextThreshold = errors[length - keep];
        }
        ArrayPool<double>.Shared.Return(errors);
        while (_reached > MaximumColors)
        {
            _pruningThreshold = _nextThreshold;
            _nextThreshold = _nodes[0].Error - 1;
            _reached = 0;
            ReduceNode(0);
        }
    }

    // ---- colormap

    /// <summary>SetImageColormap(): one colour per cube that holds pixels.</summary>
    public void DefineColormap()
    {
        int capacity = Math.Max(MaximumColors, _reached);
        if (capacity > MaxColormap) throw new MagickException($"unable to create a colormap of {capacity} colors");
        if (Colormap.Length < capacity) Colormap = new S[Math.Min(capacity, _live + 1)];
        ColormapLength = 0;
        DefineColormap(0);
        ReleaseColormap();
        int n = ColormapLength;
        _stride = n + Padding;
        _palette = ArrayPool<double>.Shared.Rent(4 * _stride);
        _associated = ArrayPool<P>.Shared.Rent(Math.Max(n, 1));
        Span<double> red = _palette.AsSpan(0, _stride), green = _palette.AsSpan(_stride, _stride),
            blue = _palette.AsSpan(2 * _stride, _stride), alpha = _palette.AsSpan(3 * _stride, _stride);
        for (int i = 0; i < n; i++)
        {
            P c = Associate(Colormap[i], AssociateAlpha);
            _associated[i] = c;
            (red[i], green[i], blue[i], alpha[i]) = (c[0], c[1], c[2], c[3]);
        }
    }

    private void DefineColormap(int index)
    {
        _nodes[index].FirstColor = ColormapLength;
        int count = ChildCount;
        for (int i = 0; i < count; i++)
        {
            int child = _nodes[index].Child[i];
            if (child != 0) DefineColormap(child);
        }
        ref Node node = ref _nodes[index];
        if (node.Unique != 0)
        {
            double weight = Quantum.SafeReciprocal(node.Unique);
            S color;
            float alpha = (float)(weight * Quantum.Range * node.Total.GetElement(3));
            if (!AssociateAlpha || alpha == Quantum.Opaque)
                color = Narrow(Vector256.Create(weight * Quantum.Range) * node.Total).WithElement(3, Quantum.Opaque);
            else
            {
                double gamma = Quantum.SafeReciprocal(Quantum.Scale * alpha);
                color = Narrow(Vector256.Create(weight * gamma * Quantum.Range) * node.Total).WithElement(3, alpha);
            }
            Colormap[ColormapLength++] = color;
        }
        node.LastColor = ColormapLength;
    }

    // ---- lookup

    /// <summary>FindClosestColor(): the colormap entry closest to a colour whose components are within 0..65535.</summary>
    public int FindClosest(P pixel) => FindClosest(pixel, Path(ToBytes(Narrow(pixel)), AssociateAlpha));

    private int FindClosest(P pixel, uint path)
    {
        Node[] nodes = _nodes;
        int node = 0;
        for (int index = MaxDepth - 1; index > 0; index--)
        {
            int child = nodes[node].Child[(int)(path >> (4 * index)) & 15];
            if (child == 0) break;
            node = child;
        }
        ref Node parent = ref nodes[nodes[node].Parent];
        return FindClosest(pixel, parent.FirstColor, parent.LastColor);
    }

    /// <summary>ClosestColor(): of equally close entries the last one wins. The original weights the target by alpha again.</summary>
    private int FindClosest(P pixel, int first, int last)
    {
        int length = last - first;
        if (length <= 1) return first;
        double target = pixel.GetElement(3), beta = AssociateAlpha ? Quantum.Scale * target : 1.0;
        ReadOnlySpan<double> red = _palette.AsSpan(first, length + Padding), green = _palette.AsSpan(_stride + first, length + Padding),
            blue = _palette.AsSpan(2 * _stride + first, length + Padding), alpha = _palette.AsSpan(3 * _stride + first, length + Padding);
        Vector512<double> r = Vector512.Create(beta * pixel.GetElement(0)), g = Vector512.Create(beta * pixel.GetElement(1)),
            b = Vector512.Create(beta * pixel.GetElement(2)), a = Vector512.Create(target);
        Vector512<double> closest = Vector512.Create(4.0 * 65536.0 * 65536.0 + 1.0), found = Vector512<double>.Zero;
        Vector512<double> position = Vector512.Create(0.0, 1, 2, 3, 4, 5, 6, 7), end = Vector512.Create((double)length);
        bool associate = AssociateAlpha;
        for (int i = 0; i < length; i += 8)
        {
            Vector512<double> d = Vector512.Create(red) - r, distance = d * d;
            d = Vector512.Create(green) - g;
            distance = Vector512.MultiplyAddEstimate(d, d, distance);
            d = Vector512.Create(blue) - b;
            distance = Vector512.MultiplyAddEstimate(d, d, distance);
            if (associate)
            {
                d = Vector512.Create(alpha) - a;
                distance = Vector512.MultiplyAddEstimate(d, d, distance);
                alpha = alpha[8..];
            }
            Vector512<double> closer = Vector512.LessThanOrEqual(distance, closest) & Vector512.LessThan(position, end);
            closest = Vector512.ConditionalSelect(closer, distance, closest);
            found = Vector512.ConditionalSelect(closer, position, found);
            position += Vector512.Create(8.0);
            red = red[8..];
            green = green[8..];
            blue = blue[8..];
        }
        Vector256<double> c0 = closest.GetLower(), c1 = closest.GetUpper(), f0 = found.GetLower(), f1 = found.GetUpper();
        Merge(ref c0, ref f0, c1, f1);
        Vector128<double> c2 = c0.GetLower(), c3 = c0.GetUpper(), f2 = f0.GetLower(), f3 = f0.GetUpper();
        double c = c2[0], f = f2[0];
        Merge(ref c, ref f, c2[1], f2[1]);
        Merge(ref c, ref f, c3[0], f3[0]);
        Merge(ref c, ref f, c3[1], f3[1]);
        return first + (int)f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Merge(ref Vector256<double> closest, ref Vector256<double> found, Vector256<double> closest2, Vector256<double> found2)
    {
        Vector256<double> second = Vector256.LessThan(closest2, closest)
            | (Vector256.Equals(closest2, closest) & Vector256.GreaterThan(found2, found));
        closest = Vector256.ConditionalSelect(second, closest2, closest);
        found = Vector256.ConditionalSelect(second, found2, found);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Merge(ref double closest, ref double found, double closest2, double found2)
    {
        if (closest2 < closest || (closest2 == closest && found2 > found)) (closest, found) = (closest2, found2);
    }

    /// <summary>The colormap entry weighted by its alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public P AssociatedColor(int index) => _associated[index];

    /// <summary>
    /// The entry for a dithered colour (clamped, exactly representable as float). Like the original, colours that agree
    /// in the upper six bits of each component share the answer found for the first of them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FindCached(P pixel, S narrowed)
    {
        uint bytes = ToBytes(narrowed), six = bytes >> 2 & 0x3f3f3f3f;
        int offset = (int)((six & 0x3f) | (six >> 2 & 0xfc0) | (six >> 4 & 0x3f000));
        if (AssociateAlpha) offset |= (int)(six >> 24) << 18;
        int block = _cacheBlocks[offset >> BlockShift];
        if (block != 0)
        {
            int entry = _cache[block + (offset & ((1 << BlockShift) - 1))];
            if (entry >= 0) return entry;
        }
        return FillCache(pixel, bytes, offset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FillCache(P pixel, uint bytes, int offset)
    {
        const int Size = 1 << BlockShift;
        ref int block = ref _cacheBlocks[offset >> BlockShift];
        if (block == 0)
        {
            if (_cacheUsed + Size > _cache.Length)
            {
                int[] larger = ArrayPool<int>.Shared.Rent(_cache.Length * 2);
                _cache.AsSpan(0, _cacheUsed).CopyTo(larger);
                ArrayPool<int>.Shared.Return(_cache);
                _cache = larger;
            }
            block = _cacheUsed;
            _cacheUsed += Size;
            _cache.AsSpan(block, Size).Fill(-1);
        }
        int entry = FindClosest(pixel, Path(bytes, AssociateAlpha));
        _cache[block + (offset & (Size - 1))] = entry;
        return entry;
    }

    /// <summary>Allocates the lookup cache of the dithering methods. It outlives an image: a sequence shares it.</summary>
    public void PrepareCache()
    {
        if (_cacheBlocks.Length != 0) return;
        _cacheBlocks = ArrayPool<int>.Shared.Rent(1 << (24 - BlockShift));
        _cacheBlocks.AsSpan().Clear();
        _cache = ArrayPool<int>.Shared.Rent(64 << BlockShift);
        _cacheUsed = 1 << BlockShift;   // block 0 means "none"
    }
}
