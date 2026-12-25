using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>Writes the stream; port of enc/syntax_enc.c, enc/tree_enc.c, and the residual coding of enc/frame_enc.c.</summary>
internal sealed partial class Vp8Encoder
{
    // Whether the blocks above and to the left had coefficients: four of luma, two each of U and V, then the DC block.
    private byte[] _codedTop = [];
    private readonly byte[] _codedLeft = new byte[9];

    /// <summary>Passes the 25 blocks of a macroblock to a sink, which tells whether there were coefficients.</summary>
    private void VisitBlocks(int mb, ReadOnlySpan<short> levels, Vp8Tokens? tokens)
    {
        Span<byte> top = _codedTop.AsSpan(mb % _mbWidth * 9, 9), left = _codedLeft.AsSpan(0, 9);
        if (mb % _mbWidth == 0) left.Clear();
        Span<uint> stats = _costs.Stats;
        bool is16 = _macroblocks[mb].Is16;
        if (is16) top[8] = left[8] = Visit(1, 0, top[8] + left[8], levels[..16], stats);
        int type = is16 ? 0 : 3, first = is16 ? 1 : 0;
        for (int b = 0; b < 16; b++)
        {
            ref byte t = ref top[b & 3], l = ref left[b >> 2];
            t = l = Visit(type, first, t + l, levels.Slice(LumaLevels + b * 16, 16), stats);
        }
        for (int b = 0; b < 8; b++)
        {
            int plane = 4 + (b >> 2) * 2;
            ref byte t = ref top[plane + (b & 1)], l = ref left[plane + (b >> 1 & 1)];
            t = l = Visit(2, 0, t + l, levels.Slice(ChromaLevels + b * 16, 16), stats);
        }

        byte Visit(int type, int first, int context, ReadOnlySpan<short> levels, Span<uint> stats)
            => (tokens != null ? tokens.Record(type, first, context, levels, stats) : Vp8Tokens.Count(type, first, context, levels, stats)) ? (byte)1 : (byte)0;
    }

    private void Record(int mb, ReadOnlySpan<short> levels, Vp8Tokens tokens)
    {
        tokens.EnsureMacroblock();
        VisitBlocks(mb, levels, tokens);
    }

    private void CountLevels(int mb, ReadOnlySpan<short> levels) => VisitBlocks(mb, levels, null);

    /// <summary>A skipped macroblock leaves no coefficients behind, but keeps the state of the DC block if it has none.</summary>
    private void SkipContext(int mb)
    {
        Span<byte> top = _codedTop.AsSpan(mb % _mbWidth * 9, 9), left = _codedLeft.AsSpan(0, 9);
        if (mb % _mbWidth == 0) left.Clear();
        int n = _macroblocks[mb].Is16 ? 9 : 8;
        top[..n].Clear();
        left[..n].Clear();
    }

    /// <summary>VP8EncWrite: the frame header, partition 0, and the partitions with coefficients.</summary>
    private byte[] Assemble()
    {
        using Vp8BoolWriter header = new();
        WriteHeader(header);
        for (int mb = 0; mb < _macroblocks.Length; mb++) WriteModes(header, mb);
        header.Finish();

        int size0 = header.Data.Length;
        if (size0 >= MaxPartition0) throw new MagickException("unable to encode image file: partition 0 overflow");
        long size = 10 + size0 + 3 * (_parts.Length - 1);
        foreach (Vp8BoolWriter part in _parts) size += part.Data.Length;
        // The padding of the chunk counts as data in the original.
        byte[] result = new byte[CoderSupport.Size(size + (size & 1))];
        bool filtered = _config.FilterStrength > 0 || _config.AutoFilter;
        int profile = !filtered ? 2 : _config.FilterType == 1 ? 0 : 1;
        uint bits = (uint)(profile << 1 | 1 << 4 | size0 << 5);
        BinaryPrimitives.WriteUInt32LittleEndian(result, bits);
        result[3] = 0x9D;
        result[4] = 0x01;
        result[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6), (ushort)_picture.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), (ushort)_picture.Height);
        header.Data.CopyTo(result.AsSpan(10));
        int at = 10 + size0;
        for (int i = 0; i < _parts.Length - 1; i++, at += 3)
        {
            int length = _parts[i].Data.Length;
            if (length >= MaxPartition) throw new MagickException("unable to encode image file: partition overflow");
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at), (ushort)length);
            result[at + 2] = (byte)(length >> 16);
        }
        foreach (Vp8BoolWriter part in _parts)
        {
            part.Data.CopyTo(result.AsSpan(at));
            at += part.Data.Length;
        }
        return result;
    }

    private void WriteHeader(Vp8BoolWriter w)
    {
        w.PutUniform(false); // colour space
        w.PutUniform(false); // clamping is needed
        if (w.PutUniform(_segmentCount > 1))
        {
            w.PutUniform(_updateMap);
            w.PutUniform(true);
            w.PutUniform(true); // absolute values
            foreach (Segment s in _segments) w.PutSigned(s.Quantizer, 7);
            foreach (Segment s in _segments) w.PutSigned(s.Strength, 6);
            if (_updateMap)
                foreach (byte p in _segmentProbabilities)
                    if (w.PutUniform(p != 255)) w.PutBits(p, 8);
        }
        w.PutUniform(_config.FilterType == 0);
        w.PutBits(_filterLevel, 6);
        w.PutBits(_filterSharpness, 3);
        w.PutUniform(false); // no adjustments by mode
        w.PutBits(int.Log2(_parts.Length), 2);
        w.PutBits(_baseQuantizer, 7);
        w.PutSigned(0, 4);
        w.PutSigned(0, 4);
        w.PutSigned(0, 4);
        w.PutSigned(_uvDcDelta, 4);
        w.PutSigned(_uvAcDelta, 4);
        w.PutUniform(false); // probabilities are for this frame only
        for (int i = 0; i < _costs.Probabilities.Length; i++)
        {
            byte p = _costs.Probabilities[i];
            if (w.Put(p != Vp8Tables.DefaultCoefficients[i], Vp8Tables.UpdateCoefficients[i])) w.PutBits(p, 8);
        }
        if (w.PutUniform(_useSkip)) w.PutBits(_skipProbability, 8);
    }

    private void WriteModes(Vp8BoolWriter w, int index)
    {
        ref readonly Macroblock mb = ref _macroblocks[index];
        if (_updateMap)
        {
            bool upper = w.Put(mb.Segment >= 2, _segmentProbabilities[0]);
            w.Put((mb.Segment & 1) != 0, _segmentProbabilities[upper ? 2 : 1]);
        }
        if (_useSkip) w.Put(mb.Skip, _skipProbability);
        int at = ModeIndex(index % _mbWidth, index / _mbWidth);
        if (w.Put(mb.Is16, 145))
        {
            int mode = _modes[at];
            if (w.Put(mode is Vp8Predict.TM or Vp8Predict.H, 156)) w.Put(mode == Vp8Predict.TM, 128);
            else w.Put(mode == Vp8Predict.V, 163);
        }
        else
        {
            for (int y = 0; y < 4; y++, at += _predStride)
                for (int x = 0; x < 4; x++)
                    WriteSubMode(w, _modes[at + x], Vp8Tables.SubModes.Slice((_modes[at + x - _predStride] * 10 + _modes[at + x - 1]) * 9, 9));
        }
        if (w.Put(mb.UvMode != Vp8Predict.DC, 142) && w.Put(mb.UvMode != Vp8Predict.V, 114)) w.Put(mb.UvMode != Vp8Predict.H, 183);
    }

    private static void WriteSubMode(Vp8BoolWriter w, int mode, ReadOnlySpan<byte> p)
    {
        if (!w.Put(mode != Vp8Predict.DC, p[0]) || !w.Put(mode != Vp8Predict.TM, p[1]) || !w.Put(mode != Vp8Predict.V, p[2])) return;
        if (!w.Put(mode >= Vp8Predict.LD, p[3]))
        {
            if (w.Put(mode != Vp8Predict.H, p[4])) w.Put(mode != Vp8Predict.RD, p[5]);
        }
        else if (w.Put(mode != Vp8Predict.LD, p[6]) && w.Put(mode != Vp8Predict.VL, p[7])) w.Put(mode != Vp8Predict.HD, p[8]);
    }
}
