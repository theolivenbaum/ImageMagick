using System.Buffers;

namespace MagickSharp.Coders.Av1;

/// <summary>A block as the parser hands it to reconstruction.</summary>
internal struct Av1Block
{
    /// <summary>Position in 4x4 units.</summary>
    public ushort X, Y;
    public byte Size, YMode, UvMode, Tx, UvTx, PaletteY, PaletteUv;
    /// <summary>See <see cref="EdgeFlags"/>.</summary>
    public byte Edges;
    /// <summary>Angle steps; for a filter-intra block <see cref="YAngle"/> is the filter.</summary>
    public sbyte YAngle, UvAngle, AlphaU, AlphaV;
    public bool Skip, HasChroma, BlockCopy, SmoothY, SmoothUv;
    /// <summary>Motion vector of a block copy in whole pixels.</summary>
    public short VectorX, VectorY;
}

/// <summary>
/// Blocks and residuals of one superblock row of a tile. The stream holds, per block in order: the colours of its palettes,
/// their index maps with four indices to a word, and the transform blocks. A transform block is a header (number of
/// coefficients, type at bit 11, size at bit 16, position in 4x4 units at bits 21 and 26) followed by its coefficients, the
/// position in the low 10 bits and the dequantised value above.
/// </summary>
internal sealed class Av1BlockList : IDisposable
{
    public Av1Block[] Blocks = ArrayPool<Av1Block>.Shared.Rent(256);
    public uint[] Stream = ArrayPool<uint>.Shared.Rent(1 << 14);
    public int BlockCount, StreamLength;
    /// <summary>Per superblock, where its blocks and its part of the stream start.</summary>
    public (int Block, int Stream)[] Starts = [];

    public void Reset(int superblocks)
    {
        BlockCount = StreamLength = 0;
        if (Starts.Length < superblocks + 1) Starts = new (int, int)[superblocks + 1];
    }

    public ref Av1Block Add()
    {
        if (BlockCount == Blocks.Length) Grow(ref Blocks, BlockCount, BlockCount + 1);
        ref Av1Block b = ref Blocks[BlockCount++];
        b = default;
        return ref b;
    }

    /// <summary>Makes room for so many more words.</summary>
    public void Reserve(int words)
    {
        if (StreamLength + words > Stream.Length) Grow(ref Stream, StreamLength, StreamLength + words);
    }

    private static void Grow<T>(ref T[] array, int used, int needed)
    {
        T[] larger = ArrayPool<T>.Shared.Rent(Math.Max(array.Length * 2, needed));
        array.AsSpan(0, used).CopyTo(larger);
        ArrayPool<T>.Shared.Return(array);
        array = larger;
    }

    public void Dispose()
    {
        if (Blocks.Length != 0) ArrayPool<Av1Block>.Shared.Return(Blocks);
        if (Stream.Length != 0) ArrayPool<uint>.Shared.Return(Stream);
        Blocks = [];
        Stream = [];
    }
}
