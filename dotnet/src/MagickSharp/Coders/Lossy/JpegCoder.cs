using System.Runtime.Intrinsics;
using System.Buffers;
using System.Text;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterJpeg(List<IImageCoder> coders)
        {
            coders.Add(new JpegCoder());
            coders.Add(new MpoCoder());
        }
    }
}

namespace MagickSharp.Coders.Lossy
{
    /// <summary>Port of coders/jpeg.c on top of managed decoder and encoder.</summary>
    internal sealed partial class JpegCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["JPEG", "JPG", "JPE", "JPS", "PJPEG"];
        public bool TrustsExtension(string format, ReadOnlySpan<byte> header) => false;
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 107) throw new MagickException("insufficient image data in file");
            return [ReadOne(data, settings, out _)];
        }

        /// <param name="header">The length of everything up to the first scan.</param>
        internal static Image ReadOne(ReadOnlyMemory<byte> data, MagickSettings settings, out int header)
        {
            using JpegDecoder decoder = new(data);
            bool skipApp = IsSkipped(settings, "APP");
            // Comments and ICC profiles, APP1 (which may say that there is a gain map), then the others unless skipped; never APP0 and APP14.
            decoder.StrictSegments = 1 << 16 | 1 << 2 | 1 << 1 | (skipApp ? 0 : 0x9FF8) | (IsSkipped(settings, "IPTC") ? 0 : 1 << 13);
            int reported = 0;
            // The messages of libjpeg, too, are followed by the name of the file.
            try { decoder.ReadHeader(); }
            catch (MagickException e)
            {
                Report();
                if (!decoder.Suspended) throw new MagickException(e.Message + Session.NoName);
                settings.Session.Error(e.Message + Session.NoName);
                throw new MagickException("improper image header" + Session.NoName);
            }
            header = Math.Min(decoder.Position, data.Length);
            // Later scans may bring other tables.
            int quality = EstimateQuality(decoder.QuantTable(0), decoder.QuantTable(1), decoder.QuantTable(2), decoder.QuantTable(3));
            Image image;
            try { image = Decode(decoder, data.Span, settings); }
            catch (MagickException e)
            {
                Report();
                throw char.IsUpper(e.Message[0]) ? new MagickException(e.Message + Session.NoName) : e;
            }
            try
            {
                Report();
                // What was decoded before an error remains.
                if (decoder.Failure is { } failure)
                {
                    settings.Session.Error(failure + Session.NoName);
                    if (decoder.IsMultiScan) settings.Session.Error("Improper call to JPEG library in state 203" + Session.NoName);
                }
                image.Attributes.Quality = quality;
                SetAttributes(decoder, data.Span, image.Attributes, settings);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }

            void Report()
            {
                for (; reported < decoder.Warnings.Count; reported++) settings.Session.Warn(decoder.Warnings[reported] + Session.NoName);
            }
        }

        private static Image Decode(JpegDecoder decoder, ReadOnlySpan<byte> data, MagickSettings settings)
        {
            if (decoder.Components.Count is 2 or > 4) throw new MagickException("image type not supported");
            if (decoder.ColorSpace == JpegColorSpace.YCbCr && settings.Option("colorspace") is { } wanted
                && wanted.Contains("YCbCr", StringComparison.OrdinalIgnoreCase)) decoder.OutputSpace = JpegColorSpace.YCbCr;
            if (decoder.OutputSpace != JpegColorSpace.YCbCr && settings.Option("jpeg:size") is { } size) decoder.SetScale(Scale(decoder, size));
            if (settings.Option("jpeg:fancy-upsampling") is { } fancy) decoder.FancyUpsampling = IsTrue(fancy);
            if (settings.Option("jpeg:block-smoothing") is { } smoothing) decoder.BlockSmoothing = IsTrue(smoothing);
            decoder.DctMethod = DctMethod(settings, JpegDctMethod.Slow);
            bool fax = decoder.ColorSpace == JpegColorSpace.YCbCr && IsFax(decoder, data, settings);
            if (fax) decoder.OutputSpace = JpegColorSpace.YCbCr;
            CodecSimd.CheckPixelCount(decoder.Width, decoder.Height, long.MaxValue, decoder.Components.Count);
            Image image = new(decoder.Width, decoder.Height, decoder.OutputSpace switch
            {
                JpegColorSpace.Grayscale => Colorspace.Gray,
                JpegColorSpace.Cmyk => Colorspace.CMYK,
                JpegColorSpace.YCbCr => fax ? Colorspace.Lab : Colorspace.YCbCr,
                _ => Colorspace.sRGB,
            }, clear: false);
            try
            {
                decoder.DecodeOrFail((d, from, to) =>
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
                if (decoder.Failure is not null && decoder.IsMultiScan) image.MutablePixels.Clear();
                if (settings.Option("jpeg:colors") is { } colors) ReduceColors(image, colors);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        /// <summary>Colour facsimile (ITU-T T.42) holds Lab samples where others have YCbCr.</summary>
        private static bool IsFax(JpegDecoder d, ReadOnlySpan<byte> data, MagickSettings settings)
        {
            if (IsSkipped(settings, "IPTC")) return false;
            foreach ((int marker, int offset, int length) in d.Segments)
                if (marker == 0xED && length > 25 && data.Slice(offset, length) is var s && JpegDecoder.IsPhotoshop(s)) return s[14..].StartsWith("G3FAX"u8);
            return false;
        }

        private static bool IsSkipped(MagickSettings settings, string profile)
            => settings.Option("profile:skip") is { } list && Glob.IsMember(profile, list);

        private static void ReduceColors(Image image, string option)
        {
            int n = image.Channels, w = image.Width, p = 0;
            byte[] rented = ArrayPool<byte>.Shared.Rent(checked(image.Stride * image.Height + 1)), numbers = ArrayPool<byte>.Shared.Rent(w * image.Height);
            Span<byte> samples = rented.AsSpan(0, image.Stride * image.Height + 1), indices = numbers.AsSpan(0, w * image.Height);
            for (int y = 0; y < image.Height; y++) CodecSimd.QuantaToBytes(image.Row(y), samples.Slice(y * image.Stride, image.Stride));
            if (n == 4) CodecSimd.Invert(samples);
            JpegColorQuantizer q = new();
            q.Quantize(samples, indices, w, n, (int)Geometry.ReadDouble(option, ref p));
            float[] palette = new float[q.Count * n + 4];
            for (int i = 0; i < q.Count * n; i++) palette[i] = Quantum.FromByte((byte)(n == 4 ? ~q.Palette[i % n][i / n] : q.Palette[i % n][i / n]));
            for (int y = 0; y < image.Height; y++)
            {
                Span<float> d = image.MutableRow(y);
                ReadOnlySpan<byte> s = indices.Slice(y * w, w);
                int x = 0;
                // Four samples at a time; what is too much is overwritten by the next pixel.
                for (; d.Length >= 4 && x < s.Length; x++, d = d[n..]) Vector128.Create(palette.AsSpan(s[x] * n, 4)).CopyTo(d);
                for (; x < s.Length; x++, d = d[n..]) palette.AsSpan(s[x] * n, n).CopyTo(d);
            }
            ArrayPool<byte>.Shared.Return(rented);
            ArrayPool<byte>.Shared.Return(numbers);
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
            if (a.Colormap is null && d.OutputSpace == JpegColorSpace.Grayscale)
            {
                // The original keeps gray files as indices into a ramp.
                a.StorageClass = StorageClass.Pseudo;
                a.Colormap = new PixelColor[256];
                for (int i = 0; i < 256; i++) a.Colormap[i] = new(Quantum.FromByte((byte)i), Quantum.FromByte((byte)i), Quantum.FromByte((byte)i), Colorspace: Colorspace.Gray);
            }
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
            a.Properties["jpeg:sampling-factor"] = string.Join(',', d.Components.Select(c => $"{c.H}x{c.V}"));
            a.Properties["jpeg:colorspace"] = ((int)d.OutputSpace).ToString();
            if (d.Arithmetic) a.Properties["jpeg:arithmetic-coding"] = "true";
            ReadProfiles(d, data, a, settings);
        }

        private static void ReadProfiles(JpegDecoder d, ReadOnlySpan<byte> data, ImageAttributes a, MagickSettings settings)
        {
            bool skipApp = IsSkipped(settings, "APP"), skipIcc = IsSkipped(settings, "ICC"), skipIptc = IsSkipped(settings, "IPTC");
            ReadOnlySpan<byte> space = "http://ns.adobe.com/xap/1.0/"u8;
            using MemoryStream comment = new(), icc = new(), photoshop = new();
            for (int i = 0; i < d.Segments.Count; i++)
            {
                // Comments and profiles behind the first scan replace those before it.
                if (i == d.HeaderSegments) Attach();
                (int marker, int offset, int length) = d.Segments[i];
                ReadOnlySpan<byte> s = data.Slice(offset, length);
                switch (marker)
                {
                    case 0xFE: comment.Write(s); break;
                    case 0xE1 when !skipApp:
                        if (length > space.Length && Ascii.EqualsIgnoreCase(s[..space.Length], space))
                        {
                            int nul = s.IndexOf((byte)0);
                            if (nul >= 0 && nul + 1 < length) ProfileReader.Set(a, "xmp", s[(nul + 1)..].ToArray());
                        }
                        else ProfileReader.Set(a, "app1", s.ToArray());
                        break;
                    case 0xE2:
                        if (length <= 14 || skipIcc) break;
                        if (Ascii.EqualsIgnoreCase(Head(s[..12]), "ICC_PROFILE"u8)) icc.Write(s[14..]);
                        // The start of the index of a multi-picture file is cut off here, too.
                        else if (Ascii.EqualsIgnoreCase(Head(s[..12]), "MPF"u8)) a.Profiles["mpf"] = s[12..].ToArray();
                        break;
                    case 0xED:
                        if (length > 25 && JpegDecoder.IsPhotoshop(s) && !skipIptc) photoshop.Write(s[14..]);
                        break;
                    case >= 0xE3 and <= 0xEF when !skipApp && i < d.HeaderSegments:
                    {
                        string name = $"APP{marker - 0xE0}";
                        byte[] before = a.Profiles.GetValueOrDefault(name, []);
                        a.Profiles[name] = [.. before, .. s];
                        break;
                    }
                }
            }
            Attach();

            void Attach()
            {
                if (comment.Length > 0) a.Properties["comment"] = ProfileReader.Text(comment.ToArray());
                if (icc.Length > 0) ProfileReader.Set(a, "icc", icc.ToArray());
                if (photoshop.Length > 0) ProfileReader.Set(a, "8bim", photoshop.ToArray());
                comment.SetLength(0);
                icc.SetLength(0);
                photoshop.SetLength(0);
            }

            static ReadOnlySpan<byte> Head(ReadOnlySpan<byte> s) => s.IndexOf((byte)0) is >= 0 and int nul ? s[..nul] : s;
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

    /// <summary>
    /// Multi-picture files: JPEG images one after the other, of which the first has an index (MPF). Like the original, this
    /// goes by the signatures of the images rather than by the index.
    /// </summary>
    internal sealed class MpoCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["MPO"];
        public bool CanWrite => false;
        // JpegCoder claims the data; only the name of the file or a prefix tells the difference.
        public bool Matches(ReadOnlySpan<byte> header) => false;

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 107) throw new MagickException("insufficient image data in file");
            List<Image> images = [JpegCoder.ReadOne(data, settings, out int offset)];
            if (!images[0].Attributes.Profiles.ContainsKey("mpf")) return images;
            try
            {
                while (NextImage(data.Span[offset..]) is >= 0 and int skip)
                {
                    offset += skip;
                    images.Add(JpegCoder.ReadOne(data[offset..], settings, out int header));
                    offset += header;
                }
                return images;
            }
            catch (MagickException e) when (settings.Session.CollectsErrors)
            {
                // The images before the damaged one remain.
                settings.Session.Error(e.Message);
                return images;
            }
            catch
            {
                foreach (Image i in images) i.Dispose();
                throw;
            }
        }

        private static int NextImage(ReadOnlySpan<byte> d)
        {
            for (int at = 0; ; at++)
            {
                int i = d[at..].IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
                if (i < 0 || (at += i) + 3 >= d.Length) return -1;
                if (d[at + 3] is 0xE0 or 0xE1) return at;
            }
        }

        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
    }
}
