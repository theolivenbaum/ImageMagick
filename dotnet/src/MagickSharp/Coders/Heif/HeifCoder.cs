using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using MagickSharp.Coders.Heif;
using MagickSharp.Coders.Metadata;
using MagickSharp.Operators;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterHeif(List<IImageCoder> coders) => coders.Add(new HeifCoder());
    }
}

namespace MagickSharp.Coders.Heif
{
    /// <summary>
    /// Port of coders/heic.c, as it works with libheif 1.17, on top of a managed container and the codecs in
    /// <see cref="HeifCodecs"/>.
    /// </summary>
    internal sealed class HeifCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["HEIC", "HEIF", "AVIF"];
        public bool CanWrite => true;

        public bool Matches(ReadOnlySpan<byte> header) => HeifFile.IsHeif(header);
        public string Name(ReadOnlySpan<byte> header) => HeifFile.IsHeif(header, "avif") ? "AVIF" : "HEIC";
        public bool TrustsExtension(string format, ReadOnlySpan<byte> header) => Name(header) == "HEIC";

        private static bool IsTrue(string? text) => text is not null && (text.ToLowerInvariant() is "true" or "on" or "yes" or "1");

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            HeifFile file = new(data);
            bool preserve = IsTrue(settings.Option("heic:preserve-orientation")), primaryOnly = IsTrue(settings.Option("heic:primary-image"));
            bool bilinear = string.Equals(settings.Option("heic:chroma-upsampling"), "bilinear", StringComparison.OrdinalIgnoreCase);
            HeifReader reader = new(file, bilinear ? ChromaUpsampling.Bilinear : ChromaUpsampling.Nearest, preserve);
            string name = file.HasBrand("avif") ? "AVIF" : format;
            List<Image> images = [];
            try
            {
                List<HeifItem> items = reader.TopLevelImages();
                foreach (HeifItem item in items)
                {
                    images.Add(ReadImage(file, reader, item, preserve));
                    if (primaryOnly) break;
                }
                if (!primaryOnly && IsTrue(settings.Option("heic:depth-image")) && reader.DepthMapOf(items[0]) is { } depth) images.Add(ReadImage(file, reader, depth, preserve));
                images[0].Attributes.Format = name;
                return images;
            }
            catch
            {
                foreach (Image image in images) image.Dispose();
                throw;
            }
        }

        private static Image ReadImage(HeifFile file, HeifReader reader, HeifItem item, bool preserve)
        {
            Image image = reader.Read(item);
            try
            {
                ImageAttributes a = image.Attributes;
                a.Depth = reader.DepthOf(item);
                if (preserve)
                {
                    (Rect crop, Orientation? orientation) = HeifReader.Reduce(item, image.Width, image.Height);
                    if (crop.Width != 0) Transform.Crop(image, crop);
                    a.Page = default;
                    if (orientation is { } o) a.Orientation = o;
                }
                ReadOnlyMemory<byte> icc = HeifReader.IccProfile(item);
                if (icc.Length > 0) ProfileReader.Set(a, "icc", icc.ToArray());
                if (HeifReader.Nclx(item) is { } c)
                    a.Properties["heic:cicp"] = string.Create(CultureInfo.InvariantCulture, $"{c.Primaries}/{c.Transfer}/{c.Matrix}/{(c.FullRange ? 1 : 0)}");
                ReadExif(file, reader, item, a);
                ReadXmp(file, reader, item, a);
                // After the profile, which may contradict: the pixels are upright now.
                if (!preserve) a.Properties["exif:Orientation"] = "1";
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private static void ReadExif(HeifFile file, HeifReader reader, HeifItem image, ImageAttributes a)
        {
            if (reader.MetadataOf(image, "Exif").FirstOrDefault() is not { } item) return;
            ReadOnlySpan<byte> d = file.Content(item).Span;
            if (d.Length <= 8) return;
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[4..];
            // Strip any EOI marker if the payload starts with a JPEG marker.
            if ((d.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]) || d.StartsWith((ReadOnlySpan<byte>)[0xff, 0xe1])) && d.EndsWith((ReadOnlySpan<byte>)[0xff, 0xd9])) d = d[..^2];
            if (offset < (uint)d.Length) ProfileReader.Set(a, "exif", d[(int)offset..].ToArray());
        }

        private static void ReadXmp(HeifFile file, HeifReader reader, HeifItem image, ImageAttributes a)
        {
            HeifItem? item = reader.MetadataOf(image, "mime").FirstOrDefault(static i => string.IsNullOrEmpty(i.ContentType)
                || i.ContentType.Equals("application/rdf+xml", StringComparison.OrdinalIgnoreCase));
            if (item is null || file.Content(item) is not { Length: > 8 } d) return;
            ProfileReader.Set(a, "xmp", d.ToArray());
        }

        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        {
            string brand = format == "AVIF" ? "avif" : "heic";
            if (HeifCodecs.ForBrand(brand) is not { } codec) throw HeifCodecs.MissingHevc();
            if (!codec.CanEncode) throw new MagickException($"no encode delegate for this image format `{format}'");
            HeifWriter writer = new();
            foreach (Image image in images) WriteImage(writer, codec, image, images, settings);
            writer.Write(output, brand);
        }

        private static void WriteImage(HeifWriter writer, IHeifCodec codec, Image source, IReadOnlyList<Image> images, MagickSettings settings)
        {
            using Image image = source.Clone();
            ImageAttributes a = image.Attributes;
            // The quality is that of the first image.
            int quality = Math.Clamp(settings.Quality ?? 0, 0, 100);
            bool lossless = quality >= 100, avif = codec.Brand == "avif";
            bool compatible = IsRgbCompatible(image.Colorspace);
            if (!compatible) ColorspaceTransform.Convert(image, image.HasAlpha ? Colorspace.sRGB : Colorspace.YCbCr);
            compatible |= image.HasAlpha;
            int depth = a.Depth <= 8 || !compatible ? 8 : a.Depth <= 10 ? 10 : 12;

            byte[]? icc = a.Profiles.GetValueOrDefault("icc");
            string? explicitColor = settings.Option("heic:cicp"), description = explicitColor;
            if (description is null && icc is null && !IsFalse(settings.Option("heic:preserve-cicp"))) description = a.Properties.GetValueOrDefault("heic:cicp");
            NclxColor color = description is null ? NclxColor.Default : ParseColor(description, a.FileName);

            string? option = settings.Option("heic:chroma");
            if (explicitColor is not null && color.Matrix == 0 && option is "420" or "422")
                throw new MagickException($"invalid argument for option `heic:chroma={option}' conflicts with identity matrix `heic:cicp={description}' for `{a.FileName}'; use heic:chroma=444, heic:preserve-cicp=false, or a non-identity heic:cicp value");
            if (option is null && color.Matrix == 0) option = "444";
            ChromaFormat chroma = option switch { "444" => ChromaFormat.Yuv444, "422" => ChromaFormat.Yuv422, null or "420" => ChromaFormat.Yuv420, _ => throw new MagickException("Usage error: Invalid parameter value") };
            NclxColor described = color;
            if (color.Matrix == 0 && chroma != ChromaFormat.Yuv444) color = color with { Matrix = 6 };

            // AV1 has code points for a gray picture only with luma; x265 and libaom both store it that way.
            bool gray = image.Channels == 1;
            ChromaDownsampling downsampling = settings.Option("heic:chroma-downsampling")?.ToLowerInvariant() switch
            {
                "average" => ChromaDownsampling.Average,
                "nearest-neighbor" => ChromaDownsampling.Nearest,
                _ => ChromaDownsampling.Default,
            };
            using YuvPicture picture = gray ? RgbToYuv.FromChannel(image, 0, depth)
                : compatible ? RgbToYuv.FromRgb(image, chroma, depth, color, downsampling)
                : RgbToYuv.FromYCbCr(image, chroma, thinned: !lossless, color, downsampling);

            HeifEncodeOptions options = new() { Quality = quality, Lossless = lossless, Speed = settings.Option("heic:speed"), Color = color };
            EncodedPicture coded = codec.Encode(picture, options);
            List<byte[]> properties = Properties(codec, image, coded, picture);
            if (icc is not null) properties.Add(HeifWriter.Profile(icc));
            else if (avif || description is not null) properties.Add(HeifWriter.Color(described with { Matrix = color.Matrix }));
            int main = writer.Add(codec.ItemTypes[0], coded.Data, properties);

            if (image.HasAlpha)
            {
                using YuvPicture alpha = RgbToYuv.FromChannel(image, image.AlphaIndex, depth);
                coded = codec.Encode(alpha, new() { Quality = quality, Lossless = lossless, Speed = options.Speed, IsAlpha = true });
                properties = Properties(codec, image, coded, alpha);
                properties.Add(HeifWriter.Auxiliary(codec.AlphaUrn));
                writer.Refer("auxl", writer.Add(codec.ItemTypes[0], coded.Data, properties), main);
            }

            if (a.Profiles.GetValueOrDefault("exif") is { Length: > 0 } exif)
                writer.Refer("cdsc", writer.Add("Exif", ExifItem(exif), []), main);
            if (a.Profiles.GetValueOrDefault("xmp") is { Length: > 0 } xmp)
                writer.Refer("cdsc", writer.Add("mime", xmp, [], "application/rdf+xml"), main);
        }

        private static List<byte[]> Properties(IHeifCodec codec, Image image, EncodedPicture coded, YuvPicture picture)
        {
            List<byte[]> p = [HeifWriter.Box(codec.ConfigType, coded.Config), HeifWriter.Size(coded.CodedWidth, coded.CodedHeight)];
            if (coded.CodedWidth != image.Width || coded.CodedHeight != image.Height) p.Add(HeifWriter.Aperture(image.Width, image.Height, coded.CodedWidth, coded.CodedHeight));
            // A counterclockwise rotation, then a horizontal mirror.
            (int turns, bool mirror) = image.Attributes.Orientation switch
            {
                Orientation.TopRight => (0, true),
                Orientation.BottomRight => (2, false),
                Orientation.BottomLeft => (2, true),
                Orientation.LeftTop => (3, true),
                Orientation.RightTop => (3, false),
                Orientation.RightBottom => (1, true),
                Orientation.LeftBottom => (1, false),
                _ => (0, false),
            };
            if (turns != 0) p.Add(HeifWriter.Box("irot", (byte)turns));
            if (mirror) p.Add(HeifWriter.Box("imir", 1));
            p.Add(HeifWriter.PixelInformation(picture.IsMonochrome ? 1 : 3, picture.LumaDepth));
            return p;
        }

        /// <summary>The profile behind the position of its TIFF header.</summary>
        private static byte[] ExifItem(byte[] exif)
        {
            int offset = exif.AsSpan().IndexOf("MM\0*"u8), other = exif.AsSpan().IndexOf("II*\0"u8);
            if (offset < 0 || other >= 0 && other < offset) offset = other;
            byte[] item = new byte[exif.Length + 4];
            BinaryPrimitives.WriteInt32BigEndian(item, Math.Max(offset, 0));
            exif.CopyTo(item, 4);
            return item;
        }

        private static bool IsFalse(string? text) => text?.ToLowerInvariant() is "false" or "off" or "no" or "0";

        /// <summary>IssRGBCompatibleColorspace().</summary>
        private static bool IsRgbCompatible(Colorspace c) => ColorspaceTransform.IsRgbCompatible(c) || c == Colorspace.LinearGray;

        /// <summary>"primaries/transfer/matrix/range"; what is missing stays at its default.</summary>
        private static NclxColor ParseColor(string text, string? file)
        {
            GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
            NclxColor d = NclxColor.Default;
            int primaries = (f & GeometryFlags.Rho) != 0 ? (int)g.Rho : d.Primaries, transfer = (f & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : d.Transfer;
            int matrix = (f & GeometryFlags.Xi) != 0 ? (int)g.Xi : d.Matrix;
            bool full = (f & GeometryFlags.Psi) != 0 ? g.Psi != 0 : d.FullRange;
            if (primaries is not (1 or 2 or (>= 4 and <= 12) or 22)) throw new MagickException($"Unknown error (2.133) `{file}'");
            if (transfer is < 1 or 3 or > 18) throw new MagickException($"Unknown error (2.134) `{file}'");
            if (matrix is < 0 or 3 or > 14) throw new MagickException($"Unknown error (2.135) `{file}'");
            return new(primaries, transfer, matrix, full);
        }
    }
}
