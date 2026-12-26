using System.Buffers.Binary;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders.Lossy;

internal enum TiffTag
{
    SubfileType = 254, ImageWidth = 256, ImageLength = 257, BitsPerSample = 258, Compression = 259, Photometric = 262, FillOrder = 266,
    DocumentName = 269, ImageDescription = 270, Make = 271, Model = 272, StripOffsets = 273, Orientation = 274, SamplesPerPixel = 277,
    RowsPerStrip = 278, StripByteCounts = 279, XResolution = 282, YResolution = 283, PlanarConfiguration = 284, PageName = 285,
    XPosition = 286, YPosition = 287, T4Options = 292, ResolutionUnit = 296, PageNumber = 297, Software = 305, DateTime = 306,
    Artist = 315, ExifIfd = 34665, GpsIfd = 34853, HostComputer = 316, Predictor = 317, WhitePoint = 318, PrimaryChromaticities = 319, ColorMap = 320, TileWidth = 322,
    TileLength = 323, TileOffsets = 324, TileByteCounts = 325, InkSet = 332, ExtraSamples = 338, SampleFormat = 339,
    MinSampleValue = 340, MaxSampleValue = 341, JpegTables = 347, JpegInterchangeFormat = 513, JpegInterchangeFormatLength = 514, JpegQTables = 519, JpegDcTables = 520, JpegAcTables = 521,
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
    /// <summary>Offset of the next directory, or 0.</summary>
    internal ulong Next { get; private set; }
    /// <summary>Bytes the directory and its out-of-line values take.</summary>
    internal long Size { get; private set; }

    private TiffDirectory(ReadOnlyMemory<byte> file, bool bigEndian)
    {
        _file = file;
        BigEndian = bigEndian;
    }

    internal static bool Matches(ReadOnlySpan<byte> d)
        => d.StartsWith("MM\0*"u8) || d.StartsWith("II*\0"u8) || d.StartsWith("MM\0+\0\b\0\0"u8) || d.StartsWith("II+\0\b\0\0\0"u8);

    /// <summary>Reads the directories one after the other; stops at damage, loops and the end.</summary>
    internal static IEnumerable<TiffDirectory> ReadAll(ReadOnlyMemory<byte> file)
    {
        if (!Matches(file.Span)) throw new MagickException("not a TIFF file, bad magic number");
        if (file.Length < 8) throw CoderSupport.Truncated();
        bool big = file.Span[0] == (byte)'M', large = file.Span[big ? 3 : 2] == 43;
        if (large && file.Length < 16) throw CoderSupport.Truncated();
        ulong offset = large ? U64(file.Span[8..], big) : U32(file.Span[4..], big);
        HashSet<ulong> seen = [];
        while (offset != 0 && seen.Add(offset))
        {
            TiffDirectory d = new(file, big);
            if (!d.Read(offset, large))
            {
                if (seen.Count == 1) throw new MagickException("cannot read TIFF directory");
                yield break;
            }
            yield return d;
            offset = d.Next;
        }
    }

    /// <summary>A directory that a field of this one points to; null when damaged.</summary>
    internal TiffDirectory? ReadAt(ulong offset)
    {
        TiffDirectory d = new(_file, BigEndian);
        return d.Read(offset, _file.Span[BigEndian ? 3 : 2] == 43) ? d : null;
    }

    internal IEnumerable<TiffTag> Tags => _entries.Keys;

    private static int WidthOf(TiffType t) => t switch
    {
        TiffType.Byte or TiffType.Ascii or TiffType.SByte or TiffType.Undefined => 1,
        TiffType.Short or TiffType.SShort => 2,
        TiffType.Long or TiffType.SLong or TiffType.Float or TiffType.Ifd => 4,
        TiffType.Rational or TiffType.SRational or TiffType.Double or TiffType.Long8 or TiffType.SLong8 or TiffType.Ifd8 => 8,
        _ => 0,
    };

    private bool Read(ulong start, bool large)
    {
        ReadOnlySpan<byte> f = _file.Span;
        if (start > (ulong)f.Length) return false;
        int p = (int)start, step = large ? 20 : 12, head = large ? 8 : 2;
        if (f.Length - p < head) return false;
        ulong n = large ? U64(f[p..], BigEndian) : U16(f[p..], BigEndian);
        p += head;
        if (n > 65535 || (f.Length - p) / step < (int)n) return false;
        Size = (long)n * step + head;
        for (int i = 0; i < (int)n; i++, p += step)
        {
            TiffTag tag = (TiffTag)U16(f[p..], BigEndian);
            TiffType type = (TiffType)U16(f[(p + 2)..], BigEndian);
            ulong count = large ? U64(f[(p + 4)..], BigEndian) : U32(f[(p + 4)..], BigEndian);
            int width = WidthOf(type), at = large ? p + 12 : p + 8;
            if (width == 0) { Reject(tag); continue; }
            if (count > (ulong)(f.Length / width)) { Reject(tag); continue; }
            long bytes = (long)count * width;
            if (bytes > (large ? 8 : 4))
            {
                Size += bytes;
                ulong o = large ? U64(f[at..], BigEndian) : U32(f[at..], BigEndian);
                if (o > (ulong)(f.Length - bytes)) { Reject(tag); continue; }
                at = (int)o;
            }
            _entries.TryAdd(tag, new(type, (int)count, at));
        }
        int room = f.Length - p;
        Next = large ? room >= 8 ? U64(f[p..], BigEndian) : 0 : room >= 4 ? U32(f[p..], BigEndian) : 0;
        return true;
    }

    /// <summary>Values outside of the file only matter for the tags that locate and describe the samples.</summary>
    private static void Reject(TiffTag tag)
    {
        if (tag is TiffTag.StripOffsets or TiffTag.StripByteCounts or TiffTag.TileOffsets or TiffTag.TileByteCounts or TiffTag.BitsPerSample
            or TiffTag.SampleFormat or TiffTag.ImageWidth or TiffTag.ImageLength or TiffTag.SamplesPerPixel or TiffTag.Compression or TiffTag.PlanarConfiguration
            or TiffTag.RowsPerStrip or TiffTag.TileWidth or TiffTag.TileLength) throw new MagickException($"cannot read the values of TIFF field {tag}");
    }

    internal void Remove(TiffTag tag) => _entries.Remove(tag);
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
