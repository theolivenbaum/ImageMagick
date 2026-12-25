using System.Numerics;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>Slice segment header (H.265 clause 7.3.6.1) of an I slice, with where its data is.</summary>
internal sealed class SliceHeader
{
    /// <summary>Address of the first CTB of the segment, and of the slice it belongs to, in raster scan.</summary>
    public int Address, SliceAddress;
    /// <summary>Number of the segment in the picture, and how many CTBs it has.</summary>
    public int Index, Length;
    public bool Dependent, SaoLuma, SaoChroma, DeblockingDisabled, FilterAcrossSlices, ChromaQpOffsets;
    public int Qp, CbQpOffset, CrQpOffset, BetaOffset, TcOffset;
    /// <summary>
    /// The segment without its emulation prevention bytes, and the start of each substream in it with the end of the last
    /// one at the end.
    /// </summary>
    public byte[] Data = [];
    public int[] Substreams = [];

    /// <param name="nalType">The caller has checked that it is a slice.</param>
    /// <param name="data">Its payload after the header, unescaped, in a buffer that outlives the slice.</param>
    /// <param name="escapes">Positions in <paramref name="data"/> where an emulation prevention byte was removed.</param>
    /// <param name="previous">The slice segment before this one in the picture.</param>
    /// <returns>Null when the slice belongs to a next picture.</returns>
    public static SliceHeader? Parse(int nalType, byte[] data, int length, List<int> escapes, SliceHeader? previous,
        PictureParameters?[] pictureSets, SequenceParameters?[] sequenceSets, ref SequenceParameters? sps, ref PictureParameters? pps)
    {
        HevcBitReader r = new(data.AsSpan(0, length));
        bool first = r.Flag();
        if (first && previous is not null) return null;
        if (!first && previous is null) throw CoderSupport.Corrupt("the first slice is missing");
        if (nalType is >= 16 and <= 23) r.Flag();
        int id = r.Unsigned(63, "picture parameter set");
        if (previous is null)
        {
            pps = pictureSets[id] ?? throw CoderSupport.Corrupt("picture parameter set is missing");
            sps = sequenceSets[pps.SequenceId] ?? throw CoderSupport.Corrupt("sequence parameter set is missing");
        }
        else if (pictureSets[id] != pps) throw new MagickException("slices with different parameter sets are not supported");
        int ctbs = sps!.WidthInCtbs * sps.HeightInCtbs;
        SliceHeader s = new();
        if (!first)
        {
            s.Dependent = pps!.DependentSlices && r.Flag();
            s.Address = (int)r.Bits(32 - BitOperations.LeadingZeroCount((uint)ctbs - 1));
            if (s.Address >= ctbs) throw CoderSupport.Corrupt("slice address");
        }
        if (s.Dependent)
        {
            (s.SliceAddress, s.SaoLuma, s.SaoChroma, s.DeblockingDisabled, s.FilterAcrossSlices, s.ChromaQpOffsets) =
                (previous!.SliceAddress, previous.SaoLuma, previous.SaoChroma, previous.DeblockingDisabled, previous.FilterAcrossSlices, previous.ChromaQpOffsets);
            (s.Qp, s.CbQpOffset, s.CrQpOffset, s.BetaOffset, s.TcOffset) =
                (previous.Qp, previous.CbQpOffset, previous.CrQpOffset, previous.BetaOffset, previous.TcOffset);
        }
        else
        {
            s.SliceAddress = s.Address;
            r.Bits(pps!.ExtraSliceHeaderBits);
            if (r.Unsigned(2, "slice type") != 2) throw new MagickException("pictures with inter prediction are not supported");
            if (pps.OutputFlagPresent) r.Flag();
            if (nalType is not (19 or 20)) SkipReferences(ref r, sps);
            if (sps.SaoEnabled)
            {
                s.SaoLuma = r.Flag();
                s.SaoChroma = sps.Chroma != ChromaFormat.Monochrome && r.Flag();
            }
            s.Qp = pps.InitQp + r.Signed(-100, 100, "quantisation parameter");
            if (s.Qp < -6 * (sps.LumaDepth - 8) || s.Qp > 51) throw CoderSupport.Corrupt("quantisation parameter");
            if (pps.SliceChromaQpOffsets)
            {
                s.CbQpOffset = r.Signed(-12, 12, "chroma quantisation offset");
                s.CrQpOffset = r.Signed(-12, 12, "chroma quantisation offset");
            }
            s.ChromaQpOffsets = pps.ChromaQpOffsetLists && r.Flag();
            (s.DeblockingDisabled, s.BetaOffset, s.TcOffset) = (pps.DeblockingDisabled, pps.BetaOffset, pps.TcOffset);
            if (pps.DeblockingOverride && r.Flag() && !(s.DeblockingDisabled = r.Flag()))
            {
                s.BetaOffset = r.Signed(-6, 6, "deblocking parameters") * 2;
                s.TcOffset = r.Signed(-6, 6, "deblocking parameters") * 2;
            }
            s.FilterAcrossSlices = pps.FilterAcrossSlices;
            if (pps.FilterAcrossSlices && (s.SaoLuma || s.SaoChroma || !s.DeblockingDisabled)) s.FilterAcrossSlices = r.Flag();
        }
        int[]? offsets = null;
        if (pps!.TilesEnabled || pps.WavefrontEnabled)
        {
            int count = r.Unsigned(ctbs - 1, "entry points");
            if (count > 0)
            {
                int bits = r.Unsigned(31, "entry points") + 1;
                if ((long)bits * count > r.Length - r.Position) throw CoderSupport.Truncated();
                offsets = new int[count];
                foreach (ref int o in offsets.AsSpan())
                {
                    uint size = r.Bits(bits);
                    o = size < int.MaxValue ? (int)size + 1 : throw CoderSupport.Corrupt("entry points");
                }
            }
        }
        if (pps.SliceHeaderExtension) r.Skip(r.Unsigned(256, "slice header extension") * 8L);
        r.Flag();
        r.AlignToByte();
        int start = (int)(r.Position >> 3);
        s.Data = data;
        s.Substreams = new int[(offsets?.Length ?? 0) + 2];
        s.Substreams[0] = start;
        s.Substreams[^1] = length;
        if (offsets is null) return s;
        // Offsets count the emulation prevention bytes, which are gone here.
        int escape = 0;
        while (escape < escapes.Count && escapes[escape] <= start) escape++;
        long raw = start + escape;
        for (int i = 0; i < offsets.Length; i++)
        {
            raw += offsets[i];
            while (escape < escapes.Count && escapes[escape] + escape < raw) escape++;
            long at = raw - escape;
            if (at > length || at < s.Substreams[i]) throw CoderSupport.Truncated();
            s.Substreams[i + 1] = (int)at;
        }
        return s;
    }

    private static void SkipReferences(ref HevcBitReader r, SequenceParameters sps)
    {
        r.Bits(sps.PocBits);
        if (!r.Flag()) SequenceParameters.SkipShortTermSet(ref r, sps.DeltaPocCounts.Length, sps.DeltaPocCounts);
        else if (sps.DeltaPocCounts.Length > 1) r.Bits(32 - BitOperations.LeadingZeroCount((uint)sps.DeltaPocCounts.Length - 1));
        if (sps.LongTermReferences)
        {
            int known = sps.LongTermCount > 0 ? r.Unsigned(32, "reference pictures") : 0, count = known + r.Unsigned(32, "reference pictures");
            for (int i = 0; i < count; i++)
            {
                if (i >= known) r.Bits(sps.PocBits + 1);
                else if (sps.LongTermCount > 1) r.Bits(32 - BitOperations.LeadingZeroCount((uint)sps.LongTermCount - 1));
                if (r.Flag()) r.Unsigned();
            }
        }
        if (sps.TemporalMvp) r.Flag();
    }
}
