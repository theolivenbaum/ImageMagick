// Coefficient syntax of AV1, after dav1d's recon_tmpl.c (BSD 2-Clause), see licenses/dav1d.txt.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Av1;

internal sealed partial class Av1TileParser
{
    /// <summary>Magnitudes of the block being read (low 6 bits; min(3, magnitude) in the high 2), with room to look ahead.</summary>
    private readonly byte[] _magnitudes = new byte[1024 + 80];
    /// <summary>Non-zero coefficients in the order they are read: magnitude above the 10 bits of the position.</summary>
    private readonly ushort[] _nonZero = new ushort[1024];

    /// <summary>Transform blocks of a block, in chunks of 64x64: luma, U, V.</summary>
    private void ParseResidual(ref Av1Block b, int segment, int x, int y, int w4, int h4, int mode)
    {
        Av1Frame f = _frame;
        int sx = f.Sx, sy = f.Sy, ax = x - _columnStart, ly = y & 31;
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(b.Tx * 8, 2), u = Av1Tables.TransformInfo.Slice(b.UvTx * 8, 2);
        int tw = t[0], th = t[1], uw = u[0], uh = u[1], cw4 = w4 + sx >> sx, ch4 = h4 + sy >> sy;
        for (int cy = 0; cy < h4; cy += 16)
            for (int cx = 0; cx < w4; cx += 16)
            {
                int endX = Math.Min(w4, cx + 16), endY = Math.Min(h4, cy + 16);
                for (int i = cy; i < endY; i += th)
                    for (int k = cx; k < endX; k += tw)
                        if (b.BlockCopy) ParseSplitTransform(in b, segment, b.Tx, 0, k / tw, i / th, x, y, k, i);
                        else ParseTransform(in b, segment, 0, b.Tx, mode, k, i, ax + k, ly + i, w4 - k, h4 - i);
                if (!b.HasChroma) continue;
                int cEndX = Math.Min(cw4, cx + 16 >> sx), cEndY = Math.Min(ch4, cy + 16 >> sy);
                for (int p = 1; p < 3; p++)
                    for (int i = cy >> sy; i < cEndY; i += uh)
                        for (int k = cx >> sx; k < cEndX; k += uw)
                            ParseTransform(in b, segment, p, b.UvTx, b.BlockCopy
                                ? _txTypes[(ly + (i << sy)) * 32 + ((x & 31) + (k << sx))] : b.UvMode, k, i,
                                (ax >> sx) + k, (ly >> sy) + i, cw4 - k, ch4 - i);
            }
    }

    private void ParseSplitTransform(in Av1Block b, int segment, int tx, int depth, int nx, int ny, int x, int y, int k, int i)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int w = t[0], h = t[1];
        if (depth < 2 && ((depth == 0 ? _split0 : _split1) >> (ny * 4 + nx) & 1) != 0 && ny < 4)
        {
            int sub = t[6], sw = Av1Tables.TransformInfo[sub * 8], sh = Av1Tables.TransformInfo[sub * 8 + 1];
            bool right = w >= h && x + k + sw < _frame.Width4, below = h >= w && y + i + sh < _frame.Height4;
            ParseSplitTransform(in b, segment, sub, depth + 1, nx * 2, ny * 2, x, y, k, i);
            if (right) ParseSplitTransform(in b, segment, sub, depth + 1, nx * 2 + 1, ny * 2, x, y, k + sw, i);
            if (!below) return;
            ParseSplitTransform(in b, segment, sub, depth + 1, nx * 2, ny * 2 + 1, x, y, k, i + sh);
            if (right) ParseSplitTransform(in b, segment, sub, depth + 1, nx * 2 + 1, ny * 2 + 1, x, y, k + sw, i + sh);
            return;
        }
        int type = ParseTransform(in b, segment, 0, tx, 0, k, i, x - _columnStart + k, (y & 31) + i,
            _frame.Width4 - x - k, _frame.Height4 - y - i);
        for (int r = 0; r < h; r++) _txTypes.AsSpan(((y & 31) + i + r) * 32 + (x & 31) + k, w).Fill((byte)type);
    }

    /// <summary>
    /// Reads one transform block, appends it to the stream and updates the contexts. <paramref name="mode"/> is the luma or
    /// chroma mode, for the chroma of a copied block the transform type of its luma. Returns the transform type.
    /// </summary>
    private int ParseTransform(in Av1Block b, int segment, int plane, int tx, int mode, int k, int i, int at, int leftAt, int visibleW,
        int visibleH)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        Span<byte> above = _above.Levels[plane].AsSpan(at, t[0]), left = _left.Levels[plane].AsSpan(leftAt, t[1]);
        int type = ReadCoefficients(in b, segment, plane, tx, mode, above, left, out int level, k, i);
        if (visibleW < above.Length)
        {
            above[visibleW..].Fill(0x40);
            above = above[..visibleW];
        }
        if (visibleH < left.Length)
        {
            left[visibleH..].Fill(0x40);
            left = left[..visibleH];
        }
        above.Fill((byte)level);
        left.Fill((byte)level);
        return type;
    }

    private int SkipContext(in Av1Block b, int plane, ReadOnlySpan<byte> t, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        int lw = Av1Tables.BlockDimensions[b.Size * 4 + 2], lh = Av1Tables.BlockDimensions[b.Size * 4 + 3];
        if (plane != 0)
        {
            if (lw != 0) lw -= _frame.Sx;
            if (lh != 0) lh -= _frame.Sy;
            return 7 + (lw > t[2] || lh > t[3] ? 3 : 0) + (above.ContainsAnyExcept((byte)0x40) ? 1 : 0)
                + (left.ContainsAnyExcept((byte)0x40) ? 1 : 0);
        }
        if (lw == t[2] && lh == t[3]) return 0;
        int a = 0, l = 0;
        foreach (byte v in above) a |= v;
        foreach (byte v in left) l |= v;
        return Av1Tables.SkipContexts[Math.Min(a & 0x3F, 4) * 5 + Math.Min(l & 0x3F, 4)];
    }

    private static int DcSignContext(ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        int s = -above.Length - left.Length;
        foreach (byte v in above) s += v >> 6;
        foreach (byte v in left) s += v >> 6;
        return s == 0 ? 0 : s < 0 ? 1 : 2;
    }

    private int ReadType(in Av1Block b, int segment, int plane, int tx, int mode)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int min = t[4], max = t[5];
        if (_header.SegmentLossless[segment]) return TxType.WalshHadamard;
        if (max + (b.BlockCopy ? 0 : 1) >= 4) return TxType.DctDct;
        if (plane != 0)
        {
            if (!b.BlockCopy) return Av1Tables.TxTypeFromUvMode[mode];
            if (max == 3) return mode == TxType.Identity ? mode : TxType.DctDct;
            return min == 2 && mode is (TxType.HFlipAdst or TxType.VFlipAdst or TxType.HAdst or TxType.VAdst)
                ? TxType.DctDct : mode;
        }
        if (_header.SegmentQ[segment] == 0) return TxType.DctDct;
        ReadOnlySpan<byte> sets = Av1Tables.TxTypesPerSet;
        if (!b.BlockCopy)
            return _header.ReducedTransformSet || min == 2
                ? sets[Symbol8(Av1Cdf.TxTypeIntra2 + (min * 13 + mode) * 8, 4)]
                : sets[5 + Symbol8(Av1Cdf.TxTypeIntra1 + (min * 13 + mode) * 8, 6)];
        if (_header.ReducedTransformSet || max == 3)
            return Flag(Av1Cdf.TxTypeInter3 + min * 2) ? TxType.DctDct : TxType.Identity;
        return min == 2 ? sets[12 + Symbol16(Av1Cdf.TxTypeInter2, 11)] : sets[24 + Symbol16(Av1Cdf.TxTypeInter1 + min * 16, 15)];
    }

    private int Golomb()
    {
        int length = 0;
        while (Bit() == 0 && length < 32) length++;
        uint v = 1;
        while (length-- > 0) v = v << 1 | (uint)Bit();
        return (int)((v - 1 + 15) & 0xFFFFF);
    }

    private int ReadCoefficients(in Av1Block b, int segment, int plane, int tx, int mode, ReadOnlySpan<byte> above,
        ReadOnlySpan<byte> left, out int level, int k, int i)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int size = t[7], chroma = plane == 0 ? 0 : 1;
        uint header = (uint)tx << 16 | (uint)k << 21 | (uint)i << 26;
        Av1BlockList list = _list;
        list.Reserve(1025);
        ref uint start = ref list.Stream[list.StreamLength++];
        if (Flag(Av1Cdf.CoefSkip + (size * 13 + SkipContext(in b, plane, t, above, left)) * 2))
        {
            start = header;
            level = 0x40;
            return _header.SegmentLossless[segment] ? TxType.WalshHadamard : TxType.DctDct;
        }
        int type = ReadType(in b, segment, plane, tx, mode), kind = Av1Tables.TxTypeClass[type], oneD = kind != 0 ? 1 : 0;

        int area = Math.Min((int)t[2], 3) + Math.Min((int)t[3], 3), last = area switch
        {
            0 => Symbol8(Av1Cdf.EobBin16 + (chroma * 2 + oneD) * 8, 4),
            1 => Symbol8(Av1Cdf.EobBin32 + (chroma * 2 + oneD) * 8, 5),
            2 => Symbol8(Av1Cdf.EobBin64 + (chroma * 2 + oneD) * 8, 6),
            3 => Symbol8(Av1Cdf.EobBin128 + (chroma * 2 + oneD) * 8, 7),
            4 => Symbol16(Av1Cdf.EobBin256 + (chroma * 2 + oneD) * 16, 8),
            5 => Symbol16(Av1Cdf.EobBin512 + chroma * 16, 9),
            _ => Symbol16(Av1Cdf.EobBin1024 + chroma * 16, 10),
        };
        if (last > 1)
        {
            int high = Flag(Av1Cdf.EobHighBit + ((size * 2 + chroma) * 11 + last) * 2) ? 3 : 2;
            last = high << (last - 2) | Literal(last - 2);
        }

        int count = ReadMagnitudes(tx, t, kind, last, chroma);

        // Signs and what exceeds the coded magnitudes, from the lowest frequency on.
        ReadOnlySpan<ushort> found = _nonZero.AsSpan(0, count);
        Span<uint> output = list.Stream.AsSpan(list.StreamLength, count);
        list.StreamLength += count;
        ReadOnlySpan<byte> matrix = type < TxType.Identity && _frame.QuantizerMatrices[plane] is { } all ? all[tx] : default;
        int shift = Math.Max(0, size - 2), most = (128 << _frame.Sequence.BitDepth) - 1, sum = 0;
        int dc = _dequant[segment * 6 + plane * 2], ac = _dequant[segment * 6 + plane * 2 + 1];
        level = 0x40;
        for (int n = 0; n < output.Length; n++)
        {
            int v = found[count - 1 - n], position = v & 0x3FF, step = position == 0 ? dc : ac;
            v >>= 10;
            int negative;
            if (position == 0)
            {
                negative = Flag(Av1Cdf.DcSign + (chroma * 3 + DcSignContext(above, left)) * 2) ? 1 : 0;
                level = negative != 0 ? 0 : 0x80;
            }
            else negative = Bit();
            if (v == 15) v = Golomb();
            sum += v;
            if (!matrix.IsEmpty) step = (step * matrix[position] + 16) >> 5;
            int value = Math.Min((int)((long)step * v & 0xFFFFFF) >> shift, most + negative);
            output[n] = (uint)((value ^ -negative) + negative) << 10 | (uint)position;
        }
        level |= Math.Min(sum, 63);
        start = header | (uint)type << 11 | (uint)count;
        return type;
    }

    /// <summary>
    /// Reads the magnitudes up to 15, from the last coefficient to the first, and leaves the ones that are not zero in
    /// <see cref="_nonZero"/>. Returns their number.
    /// </summary>
    private int ReadMagnitudes(int tx, ReadOnlySpan<byte> t, int kind, int last, int chroma)
    {
        ushort[] cdf = _cdf;
        int size = t[7], w = Math.Min(t[0] * 4, 32), h = Math.Min(t[1] * 4, 32);
        int endCdf = Av1Cdf.EobBaseToken + (size * 2 + chroma) * 16;
        int highCdf = Av1Cdf.BrToken + (Math.Min(size, 3) * 2 + chroma) * 84;
        int lowCdf = Av1Cdf.BaseToken + (size * 2 + chroma) * 164;
        if (last == 0)
        {
            int m = 1 + Symbol4(endCdf, 2);
            if (m == 3) m = High(highCdf);
            _nonZero[0] = (ushort)(m << 10);
            return 1;
        }

        byte[] data = _data;
        int end = _end, position = _position, bits = _count;
        ulong window = _window;
        uint range = _range;
        bool adapt = _adapt;
        Span<ushort> found = _nonZero.AsSpan(0, 1024);
        int count = 0;

        // Two-dimensional transforms: the magnitudes lie like the coefficients, columns one after the other. Others:
        // rows along the transform, 16 wide.
        ReadOnlySpan<ushort> scan = default;
        ReadOnlySpan<byte> offsets = default;
        int stride = 16, logH = BitOperations.Log2((uint)h), along = kind == 1 ? logH : BitOperations.Log2((uint)w);
        if (kind == 0)
        {
            scan = Av1Tables.Scans[tx];
            offsets = Av1Tables.LoOffsets[tx];
            stride = h;
            _magnitudes.AsSpan(0, w * h + 2 * h + 2).Clear();
        }
        else _magnitudes.AsSpan(0, 16 * (Math.Max(w, h) + 2)).Clear();
        Span<byte> magnitudes = _magnitudes;

        for (int n = last; n >= 0; n--)
        {
            int at, rc, context, high, near;
            if (kind == 0)
            {
                rc = at = scan[n];
                near = magnitudes[at + 1] + magnitudes[at + stride] + magnitudes[at + stride + 1];
                int m = near + magnitudes[at + 2] + magnitudes[at + 2 * stride];
                context = n == 0 ? 0 : offsets[at] + (m > 512 ? 4 : (m + 64) >> 7);
                // Position 0 has its own contexts, those next to it (x and y at most 1) the next ones.
                high = n == 0 ? 0 : (at & ~(stride + 1)) != 0 ? 14 : 7;
            }
            else
            {
                int a = n & ((1 << along) - 1), c = n >> along;
                rc = kind == 1 ? n : a << logH | c;
                at = a * 16 + c;
                near = magnitudes[at + 16] + magnitudes[at + 1] + magnitudes[at + 2];
                int m = near + magnitudes[at + 3] + magnitudes[at + 4];
                context = 26 + (c > 1 ? 10 : c * 5) + (m > 512 ? 4 : (m + 64) >> 7);
                high = n == 0 ? 0 : c != 0 ? 14 : 7;
            }
            int symbol;
            if (n == last)
            {
                context = 1 + (n > w * h >> 3 ? 1 : 0) + (n > w * h >> 2 ? 1 : 0);
                symbol = 1 + Decode4(cdf.AsSpan(endCdf + context * 4, 4), 2, ref window, ref range, adapt);
            }
            else symbol = Decode4(cdf.AsSpan(lowCdf + context * 4, 4), 3, ref window, ref range, adapt);
            Advance(data, end, ref window, ref range, ref bits, ref position);
            if (symbol == 0) continue;
            int packed = symbol * 0x41;
            if (symbol == 3)
            {
                near &= 63;
                int c = highCdf + (high + (near > 12 ? 6 : (near + 1) >> 1)) * 4, more;
                do
                {
                    more = Decode4(cdf.AsSpan(c, 4), 3, ref window, ref range, adapt);
                    Advance(data, end, ref window, ref range, ref bits, ref position);
                    symbol += more;
                }
                while (more == 3 && symbol < 15);
                packed = symbol + 0xC0;
            }
            magnitudes[at] = (byte)packed;
            found[count++] = (ushort)(symbol << 10 | rc);
        }
        (_window, _range, _count, _position) = (window, range, bits, position);
        return count;
    }

    private int High(int cdf)
    {
        int m = 3, more;
        do m += more = Symbol4(cdf, 3);
        while (more == 3 && m < 15);
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Advance(byte[] data, int end, ref ulong window, ref uint range, ref int bits, ref int position)
    {
        int d = BitOperations.LeadingZeroCount(range) - 16;
        window <<= d;
        range <<= d;
        bits -= d;
        if (bits >= 0) return;
        window |= NextBits(data, position, end) >> (16 + bits);
        int n = ((40 - bits) >> 3) + 1;
        bits += 8 * n;
        position += n;
    }
}
