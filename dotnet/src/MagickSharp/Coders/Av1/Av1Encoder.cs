using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Encoder for still pictures. Rows of superblocks are analysed in parallel, each two superblocks behind the one above;
/// one thread at a time turns finished rows into symbols. The probabilities found there guide the analysis of rows a fixed
/// distance further down, so that the result does not depend on the number of threads.
/// </summary>
internal sealed class Av1Encoder : IDisposable
{
    internal static Action<Av1Picture>? DebugCoded;
    private const int MaxTileArea = 4096 * 2304;

    private static readonly ConcurrentBag<Av1SuperblockEncoder> s_idle = [];

    private sealed class Tile : IDisposable
    {
        public required Av1EncoderTile Area { get; init; }
        public required Av1TileWriter Writer { get; init; }
        public required int Rows { get; init; }
        /// <summary>Superblocks done per row.</summary>
        public required int[] Progress { get; init; }
        public required Av1CodedBlocks?[] Blocks { get; init; }
        /// <summary>Rows written; costs after row r are at r modulo the length.</summary>
        public int Written;
        public bool Writing;
        public required (Av1Costs Costs, Av1LevelCosts Levels)[] Snapshots { get; init; }

        public void Dispose()
        {
            Writer.Dispose();
            foreach (Av1CodedBlocks? b in Blocks) b?.Dispose();
        }
    }

    private readonly Av1Picture _source, _coded;
    private readonly Tile[] _tiles;
    private readonly int _rows;
    private readonly (Av1Costs Costs, Av1LevelCosts Levels) _initial;
    private readonly object _gate = new();
    private readonly Stack<Av1CodedBlocks> _free = new();
    private int _nextRow, _waiting;
    private volatile bool _failed;

    private Av1Encoder(Av1Picture source, int layout, int baseQ, int effort, bool screen, int columnsLog2, int rowsLog2)
    {
        _source = source;
        _coded = baseQ == 0 ? source : new Av1Picture(source.Width, source.Height, source.BitDepth, source.SubsamplingX, source.SubsamplingY, source.Monochrome);
        int width4 = source.Width / 4, height4 = source.Height / 4, sbw = (width4 + 15) >> 4, sbh = (height4 + 15) >> 4;
        int tileW = 1 + ((sbw - 1) >> columnsLog2), tileH = 1 + ((sbh - 1) >> rowsLog2);
        int columns = (sbw + tileW - 1) / tileW, rows = (sbh + tileH - 1) / tileH, lag = Math.Clamp(tileH / 4, 4, 16);
        ReadOnlySpan<ushort> steps = Av1Tables.Dequant.Slice((source.BitDepth - 8) / 2 * 512 + baseQ * 2, 2);
        _tiles = new Tile[columns * rows];
        for (int i = 0; i < _tiles.Length; i++)
        {
            int x4 = i % columns * tileW * 16, y4 = i / columns * tileH * 16, w4 = Math.Min(tileW * 16, width4 - x4), h4 = Math.Min(tileH * 16, height4 - y4);
            var above = new Av1SyntaxContext(w4 + 48, screen);
            above.Reset();
            int n = (h4 + 15) >> 4;
            var snapshots = new (Av1Costs, Av1LevelCosts)[Math.Min(lag, Math.Max(n - lag, 0))];
            for (int k = 0; k < snapshots.Length; k++) snapshots[k] = (new Av1Costs(), new Av1LevelCosts());
            _tiles[i] = new Tile
            {
                Area = new Av1EncoderTile
                {
                    Source = source, Coded = _coded, X4 = x4, Y4 = y4, Width4 = w4, Height4 = h4, FrameWidth4 = width4 - x4, FrameHeight4 = height4 - y4,
                    Layout = layout, BaseQ = baseQ, Dc = steps[0], Ac = steps[1], Effort = effort, Screen = screen, Above = above,
                },
                Writer = new Av1TileWriter(w4, h4, layout, baseQ, source.BitDepth, screen), Rows = n, Progress = new int[n], Blocks = new Av1CodedBlocks?[n],
                Snapshots = snapshots,
            };
            _rows += n;
            _lag = lag;
        }
        _initial = (new Av1Costs(), new Av1LevelCosts());
        _initial.Costs.Update(_tiles[0].Writer.Symbols.Cdf);
        _initial.Levels.Update(_initial.Costs);
    }

    private readonly int _lag;

    public void Dispose()
    {
        foreach (Tile t in _tiles) t.Dispose();
        foreach (Av1CodedBlocks b in _free) b.Dispose();
        if (_coded != _source) _coded.Dispose();
        _source.Dispose();
    }

    // ---- Scheduling ----

    private void Run()
    {
        int threads = Math.Min(RowParallel.ThreadCount(_rows, _source.Width * 64L * 40), (_source.Width + 127) / 128 + _tiles.Length - 1);
        if (threads <= 1)
        {
            Work();
            return;
        }
        try { Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ => Work()); }
        catch (AggregateException e) { ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions[0]); }
    }

    private void Work()
    {
        if (!s_idle.TryTake(out Av1SuperblockEncoder? encoder)) encoder = new Av1SuperblockEncoder();
        try
        {
            while (!_failed)
            {
                int row = Interlocked.Increment(ref _nextRow) - 1, tile = 0;
                if (row >= _rows) return;
                while (row >= _tiles[tile].Rows) row -= _tiles[tile++].Rows;
                Row(encoder, _tiles[tile], row);
            }
        }
        catch
        {
            _failed = true;
            lock (_gate) Monitor.PulseAll(_gate);
            throw;
        }
        finally
        {
            encoder.Release();
            if (s_idle.Count < RowParallel.MaxThreads) s_idle.Add(encoder);
        }
    }

    /// <summary>Waits until a counter that other threads advance has reached a value.</summary>
    private void Await(ref int counter, int value)
    {
        if (Volatile.Read(ref counter) >= value) return;
        for (int i = 0; i < 20; i++)
        {
            Thread.SpinWait(50);
            if (Volatile.Read(ref counter) >= value) return;
        }
        lock (_gate)
        {
            _waiting++;
            Interlocked.MemoryBarrier();
            while (Volatile.Read(ref counter) < value && !_failed) Monitor.Wait(_gate);
            _waiting--;
        }
    }

    private void Advance(ref int counter, int value)
    {
        Volatile.Write(ref counter, value);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _waiting) == 0) return;
        lock (_gate) Monitor.PulseAll(_gate);
    }

    private void Row(Av1SuperblockEncoder encoder, Tile tile, int row)
    {
        Av1EncoderTile area = tile.Area;
        int columns = (area.Width4 + 15) >> 4;
        (Av1Costs costs, Av1LevelCosts levels) = _initial;
        if (row >= _lag)
        {
            Await(ref tile.Written, row - _lag + 1);
            if (_failed) return;
            (costs, levels) = tile.Snapshots[(row - _lag) % tile.Snapshots.Length];
        }
        Av1CodedBlocks? blocks;
        lock (_free)
            if (!_free.TryPop(out blocks)) blocks = new Av1CodedBlocks();
        blocks.Reset();
        // The row owns the memory from here on, so that it is given back whatever happens.
        tile.Blocks[row] = blocks;
        encoder.StartRow(area, costs, levels, blocks);
        for (int x = 0; x < columns; x++)
        {
            if (row > 0) Await(ref tile.Progress[row - 1], Math.Min(x + 2, columns));
            if (_failed) return;
            encoder.Superblock(x * 16, row * 16);
            if (x < columns - 1) Advance(ref tile.Progress[row], x + 1);
        }
        Advance(ref tile.Progress[row], columns);
        Write(tile, columns);
    }

    /// <summary>Writes the finished rows of a tile, unless another thread does it already.</summary>
    private void Write(Tile tile, int columns)
    {
        while (!_failed)
        {
            int row;
            lock (tile)
            {
                row = tile.Written;
                if (tile.Writing || row == tile.Rows || Volatile.Read(ref tile.Progress[row]) < columns) return;
                tile.Writing = true;
            }
            Av1CodedBlocks blocks = tile.Blocks[row]!;
            tile.Writer.Row(row * 16, blocks);
            tile.Blocks[row] = null;
            lock (_free) _free.Push(blocks);
            if (row + _lag < tile.Rows)
            {
                (Av1Costs costs, Av1LevelCosts levels) = tile.Snapshots[row % tile.Snapshots.Length];
                costs.Update(tile.Writer.Symbols.Cdf);
                levels.Update(costs);
            }
            lock (tile) tile.Writing = false;
            Advance(ref tile.Written, row + 1);
        }
    }

    // ---- Headers ----

    private ref struct BitWriter(Span<byte> data)
    {
        private readonly Span<byte> _data = data;
        private int _bit;

        public readonly int Bytes => (_bit + 7) >> 3;

        public void Bits(int value, int count)
        {
            while (count-- > 0)
            {
                _data[_bit >> 3] |= (byte)((value >> count & 1) << (7 - (_bit & 7)));
                _bit++;
            }
        }

        public void Flag(bool value) => Bits(value ? 1 : 0, 1);
    }

    /// <summary>The lowest level that a picture of this size fits in, as the bitstream numbers them.</summary>
    private static int Level(int width, int height)
    {
        ReadOnlySpan<int> limits =
        [
            0, 147456, 2048, 1152, 1, 278784, 2816, 1584, 4, 665856, 4352, 2448, 5, 1065024, 5504, 3096,
            8, 2359296, 6144, 3456, 12, 8912896, 8192, 4352, 16, 35651584, 16384, 8704,
        ];
        for (int i = 0; i < limits.Length; i += 4)
            if ((long)width * height <= limits[i + 1] && width <= limits[i + 2] && height <= limits[i + 3]) return limits[i];
        return 31;
    }

    private static int WriteSequenceHeader(Span<byte> d, int width, int height, int depth, ChromaFormat chroma, int profile, int level, NclxColor? color, bool fullRange)
    {
        var w = new BitWriter(d);
        w.Bits(profile, 3);
        w.Bits(3, 2); // a still picture with a reduced header
        w.Bits(level, 5);
        int widthBits = System.Numerics.BitOperations.Log2((uint)Math.Max(width - 1, 1)) + 1, heightBits = System.Numerics.BitOperations.Log2((uint)Math.Max(height - 1, 1)) + 1;
        w.Bits(widthBits - 1, 4);
        w.Bits(heightBits - 1, 4);
        w.Bits(width - 1, widthBits);
        w.Bits(height - 1, heightBits);
        w.Bits(0, 1); // superblocks of 64x64
        w.Bits(0, 1); // no filter intra
        w.Bits(1, 1); // edges of directional modes are filtered
        w.Bits(0, 3); // no super-resolution, CDEF, restoration
        w.Flag(depth > 8);
        if (profile == 2 && depth > 8) w.Flag(depth == 12);
        if (profile != 1) w.Flag(chroma == ChromaFormat.Monochrome);
        w.Flag(color is not null);
        if (color is { } c)
        {
            w.Bits(c.Primaries, 8);
            w.Bits(c.Transfer, 8);
            w.Bits(c.Matrix, 8);
        }
        bool rgb = chroma != ChromaFormat.Monochrome && color is { Primaries: 1, Transfer: 13, Matrix: 0 };
        if (!rgb)
        {
            w.Flag(fullRange);
            if (profile == 2 && depth == 12 && chroma != ChromaFormat.Monochrome)
            {
                w.Flag(chroma != ChromaFormat.Yuv444);
                if (chroma != ChromaFormat.Yuv444) w.Flag(chroma == ChromaFormat.Yuv420);
            }
            if (chroma == ChromaFormat.Yuv420) w.Bits(0, 2);
        }
        if (chroma != ChromaFormat.Monochrome) w.Flag(false); // one quantiser for both chroma planes
        w.Flag(false); // no film grain
        w.Flag(true); // the end
        return w.Bytes;
    }

    private static int WriteFrameHeader(Span<byte> d, int baseQ, int filterLevel, bool monochrome, bool screen, (int Least, int Most, int Chosen) columns,
        (int Least, int Most, int Chosen) rows)
    {
        var w = new BitWriter(d);
        w.Flag(false); // distributions adapt
        w.Flag(screen); // palettes
        if (screen) w.Flag(true); // whole motion vectors, without meaning here
        w.Flag(false); // shown in its own size
        if (screen) w.Flag(false); // no block copies
        w.Flag(true); // uniform tiles
        for (int i = columns.Least; i < columns.Most; i++)
        {
            w.Flag(i < columns.Chosen);
            if (i == columns.Chosen) break;
        }
        for (int i = rows.Least; i < rows.Most; i++)
        {
            w.Flag(i < rows.Chosen);
            if (i == rows.Chosen) break;
        }
        if (columns.Chosen + rows.Chosen != 0)
        {
            w.Bits(0, columns.Chosen + rows.Chosen);
            w.Bits(3, 2); // tile sizes of 4 bytes
        }
        w.Bits(baseQ, 8);
        w.Flag(false);
        if (!monochrome) w.Bits(0, 2);
        w.Flag(false); // no quantiser matrices
        w.Flag(false); // no segments
        if (baseQ != 0)
        {
            w.Flag(false); // the quantiser does not vary
            w.Bits(filterLevel, 6);
            w.Bits(filterLevel, 6);
            if (!monochrome && filterLevel != 0)
            {
                w.Bits(filterLevel, 6);
                w.Bits(filterLevel, 6);
            }
            w.Bits(0, 3);
            w.Flag(false);
            w.Flag(true); // transform sizes per block
        }
        w.Flag(false); // all transform types
        return w.Bytes;
    }

    private static int Log2Ceiling(int unit, int target)
    {
        int k = 0;
        while (unit << k < target) k++;
        return k;
    }

    /// <summary>The filter level libaom takes for key frames when it does not search.</summary>
    private static int FilterLevel(int ac, int depth) => Math.Clamp(depth switch
    {
        8 => (ac * 17563 - 421574 + (1 << 17)) >> 18,
        10 => ((ac * 20723 + 4060632 + (1 << 19)) >> 20) - 4,
        _ => ((ac * 20723 + 16242526 + (1 << 21)) >> 22) - 4,
    }, 0, 63);

    private static int WriteObuHeader(Span<byte> d, int type, int length)
    {
        d[0] = (byte)(type << 3 | 2);
        int at = 1;
        do
        {
            d[at++] = (byte)(length & 0x7F | (length > 0x7F ? 0x80 : 0));
            length >>= 7;
        }
        while (length != 0);
        return at;
    }

    // ---- The whole picture ----

    /// <param name="baseQ">Quantiser index, 0 for lossless.</param>
    /// <param name="effort">0 the fastest search.</param>
    internal static EncodedPicture Encode(YuvPicture picture, int baseQ, int effort, NclxColor? color, bool fullRange)
    {
        int width = picture.Width, height = picture.Height, depth = picture.LumaDepth;
        if (width > 65536 || height > 65536) throw new MagickException($"width or height exceeds limit {width}x{height}");
        if (depth is not (8 or 10 or 12)) throw new MagickException($"AV1: {depth} bits per sample are not possible");
        ChromaFormat chroma = picture.Chroma;
        bool monochrome = chroma == ChromaFormat.Monochrome;
        int profile = chroma == ChromaFormat.Yuv422 || depth == 12 ? 2 : chroma == ChromaFormat.Yuv444 ? 1 : 0, level = Level(width, height);
        int layout = chroma switch { ChromaFormat.Monochrome => 0, ChromaFormat.Yuv420 => 1, ChromaFormat.Yuv422 => 2, _ => 3 };

        int sbw = (width + 63) >> 6, sbh = (height + 63) >> 6;
        int columns = Log2Ceiling(64, sbw), maxColumns = Log2Ceiling(1, Math.Min(sbw, 64)), maxRows = Log2Ceiling(1, Math.Min(sbh, 64));
        int least = Math.Max(Log2Ceiling(MaxTileArea >> 12, sbw * sbh), columns), leastRows = Math.Max(least - columns, 0);

        Av1Picture source = Pad(picture, layout);
        bool screen = Av1Palette.IsGraphic(source);
        using var encoder = new Av1Encoder(source, layout, baseQ, effort, screen, columns, leastRows);
        encoder.Run();
        DebugCoded?.Invoke(encoder._coded);

        Span<byte> sequence = stackalloc byte[64], frame = stackalloc byte[64], obu = stackalloc byte[16];
        sequence.Clear();
        frame.Clear();
        int sequenceLength = WriteSequenceHeader(sequence, width, height, depth, chroma, profile, level, color, fullRange);
        int frameLength = WriteFrameHeader(frame, baseQ, FilterLevel(Av1Tables.Dequant[(depth - 8) / 2 * 512 + baseQ * 2 + 1], depth), monochrome, screen,
            (columns, maxColumns, columns), (leastRows, maxRows, leastRows));
        Tile[] tiles = encoder._tiles;
        long size = frameLength + (tiles.Length > 1 ? 1 : 0);
        foreach (Tile t in tiles) size += t.Writer.Symbols.Finish().Length + 4;
        size -= 4;
        if (size > int.MaxValue - 256) throw new MagickException("AV1: picture is too large");

        int sequenceObu = WriteObuHeader(obu, 1, sequenceLength);
        var config = new byte[4 + sequenceObu + sequenceLength];
        config[0] = 0x81;
        config[1] = (byte)(profile << 5 | level);
        config[2] = (byte)((depth > 8 ? 0x40 : 0) | (depth == 12 ? 0x20 : 0) | (monochrome ? 0x10 : 0) | (layout < 3 ? 8 : 0) | (layout < 2 ? 4 : 0));
        obu[..sequenceObu].CopyTo(config.AsSpan(4));
        sequence[..sequenceLength].CopyTo(config.AsSpan(4 + sequenceObu));

        int frameObu = WriteObuHeader(obu, 6, (int)size);
        var data = new byte[config.Length - 4 + frameObu + (int)size];
        config.AsSpan(4).CopyTo(data);
        int at = config.Length - 4;
        obu[..frameObu].CopyTo(data.AsSpan(at));
        at += frameObu;
        frame[..frameLength].CopyTo(data.AsSpan(at));
        at += frameLength;
        if (tiles.Length > 1) at++; // all tiles in one group
        for (int i = 0; i < tiles.Length; i++)
        {
            ReadOnlySpan<byte> bytes = tiles[i].Writer.Symbols.Bytes;
            if (i < tiles.Length - 1)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), (uint)bytes.Length - 1);
                at += 4;
            }
            bytes.CopyTo(data.AsSpan(at));
            at += bytes.Length;
        }
        return new EncodedPicture(config, data, width, height);
    }

    /// <summary>Copies a picture and repeats its last pixels up to whole blocks of 8x8.</summary>
    private static Av1Picture Pad(YuvPicture picture, int layout)
    {
        int width = (picture.Width + 7) & ~7, height = (picture.Height + 7) & ~7;
        var p = new Av1Picture(width, height, picture.LumaDepth, layout is 1 or 2 ? 1 : 0, layout == 1 ? 1 : 0, layout == 0);
        for (int c = 0; c < p.PlaneCount; c++)
        {
            int sx = c == 0 ? 0 : p.SubsamplingX, sy = c == 0 ? 0 : p.SubsamplingY, w = (picture.Width + sx) >> sx, h = (picture.Height + sy) >> sy;
            for (int y = 0; y < p.PlaneHeight(c); y++)
            {
                Span<ushort> d = p.Row(c, y);
                if (y >= h)
                {
                    p.Row(c, h - 1).CopyTo(d);
                    continue;
                }
                picture.Row(c, y)[..w].CopyTo(d);
                d[w..].Fill(d[w - 1]);
            }
        }
        return p;
    }
}
