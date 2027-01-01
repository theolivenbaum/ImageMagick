using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>How samples that are not whole bytes are laid out in a row (quantum-import.c and quantum-export.c).</summary>
internal enum SamplePacking
{
    /// <summary>One stream of bits, most significant first. Also stands for whole bytes, shorts and longs.</summary>
    Stream,
    /// <summary>10 bits: three samples in a 32-bit word, first one on top. 12 bits: one sample on top of 16 bits.</summary>
    Padded,
    /// <summary>As Padded, but the first of three 10-bit samples is at the bottom.</summary>
    PaddedReversed,
    /// <summary>10 and 12 bits: a stream of 32-bit words, least significant bits first.</summary>
    Words,
}

/// <summary>Converts rows of samples of 1 to 32 bits from and to quanta. Scales as ScaleAnyToQuantum() does.</summary>
/// <param name="real">Takes over if it stands for floating-point numbers.</param>
internal readonly struct SamplePacker(int bits, SamplePacking packing, bool bigEndian, QuantumFormat real = default)
{
    private readonly float[]? _values = bits < 16 && bits != 8 ? Values(bits) : null;
    private readonly bool _padded = packing is SamplePacking.Padded or SamplePacking.PaddedReversed;

    public int Bits => bits;

    private static float[] Values(int bits)
    {
        uint max = (1u << bits) - 1;
        float[] v = new float[max + 1];
        for (uint i = 0; i <= max; i++) v[i] = SampleConversion.FromLevel(i, max);
        return v;
    }

    /// <summary>Bytes that <paramref name="count"/> samples need at least.</summary>
    public long RowBytes(long count) => bits switch
    {
        10 when _padded => (count + 2) / 3 * 4,
        12 when _padded => count * 2,
        10 or 12 when packing == SamplePacking.Words => (count * bits + 31) / 32 * 4,
        _ => (count * bits + 7) / 8,
    };

    private uint U32(ReadOnlySpan<byte> s) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s);
    private int U16(ReadOnlySpan<byte> s) => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s);

    private void Put32(Span<byte> t, uint v)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(t, v); else BinaryPrimitives.WriteUInt32LittleEndian(t, v);
    }

    public void Unpack(ReadOnlySpan<byte> s, Span<float> t)
    {
        if (real.IsFloat)
        {
            real.Unpack(s, t);
            return;
        }
        switch (bits)
        {
            case 8: SampleConversion.FromBytes(s[..t.Length], t); return;
            case 16: SampleConversion.FromUInt16(s[..(2 * t.Length)], t, bigEndian); return;
            case 32: SampleConversion.FromUInt32(s[..(4 * t.Length)], t, bigEndian); return;
            case 10 when _padded: Unpack10(s, t); return;
            case 12 when _padded:
                for (int i = 0; i < t.Length; i++) t[i] = _values![U16(s[(2 * i)..]) >> 4];
                return;
            case 10 or 12 when packing == SamplePacking.Words:
            {
                ulong acc = 0;
                int have = 0;
                uint mask = (1u << bits) - 1;
                for (int i = 0; i < t.Length; i++)
                {
                    if (have < bits)
                    {
                        acc |= (ulong)U32(s) << have;
                        s = s[4..];
                        have += 32;
                    }
                    t[i] = _values![(uint)acc & mask];
                    acc >>= bits;
                    have -= bits;
                }
                return;
            }
        }
        {
            ulong acc = 0;
            int have = 0, at = 0;
            uint mask = uint.MaxValue >> (32 - bits);
            for (int i = 0; i < t.Length; i++)
            {
                for (; have < bits; have += 8) acc = acc << 8 | s[at++];
                have -= bits;
                uint v = (uint)(acc >> have) & mask;
                t[i] = _values is not null ? _values[v] : SampleConversion.FromLevel(v, mask);
            }
        }
    }

    private void Unpack10(ReadOnlySpan<byte> s, Span<float> t)
    {
        int first = packing == SamplePacking.Padded ? 22 : 2, step = packing == SamplePacking.Padded ? -10 : 10;
        float[] values = _values!;
        for (; t.Length >= 3; t = t[3..], s = s[4..])
        {
            uint w = U32(s);
            t[2] = values[(w >> (first + 2 * step)) & 0x3ff];
            t[1] = values[(w >> 12) & 0x3ff];
            t[0] = values[(w >> first) & 0x3ff];
        }
        if (t.Length == 0) return;
        uint last = U32(s);
        t[0] = values[(last >> first) & 0x3ff];
        if (t.Length > 1) t[1] = values[(last >> 12) & 0x3ff];
    }

    /// <summary>The target must be cleared beyond the row; bits that the samples do not fill are zero.</summary>
    public void Pack(ReadOnlySpan<float> s, Span<byte> t)
    {
        if (real.IsFloat)
        {
            real.Pack(s, t);
            return;
        }
        switch (bits)
        {
            case 8: SampleConversion.ToBytes(s, t); return;
            case 16: SampleConversion.ToUInt16(s, t, bigEndian); return;
            case 32: SampleConversion.ToUInt32(s, t, bigEndian); return;
        }
        uint max = uint.MaxValue >> (32 - bits);
        ulong acc = 0;
        int have = 0;
        if (_padded && bits == 10)
        {
            int first = packing == SamplePacking.Padded ? 22 : 2, step = packing == SamplePacking.Padded ? -10 : 10;
            for (int i = 0; i < s.Length; i += 3, t = t[4..])
            {
                uint w = 0;
                for (int k = 0; k < 3 && i + k < s.Length; k++) w |= SampleConversion.ToLevel(s[i + k], max) << (first + k * step);
                Put32(t, w);
            }
        }
        else if (_padded && bits == 12)
        {
            for (int i = 0; i < s.Length; i++)
            {
                ushort v = (ushort)(SampleConversion.ToLevel(s[i], max) << 4);
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(t[(2 * i)..], v); else BinaryPrimitives.WriteUInt16LittleEndian(t[(2 * i)..], v);
            }
        }
        else if (packing == SamplePacking.Words && bits is 10 or 12)
        {
            foreach (float v in s)
            {
                acc |= (ulong)SampleConversion.ToLevel(v, max) << have;
                have += bits;
                if (have < 32) continue;
                Put32(t, (uint)acc);
                t = t[4..];
                acc >>= 32;
                have -= 32;
            }
            if (have > 0) Put32(t, (uint)acc);
        }
        else
        {
            int at = 0;
            foreach (float v in s)
            {
                acc = acc << bits | SampleConversion.ToLevel(v, max);
                for (have += bits; have >= 8; have -= 8) t[at++] = (byte)(acc >> (have - 8));
            }
            if (have > 0) t[at] = (byte)(acc << (8 - have));
        }
    }
}
