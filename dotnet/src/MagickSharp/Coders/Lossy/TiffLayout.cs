namespace MagickSharp.Coders.Lossy;

/// <summary>How a TIFF directory stores its samples: strips or tiles, planes and coding.</summary>
internal sealed class TiffLayout
{
    /// <summary>libtiff splits single uncompressed strips into pieces of about this size.</summary>
    private const int ChopSize = 8192;
    private const string Module = "TIFFReadDirectory";

    internal readonly TiffDirectory Directory;
    internal readonly int Width, Height, Samples, Format, FillOrder, Predictor, SubsamplingH = 1, SubsamplingV = 1;
    /// <summary>Bits per sample; TIFFReadRGBAImage() asks for 8 where the codec converts.</summary>
    internal int Bits { get; private set; }
    internal readonly TiffCompression Compression;
    internal readonly TiffPhotometric Photometric;
    internal readonly bool Separate, Tiled;
    /// <summary>Size of a strip or tile; strips are as wide as the image.</summary>
    internal readonly int ChunkWidth, ChunkHeight, ChunksAcross, ChunksDown;
    /// <summary>Whether RowsPerStrip is known: decides between ImageMagick's strip and generic readers.</summary>
    internal readonly bool HasRowsPerStrip;
    internal readonly int RowsPerStrip;
    /// <summary>ExtraSamples values; empty when the tag is missing.</summary>
    internal readonly int[] Extra;
    private readonly long[]? _offsets, _counts;

    internal int Planes => Separate ? Samples : 1;
    internal int SamplesPerPlane => Separate ? 1 : Samples;
    internal int ChunksPerPlane => ChunksAcross * ChunksDown;
    internal bool Subsampled => Photometric == TiffPhotometric.YCbCr && !Separate && Samples == 3 && Compression != TiffCompression.Jpeg;

    internal TiffLayout(TiffDirectory d, ReadOnlyMemory<byte> file)
    {
        int fileLength = file.Length;
        Directory = d;
        foreach ((TiffTag tag, bool required, int low, int high) in Rules) Validate(d, tag, required, low, high);
        Width = d.Int(TiffTag.ImageWidth, 0);
        Height = d.Int(TiffTag.ImageLength, 0);
        if (Width <= 0 || Height <= 0) throw new MagickException("improper image header");
        Compression = (TiffCompression)d.Int(TiffTag.Compression, 1);
        bool old = Compression == TiffCompression.OldJpeg;
        Bits = d.Int(TiffTag.BitsPerSample, old ? 8 : 1);
        Photometric = d.Integer(TiffTag.Photometric) is { } p ? (TiffPhotometric)Math.Min(p, 65535) : old ? TiffPhotometric.YCbCr : throw new MagickException("improper image header");
        // libtiff finds that files of this kind that say RGB are wrong.
        bool rgb = old && Photometric == TiffPhotometric.Rgb;
        if (rgb) Photometric = TiffPhotometric.YCbCr;
        Samples = d.Int(TiffTag.SamplesPerPixel, old && Photometric == TiffPhotometric.YCbCr ? 3 : 1);
        Format = d.Int(TiffTag.SampleFormat, 1);
        Separate = d.Int(TiffTag.PlanarConfiguration, 1) == 2 && Samples > 1 && !(old && d.Count(TiffTag.StripOffsets) == 1 && d.Count(TiffTag.StripByteCounts) == 1);
        if (old)
        {
            if (!Separate && Samples > 1 && d.Int(TiffTag.PlanarConfiguration, 1) == 2)
                d.Warn("Planarconfig tag value assumed incorrect, assuming data is contig instead of chunky", Module);
            if (!d.Has(TiffTag.Photometric)) d.Warn("Photometric tag is missing, assuming data is YCbCr", Module);
            else if (rgb) d.Warn("Photometric tag value assumed incorrect, assuming data is YCbCr instead of RGB", Module);
            if (!d.Has(TiffTag.BitsPerSample)) d.Warn("BitsPerSample tag is missing, assuming 8 bits per sample", Module);
            if (!d.Has(TiffTag.SamplesPerPixel) && Photometric == TiffPhotometric.YCbCr)
                d.Warn("SamplesPerPixel tag is missing, applying correct SamplesPerPixel value of 3", Module);
        }
        Tiled = d.Has(TiffTag.TileWidth) || d.Has(TiffTag.TileOffsets);
        HasRowsPerStrip = d.Has(TiffTag.RowsPerStrip);
        RowsPerStrip = d.Int(TiffTag.RowsPerStrip, int.MaxValue);
        if (RowsPerStrip <= 0) throw new MagickException("improper image header");
        if (Tiled)
        {
            ChunkWidth = d.Int(TiffTag.TileWidth, 0);
            ChunkHeight = d.Int(TiffTag.TileLength, 0);
            if (ChunkWidth <= 0 || ChunkHeight <= 0) throw new MagickException("image is not tiled");
        }
        else
        {
            ChunkWidth = Width;
            ChunkHeight = Math.Min(RowsPerStrip, Height);
        }
        ChunksAcross = (int)(((long)Width + ChunkWidth - 1) / ChunkWidth);
        ChunksDown = (int)(((long)Height + ChunkHeight - 1) / ChunkHeight);
        if (Tiled && Math.Max((long)ChunkWidth * ChunkHeight, 1) > 16L * Width * Height + (1 << 24)) throw new MagickException("improper tile size");
        if ((long)ChunksAcross * ChunksDown * Planes > int.MaxValue) throw new MagickException("improper image header");

        TiffTag offsets = d.Has(TiffTag.TileOffsets) ? TiffTag.TileOffsets : TiffTag.StripOffsets;
        TiffTag counts = d.Has(TiffTag.TileByteCounts) ? TiffTag.TileByteCounts : TiffTag.StripByteCounts;
        if (!d.Has(offsets)) throw Missing($"{offsets}");
        int chunks = ChunksPerPlane * Planes;
        CheckStrips(d, offsets, chunks, fileLength);
        CheckStrips(d, counts, chunks, fileLength);

        FillOrder = d.Int(TiffTag.FillOrder, 1);
        Predictor = d.Int(TiffTag.Predictor, 1);
        int colors = Photometric switch
        {
            TiffPhotometric.Palette or TiffPhotometric.MinIsWhite or TiffPhotometric.MinIsBlack => 1,
            TiffPhotometric.YCbCr or TiffPhotometric.Rgb or TiffPhotometric.CieLab or TiffPhotometric.IccLab or TiffPhotometric.ItuLab or TiffPhotometric.LogLuv => 3,
            TiffPhotometric.Separated or TiffPhotometric.Mask => 4,
            _ => 0,
        };
        // Samples nobody explains are extra samples of unknown meaning.
        int extra = Math.Min(d.Count(TiffTag.ExtraSamples), Samples);
        if (colors != 0 && Samples - extra > colors)
        {
            d.Warn("Sum of Photometric type-related color channels and ExtraSamples doesn't match SamplesPerPixel. Defining non-color channels as ExtraSamples.", Module);
            extra = Samples - colors;
        }
        if (Photometric == TiffPhotometric.Palette && !d.Has(TiffTag.ColorMap))
        {
            if (Bits < 8) throw Missing("Colormap");
            Photometric = Samples == 3 ? TiffPhotometric.Rgb : TiffPhotometric.MinIsBlack;
        }
        d.Photometric = Photometric;
        Extra = new int[extra];
        for (int i = 0; i < Extra.Length; i++) Extra[i] = d.Int(TiffTag.ExtraSamples, 0, i) is 999 ? 2 : d.Int(TiffTag.ExtraSamples, 0, i); // 999: Corel Draw's unassociated alpha
        if (Bits is < 1 or > 32 && !(Bits == 64 && Format == 3)) throw new MagickException("unsupported bits per pixel");
        if (Samples is < 1 or > 64) throw new MagickException("maximum channels exceeded");
        if (Photometric == TiffPhotometric.YCbCr)
        {
            SubsamplingH = d.Int(TiffTag.YCbCrSubsampling, 2, 0);
            SubsamplingV = d.Int(TiffTag.YCbCrSubsampling, 2, 1);
            if (Compression == TiffCompression.OldJpeg && TiffOldJpeg.FindSampling(d, file.Span) is var found)
            {
                const string Correct = "OJPEGSubsamplingCorrect";
                if (found is { } inside && inside != (SubsamplingH, SubsamplingV))
                {
                    d.Warn((d.Has(TiffTag.YCbCrSubsampling)
                        ? $"Subsampling inside JPEG data [{inside.H},{inside.V}] does not match subsampling tag values [{SubsamplingH},{SubsamplingV}]"
                        : $"Subsampling tag is not set, yet subsampling inside JPEG data [{inside.H},{inside.V}] does not match default values [2,2]")
                        + "; assuming subsampling inside JPEG data is correct", Correct);
                    (SubsamplingH, SubsamplingV) = inside;
                }
                if (SubsamplingH < SubsamplingV) d.Warn($"Subsampling values [{SubsamplingH},{SubsamplingV}] are not allowed in TIFF", Correct);
            }
            if (Compression == TiffCompression.Jpeg && !Separate && Samples == 3 && !d.Has(TiffTag.YCbCrSubsampling) && JpegSampling(file) is { } own)
                (SubsamplingH, SubsamplingV) = own;
            if (SubsamplingH is not (1 or 2 or 4) || SubsamplingV is not (1 or 2 or 4)) throw new MagickException("invalid YCbCr subsampling");
        }

        int stored = Math.Min(d.Count(offsets), ChunksPerPlane * Planes);
        bool wrong = Compression == TiffCompression.None && !Separate && ChunksPerPlane > 2 && d.Has(counts)
            && Position(counts, 0) is > 0 and var size0 && Position(counts, 1) is > 0 and var size1 && size0 != size1;
        if (d.Has(counts) && !wrong && !CountsLookBad(offsets, counts, fileLength)) { if (!CanChop(out _)) return; }
        // Estimated byte counts, or a single strip to split.
        _offsets = new long[ChunksPerPlane * Planes];
        _counts = new long[_offsets.Length];
        if (Compression != TiffCompression.OldJpeg)
        {
            if (!d.Has(counts))
            {
                if (!Separate && ChunksPerPlane > 1 || Separate && ChunksPerPlane != 1) throw Missing("StripByteCounts");
                d.Warn("TIFF directory is missing required \"StripByteCounts\" field, calculating from imagelength", Module);
            }
            else if (CountsLookBad(offsets, counts, fileLength)) d.Warn("Bogus \"StripByteCounts\" field, ignoring and calculating from imagelength", Module);
            else if (wrong) d.Warn("Wrong \"StripByteCounts\" field, ignoring and calculating from imagelength", Module);
        }
        bool estimate = !d.Has(counts) || wrong || CountsLookBad(offsets, counts, fileLength);
        for (int i = 0; i < stored; i++)
        {
            _offsets[i] = Position(offsets, i);
            _counts[i] = !estimate ? Position(counts, i) : Compression == TiffCompression.None
                ? Tiled ? ChunkBytes(ChunkHeight) : ChunkBytes(Height / ChunksDown)
                : (fileLength < d.Size ? fileLength : fileLength - d.Size) / (Separate ? Samples : 1);
        }
        if (estimate && Compression != TiffCompression.None && stored > 0)
            _counts[stored - 1] = Math.Clamp(fileLength - _offsets[stored - 1], 0, _counts[stored - 1]);
        if (!CanChop(out int rows)) return;
        long start = _offsets[0], remaining = _counts[0], step = ChunkBytes(rows);
        RowsPerStrip = ChunkHeight = rows;
        HasRowsPerStrip = true;
        ChunksDown = (Height + rows - 1) / rows;
        _offsets = new long[ChunksDown];
        _counts = new long[ChunksDown];
        for (int i = 0; i < ChunksDown; i++)
        {
            long n = Math.Min(step, remaining);
            _offsets[i] = n > 0 ? start : 0;
            _counts[i] = n;
            start += n;
            remaining -= n;
        }
    }

    /// <summary>JPEGFixupTagsSubsampling(): what the first strip says when there is no tag.</summary>
    private (int, int)? JpegSampling(ReadOnlyMemory<byte> file)
    {
        long offset = Position(Directory.Has(TiffTag.TileOffsets) ? TiffTag.TileOffsets : TiffTag.StripOffsets, 0);
        ReadOnlySpan<byte> s = offset < file.Length ? file.Span[(int)offset..] : default;
        const string Module = "JPEGFixupTagsSubsamplingSec";
        for (int p = 0; p + 1 < s.Length;)
        {
            if (s[p] != 0xFF) { p++; continue; }
            byte marker = s[p + 1];
            if (marker is 0xFF) { p++; continue; }
            p += 2;
            if (marker is 0xD8) continue;
            if (p + 2 > s.Length || marker is not (0xFE or >= 0xE0 and <= 0xEF or 0xDB or 0xC4 or 0xDD or 0xC0 or 0xC1 or 0xC2 or 0xC9 or 0xCA)) return null;
            int length = s[p] << 8 | s[p + 1];
            if (marker is not (0xC0 or 0xC1 or 0xC2 or 0xC9 or 0xCA)) { p += Math.Max(length, 2); continue; }
            if (length != 8 + 3 * Samples || p + length > s.Length) return null;
            int first = s[p + 9], h = first >> 4, v = first & 15;
            for (int i = 1; i < Samples; i++) if (s[p + 9 + 3 * i] != 0x11) { Directory.Warn("Subsampling values other than those of the first component are not allowed in TIFF", Module); return null; }
            if (h is not (1 or 2 or 4) || v is not (1 or 2 or 4)) { Directory.Warn($"Subsampling values [{h},{v}] are not allowed in TIFF", Module); return null; }
            if ((h, v) != (2, 2))
                Directory.Warn($"Auto-corrected former TIFF subsampling values [2,2] to match subsampling values inside JPEG compressed data [{h},{v}]", Module);
            return (h, v);
        }
        return null;
    }

    /// <summary>TIFFFetchStripThing(): missing entries count as zero, unless there would be too many.</summary>
    private static void CheckStrips(TiffDirectory d, TiffTag tag, int chunks, int fileLength)
    {
        const string Module = "TIFFFetchStripThing";
        if (!d.Has(tag)) return;
        bool missing = d.Count(tag) < chunks;
        if (d.Count(tag) != 0) TiffFields.CheckStrips(d, tag, chunks);
        if (!missing) return;
        string text = $"Incorrect count for \"{tag}\"";
        if (chunks > 1_000_000) throw new MagickException($"{text}. `{Module}'");
        d.Warn(text + "; tag ignored", Module);
        if (8L * chunks <= fileLength) return;
        text = $"Requested memory size for StripArray of {8L * chunks} is greather than filesize {fileLength}. Memory not allocated";
        d.Warn(text, Module);
        throw new MagickException($"{text}. `{Module}'");
    }

    internal static MagickException Missing(string field) => new($"TIFF directory is missing required \"{field}\" field. `MissingRequired'");

    /// <summary>
    /// The scalar tags whose values libtiff checks. A required one with the wrong type or count is an error; others are
    /// ignored then. A value out of range is always an error.
    /// </summary>
    private static readonly (TiffTag Tag, bool Required, int Low, int High)[] Rules =
    [
        (TiffTag.ImageWidth, true, 0, int.MaxValue), (TiffTag.ImageLength, true, 0, int.MaxValue), (TiffTag.SamplesPerPixel, true, 1, 65535),
        (TiffTag.Compression, true, 0, 65535), (TiffTag.PlanarConfiguration, true, 1, 2), (TiffTag.RowsPerStrip, true, 1, -1),
        (TiffTag.TileWidth, true, 0, int.MaxValue), (TiffTag.TileLength, true, 0, int.MaxValue), (TiffTag.FillOrder, false, 1, 2),
        (TiffTag.Orientation, false, 1, 8), (TiffTag.ResolutionUnit, false, 1, 3), (TiffTag.Photometric, false, 0, 65535),
    ];

    private static void Validate(TiffDirectory d, TiffTag tag, bool required, int low, int high)
    {
        if (!d.Has(tag)) return;
        if (d.Count(tag) != 1 || d.Integer(tag) is not { } v)
        {
            if (required) throw new MagickException($"incorrect value for \"{tag}\"");
            d.Remove(tag);
        }
        else if (v < (ulong)low || high >= 0 && v > (ulong)high) throw new MagickException($"bad value {v} for \"{tag}\" tag");
    }

    private long Position(TiffTag tag, int i) => i >= Directory.Count(tag) ? 0 : Directory.Integer(tag, i) is { } v and <= long.MaxValue / 2 ? (long)v : long.MaxValue / 2;

    private bool CountsLookBad(TiffTag offsets, TiffTag counts, int fileLength)
    {
        if (Tiled || ChunksPerPlane * Planes != 1) return false;
        long offset = Position(offsets, 0), count = Position(counts, 0);
        if (count == 0 && offset != 0) return true;
        if (Compression != TiffCompression.None) return false;
        return offset <= fileLength && count > fileLength - offset || count < ChunkBytes(Height);
    }

    private bool CanChop(out int rows)
    {
        rows = 0;
        if (Tiled || Separate || ChunksDown != 1 || Compression != TiffCompression.None) return false;
        int block = Subsampled ? SubsamplingV : 1;
        long bytes = ChunkBytes(block);
        rows = bytes > ChopSize ? block : (int)(ChopSize / Math.Max(bytes, 1)) * block;
        return rows > 0 && rows < RowsPerStrip;
    }

    internal bool Logarithmic => Compression is TiffCompression.SgiLog or TiffCompression.SgiLog24;

    /// <summary>Makes the codec deliver bytes of gray or RGB instead of logarithms.</summary>
    internal void ConvertLogarithms() => Bits = 8;

    /// <summary>Bytes in one decoded row of a strip or tile (of one block row, per image row, when subsampled).</summary>
    internal long RowBytes => ((long)ChunkWidth * SamplesPerPlane * Bits + 7) / 8;

    /// <summary>Bytes in one decoded strip or tile of the given number of rows.</summary>
    internal long ChunkBytes(int rows)
    {
        if (!Subsampled) return RowBytes * rows;
        long across = ((long)ChunkWidth + SubsamplingH - 1) / SubsamplingH, down = ((long)rows + SubsamplingV - 1) / SubsamplingV;
        return (across * (SubsamplingH * SubsamplingV + 2) * Bits + 7) / 8 * down;
    }

    /// <summary>Rows stored in the chunks of a chunk row: strips end with the image, tiles do not.</summary>
    internal int StoredRows(int chunkRow) => Tiled ? ChunkHeight : Math.Min(ChunkHeight, Height - chunkRow * ChunkHeight);

    /// <summary>Offset and length of a strip or tile as the file has them.</summary>
    internal (long Offset, long Count) Location(int index) => _offsets is not null ? (_offsets[index], _counts![index])
        : (Position(Tiled && Directory.Has(TiffTag.TileOffsets) ? TiffTag.TileOffsets : TiffTag.StripOffsets, index),
            Position(Tiled && Directory.Has(TiffTag.TileByteCounts) ? TiffTag.TileByteCounts : TiffTag.StripByteCounts, index));

    /// <summary>The encoded bytes of a strip or tile; empty for a tile past the end of the file.</summary>
    internal ReadOnlyMemory<byte> Encoded(ReadOnlyMemory<byte> file, int index)
    {
        (long offset, long count) = Location(index);
        if (count <= 0) throw new MagickException(Tiled ? $"{count}: Invalid tile byte count, tile {index}. `TIFFFillTile'" : $"Invalid strip byte count {count}, strip {index}. `TIFFFillStrip'");
        if (count > 1 << 20)
        {
            long size = ChunkBytes(ChunkHeight);
            if (size != 0 && (count - 4096) / 10 > size)
            {
                string chunk = Tiled ? "tile" : "strip", text = $"Too large {chunk} byte count {count}, {chunk} {index}. Limiting to {size = size * 10 + 4096}. `{(Tiled ? "TIFFFillTile" : "TIFFFillStrip")}'";
                if (Tiled || offset <= file.Length - size) throw new MagickException(text);
                Directory.Error(text);
                throw new MagickException(NotThere(size));
            }
        }
        if (offset <= file.Length - count) return file.Slice((int)offset, (int)count);
        // libtiff does not call this an error for tiles.
        return Tiled ? default : throw new MagickException(NotThere(count));

        string NotThere(long size) => $"Read error on strip {index}; got {(ulong)(file.Length - offset)} bytes, expected {size}. `TIFFFillStrip'";
    }
}
