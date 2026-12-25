// Sequence and frame headers of AV1, after dav1d's obu.c (BSD 2-Clause), see licenses/dav1d.txt.

namespace MagickSharp.Coders.Av1;

/// <summary>The sequence header: what holds for the whole stream.</summary>
internal sealed class Av1SequenceHeader
{
    /// <summary>Value of a coding tool switch that every frame header chooses anew.</summary>
    internal const int Adaptive = 2;

    public int Profile, MajorLevel, MinorLevel, Tier;
    public bool StillPicture, ReducedStillPicture;
    public bool DecoderModel, EqualPictureInterval, FrameIds, OrderHint;
    public int BufferRemovalDelayBits, PresentationDelayBits, OperatingPoints = 1, FrameIdBits, OrderHintBits;
    public int[] OperatingPointIdc = [0];
    public bool[] OperatingPointModel = [false];
    public int WidthBits, HeightBits, MaxWidth, MaxHeight;
    public bool Superblock128, FilterIntra, IntraEdgeFilter, SuperResolution, Cdef, Restoration;
    public int ScreenContentTools = Adaptive, ForceIntegerMv = Adaptive;
    public int BitDepth = 8;
    public bool Monochrome, FullRange, SeparateUvDeltaQ, FilmGrain;
    public bool ColorDescription;
    public int Primaries = 2, Transfer = 2, Matrix = 2, ChromaPosition;
    public int SubsamplingX = 1, SubsamplingY = 1;

    public int BlockLog2 => Superblock128 ? 7 : 6;

    public static Av1SequenceHeader Parse(ReadOnlySpan<byte> data)
    {
        var r = new Av1BitReader(data);
        var h = new Av1SequenceHeader { Profile = r.Bits(3) };
        if (h.Profile > 2) throw Bad("profile");
        h.StillPicture = r.Flag();
        h.ReducedStillPicture = r.Flag();
        if (h.ReducedStillPicture)
        {
            if (!h.StillPicture) throw Bad("still picture flags");
            h.MajorLevel = r.Bits(3);
            h.MinorLevel = r.Bits(2);
        }
        else
        {
            int delayBits = 0;
            if (r.Flag()) // timing info
            {
                r.Unsigned(32);
                r.Unsigned(32);
                h.EqualPictureInterval = r.Flag();
                if (h.EqualPictureInterval) r.VariableLength();
                h.DecoderModel = r.Flag();
                if (h.DecoderModel)
                {
                    delayBits = r.Bits(5) + 1;
                    r.Unsigned(32);
                    h.BufferRemovalDelayBits = r.Bits(5) + 1;
                    h.PresentationDelayBits = r.Bits(5) + 1;
                }
            }
            bool displayModel = r.Flag();
            h.OperatingPoints = r.Bits(5) + 1;
            h.OperatingPointIdc = new int[h.OperatingPoints];
            h.OperatingPointModel = new bool[h.OperatingPoints];
            for (int i = 0; i < h.OperatingPoints; i++)
            {
                int idc = h.OperatingPointIdc[i] = r.Bits(12);
                if (idc != 0 && ((idc & 0xFF) == 0 || (idc & 0xF00) == 0)) throw Bad("operating point");
                int major = r.Bits(3), minor = r.Bits(2);
                int tier = major > 1 ? r.Bit() : 0;
                if (i == 0) (h.MajorLevel, h.MinorLevel, h.Tier) = (major, minor, tier);
                if (h.DecoderModel && (h.OperatingPointModel[i] = r.Flag()))
                {
                    r.Unsigned(delayBits);
                    r.Unsigned(delayBits);
                    r.Bit();
                }
                if (displayModel && r.Flag()) r.Bits(4);
            }
        }

        h.WidthBits = r.Bits(4) + 1;
        h.HeightBits = r.Bits(4) + 1;
        h.MaxWidth = r.Bits(h.WidthBits) + 1;
        h.MaxHeight = r.Bits(h.HeightBits) + 1;
        if (!h.ReducedStillPicture)
        {
            h.FrameIds = r.Flag();
            if (h.FrameIds)
            {
                int delta = r.Bits(4) + 2;
                h.FrameIdBits = r.Bits(3) + delta + 1;
                if (h.FrameIdBits > 16) throw Bad("frame number length");
            }
        }
        h.Superblock128 = r.Flag();
        h.FilterIntra = r.Flag();
        h.IntraEdgeFilter = r.Flag();
        if (!h.ReducedStillPicture)
        {
            r.Bits(4); // inter-intra, masked compound, warped motion, dual filter
            h.OrderHint = r.Flag();
            if (h.OrderHint) r.Bits(2); // jnt_comp, ref_frame_mvs
            h.ScreenContentTools = r.Flag() ? Adaptive : r.Bit();
            h.ForceIntegerMv = h.ScreenContentTools == 0 || r.Flag() ? Adaptive : r.Bit();
            if (h.OrderHint) h.OrderHintBits = r.Bits(3) + 1;
        }
        h.SuperResolution = r.Flag();
        h.Cdef = r.Flag();
        h.Restoration = r.Flag();

        if (r.Flag()) h.BitDepth = 10;
        if (h.Profile == 2 && h.BitDepth == 10 && r.Flag()) h.BitDepth = 12;
        h.Monochrome = h.Profile != 1 && r.Flag();
        h.ColorDescription = r.Flag();
        if (h.ColorDescription)
        {
            h.Primaries = r.Bits(8);
            h.Transfer = r.Bits(8);
            h.Matrix = r.Bits(8);
        }
        if (h.Monochrome)
        {
            h.FullRange = r.Flag();
        }
        else if (h is { Primaries: 1, Transfer: 13, Matrix: 0 })
        {
            h.SubsamplingX = h.SubsamplingY = 0;
            h.FullRange = true;
            if (h.Profile != 1 && !(h.Profile == 2 && h.BitDepth == 12)) throw Bad("profile for RGB data");
        }
        else
        {
            h.FullRange = r.Flag();
            if (h.Profile == 1)
            {
                h.SubsamplingX = h.SubsamplingY = 0;
            }
            else if (h.Profile == 2)
            {
                h.SubsamplingX = h.BitDepth == 12 ? r.Bit() : 1;
                h.SubsamplingY = h.BitDepth == 12 && h.SubsamplingX == 1 ? r.Bit() : 0;
            }
            if ((h.SubsamplingX & h.SubsamplingY) == 1) h.ChromaPosition = r.Bits(2);
        }
        if (!h.Monochrome) h.SeparateUvDeltaQ = r.Flag();
        h.FilmGrain = r.Flag();
        return h;
    }

    internal static MagickException Bad(string what) => new($"AV1: unsupported or corrupt {what}");
}

/// <summary>Parameters of the synthetic film grain.</summary>
internal sealed class Av1FilmGrainParameters
{
    public int Seed, LumaPoints;
    public readonly byte[] Luma = new byte[14 * 2];
    public bool ChromaFromLuma, Overlap, ClipToRestricted;
    public readonly int[] ChromaPoints = new int[2];
    public readonly byte[][] Chroma = [new byte[10 * 2], new byte[10 * 2]];
    public int ScalingShift, ArLag, ArShift, GrainScaleShift;
    public readonly sbyte[] ArLuma = new sbyte[24];
    public readonly sbyte[][] ArChroma = [new sbyte[25], new sbyte[25]];
    public readonly int[] ChromaMultiplier = new int[2], ChromaLumaMultiplier = new int[2], ChromaOffset = new int[2];

    public bool HasEffect => LumaPoints != 0 || ChromaPoints[0] != 0 || ChromaPoints[1] != 0 || ChromaFromLuma;
}

/// <summary>Header of a key frame or intra-only frame.</summary>
internal sealed class Av1FrameHeader
{
    internal const int MaxTiles = 64, Segments = 8;

    public bool ShowExisting;
    public int ExistingIndex;
    public bool KeyFrame = true, Show = true, Showable, ErrorResilient = true, DisableCdfUpdate, ScreenContentTools, IntraBlockCopy;
    public int RefreshFlags = 0xFF;

    /// <summary>Coded width, before super-resolution.</summary>
    public int Width;
    /// <summary>Width after super-resolution.</summary>
    public int UpscaledWidth;
    public int Height;
    /// <summary>Eight times the horizontal scale of super-resolution, 8 when it is off.</summary>
    public int ScaleDenominator = 8;
    public bool SuperResolution => ScaleDenominator != 8;
    public int RenderWidth, RenderHeight;

    public bool UniformTiles = true;
    public int TileColumns = 1, TileRows = 1, TileColumnsLog2, TileRowsLog2, TileSizeBytes;
    public readonly int[] TileColumnStart = new int[MaxTiles + 1], TileRowStart = new int[MaxTiles + 1];

    public int BaseQ, YDcDelta, UDcDelta, UAcDelta, VDcDelta, VAcDelta;
    public bool QuantizerMatrix;
    public int MatrixY = 15, MatrixU = 15, MatrixV = 15;

    public bool Segmentation, SegmentIdPreSkip;
    public int LastActiveSegment;
    public readonly int[] SegmentDeltaQ = new int[Segments];
    /// <summary>[segment * 4 + (luma vertical, luma horizontal, U, V)].</summary>
    public readonly int[] SegmentDeltaLf = new int[Segments * 4];
    public readonly bool[] SegmentSkip = new bool[Segments], SegmentGlobalMv = new bool[Segments];
    public readonly int[] SegmentRef = new int[Segments];
    public readonly int[] SegmentQ = new int[Segments];
    public readonly bool[] SegmentLossless = new bool[Segments];
    public bool AllLossless;

    public bool DeltaQ, DeltaLf, DeltaLfMulti;
    public int DeltaQShift, DeltaLfShift;

    /// <summary>Loop filter levels: luma vertical edges, luma horizontal edges, U, V.</summary>
    public readonly int[] FilterLevel = new int[4];
    public int FilterSharpness;
    public bool RefDeltas;
    /// <summary>Level change of blocks predicted from the current frame, all there are in an intra frame.</summary>
    public int IntraRefDelta = 1;

    public int CdefDamping = 3, CdefBits;
    public readonly int[] CdefLuma = new int[8], CdefChroma = new int[8];

    /// <summary>0 none, 1 switchable, 2 Wiener, 3 self-guided (the coded values).</summary>
    public readonly int[] RestorationType = new int[3];
    public readonly int[] RestorationUnitLog2 = new int[2];

    public bool SwitchableTransform, ReducedTransformSet;
    public Av1FilmGrainParameters? FilmGrain;

    public static Av1FrameHeader Parse(ref Av1BitReader r, Av1SequenceHeader s, int temporal, int spatial)
    {
        var h = new Av1FrameHeader();
        h.ShowExisting = !s.ReducedStillPicture && r.Flag();
        if (h.ShowExisting)
        {
            h.ExistingIndex = r.Bits(3);
            return h;
        }
        bool intraOnly = false;
        if (!s.ReducedStillPicture)
        {
            int type = r.Bits(2);
            if ((type & 1) != 0) throw new MagickException("AV1: predicted frames are not supported in still images");
            h.KeyFrame = type == 0;
            intraOnly = !h.KeyFrame;
            h.Show = r.Flag();
            if (h.Show)
            {
                if (s.DecoderModel && !s.EqualPictureInterval) r.Unsigned(s.PresentationDelayBits);
                h.Showable = intraOnly;
            }
            else h.Showable = r.Flag();
            h.ErrorResilient = h.KeyFrame && h.Show || r.Flag();
        }
        h.DisableCdfUpdate = r.Flag();
        h.ScreenContentTools = s.ScreenContentTools == Av1SequenceHeader.Adaptive ? r.Flag() : s.ScreenContentTools != 0;
        if (h.ScreenContentTools && s.ForceIntegerMv == Av1SequenceHeader.Adaptive) r.Bit();
        if (s.FrameIds) r.Unsigned(s.FrameIdBits);
        bool sizeOverride = !s.ReducedStillPicture && r.Flag();
        if (s.OrderHint) r.Unsigned(s.OrderHintBits);
        if (s.DecoderModel && r.Flag())
            for (int i = 0; i < s.OperatingPoints; i++)
            {
                int idc = s.OperatingPointIdc[i];
                if (s.OperatingPointModel[i] && (idc == 0 || (idc >> temporal & idc >> (spatial + 8) & 1) != 0))
                    r.Unsigned(s.BufferRemovalDelayBits);
            }
        if (!(h.KeyFrame && h.Show)) h.RefreshFlags = r.Bits(8);
        if (h.RefreshFlags != 0xFF && h.ErrorResilient && s.OrderHint)
            for (int i = 0; i < 8; i++) r.Unsigned(s.OrderHintBits);
        h.ParseSize(ref r, s, sizeOverride);
        h.IntraBlockCopy = h.ScreenContentTools && !h.SuperResolution && r.Flag();
        if (!s.ReducedStillPicture && !h.DisableCdfUpdate) r.Bit(); // whether later frames inherit the distributions
        h.ParseTiles(ref r, s);
        h.ParseQuantizer(ref r, s);
        h.ParseSegmentation(ref r);
        h.DeltaQ = h.BaseQ != 0 && r.Flag();
        if (h.DeltaQ)
        {
            h.DeltaQShift = r.Bits(2);
            h.DeltaLf = !h.IntraBlockCopy && r.Flag();
            if (h.DeltaLf)
            {
                h.DeltaLfShift = r.Bits(2);
                h.DeltaLfMulti = r.Flag();
            }
        }
        h.DeriveLossless();
        if (!h.AllLossless && !h.IntraBlockCopy) h.ParseLoopFilter(ref r, s);
        if (!h.AllLossless && !h.IntraBlockCopy && s.Cdef)
        {
            h.CdefDamping = r.Bits(2) + 3;
            h.CdefBits = r.Bits(2);
            for (int i = 0; i < 1 << h.CdefBits; i++)
            {
                h.CdefLuma[i] = r.Bits(6);
                if (!s.Monochrome) h.CdefChroma[i] = r.Bits(6);
            }
        }
        if ((!h.AllLossless || h.SuperResolution) && s.Restoration && !h.IntraBlockCopy) h.ParseRestoration(ref r, s);
        h.SwitchableTransform = !h.AllLossless && r.Flag();
        h.ReducedTransformSet = r.Flag();
        if (s.FilmGrain && (h.Show || h.Showable) && r.Flag()) h.FilmGrain = ParseFilmGrain(ref r, s);
        return h;
    }

    private void ParseSize(ref Av1BitReader r, Av1SequenceHeader s, bool sizeOverride)
    {
        UpscaledWidth = sizeOverride ? r.Bits(s.WidthBits) + 1 : s.MaxWidth;
        Height = sizeOverride ? r.Bits(s.HeightBits) + 1 : s.MaxHeight;
        if (s.SuperResolution && r.Flag()) ScaleDenominator = 9 + r.Bits(3);
        SetScaledWidth();
        bool render = r.Flag();
        RenderWidth = render ? r.Bits(16) + 1 : UpscaledWidth;
        RenderHeight = render ? r.Bits(16) + 1 : Height;
    }

    internal void SetScaledWidth() => Width = !SuperResolution ? UpscaledWidth
        : Math.Max((UpscaledWidth * 8 + (ScaleDenominator >> 1)) / ScaleDenominator, Math.Min(16, UpscaledWidth));

    private static int TileLog2(int size, int target)
    {
        int k = 0;
        while (size << k < target) k++;
        return k;
    }

    private void ParseTiles(ref Av1BitReader r, Av1SequenceHeader s)
    {
        int log2 = s.BlockLog2, mask = (1 << log2) - 1;
        int w = (Width + mask) >> log2, h = (Height + mask) >> log2;
        int maxWidth = 4096 >> log2, maxArea = 4096 * 2304 >> (2 * log2);
        int minColumns = TileLog2(maxWidth, w);
        int maxColumns = TileLog2(1, Math.Min(w, MaxTiles)), maxRows = TileLog2(1, Math.Min(h, MaxTiles));
        int minTiles = Math.Max(TileLog2(maxArea, w * h), minColumns);
        UniformTiles = r.Flag();
        if (UniformTiles)
        {
            TileColumnsLog2 = minColumns;
            while (TileColumnsLog2 < maxColumns && r.Flag()) TileColumnsLog2++;
            TileRowsLog2 = Math.Max(minTiles - TileColumnsLog2, 0);
            while (TileRowsLog2 < maxRows && r.Flag()) TileRowsLog2++;
            SetUniformTiles(w, h);
        }
        else
        {
            TileColumns = 0;
            int widest = 0;
            for (int x = 0; x < w && TileColumns < MaxTiles; TileColumns++)
            {
                int most = Math.Min(w - x, maxWidth);
                int size = most > 1 ? 1 + r.Uniform(most) : 1;
                TileColumnStart[TileColumns] = x;
                x += size;
                widest = Math.Max(widest, size);
            }
            TileColumnsLog2 = TileLog2(1, TileColumns);
            int area = w * h;
            if (minTiles != 0) area >>= minTiles + 1;
            int highest = Math.Max(area / widest, 1);
            TileRows = 0;
            for (int y = 0; y < h && TileRows < MaxTiles; TileRows++)
            {
                int most = Math.Min(h - y, highest);
                TileRowStart[TileRows] = y;
                y += most > 1 ? 1 + r.Uniform(most) : 1;
            }
            TileRowsLog2 = TileLog2(1, TileRows);
            TileColumnStart[TileColumns] = w;
            TileRowStart[TileRows] = h;
        }
        if (TileColumnsLog2 + TileRowsLog2 == 0) return;
        int update = r.Bits(TileColumnsLog2 + TileRowsLog2);
        if (update >= TileColumns * TileRows) throw Av1SequenceHeader.Bad("tile number");
        TileSizeBytes = r.Bits(2) + 1;
    }

    /// <summary>Fills the tile starts from the logarithms; the sizes are those of the frame in superblocks.</summary>
    internal void SetUniformTiles(int w, int h)
    {
        int tileW = 1 + ((w - 1) >> TileColumnsLog2), tileH = 1 + ((h - 1) >> TileRowsLog2);
        TileColumns = TileRows = 0;
        for (int x = 0; x < w; x += tileW) TileColumnStart[TileColumns++] = x;
        for (int y = 0; y < h; y += tileH) TileRowStart[TileRows++] = y;
        TileColumnStart[TileColumns] = w;
        TileRowStart[TileRows] = h;
    }

    private void ParseQuantizer(ref Av1BitReader r, Av1SequenceHeader s)
    {
        BaseQ = r.Bits(8);
        YDcDelta = r.Delta(7);
        if (!s.Monochrome)
        {
            bool different = s.SeparateUvDeltaQ && r.Flag();
            VDcDelta = UDcDelta = r.Delta(7);
            VAcDelta = UAcDelta = r.Delta(7);
            if (different)
            {
                VDcDelta = r.Delta(7);
                VAcDelta = r.Delta(7);
            }
        }
        QuantizerMatrix = r.Flag();
        if (!QuantizerMatrix) return;
        MatrixY = r.Bits(4);
        MatrixU = r.Bits(4);
        MatrixV = s.SeparateUvDeltaQ ? r.Bits(4) : MatrixU;
    }

    private void ParseSegmentation(ref Av1BitReader r)
    {
        SegmentRef.AsSpan().Fill(-1);
        Segmentation = r.Flag();
        if (!Segmentation) return;
        LastActiveSegment = -1;
        for (int i = 0; i < Segments; i++)
        {
            bool active = false;
            if (r.Flag())
            {
                SegmentDeltaQ[i] = r.Signed(9);
                active = true;
            }
            for (int k = 0; k < 4; k++)
                if (r.Flag())
                {
                    SegmentDeltaLf[i * 4 + k] = r.Signed(7);
                    active = true;
                }
            bool pre = false;
            if (r.Flag())
            {
                SegmentRef[i] = r.Bits(3);
                pre = true;
            }
            SegmentSkip[i] = r.Flag();
            SegmentGlobalMv[i] = r.Flag();
            pre |= SegmentSkip[i] | SegmentGlobalMv[i];
            SegmentIdPreSkip |= pre;
            if (active | pre) LastActiveSegment = i;
        }
    }

    internal void DeriveLossless()
    {
        bool noDelta = (YDcDelta | UDcDelta | UAcDelta | VDcDelta | VAcDelta) == 0;
        AllLossless = true;
        for (int i = 0; i < Segments; i++)
        {
            SegmentQ[i] = Segmentation ? Math.Clamp(BaseQ + SegmentDeltaQ[i], 0, 255) : BaseQ;
            SegmentLossless[i] = SegmentQ[i] == 0 && noDelta;
            AllLossless &= SegmentLossless[i];
        }
    }

    private void ParseLoopFilter(ref Av1BitReader r, Av1SequenceHeader s)
    {
        FilterLevel[0] = r.Bits(6);
        FilterLevel[1] = r.Bits(6);
        if (!s.Monochrome && (FilterLevel[0] | FilterLevel[1]) != 0)
        {
            FilterLevel[2] = r.Bits(6);
            FilterLevel[3] = r.Bits(6);
        }
        FilterSharpness = r.Bits(3);
        RefDeltas = r.Flag();
        if (!RefDeltas || !r.Flag()) return;
        for (int i = 0; i < 10; i++) // eight reference frames, then two modes
        {
            if (!r.Flag()) continue;
            int v = r.Signed(7);
            if (i == 0) IntraRefDelta = v;
        }
    }

    private void ParseRestoration(ref Av1BitReader r, Av1SequenceHeader s)
    {
        RestorationType[0] = r.Bits(2);
        if (!s.Monochrome)
        {
            RestorationType[1] = r.Bits(2);
            RestorationType[2] = r.Bits(2);
        }
        if ((RestorationType[0] | RestorationType[1] | RestorationType[2]) == 0) return;
        int log2 = s.BlockLog2;
        if (r.Flag())
        {
            log2++;
            if (!s.Superblock128) log2 += r.Bit();
        }
        RestorationUnitLog2[0] = RestorationUnitLog2[1] = log2;
        if ((RestorationType[1] | RestorationType[2]) != 0 && (s.SubsamplingX & s.SubsamplingY) == 1)
            RestorationUnitLog2[1] -= r.Bit();
    }

    private static Av1FilmGrainParameters ParseFilmGrain(ref Av1BitReader r, Av1SequenceHeader s)
    {
        var g = new Av1FilmGrainParameters { Seed = r.Bits(16), LumaPoints = r.Bits(4) };
        if (g.LumaPoints > 14) throw Av1SequenceHeader.Bad("film grain");
        ParsePoints(ref r, g.Luma, g.LumaPoints);
        g.ChromaFromLuma = !s.Monochrome && r.Flag();
        bool subsampled = (s.SubsamplingX & s.SubsamplingY) == 1;
        if (!s.Monochrome && !g.ChromaFromLuma && !(subsampled && g.LumaPoints == 0))
            for (int p = 0; p < 2; p++)
            {
                g.ChromaPoints[p] = r.Bits(4);
                if (g.ChromaPoints[p] > 10) throw Av1SequenceHeader.Bad("film grain");
                ParsePoints(ref r, g.Chroma[p], g.ChromaPoints[p]);
            }
        if (subsampled && (g.ChromaPoints[0] != 0) != (g.ChromaPoints[1] != 0)) throw Av1SequenceHeader.Bad("film grain");
        g.ScalingShift = r.Bits(2) + 8;
        g.ArLag = r.Bits(2);
        int positions = 2 * g.ArLag * (g.ArLag + 1);
        if (g.LumaPoints != 0)
            for (int i = 0; i < positions; i++) g.ArLuma[i] = (sbyte)(r.Bits(8) - 128);
        for (int p = 0; p < 2; p++)
        {
            if (g.ChromaPoints[p] == 0 && !g.ChromaFromLuma) continue;
            int n = positions + (g.LumaPoints != 0 ? 1 : 0);
            for (int i = 0; i < n; i++) g.ArChroma[p][i] = (sbyte)(r.Bits(8) - 128);
        }
        g.ArShift = r.Bits(2) + 6;
        g.GrainScaleShift = r.Bits(2);
        for (int p = 0; p < 2; p++)
        {
            if (g.ChromaPoints[p] == 0) continue;
            g.ChromaMultiplier[p] = r.Bits(8) - 128;
            g.ChromaLumaMultiplier[p] = r.Bits(8) - 128;
            g.ChromaOffset[p] = r.Bits(9) - 256;
        }
        g.Overlap = r.Flag();
        g.ClipToRestricted = r.Flag();
        return g;
    }

    private static void ParsePoints(ref Av1BitReader r, byte[] points, int count)
    {
        for (int i = 0; i < count; i++)
        {
            points[i * 2] = (byte)r.Bits(8);
            if (i != 0 && points[i * 2 - 2] >= points[i * 2]) throw Av1SequenceHeader.Bad("film grain");
            points[i * 2 + 1] = (byte)r.Bits(8);
        }
    }
}
