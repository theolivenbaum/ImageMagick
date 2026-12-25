using System.Buffers;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterJpeg(List<IImageCoder> coders) => coders.Add(new JpegCoder());
    }
}

namespace MagickSharp.Coders.Lossy
{
    /// <summary>Port of coders/jpeg.c on top of managed decoder and encoder.</summary>
    internal sealed partial class JpegCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["JPEG", "JPG", "JPE", "JFIF", "PJPEG"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 107) throw new MagickException("insufficient image data in file");
            using JpegDecoder decoder = new(data);
            decoder.ReadHeader();
            Image image = Decode(decoder, settings);
            try
            {
                SetAttributes(decoder, data.Span, image.Attributes, settings);
                return [image];
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static Image Decode(JpegDecoder decoder, MagickSettings settings)
        {
            if (decoder.Components.Count is 2 or > 4) throw new MagickException("image type not supported");
            if (decoder.ColorSpace == JpegColorSpace.YCbCr && settings.Option("colorspace") is { } wanted
                && wanted.Contains("YCbCr", StringComparison.OrdinalIgnoreCase)) decoder.OutputSpace = JpegColorSpace.YCbCr;
            if (decoder.OutputSpace != JpegColorSpace.YCbCr && settings.Option("jpeg:size") is { } size) decoder.SetScale(Scale(decoder, size));
            if (settings.Option("jpeg:fancy-upsampling") is { } fancy) decoder.FancyUpsampling = IsTrue(fancy);
            if (settings.Option("jpeg:block-smoothing") is { } smoothing) decoder.BlockSmoothing = IsTrue(smoothing);
            decoder.DctMethod = DctMethod(settings, JpegDctMethod.Slow);
            CodecSimd.CheckPixelCount(decoder.Width, decoder.Height, long.MaxValue, decoder.Components.Count);
            Image image = new(decoder.Width, decoder.Height, decoder.OutputSpace switch
            {
                JpegColorSpace.Grayscale => Colorspace.Gray,
                JpegColorSpace.Cmyk => Colorspace.CMYK,
                JpegColorSpace.YCbCr => Colorspace.YCbCr,
                _ => Colorspace.sRGB,
            }, clear: false);
            try
            {
                decoder.Decode((d, from, to) =>
                {
                    int n = image.Stride;
                    byte[] rented = ArrayPool<byte>.Shared.Rent(n);
                    Span<byte> bytes = rented.AsSpan(0, n);
                    JpegDecoder.RowReader reader = new(d);
                    try
                    {
                        for (int y = from; y < to; y++)
                        {
                            reader.Read(y, bytes);
                            // CMYK is stored inverted.
                            if (image.ColorChannels == 4) CodecSimd.Invert(bytes);
                            CodecSimd.BytesToQuanta(bytes, image.MutableRow(y));
                        }
                    }
                    finally
                    {
                        reader.Dispose();
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                });
                if (settings.Option("jpeg:colors") is { } colors) ReduceColors(image, colors);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static void ReduceColors(Image image, string option)
        {
            int n = image.Channels, w = image.Width, p = 0;
            byte[] samples = new byte[checked(image.Stride * image.Height)];
            for (int y = 0; y < image.Height; y++) CodecSimd.QuantaToBytes(image.Row(y), samples.AsSpan(y * image.Stride, image.Stride));
            if (n == 4) CodecSimd.Invert(samples);
            JpegColorQuantizer q = new();
            byte[] indices = q.Quantize(samples, w, image.Height, n, (int)Geometry.ReadDouble(option, ref p));
            float[] palette = new float[q.Count * n];
            for (int i = 0; i < palette.Length; i++) palette[i] = Quantum.FromByte((byte)(n == 4 ? ~q.Palette[i % n][i / n] : q.Palette[i % n][i / n]));
            for (int y = 0; y < image.Height; y++)
            {
                Span<float> d = image.MutableRow(y);
                ReadOnlySpan<byte> s = indices.AsSpan(y * w, w);
                for (int x = 0; x < s.Length; x++) palette.AsSpan(s[x] * n, n).CopyTo(d[(x * n)..]);
            }
            if (n == 4) return;
            ImageAttributes a = image.Attributes;
            a.StorageClass = StorageClass.Pseudo;
            a.Colormap = new PixelColor[q.Count];
            for (int i = 0; i < q.Count; i++)
                a.Colormap[i] = new(palette[i * n], palette[i * n + (n == 3 ? 1 : 0)], palette[i * n + (n == 3 ? 2 : 0)]);
        }

        private static JpegDctMethod DctMethod(MagickSettings settings, JpegDctMethod standard)
            => settings.Option("jpeg:dct-method")?.ToLowerInvariant() switch
            {
                "ifast" or "fastest" => JpegDctMethod.Fast,
                "float" => JpegDctMethod.Float,
                null => standard,
                _ => JpegDctMethod.Slow,
            };

        internal static bool IsTrue(string? option) => option?.ToLowerInvariant() is "true" or "on" or "yes" or "1";

        /// <summary>The smallest scale in eighths, up to twice the size, whose output covers the size hint.</summary>
        private static int Scale(JpegDecoder d, string size)
        {
            GeometryFlags f = Geometry.Parse(size, out GeometryInfo g);
            double sigma = (f & GeometryFlags.Sigma) == 0 ? g.Rho : g.Sigma, scale = 1;
            if (g.Rho > 0) scale = d.ImageWidth / g.Rho;
            if (sigma > 0) scale = Math.Min(scale, d.ImageHeight / sigma);
            return (int)Math.Clamp(Math.Ceiling(Math.Min(8 / scale, 16) - 1e-12), 1, 16);
        }

        private static void SetAttributes(JpegDecoder d, ReadOnlySpan<byte> data, ImageAttributes a, MagickSettings settings)
        {
            a.Depth = 8;
            a.Compression = "JPEG";
            a.Interlace = d.Progressive ? Interlace.JPEG : Interlace.None;
            if (d.SawJfif)
            {
                a.Units = d.DensityUnit switch
                {
                    1 => ResolutionUnits.PixelsPerInch,
                    2 => ResolutionUnits.PixelsPerCentimeter,
                    _ => a.Units,
                };
                bool aspect = d.DensityUnit == 0 && (d.DensityX, d.DensityY) is (1, 1) or (3, 2) or (4, 3) or (16, 9) or (16, 10);
                if (!aspect)
                {
                    if (d.DensityX != 0) a.ResolutionX = d.DensityX;
                    if (d.DensityY != 0) a.ResolutionY = d.DensityY;
                }
            }
            a.Quality = EstimateQuality(d.QuantTable(0), d.QuantTable(1), d.QuantTable(2), d.QuantTable(3));
            a.Properties["jpeg:sampling-factor"] = string.Join(',', d.Components.Select(c => $"{c.H}x{c.V}"));
            a.Properties["jpeg:colorspace"] = ((int)d.OutputSpace).ToString();
            if (d.Arithmetic) a.Properties["jpeg:arithmetic-coding"] = "true";
            ReadProfiles(d, data, a, settings);
        }

        private static void ReadProfiles(JpegDecoder d, ReadOnlySpan<byte> data, ImageAttributes a, MagickSettings settings)
        {
            string skip = settings.Option("profile:skip") ?? "";
            bool Skipped(string name) => skip.Split(',').Contains(name, StringComparer.OrdinalIgnoreCase);
            using MemoryStream comment = new(), icc = new(), photoshop = new();
            foreach ((int marker, int offset, int length) in d.Segments)
            {
                ReadOnlySpan<byte> s = data.Slice(offset, length);
                switch (marker)
                {
                    case 0xFE: comment.Write(s); break;
                    case 0xE1 when !Skipped("APP"):
                        if (s.StartsWith("http://ns.adobe.com/xap/1.0/"u8))
                        {
                            int nul = s.IndexOf((byte)0);
                            if (nul >= 0) ProfileReader.Set(a, "xmp", s[(nul + 1)..].ToArray());
                        }
                        else ProfileReader.Set(a, "app1", s.ToArray());
                        break;
                    case 0xE2:
                        if (length > 14 && s.StartsWith("ICC_PROFILE\0"u8) && !Skipped("ICC")) icc.Write(s[14..]);
                        break;
                    case 0xED:
                        if (length > 25 && s.StartsWith("Photoshop "u8) && !Skipped("IPTC")) photoshop.Write(s[14..]);
                        break;
                    case >= 0xE3 and <= 0xEF when !Skipped("APP"):
                    {
                        string name = $"APP{marker - 0xE0}";
                        byte[] before = a.Profiles.GetValueOrDefault(name, []);
                        a.Profiles[name] = [.. before, .. s];
                        break;
                    }
                }
            }
            if (comment.Length > 0) a.Properties["comment"] = ProfileReader.Text(comment.ToArray());
            if (icc.Length > 0) ProfileReader.Set(a, "icc", icc.ToArray());
            if (photoshop.Length > 0) ProfileReader.Set(a, "8bim", photoshop.ToArray());
        }

        private static int EstimateQuality(ReadOnlySpan<ushort> t0, ReadOnlySpan<ushort> t1, ReadOnlySpan<ushort> t2, ReadOnlySpan<ushort> t3)
        {
            if (t0.IsEmpty) return 0;
            int sum = 0;
            foreach (ushort v in t0) sum += v;
            foreach (ushort v in t1) sum += v;
            foreach (ushort v in t2) sum += v;
            foreach (ushort v in t3) sum += v;
            // The C code indexes the natural-order table.
            int value = t0[2] + t0[53] + (t1.IsEmpty ? 0 : t1[0] + t1[63]);
            ReadOnlySpan<short> hash = t1.IsEmpty ? GrayHash : ColorHash;
            ReadOnlySpan<ushort> sums = t1.IsEmpty ? GraySums : ColorSums;
            for (int i = 0; i < 100; i++)
            {
                if (value < hash[i] && sum < sums[i]) continue;
                return value <= hash[i] && sum <= sums[i] || i >= 50 ? i + 1 : 0;
            }
            return 0;
        }

        private static ReadOnlySpan<short> ColorHash =>
        [
            1020, 1015, 932, 848, 780, 735, 702, 679, 660, 645, 632, 623, 613, 607, 600, 594, 589, 585, 581, 571,
            555, 542, 529, 514, 494, 474, 457, 439, 424, 410, 397, 386, 373, 364, 351, 341, 334, 324, 317, 309,
            299, 294, 287, 279, 274, 267, 262, 257, 251, 247, 243, 237, 232, 227, 222, 217, 213, 207, 202, 198,
            192, 188, 183, 177, 173, 168, 163, 157, 153, 148, 143, 139, 132, 128, 125, 119, 115, 108, 104, 99,
            94, 90, 84, 79, 74, 70, 64, 59, 55, 49, 45, 40, 34, 30, 25, 20, 15, 11, 6, 4,
            0,
        ];
        private static ReadOnlySpan<ushort> ColorSums =>
        [
            32640, 32635, 32266, 31495, 30665, 29804, 29146, 28599, 28104, 27670, 27225, 26725, 26210, 25716, 25240, 24789, 24373, 23946, 23572, 22846,
            21801, 20842, 19949, 19121, 18386, 17651, 16998, 16349, 15800, 15247, 14783, 14321, 13859, 13535, 13081, 12702, 12423, 12056, 11779, 11513,
            11135, 10955, 10676, 10392, 10208, 9928, 9747, 9564, 9369, 9193, 9017, 8822, 8639, 8458, 8270, 8084, 7896, 7710, 7527, 7347,
            7156, 6977, 6788, 6607, 6422, 6236, 6054, 5867, 5684, 5495, 5305, 5128, 4945, 4751, 4638, 4442, 4248, 4065, 3888, 3698,
            3509, 3326, 3139, 2957, 2775, 2586, 2405, 2216, 2037, 1846, 1666, 1483, 1297, 1109, 927, 735, 554, 375, 201, 128,
            0,
        ];
        private static ReadOnlySpan<short> GrayHash =>
        [
            510, 505, 422, 380, 355, 338, 326, 318, 311, 305, 300, 297, 293, 291, 288, 286, 284, 283, 281, 280,
            279, 278, 277, 273, 262, 251, 243, 233, 225, 218, 211, 205, 198, 193, 186, 181, 177, 172, 168, 164,
            158, 156, 152, 148, 145, 142, 139, 136, 133, 131, 129, 126, 123, 120, 118, 115, 113, 110, 107, 105,
            102, 100, 97, 94, 92, 89, 87, 83, 81, 79, 76, 74, 70, 68, 66, 63, 61, 57, 55, 52,
            50, 48, 44, 42, 39, 37, 34, 31, 29, 26, 24, 21, 18, 16, 13, 11, 8, 6, 3, 2,
            0,
        ];
        private static ReadOnlySpan<ushort> GraySums =>
        [
            16320, 16315, 15946, 15277, 14655, 14073, 13623, 13230, 12859, 12560, 12240, 11861, 11456, 11081, 10714, 10360, 10027, 9679, 9368, 9056,
            8680, 8331, 7995, 7668, 7376, 7084, 6823, 6562, 6345, 6125, 5939, 5756, 5571, 5421, 5240, 5086, 4976, 4829, 4719, 4616,
            4463, 4393, 4280, 4166, 4092, 3980, 3909, 3835, 3755, 3688, 3621, 3541, 3467, 3396, 3323, 3247, 3170, 3096, 3021, 2952,
            2874, 2804, 2727, 2657, 2583, 2509, 2437, 2362, 2290, 2211, 2136, 2068, 1996, 1915, 1858, 1773, 1692, 1620, 1552, 1477,
            1398, 1326, 1251, 1179, 1109, 1031, 961, 884, 814, 736, 667, 592, 518, 441, 369, 292, 221, 151, 86, 64,
            0,
        ];
    }
}
