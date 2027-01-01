using System.Buffers.Binary;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders.Lossy;

internal enum TiffTag
{
    SubfileType = 254, OldSubfileType = 255, ImageWidth = 256, ImageLength = 257, BitsPerSample = 258, Compression = 259, Photometric = 262, FillOrder = 266,
    DocumentName = 269, ImageDescription = 270, Make = 271, Model = 272, StripOffsets = 273, Orientation = 274, SamplesPerPixel = 277,
    RowsPerStrip = 278, StripByteCounts = 279, XResolution = 282, YResolution = 283, PlanarConfiguration = 284, PageName = 285,
    XPosition = 286, YPosition = 287, T4Options = 292, ResolutionUnit = 296, PageNumber = 297, Software = 305, DateTime = 306,
    Artist = 315, ExifIfd = 34665, GpsIfd = 34853, HostComputer = 316, Predictor = 317, WhitePoint = 318, PrimaryChromaticities = 319, ColorMap = 320, TileWidth = 322,
    TileLength = 323, TileOffsets = 324, TileByteCounts = 325, InkSet = 332, ExtraSamples = 338, SampleFormat = 339,
    MinSampleValue = 280, MaxSampleValue = 281, TransferFunction = 301, SMinSampleValue = 340, SMaxSampleValue = 341, DataType = 32996, ImageDepth = 32997, TileDepth = 32998, JpegTables = 347, JpegInterchangeFormat = 513, JpegInterchangeFormatLength = 514, JpegQTables = 519, JpegDcTables = 520, JpegAcTables = 521,
     YCbCrCoefficients = 529, YCbCrSubsampling = 530,
    ReferenceBlackWhite = 532, Xmp = 700, ImageId = 32781, Copyright = 33432, Kodak33423 = 33423, Iptc = 33723, Microscope = 34118,
    Photoshop = 34377, IccProfile = 34675, Kodak36867 = 36867, PhotoshopLayers = 37724, LercParameters = 50674,
}

internal enum TiffType { Byte = 1, Ascii, Short, Long, Rational, SByte, Undefined, SShort, SLong, SRational, Float, Double, Ifd, Long8 = 16, SLong8, Ifd8 }

internal enum TiffCompression
{
    None = 1, Rle = 2, Group3 = 3, Group4 = 4, OldJpeg = 6, Lzw = 5, Jpeg = 7, AdobeDeflate = 8, RleWord = 32771, PackBits = 32773, Jbig = 34661,
    Deflate = 32946, Next = 32766, ThunderScan = 32809, PixarLog = 32909, SgiLog = 34676, SgiLog24 = 34677, Lerc = 34887, Lzma = 34925, Zstd = 50000, WebP = 50001,
}

internal enum TiffPhotometric { MinIsWhite, MinIsBlack, Rgb, Palette, Mask, Separated, YCbCr, CieLab = 8, IccLab, ItuLab, LogL = 32844, LogLuv }

/// <summary>One image file directory, classic or BigTIFF, in either byte order.</summary>
internal sealed class TiffDirectory
{
    private readonly record struct Entry(TiffType Type, int Count, int Offset);

    private readonly ReadOnlyMemory<byte> _file;
    private readonly Dictionary<TiffTag, Entry> _entries = [];

    internal bool BigEndian { get; }
    /// <summary>BigTIFF.</summary>
    internal bool Large => _file.Span[BigEndian ? 3 : 2] == 43;
    /// <summary>Offset of the next directory, or 0.</summary>
    internal ulong Next { get; private set; }
    /// <summary>Bytes the directory and its out-of-line values take.</summary>
    internal long Size { get; private set; }

    private readonly Session _session;
    private readonly List<string> _warnings = [];

    private TiffDirectory(ReadOnlyMemory<byte> file, bool bigEndian, Session session)
    {
        _file = file;
        BigEndian = bigEndian;
        _session = session;
    }

    /// <summary>What libtiff makes of the field, once <see cref="TiffLayout"/> has looked at it.</summary>
    internal TiffPhotometric Photometric { get; set; } = TiffPhotometric.Rgb;

    /// <summary>The name of the file, for messages.</summary>
    internal string Name => _session.FileName ?? "";

    /// <summary>TIFFWarnings(): a message of libtiff and the function that it comes from.</summary>
    internal void Warn(string message, string module)
    {
        _warnings.Add($"{message}. `{module}'");
        _session.Warn(_warnings[^1]);
    }

    /// <summary>An error that is not the last one.</summary>
    internal void Error(string message) => _session.Error(message);

    /// <summary>The original reads a directory once more after the EXIF or GPS data that it points to.</summary>
    private void Repeat()
    {
        foreach (string w in _warnings) _session.Warn(w);
    }

    internal static bool Matches(ReadOnlySpan<byte> d)
        => d.StartsWith("MM\0*"u8) || d.StartsWith("II*\0"u8) || d.StartsWith("MM\0+\0\b\0\0"u8) || d.StartsWith("II+\0\b\0\0\0"u8);

    /// <summary>Reads the directories one after the other up to the end; damage is an error, a loop only a warning.</summary>
    internal static IEnumerable<TiffDirectory> ReadAll(ReadOnlyMemory<byte> file, Session session)
    {
        if (!Matches(file.Span)) throw new MagickException("not a TIFF file, bad magic number");
        if (file.Length < 8) throw CoderSupport.Truncated();
        bool big = file.Span[0] == (byte)'M', large = file.Span[big ? 3 : 2] == 43;
        if (large && file.Length < 16) throw CoderSupport.Truncated();
        ulong offset = large ? U64(file.Span[8..], big) : U32(file.Span[4..], big);
        if (offset == 0) throw new MagickException("cannot read TIFF directory");
        List<ulong> seen = [];
        HashSet<ulong> known = [];
        while (offset != 0)
        {
            TiffDirectory d = new(file, big, session);
            if (!known.Add(offset))
            {
                d.WarnLoop(seen, offset);
                yield break;
            }
            seen.Add(offset);
            List<TiffFields.Entry> entries = d.Read(offset, large, canBeEmpty: seen.Count > 1) ?? throw new MagickException($"Failed to read directory at offset {offset}. `TIFFReadDirectory'");
            // Directories without an image, such as C2PA manifests, are skipped.
            if (seen.Count == 1 || d.Has(TiffTag.ImageWidth) || d.Has(TiffTag.ImageLength))
            {
                TiffFields.Check(d, entries);
                yield return d;
            }
            offset = d.Next;
        }
    }

    /// <summary>TIFFNumberOfDirectories(): how many can be reached.</summary>
    internal static int CountAll(ReadOnlyMemory<byte> file, Session session, out bool damaged)
    {
        const string Module = "TIFFAdvanceDirectory";
        ReadOnlySpan<byte> f = file.Span;
        bool big = f[0] == (byte)'M', large = f.Length >= 16 && f[big ? 3 : 2] == 43;
        int head = large ? 8 : 2, step = large ? 20 : 12;
        damaged = false;
        List<ulong> seen = [];
        HashSet<ulong> known = [];
        ulong offset = f.Length < 8 ? 0 : large ? U64(f[8..], big) : U32(f[4..], big);
        while (offset != 0)
        {
            if (!known.Add(offset))
            {
                TiffDirectory d = new(file, big, session);
                d.WarnLoop(seen, offset);
                d.Warn($"the next directory {seen.Count} at offset 0x{offset:x} ({offset}) might be an IFD loop. Treating directory {seen.Count - 1} as last directory", Module);
                break;
            }
            seen.Add(offset);
            if (offset > (ulong)(f.Length - head)) return Fail("Error fetching directory count", ref damaged);
            ulong n = large ? U64(f[(int)offset..], big) : U16(f[(int)offset..], big);
            if (n > 65535) return Fail("Sanity check on directory count failed", ref damaged);
            long next = (long)offset + head + (long)n * step;
            if (next > f.Length - (large ? 8 : 4)) return Fail("Error fetching directory link", ref damaged);
            offset = large ? U64(f[(int)next..], big) : U32(f[(int)next..], big);
        }
        return seen.Count;

        int Fail(string message, ref bool damaged)
        {
            session.Error($"{message}. `{Module}'");
            damaged = true;
            return seen.Count - 1;
        }
    }

    private void WarnLoop(List<ulong> seen, ulong offset)
        => Warn($"TIFF directory {seen.Count - 1} has IFD looping to directory {seen.IndexOf(offset)} at offset 0x{offset:x} ({offset})", "_TIFFCheckDirNumberAndOffset");

    /// <summary>The directory with EXIF or GPS data that a field of this one points to; null when damaged.</summary>
    internal TiffDirectory? ReadAt(ulong offset, bool gps)
    {
        TiffDirectory d = new(_file, BigEndian, _session);
        if (d.Read(offset, Large) is { } entries) TiffFields.CheckCustom(d, entries, gps);
        else
        {
            _session.Error($"Failed to read custom directory at offset {offset}. `TIFFReadCustomDirectory'");
            d = null!;
        }
        Repeat();
        return d;
    }

    internal IEnumerable<TiffTag> Tags => _entries.Keys;

    internal int FileLength => _file.Length;

    internal static int WidthOf(TiffType t) => t switch
    {
        TiffType.Byte or TiffType.Ascii or TiffType.SByte or TiffType.Undefined => 1,
        TiffType.Short or TiffType.SShort => 2,
        TiffType.Long or TiffType.SLong or TiffType.Float or TiffType.Ifd => 4,
        TiffType.Rational or TiffType.SRational or TiffType.Double or TiffType.Long8 or TiffType.SLong8 or TiffType.Ifd8 => 8,
        _ => 0,
    };

    /// <summary>TIFFFetchDirectory(); null when it is not in the file.</summary>
    private List<TiffFields.Entry>? Read(ulong start, bool large, bool canBeEmpty = false)
    {
        const string Module = "TIFFFetchDirectory";
        ReadOnlySpan<byte> f = _file.Span;
        int step = large ? 20 : 12, head = large ? 8 : 2;
        if (start > (ulong)f.Length || f.Length - (int)start < head)
        {
            _session.Error($"Can not read TIFF directory count. `{Module}'");
            return null;
        }
        int p = (int)start;
        ulong n = large ? U64(f[p..], BigEndian) : U16(f[p..], BigEndian);
        p += head;
        if (n > 4096)
        {
            _session.Error($"Sanity check on directory count failed, this is probably not a valid IFD offset. `{Module}'");
            return null;
        }
        if (n == 0 && !canBeEmpty)
        {
            _session.Error($"Sanity check on directory count failed, zero tag directories not supported. `{Module}'");
            return null;
        }
        if ((long)n * step > f.Length)
        {
            Warn($"Requested memory size for TIFF directory of {(long)n * step} is greather than filesize {f.Length}. Memory not allocated, TIFF directory not read", Module);
            return null;
        }
        if ((f.Length - p) / step < (int)n)
        {
            _session.Error($"Can not read TIFF directory. `{Module}'");
            return null;
        }
        // With the header of the file and the place of the next directory.
        Size = (long)n * step + head + (large ? 16 + 8 : 8 + 4);
        List<TiffFields.Entry> entries = new((int)n);
        for (int i = 0; i < (int)n; i++, p += step)
        {
            TiffTag tag = (TiffTag)U16(f[p..], BigEndian);
            TiffType type = (TiffType)U16(f[(p + 2)..], BigEndian);
            ulong count = large ? U64(f[(p + 4)..], BigEndian) : U32(f[(p + 4)..], BigEndian);
            int width = WidthOf(type), at = large ? p + 12 : p + 8;
            TiffFields.Entry e = Locate(tag, type, count, at, large, out long bytes);
            Size += bytes;
            entries.Add(e);
            if (tag is TiffTag.StripOffsets or TiffTag.StripByteCounts or TiffTag.TileOffsets or TiffTag.TileByteCounts)
            {
                // Only as many of these as there are strips or tiles must be in the file.
                if (_strips.TryAdd(tag, (e, at, large))) _entries[tag] = new(type, (int)Math.Min(count, int.MaxValue), e.Offset);
            }
            else if (width != 0 && e.Offset >= 0) _entries.TryAdd(tag, new(type, (int)count, e.Offset));
        }
        int room = f.Length - p;
        Next = large ? room >= 8 ? U64(f[p..], BigEndian) : 0 : room >= 4 ? U32(f[p..], BigEndian) : 0;
        return entries;
    }

    private readonly Dictionary<TiffTag, (TiffFields.Entry Entry, int At, bool Large)> _strips = [];

    /// <summary>Finds the value of a field; <paramref name="outside"/> gets its size when it is not in the directory.</summary>
    private TiffFields.Entry Locate(TiffTag tag, TiffType type, ulong count, int at, bool large, out long outside, ulong stored = 0)
    {
        ReadOnlySpan<byte> f = _file.Span;
        int width = WidthOf(type);
        bool inside = count <= (ulong)(f.Length / Math.Max(width, 1)), tooLarge = count > (ulong)(int.MaxValue / Math.Max(width, 1));
        long bytes = inside ? (long)count * width : 0;
        outside = 0;
        // Where the value is depends on the count in the file, even if fewer are read.
        if (bytes > (large ? 8 : 4) || Math.Min(stored, 10) * (ulong)width > (large ? 8UL : 4UL))
        {
            outside = bytes;
            ulong o = large ? U64(f[at..], BigEndian) : U32(f[at..], BigEndian);
            inside = o <= (ulong)(f.Length - bytes);
            at = (int)o;
        }
        return new(tag, type, count, inside ? at : -1, tooLarge);
    }

    /// <summary>Limits the offsets or byte counts to the number of strips or tiles.</summary>
    internal TiffFields.Entry Strips(TiffTag tag, int chunks)
    {
        (TiffFields.Entry e, int at, bool large) = _strips[tag];
        if (e.Count > (ulong)chunks) e = Locate(tag, e.Type, (ulong)chunks, at, large, out _, e.Count);
        _entries[tag] = new(e.Type, e.Offset < 0 ? 0 : (int)e.Count, Math.Max(e.Offset, 0));
        return e;
    }

    internal void Remove(TiffTag tag) => _entries.Remove(tag);
    internal void Trim(TiffTag tag, int count) { if (_entries.TryGetValue(tag, out Entry e)) _entries[tag] = e with { Count = Math.Min(e.Count, count) }; }
    internal bool Has(TiffTag tag) => _entries.ContainsKey(tag);
    internal int Count(TiffTag tag) => _entries.TryGetValue(tag, out Entry e) ? e.Count : 0;

    /// <summary>Raw value bytes, in file order.</summary>
    internal ReadOnlySpan<byte> Bytes(TiffTag tag)
        => _entries.TryGetValue(tag, out Entry e) ? _file.Span.Slice(e.Offset, e.Count * WidthOf(e.Type)) : default;

    internal ReadOnlyMemory<byte> Memory(TiffTag tag)
        => _entries.TryGetValue(tag, out Entry e) ? _file.Slice(e.Offset, e.Count * WidthOf(e.Type)) : default;

    internal TiffType TypeOf(TiffTag tag) => _entries.TryGetValue(tag, out Entry e) ? e.Type : 0;

    /// <summary>An unsigned integer value; negative and fractional ones do not count.</summary>
    internal ulong? Integer(TiffTag tag, int index = 0)
    {
        if (!_entries.TryGetValue(tag, out Entry e) || (uint)index >= (uint)e.Count) return null;
        ReadOnlySpan<byte> v = _file.Span[(e.Offset + index * WidthOf(e.Type))..];
        long? s = e.Type switch
        {
            TiffType.Byte or TiffType.Undefined => v[0],
            TiffType.SByte => (sbyte)v[0],
            TiffType.Short => U16(v, BigEndian),
            TiffType.SShort => (short)U16(v, BigEndian),
            TiffType.Long or TiffType.Ifd => U32(v, BigEndian),
            TiffType.SLong => (int)U32(v, BigEndian),
            TiffType.Long8 or TiffType.Ifd8 or TiffType.SLong8 => (long)U64(v, BigEndian),
            _ => null,
        };
        return s >= 0 ? (ulong)s : null;
    }

    /// <summary>A small integer value, or the default when missing or out of range.</summary>
    internal int Int(TiffTag tag, int fallback, int index = 0) => Integer(tag, index) is { } v and <= int.MaxValue ? (int)v : fallback;

    internal double Real(TiffTag tag, double fallback, int index = 0) => (float)Precise(tag, fallback, index);

    /// <summary>The value in double precision, which libtiff only gives for GPS data.</summary>
    internal double Precise(TiffTag tag, double fallback, int index)
    {
        if (!_entries.TryGetValue(tag, out Entry e) || (uint)index >= (uint)e.Count) return fallback;
        ReadOnlySpan<byte> v = _file.Span[(e.Offset + index * WidthOf(e.Type))..];
        switch (e.Type)
        {
            case TiffType.Rational or TiffType.SRational:
            {
                uint n = U32(v, BigEndian), d = U32(v[4..], BigEndian);
                return d == 0 ? 0 : e.Type == TiffType.SRational ? (int)n / (double)(int)d : n / (double)d;
            }
            case TiffType.Float: return BitConverter.UInt32BitsToSingle(U32(v, BigEndian));
            case TiffType.Double: return BitConverter.UInt64BitsToDouble(U64(v, BigEndian));
            default: return Integer(tag, index) ?? fallback;
        }
    }

    /// <summary>Text up to the first NUL; null when missing or not text.</summary>
    internal string? Ascii(TiffTag tag)
        => _entries.TryGetValue(tag, out Entry e) && e.Type is TiffType.Ascii or TiffType.Byte or TiffType.Undefined ? ProfileReader.Text(Bytes(tag)) : null;

    internal static ushort U16(ReadOnlySpan<byte> d, bool big) => big ? BinaryPrimitives.ReadUInt16BigEndian(d) : BinaryPrimitives.ReadUInt16LittleEndian(d);
    internal static uint U32(ReadOnlySpan<byte> d, bool big) => big ? BinaryPrimitives.ReadUInt32BigEndian(d) : BinaryPrimitives.ReadUInt32LittleEndian(d);
    internal static ulong U64(ReadOnlySpan<byte> d, bool big) => big ? BinaryPrimitives.ReadUInt64BigEndian(d) : BinaryPrimitives.ReadUInt64LittleEndian(d);
}
