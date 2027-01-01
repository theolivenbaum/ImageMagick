using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The EXIF and GPS directories of a TIFF file as image properties. ImageMagick parses what TIFFPrintDirectory() prints,
/// so values are formatted differently from those of an EXIF profile ("0.010000" instead of "1/100").
/// </summary>
internal static class TiffSubdirectory
{
    internal static readonly (int Tag, TiffType Type, int Count, string Name)[] Exif =
    [
            (33434, TiffType.Rational, 1, "ExposureTime"), (33437, TiffType.Rational, 1, "FNumber"), (34850, TiffType.Short, 1, "ExposureProgram"),
            (34852, TiffType.Ascii, -1, "SpectralSensitivity"), (34855, TiffType.Short, -1, "ISOSpeedRatings"),
            (34856, TiffType.Undefined, -1, "OptoelectricConversionFactor"), (34864, TiffType.Short, 1, "SensitivityType"),
            (34865, TiffType.Long, 1, "StandardOutputSensitivity"), (34866, TiffType.Long, 1, "RecommendedExposureIndex"),
            (34867, TiffType.Long, 1, "ISOSpeed"), (34868, TiffType.Long, 1, "ISOSpeedLatitudeyyy"), (34869, TiffType.Long, 1, "ISOSpeedLatitudezzz"),
            (36864, TiffType.Undefined, 4, "ExifVersion"), (36867, TiffType.Ascii, 20, "DateTimeOriginal"),
            (36868, TiffType.Ascii, 20, "DateTimeDigitized"), (36880, TiffType.Ascii, 7, "OffsetTime"), (36881, TiffType.Ascii, 7, "OffsetTimeOriginal"),
            (36882, TiffType.Ascii, 7, "OffsetTimeDigitized"), (37121, TiffType.Undefined, 4, "ComponentsConfiguration"),
            (37122, TiffType.Rational, 1, "CompressedBitsPerPixel"), (37377, TiffType.SRational, 1, "ShutterSpeedValue"),
            (37378, TiffType.Rational, 1, "ApertureValue"), (37379, TiffType.SRational, 1, "BrightnessValue"),
            (37380, TiffType.SRational, 1, "ExposureBiasValue"), (37381, TiffType.Rational, 1, "MaxApertureValue"),
            (37382, TiffType.Rational, 1, "SubjectDistance"), (37383, TiffType.Short, 1, "MeteringMode"), (37384, TiffType.Short, 1, "LightSource"),
            (37385, TiffType.Short, 1, "Flash"), (37386, TiffType.Rational, 1, "FocalLength"), (37396, TiffType.Short, -1, "SubjectArea"),
            (37500, TiffType.Undefined, -1, "MakerNote"), (37510, TiffType.Undefined, -1, "UserComment"), (37520, TiffType.Ascii, -1, "SubSecTime"),
            (37521, TiffType.Ascii, -1, "SubSecTimeOriginal"), (37522, TiffType.Ascii, -1, "SubSecTimeDigitized"),
            (37888, TiffType.SRational, 1, "Temperature"), (37889, TiffType.Rational, 1, "Humidity"), (37890, TiffType.Rational, 1, "Pressure"),
            (37891, TiffType.SRational, 1, "WaterDepth"), (37892, TiffType.Rational, 1, "Acceleration"),
            (37893, TiffType.SRational, 1, "CameraElevationAngle"), (40960, TiffType.Undefined, 4, "FlashpixVersion"),
            (40961, TiffType.Short, 1, "ColorSpace"), (40962, TiffType.Long, 1, "PixelXDimension"), (40963, TiffType.Long, 1, "PixelYDimension"),
            (40964, TiffType.Ascii, 13, "RelatedSoundFile"), (41483, TiffType.Rational, 1, "FlashEnergy"),
            (41484, TiffType.Undefined, -1, "SpatialFrequencyResponse"), (41486, TiffType.Rational, 1, "FocalPlaneXResolution"),
            (41487, TiffType.Rational, 1, "FocalPlaneYResolution"), (41488, TiffType.Short, 1, "FocalPlaneResolutionUnit"),
            (41492, TiffType.Short, 2, "SubjectLocation"), (41493, TiffType.Rational, 1, "ExposureIndex"), (41495, TiffType.Short, 1, "SensingMethod"),
            (41728, TiffType.Undefined, 1, "FileSource"), (41729, TiffType.Undefined, 1, "SceneType"), (41730, TiffType.Undefined, -1, "CFAPattern"),
            (41985, TiffType.Short, 1, "CustomRendered"), (41986, TiffType.Short, 1, "ExposureMode"), (41987, TiffType.Short, 1, "WhiteBalance"),
            (41988, TiffType.Rational, 1, "DigitalZoomRatio"), (41989, TiffType.Short, 1, "FocalLengthIn35mmFilm"),
            (41990, TiffType.Short, 1, "SceneCaptureType"), (41991, TiffType.Rational, 1, "GainControl"), (41992, TiffType.Short, 1, "Contrast"),
            (41993, TiffType.Short, 1, "Saturation"), (41994, TiffType.Short, 1, "Sharpness"), (41995, TiffType.Undefined, -1, "DeviceSettingDescription"),
            (41996, TiffType.Short, 1, "SubjectDistanceRange"), (42016, TiffType.Ascii, 33, "ImageUniqueID"),
            (42032, TiffType.Ascii, -1, "CameraOwnerName"), (42033, TiffType.Ascii, -1, "BodySerialNumber"),
            (42034, TiffType.Rational, 4, "LensSpecification"), (42035, TiffType.Ascii, -1, "LensMake"), (42036, TiffType.Ascii, -1, "LensModel"),
            (42037, TiffType.Ascii, -1, "LensSerialNumber"), (42240, TiffType.Rational, 1, "Gamma"), (42080, TiffType.Short, 1, "CompositeImage"),
            (42081, TiffType.Short, 2, "SourceImageNumberOfCompositeImage"), (42082, TiffType.Undefined, -1, "SourceExposureTimesOfCompositeImage"),
    ];

    internal static readonly (int Tag, TiffType Type, int Count, string Name)[] Gps =
    [
            (0, TiffType.Byte, 4, "VersionID"), (1, TiffType.Ascii, 2, "LatitudeRef"), (2, TiffType.Rational, 3, "Latitude"),
            (3, TiffType.Ascii, 2, "LongitudeRef"), (4, TiffType.Rational, 3, "Longitude"), (5, TiffType.Byte, 1, "AltitudeRef"),
            (6, TiffType.Rational, 1, "Altitude"), (7, TiffType.Rational, 3, "TimeStamp"), (8, TiffType.Ascii, -1, "Satellites"),
            (9, TiffType.Ascii, 2, "Status"), (10, TiffType.Ascii, 2, "MeasureMode"), (11, TiffType.Rational, 1, "DOP"), (12, TiffType.Ascii, 2, "SpeedRef"),
            (13, TiffType.Rational, 1, "Speed"), (14, TiffType.Ascii, 2, "TrackRef"), (15, TiffType.Rational, 1, "Track"),
            (16, TiffType.Ascii, 2, "ImgDirectionRef"), (17, TiffType.Rational, 1, "ImgDirection"), (18, TiffType.Ascii, -1, "MapDatum"),
            (19, TiffType.Ascii, 2, "DestLatitudeRef"), (20, TiffType.Rational, 3, "DestLatitude"), (21, TiffType.Ascii, 2, "DestLongitudeRef"),
            (22, TiffType.Rational, 3, "DestLongitude"), (23, TiffType.Ascii, 2, "DestBearingRef"), (24, TiffType.Rational, 1, "DestBearing"),
            (25, TiffType.Ascii, 2, "DestDistanceRef"), (26, TiffType.Rational, 1, "DestDistance"), (27, TiffType.Undefined, -1, "ProcessingMethod"),
            (28, TiffType.Undefined, -1, "AreaInformation"), (29, TiffType.Ascii, 11, "DateStamp"), (30, TiffType.Short, 1, "Differential"),
            (31, TiffType.Rational, 1, "HorizontalPositioningError"),
    ];

    internal static void ReadProperties(TiffDirectory page, Dictionary<string, string> properties, MagickSettings settings)
    {
        Read(page, TiffTag.ExifIfd, Exif, "exif:", "tiff:exif-properties");
        Read(page, TiffTag.GpsIfd, Gps, "exif:GPS", "tiff:gps-properties");

        void Read(TiffDirectory page, TiffTag pointer, (int Tag, TiffType Type, int Count, string Name)[] fields, string prefix, string option)
        {
            if (settings.Option(option)?.ToLowerInvariant() is "false" or "off" or "no" or "0") return;
            if (page.Integer(pointer) is not { } offset || page.ReadAt(offset, fields == Gps) is not { } d) return;
            foreach (TiffTag tag in d.Tags)
            {
                (int, TiffType Type, int, string Name) field = Array.Find(fields, f => f.Tag == (int)tag);
                (TiffType type, string name) = field.Name is null ? (d.TypeOf(tag), $"Tag {(int)tag}") : (field.Type, field.Name);
                properties[prefix + name] = Format(d, tag, type, fields == Gps && field.Name is not null);
            }
        }
    }

    private static string Format(TiffDirectory d, TiffTag tag, TiffType type, bool precise)
    {
        if (type == TiffType.Ascii) return (d.Ascii(tag) ?? "").Trim();
        StringBuilder b = new();
        for (int i = 0; i < d.Count(tag) && b.Length < 4096; i++)
        {
            if (i > 0) b.Append(',');
            if (type is TiffType.Rational or TiffType.SRational or TiffType.Float or TiffType.Double)
                b.Append((precise ? d.Precise(tag, 0, i) : d.Real(tag, 0, i)).ToString("F6", CultureInfo.InvariantCulture));
            else if (type is TiffType.Undefined or TiffType.Ifd or TiffType.Ifd8) b.Append("0x").Append((d.Integer(tag, i) ?? 0).ToString("x", CultureInfo.InvariantCulture));
            else if (d.Integer(tag, i) is { } v) b.Append(v);
            else b.Append(d.Real(tag, 0, i).ToString(CultureInfo.InvariantCulture));
        }
        return b.ToString();
    }
}
