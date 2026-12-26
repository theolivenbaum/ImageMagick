using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Decodes one frame. The work is cut into superblock rows and stages (parsing, reconstruction, deblocking of the edges between
/// columns, then of those between rows, CDEF, restoration), and each piece runs as soon as those it depends on are done. A
/// single thread takes the latest stage first, so that the pixels are still in the cache.
/// </summary>
/// <remarks>
/// No thread but the caller's ever waits: the others return to the pool when there is nothing to do, and new ones are
/// started when there is.
/// </remarks>
internal sealed class Av1FrameDecoder : IDisposable
{
    private enum Stage { None, Parse, Reconstruct, Vertical, Horizontal, Cdef, Restore }

    private struct Job
    {
        public Stage Stage;
        public int Tile, Row, From, To;
        public Av1BlockList? List;
    }

    /// <summary>Working memory of a thread.</summary>
    private sealed class Worker
    {
        public readonly Av1Reconstruct Reconstruct = new();
        public Av1Deblock? Deblock;
        public Av1Restoration? Restoration;
    }

    private sealed class TileState
    {
        public required Av1TileParser Parser;
        public Av1Reconstruct.Tile Area;
        public int FirstRow, Rows, Columns;
        public bool Parsing;
        public int Parsed;
        /// <summary>Per row: its blocks, superblocks that are done, and whether a thread is at it.</summary>
        public required Av1BlockList?[] Lists;
        public required int[] Progress;
        public required bool[] Busy;
        /// <summary>First row that is not finished.</summary>
        public int Oldest;
    }

    private readonly object _gate = new();
    private readonly Av1Frame _frame;
    private readonly TileState[] _tiles;
    private readonly int _rows, _threads, _lead, _lag;
    private readonly Av1Picture _coded;
    private Av1Picture? _enhanced, _wide, _restored;
    private readonly Av1StripeEdges? _edges;
    /// <summary>Working memory that does not depend on the picture is kept for the next one.</summary>
    private static readonly ConcurrentBag<Worker> s_workers = [];
    private readonly Stack<Av1BlockList> _lists = new();

    // Tiles still missing per row, and the stages that are done per row. A stage starts its rows in order.
    private readonly int[] _missing;
    private readonly bool[] _vertical, _horizontal, _enhance;
    private int _nextVertical, _nextHorizontal, _nextCdef, _nextRestore;
    private int _left, _active, _openLists;
    private bool _waiting;
    private Exception? _failure;

    private Av1FrameDecoder(Av1SequenceHeader s, Av1FrameHeader h, byte[] data, ReadOnlySpan<Av1Decoder.TileData> tiles)
    {
        _frame = new Av1Frame(s, h);
        Av1Frame f = _frame;
        _coded = NewPicture(h.Width);
        bool restore = f.Restoration[0] is not null || f.Restoration[1] is not null || f.Restoration[2] is not null;
        if (f.Cdef) _enhanced = NewPicture(h.Width);
        if (h.SuperResolution) _wide = NewPicture(h.UpscaledWidth);
        if (restore)
        {
            _restored = NewPicture(h.UpscaledWidth);
            _edges = new Av1StripeEdges(f);
        }

        _rows = (f.Height4 + f.Sb4 - 1) / f.Sb4;
        _threads = RowParallel.ThreadCount(_rows * 4, (long)f.Width4 * f.Sb4 * 4 * 12);
        _lead = 2 + 2 * _threads;
        // Superblocks a row stays behind the one above it; copies from the same picture may reach further to the right.
        _lag = h.IntraBlockCopy ? 6 : 2;
        _missing = new int[_rows];
        _vertical = new bool[_rows];
        _horizontal = new bool[_rows];
        _enhance = new bool[_rows];
        bool filters = f.Cdef || h.SuperResolution || restore;
        _nextVertical = _nextHorizontal = f.LoopFilter ? 0 : _rows;
        _nextCdef = filters ? 0 : _rows;
        _nextRestore = restore ? 0 : _rows;

        _tiles = new TileState[h.TileColumns * h.TileRows];
        for (int ty = 0, i = 0; ty < h.TileRows; ty++)
            for (int tx = 0; tx < h.TileColumns; tx++, i++)
            {
                var parser = new Av1TileParser(f, data, tiles[i].Start, tiles[i].Length, tx, ty);
                int rows = (parser.RowEnd - parser.RowStart + f.Sb4 - 1) / f.Sb4;
                _tiles[i] = new TileState
                {
                    Parser = parser, Rows = rows, FirstRow = parser.RowStart / f.Sb4,
                    Columns = (parser.ColumnEnd - parser.ColumnStart + f.Sb4 - 1) / f.Sb4,
                    Area = new Av1Reconstruct.Tile(parser.ColumnStart, parser.ColumnEnd, parser.RowStart, parser.RowEnd),
                    Lists = new Av1BlockList?[rows], Progress = new int[rows], Busy = new bool[rows],
                };
                for (int r = 0; r < rows; r++) _missing[_tiles[i].FirstRow + r]++;
                _left += rows;
            }
        _left += (_rows - _nextVertical) * 2 + (_rows - _nextCdef) + (_rows - _nextRestore);

        Av1Picture NewPicture(int width) => new(width, h.Height, s.BitDepth, s.SubsamplingX, s.SubsamplingY, s.Monochrome);
    }

    internal static Av1Picture Decode(Av1SequenceHeader s, Av1FrameHeader h, byte[] data, ReadOnlySpan<Av1Decoder.TileData> tiles)
    {
        using var d = new Av1FrameDecoder(s, h, data, tiles);
        return d.Run();
    }

    private Av1Picture Run()
    {
        _active = 1;
        Work(true);
        if (_failure is not null) ExceptionDispatchInfo.Throw(_failure);

        Av1Picture result = _wide ?? _enhanced ?? _coded;
        if (_restored is not null)
        {
            // Planes that are not restored come from the stage before.
            for (int p = 0; p < result.PlaneCount; p++)
                if (_frame.Restoration[p] is not null) (result.Planes[p], _restored.Planes[p]) = (_restored.Planes[p], result.Planes[p]);
        }
        return result;
    }

    public void Dispose()
    {
        Av1Picture result = _wide ?? _enhanced ?? _coded;
        _restored?.Dispose();
        if (result != _enhanced) _enhanced?.Dispose();
        if (result != _coded) _coded.Dispose();
        if (_failure is not null) result.Dispose();
        _edges?.Dispose();
        foreach (TileState t in _tiles)
            foreach (Av1BlockList? l in t.Lists) l?.Dispose();
        while (_lists.TryPop(out Av1BlockList? l)) l.Dispose();
        _frame.Dispose();
    }

    /// <summary>Runs jobs until there are none, or on the calling thread until all are finished.</summary>
    private void Work(bool caller)
    {
        Worker? worker = null;
        Monitor.Enter(_gate);
        try
        {
            while (true)
            {
                if (_failure is null && Take(out Job job))
                {
                    if (_active < _threads || _waiting) Wake();
                    worker ??= s_workers.TryTake(out Worker? w) ? w : new Worker();
                    Monitor.Exit(_gate);
                    Exception? failure = null;
                    try
                    {
                        Cancellation.Check();
                        Execute(ref job, worker);
                    }
                    catch (Exception e) { failure = e; }
                    finally { Monitor.Enter(_gate); }
                    if (failure is null) Finish(in job);
                    else
                    {
                        _failure ??= failure;
                        job.List?.Dispose();
                        if (job.Stage == Stage.Reconstruct) _tiles[job.Tile].Lists[job.Row] = null;
                    }
                    continue;
                }
                if (!caller) break;
                if (_active == 1 && (_failure is not null || _left == 0)) break;
                if (_active == 1) throw new InvalidOperationException("AV1: no work left, but the frame is not complete");
                _waiting = true;
                _active--;
                Monitor.Wait(_gate);
                _active++;
                _waiting = false;
            }
            if (worker is not null && s_workers.Count < RowParallel.MaxThreads) s_workers.Add(worker);
            _active--;
            if (_waiting) Monitor.Pulse(_gate);
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>Gets another thread to look for work if there is some.</summary>
    private void Wake()
    {
        if (!Peek()) return;
        if (_waiting) Monitor.Pulse(_gate);
        else if (_active < _threads)
        {
            _active++;
            ThreadPool.QueueUserWorkItem(static d => d.Work(false), this, preferLocal: false);
        }
    }

    private bool Peek()
    {
        (int v, int h, int c, int r) = (_nextVertical, _nextHorizontal, _nextCdef, _nextRestore);
        bool found = TakeFilter(out _);
        (_nextVertical, _nextHorizontal, _nextCdef, _nextRestore) = (v, h, c, r);
        return found || FindParse() >= 0 || FindReconstruct(out _, out _) >= 0;
    }

    private bool Take(out Job job)
    {
        // With more threads the parser must not fall behind: nobody else can do its work.
        int t = _threads > 1 ? FindParse() : -1;
        if (t < 0 && TakeFilter(out job)) return true;
        job = default;
        if (t < 0)
        {
            int r = FindReconstruct(out t, out int limit);
            if (r >= 0)
            {
                TileState s = _tiles[t];
                s.Busy[r] = true;
                job = new Job { Stage = Stage.Reconstruct, Tile = t, Row = r, From = s.Progress[r], To = limit, List = s.Lists[r] };
                return true;
            }
            t = _threads > 1 ? -1 : FindParse();
        }
        if (t < 0) return false;
        _tiles[t].Parsing = true;
        _openLists++;
        job = new Job { Stage = Stage.Parse, Tile = t, Row = _tiles[t].Parsed, List = _lists.TryPop(out Av1BlockList? l) ? l : new Av1BlockList() };
        return true;
    }

    private bool TakeFilter(out Job job)
    {
        job = default;
        int n = _nextRestore;
        if (n < _rows && _enhance[n] && (n == 0 || _enhance[n - 1]))
        {
            _nextRestore++;
            job = new Job { Stage = Stage.Restore, Row = n };
            return true;
        }
        n = _nextCdef;
        if (n < _rows && Ready(n) && (n == 0 || Ready(n - 1)) && (n + 1 == _rows || Ready(n + 1)))
        {
            _nextCdef++;
            job = new Job { Stage = Stage.Cdef, Row = n };
            return true;
        }
        n = _nextHorizontal;
        if (n < _rows && _vertical[n] && (n == 0 || _vertical[n - 1]))
        {
            _nextHorizontal++;
            job = new Job { Stage = Stage.Horizontal, Row = n };
            return true;
        }
        n = _nextVertical;
        if (n < _rows && _missing[n] == 0 && (n + 1 == _rows || _missing[n + 1] == 0))
        {
            _nextVertical++;
            job = new Job { Stage = Stage.Vertical, Row = n };
            return true;
        }
        return false;
    }

    /// <summary>Whether the rows are ready for CDEF as far as deblocking goes.</summary>
    private bool Ready(int row) => _frame.LoopFilter ? _horizontal[row] : _missing[row] == 0;

    private int FindParse()
    {
        if (_openLists >= Math.Max(_lead, _threads > 1 ? _frame.Header.TileColumns : 1)) return -1;
        int best = -1;
        for (int i = 0; i < _tiles.Length; i++)
        {
            TileState t = _tiles[i];
            if (t.Parsing || t.Parsed == t.Rows) continue;
            if (best < 0 || t.FirstRow + t.Parsed < _tiles[best].FirstRow + _tiles[best].Parsed) best = i;
        }
        return best;
    }

    private int FindReconstruct(out int tile, out int limit)
    {
        for (tile = 0; tile < _tiles.Length; tile++)
        {
            TileState t = _tiles[tile];
            for (int r = t.Oldest; r < t.Parsed; r++)
            {
                if (t.Busy[r] || t.Lists[r] is null) continue;
                limit = r == 0 || t.Progress[r - 1] == t.Columns ? t.Columns : t.Progress[r - 1] - _lag;
                // A piece should be worth the visit, unless it is the end of the row.
                if (limit > t.Progress[r]) return r;
            }
        }
        limit = 0;
        return -1;
    }

    private void Execute(ref Job job, Worker w)
    {
        Av1Frame f = _frame;
        int y4 = job.Row * f.Sb4;
        switch (job.Stage)
        {
            case Stage.Parse:
                TileState t = _tiles[job.Tile];
                t.Parser.ParseRow(t.Area.RowStart + y4, job.List!);
                break;
            case Stage.Reconstruct:
                t = _tiles[job.Tile];
                for (int x = job.From; x < job.To; x++)
                {
                    w.Reconstruct.Superblock(f, _coded, in t.Area, job.List!, x);
                    if (_threads == 1) continue;
                    lock (_gate)
                    {
                        if (_failure is not null) return;
                        t.Progress[job.Row] = x + 1;
                        // Go on as far as the row above got in the meantime.
                        if (job.Row > 0 && job.To < t.Columns)
                            job.To = t.Progress[job.Row - 1] == t.Columns ? t.Columns : Math.Max(job.To, t.Progress[job.Row - 1] - _lag);
                        if (job.Row + 1 < t.Parsed && !t.Busy[job.Row + 1] && x + 1 - _lag > t.Progress[job.Row + 1] && (_waiting || _active < _threads))
                            Wake();
                    }
                }
                break;
            case Stage.Vertical:
                (w.Deblock ??= new Av1Deblock()).Vertical(f, _coded, y4, f.Sb4);
                break;
            case Stage.Horizontal:
                (w.Deblock ??= new Av1Deblock()).Horizontal(f, _coded, y4, f.Sb4);
                break;
            case Stage.Cdef:
                _edges?.Save(f, _coded, y4, f.Sb4);
                if (_enhanced is not null) Av1Cdef.Run(f, _coded, _enhanced, y4, f.Sb4);
                if (_wide is not null) Av1Superres.Run(f, _enhanced ?? _coded, _wide, y4, f.Sb4);
                break;
            case Stage.Restore:
                (w.Restoration ??= new Av1Restoration()).Run(f, _wide ?? _enhanced ?? _coded, _restored!, _edges!, y4, f.Sb4);
                break;
        }
    }

    private void Finish(in Job job)
    {
        switch (job.Stage)
        {
            case Stage.Parse:
                TileState t = _tiles[job.Tile];
                t.Lists[job.Row] = job.List;
                t.Parsing = false;
                t.Parsed++;
                return;
            case Stage.Reconstruct:
                t = _tiles[job.Tile];
                t.Busy[job.Row] = false;
                t.Progress[job.Row] = job.To;
                if (job.To < t.Columns) return;
                _lists.Push(t.Lists[job.Row]!);
                _openLists--;
                t.Lists[job.Row] = null;
                while (t.Oldest < t.Rows && t.Progress[t.Oldest] == t.Columns) t.Oldest++;
                _missing[t.FirstRow + job.Row]--;
                break;
            case Stage.Vertical: _vertical[job.Row] = true; break;
            case Stage.Horizontal: _horizontal[job.Row] = true; break;
            case Stage.Cdef: _enhance[job.Row] = true; break;
        }
        _left--;
    }
}
