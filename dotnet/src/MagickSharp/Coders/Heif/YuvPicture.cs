namespace MagickSharp.Coders.Heif;

/// <summary>
/// Planes of a decoded picture, or of one to encode. Samples are 16-bit words whatever the depth. The buffers come from
/// the pool; codecs that work in larger buffers give the position of the first sample.
/// </summary>
internal sealed class YuvPicture : IDisposable
{
    private ushort[]?[] _planes;

    /// <summary>Rents planes without clearing them. Strides are multiples of 64.</summary>
    public YuvPicture(int width, int height, ChromaFormat chroma, int lumaDepth, int chromaDepth)
        : this(width, height, chroma, lumaDepth, chromaDepth, Align(width), chroma == ChromaFormat.Monochrome ? 0 : Align(ChromaSize(width, chroma >= ChromaFormat.Yuv444 ? 0 : 1)))
    {
        long luma = (long)Stride(0) * height, other = (long)Stride(1) * ChromaHeight;
        if (luma > Array.MaxLength) throw new MagickException($"image is too large {width}x{height}");
        _planes[0] = ArrayPool<ushort>.Shared.Rent((int)luma);
        if (chroma == ChromaFormat.Monochrome) return;
        _planes[1] = ArrayPool<ushort>.Shared.Rent((int)other);
        _planes[2] = ArrayPool<ushort>.Shared.Rent((int)other);
    }

    private YuvPicture(int width, int height, ChromaFormat chroma, int lumaDepth, int chromaDepth, int lumaStride, int chromaStride)
    {
        (Width, Height, Chroma, LumaDepth, ChromaDepth, _lumaStride, _chromaStride) = (width, height, chroma, lumaDepth, chromaDepth, lumaStride, chromaStride);
        _planes = new ushort[]?[3];
    }

    /// <summary>Takes over rented planes of any layout.</summary>
    /// <param name="lumaOffset">Index of the top left sample in the first plane.</param>
    /// <param name="chromaOffset">The same for the second and third plane.</param>
    public static YuvPicture Adopt(int width, int height, ChromaFormat chroma, int lumaDepth, int chromaDepth,
        ushort[] y, int lumaStride, int lumaOffset, ushort[]? u, ushort[]? v, int chromaStride, int chromaOffset)
        => new(width, height, chroma, lumaDepth, chromaDepth, lumaStride, chromaStride)
        {
            _planes = [y, u, v], _lumaOffset = lumaOffset, _chromaOffset = chromaOffset,
        };

    private readonly int _lumaStride, _chromaStride;
    private int _lumaOffset, _chromaOffset;

    public int Width { get; }
    public int Height { get; }
    public ChromaFormat Chroma { get; }
    public int LumaDepth { get; }
    public int ChromaDepth { get; }
    /// <summary>What the bitstream says about the colours, if anything. A colr box wins over it.</summary>
    public NclxColor? Color { get; set; }

    public bool IsMonochrome => Chroma == ChromaFormat.Monochrome;
    /// <summary>log2 of the horizontal subsampling of chroma.</summary>
    public int ShiftX => Chroma is ChromaFormat.Yuv420 or ChromaFormat.Yuv422 ? 1 : 0;
    public int ShiftY => Chroma == ChromaFormat.Yuv420 ? 1 : 0;
    /// <summary>Chroma sizes are rounded up.</summary>
    public int ChromaWidth => IsMonochrome ? 0 : ChromaSize(Width, ShiftX);
    public int ChromaHeight => IsMonochrome ? 0 : ChromaSize(Height, ShiftY);

    public int PlaneWidth(int plane) => plane == 0 ? Width : ChromaWidth;
    public int PlaneHeight(int plane) => plane == 0 ? Height : ChromaHeight;
    public int Stride(int plane) => plane == 0 ? _lumaStride : _chromaStride;

    /// <summary>A row of a plane: 0 luma, 1 Cb, 2 Cr.</summary>
    public Span<ushort> Row(int plane, int y)
        => _planes[plane].AsSpan((plane == 0 ? _lumaOffset : _chromaOffset) + y * Stride(plane), PlaneWidth(plane));

    /// <summary>From the first sample of a plane to the end of its buffer.</summary>
    public Span<ushort> Plane(int plane) => _planes[plane].AsSpan(plane == 0 ? _lumaOffset : _chromaOffset);

    private static int Align(int width) => (width + 63) & ~63;
    private static int ChromaSize(int size, int shift) => (size + shift) >> shift;

    public void Dispose()
    {
        ushort[]?[] planes = _planes;
        _planes = new ushort[]?[3];
        foreach (ushort[]? p in planes) if (p is not null) ArrayPool<ushort>.Shared.Return(p);
    }
}
