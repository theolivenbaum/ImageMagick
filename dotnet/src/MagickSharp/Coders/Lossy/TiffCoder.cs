using System.Buffers;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterTiff(List<IImageCoder> coders) => coders.Add(new TiffCoder());
    }
}

namespace MagickSharp.Coders.Lossy
{
    /// <summary>Port of coders/tiff.c; the parts of libtiff it needs are in the other Tiff* files.</summary>
    internal sealed partial class TiffCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["TIFF", "TIF", "TIFF64", "PTIF", "GROUP4"];
        public bool TrustsExtension(string format, ReadOnlySpan<byte> header) => false;
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> header) => TiffDirectory.Matches(header);

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (format == "GROUP4") return [ReadGroup4(data, settings)];
            if (!TiffDirectory.Matches(data.Span)) throw new MagickException("not a TIFF file, bad version number");
            List<Image> images = [];
            try
            {
                bool bigEndian = false;
                int first = settings.FirstScene ?? 0;
                // Pages that are not wanted are not decoded, and those behind them not even looked at.
                bool damaged = false, skip = settings.SceneCount is not null && first < TiffDirectory.CountAll(data, settings.Session, out damaged);
                long last = settings.SceneCount is { } count ? (long)first + count - 1 : long.MaxValue;
                foreach (TiffDirectory d in TiffDirectory.ReadAll(data, settings.Session))
                {
                    if (skip && images.Count < first)
                    {
                        images.Add(new Image(1, 1, Colorspace.sRGB, false));
                        images[^1].Attributes.Scene = images.Count - 1;
                        continue;
                    }
                    Image image = TiffDecoder.Decode(data, d, settings);
                    bigEndian = d.BigEndian;
                    images.Add(image);
                    image.Attributes.Scene = images.Count > 1 ? images[^2].Attributes.Scene + 1 : 0;
                    SetAttributes(d, image.Attributes);
                    image.Attributes.Endian = bigEndian ? "MSB" : "LSB";
                    TiffSubdirectory.ReadProperties(d, image.Attributes.Properties, settings);
                    if (image.Attributes.Scene >= last) break;
                }
                MagickSharp.Coders.Formats.PsdDecoder.AppendTiffLayers(images, settings, bigEndian);
                // The original has nothing to say about a page that is not there.
                if (damaged || settings.SceneCount is not null && first >= images.Count)
                {
                    foreach (Image i in images) i.Dispose();
                    return [];
                }
                return images;
            }
            catch
            {
                foreach (Image i in images) i.Dispose();
                throw;
            }
        }

        /// <summary>A bare Group 4 bit stream; the size comes from the settings.</summary>
        private static Image ReadGroup4(ReadOnlyMemory<byte> data, MagickSettings settings)
        {
            int width = 0, height = 0;
            if (settings.Size is not null)
            {
                Geometry.Parse(settings.Size, out GeometryInfo g);
                (width, height) = ((int)Math.Min(g.Rho, int.MaxValue), (int)Math.Min(g.Sigma, int.MaxValue));
            }
            if (width <= 0 || height <= 0) throw new MagickException("must specify image size");
            if ((double)width * height > 16384.0 * data.Length + (1 << 24)) throw CoderSupport.Truncated();
            Image image = CoderSupport.NewImage(width, height, Colorspace.Gray, false, data.Length, double.PositiveInfinity);
            byte[]? bits = null;
            try
            {
                int row = (width + 7) / 8, size = CoderSupport.Size((long)row * height);
                bits = ArrayPool<byte>.Shared.Rent(size);
                bits.AsSpan(0, size).Clear();
                if (!TiffFax.Decode(data.Span, bits.AsSpan(0, size), width, row, TiffFax.Mode.Group4, false)) bits.AsSpan(0, size).Clear();
                for (int y = 0; y < height; y++) TiffSamples.ToQuanta(bits.AsSpan(y * row, row), image.MutableRow(y), 1, false, false);
                image.Attributes.Depth = 1;
                return image;
            }
            catch { image.Dispose(); throw; }
            finally { if (bits is not null) ArrayPool<byte>.Shared.Return(bits); }
        }

        private static readonly (TiffTag Tag, string Property)[] Strings =
        [
            (TiffTag.Artist, "tiff:artist"), (TiffTag.Copyright, "tiff:copyright"), (TiffTag.DateTime, "tiff:timestamp"),
            (TiffTag.DocumentName, "tiff:document"), (TiffTag.HostComputer, "tiff:hostcomputer"), (TiffTag.ImageDescription, "comment"),
            (TiffTag.Make, "tiff:make"), (TiffTag.Model, "tiff:model"), (TiffTag.ImageId, "tiff:image-id"), (TiffTag.PageName, "label"),
            (TiffTag.Software, "tiff:software"), (TiffTag.Kodak33423, "tiff:kodak-33423"), (TiffTag.Kodak36867, "tiff:kodak-36867"),
        ];

        private static readonly (TiffTag Tag, string Profile)[] ProfileTags =
        [
            (TiffTag.IccProfile, "icc"), (TiffTag.Photoshop, "8bim"), (TiffTag.Iptc, "iptc"), (TiffTag.Xmp, "xmp"),
            (TiffTag.Microscope, "tiff:34118"), (TiffTag.PhotoshopLayers, "tiff:37724"),
        ];

        private static void SetAttributes(TiffDirectory d, ImageAttributes a)
        {
            Dictionary<string, string> p = a.Properties;
            if (d.Int(TiffTag.SampleFormat, 1) == 3) p["quantum:format"] = "floating-point";
            p["tiff:photometric"] = d.Photometric switch
            {
                TiffPhotometric.MinIsBlack => "min-is-black",
                TiffPhotometric.MinIsWhite => "min-is-white",
                TiffPhotometric.Palette => "palette",
                TiffPhotometric.Rgb => "RGB",
                TiffPhotometric.CieLab => "CIELAB",
                TiffPhotometric.Mask => "MASK",
                TiffPhotometric.Separated => "separated",
                TiffPhotometric.YCbCr => "YCBCR",
                TiffPhotometric.LogL => "CIE Log2(L)",
                TiffPhotometric.LogLuv => "LOGLUV",
                _ => "unknown",
            };
            p["tiff:endian"] = d.BigEndian ? "msb" : "lsb";
            foreach ((TiffTag tag, string name) in ProfileTags)
                if (d.Memory(tag) is { Length: >= 4 } bytes) ProfileReader.Set(a, name, bytes.ToArray());
            foreach ((TiffTag tag, string name) in Strings) if (d.Ascii(tag) is { } text) p[name] = text;
            switch (d.Int(TiffTag.SubfileType, 0))
            {
                case 1: p["tiff:subfiletype"] = "REDUCEDIMAGE"; break;
                case 2: p["tiff:subfiletype"] = "PAGE"; break;
                case 4: p["tiff:subfiletype"] = "MASK"; break;
            }
            // libtiff has one flag for both fields of a pair.
            if (d.Has(TiffTag.XResolution) || d.Has(TiffTag.YResolution))
                (a.ResolutionX, a.ResolutionY) = (d.Real(TiffTag.XResolution, 0), d.Real(TiffTag.YResolution, 0));
            a.Units = d.Int(TiffTag.ResolutionUnit, 2) switch
            {
                2 => ResolutionUnits.PixelsPerInch,
                3 => ResolutionUnits.PixelsPerCentimeter,
                _ => a.Units,
            };
            Chromaticity c = a.Chromaticity;
            if (d.Count(TiffTag.WhitePoint) >= 2 && d.Real(TiffTag.WhitePoint, 0) != 0)
                c = c with { WhiteX = d.Real(TiffTag.WhitePoint, 0), WhiteY = d.Real(TiffTag.WhitePoint, 0, 1) };
            if (d.Count(TiffTag.PrimaryChromaticities) >= 6 && d.Real(TiffTag.PrimaryChromaticities, 0) != 0)
                c = c with { RedX = Primary(0), RedY = Primary(1), GreenX = Primary(2), GreenY = Primary(3), BlueX = Primary(4), BlueY = Primary(5) };
            a.Chromaticity = c;
            double Primary(int i) => d.Real(TiffTag.PrimaryChromaticities, 0, i);
            if (d.Has(TiffTag.XPosition) || d.Has(TiffTag.YPosition))
            {
                a.HasOwnOffset = true;
                a.Page = a.Page with
                {
                    X = Position(d.Real(TiffTag.XPosition, 0) * a.ResolutionX),
                    Y = Position(d.Real(TiffTag.YPosition, 0) * a.ResolutionY),
                };
            }
            a.Orientation = d.Int(TiffTag.Orientation, 1) is var o and >= 0 and <= 8 ? (Orientation)o : a.Orientation;
            if (d.Int(TiffTag.Compression, 1) == (int)TiffCompression.Jpeg && d.Has(TiffTag.YCbCrSubsampling))
                p["jpeg:sampling-factor"] = $"{d.Int(TiffTag.YCbCrSubsampling, 2, 0)}x{d.Int(TiffTag.YCbCrSubsampling, 2, 1)}";
            if (d.Has(TiffTag.PageNumber) && d.Int(TiffTag.PageNumber, 0) >= a.Scene) a.Scene = d.Int(TiffTag.PageNumber, 0);

            static int Position(double v) => (int)Math.Clamp(Math.Ceiling(v - 0.5), int.MinValue, int.MaxValue);
        }
    }
}
