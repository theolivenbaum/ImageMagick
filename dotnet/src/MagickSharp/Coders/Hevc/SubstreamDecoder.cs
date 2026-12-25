using System.Numerics;
using System.Runtime.CompilerServices;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Parses and reconstructs coding tree units (H.265 clauses 7.3.8, 8.4 and 8.6), one after another. Each thread has one.
/// The loop filters come later, on the whole picture.
/// </summary>
internal sealed class SubstreamDecoder
{
    /// <summary>What passes from the end of one stretch of CTUs to the start of another: contexts, Rice statistics, QP.</summary>
    public const int StateLength = HevcTables.ContextCount + 5;

    private readonly HevcPicture _picture;
    private readonly SequenceParameters _sps;
    private readonly PictureParameters _pps;
    private readonly ScalingLists? _scaling;
    private readonly byte[] _contexts = new byte[HevcTables.ContextCount];
    private readonly int[] _riceStatistics = new int[4];
    private readonly short[] _coefficients = new short[32 * 32], _residual = new short[32 * 32], _lumaResidual = new short[32 * 32];
    private readonly ushort[] _above = new ushort[IntraPrediction.BorderLength], _left = new ushort[IntraPrediction.BorderLength];
    private readonly byte[] _codedSubBlocks = new byte[9 * 9];

    private CabacDecoder _cabac;
    private SliceHeader _slice = null!;

    // The current CTU: position in luma samples, and which of its neighbours can be predicted from.
    private int _ctbX, _ctbY, _ctbMask;
    private bool _hasLeft, _hasAbove, _hasAboveLeft, _hasAboveRight, _filterLeft, _filterAbove;

    // Quantisation: 8.6.1.
    private int _qp, _qpPrevious, _qpGroupX, _qpGroupY, _qpDelta, _cbQpOffset, _crQpOffset;
    private bool _qpDeltaCoded, _chromaQpOffsetCoded;

    // The current coding unit.
    private int _cuX, _cuY, _cuLog2, _maxTransformDepth;
    private bool _bypass, _split;
    private readonly byte[] _lumaModes = new byte[4], _chromaModes = new byte[4];
    private readonly bool[] _chromaDerived = new bool[4];

    // What ResidualCoding found.
    private int _lastX, _lastY;
    private bool _transformSkip;

    public SubstreamDecoder(HevcPicture picture)
    {
        (_picture, _sps, _pps) = (picture, picture.Sps, picture.Pps);
        _scaling = _sps.Scaling is null ? null : _pps.Scaling ?? _sps.Scaling;
        _ctbMask = (1 << _sps.CtbLog2) - 1;
    }

    public void SaveState(Span<byte> state)
    {
        _contexts.CopyTo(state);
        for (int i = 0; i < 4; i++) state[HevcTables.ContextCount + i] = (byte)Math.Min(_riceStatistics[i], 255);
        state[HevcTables.ContextCount + 4] = (byte)(sbyte)_qp;
    }

    public void LoadState(ReadOnlySpan<byte> state)
    {
        state[..HevcTables.ContextCount].CopyTo(_contexts);
        for (int i = 0; i < 4; i++) _riceStatistics[i] = state[HevcTables.ContextCount + i];
        _qp = (sbyte)state[HevcTables.ContextCount + 4];
    }

    /// <summary>9.3.2.2.</summary>
    public void InitialiseState(SliceHeader slice)
    {
        _slice = slice;
        int qp = Math.Clamp(_slice.Qp, 0, 51);
        ReadOnlySpan<byte> values = HevcTables.InitValues;
        for (int i = 0; i < _contexts.Length; i++) _contexts[i] = InitialState(values[i], qp);
        _riceStatistics.AsSpan().Clear();
        _qp = _slice.Qp;
    }

    internal static byte InitialState(int value, int qp)
    {
        int slope = (value >> 4) * 5 - 45, offset = ((value & 15) << 3) - 16;
        int state = Math.Clamp((slope * qp >> 4) + offset, 1, 126);
        return (byte)(state <= 63 ? 63 - state << 1 : state - 64 << 1 | 1);
    }

    /// <summary>Starts a slice segment or a substream at a position in its data.</summary>
    public void Start(SliceHeader slice, int position)
    {
        _slice = slice;
        _cabac = new CabacDecoder(slice.Data, position, slice.Substreams[^1]);
    }

    public void ResetQp() => _qp = _slice.Qp;

    public void ResetChromaQpOffsets() => _cbQpOffset = _crQpOffset = 0;

    /// <summary>end_of_subset_one_bit, and going on with what comes after it.</summary>
    public void EndSubstream()
    {
        if (_cabac.Terminate() == 0) throw CoderSupport.Corrupt("end of substream");
        Start(_slice, _cabac.EndPosition);
    }

    public bool EndOfSlice() => _cabac.Terminate() != 0;

    /// <summary>
    /// Whether a CTB left of or above the current one is in the same slice. It is by position alone, because with tiles or
    /// several slices another thread may still be busy with it.
    /// </summary>
    private bool InSameSlice(int address, int neighbour)
    {
        int[] order = _picture.RasterToTile;
        return order[neighbour] >= order[_slice.SliceAddress] && order[neighbour] < order[address];
    }

    private bool Available(int address, int neighbour) => _picture.TileOf[address] == _picture.TileOf[neighbour] && InSameSlice(address, neighbour);

    /// <summary>Whether the deblocking filter works across the border to a CTB left or above.</summary>
    private bool FilterEdge(int address, int neighbour)
        => (_pps.FilterAcrossTiles || _picture.TileOf[address] == _picture.TileOf[neighbour]) && (_slice.FilterAcrossSlices || InSameSlice(address, neighbour));

    /// <summary>coding_tree_unit( ).</summary>
    public void DecodeCtu(int address)
    {
        HevcPicture p = _picture;
        int column = address % p.WidthInCtbs, row = address / p.WidthInCtbs;
        (_ctbX, _ctbY) = (column << _sps.CtbLog2, row << _sps.CtbLog2);
        p.Slices[address] = _slice;
        _hasLeft = column > 0 && Available(address, address - 1);
        _hasAbove = row > 0 && Available(address, address - p.WidthInCtbs);
        _hasAboveLeft = row > 0 && column > 0 && Available(address, address - p.WidthInCtbs - 1);
        _hasAboveRight = row > 0 && column + 1 < p.WidthInCtbs && Available(address, address - p.WidthInCtbs + 1);
        _filterLeft = column > 0 && FilterEdge(address, address - 1);
        _filterAbove = row > 0 && FilterEdge(address, address - p.WidthInCtbs);

        if (_slice.SaoLuma || _slice.SaoChroma) ParseSao(address);
        CodingQuadtree(_ctbX, _ctbY, _sps.CtbLog2, 0);
        if (_cabac.Overrun) throw CoderSupport.Truncated();
    }

    private void ParseSao(int address)
    {
        HevcPicture p = _picture;
        ref SaoParameters sao = ref p.Sao[address];
        // Merging stays within the slice, not the slice segment, and within the tile.
        if (_hasLeft && _cabac.Decode(ref _contexts[HevcTables.SaoMerge]) != 0)
        {
            sao = p.Sao[address - 1];
            return;
        }
        if (_hasAbove && _cabac.Decode(ref _contexts[HevcTables.SaoMerge]) != 0)
        {
            sao = p.Sao[address - p.WidthInCtbs];
            return;
        }
        Span<int> offsets = stackalloc int[4];
        for (int c = 0; c < p.Components; c++)
        {
            if (!(c == 0 ? _slice.SaoLuma : _slice.SaoChroma)) continue;
            ref SaoComponent s = ref sao[c];
            if (c == 2) s.Type = sao[1].Type;
            else s.Type = (byte)(_cabac.Decode(ref _contexts[HevcTables.SaoType]) == 0 ? 0 : 1 + _cabac.Bypass());
            if (s.Type == 0) continue;
            int depth = p.Depth(c), max = (1 << Math.Min(depth, 10) - 5) - 1, shift = c == 0 ? _pps.SaoShiftLuma : _pps.SaoShiftChroma;
            for (int i = 0; i < 4; i++)
            {
                int v = 0;
                while (v < max && _cabac.Bypass() != 0) v++;
                offsets[i] = v;
            }
            if (s.Type == 1)
            {
                for (int i = 0; i < 4; i++) if (offsets[i] != 0 && _cabac.Bypass() != 0) offsets[i] = -offsets[i];
                s.Position = (byte)_cabac.Bypass(5);
            }
            else
            {
                (offsets[2], offsets[3]) = (-offsets[2], -offsets[3]);
                s.Position = c == 2 ? sao[1].Position : (byte)_cabac.Bypass(2);
            }
            (s.Offset1, s.Offset2, s.Offset3, s.Offset4) = ((short)(offsets[0] << shift), (short)(offsets[1] << shift), (short)(offsets[2] << shift), (short)(offsets[3] << shift));
        }
    }

    private void CodingQuadtree(int x, int y, int log2, int depth)
    {
        int size = 1 << log2;
        bool split;
        if (x + size <= _sps.Width && y + size <= _sps.Height)
            split = log2 > _sps.MinCbLog2 && _cabac.Decode(ref _contexts[HevcTables.SplitCu + SplitContext(x, y, depth)]) != 0;
        else split = log2 > _sps.MinCbLog2;
        if (_pps.QpDeltaEnabled && log2 >= _sps.CtbLog2 - _pps.QpDeltaDepth)
        {
            (_qpDeltaCoded, _qpDelta) = (false, 0);
            (_qpGroupX, _qpGroupY, _qpPrevious) = (x, y, _qp);
        }
        if (_slice.ChromaQpOffsets && log2 >= _sps.CtbLog2 - _pps.ChromaQpOffsetDepth) _chromaQpOffsetCoded = false;
        if (!split)
        {
            CodingUnit(x, y, log2, depth);
            return;
        }
        int half = size >> 1, x1 = x + half, y1 = y + half;
        CodingQuadtree(x, y, log2 - 1, depth + 1);
        if (x1 < _sps.Width) CodingQuadtree(x1, y, log2 - 1, depth + 1);
        if (y1 < _sps.Height) CodingQuadtree(x, y1, log2 - 1, depth + 1);
        if (x1 < _sps.Width && y1 < _sps.Height) CodingQuadtree(x1, y1, log2 - 1, depth + 1);
    }

    private int SplitContext(int x, int y, int depth)
    {
        byte[] depths = _picture.Depths;
        int at = (y >> 3) * _picture.Stride8 + (x >> 3), context = 0;
        if (((x & _ctbMask) != 0 || _hasLeft) && depths[at - 1] > depth) context++;
        if (((y & _ctbMask) != 0 || _hasAbove) && depths[at - _picture.Stride8] > depth) context++;
        return context;
    }

    /// <summary>QpY of the current coding unit (8-283).</summary>
    private void SetQp()
    {
        if (!_pps.QpDeltaEnabled) return;
        HevcPicture p = _picture;
        int at = (_qpGroupY >> 3) * p.Stride8 + (_qpGroupX >> 3);
        int a = (_qpGroupX & _ctbMask) != 0 ? p.Qps[at - 1] : _qpPrevious;
        int b = (_qpGroupY & _ctbMask) != 0 ? p.Qps[at - p.Stride8] : _qpPrevious;
        int offset = 6 * (_sps.LumaDepth - 8);
        _qp = ((a + b + 1 >> 1) + _qpDelta + 52 + 2 * offset) % (52 + offset) - offset;
    }

    private void CodingUnit(int x, int y, int log2, int depth)
    {
        HevcPicture p = _picture;
        (_cuX, _cuY, _cuLog2) = (x, y, log2);
        SetQp();
        _bypass = _pps.TransquantBypass && _cabac.Decode(ref _contexts[HevcTables.TransquantBypass]) != 0;
        _split = log2 == _sps.MinCbLog2 && _cabac.Decode(ref _contexts[HevcTables.PartMode]) == 0;
        int size = 1 << log2;
        bool pcm = !_split && _sps.PcmEnabled && log2 >= _sps.PcmMinLog2 && log2 <= _sps.PcmMaxLog2 && _cabac.Terminate() != 0;
        MarkEdges(x, y, size);
        if (pcm)
        {
            PcmSamples(x, y, log2);
            FillModes(x, y, size, 1);
        }
        else
        {
            PredictionModes(x, y, size);
            _maxTransformDepth = _sps.MaxTransformDepthIntra + (_split ? 1 : 0);
            TransformTree(x, y, x, y, log2, 0, 0, 0, 0);
        }

        int blocks = size >> 3, at = (y >> 3) * p.Stride8 + (x >> 3);
        bool unfiltered = _bypass || pcm && _sps.PcmLoopFilterDisabled;
        if (unfiltered && !p.HasUnfiltered) p.HasUnfiltered = true;
        for (int i = 0; i < blocks; i++, at += p.Stride8)
        {
            p.Depths.AsSpan(at, blocks).Fill((byte)depth);
            p.Qps.AsSpan(at, blocks).Fill((sbyte)_qp);
            if (unfiltered) p.Unfiltered.AsSpan(at, blocks).Fill(true);
        }
    }

    private void FillModes(int x, int y, int size, int mode)
    {
        int blocks = size >> 2, at = (y >> 2) * _picture.Stride4 + (x >> 2);
        for (int i = 0; i < blocks; i++, at += _picture.Stride4) _picture.Modes.AsSpan(at, blocks).Fill((byte)mode);
    }

    /// <summary>Marks the left and upper border of a transform block for the deblocking filter (8.7.2.2).</summary>
    private void MarkEdges(int x, int y, int size)
    {
        if (_slice.DeblockingDisabled) return;
        HevcPicture p = _picture;
        int blocks = size >> 2, at = (y >> 2) * p.Stride4 + (x >> 2);
        if ((x & 7) == 0 && ((x & _ctbMask) != 0 || _filterLeft))
            for (int i = 0; i < blocks; i++) p.Edges[at + i * p.Stride4] |= HevcPicture.VerticalEdge;
        if ((y & 7) == 0 && ((y & _ctbMask) != 0 || _filterAbove))
            for (int i = 0; i < blocks; i++) p.Edges[at + i] |= HevcPicture.HorizontalEdge;
    }

    private void PcmSamples(int x, int y, int log2)
    {
        HevcPicture p = _picture;
        int position = _cabac.EndPosition, end = _slice.Substreams[^1];
        if (position > end) throw CoderSupport.Truncated();
        HevcBitReader reader = new(_slice.Data.AsSpan(position, end - position));
        for (int c = 0; c < p.Components; c++)
        {
            int shiftX = c == 0 ? 0 : p.ShiftX, shiftY = c == 0 ? 0 : p.ShiftY, stride = p.Stride(c);
            int bits = c == 0 ? _sps.PcmLumaDepth : _sps.PcmChromaDepth, shift = p.Depth(c) - bits;
            int width = 1 << log2 >> shiftX, height = 1 << log2 >> shiftY;
            for (int j = 0; j < height; j++)
            {
                Span<ushort> row = p.Plane(c).AsSpan(((y >> shiftY) + j) * stride + (x >> shiftX), width);
                foreach (ref ushort s in row) s = (ushort)(reader.Bits(bits) << shift);
            }
        }
        reader.AlignToByte();
        _cabac = new CabacDecoder(_slice.Data, position + (int)(reader.Position >> 3), end);
    }

    /// <summary>Prediction modes of a coding unit (8.4.2 and 8.4.3).</summary>
    private void PredictionModes(int x, int y, int size)
    {
        HevcPicture p = _picture;
        int parts = _split ? 4 : 1, partSize = _split ? size >> 1 : size;
        Span<int> codes = stackalloc int[4];
        for (int i = 0; i < parts; i++) codes[i] = _cabac.Decode(ref _contexts[HevcTables.PrevIntraPred]);
        for (int i = 0; i < parts; i++)
        {
            int px = x + (i & 1) * partSize, py = y + (i >> 1) * partSize, at = (py >> 2) * p.Stride4 + (px >> 2);
            int a = (px & _ctbMask) != 0 || _hasLeft ? p.Modes[at - 1] : 1;
            int b = (py & _ctbMask) != 0 ? p.Modes[at - p.Stride4] : 1;
            (int c0, int c1, int c2) = Candidates(a, b);
            int mode;
            if (codes[i] != 0) mode = _cabac.Bypass() == 0 ? c0 : _cabac.Bypass() == 0 ? c1 : c2;
            else
            {
                mode = (int)_cabac.Bypass(5);
                if (c0 > c1) (c0, c1) = (c1, c0);
                if (c0 > c2) (c0, c2) = (c2, c0);
                if (c1 > c2) (c1, c2) = (c2, c1);
                if (mode >= c0) mode++;
                if (mode >= c1) mode++;
                if (mode >= c2) mode++;
            }
            _lumaModes[i] = (byte)mode;
            FillModes(px, py, partSize, mode);
        }
        if (p.Components == 1) return;
        int chromaParts = _sps.Chroma == ChromaFormat.Yuv444 ? parts : 1;
        for (int i = 0; i < chromaParts; i++)
        {
            int code = _cabac.Decode(ref _contexts[HevcTables.ChromaPredMode]) == 0 ? 4 : (int)_cabac.Bypass(2);
            _chromaDerived[i] = code == 4;
            _chromaModes[i] = (byte)ChromaMode(code, _lumaModes[i], _sps.Chroma == ChromaFormat.Yuv422);
        }
    }

    /// <summary>candModeList.</summary>
    internal static (int, int, int) Candidates(int a, int b)
    {
        if (a != b) return (a, b, a != 0 && b != 0 ? 0 : a != 1 && b != 1 ? 1 : 26);
        return a < 2 ? (0, 1, 26) : (a, 2 + (a + 29 & 31), 2 + (a - 1 & 31));
    }

    /// <summary>IntraPredModeC from intra_chroma_pred_mode.</summary>
    internal static int ChromaMode(int code, int luma, bool is422)
    {
        int mode = code switch { 0 => 0, 1 => 26, 2 => 10, 3 => 1, _ => luma };
        if (code != 4 && mode == luma) mode = 34;
        return is422 ? HevcTables.Chroma422Mode[mode] : mode;
    }

    /// <param name="cbfCb">Bit 0 for the parent's or this block's Cb, bit 1 for the second block of 4:2:2.</param>
    private void TransformTree(int x, int y, int baseX, int baseY, int log2, int depth, int index, int cbfCb, int cbfCr)
    {
        bool split;
        if (log2 <= _sps.MaxTbLog2 && log2 > _sps.MinTbLog2 && depth < _maxTransformDepth && !(_split && depth == 0))
            split = _cabac.Decode(ref _contexts[HevcTables.SplitTransform + 5 - log2]) != 0;
        else split = log2 > _sps.MaxTbLog2 || _split && depth == 0;
        ChromaFormat chroma = _sps.Chroma;
        if (log2 > 2 && chroma != ChromaFormat.Monochrome || chroma == ChromaFormat.Yuv444)
        {
            bool two = chroma == ChromaFormat.Yuv422 && (!split || log2 == 3);
            ref byte context = ref _contexts[HevcTables.CbfChroma + depth];
            if (depth == 0 || cbfCb != 0)
            {
                cbfCb = _cabac.Decode(ref context);
                if (two) cbfCb |= _cabac.Decode(ref context) << 1;
            }
            if (depth == 0 || cbfCr != 0)
            {
                cbfCr = _cabac.Decode(ref context);
                if (two) cbfCr |= _cabac.Decode(ref context) << 1;
            }
        }
        if (split)
        {
            int half = 1 << log2 - 1;
            for (int i = 0; i < 4; i++) TransformTree(x + (i & 1) * half, y + (i >> 1) * half, x, y, log2 - 1, depth + 1, i, cbfCb, cbfCr);
            return;
        }
        bool cbfLuma = _cabac.Decode(ref _contexts[HevcTables.CbfLuma + (depth == 0 ? 1 : 0)]) != 0;
        if (depth > 0) MarkEdges(x, y, 1 << log2);
        TransformUnit(x, y, baseX, baseY, log2, index, cbfLuma, cbfCb, cbfCr);
    }

    private void TransformUnit(int x, int y, int baseX, int baseY, int log2, int index, bool cbfLuma, int cbfCb, int cbfCr)
    {
        ChromaFormat chroma = _sps.Chroma;
        // Which prediction block of an NxN coding unit this is in.
        int part = _split ? (x - _cuX >> _cuLog2 - 1) + 2 * (y - _cuY >> _cuLog2 - 1) : 0;
        int chromaPart = chroma == ChromaFormat.Yuv444 ? part : 0;
        // The four 4x4 luma blocks of an 8x8 one share the chroma blocks, which come with the last of them.
        bool hasChroma = chroma == ChromaFormat.Yuv444 || chroma != ChromaFormat.Monochrome && (log2 > 2 || index == 3);
        bool cbfChroma = chroma != ChromaFormat.Monochrome && (cbfCb | cbfCr) != 0;
        if (cbfLuma || cbfChroma)
        {
            if (_pps.QpDeltaEnabled && !_qpDeltaCoded) ParseQpDelta();
            if (cbfChroma && !_bypass && _slice.ChromaQpOffsets && !_chromaQpOffsetCoded) ParseChromaQpOffset();
        }

        int mode = _lumaModes[part];
        Predict(0, x, y, log2, mode, x, y);
        if (cbfLuma)
        {
            ResidualCoding(log2, 0, ScanIndex(log2, 0, mode), mode);
            bool keep = _pps.CrossComponentPrediction && chroma == ChromaFormat.Yuv444;
            Residual(0, log2, mode, keep ? _lumaResidual : _residual);
            InverseTransform.Add(Target(0, x, y), _picture.Stride(0), keep ? _lumaResidual : _residual, 1 << log2, (1 << _sps.LumaDepth) - 1);
        }
        if (!hasChroma) return;

        int log2C = chroma == ChromaFormat.Yuv444 ? log2 : Math.Max(log2 - 1, 2);
        if (chroma != ChromaFormat.Yuv444 && log2 == 2) (x, y) = (baseX, baseY);
        mode = _chromaModes[chromaPart];
        bool cross = _pps.CrossComponentPrediction && chroma == ChromaFormat.Yuv444 && cbfLuma && _chromaDerived[chromaPart];
        for (int c = 1; c < 3; c++)
        {
            int cbf = c == 1 ? cbfCb : cbfCr, scale = 0;
            if (cross)
            {
                int magnitude = 0;
                while (magnitude < 4 && _cabac.Decode(ref _contexts[HevcTables.ResScaleAbs + 4 * (c - 1) + magnitude]) != 0) magnitude++;
                if (magnitude > 0) scale = (1 << magnitude - 1) * (1 - 2 * _cabac.Decode(ref _contexts[HevcTables.ResScaleSign + c - 1]));
            }
            for (int i = 0; i < (chroma == ChromaFormat.Yuv422 ? 2 : 1); i++)
            {
                int cx = x >> _picture.ShiftX, cy = (y >> _picture.ShiftY) + (i << log2C);
                Predict(c, cx, cy, log2C, mode, x, y + (i << log2C + _picture.ShiftY));
                bool coded = (cbf >> i & 1) != 0;
                if (coded)
                {
                    ResidualCoding(log2C, c, ScanIndex(log2C, c, mode), mode);
                    Residual(c, log2C, mode, _residual);
                }
                else if (scale != 0) _residual.AsSpan(0, 1 << 2 * log2C).Clear();
                else continue;
                if (scale != 0) CrossComponent(_residual.AsSpan(0, 1 << 2 * log2C), scale);
                InverseTransform.Add(Target(c, cx, cy), _picture.Stride(c), _residual, 1 << log2C, (1 << _sps.ChromaDepth) - 1);
            }
        }
    }

    private Span<ushort> Target(int c, int x, int y) => _picture.Plane(c).AsSpan(y * _picture.Stride(c) + x);

    private int ScanIndex(int log2, int c, int mode)
    {
        if (log2 != 2 && !(log2 == 3 && (c == 0 || _sps.Chroma == ChromaFormat.Yuv444))) return 0;
        return mode is >= 6 and <= 14 ? 2 : mode is >= 22 and <= 30 ? 1 : 0;
    }

    private void ParseQpDelta()
    {
        _qpDeltaCoded = true;
        int value = 0;
        while (value < 5 && _cabac.Decode(ref _contexts[HevcTables.QpDelta + (value == 0 ? 0 : 1)]) != 0) value++;
        if (value == 5)
        {
            int k = 0;
            while (_cabac.Bypass() != 0)
            {
                value += 1 << k;
                if (++k > 6) throw CoderSupport.Corrupt("quantisation parameter");
            }
            if (k > 0) value += (int)_cabac.Bypass(k);
        }
        if (value == 0) return;
        _qpDelta = _cabac.Bypass() != 0 ? -value : value;
        int half = 3 * (_sps.LumaDepth - 8);
        if (_qpDelta < -26 - half || _qpDelta > 25 + half) throw CoderSupport.Corrupt("quantisation parameter");
        SetQp();
    }

    private void ParseChromaQpOffset()
    {
        _chromaQpOffsetCoded = true;
        if (_cabac.Decode(ref _contexts[HevcTables.ChromaQpOffsetFlag]) == 0)
        {
            _cbQpOffset = _crQpOffset = 0;
            return;
        }
        int index = 0;
        while (index < _pps.CbQpOffsets.Length - 1 && _cabac.Decode(ref _contexts[HevcTables.ChromaQpOffsetIndex]) != 0) index++;
        (_cbQpOffset, _crQpOffset) = (_pps.CbQpOffsets[index], _pps.CrQpOffsets[index]);
    }

    /// <summary>Qp'Cb or Qp'Cr (8-285 to 8-290).</summary>
    private int ChromaQp(int c)
    {
        int bits = 6 * (_sps.ChromaDepth - 8);
        int offset = c == 1 ? _pps.CbQpOffset + _slice.CbQpOffset + _cbQpOffset : _pps.CrQpOffset + _slice.CrQpOffset + _crQpOffset;
        return HevcTables.ChromaQp(Math.Clamp(_qp + offset, -bits, 57), _sps.Chroma == ChromaFormat.Yuv420) + bits;
    }

    private void CrossComponent(Span<short> residual, int scale)
    {
        int up = _sps.ChromaDepth, down = _sps.LumaDepth;
        ReadOnlySpan<short> luma = _lumaResidual.AsSpan(0, residual.Length);
        for (int i = 0; i < residual.Length; i++)
            residual[i] = (short)Math.Clamp(residual[i] + (scale * (luma[i] << up >> down) >> 3), short.MinValue, short.MaxValue);
    }

    /// <summary>Whether the block at a luma position is decoded and may be predicted from (6.4.1).</summary>
    /// <param name="currentX">Current block. Neighbours differ from it by less than a CTB.</param>
    private bool AvailableAt(int x, int y, int currentX, int currentY)
    {
        if (x < 0 || y < 0 || x >= _sps.Width || y >= _sps.Height) return false;
        int dx = x - _ctbX, dy = y - _ctbY, size = _ctbMask + 1;
        if (dy < 0) return dx < 0 ? _hasAboveLeft : dx < size ? _hasAbove : _hasAboveRight;
        if (dx < 0) return dy < size && _hasLeft;
        if (dx >= size || dy >= size) return false;
        byte[] order = HevcTables.ZOrder;
        return order[(dy >> 2) * 16 + (dx >> 2)] <= order[(currentY - _ctbY >> 2) * 16 + (currentX - _ctbX >> 2)];
    }

    /// <summary>General intra sample prediction (8.4.4.2.1) into the picture.</summary>
    /// <param name="x">Position in the component.</param>
    /// <param name="lumaX">The same in luma samples.</param>
    private void Predict(int c, int x, int y, int log2, int mode, int lumaX, int lumaY)
    {
        HevcPicture p = _picture;
        int size = 1 << log2, stride = p.Stride(c), shiftX = c == 0 ? 0 : p.ShiftX, shiftY = c == 0 ? 0 : p.ShiftY;
        ushort[] plane = p.Plane(c);
        int at = y * stride + x;
        Span<ushort> above = _above, left = _left;
        bool hasLeft = AvailableAt(lumaX - 1, lumaY, lumaX, lumaY), hasAbove = AvailableAt(lumaX, lumaY - 1, lumaX, lumaY);
        bool hasCorner = AvailableAt(lumaX - 1, lumaY - 1, lumaX, lumaY);
        // Where a slice begins, the block above can be missing and the one to its right be there.
        int right = AvailableAt(lumaX + (size << shiftX), lumaY - 1, lumaX, lumaY) ? Math.Min(size, p.PlaneWidth(c) - x - size) : 0;
        int below = hasLeft && AvailableAt(lumaX - 1, lumaY + (size << shiftY), lumaX, lumaY) ? Math.Min(size, p.PlaneHeight(c) - y - size) : 0;

        // Samples that are there, then the substitution process (8.4.4.2.2): from the lower left end up and then right.
        int leftCount = hasLeft ? size + below : 0;
        for (int i = 0, k = at - 1; i < leftCount; i++, k += stride) left[1 + i] = plane[k];
        if (hasAbove) plane.AsSpan(at - stride, size).CopyTo(above[1..]);
        if (right > 0) plane.AsSpan(at - stride + size, right).CopyTo(above[(1 + size)..]);
        int corner;
        if (hasCorner) corner = plane[at - stride - 1];
        else if (hasLeft) corner = left[1];
        else if (hasAbove) corner = above[1];
        else if (right > 0) corner = above[1 + size];
        else corner = 1 << p.Depth(c) - 1;
        above[0] = left[0] = (ushort)corner;
        if (leftCount < 2 * size) left.Slice(1 + leftCount, 2 * size - leftCount).Fill(left[leftCount]);
        if (!hasAbove) above.Slice(1, size).Fill((ushort)corner);
        if (right < size) above.Slice(1 + size + right, size - right).Fill(above[size + right]);

        bool full = c == 0 || _sps.Chroma == ChromaFormat.Yuv444;
        if (full && !_sps.SmoothingDisabled && size > 4 && mode != 1)
        {
            int distance = Math.Min(Math.Abs(mode - 26), Math.Abs(mode - 10));
            if (distance > (log2 == 3 ? 7 : log2 == 4 ? 1 : 0))
                IntraPrediction.Smooth(above, left, size, _sps.StrongIntraSmoothing && c == 0, _sps.LumaDepth);
        }
        IntraPrediction.Predict(plane.AsSpan(at), stride, above, left, log2, mode, c == 0 && size < 32, !(_sps.ImplicitRdpcm && _bypass), p.Depth(c));
    }

    /// <summary>
    /// Turns the coefficients that were just parsed into residual samples (8.6.2 to 8.6.5), and clears them for the next
    /// block.
    /// </summary>
    private void Residual(int c, int log2, int mode, Span<short> residual)
    {
        int size = 1 << log2, depth = _picture.Depth(c), count = size * size;
        Span<short> coefficients = _coefficients.AsSpan(0, count);
        residual = residual[..count];
        if (_bypass || _transformSkip)
        {
            if (_sps.TransformSkipRotation && size == 4) coefficients.Reverse();
            if (_bypass) coefficients.CopyTo(residual);
            else
            {
                int up = 5 + log2, down = 20 - depth, round = 1 << down - 1;
                for (int i = 0; i < count; i++)
                    residual[i] = (short)Math.Clamp((coefficients[i] << up) + round >> down, short.MinValue, short.MaxValue);
            }
            if (_sps.ImplicitRdpcm && mode is 10 or 26) Accumulate(residual, size, mode == 26);
            coefficients.Clear();
            return;
        }
        InverseTransform.Run(coefficients, log2, _lastX, _lastY, c == 0 && size == 4, depth, residual);
        coefficients[..((_lastY + 1) * size)].Clear();
    }

    /// <summary>8.6.5.</summary>
    private static void Accumulate(Span<short> residual, int size, bool vertical)
    {
        for (int i = vertical ? size : 1; i < residual.Length; i++)
            if (vertical || (i & size - 1) != 0) residual[i] += residual[vertical ? i - size : i - 1];
    }

    /// <summary>
    /// residual_coding( ) (7.3.8.11) with the scaling process (8.6.3). Leaves the scaled coefficients in raster order in
    /// _coefficients, which is all zero before.
    /// </summary>
    private void ResidualCoding(int log2, int c, int scan, int mode)
    {
        CabacDecoder cabac = _cabac;
        Span<byte> contexts = _contexts;
        int size = 1 << log2;
        _transformSkip = _pps.TransformSkip && !_bypass && log2 <= _pps.MaxTransformSkipLog2
            && cabac.Decode(ref contexts[HevcTables.TransformSkip + (c == 0 ? 0 : 1)]) != 0;
        bool noTransform = _transformSkip || _bypass;

        // Position of the last coefficient.
        int prefixOffset = c == 0 ? 3 * (log2 - 2) + (log2 - 1 >> 2) : 15, prefixShift = c == 0 ? log2 + 1 >> 2 : log2 - 2, maxPrefix = 2 * log2 - 1;
        int lastX = 0, lastY = 0;
        while (lastX < maxPrefix && cabac.Decode(ref contexts[HevcTables.LastX + prefixOffset + (lastX >> prefixShift)]) != 0) lastX++;
        while (lastY < maxPrefix && cabac.Decode(ref contexts[HevcTables.LastY + prefixOffset + (lastY >> prefixShift)]) != 0) lastY++;
        if (lastX > 3) lastX = (1 << (lastX >> 1) - 1) * (2 + (lastX & 1)) + (int)cabac.Bypass((lastX >> 1) - 1);
        if (lastY > 3) lastY = (1 << (lastY >> 1) - 1) * (2 + (lastY & 1)) + (int)cabac.Bypass((lastY >> 1) - 1);
        if (scan == 2) (lastX, lastY) = (lastY, lastX);

        ReadOnlySpan<byte> blockScan = HevcTables.Scan(log2 - 2, scan), scanOrder = HevcTables.Scan(2, scan);
        int subBlock = blockScan.IndexOf((byte)((lastY >> 2 << log2 - 2) + (lastX >> 2)));
        int position = scanOrder.IndexOf((byte)((lastY & 3) * 4 + (lastX & 3)));

        // Scaling: factor << shift, rounded and shifted back.
        int qp = c == 0 ? _qp + 6 * (_sps.LumaDepth - 8) : ChromaQp(c);
        ReadOnlySpan<byte> matrix = _scaling is null || _transformSkip && size > 4 ? default : _scaling.Factors(log2, c);
        long factor = (long)HevcTables.LevelScale[qp % 6] << qp / 6;
        if (matrix.IsEmpty) factor *= 16;
        int downShift = _picture.Depth(c) + log2 - 5;
        long round = 1L << downShift - 1;

        Span<short> coefficients = _coefficients.AsSpan(0, size * size);
        Span<byte> coded = _codedSubBlocks;
        coded.Clear();
        Span<byte> significant = stackalloc byte[16];
        Span<int> levels = stackalloc int[16];
        ReadOnlySpan<byte> contextMap = HevcTables.SigContext.AsSpan(scan * 80, 80);
        int sigBase = HevcTables.SigCoeff + (c == 0 ? 0 : 27), blockMask = (1 << log2 - 2) - 1;
        bool singleContext = _sps.TransformSkipContext && noTransform;
        bool hideSigns = _pps.SignDataHiding && !_bypass && !(_sps.ImplicitRdpcm && _transformSkip && mode is 10 or 26);
        int statistic = (c == 0 ? 2 : 0) + (noTransform ? 1 : 0);
        int greater1Base = HevcTables.Greater1 + (c == 0 ? 0 : 16), greater1State = 1;
        int maxX = 0, maxY = 0;
        bool first = true;

        for (int i = subBlock; i >= 0; i--)
        {
            int block = blockScan[i], blockX = block & blockMask, blockY = block >> log2 - 2, codedAt = blockY * 9 + blockX;
            int right = coded[codedAt + 1], below = coded[codedAt + 9];
            bool isCoded = true, inferDc = false;
            if (i < subBlock && i > 0)
            {
                isCoded = cabac.Decode(ref contexts[HevcTables.CodedSubBlock + (c == 0 ? 0 : 2) + (right | below)]) != 0;
                inferDc = true;
            }
            if (!isCoded) continue;
            coded[codedAt] = 1;

            // Which coefficients are not zero, by scan position from the last down.
            int count = 0, n = 15;
            if (i == subBlock)
            {
                significant[count++] = (byte)position;
                n = position - 1;
            }
            if (singleContext)
            {
                ref byte context = ref contexts[HevcTables.SigCoeff + (c == 0 ? 42 : 43)];
                for (; n > 0; n--)
                    if (cabac.Decode(ref context) != 0) significant[count++] = (byte)n;
                if (n == 0 && (inferDc && count == 0 || cabac.Decode(ref context) != 0)) significant[count++] = 0;
            }
            else
            {
                int offset = sigBase;
                ReadOnlySpan<byte> map;
                if (log2 == 2) map = contextMap[64..];
                else
                {
                    map = contextMap.Slice((right + 2 * below) * 16, 16);
                    if (c == 0) offset += (i > 0 ? 3 : 0) + (log2 == 3 ? scan == 0 ? 9 : 15 : 21);
                    else offset += log2 == 3 ? 9 : 12;
                }
                for (; n > 0; n--)
                    if (cabac.Decode(ref contexts[offset + map[n]]) != 0) significant[count++] = (byte)n;
                if (n == 0)
                {
                    // The first coefficient of the whole block has a context of its own.
                    if (inferDc && count == 0) significant[count++] = 0;
                    else if (cabac.Decode(ref contexts[i == 0 ? sigBase : offset + map[0]]) != 0) significant[count++] = 0;
                }
            }
            if (count == 0) continue;

            // Levels: flags for more than 1 and more than 2, signs, the rest.
            int set = i == 0 || c > 0 ? 0 : 2;
            if (!first && greater1State == 0) set++;
            first = false;
            greater1State = 1;
            int flagged = Math.Min(count, 8), firstGreater = -1;
            bool escape = count > 8;
            for (int k = 0; k < flagged; k++)
            {
                int flag = cabac.Decode(ref contexts[greater1Base + set * 4 + greater1State]);
                levels[k] = 1 + flag;
                if (flag != 0)
                {
                    greater1State = 0;
                    if (firstGreater < 0) firstGreater = k;
                    else escape = true;
                }
                else if (greater1State is > 0 and < 3) greater1State++;
            }
            for (int k = flagged; k < count; k++) levels[k] = 1;
            if (firstGreater >= 0 && cabac.Decode(ref contexts[HevcTables.Greater2 + (c == 0 ? 0 : 4) + set]) != 0)
            {
                levels[firstGreater]++;
                escape = true;
            }
            bool hidden = hideSigns && significant[0] - significant[count - 1] > 3;
            if (escape && _sps.BypassAlignment) cabac.AlignBypass();
            int signCount = hidden ? count - 1 : count;
            uint signs = cabac.Bypass(signCount) << 32 - signCount;

            int rice = _sps.PersistentRice ? _riceStatistics[statistic] / 4 : 0, sum = 0;
            bool firstRemaining = true;
            for (int k = 0; k < count; k++)
            {
                int level = levels[k];
                if (level == (k >= 8 ? 1 : k == firstGreater ? 3 : 2))
                {
                    int remaining = cabac.Remaining(rice);
                    level += remaining;
                    if (level > 3 * (1 << rice)) rice = Math.Min(rice + 1, _sps.PersistentRice ? 24 : 4);
                    if (firstRemaining && _sps.PersistentRice)
                    {
                        ref int s = ref _riceStatistics[statistic];
                        if (remaining >= 3 << s / 4 && s < 96) s++;
                        else if (2 * remaining < 1 << s / 4 && s > 0) s--;
                    }
                    firstRemaining = false;
                }
                sum += level;
                if ((int)signs < 0) level = -level;
                signs <<= 1;
                if (hidden && k == count - 1 && (sum & 1) != 0) level = -level;

                int at = scanOrder[significant[k]], x = (blockX << 2) + (at & 3), y = (blockY << 2) + (at >> 2);
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                int raster = (y << log2) + x;
                if (!_bypass)
                {
                    long scaled = matrix.IsEmpty ? level * factor : level * factor * matrix[raster];
                    level = (int)Math.Clamp(scaled + round >> downShift, short.MinValue, short.MaxValue);
                }
                coefficients[raster] = (short)level;
            }
        }
        (_lastX, _lastY) = (maxX, maxY);
        _cabac = cabac;
    }
}
