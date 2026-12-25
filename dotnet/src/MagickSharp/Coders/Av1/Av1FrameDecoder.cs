namespace MagickSharp.Coders.Av1;
internal static class Av1FrameDecoder
{
    internal static Av1Picture Decode(Av1SequenceHeader s, Av1FrameHeader h, byte[] data, ReadOnlySpan<Av1Decoder.TileData> tiles)
    {
        var f = new Av1Frame(s, h);
        var p = new Av1Picture(h.Width, h.Height, s.BitDepth, s.SubsamplingX, s.SubsamplingY, s.Monochrome);
        var r = new Av1Reconstruct();
        var list = new Av1BlockList();
        for (int ty = 0, i = 0; ty < h.TileRows; ty++)
            for (int tx = 0; tx < h.TileColumns; tx++, i++)
            {
                var parser = new Av1TileParser(f, data, tiles[i].Start, tiles[i].Length, tx, ty);
                var tile = new Av1Reconstruct.Tile(parser.ColumnStart, parser.ColumnEnd, parser.RowStart, parser.RowEnd);
                for (int y = parser.RowStart; y < parser.RowEnd; y += f.Sb4)
                {
                    parser.ParseRow(y, list);
                    for (int x = parser.ColumnStart, n = 0; x < parser.ColumnEnd; x += f.Sb4) r.Superblock(f, p, in tile, list, n++);
                }
            }
        return p;
    }
}
internal static class Av1FilmGrain { internal static void Apply(Av1Picture p, Av1FilmGrainParameters g, Av1SequenceHeader s) { } }
