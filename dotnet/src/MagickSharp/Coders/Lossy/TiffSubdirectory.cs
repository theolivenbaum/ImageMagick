using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The EXIF and GPS directories of a TIFF file as image properties. ImageMagick parses what TIFFPrintDirectory() prints,
/// so values are formatted differently from those of an EXIF profile ("0.010000" instead of "1/100").
/// </summary>
internal static class TiffSubdirectory
{
    private static readonly (int Tag, TiffType Type, string Name)[] Exif =
    [
            (33434, TiffType.Rational, "ExposureTime"), (33437, TiffType.Rational, "FNumber"), (34850, TiffType.Short, "ExposureProgram"),
            (34852, TiffType.Ascii, "SpectralSensitivity"), (34855, TiffType.Short, "ISOSpeedRatings"),
            (34856, TiffType.Undefined, "OptoelectricConversionFactor"), (34864, TiffType.Short, "SensitivityType"),
            (34865, TiffType.Long, "StandardOutputSensitivity"), (34866, TiffType.Long, "RecommendedExposureIndex"),
            (34867, TiffType.Long, "ISOSpeed"), (34868, TiffType.Long, "ISOSpeedLatitudeyyy"), (34869, TiffType.Long, "ISOSpeedLatitudezzz"),
            (36864, TiffType.Undefined, "ExifVersion"), (36867, TiffType.Ascii, "DateTimeOriginal"),
            (36868, TiffType.Ascii, "DateTimeDigitized"), (36880, TiffType.Ascii, "OffsetTime"), (36881, TiffType.Ascii, "OffsetTimeOriginal"),
            (36882, TiffType.Ascii, "OffsetTimeDigitized"), (37121, TiffType.Undefined, "ComponentsConfiguration"),
            (37122, TiffType.Rational, "CompressedBitsPerPixel"), (37377, TiffType.SRational, "ShutterSpeedValue"),
            (37378, TiffType.Rational, "ApertureValue"), (37379, TiffType.SRational, "BrightnessValue"),
            (37380, TiffType.SRational, "ExposureBiasValue"), (37381, TiffType.Rational, "MaxApertureValue"),
            (37382, TiffType.Rational, "SubjectDistance"), (37383, TiffType.Short, "MeteringMode"), (37384, TiffType.Short, "LightSource"),
            (37385, TiffType.Short, "Flash"), (37386, TiffType.Rational, "FocalLength"), (37396, TiffType.Short, "SubjectArea"),
            (37500, TiffType.Undefined, "MakerNote"), (37510, TiffType.Undefined, "UserComment"), (37520, TiffType.Ascii, "SubSecTime"),
            (37521, TiffType.Ascii, "SubSecTimeOriginal"), (37522, TiffType.Ascii, "SubSecTimeDigitized"),
            (37888, TiffType.SRational, "Temperature"), (37889, TiffType.Rational, "Humidity"), (37890, TiffType.Rational, "Pressure"),
            (37891, TiffType.SRational, "WaterDepth"), (37892, TiffType.Rational, "Acceleration"),
            (37893, TiffType.SRational, "CameraElevationAngle"), (40960, TiffType.Undefined, "FlashpixVersion"),
            (40961, TiffType.Short, "ColorSpace"), (40962, TiffType.Long, "PixelXDimension"), (40963, TiffType.Long, "PixelYDimension"),
            (40964, TiffType.Ascii, "RelatedSoundFile"), (41483, TiffType.Rational, "FlashEnergy"),
            (41484, TiffType.Undefined, "SpatialFrequencyResponse"), (41486, TiffType.Rational, "FocalPlaneXResolution"),
            (41487, TiffType.Rational, "FocalPlaneYResolution"), (41488, TiffType.Short, "FocalPlaneResolutionUnit"),
            (41492, TiffType.Short, "SubjectLocation"), (41493, TiffType.Rational, "ExposureIndex"), (41495, TiffType.Short, "SensingMethod"),
            (41728, TiffType.Undefined, "FileSource"), (41729, TiffType.Undefined, "SceneType"), (41730, TiffType.Undefined, "CFAPattern"),
            (41985, TiffType.Short, "CustomRendered"), (41986, TiffType.Short, "ExposureMode"), (41987, TiffType.Short, "WhiteBalance"),
            (41988, TiffType.Rational, "DigitalZoomRatio"), (41989, TiffType.Short, "FocalLengthIn35mmFilm"),
            (41990, TiffType.Short, "SceneCaptureType"), (41991, TiffType.Rational, "GainControl"), (41992, TiffType.Short, "Contrast"),
            (41993, TiffType.Short, "Saturation"), (41994, TiffType.Short, "Sharpness"), (41995, TiffType.Undefined, "DeviceSettingDescription"),
            (41996, TiffType.Short, "SubjectDistanceRange"), (42016, TiffType.Ascii, "ImageUniqueID"),
            (42032, TiffType.Ascii, "CameraOwnerName"), (42033, TiffType.Ascii, "BodySerialNumber"),
            (42034, TiffType.Rational, "LensSpecification"), (42035, TiffType.Ascii, "LensMake"), (42036, TiffType.Ascii, "LensModel"),
            (42037, TiffType.Ascii, "LensSerialNumber"), (42240, TiffType.Rational, "Gamma"), (42080, TiffType.Short, "CompositeImage"),
            (42081, TiffType.Short, "SourceImageNumberOfCompositeImage"), (42082, TiffType.Undefined, "SourceExposureTimesOfCompositeImage"),
    ];

    private static readonly (int Tag, TiffType Type, string Name)[] Gps =
    [
            (0, TiffType.Byte, "VersionID"), (1, TiffType.Ascii, "LatitudeRef"), (2, TiffType.Rational, "Latitude"),
            (3, TiffType.Ascii, "LongitudeRef"), (4, TiffType.Rational, "Longitude"), (5, TiffType.Byte, "AltitudeRef"),
            (6, TiffType.Rational, "Altitude"), (7, TiffType.Rational, "TimeStamp"), (8, TiffType.Ascii, "Satellites"),
            (9, TiffType.Ascii, "Status"), (10, TiffType.Ascii, "MeasureMode"), (11, TiffType.Rational, "DOP"), (12, TiffType.Ascii, "SpeedRef"),
            (13, TiffType.Rational, "Speed"), (14, TiffType.Ascii, "TrackRef"), (15, TiffType.Rational, "Track"),
            (16, TiffType.Ascii, "ImgDirectionRef"), (17, TiffType.Rational, "ImgDirection"), (18, TiffType.Ascii, "MapDatum"),
            (19, TiffType.Ascii, "DestLatitudeRef"), (20, TiffType.Rational, "DestLatitude"), (21, TiffType.Ascii, "DestLongitudeRef"),
            (22, TiffType.Rational, "DestLongitude"), (23, TiffType.Ascii, "DestBearingRef"), (24, TiffType.Rational, "DestBearing"),
            (25, TiffType.Ascii, "DestDistanceRef"), (26, TiffType.Rational, "DestDistance"), (27, TiffType.Undefined, "ProcessingMethod"),
            (28, TiffType.Undefined, "AreaInformation"), (29, TiffType.Ascii, "DateStamp"), (30, TiffType.Short, "Differential"),
            (31, TiffType.Rational, "HorizontalPositioningError"),
    ];

    internal static void ReadProperties(TiffDirectory page, Dictionary<string, string> properties, MagickSettings settings)
    {
        Read(page, TiffTag.ExifIfd, Exif, "exif:", "tiff:exif-properties");
        Read(page, TiffTag.GpsIfd, Gps, "exif:GPS", "tiff:gps-properties");

        void Read(TiffDirectory page, TiffTag pointer, (int Tag, TiffType Type, string Name)[] fields, string prefix, string option)
        {
            if (settings.Option(option)?.ToLowerInvariant() is "false" or "off" or "no" or "0") return;
            if (page.Integer(pointer) is not { } offset || page.ReadAt(offset) is not { } d) return;
            foreach (TiffTag tag in d.Tags)
            {
                (int, TiffType Type, string Name) field = Array.Find(fields, f => f.Tag == (int)tag);
                // libtiff ignores tags of an unexpected type.
                if (field.Name is not null && d.TypeOf(tag) != field.Type) continue;
                (TiffType type, string name) = field.Name is null ? (d.TypeOf(tag), $"Tag {(int)tag}") : (field.Type, field.Name);
                properties[prefix + name] = Format(d, tag, type, fields == Gps);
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
