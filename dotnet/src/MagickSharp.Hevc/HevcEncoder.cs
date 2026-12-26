using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.ExceptionServices;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>Encodes a picture as one I slice with a wavefront substream per row of CTUs.</summary>
internal static class HevcEncoder
{
    public static EncodedPicture Encode(YuvPicture source, HeifEncodeOptions options)
    {
        // The quality as the original hands it to its encoder: a constant rate factor of (100 - quality) / 2, which lies about 3
        // above the QP of the slice there.
        int quality = options.Quality <= 0 ? 50 : options.Quality;
        double rate = (100 - quality) / 2.0;
        int qp = options.Lossless ? 4 : (int)Math.Round(rate);
        int sliceQp = options.Lossless ? 4 : Math.Clamp(qp - 3, 0, 51);
        using EncoderPicture picture = new(source, qp, options.Lossless, !options.Lossless);
        byte[][] sets = [VideoParameters(picture), SequenceParametersOf(picture, options.Color), PictureParametersOf(picture)];
        byte[] data = Slice(picture, sliceQp);
        int width = source.Width + picture.ShiftX & ~picture.ShiftX, height = source.Height + picture.ShiftY & ~picture.ShiftY;
        return new(Configuration(picture, sets), data, width, height);
    }

    private sealed class Row : IDisposable
    {
        public CabacEncoder Cabac = new();
        public readonly byte[] Contexts = new byte[HevcTables.ContextCount];
        public int Done;
        public void Dispose() => Cabac.Dispose();
    }

    private static byte[] Slice(EncoderPicture picture, int sliceQp)
    {
        Row[] rows = new Row[picture.HeightInCtbs];
        try
        {
            for (int i = 0; i < rows.Length; i++) rows[i] = new();
            int next = 0;
            ExceptionDispatchInfo? failure = null;
            void Work()
            {
                try
                {
                    CtuEncoder encoder = new(picture);
                    while (Volatile.Read(ref failure) is null)
                    {
                        // Rows are taken from the top, so the one above is always finished or in work.
                        int row = Interlocked.Increment(ref next) - 1;
                        if (row >= rows.Length || !EncodeRow(picture, encoder, rows, row, sliceQp, ref failure)) return;
                    }
                }
                catch (Exception e) { Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(e), null); }
            }
            // A wavefront keeps no more threads busy than half its width.
            int threads = Math.Min(Math.Min(rows.Length, picture.WidthInCtbs + 1 >> 1), RowParallel.ThreadCount(rows.Length, (long)picture.Width << EncoderPicture.CtbLog2 + 8));
            if (threads <= 1) Work();
            else Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ => Work());
            failure?.Throw();
            return Assemble(picture, rows, sliceQp);
        }
        finally { foreach (Row? r in rows) r?.Dispose(); }
    }

    private static bool EncodeRow(EncoderPicture picture, CtuEncoder encoder, Row[] rows, int row, int sliceQp, ref ExceptionDispatchInfo? failure)
    {
        Row own = rows[row];
        int width = picture.WidthInCtbs, previousQp = sliceQp;
        for (int column = 0; column < width; column++)
        {
            Cancellation.Check();
            if (row > 0)
            {
                int needed = Math.Min(column + 2, width);
                SpinWait spin = default;
                while (Volatile.Read(ref rows[row - 1].Done) < needed)
                {
                    if (Volatile.Read(ref failure) is not null) return false;
                    spin.SpinOnce(sleep1Threshold: -1);
                }
            }
            if (column == 0)
            {
                if (row > 0 && width > 1) rows[row - 1].Contexts.CopyTo(encoder.Contexts, 0);
                else
                {
                    ReadOnlySpan<byte> values = HevcTables.InitValues;
                    for (int i = 0; i < encoder.Contexts.Length; i++) encoder.Contexts[i] = SubstreamDecoder.InitialState(values[i], sliceQp);
                }
            }
            encoder.Decide(column, row);
            if (encoder.Write(ref own.Cabac, encoder.Qp - previousQp)) previousQp = encoder.Qp;
            if (column == 1) encoder.Contexts.CopyTo(own.Contexts, 0);
            bool last = column == width - 1 && row == rows.Length - 1;
            own.Cabac.Terminate(last ? 1 : 0);
            if (column == width - 1 && !last) own.Cabac.Terminate(1);
            Volatile.Write(ref own.Done, column + 1);
        }
        return true;
    }

    /// <summary>The NAL unit of the slice behind its length.</summary>
    private static byte[] Assemble(EncoderPicture picture, Row[] rows, int sliceQp)
    {
        // Entry points count the bytes that prevent start codes. Substreams end with a byte that is not 0, so each can be
        // escaped on its own.
        int[] sizes = new int[rows.Length];
        long total = 0;
        int largest = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            ReadOnlySpan<byte> d = rows[i].Cabac.Written;
            total += sizes[i] = d.Length + CountEscapes(d);
            if (i < rows.Length - 1) largest = Math.Max(largest, sizes[i]);
        }
        BitWriter header = new();
        header.Bits(1, 1); // first_slice_segment_in_pic_flag
        header.Bits(0, 1); // no_output_of_prior_pics_flag
        header.Unsigned(0);
        header.Unsigned(2); // I
        if (picture.Sao)
        {
            header.Bits(1, 1);
            if (picture.Components > 1) header.Bits(1, 1);
        }
        header.Signed(sliceQp - 26);
        header.Unsigned((uint)(rows.Length - 1));
        if (rows.Length > 1)
        {
            int bits = 32 - BitOperations.LeadingZeroCount((uint)(largest - 1) | 1);
            header.Unsigned((uint)(bits - 1));
            for (int i = 0; i < rows.Length - 1; i++) header.Bits((uint)(sizes[i] - 1), bits);
        }
        byte[] head = Unit(19, header);
        long length = head.Length + total;
        if (length + 4 > Array.MaxLength) throw new MagickException("image is too large");
        byte[] data = new byte[4 + length];
        BinaryPrimitives.WriteInt32BigEndian(data, (int)length);
        head.CopyTo(data, 4);
        int at = 4 + head.Length;
        foreach (Row r in rows) at += Escape(r.Cabac.Written, data.AsSpan(at));
        return data;
    }

    private static int CountEscapes(ReadOnlySpan<byte> data)
    {
        int count = 0, at;
        while ((at = data.IndexOf((ReadOnlySpan<byte>)[0, 0])) >= 0 && at + 2 < data.Length)
        {
            if (data[at + 2] > 3) { data = data[(at + 1)..]; continue; }
            count++;
            data = data[(at + 2)..];
        }
        return count;
    }

    /// <summary>Puts a 3 after two zeros where a byte up to 3 follows (7.4.2).</summary>
    private static int Escape(ReadOnlySpan<byte> data, Span<byte> target)
    {
        int length = 0, at;
        while ((at = data.IndexOf((ReadOnlySpan<byte>)[0, 0])) >= 0 && at + 2 < data.Length)
        {
            bool needed = data[at + 2] <= 3;
            int take = needed ? at + 2 : at + 1;
            data[..take].CopyTo(target[length..]);
            length += take;
            if (needed) target[length++] = 3;
            data = data[take..];
        }
        data.CopyTo(target[length..]);
        return length + data.Length;
    }

    private static byte[] Unit(int type, BitWriter content)
    {
        ReadOnlySpan<byte> d = content.Finish();
        byte[] unit = new byte[2 + d.Length + CountEscapes(d)];
        (unit[0], unit[1]) = ((byte)(type << 1), 1);
        Escape(d, unit.AsSpan(2));
        return unit;
    }

    /// <summary>Most significant bit first, with the codes of clause 9.2.</summary>
    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private uint _current;
        private int _count;

        public void Bits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _current = _current << 1 | value >> i & 1;
                if (++_count < 8) continue;
                _bytes.Add((byte)_current);
                (_current, _count) = (0, 0);
            }
        }

        public void Unsigned(uint value)
        {
            int length = BitOperations.Log2(value + 1);
            Bits(0, length);
            Bits(value + 1, length + 1);
        }

        public void Signed(int value) => Unsigned(value > 0 ? (uint)(2 * value - 1) : (uint)(-2 * value));

        /// <summary>A 1, and zeros up to the end of the byte.</summary>
        public byte[] Finish()
        {
            Bits(1, 1);
            while (_count != 0) Bits(0, 1);
            return [.. _bytes];
        }
    }

    /// <summary>general_profile_space to general_level_idc (7.3.3): 12 bytes.</summary>
    private static byte[] Profile(EncoderPicture p)
    {
        ChromaFormat chroma = p.Source.Chroma;
        byte[] b = new byte[12];
        uint compatible;
        if (chroma == ChromaFormat.Yuv420 && p.Depth <= 10)
        {
            // Main Still Picture, which is Main and Main 10 as well; or Main 10.
            b[0] = (byte)(p.Depth == 8 ? 3 : 2);
            compatible = p.Depth == 8 ? 0b0111u << 28 : 0b0010u << 28;
            b[5] = 0x90;
        }
        else
        {
            // Format range extensions: the flags say which profile (table A.2).
            b[0] = 4;
            compatible = 1u << 31 - 4;
            bool still = p.Depth == 8, mono = chroma == ChromaFormat.Monochrome;
            int flags = 0b1001 << 9;
            flags |= (p.Depth <= 12 ? 256 : 0) | (p.Depth <= 10 ? 128 : 0) | (p.Depth <= 8 ? 64 : 0);
            if (!still) flags |= (chroma <= ChromaFormat.Yuv422 ? 32 : 0) | (chroma <= ChromaFormat.Yuv420 ? 16 : 0) | (mono ? 8 : 0);
            // Intra only; one picture only; the lower bit rate.
            flags |= mono && !still ? 1 : still ? 4 | 2 | 1 : 4 | 1;
            (b[5], b[6]) = ((byte)(flags >> 5), (byte)(flags << 3));
        }
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), compatible);
        b[11] = Level(p.Width, p.Height);
        return b;
    }

    /// <summary>The lowest level for a picture size (table A.8), or 8.5 for no limit.</summary>
    private static byte Level(int width, int height)
    {
        ReadOnlySpan<int> sizes = [36864, 122880, 245760, 552960, 983040, 2228224, 8912896, 35651584], levels = [30, 60, 63, 90, 93, 120, 150, 180];
        for (int i = 0; i < sizes.Length; i++)
        {
            long limit = 8L * sizes[i];
            if ((long)width * height <= sizes[i] && (long)width * width <= limit && (long)height * height <= limit) return (byte)levels[i];
        }
        return 255;
    }

    private static byte[] VideoParameters(EncoderPicture p)
    {
        BitWriter w = new();
        w.Bits(0, 4);
        w.Bits(3, 2);
        w.Bits(0, 6);
        w.Bits(0, 3);
        w.Bits(1, 1);
        w.Bits(0xffff, 16);
        foreach (byte b in Profile(p)) w.Bits(b, 8);
        w.Bits(1, 1); // sub_layer_ordering_info_present_flag
        w.Unsigned(0);
        w.Unsigned(0);
        w.Unsigned(0);
        w.Bits(0, 6);
        w.Unsigned(0);
        w.Bits(0, 1); // no timing
        w.Bits(0, 1); // no extension
        return Unit(32, w);
    }

    private static byte[] SequenceParametersOf(EncoderPicture p, NclxColor color)
    {
        YuvPicture s = p.Source;
        BitWriter w = new();
        w.Bits(0, 4);
        w.Bits(0, 3);
        w.Bits(1, 1);
        foreach (byte b in Profile(p)) w.Bits(b, 8);
        w.Unsigned(0);
        w.Unsigned((uint)s.Chroma);
        if (s.Chroma == ChromaFormat.Yuv444) w.Bits(0, 1);
        w.Unsigned((uint)p.Width);
        w.Unsigned((uint)p.Height);
        // The conformance window is in units of chroma samples.
        int right = p.Width - s.Width >> p.ShiftX, bottom = p.Height - s.Height >> p.ShiftY;
        w.Bits((right | bottom) != 0 ? 1u : 0, 1);
        if ((right | bottom) != 0)
        {
            w.Unsigned(0);
            w.Unsigned((uint)right);
            w.Unsigned(0);
            w.Unsigned((uint)bottom);
        }
        w.Unsigned((uint)(p.Depth - 8));
        w.Unsigned((uint)(p.Depth - 8));
        w.Unsigned(4); // log2_max_pic_order_cnt_lsb_minus4
        w.Bits(1, 1);
        w.Unsigned(0);
        w.Unsigned(0);
        w.Unsigned(0);
        w.Unsigned(0); // smallest coding block 8
        w.Unsigned(EncoderPicture.CtbLog2 - 3);
        w.Unsigned(0); // smallest transform block 4
        w.Unsigned(3); // largest 32
        w.Unsigned(0);
        w.Unsigned(0);
        w.Bits(0, 1); // no scaling lists
        w.Bits(0, 1); // no asymmetric partitions
        w.Bits(p.Sao ? 1u : 0, 1);
        w.Bits(0, 1); // no PCM
        w.Unsigned(0); // no reference picture sets
        w.Bits(0, 1);
        w.Bits(0, 1);
        w.Bits(1, 1); // strong_intra_smoothing_enabled_flag
        w.Bits(1, 1); // VUI
        w.Bits(0, 1);
        w.Bits(0, 1);
        w.Bits(1, 1); // video_signal_type_present_flag
        w.Bits(5, 3);
        w.Bits(color.FullRange ? 1u : 0, 1);
        w.Bits(1, 1);
        w.Bits((uint)color.Primaries, 8);
        w.Bits((uint)color.Transfer, 8);
        w.Bits((uint)color.Matrix, 8);
        // Chroma location, neutral chroma, field sequence, frame field information, display window, timing, restrictions.
        w.Bits(0, 7);
        w.Bits(0, 1); // no extension
        return Unit(33, w);
    }

    private static byte[] PictureParametersOf(EncoderPicture p)
    {
        BitWriter w = new();
        w.Unsigned(0);
        w.Unsigned(0);
        w.Bits(0, 1); // dependent_slice_segments_enabled_flag
        w.Bits(0, 1);
        w.Bits(0, 3);
        w.Bits(p.Lossless ? 0u : 1, 1); // sign_data_hiding_enabled_flag
        w.Bits(0, 1);
        w.Unsigned(0);
        w.Unsigned(0);
        w.Signed(0);
        w.Bits(0, 1); // constrained_intra_pred_flag
        w.Bits(0, 1); // transform_skip_enabled_flag
        w.Bits(p.Adaptive ? 1u : 0, 1);
        if (p.Adaptive) w.Unsigned(0);
        w.Signed(p.ChromaQpOffset);
        w.Signed(p.ChromaQpOffset);
        w.Bits(0, 1);
        w.Bits(0, 2);
        w.Bits(p.Lossless ? 1u : 0, 1); // transquant_bypass_enabled_flag
        w.Bits(0, 1); // no tiles
        w.Bits(1, 1); // entropy_coding_sync_enabled_flag
        w.Bits(0, 1); // pps_loop_filter_across_slices_enabled_flag
        w.Bits(p.Lossless ? 1u : 0, 1);
        if (p.Lossless)
        {
            w.Bits(0, 1);
            w.Bits(1, 1); // pps_deblocking_filter_disabled_flag
        }
        w.Bits(0, 1);
        w.Bits(0, 1);
        w.Unsigned(0);
        w.Bits(0, 1);
        w.Bits(0, 1);
        return Unit(34, w);
    }

    /// <summary>HEVCDecoderConfigurationRecord.</summary>
    private static byte[] Configuration(EncoderPicture p, byte[][] sets)
    {
        byte[] c = new byte[23 + sets.Sum(static s => 5 + s.Length)];
        c[0] = 1;
        Profile(p).CopyTo(c, 1);
        c[13] = 0xf0;
        // Wavefronts.
        c[15] = 0xfc | 3;
        c[16] = (byte)(0xfc | (int)p.Source.Chroma);
        c[17] = c[18] = (byte)(0xf8 | p.Depth - 8);
        // One temporal layer, lengths of four bytes.
        c[21] = 1 << 3 | 1 << 2 | 3;
        c[22] = (byte)sets.Length;
        int at = 23;
        for (int i = 0; i < sets.Length; i++)
        {
            c[at] = (byte)(0x80 | 32 + i);
            c[at + 2] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(at + 3), (ushort)sets[i].Length);
            sets[i].CopyTo(c, at + 5);
            at += 5 + sets[i].Length;
        }
        return c;
    }
}
