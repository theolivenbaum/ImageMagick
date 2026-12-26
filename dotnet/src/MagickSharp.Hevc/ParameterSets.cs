using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>Quantisation matrices of one parameter set (H.265 clauses 7.3.4 and 7.4.5), for intra blocks.</summary>
internal sealed class ScalingLists
{
    // By size (4x4 to 32x32) and component: one factor per coefficient in raster order.
    private readonly byte[][] _factors = new byte[12][];

    public static ScalingLists Default { get; } = new(null);

    private ScalingLists(byte[]? lists)
    {
        // lists: [size][matrix] of 64 coefficients in scan order and the DC value.
        Span<byte> list = stackalloc byte[Stride], raster = stackalloc byte[64];
        for (int size = 0; size < 4; size++)
            for (int component = 0; component < 3; component++)
            {
                int n = 4 << size;
                byte[] factors = _factors[size * 3 + component] = new byte[n * n];
                // 32x32 chroma, which only 4:4:4 has, uses the 16x16 lists.
                int from = size == 3 && component > 0 ? 2 : size;
                if (lists is null) FillDefault(list, from, component);
                else lists.AsSpan((from * 6 + component) * Stride, Stride).CopyTo(list);
                int log2 = Math.Min(size + 2, 3), shift = size + 2 - log2;
                ReadOnlySpan<byte> scan = HevcTables.Scan(log2, 0);
                for (int i = 0; i < scan.Length; i++) raster[scan[i]] = list[i];
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++) factors[y * n + x] = raster[(y >> shift << log2) + (x >> shift)];
                if (size > 1) factors[0] = list[64];
            }
    }

    private const int Stride = 65;

    public ReadOnlySpan<byte> Factors(int log2Size, int component) => _factors[(log2Size - 2) * 3 + component];

    private static void FillDefault(Span<byte> list, int size, int matrix)
    {
        if (size == 0) list.Fill(16);
        else HevcTables.DefaultScaling.Slice(matrix < 3 ? 0 : 64, 64).CopyTo(list);
        list[64] = 16;
    }

    public static ScalingLists Parse(ref HevcBitReader reader)
    {
        byte[] lists = new byte[4 * 6 * Stride];
        for (int size = 0; size < 4; size++)
            for (int matrix = 0; matrix < 6; matrix += size == 3 ? 3 : 1)
            {
                Span<byte> list = lists.AsSpan((size * 6 + matrix) * Stride, Stride);
                if (!reader.Flag())
                {
                    int delta = reader.Unsigned(size == 3 ? matrix / 3 : matrix, "scaling list reference") * (size == 3 ? 3 : 1);
                    if (delta == 0) FillDefault(list, size, matrix);
                    else lists.AsSpan((size * 6 + matrix - delta) * Stride, Stride).CopyTo(list);
                    continue;
                }
                int next = 8, count = Math.Min(64, 1 << 4 + 2 * size);
                list[64] = 16;
                if (size > 1) list[64] = (byte)(next = reader.Signed(-7, 247, "scaling list") + 8);
                for (int i = 0; i < count; i++)
                {
                    next = next + reader.Signed(-128, 127, "scaling list") + 256 & 255;
                    list[i] = (byte)next;
                }
            }
        return new ScalingLists(lists);
    }
}

/// <summary>Sequence parameter set (7.3.2.2), as far as still pictures need it.</summary>
internal sealed class SequenceParameters
{
    public int Id, Width, Height, CropLeft, CropRight, CropTop, CropBottom, LumaDepth, ChromaDepth, PocBits;
    public ChromaFormat Chroma;
    public int MinCbLog2, CtbLog2, MinTbLog2, MaxTbLog2, MaxTransformDepthIntra;
    public ScalingLists? Scaling;
    public bool SaoEnabled, PcmEnabled, PcmLoopFilterDisabled, LongTermReferences, TemporalMvp, StrongIntraSmoothing;
    public int PcmLumaDepth, PcmChromaDepth, PcmMinLog2, PcmMaxLog2, LongTermCount;
    public int[] DeltaPocCounts = [];
    public NclxColor? Color;
    // Range extension.
    public bool TransformSkipRotation, TransformSkipContext, ImplicitRdpcm, SmoothingDisabled, PersistentRice, BypassAlignment;

    public int ShiftX => Chroma is ChromaFormat.Yuv420 or ChromaFormat.Yuv422 ? 1 : 0;
    public int ShiftY => Chroma == ChromaFormat.Yuv420 ? 1 : 0;
    public int WidthInCtbs => Width + (1 << CtbLog2) - 1 >> CtbLog2;
    public int HeightInCtbs => Height + (1 << CtbLog2) - 1 >> CtbLog2;

    public static SequenceParameters Parse(ref HevcBitReader reader)
    {
        SequenceParameters s = new();
        reader.Bits(4);
        int subLayers = (int)reader.Bits(3);
        reader.Flag();
        SkipProfileTierLevel(ref reader, subLayers);
        s.Id = reader.Unsigned(15, "sequence parameter set");
        s.Chroma = (ChromaFormat)reader.Unsigned(3, "chroma format");
        if (s.Chroma == ChromaFormat.Yuv444 && reader.Flag()) throw new MagickException("separately coded colour planes are not supported");
        s.Width = reader.Unsigned(1 << 20, "picture size");
        s.Height = reader.Unsigned(1 << 20, "picture size");
        if (reader.Flag())
        {
            s.CropLeft = reader.Unsigned(1 << 20, "conformance window") << s.ShiftX;
            s.CropRight = reader.Unsigned(1 << 20, "conformance window") << s.ShiftX;
            s.CropTop = reader.Unsigned(1 << 20, "conformance window") << s.ShiftY;
            s.CropBottom = reader.Unsigned(1 << 20, "conformance window") << s.ShiftY;
        }
        s.LumaDepth = reader.Unsigned(8, "bit depth") + 8;
        s.ChromaDepth = reader.Unsigned(8, "bit depth") + 8;
        if (s.LumaDepth > 12 || s.ChromaDepth > 12) throw new MagickException("samples of more than 12 bits are not supported");
        s.PocBits = reader.Unsigned(12, "picture order count") + 4;
        for (int i = reader.Flag() ? 0 : subLayers; i <= subLayers; i++)
            for (int k = 0; k < 3; k++) reader.Unsigned();
        s.MinCbLog2 = reader.Unsigned(3, "block size") + 3;
        s.CtbLog2 = s.MinCbLog2 + reader.Unsigned(3, "block size");
        s.MinTbLog2 = reader.Unsigned(3, "block size") + 2;
        s.MaxTbLog2 = s.MinTbLog2 + reader.Unsigned(3, "block size");
        if (s.CtbLog2 is < 4 or > 6 || s.MinTbLog2 >= s.MinCbLog2 || s.MaxTbLog2 > Math.Min(s.CtbLog2, 5)) throw CoderSupport.Corrupt("block size");
        reader.Unsigned(4, "transform depth");
        s.MaxTransformDepthIntra = reader.Unsigned(4, "transform depth");
        int minCb = (1 << s.MinCbLog2) - 1;
        if (s.Width == 0 || s.Height == 0 || (s.Width & minCb) != 0 || (s.Height & minCb) != 0
            || s.CropLeft + s.CropRight >= s.Width || s.CropTop + s.CropBottom >= s.Height) throw CoderSupport.Corrupt("picture size");
        if (reader.Flag()) s.Scaling = reader.Flag() ? ScalingLists.Parse(ref reader) : ScalingLists.Default;
        reader.Flag(); // asymmetric partitions
        s.SaoEnabled = reader.Flag();
        if (s.PcmEnabled = reader.Flag())
        {
            s.PcmLumaDepth = (int)reader.Bits(4) + 1;
            s.PcmChromaDepth = (int)reader.Bits(4) + 1;
            s.PcmMinLog2 = reader.Unsigned(2, "block size") + 3;
            s.PcmMaxLog2 = s.PcmMinLog2 + reader.Unsigned(2, "block size");
            s.PcmLoopFilterDisabled = reader.Flag();
            if (s.PcmLumaDepth > s.LumaDepth || s.PcmChromaDepth > s.ChromaDepth && s.Chroma != 0 || s.PcmMaxLog2 > Math.Min(s.CtbLog2, 5))
                throw CoderSupport.Corrupt("PCM parameters");
        }
        s.DeltaPocCounts = new int[reader.Unsigned(64, "reference picture sets")];
        for (int i = 0; i < s.DeltaPocCounts.Length; i++) s.DeltaPocCounts[i] = SkipShortTermSet(ref reader, i, s.DeltaPocCounts);
        if (s.LongTermReferences = reader.Flag())
        {
            s.LongTermCount = reader.Unsigned(32, "reference pictures");
            reader.Skip(s.LongTermCount * (s.PocBits + 1L));
        }
        s.TemporalMvp = reader.Flag();
        s.StrongIntraSmoothing = reader.Flag();
        if (reader.Flag()) s.ParseVui(ref reader, subLayers);
        if (!reader.Flag()) return s;
        bool range = reader.Flag();
        reader.Bits(2); // multilayer and 3D extension: of no effect on the base layer
        bool screenContent = reader.Flag();
        reader.Bits(4);
        if (range)
        {
            s.TransformSkipRotation = reader.Flag();
            s.TransformSkipContext = reader.Flag();
            s.ImplicitRdpcm = reader.Flag();
            reader.Flag(); // explicit RDPCM: inter blocks only
            if (reader.Flag()) throw new MagickException("extended precision processing is not supported");
            s.SmoothingDisabled = reader.Flag();
            reader.Flag(); // high precision offsets: weighted prediction only
            s.PersistentRice = reader.Flag();
            s.BypassAlignment = reader.Flag();
        }
        if (screenContent) throw new MagickException("screen content coding extensions are not supported");
        return s;
    }

    private static void SkipProfileTierLevel(ref HevcBitReader reader, int subLayers)
    {
        reader.Skip(88 + 8);
        uint present = 0;
        if (subLayers > 0) present = reader.Bits(16);
        for (int i = 0; i < subLayers; i++)
        {
            if ((present >> 15 - 2 * i & 1) != 0) reader.Skip(88);
            if ((present >> 14 - 2 * i & 1) != 0) reader.Skip(8);
        }
    }

    /// <summary>st_ref_pic_set (7.3.7). Only the number of its pictures matters, for the sets that build on it.</summary>
    /// <param name="index">Number of the set; the length of <paramref name="counts"/> in a slice header.</param>
    public static int SkipShortTermSet(ref HevcBitReader reader, int index, ReadOnlySpan<int> counts)
    {
        if (index != 0 && reader.Flag())
        {
            int delta = index == counts.Length ? reader.Unsigned(index - 1, "reference picture set") + 1 : 1, count = 0;
            reader.Flag();
            reader.Unsigned();
            for (int j = 0; j <= counts[index - delta]; j++)
                if (reader.Flag() || reader.Flag()) count++;
            return count;
        }
        int negative = reader.Unsigned(16, "reference picture set"), positive = reader.Unsigned(16, "reference picture set");
        for (int i = 0; i < negative + positive; i++)
        {
            reader.Unsigned();
            reader.Flag();
        }
        return negative + positive;
    }

    private void ParseVui(ref HevcBitReader reader, int subLayers)
    {
        if (reader.Flag() && reader.Bits(8) == 255) reader.Skip(32);
        if (reader.Flag()) reader.Flag();
        if (reader.Flag())
        {
            reader.Bits(3);
            bool fullRange = reader.Flag();
            int primaries = 2, transfer = 2, matrix = 2;
            if (reader.Flag()) (primaries, transfer, matrix) = ((int)reader.Bits(8), (int)reader.Bits(8), (int)reader.Bits(8));
            Color = new(primaries, transfer, matrix, fullRange);
        }
        if (reader.Flag())
        {
            reader.Unsigned();
            reader.Unsigned();
        }
        reader.Bits(3);
        if (reader.Flag())
            for (int i = 0; i < 4; i++) reader.Unsigned();
        if (reader.Flag())
        {
            reader.Skip(64);
            if (reader.Flag()) reader.Unsigned();
            if (reader.Flag()) SkipHrd(ref reader, subLayers);
        }
        if (!reader.Flag()) return;
        reader.Bits(3);
        for (int i = 0; i < 5; i++) reader.Unsigned();
    }

    private static void SkipHrd(ref HevcBitReader reader, int subLayers)
    {
        bool nal = reader.Flag(), vcl = reader.Flag(), subPicture = false;
        if (nal || vcl)
        {
            subPicture = reader.Flag();
            if (subPicture) reader.Skip(19);
            reader.Skip(8);
            if (subPicture) reader.Skip(4);
            reader.Skip(15);
        }
        for (int i = 0; i <= subLayers; i++)
        {
            bool lowDelay = false;
            int count = 0;
            bool general = reader.Flag();
            if (general || reader.Flag()) reader.Unsigned();
            else lowDelay = reader.Flag();
            if (!lowDelay) count = reader.Unsigned(31, "decoder parameters");
            for (int k = 0; k < (nal ? count + 1 : 0) + (vcl ? count + 1 : 0); k++)
            {
                for (int j = 0; j < (subPicture ? 4 : 2); j++) reader.Unsigned();
                reader.Flag();
            }
        }
    }
}

/// <summary>Picture parameter set (7.3.2.3).</summary>
internal sealed class PictureParameters
{
    public int Id, SequenceId, ExtraSliceHeaderBits, InitQp, QpDeltaDepth, CbQpOffset, CrQpOffset, BetaOffset, TcOffset;
    public bool DependentSlices, OutputFlagPresent, SignDataHiding, TransformSkip, QpDeltaEnabled, SliceChromaQpOffsets,
        TransquantBypass, TilesEnabled, WavefrontEnabled, FilterAcrossTiles = true, FilterAcrossSlices, DeblockingOverride,
        DeblockingDisabled, SliceHeaderExtension, CrossComponentPrediction, ChromaQpOffsetLists;
    public ScalingLists? Scaling;
    public int MaxTransformSkipLog2 = 2, ChromaQpOffsetDepth, SaoShiftLuma, SaoShiftChroma;
    public int[] CbQpOffsets = [], CrQpOffsets = [];
    private int _columns = 1, _rows = 1;
    private int[]? _columnWidths, _rowHeights;

    public static PictureParameters Parse(ref HevcBitReader reader)
    {
        PictureParameters p = new();
        p.Id = reader.Unsigned(63, "picture parameter set");
        p.SequenceId = reader.Unsigned(15, "sequence parameter set");
        p.DependentSlices = reader.Flag();
        p.OutputFlagPresent = reader.Flag();
        p.ExtraSliceHeaderBits = (int)reader.Bits(3);
        p.SignDataHiding = reader.Flag();
        reader.Flag(); // cabac_init_present_flag: P and B slices
        reader.Unsigned();
        reader.Unsigned();
        p.InitQp = 26 + reader.Signed(-26 - 48, 25, "quantisation parameter");
        reader.Flag(); // constrained intra prediction: nothing but intra blocks here
        p.TransformSkip = reader.Flag();
        if (p.QpDeltaEnabled = reader.Flag()) p.QpDeltaDepth = reader.Unsigned(3, "quantisation group size");
        p.CbQpOffset = reader.Signed(-12, 12, "chroma quantisation offset");
        p.CrQpOffset = reader.Signed(-12, 12, "chroma quantisation offset");
        p.SliceChromaQpOffsets = reader.Flag();
        reader.Bits(2);
        p.TransquantBypass = reader.Flag();
        p.TilesEnabled = reader.Flag();
        p.WavefrontEnabled = reader.Flag();
        if (p.TilesEnabled)
        {
            p._columns = reader.Unsigned(1 << 16, "tiles") + 1;
            p._rows = reader.Unsigned(1 << 16, "tiles") + 1;
            // Levels up to 6.2 allow 20 columns and 22 rows; more could not be cut off the largest picture anyway.
            if (p._columns > 1024 || p._rows > 1024) throw CoderSupport.Corrupt("tiles");
            if (!reader.Flag())
            {
                p._columnWidths = new int[p._columns - 1];
                p._rowHeights = new int[p._rows - 1];
                foreach (ref int w in p._columnWidths.AsSpan()) w = reader.Unsigned(1 << 16, "tiles") + 1;
                foreach (ref int h in p._rowHeights.AsSpan()) h = reader.Unsigned(1 << 16, "tiles") + 1;
            }
            p.FilterAcrossTiles = reader.Flag();
        }
        p.FilterAcrossSlices = reader.Flag();
        if (reader.Flag())
        {
            p.DeblockingOverride = reader.Flag();
            if (!(p.DeblockingDisabled = reader.Flag()))
            {
                p.BetaOffset = reader.Signed(-6, 6, "deblocking parameters") * 2;
                p.TcOffset = reader.Signed(-6, 6, "deblocking parameters") * 2;
            }
        }
        if (reader.Flag()) p.Scaling = ScalingLists.Parse(ref reader);
        reader.Flag();
        reader.Unsigned();
        p.SliceHeaderExtension = reader.Flag();
        if (!reader.Flag()) return p;
        bool range = reader.Flag();
        reader.Bits(2);
        bool screenContent = reader.Flag();
        reader.Bits(4);
        if (range)
        {
            if (p.TransformSkip) p.MaxTransformSkipLog2 = reader.Unsigned(3, "transform skip size") + 2;
            p.CrossComponentPrediction = reader.Flag();
            if (p.ChromaQpOffsetLists = reader.Flag())
            {
                p.ChromaQpOffsetDepth = reader.Unsigned(3, "chroma quantisation offsets");
                int count = reader.Unsigned(5, "chroma quantisation offsets") + 1;
                (p.CbQpOffsets, p.CrQpOffsets) = (new int[count], new int[count]);
                for (int i = 0; i < count; i++)
                {
                    p.CbQpOffsets[i] = reader.Signed(-12, 12, "chroma quantisation offsets");
                    p.CrQpOffsets[i] = reader.Signed(-12, 12, "chroma quantisation offsets");
                }
            }
            p.SaoShiftLuma = reader.Unsigned(4, "sample adaptive offset");
            p.SaoShiftChroma = reader.Unsigned(4, "sample adaptive offset");
        }
        if (screenContent) throw new MagickException("screen content coding extensions are not supported");
        return p;
    }

    /// <summary>First column of each tile column, and the number of columns at the end (6-3).</summary>
    public int[] ColumnBounds(SequenceParameters sps) => Bounds(_columns, _columnWidths, sps.WidthInCtbs);
    public int[] RowBounds(SequenceParameters sps) => Bounds(_rows, _rowHeights, sps.HeightInCtbs);

    private static int[] Bounds(int count, int[]? sizes, int total)
    {
        if (count > total) throw CoderSupport.Corrupt("tiles");
        int[] bounds = new int[count + 1];
        for (int i = 1; i <= count; i++)
            bounds[i] = sizes is null ? (int)((long)total * i / count) : i == count ? total : bounds[i - 1] + sizes[i - 1];
        for (int i = 1; i <= count; i++)
            if (bounds[i] <= bounds[i - 1] || bounds[i] > total) throw CoderSupport.Corrupt("tiles");
        return bounds;
    }
}
