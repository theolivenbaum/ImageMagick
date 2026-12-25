// Bitstream structure of AV1, after the specification and dav1d's obu.c (BSD 2-Clause), see licenses/dav1d.txt.

namespace MagickSharp.Coders.Av1;

/// <summary>Decodes key frames and intra-only frames of an AV1 bitstream to planes.</summary>
internal static class Av1Decoder
{
    private const int SequenceObu = 1, DelimiterObu = 2, FrameHeaderObu = 3, TileGroupObu = 4, FrameObu = 6, RedundantHeaderObu = 7;

    internal readonly record struct TileData(int Start, int Length);

    /// <summary>
    /// Decodes the picture in a temporal unit. <paramref name="configuration"/> holds OBUs that precede it, usually the
    /// sequence header. <paramref name="checkSize"/> is called with the size before memory is allocated. Returns the last
    /// picture that is shown, with film grain applied.
    /// </summary>
    internal static Av1Picture Decode(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<byte> data, Action<int, int>? checkSize,
        out Av1SequenceHeader sequence)
    {
        var state = new State { CheckSize = checkSize };
        try
        {
            if (!configuration.IsEmpty) state.Read(configuration.ToArray());
            state.Read(data.ToArray());
            if (state.Output is null) throw new MagickException("AV1: no picture in the data");
            sequence = state.OutputSequence!;
            Av1Picture result = state.Output;
            state.Output = null;
            return result;
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>The first sequence header, or null.</summary>
    internal static Av1SequenceHeader? FindSequence(ReadOnlySpan<byte> data)
    {
        while (NextObu(data, out int type, out int start, out int length, out _, out _, out _))
        {
            if (type == SequenceObu) return Av1SequenceHeader.Parse(data.Slice(start, length));
            data = data[(start + length)..];
        }
        return null;
    }

    /// <summary>Splits off the unit at the start of the data.</summary>
    private static bool NextObu(ReadOnlySpan<byte> data, out int type, out int start, out int length, out int temporal, out int spatial,
        out bool extended)
    {
        (type, start, length, temporal, spatial, extended) = (0, 0, 0, 0, 0, false);
        if (data.IsEmpty) return false;
        var r = new Av1BitReader(data);
        if (r.Flag()) throw new MagickException("AV1: bad unit header");
        type = r.Bits(4);
        extended = r.Flag();
        bool sized = r.Flag();
        r.Bit();
        if (extended)
        {
            temporal = r.Bits(3);
            spatial = r.Bits(2);
            r.Bits(3);
        }
        length = sized ? r.Leb128() : -1;
        start = r.BytePosition;
        if (length < 0) length = data.Length - start;
        if (length > data.Length - start) throw new MagickException("AV1: a unit is longer than the data");
        return true;
    }

    private sealed class State : IDisposable
    {
        public Action<int, int>? CheckSize;
        public Av1Picture? Output;
        public Av1SequenceHeader? OutputSequence;

        private Av1SequenceHeader? _sequence;
        private Av1FrameHeader? _header;
        private TileData[] _tiles = [];
        private int _tileCount;
        // A frame that is decoded but not shown yet, and the slots it was stored in.
        private Av1Picture? _hidden;
        private int _hiddenSlots;

        public void Read(byte[] data)
        {
            int at = 0, end = data.Length;
            while (NextObu(data.AsSpan(at, end - at), out int type, out int start, out int length, out int temporal, out int spatial,
                out bool extended))
            {
                start += at;
                at = start + length;
                if (type is not (SequenceObu or DelimiterObu) && extended && _sequence is { } q && q.OperatingPointIdc[0] != 0)
                {
                    int idc = q.OperatingPointIdc[0];
                    if ((idc >> temporal & 1) == 0 || (idc >> (spatial + 8) & 1) == 0) continue;
                }
                switch (type)
                {
                    case SequenceObu:
                        _sequence = Av1SequenceHeader.Parse(data.AsSpan(start, length));
                        break;
                    case FrameHeaderObu or RedundantHeaderObu when _header is null:
                        ReadFrameHeader(data.AsSpan(start, length), temporal, spatial);
                        break;
                    case FrameObu:
                        if (_header is not null) throw new MagickException("AV1: a frame is not complete");
                        int used = ReadFrameHeader(data.AsSpan(start, length), temporal, spatial);
                        ReadTiles(data, start + used, length - used);
                        break;
                    case TileGroupObu:
                        ReadTiles(data, start, length);
                        break;
                }
            }
            if (_header is not null) throw new MagickException("AV1: a frame is not complete");
        }

        private int ReadFrameHeader(ReadOnlySpan<byte> data, int temporal, int spatial)
        {
            Av1SequenceHeader s = _sequence ?? throw new MagickException("AV1: no sequence header");
            var r = new Av1BitReader(data);
            Av1FrameHeader h = Av1FrameHeader.Parse(ref r, s, temporal, spatial);
            if (h.ShowExisting)
            {
                if (_hidden is null || (_hiddenSlots >> h.ExistingIndex & 1) == 0) throw new MagickException("AV1: no frame to show");
                Show(_hidden, s);
                _hidden = null;
                return 0;
            }
            CheckSize?.Invoke(h.UpscaledWidth, h.Height);
            _header = h;
            int count = h.TileColumns * h.TileRows;
            if (_tiles.Length < count) _tiles = new TileData[count];
            _tileCount = 0;
            return r.BytePosition;
        }

        private void ReadTiles(byte[] data, int start, int length)
        {
            Av1FrameHeader h = _header ?? throw new MagickException("AV1: tiles without a frame");
            var r = new Av1BitReader(data.AsSpan(start, length));
            int count = h.TileColumns * h.TileRows, first = 0, last = count - 1;
            if (count > 1 && r.Flag())
            {
                int bits = h.TileColumnsLog2 + h.TileRowsLog2;
                first = r.Bits(bits);
                last = r.Bits(bits);
            }
            if (first != _tileCount || last < first || last >= count) throw new MagickException("AV1: bad tile group");
            int at = start + r.BytePosition, end = start + length;
            for (int i = first; i <= last; i++)
            {
                long size = end - at;
                if (i < last)
                {
                    if (size < h.TileSizeBytes) throw new MagickException("AV1: tile data ends early");
                    size = 0;
                    for (int k = 0; k < h.TileSizeBytes; k++) size |= (long)data[at++] << (8 * k);
                    size++;
                }
                if (size > end - at || size <= 0) throw new MagickException("AV1: tile data ends early");
                _tiles[_tileCount++] = new TileData(at, (int)size);
                at += (int)size;
            }
            if (_tileCount < count) return;
            _header = null;
            Av1SequenceHeader s = _sequence!;
            Av1Picture picture = Av1FrameDecoder.Decode(s, h, data, _tiles.AsSpan(0, count));
            if (h.FilmGrain is { HasEffect: true } grain && !SkipGrain) Av1FilmGrain.Apply(picture, grain, s);
            if (h.Show) Show(picture, s);
            else
            {
                _hidden?.Dispose();
                (_hidden, _hiddenSlots) = (picture, h.RefreshFlags);
            }
        }

        private void Show(Av1Picture picture, Av1SequenceHeader s)
        {
            Output?.Dispose();
            (Output, OutputSequence) = (picture, s);
        }

        public void Dispose()
        {
            Output?.Dispose();
            _hidden?.Dispose();
        }
    }

    /// <summary>For tests of the stages before it.</summary>
    [ThreadStatic] internal static bool SkipGrain;
}
