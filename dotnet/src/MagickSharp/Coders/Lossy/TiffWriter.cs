using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>Lays out a TIFF file: header, then for every page its directory, the values of the directory and the strips.</summary>
internal sealed class TiffWriter
{
    private readonly record struct Entry(TiffTag Tag, TiffType Type, long Count, byte[] Data);

    private readonly IBufferWriter<byte> _output;
    private readonly bool _large;
    private readonly List<Entry> _entries = [];
    private long _position;

    internal bool BigEndian { get; }

    internal TiffWriter(IBufferWriter<byte> output, bool bigEndian, bool large)
    {
        (_output, BigEndian, _large) = (output, bigEndian, large);
        byte[] head = new byte[large ? 16 : 8];
        head[0] = head[1] = bigEndian ? (byte)'M' : (byte)'I';
        Put(head.AsSpan(2), large ? 43 : 42, 2);
        if (large) Put(head.AsSpan(4), 8, 2);
        Put(head.AsSpan(large ? 8 : 4), head.Length, large ? 8 : 4);
        output.Write(head);
        _position = head.Length;
    }

    private void Put(Span<byte> d, long value, int size)
    {
        for (int i = 0; i < size; i++) d[BigEndian ? size - 1 - i : i] = (byte)(value >> (8 * i));
    }

    internal void Begin() => _entries.Clear();

    internal void Bytes(TiffTag tag, TiffType type, byte[] data) => _entries.Add(new(tag, type, data.Length, data));
    internal void Short(TiffTag tag, params ReadOnlySpan<int> values) => Integers(tag, TiffType.Short, 2, values);
    internal void Long(TiffTag tag, params ReadOnlySpan<int> values) => Integers(tag, TiffType.Long, 4, values);

    private void Integers(TiffTag tag, TiffType type, int size, ReadOnlySpan<int> values)
    {
        byte[] data = new byte[values.Length * size];
        for (int i = 0; i < values.Length; i++) Put(data.AsSpan(i * size), values[i], size);
        _entries.Add(new(tag, type, values.Length, data));
    }

    internal void Float(TiffTag tag, params ReadOnlySpan<float> values)
    {
        byte[] data = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) Put(data.AsSpan(i * 4), BitConverter.SingleToUInt32Bits(values[i]), 4);
        _entries.Add(new(tag, TiffType.Float, values.Length, data));
    }

    internal void Double(TiffTag tag, params ReadOnlySpan<double> values)
    {
        byte[] data = new byte[values.Length * 8];
        for (int i = 0; i < values.Length; i++) Put(data.AsSpan(i * 8), BitConverter.DoubleToInt64Bits(values[i]), 8);
        _entries.Add(new(tag, TiffType.Double, values.Length, data));
    }

    internal void Rational(TiffTag tag, params ReadOnlySpan<double> values)
    {
        byte[] data = new byte[values.Length * 8];
        for (int i = 0; i < values.Length; i++)
        {
            (uint n, uint d) = ToRational((float)values[i]);
            Put(data.AsSpan(i * 8), n, 4);
            Put(data.AsSpan(i * 8 + 4), d, 4);
        }
        _entries.Add(new(tag, TiffType.Rational, values.Length, data));
    }

    /// <summary>The convergent of the continued fraction with the largest terms that fit.</summary>
    private static (uint, uint) ToRational(double v)
    {
        if (!(v > 0)) return (0, 1);
        if (v >= uint.MaxValue) return (uint.MaxValue, 1);
        double x = v;
        ulong n0 = 0, n1 = 1, d0 = 1, d1 = 0;
        for (int i = 0; i < 40; i++)
        {
            double whole = Math.Floor(x);
            if (whole > uint.MaxValue) break;
            ulong a = (ulong)whole, n = a * n1 + n0, d = a * d1 + d0;
            if (n > uint.MaxValue || d > uint.MaxValue) break;
            (n0, n1, d0, d1) = (n1, n, d1, d);
            if (x == whole || (float)((double)n1 / d1) == (float)v) break;
            x = 1 / (x - whole);
        }
        return d1 == 0 ? (0, 1) : ((uint)n1, (uint)d1);
    }

    internal void End(IReadOnlyList<ReadOnlyMemory<byte>> chunks, bool tiled, bool last)
    {
        int word = _large ? 8 : 4;
        byte[] offsets = new byte[chunks.Count * word], counts = new byte[chunks.Count * word];
        _entries.Add(new(tiled ? TiffTag.TileOffsets : TiffTag.StripOffsets, _large ? TiffType.Long8 : TiffType.Long, chunks.Count, offsets));
        _entries.Add(new(tiled ? TiffTag.TileByteCounts : TiffTag.StripByteCounts, _large ? TiffType.Long8 : TiffType.Long, chunks.Count, counts));
        _entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));

        int head = (_large ? 8 : 2) + _entries.Count * (_large ? 20 : 12) + word;
        long values = _position + head, data = values;
        foreach (Entry e in _entries) if (e.Data.Length > word) data += e.Data.Length + 1 & ~1;
        long end = data;
        for (int i = 0; i < chunks.Count; i++)
        {
            Put(offsets.AsSpan(i * word), end, word);
            Put(counts.AsSpan(i * word), chunks[i].Length, word);
            end += chunks[i].Length + 1 & ~1;
        }
        if (!_large && end > uint.MaxValue) throw new MagickException("maximum TIFF file size exceeded");

        byte[] directory = new byte[(int)(data - _position)];
        Put(directory, _entries.Count, _large ? 8 : 2);
        Span<byte> d = directory.AsSpan(_large ? 8 : 2);
        long at = values;
        foreach (Entry e in _entries)
        {
            Put(d, (int)e.Tag, 2);
            Put(d[2..], (int)e.Type, 2);
            Put(d[4..], e.Count, word);
            if (e.Data.Length <= word) e.Data.CopyTo(d[(4 + word)..]);
            else
            {
                Put(d[(4 + word)..], at, word);
                e.Data.CopyTo(directory.AsSpan((int)(at - _position)));
                at += e.Data.Length + 1 & ~1;
            }
            d = d[(4 + 2 * word)..];
        }
        Put(d, last ? 0 : end, word);
        _output.Write(directory);
        foreach (ReadOnlyMemory<byte> c in chunks)
        {
            _output.Write(c.Span);
            if ((c.Length & 1) != 0) _output.WriteByte(0);
        }
        _position = end;
    }
}
