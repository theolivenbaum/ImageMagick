// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.JpegXl;

/// <summary>BlockCtxMap: from the surroundings of a block to the contexts of its coefficients.</summary>
internal sealed class JxlBlockContexts
{
    internal const int ZeroDensityContexts = 458, NonZeroBuckets = 37;

    private static readonly byte[] s_default =
    [
        0, 1, 2, 2, 3, 3, 4, 5, 6, 6, 6, 6, 6,
        7, 8, 9, 9, 10, 11, 12, 13, 14, 14, 14, 14, 14,
        7, 8, 9, 9, 10, 11, 12, 13, 14, 14, 14, 14, 14,
    ];

    internal readonly int[][] DcThresholds = [[], [], []];
    internal uint[] QuantThresholds = [];
    internal byte[] Map = s_default;
    internal int Count = 15, DcContexts = 1;

    internal int AcContexts => Count * (NonZeroBuckets + ZeroDensityContexts);

    internal static JxlBlockContexts Read(ref JxlBitReader br)
    {
        JxlBlockContexts b = new();
        if (br.Bool()) return b;
        for (int c = 0; c < 3; c++)
        {
            b.DcThresholds[c] = new int[br.Read(4)];
            b.DcContexts *= b.DcThresholds[c].Length + 1;
            foreach (ref int t in b.DcThresholds[c].AsSpan()) t = JxlBitReader.UnpackSigned(br.U32(0, 4, 16, 8, 272, 16, 65808, 32));
        }
        b.QuantThresholds = new uint[br.Read(4)];
        foreach (ref uint t in b.QuantThresholds.AsSpan()) t = br.U32(0, 2, 4, 3, 12, 5, 44, 8) + 1;
        int size = b.DcContexts * (b.QuantThresholds.Length + 1);
        if (size > 64) throw CoderSupport.Corrupt("block contexts");
        b.Map = new byte[3 * JxlStrategy.Orders * size];
        b.Count = JxlHistograms.DecodeContextMap(ref br, b.Map);
        if (b.Count > 16) throw CoderSupport.Corrupt("block contexts");
        return b;
    }

    /// <summary>EncodeBlockCtxMap(). There are no contexts by lowest frequencies.</summary>
    internal void Write(JxlBitWriter w)
    {
        w.Write(ReferenceEquals(Map, s_default));
        if (ReferenceEquals(Map, s_default)) return;
        w.Write(12, 0);
        w.Write(4, (uint)QuantThresholds.Length);
        foreach (uint t in QuantThresholds) w.U32(t - 1, 0, 2, 4, 3, 12, 5, 44, 8);
        JxlEntropyCode.StoreContextMap(Map, Count, w);
    }

    internal int Context(int dc, int quant, int order, int channel)
    {
        int q = 0;
        foreach (uint t in QuantThresholds)
            if (quant > t)
                q++;
        int i = (channel < 2 ? channel ^ 1 : 2) * JxlStrategy.Orders + order;
        return Map[(i * (QuantThresholds.Length + 1) + q) * DcContexts + dc];
    }

    internal int NonZeros(int predicted, int block) => (predicted >= 64 ? 36 : predicted < 8 ? predicted : 4 + predicted / 2) * Count + block;
    internal int ZeroDensity(int block) => Count * NonZeroBuckets + ZeroDensityContexts * block;

    internal static ReadOnlySpan<ushort> FrequencyContext =>
    [
        0xBAD, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15, 16, 16, 17, 17, 18, 18, 19, 19, 20, 20, 21, 21, 22, 22,
        23, 23, 23, 23, 24, 24, 24, 24, 25, 25, 25, 25, 26, 26, 26, 26, 27, 27, 27, 27, 28, 28, 28, 28, 29, 29, 29, 29, 30, 30, 30, 30,
    ];

    internal static ReadOnlySpan<ushort> CountContext =>
    [
        0xBAD, 0, 31, 62, 62, 93, 93, 93, 93, 123, 123, 123, 123, 152, 152, 152, 152, 152, 152, 152, 152, 180, 180, 180, 180, 180, 180, 180, 180, 180, 180, 180,
        180, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206, 206,
    ];
}

/// <summary>What the groups of a frame with transforms need.</summary>
internal sealed partial class JxlFrame
{
    internal const byte NoStrategy = 0xFF;
    internal const int GroupBlocks = 32, TileBlocks = 8;

    internal JxlBlockContexts BlockContexts = null!;
    private int _globalScale, _quantDc;
    internal float InverseGlobalScale;

    /// <summary>For each block of 8 x 8: twice the transform, plus one for its first block.</summary>
    internal byte[] Strategies = [];
    internal byte[] DcContexts = [];
    internal ushort[] Quants = [];
    internal sbyte[] TilesX = [], TilesB = [];
    internal int BlockStride => _size.BlocksX;
    internal int TileStride => JxlFrameSize.DivCeil(_size.BlocksX, TileBlocks);
    private int _usedStrategies;

    internal JxlPlane[] Dc = [];
    private bool _ownsDc;

    internal readonly float[][] Steps = new float[JxlStrategy.Tables][];
    internal int HistogramSets;
    internal JxlHistograms[] AcCodes = [];
    /// <summary>For each pass: orders of coefficients, by 3 * order + channel.</summary>
    internal int[][][] Orders = [];

    internal JxlFrameSize Size => _size;
    internal JxlPlane[] Planes => _planes;
    internal JxlCorrelation Correlation => _correlation;
    internal ReadOnlySpan<float> QuantBiases => _metadata.QuantBiases;

    private void DecodeVarDctGlobal(ref JxlBitReader br)
    {
        _globalScale = (int)br.U32(1, 11, 2049, 11, 4097, 12, 8193, 16);
        _quantDc = (int)br.U32(16, 0, 1, 5, 1, 8, 1, 16);
        InverseGlobalScale = 65536f / _globalScale;
        BlockContexts = JxlBlockContexts.Read(ref br);
        _correlation = JxlCorrelation.Read(ref br);
        br.Check();

        int blocks = CoderSupport.Size((long)_size.BlocksX * _size.BlocksY), tiles = TileStride * JxlFrameSize.DivCeil(_size.BlocksY, TileBlocks);
        Strategies = ArrayPool<byte>.Shared.Rent(blocks);
        Strategies.AsSpan(0, blocks).Fill(NoStrategy);
        Quants = ArrayPool<ushort>.Shared.Rent(blocks);
        DcContexts = ArrayPool<byte>.Shared.Rent(blocks);
        DcContexts.AsSpan(0, blocks).Clear();
        TilesX = new sbyte[tiles];
        TilesB = new sbyte[tiles];
        if (Header.Filter.EpfIterations > 0) _sigma = new(_size.BlocksX, _size.BlocksY);
        if (Header.Has(JxlFrameFlags.UseDcFrame))
        {
            JxlPicture? dc = Header.DcLevel < 4 ? _state.DcFrames[Header.DcLevel] : null;
            if (dc is null) throw CoderSupport.Corrupt("no frame of averages");
            Dc = dc.Planes;
            for (int c = 0; c < 3; c++)
                if (Dc[c].Width < _size.BlocksX >> Header.HShift[c] || Dc[c].Height < _size.BlocksY >> Header.VShift[c])
                    throw CoderSupport.Corrupt("frame of averages");
            return;
        }
        _ownsDc = true;
        Dc = [new(_size.BlocksX, _size.BlocksY), new(_size.BlocksX, _size.BlocksY), new(_size.BlocksX, _size.BlocksY)];
    }

    /// <summary>GetDcStep(): the step of the averages of a channel.</summary>
    private float DcStep(int c) => InverseGlobalScale / _quantDc * _dcQuants[c];

    private (int X, int Y, int Width, int Height) DcGroup(int group)
    {
        int dim = _size.DcGroupDim / 8, x = group % _size.DcGroupsX * dim, y = group / _size.DcGroupsX * dim;
        return (x, y, Math.Min(dim, _size.BlocksX - x), Math.Min(dim, _size.BlocksY - y));
    }

    private void DecodeVarDctDc(ref JxlBitReader br, int group)
    {
        (int x0, int y0, int width, int height) = DcGroup(group);
        float mul = 1f / (1 << (int)br.Read(2));
        JxlFrameHeader h = Header;
        JxlModularImage image = new(_full.BitDepth);
        for (int i = 0; i < 3; i++)
        {
            int c = i < 2 ? i ^ 1 : i;
            image.Channels.Add(new(width >> h.HShift[c], height >> h.VShift[c]));
        }
        try
        {
            image.Decode(ref br, 1 + group, _tree);
            br.Check();
            image.UndoTransforms(false);
            for (int c = 0; c < 3; c++)
            {
                JxlChannel from = image.Channels[c < 2 ? c ^ 1 : c], luma = image.Channels[0];
                float factor = DcStep(c) * mul, lumaFactor = DcStep(1) * mul;
                bool correlated = h.Is444 && c != 1;
                float ratio = c == 0 ? _correlation.X(_correlation.DcX) : _correlation.B(_correlation.DcB);
                for (int y = 0; y < from.Height; y++)
                {
                    Span<float> o = Dc[c].Row((y0 >> h.VShift[c]) + y).Slice(x0 >> h.HShift[c], from.Width);
                    ReadOnlySpan<int> row = from.Row(y), l = luma.Row(y);
                    if (correlated) for (int x = 0; x < o.Length; x++) o[x] = MathF.FusedMultiplyAdd(l[x] * lumaFactor, ratio, row[x] * factor);
                    else for (int x = 0; x < o.Length; x++) o[x] = row[x] * factor;
                }
            }
            if (BlockContexts.DcContexts > 1) ClassifyDc(image, x0, y0, width, height);
        }
        finally
        {
            image.Release();
        }
    }

    private void ClassifyDc(JxlModularImage image, int x0, int y0, int width, int height)
    {
        JxlFrameHeader h = Header;
        for (int y = 0; y < height; y++)
        {
            Span<byte> o = DcContexts.AsSpan((y0 + y) * _size.BlocksX + x0, width);
            foreach (int c in (ReadOnlySpan<int>)[0, 2, 1])
            {
                int[] thresholds = BlockContexts.DcThresholds[c];
                ReadOnlySpan<int> row = image.Channels[c < 2 ? c ^ 1 : c].Row(y >> h.VShift[c]);
                for (int x = 0; x < width; x++)
                {
                    int bucket = 0, v = row[x >> h.HShift[c]];
                    foreach (int t in thresholds)
                        if (v > t)
                            bucket++;
                    o[x] = (byte)(o[x] * (thresholds.Length + 1) + bucket);
                }
            }
        }
    }

    private void DecodeAcMetadata(ref JxlBitReader br, int group)
    {
        (int x0, int y0, int width, int height) = DcGroup(group);
        int count = (int)br.Read(JxlUintConfig.CeilLog2(width * height)) + 1;
        int tilesX = width + 7 >> 3, tilesY = height + 7 >> 3, stride = _size.BlocksX;
        JxlModularImage image = new(_full.BitDepth);
        image.Channels.Add(new(tilesX, tilesY, 3, 3));
        image.Channels.Add(new(tilesX, tilesY, 3, 3));
        image.Channels.Add(new(count, 2));
        image.Channels.Add(new(width, height));
        try
        {
            image.Decode(ref br, 1 + 2 * _size.DcGroups + group, _tree);
            br.Check();
            image.UndoTransforms(false);
            for (int y = 0; y < tilesY; y++)
            {
                ReadOnlySpan<int> x = image.Channels[0].Row(y), b = image.Channels[1].Row(y);
                int at = (y0 / 8 + y) * TileStride + x0 / 8;
                for (int i = 0; i < tilesX; i++)
                {
                    TilesX[at + i] = (sbyte)Math.Clamp(x[i], sbyte.MinValue, sbyte.MaxValue);
                    TilesB[at + i] = (sbyte)Math.Clamp(b[i], sbyte.MinValue, sbyte.MaxValue);
                }
            }
            ReadOnlySpan<int> strategies = image.Channels[2].Row(0), quants = image.Channels[2].Row(1);
            JxlLoopFilter filter = Header.Filter;
            int used = 0, next = 0;
            foreach (int s in image.Channels[3].Data.AsSpan(0, width * height))
                if ((uint)s >= 8)
                    throw CoderSupport.Corrupt("sharpness");
            for (int y = y0; y < y0 + height; y++)
                for (int x = x0; x < x0 + width; x++)
                {
                    if (Strategies[y * stride + x] != NoStrategy) continue;
                    if (next >= count) throw CoderSupport.Corrupt("blocks");
                    int strategy = strategies[next];
                    if ((uint)strategy >= JxlStrategy.Count) throw CoderSupport.Corrupt("transform");
                    used |= 1 << strategy;
                    int w = JxlStrategy.BlocksX(strategy), h = JxlStrategy.BlocksY(strategy);
                    if (w * h > 1 && !Header.Is444) throw CoderSupport.Corrupt("transform");
                    if (x % GroupBlocks + w > GroupBlocks || y % GroupBlocks + h > GroupBlocks || x + w > x0 + width || y + h > y0 + height) throw CoderSupport.Corrupt("transform position");
                    for (int iy = 0; iy < h; iy++)
                    {
                        Span<byte> row = Strategies.AsSpan((y + iy) * stride + x, w);
                        foreach (byte b in row)
                            if (b != NoStrategy)
                                throw CoderSupport.Corrupt("transforms overlap");
                        row.Fill((byte)(strategy << 1));
                    }
                    Strategies[y * stride + x] |= 1;
                    int quant = 1 + Math.Clamp(quants[next++], 0, 255);
                    Quants[y * stride + x] = (ushort)quant;
                    if (_sigma is null) continue;
                    // ComputeSigma().
                    float scale = filter.QuantMul / (_globalScale * (1f / 65536) * quant * JxlFilterChain.InverseSigmaNumerator);
                    for (int iy = 0; iy < h; iy++)
                    {
                        ReadOnlySpan<int> sharpness = image.Channels[3].Row(y - y0 + iy).Slice(x - x0, w);
                        Span<float> row = _sigma.Row(y + iy).Slice(x, w);
                        for (int ix = 0; ix < w; ix++) row[ix] = 1f / Math.Min(-1e-4f, scale * filter.SharpLut[sharpness[ix]]);
                    }
                }
            Interlocked.Or(ref _usedStrategies, used);
        }
        finally
        {
            image.Release();
        }
    }

    /// <summary>AdaptiveDCSmoothing().</summary>
    private void FinishVarDctDc()
    {
        int width = _size.BlocksX, height = _size.BlocksY;
        if (!_ownsDc || Header.Has(JxlFrameFlags.SkipDcSmoothing) || width <= 2 || height <= 2) return;
        JxlPlane[] from = Dc, to = [new(width, height), new(width, height), new(width, height)];
        Dc = to;
        try
        {
            for (int c = 0; c < 3; c++)
            {
                from[c].Row(0).CopyTo(to[c].Row(0));
                from[c].Row(height - 1).CopyTo(to[c].Row(height - 1));
            }
            Vector3Steps steps = new(DcStep(0), DcStep(1), DcStep(2));
            RowParallel.ForRange(height - 2, width * 24, (first, end) =>
            {
                for (int y = first + 1; y < end + 1; y++) SmoothRow(from, to, y, width, steps);
            });
        }
        finally
        {
            foreach (JxlPlane p in from) p.Release();
        }
    }

    private readonly record struct Vector3Steps(float X, float Y, float B);

    private static void SmoothRow(JxlPlane[] from, JxlPlane[] to, int y, int width, Vector3Steps steps)
    {
        const float Side = 0.20345139757231578f, Corner = 0.0334829185968739f, Middle = 1.0f - 4.0f * (Side + Corner);
        for (int c = 0; c < 3; c++)
        {
            Span<float> f = from[c].Row(y), t = to[c].Row(y);
            t[0] = f[0];
            t[width - 1] = f[width - 1];
        }
        int x = 1;
        Span<float> tail = stackalloc float[16];
        for (; x < width - 1; x += 16)
        {
            int n = Math.Min(16, width - 1 - x);
            Smooth(0, x, n, tail, out Vector512<float> mx, out Vector512<float> sx);
            Smooth(1, x, n, tail, out Vector512<float> my, out Vector512<float> sy);
            Smooth(2, x, n, tail, out Vector512<float> mb, out Vector512<float> sb);
            Vector512<float> gap = Vector512.Create(0.5f);
            gap = Vector512.Max(gap, Vector512.Abs((mx - sx) / steps.X));
            gap = Vector512.Max(gap, Vector512.Abs((my - sy) / steps.Y));
            gap = Vector512.Max(gap, Vector512.Abs((mb - sb) / steps.B));
            Vector512<float> factor = Vector512.Max(Vector512<float>.Zero, Vector512.FusedMultiplyAdd(Vector512.Create(-4f), gap, Vector512.Create(3f)));
            Write(to[0], Vector512.FusedMultiplyAdd(sx - mx, factor, mx), tail);
            Write(to[1], Vector512.FusedMultiplyAdd(sy - my, factor, my), tail);
            Write(to[2], Vector512.FusedMultiplyAdd(sb - mb, factor, mb), tail);

            void Write(JxlPlane plane, Vector512<float> v, Span<float> tail)
            {
                if (n == 16)
                {
                    v.CopyTo(plane.Row(y)[x..]);
                    return;
                }
                v.CopyTo(tail);
                tail[..n].CopyTo(plane.Row(y)[x..]);
            }
        }

        void Smooth(int c, int x, int n, Span<float> tail, out Vector512<float> middle, out Vector512<float> smooth)
        {
            ReadOnlySpan<float> top = from[c].Row(y - 1), row = from[c].Row(y), bottom = from[c].Row(y + 1);
            Vector512<float> tl = Load(top, x - 1, tail), tc = Load(top, x, tail), tr = Load(top, x + 1, tail);
            Vector512<float> ml = Load(row, x - 1, tail), mr = Load(row, x + 1, tail);
            Vector512<float> bl = Load(bottom, x - 1, tail), bc = Load(bottom, x, tail), br = Load(bottom, x + 1, tail);
            middle = Load(row, x, tail);
            Vector512<float> corner = (tl + tr) + (bl + br), side = (ml + mr) + (tc + bc);
            smooth = Vector512.FusedMultiplyAdd(corner, Vector512.Create(Corner), Vector512.FusedMultiplyAdd(side, Vector512.Create(Side), middle * Middle));

            Vector512<float> Load(ReadOnlySpan<float> s, int at, Span<float> tail)
            {
                if (at + 16 <= s.Length) return Vector512.Create(s[at..]);
                tail.Clear();
                s[at..Math.Min(s.Length, at + n)].CopyTo(tail);
                return Vector512.Create<float>(tail);
            }
        }
    }

    private void DecodeVarDctAcGlobal(ref JxlBitReader br)
    {
        JxlQuantEncoding?[] encodings = new JxlQuantEncoding?[JxlStrategy.Tables];
        if (!br.Bool())
            for (int i = 0; i < encodings.Length; i++) encodings[i] = JxlQuantEncoding.Read(ref br, i, 1 + 3 * _size.DcGroups + i, _tree);
        int usedOrders = 0;
        for (int s = 0; s < JxlStrategy.Count; s++)
        {
            if ((_usedStrategies >> s & 1) == 0) continue;
            usedOrders |= 1 << JxlStrategy.Order(s);
            int table = JxlStrategy.Table(s);
            Steps[table] ??= encodings[table]?.Steps(table) ?? JxlQuantEncoding.LibrarySteps(table);
        }
        HistogramSets = 1 + (int)br.Read(JxlUintConfig.CeilLog2(_size.Groups));
        AcCodes = new JxlHistograms[Header.Passes];
        Orders = new int[Header.Passes][][];
        for (int pass = 0; pass < Header.Passes; pass++)
        {
            Orders[pass] = ReadOrders(ref br, usedOrders);
            AcCodes[pass] = JxlHistograms.Decode(ref br, HistogramSets * BlockContexts.AcContexts);
            br.Check();
        }
    }

    /// <summary>DecodeCoeffOrders().</summary>
    private static int[][] ReadOrders(ref JxlBitReader br, int used)
    {
        int coded = (int)br.U32(0x5F, 0, 0x13, 0, 0, 0, 0, 13);
        int[][] orders = new int[3 * JxlStrategy.Orders][];
        JxlSymbolReader reader = coded == 0 ? default : new(JxlHistograms.Decode(ref br, 8), ref br);
        for (int order = 0; order < JxlStrategy.Orders; order++)
        {
            bool isUsed = (used >> order & 1) != 0, isCoded = (coded >> order & 1) != 0;
            if (!isUsed && !isCoded) continue;
            int[] natural = JxlStrategy.NaturalOrder(order);
            for (int c = 0; c < 3; c++)
            {
                orders[3 * order + c] = natural;
                if (!isCoded) continue;
                int[] permuted = new int[natural.Length];
                JxlFrame.ReadPermutation(ref br, ref reader, natural.Length / 64, natural.Length, permuted);
                br.Check();
                foreach (ref int v in permuted.AsSpan()) v = natural[v];
                orders[3 * order + c] = permuted;
            }
        }
        if (coded != 0) reader.Finish();
        return orders;
    }

    private void ReleaseVarDct()
    {
        if (Strategies.Length > 0) ArrayPool<byte>.Shared.Return(Strategies);
        if (DcContexts.Length > 0) ArrayPool<byte>.Shared.Return(DcContexts);
        if (Quants.Length > 0) ArrayPool<ushort>.Shared.Return(Quants);
        (Strategies, DcContexts, Quants) = ([], [], []);
        if (_ownsDc) foreach (JxlPlane p in Dc) p.Release();
        Dc = [];
    }
}

/// <summary>DecodeGroup(): the coefficients of a group of 256 x 256 pixels, and what becomes of them.</summary>
internal sealed class JxlGroupDecoder : IDisposable
{
    private const int Blocks = JxlFrame.GroupBlocks, MaxSize = 64 * Blocks * Blocks;

    private readonly JxlFrame _frame;
    /// <summary>Coefficients of the group, or only of one block when there is but one pass.</summary>
    private readonly int[] _coefficients;
    private readonly float[] _block;
    private readonly byte[] _nonZeros;
    private readonly JxlDctScratch _scratch;
    private readonly bool _single;
    private readonly float _scaleX, _scaleB;

    [ThreadStatic] private static JxlDctScratch? s_scratch;

    internal JxlGroupDecoder(JxlFrame frame)
    {
        _frame = frame;
        _single = frame.Header.Passes == 1;
        _coefficients = ArrayPool<int>.Shared.Rent(3 * MaxSize);
        // Blocks are cleared after use.
        _coefficients.AsSpan(0, 3 * MaxSize).Clear();
        _block = ArrayPool<float>.Shared.Rent(3 * MaxSize);
        _nonZeros = ArrayPool<byte>.Shared.Rent(3 * Blocks * Blocks);
        _scratch = s_scratch ?? new();
        s_scratch = null;
        _scaleX = MathF.Pow(1 / 1.25f, frame.Header.XQmScale - 2f);
        _scaleB = MathF.Pow(1 / 1.25f, frame.Header.BQmScale - 2f);
    }

    public void Dispose()
    {
        ArrayPool<int>.Shared.Return(_coefficients);
        ArrayPool<float>.Shared.Return(_block);
        ArrayPool<byte>.Shared.Return(_nonZeros);
        s_scratch = _scratch;
    }

    private (int X, int Y, int Width, int Height) Area(int group)
    {
        JxlFrameSize size = _frame.Size;
        int x = group % size.GroupsX * Blocks, y = group / size.GroupsX * Blocks;
        return (x, y, Math.Min(Blocks, size.BlocksX - x), Math.Min(Blocks, size.BlocksY - y));
    }

    /// <summary>Reads one pass of the group. The only pass is also rendered.</summary>
    internal void Decode(ref JxlBitReader br, int group, int pass)
    {
        JxlFrame f = _frame;
        int selector = (int)br.Read(JxlUintConfig.CeilLog2(f.HistogramSets));
        if (selector >= f.HistogramSets) throw CoderSupport.Corrupt("histogram selector");
        JxlSymbolReader reader = new(f.AcCodes[pass], ref br);
        try
        {
            (int x0, int y0, int width, int height) = Area(group);
            int contexts = selector * f.BlockContexts.AcContexts, offset = 0, shift = f.Header.PassShift[pass];
            int[][] orders = f.Orders[pass];
            Span<int> coefficients = _coefficients;
            Span<int> nonZeros = stackalloc int[3];
            for (int by = 0; by < height; by++)
            {
                int at = (y0 + by) * f.BlockStride + x0;
                for (int bx = 0; bx < width; bx++)
                {
                    int s = f.Strategies[at + bx];
                    if ((s & 1) == 0) continue;
                    s >>= 1;
                    int log = JxlStrategy.LogBlocks(s), size = 64 << log;
                    nonZeros.Clear();
                    foreach (int c in (ReadOnlySpan<int>)[1, 0, 2])
                    {
                        int sx = bx >> f.Header.HShift[c], sy = by >> f.Header.VShift[c];
                        if (sx << f.Header.HShift[c] != bx || sy << f.Header.VShift[c] != by) continue;
                        nonZeros[c] = ReadBlock(ref reader, ref br, contexts, s, log, c, sx, sy, f.DcContexts[at + bx], f.Quants[at + bx], shift,
                            orders[3 * JxlStrategy.Order(s) + c], coefficients.Slice(offset + c * size, size));
                    }
                    if (_single) Render(x0 + bx, y0 + by, bx, by, s, coefficients[..(3 * size)], nonZeros);
                    else offset += 3 * size;
                }
            }
            reader.Finish();
        }
        finally
        {
            reader.Dispose();
        }
    }

    /// <summary>DecodeACVarBlock(). Returns the number of coefficients that are not zero.</summary>
    private int ReadBlock(ref JxlSymbolReader reader, ref JxlBitReader br, int contexts, int strategy, int log, int channel, int bx, int by, int dc, int quant, int shift, int[] order, Span<int> block)
    {
        JxlBlockContexts map = _frame.BlockContexts;
        int covered = 1 << log, size = covered * 64;
        Span<byte> nz = _nonZeros.AsSpan(channel * Blocks * Blocks, Blocks * Blocks);
        int at = by * Blocks + bx;
        int predicted = bx == 0 ? by == 0 ? 32 : nz[at - Blocks] : by == 0 ? nz[at - 1] : nz[at - Blocks] + nz[at - 1] + 1 >> 1;
        int blockContext = map.Context(dc, quant, JxlStrategy.Order(strategy), channel);
        uint read = reader.Read(contexts + map.NonZeros(predicted, blockContext), ref br);
        if (read > size - covered) throw CoderSupport.Corrupt("number of coefficients");
        int left = (int)read;
        byte average = (byte)(left + covered - 1 >> log);
        int width = JxlStrategy.BlocksX(strategy), height = JxlStrategy.BlocksY(strategy);
        if (log == 0) nz[at] = average;
        else for (int y = 0; y < height; y++) nz.Slice(at + y * Blocks, width).Fill(average);
        if (left == 0) return 0;

        int histograms = contexts + map.ZeroDensity(blockContext), previous = left > size / 16 ? 0 : 1;
        ReadOnlySpan<byte> clusters = reader.ContextMap.Slice(histograms, JxlBlockContexts.ZeroDensityContexts);
        ReadOnlySpan<ushort> counts = JxlBlockContexts.CountContext, frequencies = JxlBlockContexts.FrequencyContext;
        ReadOnlySpan<int> positions = order.AsSpan(0, size);
        block = block[..size];
        for (int k = covered; k < positions.Length; k++)
        {
            int context = (counts[left + covered - 1 >> log & 63] + frequencies[k >> log & 63]) * 2 + previous;
            uint u = reader.ReadClustered(clusters[context], ref br);
            if (u == 0)
            {
                // Too few places left; the contexts also rely on this.
                if (left >= size - k) break;
                previous = 0;
                continue;
            }
            previous = 1;
            block[positions[k]] += JxlBitReader.UnpackSigned(u) << shift;
            if (--left == 0) return (int)read;
        }
        throw CoderSupport.Corrupt("coefficients");
    }

    /// <summary>Renders the group when its passes are there.</summary>
    internal void Finish(int group)
    {
        if (_single) return;
        JxlFrame f = _frame;
        (int x0, int y0, int width, int height) = Area(group);
        int offset = 0;
        Span<int> some = [1, 1, 1];
        for (int by = 0; by < height; by++)
            for (int bx = 0; bx < width; bx++)
            {
                int s = f.Strategies[(y0 + by) * f.BlockStride + x0 + bx];
                if ((s & 1) == 0) continue;
                s >>= 1;
                int size = 3 * 64 << JxlStrategy.LogBlocks(s);
                Render(x0 + bx, y0 + by, bx, by, s, _coefficients.AsSpan(offset, size), some);
                offset += size;
            }
    }

    /// <summary>AdjustQuantBias().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> Unbias(Vector512<int> q, float one, float other)
    {
        Vector512<float> quant = Vector512.ConvertToSingle(q), sign = quant & Vector512.Create(-0f), abs = Vector512.AndNot(quant, Vector512.Create(-0f));
        Vector512<float> small = Vector512.GreaterThan(abs, Vector512<float>.Zero) & (Vector512.Create(one) ^ sign);
        Vector512<float> large = Vector512.FusedMultiplyAdd(Vector512.Create(-other), Reciprocal(quant), quant);
        return Vector512.ConditionalSelect(Vector512.LessThan(abs, Vector512.Create(1.125f)), small, large);
    }

    /// <summary>The approximation that the original gets from the same processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Reciprocal(Vector512<float> v)
    {
        if (Avx512F.IsSupported) return Avx512F.Reciprocal14(v);
        if (Avx.IsSupported) return Vector512.Create(Avx.Reciprocal(v.GetLower()), Avx.Reciprocal(v.GetUpper()));
        return Vector512<float>.One / v;
    }

    /// <summary>Dequantises and transforms a block, and clears its coefficients. (x, y): in the frame, (bx, by): in the group.</summary>
    private void Render(int x, int y, int bx, int by, int strategy, Span<int> coefficients, ReadOnlySpan<int> nonZeros)
    {
        JxlFrame f = _frame;
        int size = coefficients.Length / 3, tile = y / JxlFrame.TileBlocks * f.TileStride + x / JxlFrame.TileBlocks;
        float scale = f.InverseGlobalScale / f.Quants[y * f.BlockStride + x];
        ReadOnlySpan<float> steps = f.Steps[JxlStrategy.Table(strategy)], biases = f.QuantBiases;
        Span<float> block = _block.AsSpan(0, 3 * size);
        float scaleX = scale * _scaleX, scaleB = scale * _scaleB;
        float ratioX = f.Correlation.X(f.TilesX[tile]), ratioB = f.Correlation.B(f.TilesB[tile]);
        bool flat = strategy == 0 && (nonZeros[0] | nonZeros[1] | nonZeros[2]) == 0;
        if (!flat) Dequantise(coefficients, block, steps, size, new(scaleX, scale, scaleB), ratioX, ratioB, biases);

        int width = JxlStrategy.BlocksX(strategy), height = JxlStrategy.BlocksY(strategy);
        JxlFrameHeader h = f.Header;
        for (int c = 0; c < 3; c++)
        {
            int sx = x >> h.HShift[c], sy = y >> h.VShift[c];
            if (bx >> h.HShift[c] << h.HShift[c] != bx || by >> h.VShift[c] << h.VShift[c] != by) continue;
            JxlPlane dc = f.Dc[c], plane = f.Planes[c];
            Span<float> output = plane.Samples[(sy * 8 * plane.Stride + sx * 8)..];
            if (flat)
            {
                Vector256<float> v = Vector256.Create(dc.Row(sy)[sx]);
                for (int i = 0; i < 8; i++) v.CopyTo(output[(i * plane.Stride)..]);
                continue;
            }
            Span<float> channel = block.Slice(c * size, size);
            JxlDct.LowFrequencies(height, width, dc.Samples[(sy * dc.Stride + sx)..], dc.Stride, channel);
            JxlDct.ToPixels(strategy, channel, output, plane.Stride, _scratch);
        }
        if (!flat) coefficients.Clear();
    }

    private readonly record struct Scales(float X, float Y, float B);

    private static void Dequantise(ReadOnlySpan<int> q, Span<float> block, ReadOnlySpan<float> steps, int size, Scales scales, float ratioX, float ratioB, ReadOnlySpan<float> biases)
    {
        ReadOnlySpan<int> qx = q[..size], qy = q.Slice(size, size), qb = q.Slice(2 * size, size);
        ReadOnlySpan<float> sx = steps[..size], sy = steps.Slice(size, size), sb = steps.Slice(2 * size, size);
        Span<float> ox = block[..size], oy = block.Slice(size, size), ob = block.Slice(2 * size, size);
        float bias0 = biases[0], bias1 = biases[1], bias2 = biases[2], other = biases[3];
        while (qx.Length >= 16)
        {
            Vector512<float> x = Unbias(Vector512.Create(qx), bias0, other) * (Vector512.Create(sx) * scales.X);
            Vector512<float> y = Unbias(Vector512.Create(qy), bias1, other) * (Vector512.Create(sy) * scales.Y);
            Vector512<float> b = Unbias(Vector512.Create(qb), bias2, other) * (Vector512.Create(sb) * scales.B);
            Vector512.FusedMultiplyAdd(Vector512.Create(ratioX), y, x).CopyTo(ox);
            y.CopyTo(oy);
            Vector512.FusedMultiplyAdd(Vector512.Create(ratioB), y, b).CopyTo(ob);
            qx = qx[16..];
            qy = qy[16..];
            qb = qb[16..];
            sx = sx[16..];
            sy = sy[16..];
            sb = sb[16..];
            ox = ox[16..];
            oy = oy[16..];
            ob = ob[16..];
        }
    }
}
