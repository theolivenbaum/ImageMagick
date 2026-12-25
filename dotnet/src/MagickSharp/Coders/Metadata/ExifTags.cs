namespace MagickSharp.Coders.Metadata;

/// <summary>The names that the original gives EXIF tags. Tags of the GPS directory have 0x10000 added.</summary>
internal static class ExifTags
{
    /// <summary>In the order of the original: the first name of a tag and the first tag of a name win.</summary>
    internal static readonly (int Tag, string Name)[] All =
    [
        (0x001, "InteroperabilityIndex"), (0x002, "InteroperabilityVersion"), (0x100, "ImageWidth"), (0x101, "ImageLength"), (0x102, "BitsPerSample"),
        (0x103, "Compression"), (0x106, "PhotometricInterpretation"), (0x10a, "FillOrder"), (0x10d, "DocumentName"), (0x10e, "ImageDescription"),
        (0x10f, "Make"), (0x110, "Model"), (0x111, "StripOffsets"), (0x112, "Orientation"), (0x115, "SamplesPerPixel"), (0x116, "RowsPerStrip"),
        (0x117, "StripByteCounts"), (0x11a, "XResolution"), (0x11b, "YResolution"), (0x11c, "PlanarConfiguration"), (0x11d, "PageName"),
        (0x11e, "XPosition"), (0x11f, "YPosition"), (0x118, "MinSampleValue"), (0x119, "MaxSampleValue"), (0x120, "FreeOffsets"),
        (0x121, "FreeByteCounts"), (0x122, "GrayResponseUnit"), (0x123, "GrayResponseCurve"), (0x124, "T4Options"), (0x125, "T6Options"),
        (0x128, "ResolutionUnit"), (0x12d, "TransferFunction"), (0x131, "Software"), (0x132, "DateTime"), (0x13b, "Artist"), (0x13e, "WhitePoint"),
        (0x13f, "PrimaryChromaticities"), (0x140, "ColorMap"), (0x141, "HalfToneHints"), (0x142, "TileWidth"), (0x143, "TileLength"),
        (0x144, "TileOffsets"), (0x145, "TileByteCounts"), (0x14a, "SubIFD"), (0x14c, "InkSet"), (0x14d, "InkNames"), (0x14e, "NumberOfInks"),
        (0x150, "DotRange"), (0x151, "TargetPrinter"), (0x152, "ExtraSample"), (0x153, "SampleFormat"), (0x154, "SMinSampleValue"),
        (0x155, "SMaxSampleValue"), (0x156, "TransferRange"), (0x157, "ClipPath"), (0x158, "XClipPathUnits"), (0x159, "YClipPathUnits"),
        (0x15a, "Indexed"), (0x15b, "JPEGTables"), (0x15f, "OPIProxy"), (0x200, "JPEGProc"), (0x201, "JPEGInterchangeFormat"),
        (0x202, "JPEGInterchangeFormatLength"), (0x203, "JPEGRestartInterval"), (0x205, "JPEGLosslessPredictors"), (0x206, "JPEGPointTransforms"),
        (0x207, "JPEGQTables"), (0x208, "JPEGDCTables"), (0x209, "JPEGACTables"), (0x211, "YCbCrCoefficients"), (0x212, "YCbCrSubSampling"),
        (0x213, "YCbCrPositioning"), (0x214, "ReferenceBlackWhite"), (0x2bc, "ExtensibleMetadataPlatform"), (0x301, "Gamma"),
        (0x302, "ICCProfileDescriptor"), (0x303, "SRGBRenderingIntent"), (0x320, "ImageTitle"), (0x5001, "ResolutionXUnit"),
        (0x5002, "ResolutionYUnit"), (0x5003, "ResolutionXLengthUnit"), (0x5004, "ResolutionYLengthUnit"), (0x5005, "PrintFlags"),
        (0x5006, "PrintFlagsVersion"), (0x5007, "PrintFlagsCrop"), (0x5008, "PrintFlagsBleedWidth"), (0x5009, "PrintFlagsBleedWidthScale"),
        (0x5010, "JPEGQuality"), (0x5011, "GridSize"), (0x5012, "ThumbnailFormat"), (0x5013, "ThumbnailWidth"), (0x5014, "ThumbnailHeight"),
        (0x5015, "ThumbnailColorDepth"), (0x5016, "ThumbnailPlanes"), (0x5017, "ThumbnailRawBytes"), (0x5018, "ThumbnailSize"),
        (0x5019, "ThumbnailCompressedSize"), (0x501a, "ColorTransferFunction"), (0x501b, "ThumbnailData"), (0x5020, "ThumbnailImageWidth"),
        (0x5021, "ThumbnailImageHeight"), (0x5022, "ThumbnailBitsPerSample"), (0x5023, "ThumbnailCompression"),
        (0x5024, "ThumbnailPhotometricInterp"), (0x5025, "ThumbnailImageDescription"), (0x5026, "ThumbnailEquipMake"),
        (0x5027, "ThumbnailEquipModel"), (0x5028, "ThumbnailStripOffsets"), (0x5029, "ThumbnailOrientation"), (0x502a, "ThumbnailSamplesPerPixel"),
        (0x502b, "ThumbnailRowsPerStrip"), (0x502c, "ThumbnailStripBytesCount"), (0x502d, "ThumbnailResolutionX"), (0x502e, "ThumbnailResolutionY"),
        (0x502f, "ThumbnailPlanarConfig"), (0x5030, "ThumbnailResolutionUnit"), (0x5031, "ThumbnailTransferFunction"),
        (0x5032, "ThumbnailSoftwareUsed"), (0x5033, "ThumbnailDateTime"), (0x5034, "ThumbnailArtist"), (0x5035, "ThumbnailWhitePoint"),
        (0x5036, "ThumbnailPrimaryChromaticities"), (0x5037, "ThumbnailYCbCrCoefficients"), (0x5038, "ThumbnailYCbCrSubsampling"),
        (0x5039, "ThumbnailYCbCrPositioning"), (0x5090, "LuminanceTable"), (0x5091, "ChrominanceTable"), (0x5100, "FrameDelay"),
        (0x5101, "LoopCount"), (0x5110, "PixelUnit"), (0x5111, "PixelPerUnitX"), (0x5112, "PixelPerUnitY"), (0x5113, "PaletteHistogram"),
        (0x1000, "RelatedImageFileFormat"), (0x1001, "RelatedImageLength"), (0x1002, "RelatedImageWidth"), (0x800d, "ImageID"), (0x80e3, "Matteing"),
        (0x80e4, "DataType"), (0x80e5, "ImageDepth"), (0x80e6, "TileDepth"), (0x828d, "CFARepeatPatternDim"), (0x828e, "CFAPattern2"),
        (0x828f, "BatteryLevel"), (0x8298, "Copyright"), (0x829a, "ExposureTime"), (0x829d, "FNumber"), (0x83bb, "IPTC/NAA"),
        (0x84e3, "IT8RasterPadding"), (0x84e5, "IT8ColorTable"), (0x8649, "ImageResourceInformation"), (0x8769, "ExifOffset"),
        (0x8773, "InterColorProfile"), (0x8822, "ExposureProgram"), (0x8824, "SpectralSensitivity"), (0x8825, "GPSInfo"),
        (0x8827, "PhotographicSensitivity"), (0x8828, "OECF"), (0x8829, "Interlace"), (0x882a, "TimeZoneOffset"), (0x882b, "SelfTimerMode"),
        (0x8830, "SensitivityType"), (0x8831, "StandardOutputSensitivity"), (0x8832, "RecommendedExposureIndex"), (0x8833, "ISOSpeed"),
        (0x8834, "ISOSpeedLatitudeyyy"), (0x8835, "ISOSpeedLatitudezzz"), (0x9000, "ExifVersion"), (0x9003, "DateTimeOriginal"),
        (0x9004, "DateTimeDigitized"), (0x9010, "OffsetTime"), (0x9011, "OffsetTimeOriginal"), (0x9012, "OffsetTimeDigitized"),
        (0x9101, "ComponentsConfiguration"), (0x9102, "CompressedBitsPerPixel"), (0x9201, "ShutterSpeedValue"), (0x9202, "ApertureValue"),
        (0x9203, "BrightnessValue"), (0x9204, "ExposureBiasValue"), (0x9205, "MaxApertureValue"), (0x9206, "SubjectDistance"),
        (0x9207, "MeteringMode"), (0x9208, "LightSource"), (0x9209, "Flash"), (0x920a, "FocalLength"), (0x920b, "FlashEnergy"),
        (0x920c, "SpatialFrequencyResponse"), (0x920d, "Noise"), (0x9214, "SubjectArea"), (0x9290, "SubSecTime"), (0x9291, "SubSecTimeOriginal"),
        (0x9292, "SubSecTimeDigitized"), (0x9211, "ImageNumber"), (0x9212, "SecurityClassification"), (0x9213, "ImageHistory"),
        (0x9214, "SubjectArea"), (0x9215, "ExposureIndex"), (0x9216, "TIFF-EPStandardID"), (0x927c, "MakerNote"), (0x9286, "UserComment"),
        (0x9290, "SubSecTime"), (0x9291, "SubSecTimeOriginal"), (0x9292, "SubSecTimeDigitized"), (0x9400, "Temperature"), (0x9401, "Humidity"),
        (0x9402, "Pressure"), (0x9403, "WaterDepth"), (0x9404, "Acceleration"), (0x9405, "CameraElevationAngle"), (0xa000, "FlashPixVersion"),
        (0xa001, "ColorSpace"), (0xa002, "PixelXDimension"), (0xa003, "PixelYDimension"), (0xa004, "RelatedSoundFile"),
        (0xa005, "InteroperabilityOffset"), (0xa20b, "FlashEnergy"), (0xa20c, "SpatialFrequencyResponse"), (0xa20d, "Noise"),
        (0xa20e, "FocalPlaneXResolution"), (0xa20f, "FocalPlaneYResolution"), (0xa210, "FocalPlaneResolutionUnit"), (0xa214, "SubjectLocation"),
        (0xa215, "ExposureIndex"), (0xa216, "TIFF/EPStandardID"), (0xa217, "SensingMethod"), (0xa300, "FileSource"), (0xa301, "SceneType"),
        (0xa302, "CFAPattern"), (0xa401, "CustomRendered"), (0xa402, "ExposureMode"), (0xa403, "WhiteBalance"), (0xa404, "DigitalZoomRatio"),
        (0xa405, "FocalLengthIn35mmFilm"), (0xa406, "SceneCaptureType"), (0xa407, "GainControl"), (0xa408, "Contrast"), (0xa409, "Saturation"),
        (0xa40a, "Sharpness"), (0xa40b, "DeviceSettingDescription"), (0xa40c, "SubjectDistanceRange"), (0xa420, "ImageUniqueID"),
        (0xa430, "CameraOwnerName"), (0xa431, "BodySerialNumber"), (0xa432, "LensSpecification"), (0xa433, "LensMake"), (0xa434, "LensModel"),
        (0xa435, "LensSerialNumber"), (0xc4a5, "PrintImageMatching"), (0xa500, "Gamma"), (0xc640, "CR2Slice"), (0x10000, "GPSVersionID"),
        (0x10001, "GPSLatitudeRef"), (0x10002, "GPSLatitude"), (0x10003, "GPSLongitudeRef"), (0x10004, "GPSLongitude"), (0x10005, "GPSAltitudeRef"),
        (0x10006, "GPSAltitude"), (0x10007, "GPSTimeStamp"), (0x10008, "GPSSatellites"), (0x10009, "GPSStatus"), (0x1000a, "GPSMeasureMode"),
        (0x1000b, "GPSDop"), (0x1000c, "GPSSpeedRef"), (0x1000d, "GPSSpeed"), (0x1000e, "GPSTrackRef"), (0x1000f, "GPSTrack"),
        (0x10010, "GPSImgDirectionRef"), (0x10011, "GPSImgDirection"), (0x10012, "GPSMapDatum"), (0x10013, "GPSDestLatitudeRef"),
        (0x10014, "GPSDestLatitude"), (0x10015, "GPSDestLongitudeRef"), (0x10016, "GPSDestLongitude"), (0x10017, "GPSDestBearingRef"),
        (0x10018, "GPSDestBearing"), (0x10019, "GPSDestDistanceRef"), (0x1001a, "GPSDestDistance"), (0x1001b, "GPSProcessingMethod"),
        (0x1001c, "GPSAreaInformation"), (0x1001d, "GPSDateStamp"), (0x1001e, "GPSDifferential"), (0x1001f, "GPSHPositioningError"),
    ];

    private static readonly System.Collections.Frozen.FrozenDictionary<int, string> Names = System.Collections.Frozen.FrozenDictionary
        .ToFrozenDictionary(All.DistinctBy(static t => t.Tag), static t => t.Tag, static t => t.Name);

    internal static string Name(int tag) => Names.TryGetValue(tag, out string? name) ? "exif:" + name : "unknown";
}
