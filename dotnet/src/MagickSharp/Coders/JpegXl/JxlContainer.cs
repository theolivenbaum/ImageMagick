// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers.Binary;
using System.IO.Compression;

namespace MagickSharp.Coders.JpegXl;

/// <summary>The boxes around a codestream (or the bare codestream).</summary>
internal sealed class JxlContainer
{
    /// <summary>As much as jxl.c accepts of a profile, before and after decompression.</summary>
    private const int MaxProfile = 16 << 20;

    internal static ReadOnlySpan<byte> Signature => [0, 0, 0, 0xC, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0xD, 0xA, 0x87, 0xA];

    internal ReadOnlyMemory<byte> Codestream;
    internal byte[]? Exif, Xmp;

    internal JxlContainer(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s is [0xFF, 0x0A, ..])
        {
            Codestream = data;
            return;
        }
        if (!s.StartsWith(Signature)) throw CoderSupport.Corrupt("not a JPEG XL file");
        List<ReadOnlyMemory<byte>> parts = [];
        bool whole = false, last = false, exif = false, xmp = false;
        long at = Signature.Length;
        for (int index = 1; at < data.Length; index++)
        {
            if (data.Length - at < 8) throw CoderSupport.Truncated();
            ReadOnlySpan<byte> box = s[(int)at..];
            long size = BinaryPrimitives.ReadUInt32BigEndian(box), raw = size;
            ReadOnlySpan<byte> type = box.Slice(4, 4);
            int header = 8;
            if (size == 1)
            {
                if (box.Length < 16) throw CoderSupport.Truncated();
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
                if (large > long.MaxValue / 2) throw CoderSupport.Corrupt("box size");
                (size, raw, header) = ((long)large, (long)large, 16);
            }
            if (size == 0) size = box.Length;
            if (size < header) throw CoderSupport.Corrupt("box size");
            bool codestream = type.SequenceEqual("jxlc"u8) || type.SequenceEqual("jxlp"u8);
            if (size > box.Length)
            {
                if (codestream || parts.Count == 0) throw CoderSupport.Truncated();
                break;
            }
            ReadOnlyMemory<byte> content = data.Slice((int)at + header, (int)(size - header));
            if (index == 1 && (!type.SequenceEqual("ftyp"u8) || content.Length < 12 || !content.Span.StartsWith("jxl "u8))) throw CoderSupport.Corrupt("file type box");
            if (type.SequenceEqual("jxlc"u8))
            {
                if (whole || parts.Count > 0) throw CoderSupport.Corrupt("codestream box");
                whole = true;
                parts.Add(content);
            }
            else if (type.SequenceEqual("jxlp"u8))
            {
                if (whole || last || content.Length < 4) throw CoderSupport.Corrupt("codestream box");
                last = (content.Span[0] & 0x80) != 0;
                parts.Add(content[4..]);
            }
            bool packed = type.SequenceEqual("brob"u8);
            if (packed)
            {
                if (content.Length < 4) throw CoderSupport.Corrupt("compressed box");
                type = content.Span[..4];
                content = content[4..];
            }
            // Only the first box of a kind counts, and boxes without a stated size are passed over.
            bool usable = raw > 8 && raw - 8 <= MaxProfile;
            if (type.SequenceEqual("Exif"u8) && !exif && usable)
            {
                exif = true;
                Exif = Unpack(content, packed);
            }
            else if (type.SequenceEqual("xml "u8) && !xmp && usable)
            {
                xmp = true;
                Xmp = Unpack(content, packed);
            }
            at += size;
        }
        if (parts.Count == 0) throw CoderSupport.Truncated();
        if (parts.Count == 1)
        {
            Codestream = parts[0];
            return;
        }
        byte[] joined = new byte[parts.Sum(static p => (long)p.Length)];
        int to = 0;
        foreach (ReadOnlyMemory<byte> p in parts)
        {
            p.CopyTo(joined.AsMemory(to));
            to += p.Length;
        }
        Codestream = joined;
    }

    private static byte[]? Unpack(ReadOnlyMemory<byte> content, bool packed)
    {
        if (!packed) return content.ToArray();
        using BrotliDecoder decoder = new();
        byte[] result = new byte[Math.Max(content.Length * 2, 4096)];
        int read = 0, written = 0;
        while (true)
        {
            System.Buffers.OperationStatus status = decoder.Decompress(content.Span[read..], result.AsSpan(written), out int consumed, out int made);
            read += consumed;
            written += made;
            if (status == System.Buffers.OperationStatus.Done) return result[..written];
            if (status != System.Buffers.OperationStatus.DestinationTooSmall) throw CoderSupport.Corrupt("compressed box");
            if (result.Length > MaxProfile / 2) return null;
            Array.Resize(ref result, result.Length * 2);
        }
    }

    /// <summary>JXLPatchExifProfile(): takes off the offset ahead of the TIFF header, and what it skips.</summary>
    internal static byte[]? PatchExif(byte[] box)
    {
        if (box.Length < 4) return null;
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(box);
        ReadOnlySpan<byte> exif = box.AsSpan(4);
        if (exif is [0xFF, 0xD8 or 0xE1, _, ..] && exif.EndsWith((ReadOnlySpan<byte>)[0xFF, 0xD9])) exif = exif[..^2];
        if (offset < exif.Length) exif = exif[(int)offset..];
        return exif.ToArray();
    }
}
