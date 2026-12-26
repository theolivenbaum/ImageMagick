// Ported from OpenJPEG 2.5.0 (tcd.c, t2.c, t1.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>A run of coding passes with one terminated piece of code.</summary>
internal struct BlockSegment
{
    public int Length, RealPasses;
    public int Passes, MaxPasses, NewPasses, NewLength;
    /// <summary>The next segment of the block in the arena of the tile, or -1.</summary>
    public int Next;
}

/// <summary>Bytes of a code block inside one packet.</summary>
internal struct BlockChunk
{
    public int Offset, Length, Next;
}

/// <summary>A code block while its packets are being read. Segments and chunks are lists in arenas of the tile.</summary>
internal struct DecoderBlock
{
    public int FirstSegment, LastSegment, NewSegment, FirstChunk, LastChunk;
    public int NewPasses, LengthBits, BitPlanes;
}

/// <summary>A growing array from the pool.</summary>
internal struct PooledList<T> where T : unmanaged
{
    public T[] Items;
    public int Count;

    public int Add(in T item)
    {
        Items ??= ArrayPool<T>.Shared.Rent(256);
        if (Count == Items.Length)
        {
            T[] larger = ArrayPool<T>.Shared.Rent(checked(Count * 2));
            Items.AsSpan(0, Count).CopyTo(larger);
            ArrayPool<T>.Shared.Return(Items);
            Items = larger;
        }
        Items[Count] = item;
        return Count++;
    }

    public void Release()
    {
        if (Items is not null) ArrayPool<T>.Shared.Return(Items);
        this = default;
    }
}

/// <summary>Geometry shared by the decoder and the encoder: a sub-band of a resolution level.</summary>
internal struct Subband
{
    /// <summary>0: LL, 1: HL, 2: LH, 3: HH.</summary>
    public int Orientation;
    public J2kRect Bounds;
    public int BitPlanes;
    public float Step;
    /// <summary>Whether some of its coefficients count for the wanted window.</summary>
    public bool Wanted;
    public readonly bool Empty => Bounds.X0 == Bounds.X1 || Bounds.Y0 == Bounds.Y1;
}

/// <summary>Geometry of a resolution level.</summary>
internal sealed class ResolutionLayout
{
    public J2kRect Bounds;
    public int PrecinctWidthExp, PrecinctHeightExp, BandPrecinctWidthExp, BandPrecinctHeightExp, BlockWidthExp, BlockHeightExp;
    public int PrecinctColumns, PrecinctRows;
    /// <summary>Upper left corner of the precinct grid on the grid of the bands.</summary>
    public int GridX, GridY;
    public Subband[] Bands = [];

    /// <summary>opj_tcd_init_tile() for one tile component.</summary>
    public static ResolutionLayout[] Create(in J2kTileComponentParams p, J2kRect tile, int precision, bool encoder)
    {
        var levels = new ResolutionLayout[p.Resolutions];
        int stepIndex = 0;
        for (int r = 0, level = p.Resolutions - 1; r < levels.Length; r++, level--)
        {
            var layout = levels[r] = new ResolutionLayout
            {
                Bounds = new(J2k.CeilDivPow2(tile.X0, level), J2k.CeilDivPow2(tile.Y0, level),
                    J2k.CeilDivPow2(tile.X1, level), J2k.CeilDivPow2(tile.Y1, level)),
                PrecinctWidthExp = p.PrecinctWidth(r),
                PrecinctHeightExp = p.PrecinctHeight(r),
            };
            J2kRect b = layout.Bounds;
            int pdx = layout.PrecinctWidthExp, pdy = layout.PrecinctHeightExp;
            int gx0 = b.X0 >> pdx << pdx, gy0 = b.Y0 >> pdy << pdy;
            long gx1 = (long)((uint)J2k.CeilDivPow2(b.X1, pdx)) << pdx, gy1 = (long)((uint)J2k.CeilDivPow2(b.Y1, pdy)) << pdy;
            if (gx1 > int.MaxValue || gy1 > int.MaxValue) throw J2k.Error("integer overflow in the precinct grid");
            layout.PrecinctColumns = b.X0 == b.X1 ? 0 : (int)(gx1 - gx0 >> pdx);
            layout.PrecinctRows = b.Y0 == b.Y1 ? 0 : (int)(gy1 - gy0 >> pdy);
            if ((long)layout.PrecinctColumns * layout.PrecinctRows > 1 << 26) throw J2k.Error("too many precincts");
            if (r == 0)
            {
                (layout.GridX, layout.GridY, layout.BandPrecinctWidthExp, layout.BandPrecinctHeightExp) = (gx0, gy0, pdx, pdy);
                layout.Bands = new Subband[1];
            }
            else
            {
                layout.GridX = J2k.CeilDivPow2(gx0, 1);
                layout.GridY = J2k.CeilDivPow2(gy0, 1);
                layout.BandPrecinctWidthExp = pdx - 1;
                layout.BandPrecinctHeightExp = pdy - 1;
                layout.Bands = new Subband[3];
            }
            layout.BlockWidthExp = Math.Min(p.BlockWidthExp, layout.BandPrecinctWidthExp);
            layout.BlockHeightExp = Math.Min(p.BlockHeightExp, layout.BandPrecinctHeightExp);
            for (int i = 0; i < layout.Bands.Length; i++)
            {
                ref Subband band = ref layout.Bands[i];
                band.Orientation = r == 0 ? 0 : i + 1;
                if (r == 0) band.Bounds = b;
                else
                {
                    long ox = (long)(band.Orientation & 1) << level, oy = (long)(band.Orientation >> 1) << level;
                    band.Bounds = new(J2k.CeilDivPow2(tile.X0 - ox, level + 1), J2k.CeilDivPow2(tile.Y0 - oy, level + 1),
                        J2k.CeilDivPow2(tile.X1 - ox, level + 1), J2k.CeilDivPow2(tile.Y1 - oy, level + 1));
                }
                J2kStep step = p.Steps[stepIndex++];
                int gain = !encoder && p.Reversible == 0 ? 0 : band.Orientation switch { 0 => 0, 3 => 2, _ => 1 };
                band.Step = (float)((1.0 + step.Mantissa / 2048.0) * Math.Pow(2.0, precision + gain - step.Exponent));
                band.BitPlanes = step.Exponent + p.GuardBits - 1;
                band.Wanted = true;
            }
        }
        return levels;
    }

    /// <summary>The part of a band that a precinct covers.</summary>
    public J2kRect PrecinctBounds(in Subband band, int precinct)
    {
        int x = GridX + (precinct % PrecinctColumns << BandPrecinctWidthExp), y = GridY + (precinct / PrecinctColumns << BandPrecinctHeightExp);
        return new(Math.Max(x, band.Bounds.X0), Math.Max(y, band.Bounds.Y0),
            (int)Math.Min(x + (1L << BandPrecinctWidthExp), band.Bounds.X1), (int)Math.Min(y + (1L << BandPrecinctHeightExp), band.Bounds.Y1));
    }

    /// <summary>The first code block (in units of blocks) and the number of blocks of a precinct.</summary>
    public (int X, int Y, int Columns, int Rows) BlockGrid(J2kRect precinct)
    {
        int x0 = precinct.X0 >> BlockWidthExp, y0 = precinct.Y0 >> BlockHeightExp;
        return (x0, y0, J2k.CeilDivPow2(precinct.X1, BlockWidthExp) - x0, J2k.CeilDivPow2(precinct.Y1, BlockHeightExp) - y0);
    }

    public J2kRect BlockBounds(J2kRect precinct, int column, int row)
    {
        int x = column << BlockWidthExp, y = row << BlockHeightExp;
        return new(Math.Max(x, precinct.X0), Math.Max(y, precinct.Y0),
            (int)Math.Min((long)x + (1L << BlockWidthExp), precinct.X1), (int)Math.Min((long)y + (1L << BlockHeightExp), precinct.Y1));
    }
}

/// <summary>Bytes from which packet headers are read, when they are not between the packet bodies (PPM, PPT).</summary>
internal sealed class PackedHeaders(byte[] data)
{
    public byte[] Data { get; } = data;
    public int Position;
}

/// <summary>What the tile decoder needs to know about the codestream.</summary>
internal sealed class TileParams
{
    public J2kTileGrid Grid;
    public required J2kImage Image;
    public int Tile, CodingStyle, Layers, LayersToDecode, ComponentTransform, Reduce;
    public J2kProgression Progression;
    public J2kPoc[] Pocs = [];
    public required J2kTileComponentParams[] Components;
    public PackedHeaders? Headers;
    /// <summary>The part of the reference grid that is wanted.</summary>
    public uint X0, Y0, X1, Y1;
}

/// <summary>Decodes one tile: packets, code blocks, wavelet, component transform, level shift.</summary>
internal sealed class TileDecoder
{
    private sealed class Precinct
    {
        public J2kRect Bounds;
        public int GridX, GridY, Columns;
        public DecoderBlock[] Blocks = [];
        public required TagTree Inclusion, ZeroPlanes;
    }

    private sealed class Component
    {
        public required ResolutionLayout[] Levels;
        /// <summary>By resolution, then band and precinct (precinct times bands plus band), made when first needed.</summary>
        public required Precinct?[]?[] Precincts;
        public J2kRect Bounds, Window;
        public int Resolutions, Decoded;
        public int[]? Integers;
        public float[]? Reals;
        /// <summary>Bounds of the decoded samples on the grid of their resolution.</summary>
        public J2kRect Result;
    }

    private readonly TileParams _tile;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly Component[] _components;
    private PooledList<BlockSegment> _segments;
    private PooledList<BlockChunk> _chunks;
    private bool _whole = true;

    [ThreadStatic] private static T1Decoder? t_blockDecoder;
    [ThreadStatic] private static HtDecoder? t_htDecoder;

    private TileDecoder(TileParams tile, ReadOnlyMemory<byte> data)
    {
        (_tile, _data) = (tile, data);
        J2k.TileBounds(tile.Grid, tile.Image, tile.Tile, out uint x0, out uint y0, out uint x1, out uint y1);
        if (x0 >= x1 || y0 >= y1 || x1 > int.MaxValue || y1 > int.MaxValue) throw J2k.Error("tile without samples");
        _components = new Component[tile.Components.Length];
        for (int c = 0; c < _components.Length; c++)
        {
            J2kComponent info = tile.Image.Components[c];
            var bounds = new J2kRect((int)J2k.CeilDiv(x0, info.Dx), (int)J2k.CeilDiv(y0, info.Dy), (int)J2k.CeilDiv(x1, info.Dx), (int)J2k.CeilDiv(y1, info.Dy));
            ResolutionLayout[] levels = ResolutionLayout.Create(tile.Components[c], bounds, info.Precision, false);
            _components[c] = new Component
            {
                Levels = levels, Precincts = new Precinct?[]?[levels.Length], Bounds = bounds, Resolutions = levels.Length - tile.Reduce,
            };
        }
    }

    /// <summary>
    /// Decodes a tile. <paramref name="receive"/> gets, for each component, its samples, their row stride and their bounds
    /// on the grid of the decoded resolution; it returns true when it keeps the array, which is a rented one.
    /// </summary>
    public static void Decode(TileParams tile, ReadOnlyMemory<byte> data, Func<int, int[], J2kRect, int, bool> receive)
    {
        var decoder = new TileDecoder(tile, data);
        try
        {
            decoder.ChooseWindow();
            decoder.ReadPackets();
            for (int c = 0; c < decoder._components.Length; c++)
            {
                decoder.DecodeComponent(c);
                if (!decoder._whole) Crop(decoder._components[c]);
            }
            decoder.Finish();
            for (int c = 0; c < decoder._components.Length; c++)
            {
                Component comp = decoder._components[c];
                if (comp.Integers is null) continue;
                if (receive(c, comp.Integers, comp.Result, comp.Decoded)) comp.Integers = null;
            }
        }
        finally
        {
            decoder._segments.Release();
            decoder._chunks.Release();
            foreach (Component comp in decoder._components)
            {
                if (comp.Integers is not null) ArrayPool<int>.Shared.Return(comp.Integers);
                if (comp.Reals is not null) ArrayPool<float>.Shared.Return(comp.Reals);
            }
        }
    }

    /// <summary>Decides whether whole tile components are wanted, and marks the bands that count.</summary>
    private void ChooseWindow()
    {
        for (int c = 0; c < _components.Length; c++)
        {
            Component comp = _components[c];
            J2kComponent info = _tile.Image.Components[c];
            J2kRect b = comp.Bounds;
            uint x0 = Math.Max((uint)b.X0, J2k.CeilDiv(_tile.X0, info.Dx)), y0 = Math.Max((uint)b.Y0, J2k.CeilDiv(_tile.Y0, info.Dy));
            uint x1 = Math.Min((uint)b.X1, J2k.CeilDiv(_tile.X1, info.Dx)), y1 = Math.Min((uint)b.Y1, J2k.CeilDiv(_tile.Y1, info.Dy));
            comp.Window = new((int)x0, (int)y0, (int)x1, (int)y1);
            int shift = _tile.Reduce;
            _whole &= shift >= 32 || (x0 - (uint)b.X0) >> shift == 0 && (y0 - (uint)b.Y0) >> shift == 0
                && ((uint)b.X1 - x1) >> shift == 0 && ((uint)b.Y1 - y1) >> shift == 0;
        }
        for (int c = 0; c < _components.Length; c++)
        {
            Component comp = _components[c];
            if (!_whole && (comp.Window.X1 < comp.Window.X0 || comp.Window.Y1 < comp.Window.Y0)) throw J2k.Error("invalid tile window");
        }
    }

    /// <summary>opj_tcd_is_subband_area_of_interest(): whether a part of a band has an influence on the window.</summary>
    private bool IsWanted(int component, int resolution, int orientation, J2kRect part)
    {
        int margin = _tile.Components[component].Reversible == 1 ? 2 : 3;
        Component comp = _components[component];
        int nb = resolution == 0 ? comp.Levels.Length - 1 : comp.Levels.Length - resolution;
        uint x0 = Map(comp.Window.X0, orientation & 1), y0 = Map(comp.Window.Y0, orientation >> 1);
        uint x1 = Map(comp.Window.X1, orientation & 1), y1 = Map(comp.Window.Y1, orientation >> 1);
        x0 = J2k.SubtractSaturate(x0, (uint)margin);
        y0 = J2k.SubtractSaturate(y0, (uint)margin);
        x1 = J2k.AddSaturate(x1, (uint)margin);
        y1 = J2k.AddSaturate(y1, (uint)margin);
        return (uint)part.X0 < x1 && (uint)part.Y0 < y1 && (uint)part.X1 > x0 && (uint)part.Y1 > y0;

        uint Map(int v, int high)
        {
            if (nb == 0) return (uint)v;
            uint offset = high != 0 ? 1u << nb - 1 : 0;
            return (uint)v <= offset ? 0 : J2k.CeilDivPow2((uint)v - offset, nb);
        }
    }

    // ---- Tier 2 -----------------------------------------------------------------------------------------------------

    private struct PacketReader(TileDecoder tile, bool[] pending) : IPacketVisitor
    {
        public bool Visit(int component, int resolution, int precinct, int layer)
            => tile.ReadPacket(component, resolution, precinct, layer, pending);
    }

    private int _position;

    private void ReadPackets()
    {
        J2kPoc[] pocs = _tile.Pocs;
        var iterator = new PacketIterator(_tile.Grid, _tile.Image, _tile.Components, _tile.Tile, (uint)_tile.Layers + 1, pocs.Length > 1);
        for (int i = 0; i < Math.Max(pocs.Length, 1); i++)
        {
            var range = new PacketRange
            {
                Resolution1 = iterator.MaxResolutions, Component1 = (uint)_components.Length, Layer1 = (uint)_tile.Layers,
                Progression = _tile.Progression,
            };
            if (pocs.Length > 0)
            {
                ref readonly J2kPoc p = ref pocs[i];
                range = new PacketRange
                {
                    Resolution0 = p.Resolution0, Resolution1 = p.Resolution1, Component0 = p.Component0, Component1 = p.Component1,
                    Layer1 = Math.Min(p.Layer1, (uint)_tile.Layers), Progression = p.Progression,
                };
            }
            if (range.Progression is < J2kProgression.Lrcp or > J2kProgression.Cprl) throw J2k.Error("unknown progression order");
            var pending = new bool[_components.Length];
            pending.AsSpan().Fill(true);
            var reader = new PacketReader(this, pending);
            iterator.Run(range, ref reader);
        }
    }

    private Precinct GetPrecinct(int component, int resolution, int precinct, int band)
    {
        Component comp = _components[component];
        ResolutionLayout level = comp.Levels[resolution];
        Precinct?[] all = comp.Precincts[resolution] ??= new Precinct?[level.PrecinctColumns * level.PrecinctRows * level.Bands.Length];
        ref Precinct? p = ref all[precinct * level.Bands.Length + band];
        if (p is not null) return p;
        J2kRect bounds = level.PrecinctBounds(level.Bands[band], precinct);
        // A precinct may lie outside a band altogether.
        if (bounds.X1 <= bounds.X0 || bounds.Y1 <= bounds.Y0) bounds = new(0, 0, 0, 0);
        var (x, y, columns, rows) = level.BlockGrid(bounds);
        var blocks = new DecoderBlock[checked(columns * rows)];
        foreach (ref DecoderBlock b in blocks.AsSpan())
            (b.FirstSegment, b.LastSegment, b.FirstChunk, b.LastChunk) = (-1, -1, -1, -1);
        return p = new Precinct
        {
            Bounds = bounds, GridX = x, GridY = y, Columns = columns, Blocks = blocks,
            Inclusion = new TagTree(columns, rows), ZeroPlanes = new TagTree(columns, rows),
        };
    }

    /// <summary>opj_t2_decode_packet() and opj_t2_skip_packet().</summary>
    private bool ReadPacket(int component, int resolution, int precinct, int layer, bool[] pending)
    {
        Component comp = _components[component];
        ResolutionLayout level = comp.Levels[resolution];
        bool wanted = false;
        if (layer < _tile.LayersToDecode && resolution < comp.Resolutions)
        {
            if (_whole) wanted = true;
            else
                foreach (ref readonly Subband band in level.Bands.AsSpan())
                    wanted |= IsWanted(component, resolution, band.Orientation, level.PrecinctBounds(band, precinct));
        }
        bool empty = ReadPacketCore(component, resolution, precinct, layer, wanted);
        if (wanted)
        {
            pending[component] = false;
            comp.Decoded = Math.Max(comp.Decoded, resolution);
        }
        if (pending[component] && comp.Decoded == 0) comp.Decoded = comp.Resolutions - 1;
        if (!empty) return true;
        // Without any data left, all that the other packets could do is raise the resolution that counts as decoded.
        for (int c = 0; c < _components.Length; c++)
            if (_components[c].Decoded < _components[c].Resolutions - 1) return true;
        return false;
    }

    /// <summary>Returns whether the data has come to its end.</summary>
    private bool ReadPacketCore(int component, int resolution, int precinct, int layer, bool wanted)
    {
        ReadOnlySpan<byte> data = _data.Span;
        ResolutionLayout level = _components[component].Levels[resolution];
        Subband[] bands = level.Bands;
        int bandCount = bands.Length, style = _tile.Components[component].BlockStyle;
        if (layer == 0 && _components[component].Precincts[resolution] is { } existing)
        {
            for (int b = 0; b < bandCount; b++)
            {
                if (existing[precinct * bandCount + b] is not { } p) continue;
                p.Inclusion.Reset();
                p.ZeroPlanes.Reset();
                foreach (ref DecoderBlock block in p.Blocks.AsSpan()) (block.FirstSegment, block.LastSegment) = (-1, -1);
            }
        }
        if ((_tile.CodingStyle & J2k.StyleSop) != 0 && data.Length - _position >= 6 && data[_position] == 0xFF && data[_position + 1] == 0x91)
            _position += 6;
        PackedHeaders? packed = _tile.Headers;
        ReadOnlySpan<byte> header = packed is null ? data[_position..] : packed.Data.AsSpan(packed.Position);
        var bits = new HeaderBitReader(header);
        bool present = bits.Bit() != 0, exhausted = header.Length == 0 && (_tile.CodingStyle & J2k.StyleEph) == 0;
        if (present)
        {
            for (int b = 0; b < bandCount; b++)
                if (!bands[b].Empty) ReadBlockHeaders(ref bits, GetPrecinct(component, resolution, precinct, b), bands[b].BitPlanes, layer, style);
            if (!bits.Align()) throw J2k.Error("truncated packet header");
        }
        else bits.Align();
        int read = bits.BytesRead;
        if ((_tile.CodingStyle & J2k.StyleEph) != 0)
        {
            if (header.Length - read < 2 || header[read] != 0xFF || header[read + 1] != 0x92) throw J2k.Error("expected EPH marker");
            read += 2;
        }
        if (packed is null) _position += read; else packed.Position += read;
        if (!present) return exhausted;
        for (int b = 0; b < bandCount; b++)
            if (!bands[b].Empty) ReadBlockData(GetPrecinct(component, resolution, precinct, b), data.Length, wanted);
        return false;
    }

    private static int ReadPassCount(ref HeaderBitReader bits)
    {
        if (bits.Bit() == 0) return 1;
        if (bits.Bit() == 0) return 2;
        uint n = bits.Bits(2);
        if (n != 3) return (int)(3 + n);
        n = bits.Bits(5);
        return n != 31 ? (int)(6 + n) : (int)(37 + bits.Bits(7));
    }

    private static int MaxPasses(int style, int previous)
    {
        if ((style & J2k.BlockTermAll) != 0) return 1;
        if ((style & J2k.BlockLazy) == 0) return 109;
        return previous switch { 0 => 10, 1 or 10 => 2, _ => 1 };
    }

    private int AddSegment(ref DecoderBlock block, int previous, int style)
    {
        int index = _segments.Add(new BlockSegment { MaxPasses = MaxPasses(style, previous < 0 ? 0 : _segments.Items[previous].MaxPasses), Next = -1 });
        if (previous < 0) block.FirstSegment = index; else _segments.Items[previous].Next = index;
        return index;
    }

    private void ReadBlockHeaders(ref HeaderBitReader bits, Precinct precinct, int bandPlanes, int layer, int style)
    {
        for (int i = 0; i < precinct.Blocks.Length; i++)
        {
            ref DecoderBlock block = ref precinct.Blocks[i];
            bool first = block.LastSegment < 0;
            if (!(first ? precinct.Inclusion.Decode(ref bits, i, layer + 1) : bits.Bit() != 0))
            {
                block.NewPasses = 0;
                continue;
            }
            if (first)
            {
                int zero = 0;
                while (!precinct.ZeroPlanes.Decode(ref bits, i, zero)) zero++;
                block.BitPlanes = bandPlanes + 1 - zero;
                block.LengthBits = 3;
            }
            int n = block.NewPasses = ReadPassCount(ref bits);
            while (bits.Bit() != 0) block.LengthBits++;
            int segment = block.LastSegment;
            if (first) segment = AddSegment(ref block, -1, style);
            else if (_segments.Items[segment].Passes == _segments.Items[segment].MaxPasses) segment = AddSegment(ref block, segment, style);
            block.NewSegment = segment;
            for (;;)
            {
                ref BlockSegment s = ref _segments.Items[segment];
                s.NewPasses = (style & J2k.BlockHt) != 0 ? segment == block.FirstSegment ? 1 : n : Math.Min(s.MaxPasses - s.Passes, n);
                int count = block.LengthBits + (s.NewPasses <= 0 ? 0 : BitOperations.Log2((uint)s.NewPasses));
                if (count > 32) throw J2k.Error("invalid number of length bits");
                uint length = bits.Bits(count);
                if (length > int.MaxValue) throw J2k.Error("segment too long");
                s.NewLength = (int)length;
                n -= s.NewPasses;
                if (n <= 0) break;
                segment = AddSegment(ref block, segment, style);
            }
        }
    }

    private void ReadBlockData(Precinct precinct, int end, bool wanted)
    {
        foreach (ref DecoderBlock block in precinct.Blocks.AsSpan())
        {
            if (block.NewPasses == 0) continue;
            for (int segment = block.NewSegment;;)
            {
                ref BlockSegment s = ref _segments.Items[segment];
                if (s.NewLength > end - _position) throw J2k.Error("segment too long");
                block.LastSegment = segment;
                s.Passes += s.NewPasses;
                block.NewPasses -= s.NewPasses;
                if (wanted)
                {
                    // An empty chunk counts too: its passes are decoded from the fill bits.
                    int chunk = _chunks.Add(new BlockChunk { Offset = _position, Length = s.NewLength, Next = -1 });
                    if (block.LastChunk < 0) block.FirstChunk = chunk; else _chunks.Items[block.LastChunk].Next = chunk;
                    block.LastChunk = chunk;
                    s.Length += s.NewLength;
                    s.RealPasses = s.Passes;
                }
                _position += s.NewLength;
                if (block.NewPasses <= 0) break;
                segment = s.Next;
            }
        }
    }

    // ---- Tier 1 and wavelet -----------------------------------------------------------------------------------------

    private readonly record struct BlockJob(Precinct Precinct, int Index, int Resolution, int Band);

    private void DecodeComponent(int index)
    {
        Component comp = _components[index];
        J2kTileComponentParams p = _tile.Components[index];
        J2kRect top = comp.Levels[comp.Resolutions - 1].Bounds;
        int stride = top.Width, size = checked(stride * top.Height);
        var jobs = new List<BlockJob>();
        bool ht = (p.BlockStyle & J2k.BlockHt) != 0;
        long bytes = 0;
        for (int r = 0; r < comp.Resolutions; r++)
        {
            ResolutionLayout level = comp.Levels[r];
            if (p.RoiShift >= (ht ? 1 : 31) && level.PrecinctColumns * level.PrecinctRows > 0) throw J2k.Error("unsupported region of interest");
            if (comp.Precincts[r] is not { } precincts) continue;
            for (int i = 0; i < precincts.Length; i++)
            {
                if (precincts[i] is not { } precinct) continue;
                int band = i % level.Bands.Length, orientation = level.Bands[band].Orientation;
                for (int b = 0; b < precinct.Blocks.Length; b++)
                {
                    ref DecoderBlock block = ref precinct.Blocks[b];
                    if (block.FirstSegment < 0 && block.FirstChunk < 0) continue;
                    if (!_whole && !IsWanted(index, r, orientation, level.BlockBounds(precinct.Bounds, precinct.GridX + b % precinct.Columns, precinct.GridY + b / precinct.Columns))) continue;
                    if (!ht && p.RoiShift + block.BitPlanes >= 31) throw J2k.Error("unsupported number of bit planes");
                    if (block.FirstChunk < 0) continue;
                    jobs.Add(new(precinct, b, r, band));
                    for (int s = block.FirstChunk; s >= 0; s = _chunks.Items[s].Next) bytes += _chunks.Items[s].Length;
                }
            }
        }
        bool reversible = p.Reversible == 1;
        int levels = comp.Decoded + 1;
        var bounds = new J2kRect[levels];
        for (int i = 0; i < levels; i++) bounds[i] = comp.Levels[i].Bounds;
        J2kRect result = comp.Result = bounds[^1];
        if (reversible)
        {
            int[] bands = ArrayPool<int>.Shared.Rent(size);
            try
            {
                bands.AsSpan(0, size).Clear();
                RunJobs(jobs, bytes, comp, p, stride, bands, null);
                comp.Integers = ArrayPool<int>.Shared.Rent(result.Width * result.Height);
                InverseDwt.Run<int, Reversible53>(bands, stride, comp.Integers, result.Width, bounds);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(bands);
            }
        }
        else
        {
            float[] bands = ArrayPool<float>.Shared.Rent(size);
            try
            {
                bands.AsSpan(0, size).Clear();
                RunJobs(jobs, bytes, comp, p, stride, null, bands);
                comp.Reals = ArrayPool<float>.Shared.Rent(result.Width * result.Height);
                InverseDwt.Run<float, Irreversible97>(bands, stride, comp.Reals, result.Width, bounds);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(bands);
            }
        }
    }

    private void RunJobs(List<BlockJob> jobs, long bytes, Component comp, J2kTileComponentParams p, int stride, int[]? integers, float[]? reals)
    {
        if (jobs.Count == 0) return;
        int next = 0;
        // Blocks take very different times, so that the threads fetch them one by one.
        RowParallel.ForRange(jobs.Count, (bytes * 32 + jobs.Count * 2048L) / jobs.Count, (_, _) =>
        {
            for (int i; (i = Interlocked.Increment(ref next) - 1) < jobs.Count;)
            {
                Cancellation.Check();
                DecodeBlock(jobs[i], comp, p, stride, integers, reals);
            }
        });
    }

    private void DecodeBlock(in BlockJob job, Component comp, in J2kTileComponentParams p, int stride, int[]? integers, float[]? reals)
    {
        ReadOnlySpan<byte> data = _data.Span;
        ref readonly DecoderBlock block = ref job.Precinct.Blocks[job.Index];
        ResolutionLayout level = comp.Levels[job.Resolution];
        ref readonly Subband band = ref level.Bands[job.Band];
        J2kRect bounds = level.BlockBounds(job.Precinct.Bounds, job.Precinct.GridX + job.Index % job.Precinct.Columns,
            job.Precinct.GridY + job.Index / job.Precinct.Columns);
        int x = bounds.X0 - band.Bounds.X0, y = bounds.Y0 - band.Bounds.Y0;
        if ((band.Orientation & 1) != 0) x += comp.Levels[job.Resolution - 1].Bounds.Width;
        if ((band.Orientation & 2) != 0) y += comp.Levels[job.Resolution - 1].Bounds.Height;

        int length = 0, count = 0;
        BlockChunk[] chunks = _chunks.Items;
        for (int c = block.FirstChunk; c >= 0; c = chunks[c].Next) length = checked(length + chunks[c].Length);
        for (int s = block.FirstSegment; s >= 0; s = _segments.Items[s].Next) count++;
        Span<BlockSegment> segments = count <= 16 ? stackalloc BlockSegment[count] : new BlockSegment[count];
        count = 0;
        for (int s = block.FirstSegment; s >= 0; s = _segments.Items[s].Next) segments[count++] = _segments.Items[s];
        bool ht = (p.BlockStyle & J2k.BlockHt) != 0;
        T1Decoder t1 = t_blockDecoder ??= new T1Decoder();
        Span<byte> bytes = t1.Bytes(length);
        for (int c = block.FirstChunk, at = 0; c >= 0; c = chunks[c].Next)
        {
            data.Slice(chunks[c].Offset, chunks[c].Length).CopyTo(bytes[at..]);
            at += chunks[c].Length;
        }
        if (ht)
        {
            HtDecoder decoder = t_htDecoder ??= new HtDecoder();
            decoder.Decode(t1, bytes, bounds.Width, bounds.Height, p.RoiShift, block.BitPlanes, band.BitPlanes, p.BlockStyle, segments);
        }
        else t1.Decode(bounds.Width, bounds.Height, band.Orientation, p.RoiShift, block.BitPlanes, p.BlockStyle, segments);
        if (integers is not null) t1.Store(integers.AsSpan(y * stride + x), stride, p.RoiShift);
        else t1.Store(reals.AsSpan(y * stride + x), stride, p.RoiShift, 0.5f * band.Step);
    }

    // ---- Component transform and level shift ------------------------------------------------------------------------

    private void Finish()
    {
        int transformed = 0;
        if (_tile.ComponentTransform != 0 && _components.Length >= 3)
        {
            Component a = _components[0], b = _components[1], c = _components[2];
            if (a.Resolutions != b.Resolutions || a.Resolutions != c.Resolutions || a.Decoded != b.Decoded || a.Decoded != c.Decoded
                || Size(a) != Size(b) || Size(a) != Size(c)) throw J2k.Error("tiles don't all have the same dimension");
            // The original would take the bits of floats for integers here.
            if (_tile.Components[0].Reversible != _tile.Components[1].Reversible || _tile.Components[0].Reversible != _tile.Components[2].Reversible)
                throw J2k.Error("component transform over different wavelets");
            transformed = 3;
        }
        for (int c = 0; c < _components.Length; c++)
        {
            Component comp = _components[c];
            if (comp.Reals is not null) comp.Integers = ArrayPool<int>.Shared.Rent(comp.Result.Width * comp.Result.Height);
        }
        if (transformed == 3)
        {
            int size = Size(_components[0]), width = Math.Max(_components[0].Result.Width, 1);
            RowParallel.ForRange(size / width, width * 6L, (from, to) => TransformRows(from * width, (to - from) * width));
        }
        for (int i = transformed; i < _components.Length; i++)
        {
            int c = i;
            Component comp = _components[c];
            int width = comp.Result.Width;
            RowParallel.ForRange(comp.Result.Height, width * 2L, (from, to) =>
            {
                Span<int> samples = comp.Integers.AsSpan(from * width, (to - from) * width);
                if (comp.Reals is not null) SampleMath.Round(comp.Reals.AsSpan(from * width, samples.Length), samples, Limits(c));
                else SampleMath.Shift(samples, Limits(c));
            });
        }
        foreach (Component comp in _components)
        {
            if (comp.Reals is not null) ArrayPool<float>.Shared.Return(comp.Reals);
            comp.Reals = null;
        }

        static int Size(Component c) => checked(c.Result.Width * c.Result.Height);
    }

    private (int Shift, int Min, int Max) Limits(int c)
    {
        J2kComponent info = _tile.Image.Components[c];
        int shift = _tile.Components[c].DcLevelShift, p = info.Precision;
        return info.Signed ? (shift, -(1 << p - 1), (1 << p - 1) - 1) : (shift, 0, (int)((1u << p) - 1));
    }

    private void TransformRows(int start, int count)
    {
        Component a = _components[0], b = _components[1], c = _components[2];
        Span<int> r = a.Integers.AsSpan(start, count), g = b.Integers.AsSpan(start, count), u = c.Integers.AsSpan(start, count);
        // Short runs, so that both steps find the samples in the cache.
        for (int run; count > 0; count -= run, start += run, r = r[run..], g = g[run..], u = u[run..])
        {
            run = Math.Min(count, 4096);
            if (a.Reals is null)
            {
                SampleMath.InverseReversible(r[..run], g[..run], u[..run]);
                SampleMath.Shift(r[..run], Limits(0));
                SampleMath.Shift(g[..run], Limits(1));
                SampleMath.Shift(u[..run], Limits(2));
            }
            else
            {
                Span<float> fr = a.Reals.AsSpan(start, run), fg = b.Reals.AsSpan(start, run), fb = c.Reals.AsSpan(start, run);
                SampleMath.InverseIrreversible(fr, fg, fb);
                SampleMath.Round(fr, r, Limits(0));
                SampleMath.Round(fg, g, Limits(1));
                SampleMath.Round(fb, u, Limits(2));
            }
        }
    }

    /// <summary>Keeps only the wanted window of a component.</summary>
    private static void Crop(Component comp)
    {
        int level = comp.Levels.Length - 1 - comp.Decoded;
        J2kRect w = comp.Window, all = comp.Result;
        var window = new J2kRect((int)J2k.CeilDivPow2((uint)w.X0, level), (int)J2k.CeilDivPow2((uint)w.Y0, level),
            (int)J2k.CeilDivPow2((uint)w.X1, level), (int)J2k.CeilDivPow2((uint)w.Y1, level));
        comp.Result = window;
        if (comp.Integers is not null) comp.Integers = Cut(comp.Integers);
        if (comp.Reals is not null) comp.Reals = Cut(comp.Reals);

        T[] Cut<T>(T[] source)
        {
            T[] target = ArrayPool<T>.Shared.Rent(window.Width * window.Height);
            for (int y = 0; y < window.Height; y++)
                source.AsSpan((window.Y0 - all.Y0 + y) * all.Width + window.X0 - all.X0, window.Width).CopyTo(target.AsSpan(y * window.Width));
            ArrayPool<T>.Shared.Return(source);
            return target;
        }
    }
}
