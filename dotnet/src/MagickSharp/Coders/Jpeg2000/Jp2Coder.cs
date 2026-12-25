using System.Buffers;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Jpeg2000;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterJpeg2000(List<IImageCoder> coders) => coders.Add(new Jp2Coder());
    }
}

namespace MagickSharp.Coders.Jpeg2000
{
    /// <summary>Port of coders/jp2.c on top of a managed port of OpenJPEG.</summary>
    internal sealed partial class Jp2Coder : IImageCoder
    {
        /// <summary>MaxPixelChannels of the original.</summary>
        private const int MaxComponents = 64;

        public IReadOnlyList<string> Formats { get; } = ["JP2", "J2C", "J2K", "JPM", "JPT", "JPC"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> header) => header.Length >= 16 && (IsCodestream(header) || IsFile(header));
        public string Name(ReadOnlySpan<byte> header) => IsCodestream(header) ? "J2C" : "JP2";

        private static bool IsCodestream(ReadOnlySpan<byte> s) => s.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x4F, 0xFF, 0x51]);

        private static bool IsFile(ReadOnlySpan<byte> s) => s.StartsWith((ReadOnlySpan<byte>)[0x0D, 0x0A, 0x87, 0x0A])
            || s.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A]);

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 16) throw new MagickException("insufficient image data in file");
            ReadOnlySpan<byte> magic = data.Span[..16];
            // The original asks the library for a decoder of the JPIP format, which it does not have.
            if (format == "JPT" || !IsCodestream(magic) && !IsFile(magic)) throw new MagickException("unable to manage JP2 stream");
            int reduce = Integer("jp2:reduce-factor"), layers = Integer("jp2:quality-layers");

            Jp2Reader? boxes = IsCodestream(magic) ? null : new Jp2Reader(data, reduce, layers);
            J2kReader reader;
            if (boxes is null)
            {
                reader = new J2kReader(data, 0, reduce, layers);
                reader.ReadHeader();
            }
            else reader = boxes.ReadHeader();
            J2kImage source = reader.Output;
            try
            {
                Rect area = Area(settings);
                J2kComponent first = source.Components[0];
                if (area.Width != 0 && area.Height != 0) reader.SetDecodeArea(area.X, area.Y, area.X + area.Width, area.Y + area.Height);
                else reader.SetDecodeArea(0, 0, (int)Math.Min(first.W, int.MaxValue), (int)Math.Min(first.H, int.MaxValue));
                if (source.Components.Length >= MaxComponents) throw new MagickException("improper image header");
                foreach (J2kComponent c in source.Components)
                    CodecSimd.CheckPixelCount(Math.Max(c.W, 1), Math.Max(c.H, 1), data.Length, 4 * source.Components.Length);
                bool single = settings.FirstScene is > 0;
                if (single) reader.DecodeSingleTile(settings.FirstScene!.Value - 1);
                else reader.Decode();
                boxes?.ApplyColors(source);
                if (!single) boxes?.ReadTrailer(reader.Position);
                if (reader.SkippedTransform)
                    settings.Session.Error($"Number of components ({source.Components.Length}) is inconsistent with a MCT. Skip the MCT step.");
                Image image = Convert(source, settings);
                return single ? [image, image.Clone()] : [image];
            }
            finally
            {
                source.Release();
            }

            int Integer(string key) => settings.Option(key) is { } text ? OptionParser.Integer(text) : 0;
        }

        /// <summary>The part of the image that -size or -extract asks for.</summary>
        private static Rect Area(MagickSettings settings)
        {
            Rect r = default;
            if (settings.Size is { } size)
            {
                Geometry.ParseRect(size, ref r);
                (r.X, r.Y) = (0, 0);
            }
            Rect e = default;
            if (settings.Option("extract") is { } extract && (Geometry.ParseRect(extract, ref e) & (GeometryFlags.X | GeometryFlags.Y)) != 0) r = e;
            return r;
        }

        private static Image Convert(J2kImage source, MagickSettings settings)
        {
            J2kComponent[] all = source.Components;
            J2kComponent a = all[0];
            if (all.Length >= MaxComponents) throw new MagickException("improper image header");
            foreach (J2kComponent c in all)
                if (c.Precision != a.Precision || c.Signed != a.Signed || c.Data is null) throw Irregular();
            Colorspace space = all.Length == 1 || source.ColorSpace == J2kColorSpace.Gray ? Colorspace.Gray
                : source.ColorSpace == J2kColorSpace.Sycc ? Colorspace.Rec601YCbCr : Colorspace.sRGB;
            int alpha = all.Length switch
            {
                1 => a.Alpha != 0 ? 0 : -1,
                2 => HasAlpha(all[1], settings) ? 1 : -1,
                > 3 => HasAlpha(all[3], settings) ? 3 : -1,
                _ => -1,
            };
            int width = checked((int)a.W), height = checked((int)a.H);
            CodecSimd.CheckPixelCount(width, height, long.MaxValue, 4 * all.Length);
            foreach (J2kComponent c in all)
            {
                // The indices grow with the coordinates, so that the last one decides.
                long last = (long)((height - 1) / (int)c.Dy) * (width + width % (int)c.Dx) / (int)c.Dx + (width - 1) / (int)c.Dx;
                if (last >= (long)c.W * c.H) throw Irregular();
            }
            Image image = new(width, height, space, alpha >= 0, clear: false);
            try
            {
                if (all.Length > 3 && all.Length - 3 - (alpha >= 0 ? 1 : 0) is > 0 and int meta) image.SetMetaChannels(meta);
                image.Attributes.Depth = a.Precision;
                image.Attributes.Compression = "JPEG2000";
                if (source.IccProfile is { Length: > 0 } profile) ProfileReader.Set(image.Attributes, "icc", profile);
                RowParallel.ForRange(height, 2L * width * all.Length, (from, to) => ConvertRows(all, image, alpha, from, to));
                image.IsTainted = false;
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }

            static MagickException Irregular() => new("irregular channel geometry not supported");
        }

        /// <summary>JP2ComponentHasAlpha().</summary>
        private static bool HasAlpha(J2kComponent c, MagickSettings settings)
            => c.Alpha != 0 || settings.Option("jp2:assume-alpha")?.ToLowerInvariant() is "true" or "on" or "yes" or "1";

        private static void ConvertRows(J2kComponent[] all, Image image, int alpha, int from, int to)
        {
            int width = image.Width, n = image.Channels, colors = image.ColorChannels;
            float[] rented = ArrayPool<float>.Shared.Rent(4 * width);
            Span<float> scratch = rented;
            double scale = 65535.0 / ((1ul << all[0].Precision) - 1);
            int offset = all[0].Signed ? 1 << all[0].Precision - 1 : 0;
            try
            {
                for (int y = from; y < to; y++)
                {
                    Span<float> row = image.MutableRow(y);
                    if (all.Length == 3 && n == 3)
                    {
                        Span<float> r = scratch[..width], g = scratch.Slice(width, width), b = scratch.Slice(2 * width, width);
                        ConvertRow(all[0], y, r, scale, offset);
                        ConvertRow(all[1], y, g, scale, offset);
                        ConvertRow(all[2], y, b, scale, offset);
                        for (int x = 0; x < r.Length; x++, row = row[3..]) (row[2], row[0], row[1]) = (b[x], r[x], g[x]);
                        continue;
                    }
                    for (int c = 0; c < all.Length; c++)
                    {
                        if (n == 1 && c < 3)
                        {
                            // All colours go to the gray channel, the last one wins.
                            if (c == Math.Min(all.Length, 3) - 1) ConvertRow(all[c], y, row, scale, offset);
                            continue;
                        }
                        if (c >= 3 && c != alpha)
                        {
                            ConvertRow(all[c], y, image.MutableMetaRow(c - 3 - (alpha >= 0 ? 1 : 0), y), scale, offset);
                            continue;
                        }
                        Span<float> samples = scratch[..width];
                        ConvertRow(all[c], y, samples, scale, offset);
                        if (c == alpha) Spread(samples, row[(n - 1)..], n);
                        if (c == alpha && c > 0) continue;
                        if (colors == 1) Spread(samples, row, n);
                        else
                        {
                            Spread(samples, row[c..], n);
                            if (all.Length != 2 || c != 0) continue;
                            Spread(samples, row[1..], n);
                            Spread(samples, row[2..], n);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(rented);
            }

            static void Spread(ReadOnlySpan<float> samples, Span<float> row, int n)
            {
                for (int x = 0, i = 0; x < samples.Length; x++, i += n) row[i] = samples[x];
            }
        }

        private static void ConvertRow(J2kComponent c, int y, Span<float> row, double scale, int offset)
        {
            ReadOnlySpan<int> data = c.Data;
            int dx = (int)c.Dx, width = row.Length;
            long start = (long)(y / (int)c.Dy) * (width + width % dx) / dx;
            data = data[(int)start..];
            if (dx > 1)
            {
                for (int x = 0; x < row.Length; x++) row[x] = (float)(scale * ((long)data[x / dx] + offset));
                return;
            }
            data = data[..width];
            if (scale == (int)scale && c.Precision <= 16)
            {
                // The products are exact in single precision, too.
                Vector256<float> factor = Vector256.Create((float)scale);
                Vector256<int> add = Vector256.Create(offset);
                for (; row.Length >= 8; row = row[8..], data = data[8..])
                    (Vector256.ConvertToSingle(Vector256.Create(data) + add) * factor).CopyTo(row);
            }
            else if (c.Precision < 31)
            {
                Vector256<double> factor = Vector256.Create(scale);
                Vector256<int> add = Vector256.Create(offset);
                for (; row.Length >= 8; row = row[8..], data = data[8..])
                {
                    Vector256<int> v = Vector256.Create(data) + add;
                    Vector256.Narrow(Vector256.ConvertToDouble(Vector256.WidenLower(v)) * factor,
                        Vector256.ConvertToDouble(Vector256.WidenUpper(v)) * factor).CopyTo(row);
                }
            }
            for (int x = 0; x < row.Length; x++) row[x] = (float)(scale * ((long)data[x] + offset));
        }

        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotImplementedException();
    }
}
