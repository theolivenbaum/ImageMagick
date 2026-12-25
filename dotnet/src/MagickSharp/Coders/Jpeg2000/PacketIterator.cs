// Ported from OpenJPEG 2.5.0 (pi.c), BSD-2-Clause: licenses/openjpeg.txt.
namespace MagickSharp.Coders.Jpeg2000;

/// <summary>What a progression runs over. Position ranges always cover the whole tile.</summary>
internal struct PacketRange
{
    public uint Resolution0, Resolution1, Component0, Component1, Layer0, Layer1;
    public J2kProgression Progression;
}

internal interface IPacketVisitor
{
    /// <summary>Handles one packet; false ends the iteration.</summary>
    bool Visit(int component, int resolution, int precinct, int layer);
}

/// <summary>Enumerates the packets of a tile in the order of a progression, each packet once over all progressions.</summary>
internal sealed class PacketIterator
{
    private struct Level
    {
        public int PrecinctWidthExp, PrecinctHeightExp;
        public uint Pw, Ph;
    }

    private readonly Level[][] _levels;
    private readonly J2kComponent[] _components;
    private readonly uint _tx0, _ty0, _tx1, _ty1, _stepC, _stepR, _stepL, _includeSize;
    private readonly bool _trackIncluded;
    /// <summary>One bit per packet, in pages that exist once a packet of theirs was visited.</summary>
    private readonly ulong[]?[] _included;
    private const int PageBits = 15;

    public uint MaxResolutions { get; }

    /// <param name="layers">Layer count that sizes the packet index: one more than the tile has when decoding.</param>
    /// <param name="trackIncluded">Whether several progressions may meet the same packet.</param>
    public PacketIterator(in J2kTileGrid grid, J2kImage image, ReadOnlySpan<J2kTileComponentParams> parameters, int tile,
        uint layers, bool trackIncluded)
    {
        J2k.TileBounds(grid, image, tile, out _tx0, out _ty0, out _tx1, out _ty1);
        _components = image.Components;
        _levels = new Level[_components.Length][];
        uint maxPrecincts = 0, maxResolutions = 0;
        for (int c = 0; c < _levels.Length; c++)
        {
            J2kComponent comp = _components[c];
            ref readonly J2kTileComponentParams p = ref parameters[c];
            uint tcx0 = J2k.CeilDiv(_tx0, comp.Dx), tcy0 = J2k.CeilDiv(_ty0, comp.Dy);
            uint tcx1 = J2k.CeilDiv(_tx1, comp.Dx), tcy1 = J2k.CeilDiv(_ty1, comp.Dy);
            maxResolutions = Math.Max(maxResolutions, (uint)p.Resolutions);
            var levels = _levels[c] = new Level[p.Resolutions];
            for (int r = 0, level = p.Resolutions - 1; r < levels.Length; r++, level--)
            {
                int pdx = p.PrecinctWidth(r), pdy = p.PrecinctHeight(r);
                uint rx0 = J2k.CeilDivPow2(tcx0, level), ry0 = J2k.CeilDivPow2(tcy0, level);
                uint rx1 = J2k.CeilDivPow2(tcx1, level), ry1 = J2k.CeilDivPow2(tcy1, level);
                uint pw = rx0 == rx1 ? 0 : J2k.CeilDivPow2(rx1, pdx) - (rx0 >> pdx);
                uint ph = ry0 == ry1 ? 0 : J2k.CeilDivPow2(ry1, pdy) - (ry0 >> pdy);
                levels[r] = new Level { PrecinctWidthExp = pdx, PrecinctHeightExp = pdy, Pw = pw, Ph = ph };
                maxPrecincts = Math.Max(maxPrecincts, unchecked(pw * ph));
            }
        }
        MaxResolutions = maxResolutions;
        unchecked
        {
            _stepC = maxPrecincts;
            _stepR = (uint)_components.Length * _stepC;
            _stepL = maxResolutions * _stepR;
        }
        if ((ulong)_stepL * layers > uint.MaxValue) throw J2k.Error("too many packets");
        _includeSize = _stepL * layers;
        _trackIncluded = trackIncluded;
        _included = trackIncluded ? new ulong[]?[(_includeSize >> PageBits) + 1] : [];
    }

    /// <summary>Marks a packet as visited; false when it was before.</summary>
    private bool Include(uint index)
    {
        if (!_trackIncluded) return true;
        ulong[] page = _included[index >> PageBits] ??= new ulong[1 << PageBits - 6];
        ref ulong word = ref page[index >> 6 & (1 << PageBits - 6) - 1];
        ulong bit = 1ul << (int)(index & 63);
        if ((word & bit) != 0) return false;
        word |= bit;
        return true;
    }

    private uint Index(uint layer, uint resolution, uint component, uint precinct)
        => unchecked(layer * _stepL + resolution * _stepR + component * _stepC + precinct);

    /// <summary>Runs one progression. The end of the enumeration for a malformed range is that of the original.</summary>
    public void Run<TVisitor>(in PacketRange range, ref TVisitor visitor) where TVisitor : struct, IPacketVisitor, allows ref struct
    {
        if (range.Component0 >= _levels.Length || range.Component1 > _levels.Length) return;
        switch (range.Progression)
        {
            case J2kProgression.Lrcp:
                for (uint l = range.Layer0; l < range.Layer1; l++)
                for (uint r = range.Resolution0; r < range.Resolution1; r++)
                    if (!Precincts(range, l, r, ref visitor)) return;
                return;
            case J2kProgression.Rlcp:
                for (uint r = range.Resolution0; r < range.Resolution1; r++)
                for (uint l = range.Layer0; l < range.Layer1; l++)
                    if (!Precincts(range, l, r, ref visitor)) return;
                return;
            case J2kProgression.Rpcl:
            {
                if (!Steps(0, _levels.Length, out uint dx, out uint dy)) return;
                for (uint r = range.Resolution0; r < range.Resolution1; r++)
                for (uint y = _ty0; y < _ty1; y = Next(y, dy))
                for (uint x = _tx0; x < _tx1; x = Next(x, dx))
                for (uint c = range.Component0; c < range.Component1; c++)
                    if (!Position(range, c, r, x, y, ref visitor)) return;
                return;
            }
            case J2kProgression.Pcrl:
            {
                if (!Steps(0, _levels.Length, out uint dx, out uint dy)) return;
                for (uint y = _ty0; y < _ty1; y = Next(y, dy))
                for (uint x = _tx0; x < _tx1; x = Next(x, dx))
                for (uint c = range.Component0; c < range.Component1; c++)
                for (uint r = range.Resolution0; r < range.Resolution1; r++)
                    if (!Position(range, c, r, x, y, ref visitor)) return;
                return;
            }
            case J2kProgression.Cprl:
                for (uint c = range.Component0; c < range.Component1; c++)
                {
                    if (!Steps((int)c, 1, out uint dx, out uint dy)) return;
                    for (uint y = _ty0; y < _ty1; y = Next(y, dy))
                    for (uint x = _tx0; x < _tx1; x = Next(x, dx))
                    for (uint r = range.Resolution0; r < range.Resolution1; r++)
                        if (!Position(range, c, r, x, y, ref visitor)) return;
                }
                return;
            default:
                return;
        }
    }

    private static uint Next(uint v, uint step) => J2k.AddSaturate(v, step - v % step);

    private bool Precincts<TVisitor>(in PacketRange range, uint layer, uint resolution, ref TVisitor visitor)
        where TVisitor : struct, IPacketVisitor, allows ref struct
    {
        for (uint c = range.Component0; c < range.Component1; c++)
        {
            Level[] levels = _levels[c];
            if (resolution >= (uint)levels.Length) continue;
            uint count = unchecked(levels[resolution].Pw * levels[resolution].Ph);
            for (uint p = 0; p < count; p++)
            {
                uint index = Index(layer, resolution, c, p);
                if (index >= _includeSize) return false;
                if (Include(index) && !visitor.Visit((int)c, (int)resolution, (int)p, (int)layer)) return false;
            }
        }
        return true;
    }

    /// <summary>Smallest precinct size over some components, on the reference grid.</summary>
    private bool Steps(int first, int count, out uint dx, out uint dy)
    {
        (dx, dy) = (0, 0);
        for (int c = first; c < first + count; c++)
        {
            Level[] levels = _levels[c];
            for (int r = 0; r < levels.Length; r++)
            {
                int sx = levels[r].PrecinctWidthExp + levels.Length - 1 - r, sy = levels[r].PrecinctHeightExp + levels.Length - 1 - r;
                if (sx < 32 && _components[c].Dx <= uint.MaxValue / (1u << sx))
                {
                    uint d = _components[c].Dx << sx;
                    dx = dx == 0 ? d : Math.Min(dx, d);
                }
                if (sy < 32 && _components[c].Dy <= uint.MaxValue / (1u << sy))
                {
                    uint d = _components[c].Dy << sy;
                    dy = dy == 0 ? d : Math.Min(dy, d);
                }
            }
        }
        return dx != 0 && dy != 0;
    }

    /// <summary>All layers of the precinct whose upper left corner is at a position, if one is.</summary>
    private bool Position<TVisitor>(in PacketRange range, uint c, uint r, uint x, uint y, ref TVisitor visitor)
        where TVisitor : struct, IPacketVisitor, allows ref struct
    {
        Level[] levels = _levels[c];
        if (r >= (uint)levels.Length) return true;
        ref readonly Level level = ref levels[r];
        if (level.Pw == 0 || level.Ph == 0) return true;
        uint dx = _components[c].Dx, dy = _components[c].Dy;
        int down = levels.Length - 1 - (int)r;
        ulong sx = (ulong)dx << down, sy = (ulong)dy << down;
        if (sx > int.MaxValue || sy > int.MaxValue) return true;
        int rpx = level.PrecinctWidthExp + down, rpy = level.PrecinctHeightExp + down;
        if (rpx >= 31 || rpy >= 31 || (ulong)dx << rpx > uint.MaxValue || (ulong)dy << rpy > uint.MaxValue) return true;
        uint stepX = (uint)sx, stepY = (uint)sy;
        uint try0 = J2k.CeilDiv(_ty0, stepY), trx0 = J2k.CeilDiv(_tx0, stepX);
        unchecked
        {
            if (y % (dy << rpy) != 0 && !(y == _ty0 && (try0 << down) % (1u << rpy) != 0)) return true;
            if (x % (dx << rpx) != 0 && !(x == _tx0 && (trx0 << down) % (1u << rpx) != 0)) return true;
            if (trx0 == J2k.CeilDiv(_tx1, stepX) || try0 == J2k.CeilDiv(_ty1, stepY)) return true;
            uint column = (J2k.CeilDiv(x, stepX) >> level.PrecinctWidthExp) - (trx0 >> level.PrecinctWidthExp);
            uint row = (J2k.CeilDiv(y, stepY) >> level.PrecinctHeightExp) - (try0 >> level.PrecinctHeightExp);
            uint precinct = column + row * level.Pw;
            for (uint l = range.Layer0; l < range.Layer1; l++)
            {
                uint index = Index(l, r, c, precinct);
                if (index >= _includeSize) return false;
                if (Include(index) && !visitor.Visit((int)c, (int)r, (int)precinct, (int)l)) return false;
            }
        }
        return true;
    }
}
