using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>
/// A picture and what is known about its blocks. Shared by the decoder's threads, and by decoder and encoder. Everything
/// is rented and returned by <see cref="Dispose"/>, except the planes once <see cref="TakePlanes"/> has given them away.
/// </summary>
internal sealed class HevcPicture : IDisposable
{
    /// <summary>Bits of <see cref="Edges"/>, for 4x4 blocks whose left or upper border the deblocking filter treats.</summary>
    public const byte VerticalEdge = 1, HorizontalEdge = 2;

    public readonly SequenceParameters Sps;
    public readonly PictureParameters Pps;
    public readonly int Width, Height, CtbLog2, WidthInCtbs, HeightInCtbs, ShiftX, ShiftY, Components;

    private readonly ushort[]?[] _planes = new ushort[]?[3];
    private readonly int _lumaStride, _chromaStride;

    /// <summary>Per 4x4 block: luma prediction mode, and edges.</summary>
    public readonly byte[] Modes, Edges;
    public readonly int Stride4;
    /// <summary>Per 8x8 block: depth in the coding quadtree, QpY, and whether the loop filters leave the samples alone.</summary>
    public readonly byte[] Depths;
    public readonly sbyte[] Qps;
    public readonly bool[] Unfiltered;
    public readonly int Stride8;
    /// <summary>Set when any block is in <see cref="Unfiltered"/>.</summary>
    public volatile bool HasUnfiltered;

    /// <summary>Per CTB, by raster address: slice segment and tile it is in, and its place in tile scan order.</summary>
    public readonly SliceHeader?[] Slices;
    public readonly int[] TileOf, RasterToTile, TileToRaster;
    public readonly SaoParameters[] Sao;
    public readonly bool[] TileRowStart;

    public HevcPicture(SequenceParameters sps, PictureParameters pps)
    {
        (Sps, Pps, Width, Height, CtbLog2, ShiftX, ShiftY) = (sps, pps, sps.Width, sps.Height, sps.CtbLog2, sps.ShiftX, sps.ShiftY);
        (WidthInCtbs, HeightInCtbs) = (sps.WidthInCtbs, sps.HeightInCtbs);
        Components = sps.Chroma == ChromaFormat.Monochrome ? 1 : 3;
        int paddedWidth = WidthInCtbs << CtbLog2, paddedHeight = HeightInCtbs << CtbLog2, ctbs = WidthInCtbs * HeightInCtbs;
        _lumaStride = paddedWidth + 31 & ~31;
        _chromaStride = Components == 1 ? 0 : (paddedWidth >> ShiftX) + 31 & ~31;
        (Stride4, Stride8) = (paddedWidth >> 2, paddedWidth >> 3);
        int blocks4 = Stride4 * (paddedHeight >> 2), blocks8 = Stride8 * (paddedHeight >> 3);

        int[] columns = pps.ColumnBounds(sps), rows = pps.RowBounds(sps);
        _planes[0] = ArrayPool<ushort>.Shared.Rent(checked(_lumaStride * paddedHeight));
        for (int c = 1; c < Components; c++) _planes[c] = ArrayPool<ushort>.Shared.Rent(_chromaStride * (paddedHeight >> ShiftY));
        Modes = ArrayPool<byte>.Shared.Rent(blocks4);
        Edges = ArrayPool<byte>.Shared.Rent(blocks4);
        Depths = ArrayPool<byte>.Shared.Rent(blocks8);
        Qps = ArrayPool<sbyte>.Shared.Rent(blocks8);
        Unfiltered = ArrayPool<bool>.Shared.Rent(blocks8);
        Slices = ArrayPool<SliceHeader?>.Shared.Rent(ctbs);
        TileOf = ArrayPool<int>.Shared.Rent(ctbs);
        RasterToTile = ArrayPool<int>.Shared.Rent(ctbs);
        TileToRaster = ArrayPool<int>.Shared.Rent(ctbs);
        Sao = ArrayPool<SaoParameters>.Shared.Rent(ctbs);
        TileRowStart = ArrayPool<bool>.Shared.Rent(ctbs);
        Edges.AsSpan(0, blocks4).Clear();
        Unfiltered.AsSpan(0, blocks8).Clear();
        Slices.AsSpan(0, ctbs).Clear();
        Sao.AsSpan(0, ctbs).Clear();

        int address = 0;
        for (int row = 0; row + 1 < rows.Length; row++)
            for (int column = 0; column + 1 < columns.Length; column++)
                for (int y = rows[row]; y < rows[row + 1]; y++)
                    for (int x = columns[column]; x < columns[column + 1]; x++)
                    {
                        int raster = y * WidthInCtbs + x;
                        TileOf[raster] = row * columns.Length + column;
                        TileRowStart[raster] = x == columns[column];
                        RasterToTile[raster] = address;
                        TileToRaster[address++] = raster;
                    }
    }

    public int Stride(int component) => component == 0 ? _lumaStride : _chromaStride;
    public ushort[] Plane(int component) => _planes[component]!;
    public int PlaneWidth(int component) => component == 0 ? Width : Width >> ShiftX;
    public int PlaneHeight(int component) => component == 0 ? Height : Height >> ShiftY;
    public int Depth(int component) => component == 0 ? Sps.LumaDepth : Sps.ChromaDepth;

    /// <summary>Whether sample adaptive offset of a CTB may look at samples of another one (8.7.3.2).</summary>
    public bool SaoAcross(int current, int other)
    {
        if (!Pps.FilterAcrossTiles && TileOf[current] != TileOf[other]) return false;
        SliceHeader a = Slices[current]!, b = Slices[other]!;
        // The later one in decoding order decides.
        return a.SliceAddress == b.SliceAddress || (RasterToTile[other] < RasterToTile[current] ? a : b).FilterAcrossSlices;
    }

    /// <summary>Hands the planes over, cropped to the conformance window.</summary>
    public YuvPicture TakePlanes()
    {
        SequenceParameters s = Sps;
        YuvPicture picture = YuvPicture.Adopt(Width - s.CropLeft - s.CropRight, Height - s.CropTop - s.CropBottom, s.Chroma, s.LumaDepth, s.ChromaDepth,
            _planes[0]!, _lumaStride, s.CropTop * _lumaStride + s.CropLeft,
            _planes[1], _planes[2], _chromaStride, (s.CropTop >> ShiftY) * _chromaStride + (s.CropLeft >> ShiftX));
        picture.Color = s.Color;
        _planes.AsSpan().Clear();
        return picture;
    }

    public void Dispose()
    {
        foreach (ushort[]? p in _planes) if (p is not null) ArrayPool<ushort>.Shared.Return(p);
        _planes.AsSpan().Clear();
        ArrayPool<byte>.Shared.Return(Modes);
        ArrayPool<byte>.Shared.Return(Edges);
        ArrayPool<byte>.Shared.Return(Depths);
        ArrayPool<sbyte>.Shared.Return(Qps);
        ArrayPool<bool>.Shared.Return(Unfiltered);
        ArrayPool<SliceHeader?>.Shared.Return(Slices, clearArray: true);
        ArrayPool<int>.Shared.Return(TileOf);
        ArrayPool<int>.Shared.Return(RasterToTile);
        ArrayPool<int>.Shared.Return(TileToRaster);
        ArrayPool<SaoParameters>.Shared.Return(Sao);
        ArrayPool<bool>.Shared.Return(TileRowStart);
    }
}

/// <summary>Sample adaptive offset of the components of one CTB.</summary>
[System.Runtime.CompilerServices.InlineArray(3)]
internal struct SaoParameters
{
    private SaoComponent _first;
}

internal struct SaoComponent
{
    /// <summary>0 none, 1 band offset, 2 edge offset.</summary>
    public byte Type;
    /// <summary>First band, or class of edges.</summary>
    public byte Position;
    /// <summary>SaoOffsetVal from index 1 on.</summary>
    public short Offset1, Offset2, Offset3, Offset4;
}
