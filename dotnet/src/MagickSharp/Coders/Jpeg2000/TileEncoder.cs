// Ported from OpenJPEG 2.5.0 (tcd.c, t1.c, t2.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Where the encoder gets its samples from.</summary>
internal interface ISampleSource
{
    /// <summary>Copies samples of one row of a component. Called from several threads.</summary>
    void Read(int component, int x, int y, Span<int> row);
}

/// <summary>Coding parameters of the whole image; all tiles share them except for the byte rates.</summary>
internal sealed class EncoderParams
{
    public J2kTileGrid Grid;
    public required J2kImage Image;
    public required J2kTileComponentParams[] Components;
    public J2kProgression Progression;
    public int Layers, ComponentTransform, MaxComponentSize;
    public bool AllocateRates, FixedQuality, Cinema, Cinema4K, PartPerComponent;
    /// <summary>Compression ratios, or 0, and signal to noise ratios by layer.</summary>
    public required float[] Rates, Distortions;
    /// <summary>Resolution ranges of the progression order changes of the 4K cinema profile; otherwise empty.</summary>
    public (int First, int End)[] ResolutionRuns = [];
}

/// <summary>A growing byte buffer from the pool whose contents can still be patched.</summary>
internal sealed class CodestreamBuffer : IDisposable
{
    private byte[] _data = ArrayPool<byte>.Shared.Rent(1 << 16);

    public int Length { get; private set; }
    public ReadOnlySpan<byte> Written => _data.AsSpan(0, Length);

    /// <summary>Room for at least a number of bytes after the end.</summary>
    public Span<byte> Free(int count)
    {
        if (_data.Length - Length < count)
        {
            long size = Math.Max((long)Length + count, Math.Min(_data.Length * 2L, Array.MaxLength));
            if (size > Array.MaxLength) throw new MagickException("UnableToEncodeImageFile: too many bytes");
            byte[] larger = ArrayPool<byte>.Shared.Rent((int)size);
            Written.CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_data);
            _data = larger;
        }
        return _data.AsSpan(Length);
    }

    public void Advance(int count) => Length += count;

    public void Write(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Free(bytes.Length));
        Length += bytes.Length;
    }

    public void Write8(int v) => Write([(byte)v]);
    public void Write16(int v) => Write([(byte)(v >> 8), (byte)v]);
    public void Write32(uint v) => Write([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    public void Patch32(int position, uint v)
        => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(0, Length)[position..], v);

    public void Patch8(int position, int v) => _data.AsSpan(0, Length)[position] = (byte)v;

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_data);
        _data = [];
        Length = 0;
    }
}

/// <summary>Encodes one tile: component transform, wavelet, code blocks, rate allocation, packets.</summary>
internal sealed class TileEncoder : IDisposable
{
    private struct Block
    {
        // Position in the transformed component.
        public int Offset;
        public short Width, Height;
        public byte Component, Resolution, Band;
        public byte BitPlanes;
        /// <summary>Codeword and passes in the arenas.</summary>
        public int ByteChunk, ByteStart, PassChunk, PassStart, Passes;
        public double Distortion;
        // State of rate allocation and of the packet headers.
        public int PassesInLayers, PassesWritten, LengthBits;
    }

    /// <summary>The code blocks of one band in one precinct.</summary>
    private sealed class Precinct(int first, int count, int columns, int rows)
    {
        public readonly int First = first, Count = count;
        public readonly TagTree Inclusion = new(columns, rows), ZeroPlanes = new(columns, rows);
    }

    /// <summary>Append-only storage in chunks. Each thread fills its own chunk.</summary>
    private sealed class Arena<T>(int chunkSize) where T : struct
    {
        private readonly List<T[]> _chunks = [];

        public T[] this[int chunk] => _chunks[chunk];

        public (T[] Data, int Chunk) Add(int minimum)
        {
            T[] data = ArrayPool<T>.Shared.Rent(Math.Max(minimum, chunkSize));
            lock (_chunks)
            {
                _chunks.Add(data);
                return (data, _chunks.Count - 1);
            }
        }

        public void Release()
        {
            foreach (T[] chunk in _chunks) ArrayPool<T>.Shared.Return(chunk);
            _chunks.Clear();
        }
    }

    private static readonly double[][] Norms =
    [
        [1.000, 1.500, 2.750, 5.375, 10.68, 21.34, 42.67, 85.33, 170.7, 341.3],
        [1.038, 1.592, 2.919, 5.703, 11.33, 22.64, 45.25, 90.48, 180.9],
        [1.038, 1.592, 2.919, 5.703, 11.33, 22.64, 45.25, 90.48, 180.9],
        [.7186, .9218, 1.586, 3.043, 6.019, 12.01, 24.00, 47.97, 95.93],
    ];

    private static readonly double[][] RealNorms =
    [
        [1.000, 1.965, 4.177, 8.403, 16.90, 33.84, 67.69, 135.3, 270.6, 540.9],
        [2.022, 3.989, 8.355, 17.04, 34.27, 68.63, 137.3, 274.6, 549.0],
        [2.022, 3.989, 8.355, 17.04, 34.27, 68.63, 137.3, 274.6, 549.0],
        [2.080, 3.865, 8.307, 17.18, 34.71, 69.59, 139.3, 278.6, 557.2],
    ];

    /// <summary>opj_dwt_getnorm() and opj_dwt_getnorm_real().</summary>
    public static double Norm(bool reversible, int level, int orientation)
    {
        double[] row = (reversible ? Norms : RealNorms)[orientation];
        return row[Math.Min(level, row.Length - 1)];
    }

    /// <summary>DBL_EPSILON of C.</summary>
    private const double DblEpsilon = 2.2204460492503131e-16;

    [ThreadStatic] private static T1Encoder? t_blockEncoder;

    private readonly EncoderParams _params;
    private readonly int _tile;
    private readonly ResolutionLayout[][] _levels;
    private readonly J2kRect[] _bounds;
    /// <summary>By component, resolution, then precinct times bands plus band. Null for empty bands.</summary>
    private readonly Precinct?[][][] _precincts;
    private readonly Block[] _blocks;
    private readonly int _blockCount;
    /// <summary>Passes of each block up to and including each layer.</summary>
    private readonly int[] _layerEnds;
    private readonly Arena<byte> _bytes = new(1 << 18);
    private readonly Arena<BlockPass> _passes = new(1 << 12);
    private readonly byte[] _header;
    private double _distortion;

    public TileEncoder(EncoderParams p, int tile)
    {
        (_params, _tile) = (p, tile);
        J2k.TileBounds(p.Grid, p.Image, tile, out uint x0, out uint y0, out uint x1, out uint y1);
        if (x0 >= x1 || y0 >= y1 || x1 > int.MaxValue || y1 > int.MaxValue) throw Error("tile coordinates are not supported");
        int components = p.Components.Length;
        _levels = new ResolutionLayout[components][];
        _bounds = new J2kRect[components];
        _precincts = new Precinct?[components][][];
        PooledList<Block> blocks = default;
        int most = 0;
        for (int c = 0; c < components; c++)
        {
            J2kComponent info = p.Image.Components[c];
            J2kRect bounds = _bounds[c] = new J2kRect((int)J2k.CeilDiv(x0, info.Dx), (int)J2k.CeilDiv(y0, info.Dy),
                (int)J2k.CeilDiv(x1, info.Dx), (int)J2k.CeilDiv(y1, info.Dy));
            if ((long)bounds.Width * bounds.Height > Array.MaxLength) throw Error("tile too large");
            ResolutionLayout[] levels = _levels[c] = ResolutionLayout.Create(p.Components[c], bounds, info.Precision, true);
            _precincts[c] = new Precinct?[levels.Length][];
            for (int r = 0; r < levels.Length; r++)
            {
                ResolutionLayout level = levels[r];
                int bands = level.Bands.Length, count = level.PrecinctColumns * level.PrecinctRows;
                Precinct?[] precincts = _precincts[c][r] = new Precinct?[count * bands];
                for (int b = 0; b < bands; b++)
                {
                    ref readonly Subband band = ref level.Bands[b];
                    if (band.Empty) continue;
                    int left = (band.Orientation & 1) != 0 ? levels[r - 1].Bounds.Width : 0;
                    int top = (band.Orientation & 2) != 0 ? levels[r - 1].Bounds.Height : 0;
                    for (int n = 0; n < count; n++)
                    {
                        J2kRect area = level.PrecinctBounds(band, n);
                        (int gx, int gy, int columns, int rows) = level.BlockGrid(area);
                        precincts[n * bands + b] = new Precinct(blocks.Count, columns * rows, columns, rows);
                        most = Math.Max(most, columns * rows);
                        for (int i = 0; i < columns * rows; i++)
                        {
                            J2kRect box = level.BlockBounds(area, gx + i % columns, gy + i / columns);
                            blocks.Add(new Block
                            {
                                Offset = (box.Y0 - band.Bounds.Y0 + top) * bounds.Width + box.X0 - band.Bounds.X0 + left,
                                Width = (short)box.Width, Height = (short)box.Height,
                                Component = (byte)c, Resolution = (byte)r, Band = (byte)b,
                            });
                        }
                    }
                }
            }
        }
        _blockCount = blocks.Count;
        _blocks = blocks.Items ?? ArrayPool<Block>.Shared.Rent(1);
        _layerEnds = ArrayPool<int>.Shared.Rent(checked(Math.Max(_blockCount, 1) * p.Layers));
        // Generous: bits of two tag trees, pass count, length prefix and length for each block.
        _header = ArrayPool<byte>.Shared.Rent(64 + 3 * most * 128);
    }

    public void Dispose()
    {
        ArrayPool<Block>.Shared.Return(_blocks);
        ArrayPool<int>.Shared.Return(_layerEnds);
        ArrayPool<byte>.Shared.Return(_header);
        _bytes.Release();
        _passes.Release();
    }

    private static MagickException Error(string message) => new("UnableToEncodeImageFile: " + message);

    /// <summary>
    /// Everything up to the choice of the passes of each layer (opj_tcd_encode_tile() for the first tile part).
    /// <paramref name="rates"/> are the byte counts of the layers and <paramref name="length"/> what fits at all.
    /// </summary>
    public void Encode(ISampleSource source, ReadOnlySpan<float> rates, int length)
    {
        if (_params.Components[0].Reversible != 0) Encode<int, Analysis53>(source); else Encode<float, Analysis97>(source);
        Allocate(rates, length);
    }

    private void Encode<T, TFilter>(ISampleSource source) where T : unmanaged where TFilter : struct, ISynthesis<T>
    {
        int components = _bounds.Length;
        var data = new T[components][];
        T[]? bands = null;
        try
        {
            int largest = 0;
            for (int c = 0; c < components; c++)
            {
                largest = Math.Max(largest, _bounds[c].Width * _bounds[c].Height);
                data[c] = ArrayPool<T>.Shared.Rent(Math.Max(_bounds[c].Width * _bounds[c].Height, 1));
            }
            bands = ArrayPool<T>.Shared.Rent(Math.Max(largest, 1));
            Load(source, data);
            for (int c = 0; c < components; c++)
            {
                J2kRect[] levels = Array.ConvertAll(_levels[c], l => l.Bounds);
                if (typeof(T) == typeof(int)) ForwardDwt.Run<int, Analysis53>((int[])(object)data[c], (int[])(object)bands, levels);
                else ForwardDwt.Run<float, Analysis97>((float[])(object)data[c], (float[])(object)bands, levels);
                // The coefficients take the place of the samples, whose array serves the next component.
                (data[c], bands) = (bands, data[c]);
                if (c + 1 < components && bands.Length < _bounds[c + 1].Width * _bounds[c + 1].Height)
                {
                    ArrayPool<T>.Shared.Return(bands);
                    bands = null;
                    bands = ArrayPool<T>.Shared.Rent(Math.Max(largest, 1));
                }
            }
            CodeBlocks(data);
        }
        finally
        {
            foreach (T[]? d in data) if (d is not null) ArrayPool<T>.Shared.Return(d);
            if (bands is not null) ArrayPool<T>.Shared.Return(bands);
        }
    }

    /// <summary>Fetches the samples; level shift and component transform.</summary>
    private void Load<T>(ISampleSource source, T[][] data) where T : unmanaged
    {
        for (int first = 0; first < data.Length;)
        {
            // The components of the transform go together; the others one by one.
            int count = first == 0 && _params.ComponentTransform != 0 ? 3 : 1, from = first;
            J2kRect bounds = _bounds[first];
            int width = bounds.Width;
            RowParallel.ForRange(bounds.Height, 4L * count * width, (y0, y1) =>
            {
                int[]? rented = typeof(T) == typeof(int) ? null : ArrayPool<int>.Shared.Rent(width);
                try
                {
                    for (int y = y0; y < y1; y++)
                    {
                        for (int c = from; c < from + count; c++)
                        {
                            Span<int> row = rented is null ? ((int[])(object)data[c]).AsSpan(y * width, width) : rented.AsSpan(0, width);
                            source.Read(c, bounds.X0, bounds.Y0 + y, row);
                            int shift = _params.Components[c].DcLevelShift;
                            System.Numerics.Tensors.TensorPrimitives.Subtract(row, shift, row);
                            if (rented is not null)
                                System.Numerics.Tensors.TensorPrimitives.ConvertChecked<int, float>(row, ((float[])(object)data[c]).AsSpan(y * width, width));
                        }
                        if (count < 3) continue;
                        if (rented is null)
                            SampleMath.ForwardReversible(((int[])(object)data[0]).AsSpan(y * width, width),
                                ((int[])(object)data[1]).AsSpan(y * width, width), ((int[])(object)data[2]).AsSpan(y * width, width));
                        else
                            SampleMath.ForwardIrreversible(((float[])(object)data[0]).AsSpan(y * width, width),
                                ((float[])(object)data[1]).AsSpan(y * width, width), ((float[])(object)data[2]).AsSpan(y * width, width));
                    }
                }
                finally
                {
                    if (rented is not null) ArrayPool<int>.Shared.Return(rented);
                }
            });
            first += count;
        }
    }

    /// <summary>opj_t1_encode_cblks().</summary>
    private void CodeBlocks<T>(T[][] data) where T : unmanaged
    {
        long samples = 0;
        foreach (J2kRect b in _bounds) samples += (long)b.Width * b.Height;
        int next = 0;
        // Blocks take very different times, so that the threads fetch them one by one.
        if (_blockCount > 0) RowParallel.ForRange(_blockCount, samples * 60 / _blockCount, (_, _) =>
        {
            T1Encoder coder = t_blockEncoder ??= new T1Encoder();
            byte[] bytes = [];
            BlockPass[] passes = [];
            int byteChunk = 0, byteAt = 0, passChunk = 0, passAt = 0;
            for (int i; (i = Interlocked.Increment(ref next) - 1) < _blockCount;)
            {
                Cancellation.Check();
                ref Block block = ref _blocks[i];
                int c = block.Component, stride = _bounds[c].Width;
                ResolutionLayout[] levels = _levels[c];
                ref readonly Subband band = ref levels[block.Resolution].Bands[block.Band];
                bool reversible = typeof(T) == typeof(int);
                if (reversible) coder.Load(((int[])(object)data[c]).AsSpan(block.Offset), stride, block.Width, block.Height);
                else coder.Load(((float[])(object)data[c]).AsSpan(block.Offset), stride, block.Width, block.Height, band.Step);
                double weight = 1;
                if (_params.ComponentTransform == 1 && c < 3)
                    weight = reversible ? c == 0 ? 1.732 : .8292 : c switch { 0 => 1.732, 1 => 1.805, _ => 1.573 };
                double step = band.Step;
                if (!reversible) step /= band.Orientation switch { 0 => 1, 3 => 4, _ => 2 };
                weight = weight * Norm(reversible, levels.Length - 1 - block.Resolution, band.Orientation) * step;
                block.Distortion = coder.Encode(band.Orientation, weight);
                block.BitPlanes = (byte)coder.BitPlanes;
                block.Passes = coder.Passes.Length;
                if (byteAt + coder.Bytes.Length > bytes.Length) ((bytes, byteChunk), byteAt) = (_bytes.Add(coder.Bytes.Length), 0);
                if (passAt + coder.Passes.Length > passes.Length) ((passes, passChunk), passAt) = (_passes.Add(coder.Passes.Length), 0);
                coder.Bytes.CopyTo(bytes.AsSpan(byteAt));
                coder.Passes.CopyTo(passes.AsSpan(passAt));
                (block.ByteChunk, block.ByteStart, block.PassChunk, block.PassStart) = (byteChunk, byteAt, passChunk, passAt);
                byteAt += coder.Bytes.Length;
                passAt += coder.Passes.Length;
            }
        });
        // In the order of the blocks, for the rounding does not depend on the threads then.
        _distortion = 0;
        for (int i = 0; i < _blockCount; i++) _distortion += _blocks[i].Distortion;
    }

    /// <summary>opj_tcd_makelayer(): takes the passes whose slope is above a threshold. Returns the distortion of the layer.</summary>
    private double MakeLayer(int layer, double threshold, bool final)
    {
        double total = 0;
        int layers = _params.Layers;
        for (int i = 0; i < _blockCount; i++)
        {
            ref Block block = ref _blocks[i];
            int from = layer == 0 ? 0 : block.PassesInLayers, n = from;
            ReadOnlySpan<BlockPass> passes = Passes(block);
            double before = from == 0 ? 0 : passes[from - 1].Distortion, distortion = before;
            if (threshold < 0) n = passes.Length;
            else
            {
                int rate = from == 0 ? 0 : passes[from - 1].Rate;
                for (int k = from; k < passes.Length; k++)
                {
                    int dr = passes[k].Rate - rate;
                    double dd = passes[k].Distortion - distortion;
                    if (dr == 0 ? dd == 0 : threshold - dd / (uint)dr >= DblEpsilon) continue;
                    n = k + 1;
                    (rate, distortion) = (passes[k].Rate, passes[k].Distortion);
                }
            }
            _layerEnds[i * layers + layer] = n;
            if (n != from) total += passes[n - 1].Distortion - before;
            if (final) block.PassesInLayers = n;
        }
        return total;
    }

    private ReadOnlySpan<BlockPass> Passes(in Block block) => block.Passes == 0 ? default : _passes[block.PassChunk].AsSpan(block.PassStart, block.Passes);

    /// <summary>opj_tcd_rateallocate(): bisects the slope threshold of each layer.</summary>
    private void Allocate(ReadOnlySpan<float> rates, int length)
    {
        double min = double.MaxValue, max = 0, maxError = 0;
        long samples = 0;
        int component = 0;
        for (int i = 0; i <= _blockCount; i++)
        {
            while (component < _bounds.Length && (i == _blockCount || _blocks[i].Component != component))
            {
                double peak = (double)(1 << _params.Image.Components[component].Precision) - 1.0;
                maxError += peak * peak * samples;
                samples = 0;
                component++;
            }
            if (i == _blockCount) break;
            ref readonly Block block = ref _blocks[i];
            samples += block.Width * block.Height;
            BlockPass previous = default;
            foreach (ref readonly BlockPass pass in Passes(block))
            {
                int dr = pass.Rate - previous.Rate;
                if (dr != 0)
                {
                    double slope = (pass.Distortion - previous.Distortion) / dr;
                    if (slope < min) min = slope;
                    if (slope > max) max = slope;
                }
                previous = pass;
            }
        }
        double sum = 0;
        for (int layer = 0; layer < _params.Layers; layer++)
        {
            float rate = rates[layer], ratio = _params.Distortions[layer];
            int limit = rate > 0 ? (int)Math.Min((uint)Math.Ceiling(rate), (uint)length) : length;
            double target = _distortion - maxError / Math.Pow(10, ratio / 10), good = -1;
            if (_params.AllocateRates && rate > 0 || _params.FixedQuality && ratio > 0)
            {
                double low = min, high = max, stable = 0, threshold = double.NaN;
                for (int i = 0; i < 128; i++)
                {
                    double middle = (low + high) / 2;
                    // From here on nothing would change any more.
                    if (middle == threshold) break;
                    threshold = middle;
                    double distortion = MakeLayer(layer, threshold, false);
                    bool accept = _params.FixedQuality
                        ? (!_params.Cinema || Fits(layer, limit)) && sum + distortion < target
                        : Fits(layer, limit);
                    if (accept) high = stable = threshold; else low = threshold;
                }
                good = stable == 0 ? threshold : stable;
            }
            double final = MakeLayer(layer, good, true);
            sum = layer == 0 ? final : sum + final;
        }
    }

    /// <summary>
    /// Whether the packets up to a layer are short enough. Their order does not matter for that, because the length of a
    /// packet depends on its precinct only.
    /// </summary>
    private bool Fits(int lastLayer, int limit)
    {
        long total = 0;
        for (int c = 0; c < _precincts.Length; c++)
        {
            long before = total;
            for (int r = 0; r < _precincts[c].Length; r++)
            {
                int count = _levels[c][r].PrecinctColumns * _levels[c][r].PrecinctRows;
                for (int n = 0; n < count; n++)
                for (int layer = 0; layer <= lastLayer; layer++)
                {
                    if (!PacketHeader(c, r, n, layer, (int)(limit - total), out int header, out long body)) return false;
                    total += header + body;
                    if (total > limit) return false;
                }
            }
            if (_params.MaxComponentSize > 0 && total - (_params.Cinema ? before : 0) > _params.MaxComponentSize) return false;
        }
        return true;
    }

    /// <summary>First half of opj_t2_encode_packet(): codes the header into the scratch buffer.</summary>
    private bool PacketHeader(int component, int resolution, int precinct, int layer, int limit, out int header, out long body)
    {
        ResolutionLayout level = _levels[component][resolution];
        int bands = level.Bands.Length, layers = _params.Layers;
        ReadOnlySpan<Precinct?> group = _precincts[component][resolution].AsSpan(precinct * bands, bands);
        HeaderBitWriter bits = new(_header.AsSpan(0, Math.Min(limit, _header.Length)));
        body = 0;
        bits.Bit(1);
        for (int b = 0; b < bands; b++)
        {
            if (group[b] is not { } p) continue;
            Span<Block> blocks = _blocks.AsSpan(p.First, p.Count);
            ReadOnlySpan<int> ends = _layerEnds.AsSpan(p.First * layers, p.Count * layers);
            if (layer == 0)
            {
                p.Inclusion.Reset();
                p.ZeroPlanes.Reset();
                int planes = level.Bands[b].BitPlanes;
                for (int i = 0; i < blocks.Length; i++)
                {
                    blocks[i].PassesWritten = 0;
                    p.ZeroPlanes.SetValue(i, planes - blocks[i].BitPlanes);
                }
            }
            for (int i = 0; i < blocks.Length; i++)
                if (blocks[i].PassesWritten == 0 && ends[i * layers + layer] != 0) p.Inclusion.SetValue(i, layer);
            for (int i = 0; i < blocks.Length; i++)
            {
                ref Block block = ref blocks[i];
                int from = block.PassesWritten, to = ends[i * layers + layer], count = to - from;
                if (from == 0) p.Inclusion.Encode(ref bits, i, layer + 1); else bits.Bit(count != 0 ? 1u : 0);
                if (count == 0) continue;
                if (from == 0)
                {
                    block.LengthBits = 3;
                    p.ZeroPlanes.Encode(ref bits, i, 999);
                }
                PassCount(ref bits, count);
                ReadOnlySpan<BlockPass> passes = Passes(block);
                // One codeword for all passes, so that there is one length.
                int length = passes[to - 1].Rate - (from == 0 ? 0 : passes[from - 1].Rate), log = BitOperations.Log2((uint)count);
                int increment = Math.Max(0, BitOperations.Log2((uint)length) + 1 - (block.LengthBits + log));
                for (int k = 0; k < increment; k++) bits.Bit(1);
                bits.Bit(0);
                block.LengthBits += increment;
                bits.Bits((uint)length, block.LengthBits + log);
                block.PassesWritten = to;
                body += length;
            }
        }
        bool complete = bits.Flush();
        header = bits.BytesWritten;
        return complete;
    }

    private static void PassCount(ref HeaderBitWriter bits, int n)
    {
        switch (n)
        {
            case 1: bits.Bit(0); break;
            case 2: bits.Bits(2, 2); break;
            case <= 5: bits.Bits(0xCu | (uint)(n - 3), 4); break;
            case <= 36: bits.Bits(0x1E0u | (uint)(n - 6), 9); break;
            case <= 164: bits.Bits(0xFF80u | (uint)(n - 37), 16); break;
        }
    }

    private struct PacketWriter(TileEncoder tile, CodestreamBuffer output, int limit) : IPacketVisitor
    {
        private int _left = limit;

        public bool Visit(int component, int resolution, int precinct, int layer)
        {
            if (!tile.PacketHeader(component, resolution, precinct, layer, _left, out int header, out long body) || header + body > _left)
                throw Error("not enough room for the packets of a tile");
            _left -= header + (int)body;
            Span<byte> room = output.Free(header + (int)body);
            tile._header.AsSpan(0, header).CopyTo(room);
            room = room[header..];
            int bands = tile._levels[component][resolution].Bands.Length, layers = tile._params.Layers;
            foreach (Precinct? p in tile._precincts[component][resolution].AsSpan(precinct * bands, bands))
            {
                if (p is null) continue;
                for (int i = p.First; i < p.First + p.Count; i++)
                {
                    ref readonly Block block = ref tile._blocks[i];
                    int from = layer == 0 ? 0 : tile._layerEnds[i * layers + layer - 1], to = tile._layerEnds[i * layers + layer];
                    if (from == to) continue;
                    ReadOnlySpan<BlockPass> passes = tile.Passes(block);
                    int start = from == 0 ? 0 : passes[from - 1].Rate, length = passes[to - 1].Rate - start;
                    tile._bytes[block.ByteChunk].AsSpan(block.ByteStart + start, length).CopyTo(room);
                    room = room[length..];
                }
            }
            output.Advance(header + (int)body);
            return true;
        }
    }

    /// <summary>Writes the packets of one tile part: all, or those of one component and progression order change.</summary>
    public void WritePackets(CodestreamBuffer output, int limit, int run, int component)
    {
        PacketRange range = new()
        {
            Component1 = (uint)_bounds.Length, Resolution1 = (uint)_params.Components[0].Resolutions, Layer1 = (uint)_params.Layers,
            Progression = _params.Progression,
        };
        if (_params.PartPerComponent) (range.Component0, range.Component1) = ((uint)component, (uint)component + 1);
        if (_params.ResolutionRuns.Length > 0)
            (range.Resolution0, range.Resolution1) = ((uint)_params.ResolutionRuns[run].First, (uint)_params.ResolutionRuns[run].End);
        PacketIterator packets = new(_params.Grid, _params.Image, _params.Components, _tile, (uint)_params.Layers, false);
        PacketWriter writer = new(this, output, limit);
        packets.Run(range, ref writer);
    }
}
