using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// Decodes the first picture of a bitstream of I slices (H.265 clauses 7 to 9). Wavefront rows, tiles and slices are decoded
/// in parallel.
/// </summary>
internal sealed class HevcDecoder : IDisposable
{
    /// <summary>CTUs that one thread decodes on its own: a substream, or a segment whose substreams are not all given.</summary>
    /// <param name="Start">In tile scan order, like <paramref name="End"/>.</param>
    private readonly record struct Job(SliceHeader Slice, int Substream, int Start, int End);

    private readonly SequenceParameters?[] _sequenceSets = new SequenceParameters?[16];
    private readonly PictureParameters?[] _pictureSets = new PictureParameters?[64];
    private readonly List<byte[]> _buffers = [];
    private readonly List<SliceHeader> _slices = [];
    private SequenceParameters? _sps;
    private PictureParameters? _pps;

    private readonly List<Job> _jobs = [];
    private HevcPicture _picture = null!;
    private int[] _done = [];
    private byte[] _rowStates = [], _segmentStates = [];
    private int _nextJob;
    private volatile ExceptionDispatchInfo? _failure;

    /// <param name="config">HEVCDecoderConfigurationRecord (ISO/IEC 14496-15, 8.3.3.1).</param>
    /// <param name="data">NAL units, each after its length.</param>
    public static YuvPicture Decode(ReadOnlySpan<byte> config, ReadOnlySpan<byte> data)
    {
        using HevcDecoder decoder = new();
        if (config.Length < 23) throw CoderSupport.Truncated();
        int lengthSize = (config[21] & 3) + 1, arrays = config[22];
        ReadOnlySpan<byte> rest = config[23..];
        for (int i = 0; i < arrays; i++)
        {
            if (rest.Length < 3) throw CoderSupport.Truncated();
            int count = BinaryPrimitives.ReadUInt16BigEndian(rest[1..]);
            rest = rest[3..];
            for (int k = 0; k < count; k++) decoder.AddUnit(NextUnit(ref rest, 2));
        }
        while (!data.IsEmpty && decoder.AddUnit(NextUnit(ref data, lengthSize))) { }
        return decoder.DecodePicture();
    }

    private static ReadOnlySpan<byte> NextUnit(ref ReadOnlySpan<byte> data, int lengthSize)
    {
        if (data.Length < lengthSize) throw CoderSupport.Truncated();
        uint length = 0;
        for (int i = 0; i < lengthSize; i++) length = length << 8 | data[i];
        if (length > data.Length - lengthSize) throw CoderSupport.Truncated();
        ReadOnlySpan<byte> unit = data.Slice(lengthSize, (int)length);
        data = data[(lengthSize + (int)length)..];
        return unit;
    }

    /// <returns>False once the picture is complete.</returns>
    private bool AddUnit(ReadOnlySpan<byte> unit)
    {
        if (unit.Length < 2) return true;
        int type = unit[0] >> 1 & 63, layer = (unit[0] & 1) << 5 | unit[1] >> 3;
        if (layer != 0) return true;
        if (type is not (<= 9 or >= 16 and <= 21 or 33 or 34)) return true;
        ReadOnlySpan<byte> source = unit[2..];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(source.Length + 1);
        _buffers.Add(buffer);
        List<int> escapes = [];
        int length = Unescape(source, buffer, escapes);
        if (type < 32)
        {
            SliceHeader? slice = SliceHeader.Parse(type, buffer, length, escapes, _slices.Count == 0 ? null : _slices[^1], _pictureSets, _sequenceSets, ref _sps, ref _pps);
            if (slice is null) return false;
            _slices.Add(slice);
            return true;
        }
        HevcBitReader reader = new(buffer.AsSpan(0, length));
        if (type == 33)
        {
            SequenceParameters s = SequenceParameters.Parse(ref reader);
            _sequenceSets[s.Id] = s;
        }
        else
        {
            PictureParameters p = PictureParameters.Parse(ref reader);
            _pictureSets[p.Id] = p;
        }
        return true;
    }

    /// <summary>Removes emulation_prevention_three_byte (7.3.1.1).</summary>
    private static int Unescape(ReadOnlySpan<byte> source, Span<byte> target, List<int> escapes)
    {
        int length = 0;
        ReadOnlySpan<byte> pattern = [0, 0, 3];
        while (true)
        {
            int at = source.IndexOf(pattern);
            if (at < 0) break;
            source[..(at + 2)].CopyTo(target[length..]);
            length += at + 2;
            escapes.Add(length);
            source = source[(at + 3)..];
        }
        source.CopyTo(target[length..]);
        return length + source.Length;
    }

    private YuvPicture DecodePicture()
    {
        if (_slices.Count == 0 || _sps is null || _pps is null) throw CoderSupport.Corrupt("no picture");
        long size = 0;
        foreach (SliceHeader s in _slices) size += s.Substreams[^1];
        HeifCodecs.CheckSize(_sps.Width, _sps.Height, size);
        using HevcPicture picture = _picture = new HevcPicture(_sps, _pps);
        int ctbs = picture.WidthInCtbs * picture.HeightInCtbs;
        _done = ArrayPool<int>.Shared.Rent(ctbs);
        _done.AsSpan(0, ctbs).Clear();
        if (_pps.WavefrontEnabled) _rowStates = ArrayPool<byte>.Shared.Rent(ctbs * SubstreamDecoder.StateLength);
        if (_pps.DependentSlices) _segmentStates = ArrayPool<byte>.Shared.Rent(_slices.Count * SubstreamDecoder.StateLength);
        MakeJobs(ctbs);

        // Chroma offsets run on from one wavefront row to the next, which only decoding in order can follow.
        int threads = _pps.WavefrontEnabled && _pps.ChromaQpOffsetLists ? 1
            : Math.Min(_jobs.Count, RowParallel.ThreadCount(picture.HeightInCtbs, (long)picture.Width << _sps.CtbLog2 + 3));
        if (threads == 1) Work();
        else Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ => Work());
        _failure?.Throw();

        LoopFilters.Run(picture);
        return picture.TakePlanes();
    }

    /// <summary>Whether a new substream begins at a CTU (7.3.8.1).</summary>
    private bool BeginsSubstream(int address)
    {
        HevcPicture p = _picture;
        int raster = p.TileToRaster[address];
        return _pps!.TilesEnabled && p.TileOf[raster] != p.TileOf[p.TileToRaster[address - 1]] || _pps.WavefrontEnabled && p.TileRowStart[raster];
    }

    private void MakeJobs(int ctbs)
    {
        int next = 0;
        for (int i = 0; i < _slices.Count; i++)
        {
            SliceHeader s = _slices[i];
            int start = _picture.RasterToTile[s.Address], end = i + 1 < _slices.Count ? _picture.RasterToTile[_slices[i + 1].Address] : ctbs;
            if (start != next || end <= start) throw CoderSupport.Corrupt("slice address");
            next = end;
            (s.Index, s.Length) = (i, end - start);
            int first = _jobs.Count, from = start;
            for (int a = start + 1; a < end; a++)
            {
                if (!BeginsSubstream(a)) continue;
                _jobs.Add(new Job(s, _jobs.Count - first, from, a));
                from = a;
            }
            _jobs.Add(new Job(s, _jobs.Count - first, from, end));
            if (_jobs.Count - first == s.Substreams.Length - 1) continue;
            // Without all entry points the segment has to be read from the start.
            _jobs.RemoveRange(first, _jobs.Count - first);
            _jobs.Add(new Job(s, 0, start, end));
        }
    }

    /// <summary>
    /// What each thread does. Jobs are taken in decoding order, so whatever a job waits for has been taken before it by a
    /// thread that is running: one thread alone never waits, and no number of threads can block one another.
    /// </summary>
    private void Work()
    {
        try
        {
            SubstreamDecoder decoder = new(_picture);
            while (_failure is null)
            {
                int job = Interlocked.Increment(ref _nextJob) - 1;
                if (job >= _jobs.Count) return;
                Decode(decoder, _jobs[job]);
            }
        }
        catch (Exception e)
        {
            _failure ??= ExceptionDispatchInfo.Capture(e);
        }
    }

    private bool WaitFor(int raster)
    {
        if (Volatile.Read(ref _done[raster]) != 0) return true;
        SpinWait spin = default;
        while (Volatile.Read(ref _done[raster]) == 0)
        {
            if (_failure is not null) return false;
            spin.SpinOnce(sleep1Threshold: -1);
        }
        return true;
    }

    private Span<byte> RowState(int raster) => _rowStates.AsSpan(raster * SubstreamDecoder.StateLength, SubstreamDecoder.StateLength);
    private Span<byte> SegmentState(int segment) => _segmentStates.AsSpan(segment * SubstreamDecoder.StateLength, SubstreamDecoder.StateLength);

    private void Decode(SubstreamDecoder decoder, Job job)
    {
        HevcPicture p = _picture;
        SliceHeader slice = job.Slice;
        decoder.Start(slice, slice.Substreams[job.Substream]);
        bool wavefront = _pps!.WavefrontEnabled;
        for (int a = job.Start; a < job.End; a++)
        {
            Cancellation.Check();
            int raster = p.TileToRaster[a], width = p.WidthInCtbs;
            bool tileStart = a == 0 || p.TileOf[raster] != p.TileOf[p.TileToRaster[a - 1]], segmentStart = raster == slice.Address;
            // Prediction reaches one CTB beyond the one above, and so do the contexts of a wavefront row.
            if (raster >= width && p.TileOf[raster - width] == p.TileOf[raster])
            {
                bool more = (raster + 1) % width != 0 && p.TileOf[raster - width + 1] == p.TileOf[raster];
                if (!WaitFor(raster - width + (more ? 1 : 0))) return;
            }

            // 9.3.1 and 8.6.1.
            if (segmentStart || a == job.Start) decoder.ResetChromaQpOffsets();
            if (tileStart) decoder.InitialiseState(slice);
            else if (wavefront && p.TileRowStart[raster])
            {
                int above = raster - width + 1;
                if ((raster + 1) % width != 0 && raster >= width && p.TileOf[above] == p.TileOf[raster] && p.RasterToTile[above] >= p.RasterToTile[slice.SliceAddress])
                    decoder.LoadState(RowState(raster - width));
                else decoder.InitialiseState(slice);
                decoder.ResetQp();
            }
            else if (segmentStart)
            {
                if (slice.Dependent)
                {
                    if (!WaitFor(p.TileToRaster[a - 1])) return;
                    decoder.LoadState(SegmentState(slice.Index - 1));
                }
                else decoder.InitialiseState(slice);
            }

            decoder.DecodeCtu(raster);
            // The state after the second CTB of a row is what the next row starts with. It is filed under the first.
            if (wavefront && !p.TileRowStart[raster] && p.TileRowStart[raster - 1]) decoder.SaveState(RowState(raster - 1));

            bool last = decoder.EndOfSlice();
            bool expected = a + 1 == job.End && p.RasterToTile[slice.Address] + slice.Length == job.End;
            if (last != expected) throw CoderSupport.Truncated();
            if (last) { if (_pps.DependentSlices) decoder.SaveState(SegmentState(slice.Index)); }
            else if (BeginsSubstream(a + 1)) decoder.EndSubstream();
            Volatile.Write(ref _done[raster], 1);
        }
    }

    public void Dispose()
    {
        foreach (byte[] b in _buffers) ArrayPool<byte>.Shared.Return(b);
        if (_done.Length > 0) ArrayPool<int>.Shared.Return(_done);
        if (_rowStates.Length > 0) ArrayPool<byte>.Shared.Return(_rowStates);
        if (_segmentStates.Length > 0) ArrayPool<byte>.Shared.Return(_segmentStates);
    }
}
