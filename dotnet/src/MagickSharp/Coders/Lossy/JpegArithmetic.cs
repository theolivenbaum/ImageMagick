using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Probability states and conditioning defaults of the arithmetic entropy coder (jaricom.c).</summary>
internal static class JpegArithmetic
{
    internal const int DcBins = 64, AcBins = 256;
    /// <summary>State with even odds that never adapts.</summary>
    internal const byte Fixed = 113;
    internal const int DefaultK = 5;

    /// <summary>Probability of the less likely symbol &lt;&lt; 16 | next state after the likely one &lt;&lt; 8 | after the other, bit 7: swap.</summary>
    internal static ReadOnlySpan<uint> States =>
    [
        0x5a1d0181, 0x2586020e, 0x11140310, 0x080b0412, 0x03d80514, 0x01da0617, 0x00e50719, 0x006f081c, 0x0036091e, 0x001a0a21,
        0x000d0b23, 0x00060c09, 0x00030d0a, 0x00010d0c, 0x5a7f0f8f, 0x3f251024, 0x2cf21126, 0x207c1227, 0x17b91328, 0x1182142a,
        0x0cef152b, 0x09a1162d, 0x072f172e, 0x055c1830, 0x04061931, 0x03031a33, 0x02401b34, 0x01b11c36, 0x01441d38, 0x00f51e39,
        0x00b71f3b, 0x008a203c, 0x0068213e, 0x004e223f, 0x003b2320, 0x002c0921, 0x5ae125a5, 0x484c2640, 0x3a0d2741, 0x2ef12843,
        0x261f2944, 0x1f332a45, 0x19a82b46, 0x15182c48, 0x11772d49, 0x0e742e4a, 0x0bfb2f4b, 0x09f8304d, 0x0861314e, 0x0706324f,
        0x05cd3330, 0x04de3432, 0x040f3532, 0x03633633, 0x02d43734, 0x025c3835, 0x01f83936, 0x01a43a37, 0x01603b38, 0x01253c39,
        0x00f63d3a, 0x00cb3e3b, 0x00ab3f3d, 0x008f203d, 0x5b1241c1, 0x4d044250, 0x412c4351, 0x37d84452, 0x2fe84553, 0x293c4654,
        0x23794756, 0x1edf4857, 0x1aa94957, 0x174e4a48, 0x14244b48, 0x119c4c4a, 0x0f6b4d4a, 0x0d514e4b, 0x0bb64f4d, 0x0a40304d,
        0x583251d0, 0x4d1c5258, 0x438e5359, 0x3bdd545a, 0x34ee555b, 0x2eae565c, 0x299a575d, 0x25164756, 0x557059d8, 0x4ca95a5f,
        0x44d95b60, 0x3e225c61, 0x38245d63, 0x32b45e63, 0x2e17565d, 0x56a860df, 0x4f466165, 0x47e56266, 0x41cf6367, 0x3c3d6468,
        0x375e5d63, 0x52316669, 0x4c0f676a, 0x4639686b, 0x415e6367, 0x56276ae9, 0x50e76b6c, 0x4b85676d, 0x55976d6e, 0x504f6b6f,
        0x5a106fee, 0x55226d70, 0x59eb6ff0, 0x5a1d7171,
    ];
}

// Arithmetic decoding: jdarith.c.
internal sealed partial class JpegDecoder
{
    private bool _arithmetic;
    private readonly byte[] _arithmeticL = new byte[16], _arithmeticU = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
    private readonly byte[] _arithmeticK = [5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5];
    private readonly byte[]?[] _dcBins = new byte[]?[16], _acBins = new byte[]?[16];
    private uint _codeValue, _interval;
    private int _codeBits;

    private void ReadConditioning()
    {
        int length = NextWord() - 2;
        for (; length > 0; length -= 2)
        {
            int index = NextByte(), value = NextByte();
            if (index >= 32) throw new MagickException($"bogus DAC index {index}");
            if (index >= 16)
            {
                _arithmeticK[index - 16] = (byte)value;
                continue;
            }
            (_arithmeticL[index], _arithmeticU[index]) = ((byte)(value & 15), (byte)(value >> 4));
            if (_arithmeticL[index] > _arithmeticU[index]) throw new MagickException($"bogus DAC value 0x{value:x}");
        }
        if (length != 0) throw new MagickException("bogus JPEG marker length");
    }

    private void StartArithmetic()
    {
        foreach (JpegComponent c in _scan)
        {
            if (!_progressive || _ss == 0 && _ah == 0)
            {
                (_dcBins[c.DcIndex & 15] ??= new byte[JpegArithmetic.DcBins]).AsSpan().Clear();
                c.LastDc = c.DcContext = 0;
            }
            if (!_progressive || _ss != 0) (_acBins[c.AcIndex & 15] ??= new byte[JpegArithmetic.AcBins]).AsSpan().Clear();
        }
        _codeValue = _interval = 0;
        _codeBits = -16;
    }

    /// <summary>The decoder registers, kept in locals by the callers.</summary>
    private ref struct ArithmeticReader(JpegDecoder d)
    {
        private readonly JpegDecoder _d = d;
        private readonly ReadOnlySpan<byte> _data = d._data.Span;
        private readonly ReadOnlySpan<uint> _states = JpegArithmetic.States;
        private uint _c = d._codeValue, _a = d._interval;
        private int _ct = d._codeBits, _position = d._position;

        internal readonly void Save() => (_d._codeValue, _d._interval, _d._codeBits, _d._position) = (_c, _a, _ct, _position);

        /// <summary>After a code that cannot be: nothing is decoded until the next restart.</summary>
        internal readonly bool Failed => _ct == -1;

        internal void Fail()
        {
            _d.Warn("corrupt JPEG data: bad arithmetic code");
            _ct = -1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private uint NextByte()
        {
            if (_d._marker != 0) return 0;
            if (_position < _data.Length - 8 && _data[_position] != 0xFF) return _data[_position++];
            _d._position = _position;
            int b = _d.NextByte();
            if (b == 0xFF)
            {
                do b = _d.NextByte(); while (b == 0xFF);
                if (b == 0) b = 0xFF;
                else (_d._marker, b) = (b, 0);
            }
            _position = _d._position;
            return (uint)b;
        }

        internal int Decode(ref byte state)
        {
            uint a = _a;
            while (a < 0x8000)
            {
                if (--_ct < 0)
                {
                    _c = _c << 8 | NextByte();
                    if ((_ct += 8) < 0 && ++_ct == 0) a = 0x8000;
                }
                a <<= 1;
            }
            int sv = state;
            uint e = _states[(sv & 0x7F) % 114], qe = e >> 16, t = a - qe;
            a = t;
            t <<= _ct;
            if (_c >= t)
            {
                _c -= t;
                if (a < qe) state = (byte)(sv & 0x80 ^ (int)(e >> 8 & 0xFF));
                else
                {
                    state = (byte)(sv & 0x80 ^ (int)(e & 0xFF));
                    sv ^= 0x80;
                }
                a = qe;
            }
            else if (a < 0x8000)
            {
                if (a < qe)
                {
                    state = (byte)(sv & 0x80 ^ (int)(e & 0xFF));
                    sv ^= 0x80;
                }
                else state = (byte)(sv & 0x80 ^ (int)(e >> 8 & 0xFF));
            }
            _a = a;
            return sv >> 7;
        }
    }

    private void DecodeArithmetic(int mcuRow, int from, int to)
    {
        ArithmeticReader r = new(this);
        bool single = _scan.Count == 1;
        for (int mcu = from; mcu < to; mcu++)
        {
            if (r.Failed && !(_progressive && _ss == 0 && _ah != 0)) break;
            foreach (ref readonly BlockPlan p in _plan.AsSpan(0, _blocksInMcu))
            {
                JpegComponent c = p.Component;
                int y = single ? mcuRow : mcuRow * c.V + p.Y, x = single ? mcu : mcu * c.H + p.X;
                Span<short> block = c.Coefficients.AsSpan((y * c.BlockStride + x) * 64, 64);
                bool good = true;
                if (!_progressive)
                {
                    good = DecodeDc(ref r, c);
                    if (good) block[0] = (short)c.LastDc;
                    good = good && DecodeAc(ref r, block, _acBins[c.AcIndex & 15]!, 1, 63, 0, _arithmeticK[c.AcIndex & 15]);
                }
                else if (_ss != 0)
                {
                    byte[] bins = _acBins[c.AcIndex & 15]!;
                    good = _ah == 0 ? DecodeAc(ref r, block, bins, _ss, _se, _al, _arithmeticK[c.AcIndex & 15]) : RefineAc(ref r, block, bins);
                }
                else if (_ah == 0)
                {
                    good = DecodeDc(ref r, c);
                    if (good) block[0] = (short)(c.LastDc << _al);
                }
                else
                {
                    byte even = JpegArithmetic.Fixed;
                    if (r.Decode(ref even) != 0) block[0] |= (short)(1 << _al);
                }
                if (good) continue;
                r.Fail();
                break;
            }
        }
        r.Save();
    }

    private bool DecodeDc(ref ArithmeticReader r, JpegComponent c)
    {
        int table = c.DcIndex & 15;
        Span<byte> bins = _dcBins[table].AsSpan(0, JpegArithmetic.DcBins);
        int at = c.DcContext;
        if (r.Decode(ref bins[at]) == 0)
        {
            c.DcContext = 0;
            return true;
        }
        int sign = r.Decode(ref bins[at + 1]);
        at += 2 + sign;
        int m = r.Decode(ref bins[at]);
        if (m != 0)
            for (at = 20; r.Decode(ref bins[at]) != 0; at++)
                if ((m <<= 1) == 0x8000) return false;
        c.DcContext = m < 1 << _arithmeticL[table] >> 1 ? 0 : (m > 1 << _arithmeticU[table] >> 1 ? 12 : 4) + sign * 4;
        int v = Magnitude(ref r, ref bins[at + 14], m) + 1;
        c.LastDc = c.LastDc + (sign != 0 ? -v : v) & 0xFFFF;
        return true;
    }

    private static int Magnitude(ref ArithmeticReader r, ref byte bin, int m)
    {
        int v = m;
        while ((m >>= 1) != 0) if (r.Decode(ref bin) != 0) v |= m;
        return v;
    }

    private static bool DecodeAc(ref ArithmeticReader r, Span<short> block, byte[] table, int k, int end, int al, int limit)
    {
        Span<byte> bins = table.AsSpan(0, JpegArithmetic.AcBins);
        ReadOnlySpan<byte> natural = Natural;
        for (; k <= end; k++)
        {
            int at = 3 * (k - 1);
            if (r.Decode(ref bins[at]) != 0) break;
            for (; r.Decode(ref bins[at + 1]) == 0; at += 3) if (++k > end) return false;
            byte even = JpegArithmetic.Fixed;
            int sign = r.Decode(ref even);
            at += 2;
            int m = r.Decode(ref bins[at]);
            if (m != 0 && r.Decode(ref bins[at]) != 0)
            {
                m = 2;
                for (at = k <= limit ? 189 : 217; r.Decode(ref bins[at]) != 0; at++)
                    if ((m <<= 1) == 0x8000) return false;
            }
            int v = m < 2 ? m + 1 : Magnitude(ref r, ref bins[at + 14], m) + 1;
            block[natural[k]] = (short)((sign != 0 ? -v : v) << al);
        }
        return true;
    }

    private bool RefineAc(ref ArithmeticReader r, Span<short> block, byte[] table)
    {
        Span<byte> bins = table.AsSpan(0, JpegArithmetic.AcBins);
        ReadOnlySpan<byte> natural = Natural;
        short plus = (short)(1 << _al), minus = (short)(-1 << _al);
        int last = _se;
        while (last > 0 && block[natural[last]] == 0) last--;
        for (int k = _ss; k <= _se; k++)
        {
            int at = 3 * (k - 1);
            if (k > last && r.Decode(ref bins[at]) != 0) break;
            while (true)
            {
                ref short v = ref block[natural[k]];
                if (v != 0)
                {
                    if (r.Decode(ref bins[at + 2]) != 0) v += v < 0 ? minus : plus;
                    break;
                }
                if (r.Decode(ref bins[at + 1]) != 0)
                {
                    byte even = JpegArithmetic.Fixed;
                    v = r.Decode(ref even) != 0 ? minus : plus;
                    break;
                }
                at += 3;
                if (++k > _se) return false;
            }
        }
        return true;
    }
}

/// <summary>Arithmetic encoding of one scan: jcarith.c. Coefficients are in zigzag order.</summary>
internal sealed class JpegArithmeticWriter(IBufferWriter<byte> output, int restartInterval)
{
    private readonly int _interval = restartInterval;
    private readonly byte[][] _dcBins = [new byte[JpegArithmetic.DcBins], new byte[JpegArithmetic.DcBins]];
    private readonly byte[][] _acBins = [new byte[JpegArithmetic.AcBins], new byte[JpegArithmetic.AcBins]];
    private readonly int[] _lastDc = new int[4], _context = new int[4];
    private uint _c, _a = 0x10000;
    private int _ct = 11, _stacked, _zeros, _byte = -1, _toGo = restartInterval, _restart;

    private void Zeros()
    {
        for (; _zeros > 0; _zeros--) output.WriteByte(0);
    }

    private void Emit(int value)
    {
        output.WriteByte(value);
        if (value == 0xFF) output.WriteByte(0);
    }

    private void Carry()
    {
        if (_byte >= 0)
        {
            Zeros();
            Emit(_byte + 1 & 0xFF);
        }
        _zeros += _stacked;
        _stacked = 0;
    }

    private void NoCarry()
    {
        if (_byte == 0) _zeros++;
        else if (_byte >= 0)
        {
            Zeros();
            output.WriteByte(_byte);
        }
        if (_stacked == 0) return;
        Zeros();
        for (; _stacked > 0; _stacked--) Emit(0xFF);
    }

    private void Encode(ref byte state, bool one)
    {
        int sv = state;
        uint e = JpegArithmetic.States[(sv & 0x7F) % 114], qe = e >> 16;
        _a -= qe;
        if (one != sv > 127)
        {
            if (_a >= qe)
            {
                _c += _a;
                _a = qe;
            }
            state = (byte)(sv & 0x80 ^ (int)(e & 0xFF));
        }
        else
        {
            if (_a >= 0x8000) return;
            if (_a < qe)
            {
                _c += _a;
                _a = qe;
            }
            state = (byte)(sv & 0x80 ^ (int)(e >> 8 & 0xFF));
        }
        do
        {
            _a <<= 1;
            _c <<= 1;
            if (--_ct == 0) Shift();
        }
        while (_a < 0x8000);
    }

    private void Shift()
    {
        uint t = _c >> 19;
        if (t == 0xFF) _stacked++;
        else
        {
            if (t > 0xFF) Carry();
            else NoCarry();
            _byte = (int)(t & 0xFF);
        }
        _c &= 0x7FFFF;
        _ct += 8;
    }

    /// <summary>finish_pass().</summary>
    internal void Finish()
    {
        uint t = _a - 1 + _c & 0xFFFF0000;
        _c = t < _c ? t + 0x8000 : t;
        _c <<= _ct;
        if ((_c & 0xF8000000) != 0) Carry();
        else NoCarry();
        if ((_c & 0x7FFF800) == 0) return;
        Zeros();
        Emit((int)(_c >> 19 & 0xFF));
        if ((_c & 0x7F800) != 0) Emit((int)(_c >> 11 & 0xFF));
    }

    /// <summary>Starts an MCU.</summary>
    internal void Restart()
    {
        if (_interval == 0) return;
        if (_toGo == 0)
        {
            Finish();
            output.WriteByte(0xFF);
            output.WriteByte(0xD0 + _restart);
            foreach (byte[] b in _dcBins) b.AsSpan().Clear();
            foreach (byte[] b in _acBins) b.AsSpan().Clear();
            _lastDc.AsSpan().Clear();
            _context.AsSpan().Clear();
            (_c, _a, _ct, _stacked, _zeros, _byte) = (0, 0x10000, 11, 0, 0, -1);
            _toGo = _interval;
            _restart = _restart + 1 & 7;
        }
        _toGo--;
    }

    internal void Raw(bool one)
    {
        byte even = JpegArithmetic.Fixed;
        Encode(ref even, one);
    }

    internal void Dc(int component, int table, int value)
    {
        byte[] bins = _dcBins[table];
        int at = _context[component], v = value - _lastDc[component];
        Encode(ref bins[at], v != 0);
        if (v == 0)
        {
            _context[component] = 0;
            return;
        }
        _lastDc[component] = value;
        Encode(ref bins[at + 1], v < 0);
        at += v > 0 ? 2 : 3;
        int context = v > 0 ? 4 : 8, m = 0;
        v = Math.Abs(v) - 1;
        if (v != 0)
        {
            Encode(ref bins[at], true);
            m = 1;
            at = 20;
            for (int rest = v; (rest >>= 1) != 0; at++)
            {
                Encode(ref bins[at], true);
                m <<= 1;
            }
        }
        Encode(ref bins[at], false);
        // The conditioning values are L = 0 and U = 1.
        _context[component] = m > 1 ? context + 8 : context;
        Magnitude(ref bins[at + 14], v, m);
    }

    private void Magnitude(ref byte bin, int v, int m)
    {
        while ((m >>= 1) != 0) Encode(ref bin, (m & v) != 0);
    }

    /// <summary>The coefficients of a band that are not zero after the point transform, except for DC.</summary>
    internal void Ac(int table, ReadOnlySpan<short> block, int k, int end, int al)
    {
        byte[] bins = _acBins[table];
        int last = end;
        while (last > 0 && Math.Abs((int)block[last]) >> al == 0) last--;
        for (; k <= last; k++)
        {
            int at = 3 * (k - 1), v;
            Encode(ref bins[at], false);
            for (; (v = Math.Abs((int)block[k]) >> al) == 0; k++, at += 3) Encode(ref bins[at + 1], false);
            Encode(ref bins[at + 1], true);
            Raw(block[k] < 0);
            at += 2;
            int m = 0;
            if (--v != 0)
            {
                Encode(ref bins[at], true);
                m = 1;
                int rest = v >> 1;
                if (rest != 0)
                {
                    Encode(ref bins[at], true);
                    m = 2;
                    at = k <= JpegArithmetic.DefaultK ? 189 : 217;
                    for (; (rest >>= 1) != 0; at++)
                    {
                        Encode(ref bins[at], true);
                        m <<= 1;
                    }
                }
            }
            Encode(ref bins[at], false);
            if (m > 1) Magnitude(ref bins[at + 14], v, m);
        }
        if (k <= end) Encode(ref bins[3 * (k - 1)], true);
    }

    internal void RefineAc(int table, ReadOnlySpan<short> block, int k, int end, int ah, int al)
    {
        byte[] bins = _acBins[table];
        int last = end;
        while (last > 0 && Math.Abs((int)block[last]) >> al == 0) last--;
        int before = last;
        while (before > 0 && Math.Abs((int)block[before]) >> ah == 0) before--;
        for (; k <= last; k++)
        {
            int at = 3 * (k - 1), v;
            if (k > before) Encode(ref bins[at], false);
            for (; (v = Math.Abs((int)block[k]) >> al) == 0; k++, at += 3) Encode(ref bins[at + 1], false);
            if (v > 1) Encode(ref bins[at + 2], (v & 1) != 0);
            else
            {
                Encode(ref bins[at + 1], true);
                Raw(block[k] < 0);
            }
        }
        if (k <= end) Encode(ref bins[3 * (k - 1)], true);
    }
}
