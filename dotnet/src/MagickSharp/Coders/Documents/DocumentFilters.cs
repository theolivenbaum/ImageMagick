using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace MagickSharp.Coders.Documents;

/// <summary>What -compress means to the PostScript and PDF writers (CompressionType).</summary>
internal enum DocumentCompression { Undefined, None, Fax, Group4, Jpeg, Jpeg2000, Lzw, Rle, Zip, Other }

/// <summary>The stream filters of PostScript and PDF, encoding side: ports of the encoders in MagickCore/compress.c.</summary>
internal static class DocumentFilters
{
    public static DocumentCompression Parse(string? name) => name?.ToLowerInvariant() switch
    {
        null or "" or "undefined" => DocumentCompression.Undefined,
        "none" => DocumentCompression.None,
        "fax" => DocumentCompression.Fax,
        "group4" => DocumentCompression.Group4,
        "jpeg" => DocumentCompression.Jpeg,
        "jpeg2000" => DocumentCompression.Jpeg2000,
        "lzw" => DocumentCompression.Lzw,
        "rle" => DocumentCompression.Rle,
        "zip" => DocumentCompression.Zip,
        _ => DocumentCompression.Other,
    };

    public static bool IsFax(this DocumentCompression c) => c is DocumentCompression.Fax or DocumentCompression.Group4;

    /// <summary>The filters that need nothing but the bytes. Everything else falls back to run lengths, as in the original.</summary>
    public static void Encode(DocumentCompression compression, ReadOnlyMemory<byte> data, int quality, IBufferWriter<byte> output)
    {
        switch (compression)
        {
            case DocumentCompression.None: Ascii85(data.Span, output); break;
            case DocumentCompression.Lzw: Lzw(data.Span, output); break;
            case DocumentCompression.Zip: Deflate(data, quality, output); break;
            default: PackBits(data.Span, output); break;
        }
    }

    /// <summary>Ascii85EncodeImage(): lines of 72 characters.</summary>
    public static void Ascii85(ReadOnlySpan<byte> data, IBufferWriter<byte> output)
    {
        const int Line = 72;
        int left = Line;
        while (data.Length >= 4)
        {
            // 1024 tuples of up to 5 characters, and a line feed after every 72.
            int tuples = Math.Min(data.Length / 4, 1024);
            Span<byte> t = output.GetSpan(tuples * 5 + tuples * 5 / Line + 2);
            int n = 0;
            for (int i = 0; i < tuples; i++)
            {
                uint code = BinaryPrimitives.ReadUInt32BigEndian(data);
                data = data[4..];
                if (code == 0)
                {
                    if (--left < 0) { t[n++] = (byte)'\n'; left = Line; }
                    t[n++] = (byte)'z';
                    continue;
                }
                uint high = code / (85 * 85), low = code - high * (85 * 85), top = high / 85, first = top / 85;
                Span<byte> digits = t.Slice(n, 6);
                byte a = (byte)(first + 33), b = (byte)(top - first * 85 + 33), c = (byte)(high - top * 85 + 33);
                uint fourth = low / 85;
                byte d = (byte)(fourth + 33), e = (byte)(low - fourth * 85 + 33);
                if (left >= 5)
                {
                    (digits[4], digits[3], digits[2], digits[1], digits[0]) = (e, d, c, b, a);
                    left -= 5;
                    n += 5;
                    continue;
                }
                Put(t, ref n, ref left, a);
                Put(t, ref n, ref left, b);
                Put(t, ref n, ref left, c);
                Put(t, ref n, ref left, d);
                Put(t, ref n, ref left, e);
            }
            output.Advance(n);
        }
        if (data.Length > 0)
        {
            Span<byte> tail = stackalloc byte[4];
            tail.Clear();
            data.CopyTo(tail);
            uint code = BinaryPrimitives.ReadUInt32BigEndian(tail);
            Span<byte> t = output.GetSpan(5);
            for (int i = 4; i >= 0; i--) { t[i] = (byte)(code % 85 + 33); code /= 85; }
            output.Advance(data.Length + 1);
        }
        output.Write("~>\n"u8);

        static void Put(Span<byte> t, ref int n, ref int left, byte c)
        {
            left--;
            // A percent sign must not start a line: it would look like a comment.
            if (left < 0 && c != '%') { t[n++] = (byte)'\n'; left = Line; }
            t[n++] = c;
        }
    }

    /// <summary>PackbitsEncodeImage().</summary>
    public static void PackBits(ReadOnlySpan<byte> data, IBufferWriter<byte> output)
    {
        while (data.Length > 3)
        {
            byte first = data[0];
            if (first == data[1] && first == data[2])
            {
                int limit = Math.Min(data.Length, 127), run = data[..limit].IndexOfAnyExcept(first);
                if (run < 0) run = limit;
                Span<byte> pair = output.GetSpan(2);
                pair[1] = first;
                pair[0] = (byte)(257 - run);
                output.Advance(2);
                data = data[run..];
                continue;
            }
            // Up to where three equal bytes start, but the last three bytes are left for the end.
            int most = Math.Min(data.Length - 3, 127), count = 1;
            while (count < most && (data[count] != data[count + 1] || data[count + 1] != data[count + 2])) count++;
            Span<byte> t = output.GetSpan(count + 1);
            t[0] = (byte)(count - 1);
            data[..count].CopyTo(t[1..]);
            output.Advance(count + 1);
            data = data[count..];
        }
        if (data.Length == 3 && data[0] == data[1] && data[1] == data[2])
        {
            output.WriteByte(254);
            output.WriteByte(data[0]);
        }
        else if (data.Length > 0)
        {
            output.WriteByte(data.Length - 1);
            output.Write(data);
        }
        output.WriteByte(128);
    }

    private const int LzwClear = 256, LzwEnd = 257, LzwSlots = 1 << 14, LzwChunk = 4096;

    /// <summary>LZWEncodeImage(): codes grow one entry late compared with TIFF.</summary>
    public static void Lzw(ReadOnlySpan<byte> data, IBufferWriter<byte> output)
    {
        // Keys are (byte << 12 | prefix) + 1; zero is free. The code is in the upper bits.
        ulong[] rented = ArrayPool<ulong>.Shared.Rent(LzwSlots);
        try
        {
            Span<ulong> table = rented.AsSpan(0, LzwSlots);
            table.Clear();
            ulong bits = 0;
            int have = 0, width = 9, next = LzwEnd + 1, n = 0;
            Span<byte> t = output.GetSpan(LzwChunk);
            Put(ref bits, ref have, t, ref n, LzwClear, width);
            int code = data.Length > 0 ? data[0] : -1;
            for (int i = 1; i < data.Length; i++)
            {
                uint key = ((uint)data[i] << 12 | (uint)code) + 1, slot = key * 0x9E3779B1u >> 18;
                ulong entry;
                while ((uint)(entry = table[(int)(slot & LzwSlots - 1)]) != key && entry != 0) slot++;
                if (entry != 0) { code = (int)(entry >> 32); continue; }
                if (n > LzwChunk - 16)
                {
                    output.Advance(n);
                    t = output.GetSpan(LzwChunk);
                    n = 0;
                }
                Put(ref bits, ref have, t, ref n, code, width);
                table[(int)(slot & LzwSlots - 1)] = (ulong)next << 32 | key;
                code = data[i];
                if (++next >> width == 0 || ++width <= 12) continue;
                Put(ref bits, ref have, t, ref n, LzwClear, 12);
                table.Clear();
                next = LzwEnd + 1;
                width = 9;
            }
            output.Advance(n);
            t = output.GetSpan(16);
            n = 0;
            if (code >= 0)
            {
                Put(ref bits, ref have, t, ref n, code, width);
                // A decoder adds an entry after the last code, too.
                if (++next >> width != 0 && width < 12) width++;
            }
            Put(ref bits, ref have, t, ref n, LzwEnd, width);
            for (; have > 0; have -= 8, bits <<= 8) t[n++] = (byte)(bits >> 56);
            output.Advance(n);
        }
        finally { ArrayPool<ulong>.Shared.Return(rented); }
    }

    private static void Put(ref ulong bits, ref int have, Span<byte> target, ref int n, int code, int width)
    {
        have += width;
        bits |= (ulong)code << (64 - have);
        if (have < 32) return;
        BinaryPrimitives.WriteUInt32BigEndian(target[n..], (uint)(bits >> 32));
        bits <<= 32;
        have -= 32;
        n += 4;
    }

    /// <summary>ZLIBEncodeImage().</summary>
    public static void Deflate(ReadOnlyMemory<byte> data, int quality, IBufferWriter<byte> output)
        => Zlib.Compress(data, quality == 0 ? 7 : Math.Min(quality / 10, 9), ZLibCompressionStrategy.Default, piece => output.Write(piece.Span));
}
