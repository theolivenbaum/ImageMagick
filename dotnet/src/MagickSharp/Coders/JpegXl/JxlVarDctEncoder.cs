// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MagickSharp.Icc;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Working memory of the encoder with transforms, one per task.</summary>
internal sealed class JxlVarDctScratch
{
    internal const int MaxSize = 64 * 64;

    internal readonly JxlDctScratch Transform = new(64);
    internal readonly float[] Block = new float[3 * MaxSize];
    /// <summary>Luma by the steps of X, X, luma by the steps of B, B.</summary>
    internal readonly float[] Correlation = new float[4 * MaxSize];
    internal readonly float[] Laplacian = new float[LaplacianStride * 70], Sums = new float[2 * 17 * 17];
    internal readonly byte[] Priority = new byte[64];
    internal readonly float[] Entropy = new float[64];

    internal const int LaplacianStride = 96;

    [ThreadStatic] private static JxlVarDctScratch? s_kept;

    internal static JxlVarDctScratch Take()
    {
        JxlVarDctScratch s = s_kept ?? new();
        s_kept = null;
        return s;
    }

    internal static void Return(JxlVarDctScratch s) => s_kept = s;
}

/// <summary>
/// Encodes a frame with transforms of blocks: the default heuristics of the original (enc_heuristics.cc and what it calls),
/// without patches, and without the search with Butteraugli that efforts 8 and 9 add.
/// </summary>
internal sealed partial class JxlVarDctEncoder : IDisposable
{
    private const int TileBlocks = JxlFrame.TileBlocks, GroupBlocks = JxlFrame.GroupBlocks;

    private readonly JxlEncoderSettings _settings;
    private readonly JxlFrameSize _size;
    private readonly JxlModularEncoder _modular;
    private readonly JxlFrameHeader _header;
    private readonly float _distance;
    private readonly int _effort, _speed, _blocksX, _blocksY, _tilesX, _tilesY;

    /// <summary>X, Y and B, padded to whole blocks.</summary>
    private readonly JxlPlane[] _planes;
    private readonly JxlPlane[] _dc;

    // For each block. The strategies are stored as in the decoder.
    private readonly byte[] _strategies, _sharpness;
    private readonly float[] _field, _mask;
    private readonly int[] _quants;
    // For each tile of 64 x 64 pixels.
    private readonly sbyte[] _factorsX, _factorsB;
    private readonly JxlCorrelation _correlation = new();

    /// <summary>Transforms in each of the groups of 2048 x 2048 pixels.</summary>
    private readonly int[] _blockCounts;
    private int _globalScale, _quantDc;
    private float _scale, _inverseScale, _multiplierX, _multiplierB;

    internal JxlVarDctEncoder(JxlEncoderSettings settings, JxlFrameSize size, JxlModularEncoder modular, JxlFrameHeader header)
    {
        (_settings, _size, _modular, _header) = (settings, size, modular, header);
        (_distance, _effort, _speed) = (settings.Distance, settings.Effort, settings.DecodingSpeed);
        (_blocksX, _blocksY) = (size.BlocksX, size.BlocksY);
        (_tilesX, _tilesY) = (JxlFrameSize.DivCeil(_blocksX, TileBlocks), JxlFrameSize.DivCeil(_blocksY, TileBlocks));
        int blocks = CoderSupport.Size((long)_blocksX * _blocksY);
        _planes = [new(_blocksX * 8, _blocksY * 8), new(_blocksX * 8, _blocksY * 8), new(_blocksX * 8, _blocksY * 8)];
        _dc = [new(_blocksX, _blocksY), new(_blocksX, _blocksY), new(_blocksX, _blocksY)];
        _strategies = ArrayPool<byte>.Shared.Rent(blocks);
        _sharpness = ArrayPool<byte>.Shared.Rent(blocks);
        _field = ArrayPool<float>.Shared.Rent(blocks);
        _mask = ArrayPool<float>.Shared.Rent(blocks);
        _quants = ArrayPool<int>.Shared.Rent(blocks);
        _factorsX = new sbyte[_tilesX * _tilesY];
        _factorsB = new sbyte[_tilesX * _tilesY];
        _blockCounts = new int[size.DcGroups];
        _coefficients = new int[size.Groups][];
        _tokens = new JxlTokens[size.Groups];
        foreach (ref JxlTokens t in _tokens.AsSpan()) t = new();
    }

    public void Dispose()
    {
        foreach (JxlPlane p in _planes) p.Release();
        foreach (JxlPlane p in _dc) p.Release();
        ArrayPool<byte>.Shared.Return(_strategies);
        ArrayPool<byte>.Shared.Return(_sharpness);
        ArrayPool<float>.Shared.Return(_field);
        ArrayPool<float>.Shared.Return(_mask);
        ArrayPool<int>.Shared.Return(_quants);
        ReleaseCoefficients();
        foreach (JxlTokens t in _tokens) t.Dispose();
        _code?.Dispose();
    }

    /// <summary>Chooses all parameters, and quantises. Sets the fields of the frame header that depend on them.</summary>
    internal void Analyze(Image image, IccProfile? profile, JxlMetadata metadata)
    {
        SetHeader();
        ConvertColors(image, profile, metadata);
        FindQuantisation();
        if (_header.Filter.Gaborish) SharpenForGaborish();
        FindTiles();
        Quantise();
        foreach (JxlPlane p in _planes) p.Release();
        RowParallel.For(_size.DcGroups, 1L << 20, g =>
        {
            if (!UsesLowFrame) _modular.Add(_modular.VarDctDc(g), QuantiseDc(g), _speed >= 1 ? JxlTreeKind.GradientDc : JxlTreeKind.WeightedDc);
            _modular.Add(_modular.Metadata(g), Metadata(g), _effort <= 3 ? JxlTreeKind.MetadataFast : JxlTreeKind.Metadata);
        });
        Tokenize();
    }

    /// <summary>LoopFilterFromParams(), and the scale of the steps of X from ComputeEncodingData().</summary>
    private void SetHeader()
    {
        JxlLoopFilter f = _header.Filter;
        f.Gaborish = _effort >= 5 && _speed < 4;
        f.EpfIterations = 0;
        ReadOnlySpan<float> thresholds = [0.7f, 1.5f, 4f];
        if (_speed < 3)
            for (int i = _speed == 2 ? 1 : 0; i < thresholds.Length; i++)
                if (_distance >= thresholds[i])
                    f.EpfIterations++;
        _header.XQmScale = 2 + (_distance > 1.25f ? 1 : 0) + (_distance > 9 ? 1 : 0) + (_distance < 0.299f ? 1 : 0);
        _header.BQmScale = 2;
        if (UsesLowFrame) _header.Flags |= JxlFrameFlags.UseDcFrame;
        _multiplierX = MathF.Pow(1.25f, _header.XQmScale - 2f);
        _multiplierB = MathF.Pow(1.25f, _header.BQmScale - 2f);
    }

    // ---- Colours ----

    /// <summary>ToXYB().</summary>
    private void ConvertColors(Image image, IccProfile? profile, JxlMetadata m)
    {
        bool gray = image.ColorChannels == 1, linear = m.Color.IsLinear, encodes = JxlFrameEncoder.EncodesGray(image);
        Image? converted = null;
        try
        {
            if (profile is not null)
            {
                converted = image.Clone();
                Round(converted, m.Depth, encodes);
                IccProfile target = new(JxlIcc.Create(JxlColorEncoding.Create(gray, linear: true))!);
                IccTransform.Apply(converted, profile, target, IccIntent.Relative, true);
                (image, linear, encodes) = (converted, true, false);
            }
            Image from = image;
            int channels = from.Channels, step = gray ? 0 : 1;
            // The original gets whole numbers.
            float levels = m.Depth.IsFloat || converted is not null ? 0 : m.Depth.Bits == 8 ? 255 : 65535;
            RowParallel.ForRange(from.Height, from.Width * 60L, (first, end) =>
            {
                for (int y = first; y < end; y++)
                {
                    ReadOnlySpan<float> s = from.Row(y);
                    Span<float> r = _planes[0].Row(y), g = _planes[1].Row(y), b = _planes[2].Row(y);
                    int width = from.Width;
                    for (int x = 0, k = 0; x < width; x++, k += channels) (r[x], g[x], b[x]) = (s[k], s[k + step], s[k + 2 * step]);
                    if (encodes)
                    {
                        for (int x = 0; x < width; x++) r[x] = (float)PixelGamma.Encode(r[x]);
                        r[..width].CopyTo(g);
                        r[..width].CopyTo(b);
                    }
                    ToXyb(r, g, b, width, levels, linear);
                }
            });
            if (image.HasAlpha) SimplifyInvisible(from);
        }
        finally
        {
            converted?.Dispose();
        }
        int padded = _blocksX * 8, height = _size.Height;
        foreach (JxlPlane p in _planes)
        {
            for (int y = 0; y < height; y++) p.Row(y)[_size.Width..padded].Fill(p.Row(y)[_size.Width - 1]);
            for (int y = height; y < _blocksY * 8; y++) p.Row(height - 1)[..padded].CopyTo(p.Row(y));
        }
    }

    /// <summary>What the original hands over: whole numbers, and gray with the gamma of sRGB.</summary>
    private static void Round(Image image, JxlBitDepth depth, bool encodes)
    {
        if (depth.IsFloat && !encodes) return;
        double levels = depth.IsFloat ? 0 : depth.Bits == 8 ? 255 : 65535;
        int channels = image.Channels, colors = image.ColorChannels;
        RowParallel.ForRange(image.Height, image.Stride * 4L, (first, end) =>
        {
            for (int y = first; y < end; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int x = 0; x < row.Length; x += channels)
                    foreach (ref float v in row.Slice(x, colors))
                    {
                        double q = encodes ? PixelGamma.Encode(v) : v;
                        v = (float)(levels == 0 ? q : Math.Floor(Math.Clamp(q / Quantum.Range, 0, 1) * levels + 0.5) / levels * Quantum.Range);
                    }
            }
        });
    }

    private static void ToXyb(Span<float> r, Span<float> g, Span<float> b, int width, float levels, bool linear)
    {
        const float Bias = 0.0037930732552754493f, M02 = 0.078f, M00 = 0.30f, M10 = 0.23f, M20 = 0.24342268924547819f, M21 = 0.20476744424496821f;
        Vector512<float> bias = Vector512.Create(Bias), root = Vector512.Create(-MathF.Cbrt(Bias)), half = Vector512.Create(0.5f);
        for (int x = 0; x < width; x += 16)
        {
            Vector512<float> vr = Load(r[x..], levels, linear), vg = Load(g[x..], levels, linear), vb = Load(b[x..], levels, linear);
            Vector512<float> m0 = Fma(Vector512.Create(M00), vr, Fma(Vector512.Create(1f - M02 - M00), vg, Fma(Vector512.Create(M02), vb, bias)));
            Vector512<float> m1 = Fma(Vector512.Create(M10), vr, Fma(Vector512.Create(1f - M02 - M10), vg, Fma(Vector512.Create(M02), vb, bias)));
            Vector512<float> m2 = Fma(Vector512.Create(M20), vr, Fma(Vector512.Create(M21), vg, Fma(Vector512.Create(1f - M20 - M21), vb, bias)));
            m0 = CubeRoot(m0, root);
            m1 = CubeRoot(m1, root);
            m2 = CubeRoot(m2, root);
            (half * (m0 - m1)).CopyTo(r[x..]);
            (half * (m0 + m1)).CopyTo(g[x..]);
            m2.CopyTo(b[x..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<float> Load(ReadOnlySpan<float> s, float levels, bool linear)
        {
            Vector512<float> v = Vector512.Create(s) * (1f / 65535);
            if (levels != 0) v = Vector512.Floor(Fma(Vector512.Min(Vector512.Max(v, Vector512<float>.Zero), Vector512<float>.One), Vector512.Create(levels), Vector512.Create(0.5f))) * (1f / levels);
            return linear ? v : JxlColor.SrgbToLinear(v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Fma(Vector512<float> a, Vector512<float> b, Vector512<float> c) => Vector512.FusedMultiplyAdd(a, b, c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Fma(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Vector256.FusedMultiplyAdd(a, b, c);

    /// <summary>CubeRootAndAdd(), of what is not negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> CubeRoot(Vector512<float> x, Vector512<float> add)
    {
        x = Vector512.Max(x, Vector512<float>.Zero);
        Vector512<int> bits = x.AsInt32(), start = Vector512.Create(0x54800000) - (bits >> 23) * 0x002AAAAA;
        Vector512<float> r = Vector512.AndNot(start, Vector512.Equals(bits, Vector512<int>.Zero)).AsSingle(), third = Vector512.Create(1f / 3), x3 = x * third;
        for (int i = 0; i < 3; i++)
        {
            Vector512<float> r2 = r * r;
            r = Fma(-x3, r2 * r2, r * (4f / 3));
        }
        Vector512<float> s = r * r;
        r = Fma(third, Fma(-x, s * s, r), r);
        return Fma(r * r, x, add);
    }

    /// <summary>Gives transparent pixels colours that take few bits.</summary>
    private void SimplifyInvisible(Image image)
    {
        int width = image.Width, height = image.Height;
        byte[] visible = ArrayPool<byte>.Shared.Rent(width * height);
        try
        {
            int transparent = 0;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                Span<byte> v = visible.AsSpan(y * width, width);
                for (int x = 0, k = image.Channels - 1; x < width; x++, k += image.Channels)
                {
                    v[x] = row[k] > 0 ? (byte)1 : (byte)0;
                    transparent |= v[x] ^ 1;
                }
            }
            if (transparent == 0) return;
            RowParallel.For(3, (long)width * height * 4, c =>
            {
                for (int y = 0; y < height; y++) Simplify(_planes[c], visible, y, width, height);
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(visible);
        }
    }

    private static void Simplify(JxlPlane plane, byte[] visible, int y, int width, int height)
    {
        bool hasAbove = y > 0, hasBelow = y + 1 < height;
        Span<float> row = plane.Row(y)[..width], above = hasAbove ? plane.Row(y - 1)[..width] : row, below = hasBelow ? plane.Row(y + 1)[..width] : row;
        ReadOnlySpan<byte> a = visible.AsSpan(y * width, width), pa = hasAbove ? visible.AsSpan((y - 1) * width, width) : a, na = hasBelow ? visible.AsSpan((y + 1) * width, width) : a;
        for (int x = 0; x < row.Length; x++)
        {
            if (a[x] != 0) continue;
            float d = 0, sum = 0;
            if (x > 0) Add(row[x - 1], 1 + a[x - 1]);
            if (x + 1 < row.Length)
            {
                if (hasAbove) Add(above[x + 1], 1);
                Add(row[x + 1], 2 * a[x + 1]);
                if (hasAbove) Add(above[x + 1], 2 * pa[x + 1]);
                if (hasBelow) Add(below[x + 1], 2 * na[x + 1]);
            }
            if (hasAbove) Add(above[x], 2 * pa[x]);
            if (hasBelow) Add(below[x], 2 * na[x]);
            row[x] = d > 1 ? sum / d : sum;

            void Add(float v, int weight)
            {
                sum += v * weight;
                d += weight;
            }
        }
    }

    // ---- The scale of the quantisation ----

    private static float InitialQuantDc(float distance)
    {
        const float Knee = 2.9f;
        float d = Math.Max(0.5f * distance, Math.Min(distance, Knee * MathF.Pow(1 / Knee * distance, 0.57f)));
        return Math.Min(1.12f / d, 50f);
    }

    /// <summary>ComputeGlobalScaleAndQuant().</summary>
    private void SetScale(float quantDc, float median, float deviation)
    {
        int scale = (int)Math.Clamp(65536 * (median - deviation) / 5, 1, 1 << 15);
        _globalScale = Math.Max(1, Math.Min(scale, (int)(quantDc * 4096 * 1.6)));
        _inverseScale = 65536f / _globalScale;
        _scale = _globalScale * (1f / 65536);
        _quantDc = Math.Max(1, (int)Math.Min(1 << 16, quantDc * _inverseScale + 0.5f));
    }

    /// <summary>SetQuantField(), for the scale alone.</summary>
    private void SetScale(float quantDc)
    {
        int count = _blocksX * _blocksY;
        float[] data = ArrayPool<float>.Shared.Rent(count);
        Span<float> d = data.AsSpan(0, count);
        _field.AsSpan(0, count).CopyTo(d);
        d.Sort();
        float median = d[count / 2];
        foreach (ref float v in d) v = Math.Abs(v - median);
        d.Sort();
        SetScale(quantDc, median, d[count / 2]);
        ArrayPool<float>.Shared.Return(data);
    }

    private static ReadOnlySpan<float> InverseDcSteps => [4096, 512, 256];
    private float InverseDcStep(int c) => _scale * _quantDc * InverseDcSteps[c];
    private float DcStep(int c) => _inverseScale / _quantDc / InverseDcSteps[c];

    // ---- Lowest frequencies and parameters ----

    /// <summary>The lowest frequencies are a frame of their own.</summary>
    private bool UsesLowFrame => _distance >= 4.5f && _effort >= 4;
    internal JxlPlane[] LowFrequencies => _dc;
    private bool ExtraPrecision => _distance >= 2 && _effort >= 4;

    private (int X, int Y, int Width, int Height) DcGroup(int group)
    {
        int dim = _size.DcGroupDim / 8, x = group % _size.DcGroupsX * dim, y = group / _size.DcGroupsX * dim;
        return (x, y, Math.Min(dim, _blocksX - x), Math.Min(dim, _blocksY - y));
    }

    /// <summary>AddVarDCTDC().</summary>
    private JxlModularImage QuantiseDc(int group)
    {
        (int x0, int y0, int width, int height) = DcGroup(group);
        JxlModularImage image = new(8);
        for (int i = 0; i < 3; i++)
        {
            image.Channels.Add(new(width, height));
            image.Channels[i].Allocate();
        }
        bool precise = ExtraPrecision;
        float mul = precise ? 2 : 1;
        JxlChannel luma = image.Channels[0];
        foreach (int c in (ReadOnlySpan<int>)[1, 0, 2])
        {
            JxlChannel channel = image.Channels[c < 2 ? c ^ 1 : c];
            float inverse = InverseDcStep(c) * mul, factor = c == 1 ? 0 : DcStep(1) / mul * (c == 0 ? _correlation.X(_correlation.DcX) : _correlation.B(_correlation.DcB));
            JxlWeighted state = precise && _speed < 1 ? new(JxlWeightedHeader.Default, width) : default;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<float> from = _dc[c].Row(y0 + y).Slice(x0, width);
                Span<int> o = channel.Row(y);
                ReadOnlySpan<int> l = luma.Row(y)[..o.Length];
                if (!precise)
                {
                    if (c == 1) for (int x = 0; x < o.Length; x++) o[x] = Round(from[x] * inverse);
                    else for (int x = 0; x < o.Length; x++) o[x] = Round((from[x] - l[x] * factor) * inverse);
                    continue;
                }
                if (_speed < 1) state.StartRow(y);
                for (int x = 0; x < o.Length; x++)
                {
                    JxlModularImage.Neighbours(channel, o, x, y, out long left, out long top, out long topLeft, out long topRight, out long topTop);
                    int guess = _speed < 1 ? (int)state.Predict(x, top, left, topRight, topLeft, topTop) : (int)JxlModularImage.ClampedGradient((int)left, (int)top, (int)topLeft);
                    float v = (c == 1 ? from[x] : from[x] - l[x] * factor) * inverse - guess;
                    int residual = v is > -0.62f and < 0.62f ? 0 : Round(v);
                    if (residual is > 2 or < -2) residual = Round(v * 0.5f) * 2;
                    o[x] = residual + guess;
                    if (_speed < 1) state.Update(o[x], x);
                }
            }
            if (precise && _speed < 1) state.Dispose();
        }
        return image;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(float v) => (int)MathF.Round(v, MidpointRounding.AwayFromZero);

    /// <summary>AddACMetadata().</summary>
    private JxlModularImage Metadata(int group)
    {
        (int x0, int y0, int width, int height) = DcGroup(group);
        int count = 0, tilesX = width + 7 >> 3, tilesY = height + 7 >> 3;
        for (int y = y0; y < y0 + height; y++)
            foreach (byte s in _strategies.AsSpan(y * _blocksX + x0, width)) count += s & 1;
        JxlModularImage image = new(8);
        image.Channels.Add(new(tilesX, tilesY, 3, 3));
        image.Channels.Add(new(tilesX, tilesY, 3, 3));
        image.Channels.Add(new(count, 2));
        image.Channels.Add(new(width, height));
        foreach (JxlChannel c in image.Channels) c.Allocate();
        for (int y = 0; y < tilesY; y++)
        {
            Span<int> rx = image.Channels[0].Row(y), rb = image.Channels[1].Row(y);
            int at = (y0 / 8 + y) * _tilesX + x0 / 8;
            for (int x = 0; x < tilesX; x++) (rx[x], rb[x]) = (_factorsX[at + x], _factorsB[at + x]);
        }
        Span<int> strategies = image.Channels[2].Row(0), quants = image.Channels[2].Row(1);
        int next = 0;
        for (int y = 0; y < height; y++)
        {
            int at = (y0 + y) * _blocksX + x0;
            Span<int> sharpness = image.Channels[3].Row(y);
            for (int x = 0; x < width; x++)
            {
                sharpness[x] = _sharpness[at + x];
                if ((_strategies[at + x] & 1) == 0) continue;
                strategies[next] = _strategies[at + x] >> 1;
                quants[next++] = _quants[at + x] - 1;
            }
        }
        _blockCounts[group] = count;
        return image;
    }

    // ---- Output ----

    /// <summary>The parameters of all groups: quantisation, contexts of blocks, and correlation of the lowest frequencies.</summary>
    internal void WriteGlobal(JxlBitWriter w)
    {
        w.U32((uint)_globalScale, 1, 11, 2049, 11, 4097, 12, 8193, 16);
        w.U32((uint)_quantDc, 16, 0, 1, 5, 1, 8, 1, 16);
        _contexts.Write(w);
        bool isDefault = _correlation.DcX == 0 && _correlation.DcB == 0;
        w.Write(isDefault);
        if (isDefault) return;
        w.U32(JxlCorrelation.DefaultFactor, JxlCorrelation.DefaultFactor, 0, 256, 0, 2, 8, 258, 16);
        w.F16(_correlation.BaseX);
        w.F16(_correlation.BaseB);
        w.Write(8, (uint)(_correlation.DcX + 128));
        w.Write(8, (uint)(_correlation.DcB + 128));
    }

    internal void WriteLowGroup(JxlBitWriter w, int group)
    {
        if (UsesLowFrame) return;
        w.Write(2, ExtraPrecision ? 1u : 0);
        _modular.WriteStream(_modular.VarDctDc(group), w);
    }

    internal void WriteMetadata(JxlBitWriter w, int group)
    {
        (_, _, int width, int height) = DcGroup(group);
        w.Write(JxlBitWriter.CeilLog2(width * height), (uint)(_blockCounts[group] - 1));
        _modular.WriteStream(_modular.Metadata(group), w);
    }

    internal void WriteCoefficientsGlobal(JxlBitWriter w)
    {
        // The matrices of the library, and one set of distributions.
        w.Write(true);
        w.Write(JxlBitWriter.CeilLog2(_size.Groups), 0);
        WriteOrders(w);
        JxlEntropyOptions options = new()
        {
            Clustering = _effort <= 2 ? JxlClustering.Fastest : _effort <= 8 ? JxlClustering.Fast : JxlClustering.Best,
            Uints = _effort <= 8 ? JxlUintChoice.None : JxlUintChoice.Best,
            Search = _effort <= 7 ? JxlHistogramSearch.Approximate : JxlHistogramSearch.Precise,
            Copies = _effort <= 8 ? JxlCopies.None : JxlCopies.Runs,
            MaxHistograms = _speed >= 1 ? 6 : int.MaxValue,
        };
        _code = JxlEntropyCode.Build(options, _contexts.AcContexts, _tokens, w, out _);
    }

    internal void WriteGroup(JxlBitWriter w, int group) => _code!.Write(_tokens[group].Span, w);
}
