using System.Buffers;
using System.Runtime.ExceptionServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// VP8 (lossy WebP) encoder: port of libwebp's enc/. This part holds the state, the choice of quantisers and the search
/// for size or quality; decisions are the same as those of the original, so the stream is too.
/// </summary>
/// <remarks>
/// Macroblocks are decided on by several threads in a wavefront: a row stays two macroblocks behind the one above.
/// Coding costs only change between runs of macroblocks, so that does not alter the result.
/// </remarks>
internal sealed partial class Vp8Encoder : IDisposable
{
    private enum Search { None, Basic, Trellis, TrellisAll }

    /// <summary>VP8SegmentInfo.</summary>
    private sealed class Segment
    {
        internal Vp8Quantizer? Y1, Y2, Uv;
        internal int Alpha, Beta, Quantizer, Strength, MaxEdge, MinDistortion;
        internal int LambdaI4, LambdaI16, LambdaUv, LambdaMode, LambdaTrellisI4, LambdaTrellisI16, LambdaSpectrum;
        internal long I4Penalty;

        internal Segment Clone() => (Segment)MemberwiseClone();
    }

    private struct Macroblock
    {
        internal bool Is16, Skip;
        internal byte UvMode, Segment, Alpha;
    }

    private const int MaxPartition0 = 1 << 19, MaxPartition = 1 << 24;
    private const long Partition0Limit = (MaxPartition0 - 2048L) << 11;
    private const int HeaderEstimate = 12 + 8 + 10;

    private readonly WebPConfig _config;
    private readonly Vp8Picture _picture;
    private readonly int _mbWidth, _mbHeight, _predStride;
    private readonly Macroblock[] _macroblocks;
    /// <summary>Luma modes of 4x4 blocks, with a border above and to the left.</summary>
    private readonly byte[] _modes;
    private readonly Segment[] _segments = [new(), new(), new(), new()];
    private readonly Vp8Costs _costs = new();
    private readonly byte[] _segmentProbabilities = [255, 255, 255];
    private readonly Vp8BoolWriter[] _parts;
    private readonly Search _search;
    private readonly bool _useTokens, _diffuse;

    private int _segmentCount, _baseQuantizer, _alpha, _uvAlpha, _uvDcDelta, _uvAcDelta;
    private bool _updateMap;
    private int _segmentMapSize;
    private int _filterLevel, _filterSharpness;
    private int _skipCount, _skipProbability;
    private bool _useSkip;
    private int _maxI4Bits;
    private readonly long _headerLimit;

    private Vp8Encoder(Vp8Picture picture, WebPConfig config)
    {
        (_picture, _config) = (picture, config);
        (_mbWidth, _mbHeight) = (picture.MbWidth, picture.MbHeight);
        _predStride = 4 * _mbWidth + 1;
        _macroblocks = new Macroblock[_mbWidth * _mbHeight];
        _modes = new byte[_predStride * (4 * _mbHeight + 1)];
        _search = config.Method switch { >= 6 => Search.TrellisAll, 5 => Search.Trellis, >= 3 => Search.Basic, _ => Search.None };
        int limit = 100 - config.PartitionLimit;
        _maxI4Bits = 256 * 16 * 16 * (limit * limit) / (100 * 100);
        _headerLimit = 256L * 510 * 8 * 1024 / (_mbWidth * _mbHeight);
        _useTokens = _search != Search.None && !config.LowMemory;
        _diffuse = config.Quality <= 98 || config.Pass > 1;
        _segmentCount = config.Segments;
        _updateMap = _segmentCount > 1;
        _parts = new Vp8BoolWriter[_useTokens ? 1 : 1 << config.Partitions];
        for (int i = 0; i < _parts.Length; i++) _parts[i] = new Vp8BoolWriter();
        InitializeDecisions();
    }

    public void Dispose()
    {
        foreach (Vp8BoolWriter part in _parts) part.Dispose();
    }

    /// <summary>Returns the payload of a VP8 chunk.</summary>
    internal static byte[] Encode(Vp8Picture picture, WebPConfig config)
    {
        using Vp8Encoder encoder = new(picture, config);
        encoder.Analyze();
        if (encoder._useTokens) encoder.TokenLoop();
        else encoder.DirectLoop();
        foreach (Vp8BoolWriter part in encoder._parts) part.Finish();
        encoder.AdjustFilterStrength();
        return encoder.Assemble();
    }

    // ---- Quantisers ----

    private static double Compression(double q) => Math.Pow(q < 0.75 ? q * (2.0 / 3) : 2 * q - 1, 1 / 3.0);

    private static double JpegCompression(double q, double alpha)
    {
        const double Min = 0.30, Max = 0.85, ExpMin = 0.4, ExpMax = 0.9;
        double slope = (ExpMin - ExpMax) / (Max - Min);
        return Math.Pow(q, alpha > Max ? ExpMin : alpha < Min ? ExpMax : ExpMax + slope * (alpha - Min));
    }

    /// <summary>VP8SetSegmentParams.</summary>
    private void SetSegmentParameters(float quality)
    {
        double amplitude = 0.9 * _config.NoiseShaping / 100 / 128, q = quality / 100.0;
        double compression = _config.EmulateJpegSize ? JpegCompression(q, _alpha / 255.0) : Compression(q);
        for (int i = 0; i < _segmentCount; i++)
            _segments[i].Quantizer = Math.Clamp((int)(127 * (1 - Math.Pow(compression, 1 - amplitude * _segments[i].Alpha))), 0, 127);
        _baseQuantizer = _segments[0].Quantizer;
        for (int i = _segmentCount; i < 4; i++) _segments[i].Quantizer = _baseQuantizer;

        _uvAcDelta = Math.Clamp((_uvAlpha - 64) * (6 - -4) / (100 - 30) * _config.NoiseShaping / 100, -4, 6);
        _uvDcDelta = Math.Clamp(-4 * _config.NoiseShaping / 100, -15, 15);

        foreach (Segment s in _segments)
        {
            int step = Vp8Tables.AcSteps[s.Quantizer] >> 2;
            int strength = Vp8EncoderTables.LevelsFromDelta[_filterSharpness * 64 + Math.Min(step, 63)] * (5 * _config.FilterStrength) / (256 + s.Beta);
            s.Strength = strength < 2 ? 0 : Math.Min(strength, 63);
        }
        _filterLevel = _segments[0].Strength;
        // The first pass computes the levels before the sharpness is known; the original has it that way.
        _filterSharpness = _config.FilterSharpness;
        if (_segmentCount > 1) SimplifySegments();
        for (int i = 0; i < _segmentCount; i++) SetupQuantizers(_segments[i]);
    }

    /// <summary>Merges segments that ended up alike.</summary>
    private void SimplifySegments()
    {
        int[] map = [0, 1, 2, 3];
        int count = 1;
        for (int i = 1; i < _segmentCount; i++)
        {
            int same = 0;
            while (same < count && (_segments[same].Quantizer != _segments[i].Quantizer || _segments[same].Strength != _segments[i].Strength)) same++;
            map[i] = same;
            if (same < count) continue;
            if (count != i) _segments[count] = _segments[i].Clone();
            count++;
        }
        if (count == _segmentCount) return;
        foreach (ref Macroblock mb in _macroblocks.AsSpan()) mb.Segment = (byte)map[mb.Segment];
        for (int i = count; i < _segmentCount; i++) _segments[i] = _segments[count - 1].Clone();
        _segmentCount = count;
    }

    private void SetupQuantizers(Segment s)
    {
        int q = s.Quantizer;
        s.Y1 = new Vp8Quantizer(Vp8Tables.DcSteps[q], Vp8Tables.AcSteps[q], 0);
        s.Y2 = new Vp8Quantizer(Vp8Tables.DcSteps[q] * 2, Vp8EncoderTables.SecondAcSteps[q], 1);
        s.Uv = new Vp8Quantizer(Vp8Tables.DcSteps[Math.Clamp(q + _uvDcDelta, 0, 117)], Vp8Tables.AcSteps[Math.Clamp(q + _uvAcDelta, 0, 127)], 2);
        int i4 = s.Y1.Average, i16 = s.Y2.Average, uv = s.Uv.Average;
        s.LambdaI4 = Math.Max(3 * i4 * i4 >> 7, 1);
        s.LambdaI16 = 3 * i16 * i16;
        s.LambdaUv = Math.Max(3 * uv * uv >> 6, 1);
        s.LambdaMode = Math.Max(i4 * i4 >> 7, 1);
        s.LambdaTrellisI4 = Math.Max(7 * i4 * i4 >> 3, 1);
        s.LambdaTrellisI16 = Math.Max(i16 * i16 >> 2, 1);
        s.LambdaSpectrum = Math.Max((_config.Method >= 4 ? _config.NoiseShaping : 0) * i4 >> 5, 1);
        s.MinDistortion = 20 * s.Y1.Step[0];
        s.MaxEdge = 0;
        s.I4Penalty = 1000L * i4 * i4;
    }

    /// <summary>SetSegmentProbas.</summary>
    private void SetSegmentProbabilities()
    {
        if (_segmentCount <= 1)
        {
            _updateMap = false;
            _segmentMapSize = 0;
            return;
        }
        Span<int> n = stackalloc int[4];
        n.Clear();
        foreach (ref readonly Macroblock mb in _macroblocks.AsSpan()) n[mb.Segment]++;
        byte[] p = _segmentProbabilities;
        p[0] = Probability(n[0] + n[1], n[2] + n[3]);
        p[1] = Probability(n[0], n[1]);
        p[2] = Probability(n[2], n[3]);
        _updateMap = p[0] != 255 || p[1] != 255 || p[2] != 255;
        if (!_updateMap) foreach (ref Macroblock mb in _macroblocks.AsSpan()) mb.Segment = 0;
        _segmentMapSize = n[0] * (Vp8Costs.Bit(false, p[0]) + Vp8Costs.Bit(false, p[1])) + n[1] * (Vp8Costs.Bit(false, p[0]) + Vp8Costs.Bit(true, p[1]))
            + n[2] * (Vp8Costs.Bit(true, p[0]) + Vp8Costs.Bit(false, p[2])) + n[3] * (Vp8Costs.Bit(true, p[0]) + Vp8Costs.Bit(true, p[2]));

        static byte Probability(int a, int b) => (byte)(a + b == 0 ? 255 : (255 * a + (a + b) / 2) / (a + b));
    }

    // ---- Search for a size or quality ----

    /// <summary>PassStats.</summary>
    private struct Target
    {
        private readonly float _min, _max;
        private readonly double _target;
        private bool _first = true;
        private double _lastValue;
        private float _step = 10, _lastQuality;
        internal float Quality;
        internal double Value;
        internal readonly bool BySize;

        internal Target(WebPConfig config)
        {
            (_min, _max) = (config.QMin, config.QMax);
            Quality = _lastQuality = Clamp(config.Quality, _min, _max);
            BySize = config.TargetSize != 0;
            _target = BySize ? config.TargetSize : config.TargetPsnr > 0 ? config.TargetPsnr : 40;
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;

        internal readonly bool Settled => Math.Abs(_step) <= 0.4;

        internal void Next()
        {
            float step;
            if (_first)
            {
                step = Value > _target ? -_step : _step;
                _first = false;
            }
            else if (Value != _lastValue) step = (float)((_target - Value) / (_lastValue - Value) * (_lastQuality - Quality));
            else step = 0;
            _step = Clamp(step, -30, 30);
            _lastQuality = Quality;
            _lastValue = Value;
            Quality = Clamp(Quality + _step, _min, _max);
        }
    }

    private bool HasTarget => _config.TargetSize > 0 || _config.TargetPsnr > 0;

    private static double Psnr(long error, long samples) => error > 0 && samples > 0 ? 10 * Math.Log10(255.0 * 255 * samples / error) : 99;

    private void SetLoopParameters(float quality)
    {
        SetSegmentParameters(Math.Clamp(quality, 0, 100));
        SetSegmentProbabilities();
        _costs.UpdateLevels();
        _skipCount = 0;
    }

    private int FinishSkipProbability()
    {
        int total = _macroblocks.Length;
        _skipProbability = (total - _skipCount) * 255 / total;
        _useSkip = _skipProbability < 250;
        int size = 256;
        if (_useSkip) size += _skipCount * Vp8Costs.Bit(true, _skipProbability) + (total - _skipCount) * Vp8Costs.Bit(false, _skipProbability) + 8 * 256;
        return size;
    }

    /// <summary>VP8EncTokenLoop: everything is recorded first and coded when the probabilities are known.</summary>
    private void TokenLoop()
    {
        using Vp8Tokens tokens = new();
        int total = _macroblocks.Length, run = Math.Max(total >> 3, 96), passes = _config.Pass;
        Target target = new(_config);
        while (passes-- > 0)
        {
            bool last = target.Settled || passes == 0 || _maxI4Bits == 0;
            StartPass();
            SetLoopParameters(target.Quality);
            if (last)
            {
                Array.Clear(_costs.Stats);
                ClearFilterStatistics();
            }
            tokens.Clear();
            Totals sums = default;
            for (int from = 0, count = run; from < total; from += count, count = run + 1)
            {
                if (from > 0)
                {
                    _costs.Finish();
                    _costs.UpdateLevels();
                }
                count = Math.Min(count, total - from);
                Decide(from, count, _search, last, ref sums, (mb, levels) => Record(mb, levels, tokens));
            }
            sums.HeaderBits += _segmentMapSize;
            if (target.BySize)
            {
                long size = _costs.Finish();
                foreach (ushort token in tokens.All)
                    size += Vp8Costs.Bit((token & 0x8000) != 0, (token & Vp8Tokens.Fixed) != 0 ? token & 0xFF : _costs.Probabilities[token & 0x3FFF]);
                target.Value = ((size + sums.HeaderBits + 1024) >> 11) + HeaderEstimate;
            }
            else target.Value = Psnr(sums.Distortion, total * 384L);
            if (_maxI4Bits > 0 && sums.HeaderBits > Partition0Limit)
            {
                passes++;
                _maxI4Bits >>= 1;
                continue;
            }
            if (last) break;
            if (HasTarget) target.Next();
        }
        if (!target.BySize) _costs.Finish();
        _parts[0].PutTokens(tokens.All, _costs.Probabilities);
    }

    /// <summary>VP8EncLoop: a pass to find the probabilities, then one that codes.</summary>
    private void DirectLoop()
    {
        CollectStatistics();
        StartPass();
        ClearFilterStatistics();
        using Vp8Tokens tokens = new();
        Totals sums = default;
        Decide(0, _macroblocks.Length, _search, true, ref sums, (mb, levels) =>
        {
            if (_macroblocks[mb].Skip && _useSkip)
            {
                SkipContext(mb);
                return;
            }
            tokens.Clear();
            Record(mb, levels, tokens);
            _parts[mb / _mbWidth & (_parts.Length - 1)].PutTokens(tokens.All, _costs.Probabilities);
        });
    }

    /// <summary>StatLoop.</summary>
    private void CollectStatistics()
    {
        int method = _config.Method, passes = _config.Pass, count = _macroblocks.Length;
        Search search = method >= 3 || HasTarget ? Search.Basic : Search.None;
        Target target = new(_config);
        Array.Clear(_costs.Stats);
        if (!HasTarget && method == 3) count = Math.Min(count, count > 200 ? count >> 1 : 100);
        else if (!HasTarget && method == 0) count = Math.Min(count, count > 200 ? count >> 2 : 50);
        while (passes-- > 0)
        {
            bool last = target.Settled || passes == 0 || _maxI4Bits == 0;
            StartPass();
            SetLoopParameters(target.Quality);
            Totals sums = default;
            Decide(0, count, search, false, ref sums, CountLevels);
            _skipCount = sums.Skipped;
            sums.HeaderBits += _segmentMapSize;
            if (target.BySize)
            {
                long size = sums.Bits + FinishSkipProbability();
                size += _costs.Finish();
                target.Value = ((size + sums.HeaderBits + 1024) >> 11) + HeaderEstimate;
            }
            else target.Value = Psnr(sums.Distortion, count * 384L);
            // Without a size there is nothing to go on; the original gives up here too and keeps the defaults.
            if (sums.HeaderBits == 0) return;
            if (_maxI4Bits > 0 && sums.HeaderBits > Partition0Limit)
            {
                passes++;
                _maxI4Bits >>= 1;
                continue;
            }
            if (last) break;
            if (!HasTarget) continue;
            target.Next();
            if (target.Settled) break;
        }
        if (!HasTarget || !target.BySize)
        {
            FinishSkipProbability();
            _costs.Finish();
        }
        _costs.UpdateLevels();
    }

    // ---- Threads ----

    private struct Totals
    {
        /// <summary>Header bits, all bits, squared error, macroblocks without coefficients.</summary>
        internal long HeaderBits, Bits, Distortion;
        internal int Skipped;
    }

    private delegate void Recorder(int macroblock, ReadOnlySpan<short> levels);

    /// <summary>Decides on a run of macroblocks and passes their levels to <paramref name="record"/> in order.</summary>
    private void Decide(int from, int count, Search search, bool final, ref Totals sums, Recorder record)
    {
        // Runs are split so that the levels of large images do not pile up.
        int most = Math.Max(4096, 16 * _mbWidth);
        for (; count > most; from += most, count -= most) DecideRun(from, most, search, final, ref sums, record);
        DecideRun(from, count, search, final, ref sums, record);
    }

    private void DecideRun(int from, int count, Search search, bool final, ref Totals sums, Recorder record)
    {
        int end = from + count, firstRow = from / _mbWidth, rows = (end - 1) / _mbWidth - firstRow + 1;
        bool filterStatistics = final && _config.AutoFilter;
        // The statistics of the filter are sums of doubles, whose order matters.
        int threads = filterStatistics ? 1 : RowParallel.ThreadCount(rows, (long)Math.Min(_mbWidth, count) * 20000);
        short[] levels = ArrayPool<short>.Shared.Rent(count * LevelsPerMacroblock);
        object gate = new();
        int next = 0, recorded = 0;
        Exception? failure = null;
        Totals total = sums;
        try
        {
            if (threads == 1) Work();
            else Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ => Work());
            if (failure != null) ExceptionDispatchInfo.Throw(failure);
            RecordFinished();
        }
        finally
        {
            ArrayPool<short>.Shared.Return(levels);
        }
        sums = total;

        void Work()
        {
            Worker worker = _workers.TryTake(out Worker? w) ? w : new Worker();
            Totals own = default;
            try
            {
                for (int row; (row = Interlocked.Increment(ref next) - 1) < rows;)
                {
                    Cancellation.Check();
                    int y = firstRow + row;
                    int left = Math.Max(from, y * _mbWidth), right = Math.Min(end, (y + 1) * _mbWidth);
                    for (int mb = left; mb < right; mb++)
                    {
                        int x = mb - y * _mbWidth;
                        if (row > 0)
                        {
                            int needed = Math.Min(x + 2, _mbWidth);
                            SpinWait spin = default;
                            while (Volatile.Read(ref _progress[y - 1]) < needed)
                            {
                                if (Volatile.Read(ref failure) != null) return;
                                spin.SpinOnce(-1);
                            }
                        }
                        Span<short> target = levels.AsSpan((mb - from) * LevelsPerMacroblock, LevelsPerMacroblock);
                        DecideMacroblock(worker, x, y, mb, search, target, ref own);
                        if (filterStatistics) CollectFilterStatistics(worker, mb);
                        Volatile.Write(ref _progress[y], x + 1);
                    }
                    if (!Monitor.TryEnter(gate)) continue;
                    try
                    {
                        RecordFinished();
                    }
                    finally
                    {
                        Monitor.Exit(gate);
                    }
                }
            }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref failure, e, null);
            }
            finally
            {
                lock (_workers)
                {
                    total.HeaderBits += own.HeaderBits;
                    total.Bits += own.Bits;
                    total.Distortion += own.Distortion;
                    total.Skipped += own.Skipped;
                    for (int s = 0; s < 4; s++) _segments[s].MaxEdge = Math.Max(_segments[s].MaxEdge, worker.MaxEdge[s]);
                    Array.Clear(worker.MaxEdge);
                }
                _workers.Add(worker);
            }
        }

        void RecordFinished()
        {
            for (; recorded < count; recorded++)
            {
                int mb = from + recorded;
                if (Volatile.Read(ref _progress[mb / _mbWidth]) <= mb % _mbWidth) return;
                record(mb, levels.AsSpan(recorded * LevelsPerMacroblock, LevelsPerMacroblock));
            }
        }
    }
}
