using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

namespace MagickSharp.Coders;

/// <summary>zlib streams over pooled memory; large inputs are deflated in parallel.</summary>
internal static class Zlib
{
    /// <summary>
    /// Input bytes per independently deflated block. Fixed, so that the output does not depend on the thread count;
    /// restarting the 32 KB window this rarely costs well under one percent.
    /// </summary>
    private const int BlockSize = 1 << 20;

    /// <summary>Best ratio deflate can reach: bounds what a file can legitimately expand to.</summary>
    public const int MaxRatio = 1032;

    public static readonly System.Buffers.ArrayPool<byte> Pool = ArrayPool<byte>.Shared;

    /// <summary>
    /// Compresses <paramref name="data"/>. <paramref name="emit"/> receives consecutive pieces of one zlib stream.
    /// </summary>
    public static void Compress(ReadOnlyMemory<byte> data, int level, ZLibCompressionStrategy strategy, Action<ReadOnlyMemory<byte>> emit)
    {
        // zlib-ng's level 1 only uses fixed Huffman codes (about 40% larger files); its level 2 matches zlib's level 1.
        if (level == 1) level = 2;
        ZLibCompressionOptions options = new() { CompressionLevel = level, CompressionStrategy = strategy };
        int blocks = Math.Max(1, (int)(((long)data.Length + BlockSize - 1) / BlockSize));
        (byte[] Buffer, int Length)[] pieces = new (byte[], int)[blocks];
        uint[] adler = new uint[blocks];
        try
        {
            RowParallel.ForRange(blocks, 1 << 20, (from, to) =>
            {
                using DeflateEncoder encoder = new(options);
                for (int i = from; i < to; i++)
                {
                    Cancellation.Check();
                    ReadOnlySpan<byte> source = data.Span[(i * BlockSize)..];
                    if (source.Length > BlockSize) source = source[..BlockSize];
                    adler[i] = Adler32.HashToUInt32(source);
                    byte[] buffer = Pool.Rent((int)DeflateEncoder.GetMaxCompressedLength(source.Length) + 64);
                    bool last = i == blocks - 1;
                    int start = i == 0 ? 2 : 0, reserve = last ? 4 : 0;
                    if (i != from) encoder.Reset();
                    OperationStatus s = encoder.Compress(source, buffer.AsSpan(start, buffer.Length - start - reserve), out int read, out int written, last);
                    int length = start + written;
                    if (s == OperationStatus.Done && !last)
                    {
                        s = encoder.Flush(buffer.AsSpan(length), out written);
                        length += written;
                    }
                    pieces[i] = (buffer, length);
                    if (s != OperationStatus.Done || read != source.Length) throw new MagickException("unable to deflate");
                }
            });
            // CMF 0x78 (deflate, 32K window) and FLG with zlib's level hint.
            pieces[0].Buffer[0] = 0x78;
            pieces[0].Buffer[1] = level < 2 && level >= 0 ? (byte)0x01 : level < 6 && level >= 0 ? (byte)0x5e : level is 6 or < 0 ? (byte)0x9c : (byte)0xda;
            uint sum = adler[0];
            for (int i = 1; i < blocks; i++) sum = Combine(sum, adler[i], Math.Min(BlockSize, data.Length - i * BlockSize));
            ref (byte[] Buffer, int Length) tail = ref pieces[blocks - 1];
            BinaryPrimitives.WriteUInt32BigEndian(tail.Buffer.AsSpan(tail.Length), sum);
            tail.Length += 4;
            foreach ((byte[] buffer, int length) in pieces) emit(buffer.AsMemory(0, length));
        }
        finally
        {
            foreach ((byte[]? buffer, _) in pieces) if (buffer is not null) Pool.Return(buffer);
        }
    }

    /// <summary>Adler-32 of a concatenation (adler32_combine).</summary>
    private static uint Combine(uint first, uint second, long secondLength)
    {
        const uint Base = 65521;
        uint rem = (uint)(secondLength % Base), sum1 = first & 0xffff, sum2 = (uint)((ulong)rem * sum1 % Base);
        sum1 = (sum1 + (second & 0xffff) + Base - 1) % Base;
        sum2 = (sum2 + (first >> 16) + (second >> 16) + Base - rem) % Base;
        return sum2 << 16 | sum1;
    }

    /// <summary>
    /// Inflates a whole stream of unknown size, up to <paramref name="limit"/> bytes. Null when damaged or larger.
    /// </summary>
    public static byte[]? TryInflate(ReadOnlySpan<byte> source, int limit)
    {
        using PooledBufferWriter w = new(Math.Min(limit, 4096));
        using ZLibDecoder decoder = new();
        while (true)
        {
            Cancellation.Check();
            Span<byte> t = w.GetSpan(4096);
            OperationStatus s = decoder.Decompress(source, t, out int read, out int written);
            w.Advance(written);
            source = source[read..];
            if (w.WrittenCount > limit) return null;
            if (s == OperationStatus.Done) return w.WrittenSpan.ToArray();
            if (s == OperationStatus.DestinationTooSmall && (read | written) != 0) continue;
            return null;
        }
    }
}

/// <summary>Inflates a stream that is split over several segments, on demand.</summary>
internal ref struct ZlibReader(ReadOnlyMemory<byte> data, List<(int Offset, int Length)> segments) : IDisposable
{
    private readonly ZLibDecoder _decoder = new();
    private int _segment, _used;
    private bool _finished;

    /// <summary>Fills the whole target, or throws when the stream is damaged or ends early.</summary>
    public void ReadExactly(Span<byte> target)
    {
        Cancellation.Check();
        while (target.Length > 0)
        {
            if (_finished || _segment >= segments.Count) throw CoderSupport.Truncated();
            (int offset, int length) = segments[_segment];
            if (length == 0) { _segment++; continue; }
            OperationStatus s = _decoder.Decompress(data.Span.Slice(offset + _used, length - _used), target, out int read, out int written);
            _used += read;
            target = target[written..];
            if (_used == length) { _segment++; _used = 0; }
            if (s == OperationStatus.Done) _finished = true;
            else if (s == OperationStatus.InvalidData) throw CoderSupport.Corrupt("damaged deflate stream");
            else if (read == 0 && written == 0) throw CoderSupport.Corrupt("damaged deflate stream");
        }
    }

    public readonly void Dispose() => _decoder.Dispose();
}
