using System.Buffers.Binary;

namespace MagickSharp.Coders.Bzip2;

/// <summary>What bzip2 streams consist of, for both directions.</summary>
internal static class Bzip2Format
{
    public const int GroupSize = 50, MaxGroups = 6, MaxAlphabet = 258;
    public const ulong BlockMagic = 0x314159265359, EndMagic = 0x177245385090;

    private static readonly uint[] Tables = MakeTables();

    /// <summary>Eight tables for the checksum with the most significant bit first.</summary>
    private static uint[] MakeTables()
    {
        uint[] t = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i << 24;
            for (int k = 0; k < 8; k++) c = (c & 0x80000000) != 0 ? c << 1 ^ 0x04c11db7 : c << 1;
            t[i] = c;
        }
        for (int i = 256; i < t.Length; i++) t[i] = t[i - 256] << 8 ^ t[t[i - 256] >> 24];
        return t;
    }

    /// <summary>Updates a checksum that starts as all ones, and has to be inverted at the end.</summary>
    public static uint Checksum(uint crc, ReadOnlySpan<byte> s)
    {
        ReadOnlySpan<uint> t = Tables;
        t = t[..2048];
        for (; s.Length >= 8; s = s[8..])
        {
            uint a = crc ^ BinaryPrimitives.ReadUInt32BigEndian(s), b = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
            crc = t[1792 + (int)(a >> 24)] ^ t[1536 + (int)(a >> 16 & 0xff)] ^ t[1280 + (int)(a >> 8 & 0xff)] ^ t[1024 + (int)(a & 0xff)]
                ^ t[768 + (int)(b >> 24)] ^ t[512 + (int)(b >> 16 & 0xff)] ^ t[256 + (int)(b >> 8 & 0xff)] ^ t[(int)(b & 0xff)];
        }
        foreach (byte v in s) crc = crc << 8 ^ t[(int)(crc >> 24) ^ v];
        return crc;
    }
}
