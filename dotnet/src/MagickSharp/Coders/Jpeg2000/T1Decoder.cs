// Ported from OpenJPEG 2.5.0 (t1.c, mqc.c, mqc_inl.h), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>
/// Decodes code blocks coded with the MQ arithmetic coder (EBCOT tier 1). An instance holds the state for one block at a
/// time and is reused.
/// </summary>
/// <remarks>
/// The flags word of a stripe column (4 samples) is the one of OpenJPEG: bits 0-17 significance of the 3 columns by 6 rows
/// around it; then for each row three bits from bit 19, the sign (CHI), "refined before" (MU) and "coded in this bit
/// plane" (PI); bits 18 and 31 are the signs above and below. Unlike there, samples are kept in stripe-column order, so
/// that a column is contiguous, and columns are entered only when one of their samples takes part in the pass.
/// </remarks>
internal sealed class T1Decoder
{
    public const int MaxSamples = 4096;
    private const uint Rows = 0x249;
    private const uint AllPi = 0x249u << 21;
    private const int ContextMag = 14, ContextAgg = 17, ContextUni = 18;

    private readonly uint[] _flags = new uint[3200];
    private readonly int[] _data = new int[MaxSamples];
    private readonly uint[] _contexts = new uint[32];
    private byte[] _bytes = new byte[4096];
    private int _width, _height;

    // State of the MQ or raw decoder between passes.
    private uint _a;
    private ulong _c;
    private int _ct, _position;

    /// <summary>A buffer for the bytes of a block of a given length, with room for the terminating markers.</summary>
    public Span<byte> Bytes(int length)
    {
        if (_bytes.Length < length + 2) _bytes = new byte[Math.Max(length + 2, _bytes.Length * 2)];
        return _bytes.AsSpan(0, length);
    }

    /// <summary>Samples in stripe-column order: for each stripe of four rows the columns, each of four samples.</summary>
    public ReadOnlySpan<int> Data => _data.AsSpan(0, _width * (_height + 3 & ~3));

    /// <summary>Prepares zero samples for a block that another decoder fills in.</summary>
    public Span<int> Begin(int width, int height)
    {
        (_width, _height) = (width, height);
        Span<int> data = _data.AsSpan(0, width * (height + 3 & ~3));
        data.Clear();
        return data;
    }

    private void ResetContexts()
    {
        Span<uint> contexts = _contexts;
        contexts.Fill(T1Tables.MqStates[0]);
        contexts[ContextUni] = T1Tables.MqStates[46 << 1];
        contexts[ContextAgg] = T1Tables.MqStates[3 << 1];
        contexts[0] = T1Tables.MqStates[4 << 1];
    }

    /// <summary>opj_t1_decode_cblk() for the bytes placed in <see cref="Bytes"/>.</summary>
    public void Decode(int width, int height, int orientation, int roiShift, int bitPlanes, int style,
        ReadOnlySpan<BlockSegment> segments)
    {
        Begin(width, height);
        int stride = width + 2, stripes = height + 3 >> 2;
        int plane = unchecked(roiShift + bitPlanes);
        if (plane >= 31) throw J2k.Error("unsupported number of bit planes");
        _flags.AsSpan(0, stride * (stripes + 2)).Clear();
        ResetContexts();
        int pass = 2, start = 0;
        bool vsc = (style & J2k.BlockVsc) != 0;
        ReadOnlySpan<byte> zero = T1Tables.ZeroContexts.Slice(orientation << 9, 512);
        foreach (ref readonly BlockSegment segment in segments)
        {
            bool raw = plane <= bitPlanes - 4 && pass < 2 && (style & J2k.BlockLazy) != 0;
            int length = segment.Length;
            // Two FF bytes behind a segment stop the byte input there; they overlay the next one while this is decoded.
            Span<byte> source = _bytes.AsSpan(start, length + 2);
            (byte s0, byte s1) = (source[length], source[length + 1]);
            source[length] = source[length + 1] = 0xFF;
            if (raw) (_c, _ct, _position) = (0, 0, 0); else InitMq(source, length);
            for (int n = 0; n < segment.RealPasses && plane >= 1; n++)
            {
                switch (pass)
                {
                    case 0 when raw: SignificanceRaw(source, plane, vsc); break;
                    case 0: Significance(source, zero, plane, vsc); break;
                    case 1 when raw: RefinementRaw(source, plane); break;
                    case 1: Refinement(source, plane); break;
                    default: Cleanup(source, zero, plane, vsc, (style & J2k.BlockSegSym) != 0); break;
                }
                if ((style & J2k.BlockReset) != 0 && !raw) ResetContexts();
                if (++pass == 3)
                {
                    pass = 0;
                    plane--;
                }
            }
            (source[length], source[length + 1]) = (s0, s1);
            start += length;
        }
    }

    private void InitMq(ReadOnlySpan<byte> source, int length)
    {
        uint c = length == 0 ? 0xFFu << 16 : (uint)source[0] << 16;
        Input input = Fill(source, 0, 0);
        (_a, _c, _ct, _position) = (0x8000, ((ulong)c << 32) + input.Add << 7, input.Bits - 7, input.Advance);
    }

    /// <summary>What to add to C, how many bits that is, and how far the position advances.</summary>
    private readonly record struct Input(ulong Add, int Bits, int Advance);

    /// <summary>
    /// Fetches as many bytes as fit behind the bits that C still has. Returns values rather than changing references, so
    /// that the state of the decoder stays in registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Input Fill(ReadOnlySpan<byte> source, int position, int bits)
    {
        ulong add = 0;
        int start = position, had = bits;
        while (bits <= 32)
        {
            uint next = source[position + 1];
            if (source[position] != 0xFF)
            {
                add += (ulong)next << 40 - bits;
                bits += 8;
                position++;
            }
            else if (next > 0x8F)
            {
                // The end of the code: ones forever.
                add += 0xFF00ul << 32 - bits;
                bits += 8;
            }
            else
            {
                // The top bit adds to the last one of the byte before, which must have been used by then.
                if (next >= 0x80 && bits > 0) break;
                add += (ulong)next << 41 - bits;
                bits += 7;
                position++;
            }
        }
        return new Input(add, bits - had, position - start);
    }

    /// <summary>
    /// One MQ decision. The context word is the entry of the state table, so that no second look-up is needed. C is the
    /// register of the standard, shifted up by 32 bits to have room for more input.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mq(ReadOnlySpan<byte> source, ref uint state, ref uint a, ref ulong c, ref int ct, ref int position)
    {
        uint s = state, qe = s >> 16, symbol = s & 1;
        a -= qe;
        if ((uint)(c >> 48) < qe)
        {
            if (a < qe) s >>= 1;
            else
            {
                symbol ^= 1;
                s >>= 8;
            }
            a = qe;
        }
        else
        {
            c -= (ulong)qe << 48;
            if ((a & 0x8000) != 0) return symbol;
            if (a >= qe) s >>= 1;
            else
            {
                symbol ^= 1;
                s >>= 8;
            }
        }
        state = T1Tables.MqStates[(int)(s & 127)];
        int n = BitOperations.LeadingZeroCount(a) - 16;
        a <<= n;
        while (n > ct)
        {
            c <<= ct;
            n -= ct;
            Input input = Fill(source, position, 0);
            c += input.Add;
            ct = input.Bits;
            position += input.Advance;
        }
        c <<= n;
        ct -= n;
        return symbol;
    }

    /// <summary>Samples of a column for the significance pass: insignificant, not coded yet, with a significant neighbour.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Candidates(uint flags)
    {
        uint row = flags | flags >> 1 | flags >> 2;
        return (row | row >> 6 | flags >> 3 | flags >> 5) & ~(flags >> 4) & ~(flags >> 21);
    }

    /// <summary>Index into the sign tables for the sample whose flags start at bit b (three times the row).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SignIndex(uint flags, uint left, uint right, int b)
        => flags >> b & 0xAA | left >> 19 + b & 1 | right >> 17 + b & 4 | flags >> (b == 0 ? 14 : 12 + b) & 16 | flags >> 16 + b & 64;

    /// <summary>opj_t1_update_flags(): makes a sample significant for its neighbours; returns the word of its own column.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SetSignificant(Span<uint> flags, int p, uint own, int b, uint sign, int stride, bool vsc)
    {
        flags[p - 1] |= 0x20u << b;
        flags[p + 1] |= 8u << b;
        if (b == 0)
        {
            if (!vsc)
            {
                Span<uint> north = flags.Slice(p - stride - 1, 3);
                north[0] |= 1u << 17;
                north[1] |= sign << 31 | 1u << 16;
                north[2] |= 1u << 15;
            }
        }
        else if (b == 9)
        {
            Span<uint> south = flags.Slice(p + stride - 1, 3);
            south[0] |= 4;
            south[1] |= sign << 18 | 2;
            south[2] |= 1;
        }
        return own | (sign << 19 | 0x10) << b;
    }

    /// <summary>Row in the stripe of a bit offset 0, 3, 6 or 9.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Row(int b) => b * 11 >> 5;

    private static uint RowMask(int rowsLeft) => rowsLeft >= 4 ? Rows : Rows & (1u << 3 * rowsLeft) - 1;

    [InlineArray(32)]
    private struct ContextSet
    {
        private uint _first;
    }

    private void Significance(ReadOnlySpan<byte> source, ReadOnlySpan<byte> zero, int plane, bool vsc)
    {
        int value = (int)(1u << plane | 1u << plane >> 1);
        ContextSet set = default;
        Span<uint> contexts = set;
        _contexts.CopyTo(contexts);
        uint a = _a;
        ulong c = _c;
        int ct = _ct, position = _position, width = _width, stride = width + 2;
        zero = zero[..512];
        Span<uint> flags = _flags;
        Span<int> data = _data;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = Candidates(own) & rows;
                if (todo == 0) continue;
                do
                {
                    int b = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    if (Mq(source, ref contexts[zero[(int)(own >> b & 0x1FF)] & 31], ref a, ref c, ref ct, ref position) != 0)
                    {
                        uint code = T1Tables.SignContexts[(int)SignIndex(own, flags[p - 1], flags[p + 1], b)];
                        uint sign = Mq(source, ref contexts[(int)code & 31], ref a, ref c, ref ct, ref position) ^ code >> 7;
                        data[Row(b)] = (value ^ -(int)sign) + (int)sign;
                        own = SetSignificant(flags, p, own, b, sign, stride, vsc);
                        todo = Candidates(own) & rows & unchecked((uint)(-2 << b));
                    }
                    own |= 1u << 21 + b;
                } while (todo != 0);
                flags[p] = own;
            }
        }
        contexts.CopyTo(_contexts);
        (_a, _c, _ct, _position) = (a, c, ct, position);
    }

    private void Refinement(ReadOnlySpan<byte> source, int plane)
    {
        int half = 1 << plane >> 1;
        ContextSet set = default;
        Span<uint> contexts = set;
        _contexts.CopyTo(contexts);
        uint a = _a;
        ulong c = _c;
        int ct = _ct, position = _position, width = _width, stride = width + 2;
        Span<uint> flags = _flags;
        Span<int> data = _data;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = own >> 4 & ~(own >> 21) & rows;
                if (todo == 0) continue;
                // Refining a sample does not change what the others of the column see.
                flags[p] = own | todo << 20;
                do
                {
                    int b = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    uint f = own >> b;
                    int context = (f & 1u << 20) != 0 ? ContextMag + 2 : (f & 0x1EF) != 0 ? ContextMag + 1 : ContextMag;
                    int up = -(int)Mq(source, ref contexts[context], ref a, ref c, ref ct, ref position);
                    ref int sample = ref data[Row(b)];
                    // Away from zero for a one, towards zero for a zero.
                    int direction = ~up ^ sample >> 31;
                    sample += (half ^ direction) - direction;
                } while (todo != 0);
            }
        }
        contexts.CopyTo(_contexts);
        (_a, _c, _ct, _position) = (a, c, ct, position);
    }

    private void Cleanup(ReadOnlySpan<byte> source, ReadOnlySpan<byte> zero, int plane, bool vsc, bool segSym)
    {
        int value = (int)(1u << plane | 1u << plane >> 1);
        ContextSet set = default;
        Span<uint> contexts = set;
        _contexts.CopyTo(contexts);
        uint a = _a;
        ulong c = _c;
        int ct = _ct, position = _position, width = _width, stride = width + 2;
        zero = zero[..512];
        Span<uint> flags = _flags;
        Span<int> data = _data;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = ~(own >> 4 | own >> 21) & rows;
                bool known = false;
                if (own == 0 && left >= 4)
                {
                    // Nothing around the column yet: one decision for all four, then the row of the first significant one.
                    if (Mq(source, ref contexts[ContextAgg], ref a, ref c, ref ct, ref position) == 0) continue;
                    uint run = Mq(source, ref contexts[ContextUni], ref a, ref c, ref ct, ref position) << 1;
                    run |= Mq(source, ref contexts[ContextUni], ref a, ref c, ref ct, ref position);
                    todo = todo >> (int)run * 3 << (int)run * 3;
                    known = true;
                }
                while (todo != 0)
                {
                    int b = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    if (known || Mq(source, ref contexts[zero[(int)(own >> b & 0x1FF)] & 31], ref a, ref c, ref ct, ref position) != 0)
                    {
                        known = false;
                        uint code = T1Tables.SignContexts[(int)SignIndex(own, flags[p - 1], flags[p + 1], b)];
                        uint sign = Mq(source, ref contexts[(int)code & 31], ref a, ref c, ref ct, ref position) ^ code >> 7;
                        data[Row(b)] = (value ^ -(int)sign) + (int)sign;
                        own = SetSignificant(flags, p, own, b, sign, stride, vsc);
                    }
                }
                flags[p] = own & ~AllPi;
            }
        }
        if (segSym)
            for (int i = 0; i < 4; i++) Mq(source, ref contexts[ContextUni], ref a, ref c, ref ct, ref position);
        contexts.CopyTo(_contexts);
        (_a, _c, _ct, _position) = (a, c, ct, position);
    }

    /// <summary>opj_mqc_raw_decode().</summary>
    private uint RawBit(ReadOnlySpan<byte> source)
    {
        if (_ct == 0)
        {
            uint next = source[_position];
            if (_c == 0xFF && next > 0x8F) _ct = 8;
            else
            {
                _ct = _c == 0xFF ? 7 : 8;
                _c = next;
                _position++;
            }
        }
        _ct--;
        return (uint)(_c >> _ct) & 1;
    }

    private void SignificanceRaw(ReadOnlySpan<byte> source, int plane, bool vsc)
    {
        int value = (int)(1u << plane | 1u << plane >> 1), width = _width, stride = width + 2;
        Span<uint> flags = _flags;
        Span<int> data = _data;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = Candidates(own) & rows;
                if (todo == 0) continue;
                do
                {
                    int b = BitOperations.TrailingZeroCount(todo);
                    todo &= todo - 1;
                    if (RawBit(source) != 0)
                    {
                        uint sign = RawBit(source);
                        data[Row(b)] = sign != 0 ? -value : value;
                        own = SetSignificant(flags, p, own, b, sign, stride, vsc);
                        todo = Candidates(own) & rows & unchecked((uint)(-2 << b));
                    }
                    own |= 1u << 21 + b;
                } while (todo != 0);
                flags[p] = own;
            }
        }
    }

    private void RefinementRaw(ReadOnlySpan<byte> source, int plane)
    {
        int half = 1 << plane >> 1, width = _width, stride = width + 2;
        Span<uint> flags = _flags;
        Span<int> data = _data;
        for (int left = _height, p = stride + 1; left > 0; left -= 4, p += 2)
        {
            uint rows = RowMask(left);
            for (int x = 0; x < width; x++, p++, data = data[4..])
            {
                uint own = flags[p], todo = own >> 4 & ~(own >> 21) & rows;
                flags[p] = own | todo << 20;
                for (; todo != 0; todo &= todo - 1)
                {
                    ref int sample = ref data[Row(BitOperations.TrailingZeroCount(todo))];
                    sample += RawBit(source) != 0 ^ sample < 0 ? half : -half;
                }
            }
        }
    }

    /// <summary>Halves the samples (they carry one fraction bit) and stores them in rows of a plane.</summary>
    public void Store(Span<int> plane, int stride, int roiShift)
    {
        if (roiShift != 0) UnshiftRoi(roiShift);
        ReadOnlySpan<int> data = _data;
        int width = _width;
        for (int y = 0; y < _height; y += 4, data = data[(4 * width)..])
        {
            int rows = Math.Min(4, _height - y), x = 0;
            if (rows == 4 && Sse2.IsSupported)
            {
                Span<int> r0 = plane.Slice(y * stride, width), r1 = plane.Slice((y + 1) * stride, width);
                Span<int> r2 = plane.Slice((y + 2) * stride, width), r3 = plane.Slice((y + 3) * stride, width);
                for (ReadOnlySpan<int> s = data; x + 4 <= width; x += 4, s = s[16..])
                {
                    Transpose(s, out Vector128<int> a, out Vector128<int> b, out Vector128<int> c, out Vector128<int> d);
                    Half(a).CopyTo(r0[x..]);
                    Half(b).CopyTo(r1[x..]);
                    Half(c).CopyTo(r2[x..]);
                    Half(d).CopyTo(r3[x..]);
                }
            }
            for (; x < width; x++)
            for (int r = 0; r < rows; r++)
                plane[(y + r) * stride + x] = data[4 * x + r] / 2;
        }

        static Vector128<int> Half(Vector128<int> v) => v + (v >>> 31) >> 1;
    }

    /// <summary>Scales the samples and stores them in rows of a plane.</summary>
    public void Store(Span<float> plane, int stride, int roiShift, float scale)
    {
        if (roiShift != 0) UnshiftRoi(roiShift);
        ReadOnlySpan<int> data = _data;
        int width = _width;
        Vector128<float> factor = Vector128.Create(scale);
        for (int y = 0; y < _height; y += 4, data = data[(4 * width)..])
        {
            int rows = Math.Min(4, _height - y), x = 0;
            if (rows == 4 && Sse2.IsSupported)
            {
                Span<float> r0 = plane.Slice(y * stride, width), r1 = plane.Slice((y + 1) * stride, width);
                Span<float> r2 = plane.Slice((y + 2) * stride, width), r3 = plane.Slice((y + 3) * stride, width);
                for (ReadOnlySpan<int> s = data; x + 4 <= width; x += 4, s = s[16..])
                {
                    Transpose(s, out Vector128<int> a, out Vector128<int> b, out Vector128<int> c, out Vector128<int> d);
                    (Vector128.ConvertToSingle(a) * factor).CopyTo(r0[x..]);
                    (Vector128.ConvertToSingle(b) * factor).CopyTo(r1[x..]);
                    (Vector128.ConvertToSingle(c) * factor).CopyTo(r2[x..]);
                    (Vector128.ConvertToSingle(d) * factor).CopyTo(r3[x..]);
                }
            }
            for (; x < width; x++)
            for (int r = 0; r < rows; r++)
                plane[(y + r) * stride + x] = data[4 * x + r] * scale;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ReadOnlySpan<int> s, out Vector128<int> a, out Vector128<int> b, out Vector128<int> c, out Vector128<int> d)
    {
        Vector128<int> v0 = Vector128.Create(s), v1 = Vector128.Create(s[4..]), v2 = Vector128.Create(s[8..]), v3 = Vector128.Create(s[12..]);
        Vector128<long> l01 = Sse2.UnpackLow(v0, v1).AsInt64(), h01 = Sse2.UnpackHigh(v0, v1).AsInt64();
        Vector128<long> l23 = Sse2.UnpackLow(v2, v3).AsInt64(), h23 = Sse2.UnpackHigh(v2, v3).AsInt64();
        a = Sse2.UnpackLow(l01, l23).AsInt32();
        b = Sse2.UnpackHigh(l01, l23).AsInt32();
        c = Sse2.UnpackLow(h01, h23).AsInt32();
        d = Sse2.UnpackHigh(h01, h23).AsInt32();
    }

    /// <summary>Region of interest by the maxshift method: samples above the threshold go back to their place.</summary>
    private void UnshiftRoi(int shift)
    {
        Span<int> data = _data.AsSpan(0, Data.Length);
        if (shift >= 31)
        {
            data.Clear();
            return;
        }
        int threshold = 1 << shift;
        foreach (ref int v in data)
        {
            int magnitude = v < 0 ? -v : v;
            if (magnitude >= threshold) v = v < 0 ? -(magnitude >> shift) : magnitude >> shift;
        }
    }
}
