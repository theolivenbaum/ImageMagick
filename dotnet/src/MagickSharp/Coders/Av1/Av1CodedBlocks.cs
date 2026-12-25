namespace MagickSharp.Coders.Av1;

/// <summary>What an encoder decided for a block.</summary>
internal struct Av1CodedBlock
{
    /// <summary>Position in 4x4 units.</summary>
    public ushort X, Y;
    /// <summary>Level of the partition tree: 1 for 64x64 to 4 for 8x8; 5 for 4x4.</summary>
    public byte Level, YMode, UvMode, Tx, UvTx;
    public sbyte YAngle, UvAngle, AlphaU, AlphaV;
    /// <summary>No coefficients in any plane; no coefficients in luma.</summary>
    public bool Skip, LumaSkip;
    /// <summary>Where the transform blocks of luma and of chroma start in the stream.</summary>
    public int LumaStart, ChromaStart;
    /// <summary>Number of colours of the palettes, and where those are in the stream: colours, then four pixels per word.</summary>
    public byte PaletteY, PaletteUv;
    public int PaletteYStart, PaletteUvStart;
}

/// <summary>
/// Blocks of a superblock row in coding order. The stream holds per transform block: number of coefficients with the type
/// at bit 12, then the levels with signs, from the lowest frequency on.
/// </summary>
internal sealed class Av1CodedBlocks : IDisposable
{
    public Av1CodedBlock[] Blocks = ArrayPool<Av1CodedBlock>.Shared.Rent(512);
    public int[] Stream = ArrayPool<int>.Shared.Rent(1 << 14);
    public int Count, StreamLength;

    public void Reset() => Count = StreamLength = 0;

    public ref Av1CodedBlock Add()
    {
        if (Count == Blocks.Length) Grow(ref Blocks, Count, Count + 1);
        return ref Blocks[Count++];
    }

    /// <summary>Room for so many more words.</summary>
    public Span<int> Reserve(int words)
    {
        if (StreamLength + words > Stream.Length) Grow(ref Stream, StreamLength, StreamLength + words);
        return Stream.AsSpan(StreamLength, words);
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
        ArrayPool<Av1CodedBlock>.Shared.Return(Blocks);
        ArrayPool<int>.Shared.Return(Stream);
        (Blocks, Stream) = ([], []);
    }
}

/// <summary>What the syntax remembers of the blocks above (one entry per 4x4 unit) or left.</summary>
internal sealed class Av1SyntaxContext(int units, bool palettes)
{
    public readonly byte[] Partition = new byte[units], Skip = new byte[units], TxIntra = new byte[units], Mode = new byte[units], UvMode = new byte[units];
    /// <summary>Only for pictures that may have palettes: numbers of colours, and per unit eight colours of each plane.</summary>
    public readonly byte[] Palette = palettes ? new byte[units] : [], PaletteUv = palettes ? new byte[units] : [];
    public readonly ushort[] Colors = palettes ? new ushort[units * 24] : [];
    /// <summary>Per plane, see the parser.</summary>
    public readonly byte[][] Levels = [new byte[units], new byte[units], new byte[units]];

    public void Reset()
    {
        Partition.AsSpan().Clear();
        Skip.AsSpan().Clear();
        TxIntra.AsSpan().Clear();
        Mode.AsSpan().Clear();
        UvMode.AsSpan().Clear();
        Palette.AsSpan().Clear();
        PaletteUv.AsSpan().Clear();
        foreach (byte[] l in Levels) l.AsSpan().Fill(0x40);
    }

    /// <summary>Copies the entries of a square of luma units from another place; chroma levels are not part of it.</summary>
    public void CopyTo(int at, Av1SyntaxContext d, int to, int n)
    {
        Partition.AsSpan(at >> 1, n >> 1).CopyTo(d.Partition.AsSpan(to >> 1));
        Skip.AsSpan(at, n).CopyTo(d.Skip.AsSpan(to));
        TxIntra.AsSpan(at, n).CopyTo(d.TxIntra.AsSpan(to));
        Mode.AsSpan(at, n).CopyTo(d.Mode.AsSpan(to));
        Levels[0].AsSpan(at, n).CopyTo(d.Levels[0].AsSpan(to));
        if (Palette.Length == 0 || d.Palette.Length == 0) return;
        Palette.AsSpan(at, n).CopyTo(d.Palette.AsSpan(to));
        Colors.AsSpan(at * 24, n * 24).CopyTo(d.Colors.AsSpan(to * 24));
    }

    /// <summary>Notes the palette of a block in one plane or in both chroma planes.</summary>
    public void SetPalette(int at, int n, int plane, int size, ReadOnlySpan<int> colors)
    {
        (plane == 0 ? Palette : PaletteUv).AsSpan(at, n).Fill((byte)size);
        if (size == 0) return;
        for (int i = 0; i < n; i++)
            for (int k = 0; k < (plane == 0 ? 8 : 16); k++) Colors[(at + i) * 24 + plane * 8 + k] = (ushort)colors[k];
    }

    /// <summary>Context of the flag that a luma transform block smaller than its block has no coefficients.</summary>
    internal static int LumaSkip(ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        int a = 0, l = 0;
        foreach (byte v in above) a |= v;
        foreach (byte v in left) l |= v;
        return Av1Tables.SkipContexts[Math.Min(a & 0x3F, 4) * 5 + Math.Min(l & 0x3F, 4)];
    }

    internal static int ChromaSkip(ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, bool split)
        => 7 + (split ? 3 : 0) + (above.ContainsAnyExcept((byte)0x40) ? 1 : 0) + (left.ContainsAnyExcept((byte)0x40) ? 1 : 0);

    internal static int DcSign(ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        int s = -above.Length - left.Length;
        foreach (byte v in above) s += v >> 6;
        foreach (byte v in left) s += v >> 6;
        return s == 0 ? 0 : s < 0 ? 1 : 2;
    }

    /// <summary>What a transform block leaves behind for its neighbours.</summary>
    internal static byte Level(int sum, int dc) => (byte)(Math.Min(sum, 63) | (dc == 0 ? 0x40 : dc < 0 ? 0 : 0x80));

    internal static bool IsDirectional(int mode) => mode is >= PredictionMode.Vertical and <= PredictionMode.VerticalLeft;
    internal static bool IsSmooth(int mode) => mode is PredictionMode.Smooth or PredictionMode.SmoothV or PredictionMode.SmoothH;
}
