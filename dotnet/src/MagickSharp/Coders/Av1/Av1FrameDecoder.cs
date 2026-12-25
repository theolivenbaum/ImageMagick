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
        if (f.LoopFilter)
        {
            var d = new Av1Deblock();
            for (int y = 0; y < f.Height4; y += f.Sb4) d.Vertical(f, p, y, f.Sb4);
            for (int y = 0; y < f.Height4; y += f.Sb4) d.Horizontal(f, p, y, f.Sb4);
        }
        bool restore = f.Restoration[0] is not null || f.Restoration[1] is not null || f.Restoration[2] is not null;
        Av1Picture deblocked = p;
        using var edges = restore ? new Av1StripeEdges(f) : null;
        if (restore) for (int y = 0; y < f.Height4; y += f.Sb4) edges!.Save(f, p, y, f.Sb4);
        if (f.Cdef)
        {
            var q = new Av1Picture(h.Width, h.Height, s.BitDepth, s.SubsamplingX, s.SubsamplingY, s.Monochrome);
            for (int y = 0; y < f.Height4; y += f.Sb4) Av1Cdef.Run(f, p, q, y, f.Sb4);
            p.Dispose(); p = q;
        }
        if (h.SuperResolution)
        {
            var q = new Av1Picture(h.UpscaledWidth, h.Height, s.BitDepth, s.SubsamplingX, s.SubsamplingY, s.Monochrome);
            for (int y = 0; y < f.Height4; y += f.Sb4) Av1Superres.Run(f, p, q, y, f.Sb4);
            p.Dispose(); p = q;
        }
        if (restore)
        {
            var q = new Av1Picture(h.UpscaledWidth, h.Height, s.BitDepth, s.SubsamplingX, s.SubsamplingY, s.Monochrome);
            var lr = new Av1Restoration();
            for (int y = 0; y < f.Height4; y += f.Sb4) lr.Run(f, p, q, edges!, y, f.Sb4);
            for (int k = 0; k < p.PlaneCount; k++) if (f.Restoration[k] is null) for (int y = 0; y < p.PlaneHeight(k); y++) p.Row(k, y).CopyTo(q.Row(k, y));
            p.Dispose(); p = q;
        }
        return p;
    }
}
internal static class Av1FilmGrain { internal static void Apply(Av1Picture p, Av1FilmGrainParameters g, Av1SequenceHeader s) { } }
