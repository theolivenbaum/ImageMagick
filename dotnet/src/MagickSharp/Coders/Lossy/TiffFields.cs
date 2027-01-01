using System.Collections.Frozen;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// What TIFFReadDirectory() says about the fields of a directory: it ignores some with a warning and refuses the file for
/// others. The names and types are those of libtiff 4.5.1, and ImageMagick's own extensions.
/// </summary>
internal static class TiffFields
{
    /// <summary>
    /// Tag, name, type (A text, B byte, S short, L long, Q long8, I directory, F float, D double) with the count unless it
    /// is one ("*" any, "?" not read from files), and the compression whose codec defines the tag.
    /// </summary>
    private const string Table =
        "254:SubfileType:L;255:OldSubfileType:S;256:ImageWidth:L;257:ImageLength:L;258:BitsPerSample:S;259:Compression:S;" +
        "262:PhotometricInterpretation:S;263:Threshholding:S;264:CellWidth:S;265:CellLength:S;266:FillOrder:S;" +
        "269:DocumentName:A;270:ImageDescription:A;271:Make:A;272:Model:A;273:StripOffsets:Q?;274:Orientation:S;" +
        "277:SamplesPerPixel:S;278:RowsPerStrip:L;279:StripByteCounts:Q?;280:MinSampleValue:S?;281:MaxSampleValue:S?;" +
        "282:XResolution:F;283:YResolution:F;284:PlanarConfiguration:S;285:PageName:A;286:XPosition:F;287:YPosition:F;" +
        "288:FreeOffsets:Q?;289:FreeByteCounts:Q?;290:GrayResponseUnit:S;291:GrayResponseCurve:S?;292:Group3Options:L:3;293:Group4Options:L:4;" +
        "296:ResolutionUnit:S;297:PageNumber:S2;300:ColorResponseUnit:S;301:TransferFunction:S?;305:Software:A;306:DateTime:A;" +
        "315:Artist:A;316:HostComputer:A;317:Predictor:S:5;318:WhitePoint:F2;319:PrimaryChromaticities:F6;320:ColorMap:S?;" +
        "321:HalftoneHints:S2;322:TileWidth:L;323:TileLength:L;324:TileOffsets:Q?;325:TileByteCounts:Q?;326:BadFaxLines:L:2;" +
        "327:CleanFaxData:S:2;328:ConsecutiveBadFaxLines:L:2;330:SubIFD:I*;332:InkSet:S;333:InkNames:A*;334:NumberOfInks:S;" +
        "336:DotRange:S2;337:TargetPrinter:A;338:ExtraSamples:S*;339:SampleFormat:S?;340:SMinSampleValue:D?;" +
        "341:SMaxSampleValue:D?;343:ClipPath:B*;344:XClipPathUnits:L;345:YClipPathUnits:L;346:Indexed:S;347:JPEGTables:B*:7;" +
        "400:GlobalParametersIFD:I;401:ProfileType:L;402:FaxProfile:B;403:CodingMethods:L;404:VersionYear:B4;405:ModeNumber:B;" +
        "433:Decode:F*;434:ImageBaseColor:S*;435:T82Options:L;512:JpegProc:S:6;513:JpegInterchangeFormat:Q:6;" +
        "514:JpegInterchangeFormatLength:Q:6;515:JpegRestartInterval:S:6;519:JpegQTables:Q*:6;520:JpegDcTables:Q*:6;" +
        "521:JpegAcTables:Q*:6;529:YCbCrCoefficients:F3;530:YCbCrSubsampling:S2;531:YCbCrPositioning:S;" +
        "532:ReferenceBlackWhite:F6;559:StripRowCounts:L*;700:XMLPacket:B*;32995:Matteing:S;32996:DataType:S?;" +
        "32997:ImageDepth:L;32998:TileDepth:L;33300:ImageFullWidth:L;33301:ImageFullLength:L;33302:TextureFormat:A;" +
        "33303:TextureWrapModes:A;33304:FieldOfViewCotangent:F;33305:MatrixWorldToScreen:F16;33306:MatrixWorldToCamera:F16;" +
        "33432:Copyright:A;33723:RichTIFFIPTC:B*;34118:Microscope:B*;34377:Photoshop:B*;34665:EXIFIFDOffset:I;" +
        "34675:ICC Profile:B*;34732:ImageLayer:L2;34853:GPSIFDOffset:I;34908:FaxRecvParams:L;34909:FaxSubAddress:A;" +
        "34910:FaxRecvTime:L;34911:FaxDcs:A;37439:StoNits:D;37724:PhotoshopLayerData:B*;40965:InteroperabilityIFDOffset:I;" +
        "50674:LercParameters:L*:34887;50706:DNGVersion:B4;50707:DNGBackwardVersion:B4;50708:UniqueCameraModel:A;" +
        "50709:LocalizedCameraModel:B*;50710:CFAPlaneColor:B*;50711:CFALayout:S;50712:LinearizationTable:S*;" +
        "50713:BlackLevelRepeatDim:S2;50714:BlackLevel:F*;50715:BlackLevelDeltaH:F*;50716:BlackLevelDeltaV:F*;" +
        "50717:WhiteLevel:L*;50718:DefaultScale:F2;50719:DefaultCropOrigin:F2;50720:DefaultCropSize:F2;50721:ColorMatrix1:F*;" +
        "50722:ColorMatrix2:F*;50723:CameraCalibration1:F*;50724:CameraCalibration2:F*;50725:ReductionMatrix1:F*;" +
        "50726:ReductionMatrix2:F*;50727:AnalogBalance:F*;50728:AsShotNeutral:F*;50729:AsShotWhiteXY:F2;" +
        "50730:BaselineExposure:F;50731:BaselineNoise:F;50732:BaselineSharpness:F;50733:BayerGreenSplit:L;" +
        "50734:LinearResponseLimit:F;50735:CameraSerialNumber:A;50736:LensInfo:F4;50737:ChromaBlurRadius:F;" +
        "50738:AntiAliasStrength:F;50739:ShadowScale:F;50740:DNGPrivateData:B*;50741:MakerNoteSafety:S;" +
        "50778:CalibrationIlluminant1:S;50779:CalibrationIlluminant2:S;50780:BestQualityScale:F;50781:RawDataUniqueID:B16;" +
        "50827:OriginalRawFileName:B*;50828:OriginalRawFileData:B*;50829:ActiveArea:L4;50830:MaskedAreas:L*;" +
        "50831:AsShotICCProfile:B*;50832:AsShotPreProfileMatrix:F*;50833:CurrentICCProfile:B*;50834:CurrentPreProfileMatrix:F*;";

    private readonly record struct Field(string Name, char Type, int Count, TiffCompression Codec);

    private const int Any = -1, Unreadable = -2;

    private static readonly FrozenDictionary<int, Field> s_fields = Table.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(static e => e.Split(':'))
        .ToFrozenDictionary(static e => int.Parse(e[0]), static e => new Field(e[1], e[2][0],
            e[2].Length == 1 ? 1 : e[2][1] == '*' ? Any : e[2][1] == '?' ? Unreadable : int.Parse(e[2].AsSpan(1)), e.Length > 3 ? (TiffCompression)int.Parse(e[3]) : 0));


    /// <summary>A field of a directory as it stands in the file; the offset is negative for values outside of it.</summary>
    internal readonly record struct Entry(TiffTag Tag, TiffType Type, ulong Count, int Offset, bool TooLarge);

    private enum Problem { None, Count, Type, Io, Range, Differs, Size, Memory }

    /// <summary>Warns like TIFFReadDirectory(), takes the fields that it ignores out of the directory, and throws where it gives up.</summary>
    internal static void Check(TiffDirectory d, List<Entry> entries)
    {
        const string Module = "TIFFReadDirectory";
        CheckOrder(d, entries);
        HashSet<TiffTag> done = [];
        int samples = 1, bits = 0;
        TiffCompression compression = TiffCompression.None;
        foreach (Entry e in entries)
            if (e.Tag == TiffTag.SamplesPerPixel && done.Add(e.Tag)) { Fetch(d, e, s_fields[(int)e.Tag], false, samples); samples = d.Int(e.Tag, 1); }
        foreach (Entry e in entries)
            if (e.Tag == TiffTag.Compression && done.Add(e.Tag)) { PerSample(d, e, "Compression", samples, Module); compression = (TiffCompression)d.Int(e.Tag, 1); }

        HashSet<TiffTag> seen = [];
        foreach (Entry e in entries)
        {
            if (done.Contains(e.Tag) || !seen.Add(e.Tag)) continue;
            if (!Knows(e.Tag, compression, out Field field)) d.Warn($"Unknown field with tag {(int)e.Tag} (0x{(int)e.Tag:x}) encountered", Module);
            if (e.Tag is not (TiffTag.ImageWidth or TiffTag.ImageLength or TiffTag.ImageDepth or TiffTag.TileWidth or TiffTag.TileLength or TiffTag.TileDepth
                or TiffTag.PlanarConfiguration or TiffTag.RowsPerStrip or TiffTag.ExtraSamples)) continue;
            done.Add(e.Tag);
            Fetch(d, e, field, false, samples);
        }
        if (!d.Has(TiffTag.ImageWidth) && !d.Has(TiffTag.ImageLength)) throw TiffLayout.Missing("ImageLength");
        foreach (Entry e in entries)
        {
            if (!done.Add(e.Tag)) continue;
            bool known = Knows(e.Tag, compression, out Field field);
            switch (e.Tag)
            {
                case TiffTag.BitsPerSample:
                    PerSample(d, e, field.Name, samples, Module);
                    bits = d.Int(e.Tag, 1);
                    break;
                case TiffTag.MinSampleValue or TiffTag.MaxSampleValue or TiffTag.DataType or TiffTag.SampleFormat:
                    PerSample(d, e, field.Name, samples, Module);
                    if (e.Tag == TiffTag.SampleFormat && d.Int(e.Tag, 1) is < 1 or > 6) throw BadValue(d, $"{d.Int(e.Tag, 1)}", field.Name);
                    break;
                case TiffTag.SMinSampleValue or TiffTag.SMaxSampleValue:
                    if ((e.Count != (ulong)samples ? Problem.Count : IsNumber(e.Type) ? Located(d, e) : Problem.Type) is not 0 and var wrong) Report(d, e, wrong, field.Name, false, Module);
                    break;
                case TiffTag.StripOffsets or TiffTag.StripByteCounts or TiffTag.TileOffsets or TiffTag.TileByteCounts:
                    if (e.Type is not (TiffType.Short or TiffType.Long or TiffType.Long8)) d.Warn($"Invalid data type for tag {e.Tag}", Module);
                    break;
                case TiffTag.ColorMap or TiffTag.TransferFunction:
                    if (bits == 0) { Ignore(d, e.Tag, $"Ignoring {field.Name} since BitsPerSample tag not found", Module); break; }
                    if (bits > 24) { Ignore(d, e.Tag, $"Ignoring {field.Name} because BitsPerSample={bits}>24", Module); break; }
                    ulong curve = 1UL << bits, needed = e.Tag == TiffTag.TransferFunction && e.Count == curve ? curve : 3 * curve;
                    if ((e.Count != needed ? Problem.Count : IsInteger(e.Type) ? Located(d, e) : Problem.Type) is not 0 and var problem) Report(d, e, problem, field.Name, true, Module);
                    break;
                case TiffTag.OldSubfileType: break;
                default:
                    if (known) Fetch(d, e, field, true, samples);
                    else FetchUnknown(d, e);
                    break;
            }
        }
    }

    /// <summary>The same for TIFFReadCustomDirectory(), which reads EXIF and GPS data and insists on the types.</summary>
    internal static void CheckCustom(TiffDirectory d, List<Entry> entries, bool gps)
    {
        const string Module = "TIFFReadCustomDirectory";
        CheckOrder(d, entries);
        foreach (Entry e in entries)
        {
            (int Tag, TiffType Type, int Count, string Name) field = Array.Find(gps ? TiffSubdirectory.Gps : TiffSubdirectory.Exif, f => f.Tag == (int)e.Tag);
            if (field.Name is null)
            {
                d.Warn($"Unknown field with tag {(int)e.Tag} (0x{(int)e.Tag:x}) encountered", Module);
                FetchUnknown(d, e);
                continue;
            }
            string name = field.Name;
            if (field.Type != e.Type) { Ignore(d, e.Tag, $"Wrong data type {(int)e.Type} for \"{name}\"; tag ignored", Module); continue; }
            if (field.Count >= 0 && e.Count < (ulong)field.Count)
            {
                Ignore(d, e.Tag, $"incorrect count for field \"{name}\" ({e.Count}, expecting {field.Count}); tag ignored", Module);
                continue;
            }
            Entry trimmed = e;
            if (field.Count >= 0 && e.Count > (ulong)field.Count)
            {
                d.Warn($"incorrect count for field \"{name}\" ({e.Count}, expecting {field.Count}); tag trimmed", Module);
                trimmed = e with { Count = (ulong)field.Count };
                d.Trim(e.Tag, field.Count);
            }
            char type = e.Type switch
            {
                TiffType.Ascii => 'A', TiffType.Short => 'S', TiffType.Long => 'L', TiffType.Byte or TiffType.Undefined => 'B', _ => 'F',
            };
            Fetch(d, trimmed, new(name, type, field.Count, 0), true, 1);
        }
    }

    /// <summary>TIFFFetchStripThing(): no more entries are read than there are strips or tiles.</summary>
    internal static void CheckStrips(TiffDirectory d, TiffTag tag, int chunks)
    {
        Entry e = d.Strips(tag, chunks);
        if ((IsInteger(e.Type) ? Located(d, e) : Problem.Type) is not 0 and var bad) Report(d, e, bad, $"{tag}", false, "TIFFFetchStripThing");
    }

    private static void CheckOrder(TiffDirectory d, List<Entry> entries)
    {
        int next = 0;
        foreach (Entry e in entries)
        {
            if ((int)e.Tag < next) { d.Warn("Invalid TIFF directory; tags are not sorted in ascending order", "TIFFReadDirectoryCheckOrder"); return; }
            next = (int)e.Tag + 1;
        }
    }

    private static bool Knows(TiffTag tag, TiffCompression compression, out Field field)
        => s_fields.TryGetValue((int)tag, out field) && (int)field.Codec switch
        {
            0 => true,
            2 => compression is TiffCompression.Rle or TiffCompression.RleWord or TiffCompression.Group3 or TiffCompression.Group4,
            5 => compression is TiffCompression.Lzw or TiffCompression.AdobeDeflate or TiffCompression.Deflate or TiffCompression.PixarLog or TiffCompression.Lzma or TiffCompression.Zstd,
            3 => compression is TiffCompression.Rle or TiffCompression.RleWord or TiffCompression.Group3,
            _ => compression == field.Codec,
        };

    private static bool IsInteger(TiffType type) => type is TiffType.Byte or TiffType.SByte or TiffType.Short or TiffType.SShort or TiffType.Long or TiffType.SLong
        or TiffType.Long8 or TiffType.SLong8;

    private static bool IsNumber(TiffType type) => IsInteger(type) || type is TiffType.Rational or TiffType.SRational or TiffType.Float or TiffType.Double;

    private static Problem Located(TiffDirectory d, in Entry e)
        => e.TooLarge ? Problem.Size : e.Count * (ulong)TiffDirectory.WidthOf(e.Type) > (ulong)d.FileLength ? Problem.Memory : e.Offset < 0 ? Problem.Io : Problem.None;

    /// <summary>TIFFFetchNormalTag().</summary>
    private static void Fetch(TiffDirectory d, in Entry e, in Field field, bool recover, int samples)
    {
        const string Module = "TIFFFetchNormalTag";
        string name = field.Name;
        if (field.Type == 'A' && field.Count == 1)
        {
            if ((IsInteger(e.Type) || e.Type is TiffType.Ascii or TiffType.Undefined ? Located(d, e) : Problem.Type) is not 0 and var bad) Report(d, e, bad, name, recover, Module);
            else if (e.Count > 0 && e.Type is TiffType.Ascii or TiffType.Byte or TiffType.Undefined or TiffType.SByte) CheckText(d, e.Tag, name);
            return;
        }
        if (field.Count == Unreadable)
        {
            d.Remove(e.Tag);
            return;
        }
        if (field.Count > 1 && e.Count != (ulong)field.Count)
        {
            Ignore(d, e.Tag, $"incorrect count for field \"{name}\", expected {field.Count}, got {e.Count}", Module);
            return;
        }
        bool fits = field.Type switch
        {
            'F' or 'D' => IsNumber(e.Type),
            'B' => IsInteger(e.Type) || e.Type == TiffType.Undefined || field.Count != 1 && e.Type == TiffType.Ascii,
            'A' => IsInteger(e.Type) || e.Type is TiffType.Undefined or TiffType.Ascii,
            'I' => e.Type is TiffType.Long or TiffType.Ifd or TiffType.Long8 or TiffType.Ifd8,
            _ => IsInteger(e.Type),
        };
        Problem problem = field.Count == 1 && e.Count != 1 ? Problem.Count : !fits ? Problem.Type : Located(d, e);
        if (problem == Problem.None && field.Type is 'S' or 'L' or 'Q' or 'B')
        {
            ulong high = field.Type switch { 'B' => byte.MaxValue, 'S' => ushort.MaxValue, 'L' => uint.MaxValue, _ => ulong.MaxValue };
            int checks = (int)Math.Min(e.Count, field.Type == 'B' && e.Type is TiffType.Byte or TiffType.Undefined or TiffType.Ascii ? 0UL : int.MaxValue);
            for (int i = 0; i < checks; i++) if (d.Integer(e.Tag, i) is not { } v || v > high) { problem = Problem.Range; break; }
        }
        if (problem != Problem.None) { Report(d, e, problem, name, recover, Module); return; }

        // _TIFFVSetField() checks some of the values, and always calls that an error.
        switch (e.Tag)
        {
            case TiffTag.ExtraSamples:
                bool valid = e.Count <= (ulong)samples;
                for (int i = 0; valid && i < (int)e.Count; i++) valid = d.Integer(e.Tag, i) is <= 2 or 999;
                if (!valid) throw BadValue(d, $"{e.Count}", name);
                break;
            case TiffTag.FillOrder or TiffTag.PlanarConfiguration when d.Integer(e.Tag) is < 1 or > 2:
            case TiffTag.Orientation when d.Integer(e.Tag) is < 1 or > 8:
            case TiffTag.ResolutionUnit when d.Integer(e.Tag) is < 1 or > 3:
            case TiffTag.SamplesPerPixel or TiffTag.RowsPerStrip or TiffTag.ImageDepth or TiffTag.TileDepth when d.Integer(e.Tag) == 0:
                throw BadValue(d, $"{d.Integer(e.Tag)}", name);
            case TiffTag.XResolution or TiffTag.YResolution when !(d.Real(e.Tag, 0) >= 0):
                throw BadValue(d, d.Real(e.Tag, 0).ToString("F6", System.Globalization.CultureInfo.InvariantCulture), name);
            case TiffTag.TileWidth or TiffTag.TileLength when d.Integer(e.Tag) % 16 != 0:
                d.Warn($"Nonstandard tile {(e.Tag == TiffTag.TileWidth ? "width" : "length")} {d.Integer(e.Tag)}, convert file", d.Name);
                break;
        }
    }

    private static void FetchUnknown(TiffDirectory d, in Entry e)
    {
        string name = $"Tag {(int)e.Tag}";
        if (!Enum.IsDefined(e.Type))
            throw new MagickException($"Defined set_field_type of custom tag {(int)e.Tag} ({name}) is TIFF_SETGET_UNDEFINED and thus tag is not read from file. `TIFFFetchNormalTag'");
        if (Located(d, e) is not 0 and var bad) Report(d, e, bad, name, true, "TIFFFetchNormalTag");
        else if (e.Type == TiffType.Ascii && e.Count > 0) CheckText(d, e.Tag, name);
        else if (e.Type is TiffType.Long8 or TiffType.SLong8 && !d.Large)
        {
            ReadOnlySpan<byte> values = d.Bytes(e.Tag);
            for (int i = 0; i + 8 <= values.Length; i += 8)
            {
                ulong v = TiffDirectory.U64(values[i..], d.BigEndian);
                if (e.Type == TiffType.Long8 ? v > uint.MaxValue : (long)v is < int.MinValue or > int.MaxValue)
                {
                    string value = e.Type == TiffType.Long8 ? $"LONG8 value {v}" : $"SLONG8 value {(long)v}";
                    throw new MagickException($"{d.Name}: Bad {value} at {i / 8}. array position for \"{name}\" tag {(int)e.Tag} in ClassicTIFF. Tag won't be written to file. `_TIFFVSetField'");
                }
            }
        }
    }

    private static void CheckText(TiffDirectory d, TiffTag tag, string name)
    {
        ReadOnlySpan<byte> text = d.Bytes(tag);
        int end = text.IndexOf((byte)0);
        if (end < 0) d.Warn($"ASCII value for tag \"{name}\" does not end in null byte", "TIFFFetchNormalTag");
        else if (end + 1 < text.Length)
            d.Warn($"ASCII value for tag \"{name}\" contains null byte in value; value incorrectly truncated during reading due to implementation limitations", "TIFFFetchNormalTag");
    }

    /// <summary>TIFFReadDirEntryPersampleShort(): all samples must have the same value.</summary>
    private static void PerSample(TiffDirectory d, in Entry e, string name, int samples, string module)
    {
        Problem problem = e.Count != 1 && e.Count < (ulong)samples ? Problem.Count : !IsInteger(e.Type) ? Problem.Type : Located(d, e);
        for (int i = 0, n = e.Count == 1 ? 1 : samples; problem == Problem.None && i < n; i++)
            problem = d.Integer(e.Tag, i) is not <= ushort.MaxValue ? Problem.Range : d.Integer(e.Tag, i) != d.Integer(e.Tag) ? Problem.Differs : Problem.None;
        if (problem != Problem.None) Report(d, e, problem, name, false, module);
    }

    private static MagickException BadValue(TiffDirectory d, string value, string name) => new($"{d.Name}: Bad value {value} for \"{name}\" tag. `_TIFFVSetField'");

    private static void Ignore(TiffDirectory d, TiffTag tag, string message, string module)
    {
        d.Remove(tag);
        d.Warn(message, module);
    }

    /// <summary>TIFFReadDirEntryOutputErr().</summary>
    private static void Report(TiffDirectory d, in Entry e, Problem problem, string name, bool recover, string module)
    {
        TiffTag tag = e.Tag;
        if (problem == Problem.Memory)
        {
            d.Warn($"Requested memory size for tag {(int)tag} (0x{(int)tag:x}) {e.Count * (ulong)TiffDirectory.WidthOf(e.Type)} is greather than filesize {d.FileLength}. Memory not allocated, tag not read", "ReadDirEntryArray");
        }
        string text = problem switch
        {
            Problem.Count => "Incorrect count for",
            Problem.Type => "Incompatible type for",
            Problem.Memory => "Out of memory reading of",
            Problem.Io => "IO error during reading of",
            Problem.Range => "Incorrect value for",
            Problem.Differs => "Cannot handle different values per sample for",
            _ => "Sanity check on size of",
        } + $" \"{name}\"" + (problem == Problem.Size ? " value failed" : "");
        if (!recover) throw new MagickException($"{text}. `{module}'");
        Ignore(d, tag, text + "; tag ignored", module);
    }
}
