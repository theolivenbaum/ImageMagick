namespace MagickSharp.Coders.Lossy;

/// <summary>Huffman table of a DHT segment with lookup tables for decoding (jpeg_make_d_derived_tbl).</summary>
internal sealed class JpegHuffmanTable
{
    internal const int LookBits = 10;

    private readonly byte[] _bits = new byte[17];
    private readonly byte[] _values;
    private int[]? _dc, _ac;
    // Left-justified 16-bit code limits per length, and the value index offsets.
    private readonly int[] _limit = new int[18];
    private readonly int[] _offset = new int[18];

    internal JpegHuffmanTable(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        bits.CopyTo(_bits.AsSpan(1));
        _values = new byte[256];
        values.CopyTo(_values);
    }

    /// <summary>Index: next 10 bits. Entry: code length | symbol &lt;&lt; 8; 0 when the code is longer.</summary>
    internal int[] DcTable => _dc ??= Build(dc: true);

    /// <summary>
    /// Index: next 10 bits. When the whole coefficient fits: total bits | zero run &lt;&lt; 8 | value &lt;&lt; 16 (value never 0).
    /// Otherwise code length | symbol &lt;&lt; 8, or 0 when the code is longer.
    /// </summary>
    internal int[] AcTable => _ac ??= Build(dc: false);

    private int[] Build(bool dc)
    {
        int[] table = new int[1 << LookBits];
        int code = 0, p = 0, total = 0;
        foreach (byte b in _bits) total += b;
        if (total > 256) throw new MagickException("Bogus Huffman table definition");
        bool started = false;
        for (int l = 1; l <= 16; l++)
        {
            int count = _bits[l];
            started |= count > 0;
            _offset[l] = p - code;
            for (int i = 0; i < count; i++, p++, code++)
            {
                if (dc && _values[p] > 15) throw new MagickException("Bogus Huffman table definition");
                if (l > LookBits || code >= 1 << l) continue;
                table.AsSpan(code << (LookBits - l), 1 << (LookBits - l)).Fill(l | _values[p] << 8);
            }
            // No code may be all ones; lengths after the last used one are not checked.
            if (started && code >= 1 << l && (count > 0 || p < total))
                throw new MagickException("Bogus Huffman table definition");
            _limit[l] = Math.Min(code << (16 - l), 1 << 16);
            code <<= 1;
            if (p == total) code = Math.Min(code, 1 << l);
        }
        _limit[17] = int.MaxValue;
        if (!dc)
        {
            for (int i = 0; i < table.Length; i++)
            {
                int length = table[i] & 0xFF, run = table[i] >> 12, size = (table[i] >> 8) & 15;
                if (length == 0 || size == 0 || length + size > LookBits) continue;
                int bits = (i >> (LookBits - length - size)) & ((1 << size) - 1);
                table[i] = (length + size) | run << 8 | Extend(bits, size) << 16;
            }
        }
        return table;
    }

    internal static int Extend(int bits, int size) => bits < 1 << (size - 1) ? bits - (1 << size) + 1 : bits;

    /// <summary>
    /// Resolves a code longer than the lookup from the next 16 bits: length | symbol &lt;&lt; 8. An invalid code consumes
    /// 17 bits and yields symbol 0, as in libjpeg.
    /// </summary>
    internal int LongCode(int next16)
    {
        int l = LookBits + 1;
        while (l <= 16 && next16 >= _limit[l]) l++;
        if (l > 16) return 17;
        return l | _values[((next16 >> (16 - l)) + _offset[l]) & 0xFF] << 8;
    }

    /// <summary>The tables of ITU T.81 annex K, which abbreviated streams may omit.</summary>
    internal static void SetStandard(JpegHuffmanTable?[] dc, JpegHuffmanTable?[] ac)
    {
        dc[0] ??= new(DcLuminanceBits, DcValues);
        dc[1] ??= new(DcChrominanceBits, DcValues);
        ac[0] ??= new(AcLuminanceBits, AcLuminanceValues);
        ac[1] ??= new(AcChrominanceBits, AcChrominanceValues);
    }

    internal static ReadOnlySpan<byte> DcLuminanceBits => [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    internal static ReadOnlySpan<byte> DcChrominanceBits => [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    internal static ReadOnlySpan<byte> DcValues => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    internal static ReadOnlySpan<byte> AcLuminanceBits => [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    internal static ReadOnlySpan<byte> AcLuminanceValues =>
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08, 0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
        0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
        0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
        0xf9, 0xfa,
    ];
    internal static ReadOnlySpan<byte> AcChrominanceBits => [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    internal static ReadOnlySpan<byte> AcChrominanceValues =>
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0,
        0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5,
        0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3,
        0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
        0xf9, 0xfa,
    ];
}
