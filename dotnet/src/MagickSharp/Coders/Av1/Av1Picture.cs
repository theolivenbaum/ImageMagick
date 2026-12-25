using System.Buffers;

namespace MagickSharp.Coders.Av1;

/// <summary>
/// Planes of a picture in pooled memory, 16 bits per sample whatever the bit depth. The rows are longer and the planes
/// higher than the picture, so that whole blocks can be written at its edges.
/// </summary>
internal sealed class Av1Picture : IDisposable
{
    /// <summary>Extra samples right of and rows below the picture, at least one transform block each.</summary>
    private const int Margin = 160;
    /// <summary>Samples left of and rows above the picture, for the edge handling of the filters.</summary>
    private const int Before = 32, Above = 4;

    public readonly int Width, Height, BitDepth, SubsamplingX, SubsamplingY, PlaneCount;
    public readonly ushort[][] Planes;
    public readonly int[] Strides;
    /// <summary>Index of the top left sample.</summary>
    public readonly int[] Origins;

    public Av1Picture(int width, int height, int bitDepth, int subsamplingX, int subsamplingY, bool monochrome)
    {
        (Width, Height, BitDepth, SubsamplingX, SubsamplingY) = (width, height, bitDepth, subsamplingX, subsamplingY);
        PlaneCount = monochrome ? 1 : 3;
        Planes = new ushort[PlaneCount][];
        Strides = new int[PlaneCount];
        Origins = new int[PlaneCount];
        for (int p = 0; p < PlaneCount; p++)
        {
            Strides[p] = (Before + PlaneWidth(p) + Margin + 31) & ~31;
            Origins[p] = Above * Strides[p] + Before;
            long size = (long)Strides[p] * (Above + PlaneHeight(p) + Margin);
            if (size > Array.MaxLength) throw new MagickException("AV1: picture is too large");
            Planes[p] = ArrayPool<ushort>.Shared.Rent((int)size);
        }
    }

    public bool Monochrome => PlaneCount == 1;

    public int PlaneWidth(int plane) => plane == 0 ? Width : (Width + SubsamplingX) >> SubsamplingX;
    public int PlaneHeight(int plane) => plane == 0 ? Height : (Height + SubsamplingY) >> SubsamplingY;

    public Span<ushort> Row(int plane, int y) => Planes[plane].AsSpan(Origins[plane] + y * Strides[plane], PlaneWidth(plane));

    public void Dispose()
    {
        for (int p = 0; p < PlaneCount; p++)
        {
            if (Planes[p] is { Length: > 0 } a) ArrayPool<ushort>.Shared.Return(a);
            Planes[p] = [];
        }
    }
}
