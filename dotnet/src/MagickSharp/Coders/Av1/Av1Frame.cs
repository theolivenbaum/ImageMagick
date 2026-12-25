// Per-frame state of the AV1 decoder; levels and quantisers after dav1d's lf_mask.c and decode.c (BSD 2-Clause),
// see licenses/dav1d.txt.

using System.Buffers;

namespace MagickSharp.Coders.Av1;

/// <summary>Filter of one restoration unit.</summary>
internal struct Av1RestorationUnit
{
    /// <summary>0 none, 2 Wiener, 3 self-guided.</summary>
    public byte Type;
    /// <summary>Parameter set of the self-guided filter.</summary>
    public byte Set;
    public sbyte V0, V1, V2, H0, H1, H2, W0, W1;

    public static Av1RestorationUnit Default => new() { V0 = 3, V1 = -7, V2 = 15, H0 = 3, H1 = -7, H2 = 15, W0 = -32, W1 = 31 };
}

/// <summary>What parser, reconstruction and filters share about the frame being decoded.</summary>
internal sealed class Av1Frame : IDisposable
{
    public readonly Av1SequenceHeader Sequence;
    public readonly Av1FrameHeader Header;

    /// <summary>Frame size in 4x4 units, rounded up to 8 pixels.</summary>
    public readonly int Width4, Height4;
    /// <summary>Units per row of the maps below.</summary>
    public readonly int Stride4;
    public readonly int SbLog2, Sb4, SbColumns, SbRows;
    public readonly int Sx, Sy;
    public readonly bool HasChroma;
    /// <summary>Index into the tables that depend on the chroma format: 0 none, 1 4:2:0, 2 4:2:2, 3 4:4:4.</summary>
    public readonly int Layout;

    /// <summary>
    /// Per 4x4 unit of luma and of chroma: logarithm of the transform width capped at 2 (chroma 1), of the height shifted
    /// by 2, then flags for a transform edge at the left (16) and at the top (32).
    /// </summary>
    public readonly byte[] LumaEdges, ChromaEdges;
    /// <summary>
    /// Filter levels per 4x4 unit of luma (vertical edges, then horizontal ones in the high byte) and of chroma (U, then V)
    /// when they vary within the frame.
    /// </summary>
    public readonly ushort[]? LumaLevels, ChromaLevels;
    /// <summary>The four levels in a word per segment, for the whole frame if there are no maps.</summary>
    public readonly uint[] SegmentLevels = new uint[8];
    public readonly bool LoopFilter, Cdef;

    /// <summary>Per 8x8 block, whether it has coefficients anywhere.</summary>
    public readonly byte[] Coded;
    /// <summary>Per 64x64 block the CDEF strength index, 255 if none was sent.</summary>
    public readonly byte[] CdefIndex;
    public readonly int CdefColumns;

    public readonly byte[]? SegmentMap;
    /// <summary>Per 4x4 unit the motion vector (row in the high half) and the block size, if block copy is allowed.</summary>
    public readonly uint[]? Vectors;
    public readonly byte[]? VectorSizes;

    public readonly Av1RestorationUnit[]?[] Restoration = new Av1RestorationUnit[3][];
    public readonly int[] RestorationColumns = new int[3], RestorationRows = new int[3];

    /// <summary>[segment * 6 + plane * 2 + (dc, ac)] for the base quantiser.</summary>
    public readonly ushort[] Dequant = new ushort[48];
    public readonly byte[]?[]?[] QuantizerMatrices = new byte[3][][];

    public Av1Frame(Av1SequenceHeader s, Av1FrameHeader h)
    {
        (Sequence, Header) = (s, h);
        Width4 = (h.Width + 7) >> 3 << 1;
        Height4 = (h.Height + 7) >> 3 << 1;
        SbLog2 = s.BlockLog2;
        Sb4 = 1 << (SbLog2 - 2);
        SbColumns = (Width4 + Sb4 - 1) >> (SbLog2 - 2);
        SbRows = (Height4 + Sb4 - 1) >> (SbLog2 - 2);
        Sx = s.SubsamplingX;
        Sy = s.SubsamplingY;
        HasChroma = !s.Monochrome;
        Layout = !HasChroma ? 0 : Sx == 0 ? 3 : Sy == 0 ? 2 : 1;
        Stride4 = (Width4 + 31 & ~31) + 32;
        int rows4 = (Height4 + 31 & ~31) + 32, units = checked(Stride4 * rows4);
        LoopFilter = (h.FilterLevel[0] | h.FilterLevel[1]) != 0;
        Cdef = s.Cdef && (h.CdefBits | h.CdefLuma[0] | h.CdefChroma[0]) != 0;
        LumaEdges = LoopFilter ? ArrayPool<byte>.Shared.Rent(units) : [];
        ChromaEdges = LoopFilter && HasChroma ? ArrayPool<byte>.Shared.Rent(units) : [];
        if (LoopFilter && (h.Segmentation || h.DeltaLf))
        {
            LumaLevels = ArrayPool<ushort>.Shared.Rent(units);
            if (HasChroma) ChromaLevels = ArrayPool<ushort>.Shared.Rent(units);
        }
        Coded = ArrayPool<byte>.Shared.Rent(units >> 2);
        Coded.AsSpan(0, units >> 2).Clear();
        CdefColumns = (Width4 + 31 >> 5) * 2;
        CdefIndex = ArrayPool<byte>.Shared.Rent(CdefColumns * (Height4 + 31 >> 5) * 2);
        CdefIndex.AsSpan().Fill(255);
        if (h.Segmentation) SegmentMap = ArrayPool<byte>.Shared.Rent(units);
        if (h.IntraBlockCopy)
        {
            Vectors = ArrayPool<uint>.Shared.Rent(units);
            VectorSizes = ArrayPool<byte>.Shared.Rent(units);
        }
        for (int p = 0; p < (HasChroma ? 3 : 1); p++)
        {
            if (h.RestorationType[p] == 0) continue;
            int log2 = h.RestorationUnitLog2[p == 0 ? 0 : 1], half = 1 << (log2 - 1);
            int w = p == 0 ? h.UpscaledWidth : (h.UpscaledWidth + Sx) >> Sx, rows = p == 0 ? h.Height : (h.Height + Sy) >> Sy;
            RestorationColumns[p] = Math.Max(1, (w + half) >> log2);
            RestorationRows[p] = Math.Max(1, (rows + half) >> log2);
            Restoration[p] = new Av1RestorationUnit[RestorationColumns[p] * RestorationRows[p]];
        }
        FillDequant(h.BaseQ, Dequant);
        FillLevels([0, 0, 0, 0], SegmentLevels);
        if (h.QuantizerMatrix)
        {
            if (h.MatrixY < 15) QuantizerMatrices[0] = Av1Tables.QuantizerMatrices[h.MatrixY * 2];
            if (h.MatrixU < 15) QuantizerMatrices[1] = Av1Tables.QuantizerMatrices[h.MatrixU * 2 + 1];
            if (h.MatrixV < 15) QuantizerMatrices[2] = Av1Tables.QuantizerMatrices[h.MatrixV * 2 + 1];
        }
    }

    /// <summary>Quantiser steps of all segments for the quantiser index of a superblock.</summary>
    public void FillDequant(int q, Span<ushort> steps)
    {
        ReadOnlySpan<ushort> table = Av1Tables.Dequant.Slice((Sequence.BitDepth - 8) / 2 * 512, 512);
        Av1FrameHeader h = Header;
        for (int i = 0; i < 8; i++)
        {
            int ac = h.Segmentation ? Clamp(q + h.SegmentDeltaQ[i]) : q;
            steps[i * 6] = table[Clamp(ac + h.YDcDelta) * 2];
            steps[i * 6 + 1] = table[ac * 2 + 1];
            steps[i * 6 + 2] = table[Clamp(ac + h.UDcDelta) * 2];
            steps[i * 6 + 3] = table[Clamp(ac + h.UAcDelta) * 2 + 1];
            steps[i * 6 + 4] = table[Clamp(ac + h.VDcDelta) * 2];
            steps[i * 6 + 5] = table[Clamp(ac + h.VAcDelta) * 2 + 1];
        }

        static int Clamp(int v) => Math.Clamp(v, 0, 255);
    }

    /// <summary>Filter levels of all segments for the level changes of a superblock.</summary>
    public void FillLevels(ReadOnlySpan<int> delta, Span<uint> levels)
    {
        Av1FrameHeader h = Header;
        for (int s = 0; s < 8; s++)
        {
            uint packed = 0;
            for (int c = 0; c < 4; c++)
            {
                int level = h.FilterLevel[c];
                if (c >= 2 && level == 0) continue;
                level = Math.Clamp(level + delta[h.DeltaLfMulti ? c : 0], 0, 63);
                if (h.Segmentation) level = Math.Clamp(level + h.SegmentDeltaLf[s * 4 + c], 0, 63);
                if (h.RefDeltas) level = Math.Clamp(level + h.IntraRefDelta * (level >= 32 ? 2 : 1), 0, 63);
                packed |= (uint)level << (8 * c);
            }
            levels[s] = packed;
        }
    }

    public void Dispose()
    {
        Return(LumaEdges);
        Return(ChromaEdges);
        Return(Coded);
        Return(CdefIndex);
        Return(SegmentMap);
        Return(VectorSizes);
        if (LumaLevels is not null) ArrayPool<ushort>.Shared.Return(LumaLevels);
        if (ChromaLevels is not null) ArrayPool<ushort>.Shared.Return(ChromaLevels);
        if (Vectors is not null) ArrayPool<uint>.Shared.Return(Vectors);

        static void Return(byte[]? a)
        {
            if (a is { Length: > 0 }) ArrayPool<byte>.Shared.Return(a);
        }
    }
}
