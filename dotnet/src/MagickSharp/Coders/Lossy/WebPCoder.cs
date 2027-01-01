using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterWebP(List<IImageCoder> coders) => coders.Add(new WebPCoder());
    }
}

namespace MagickSharp.Coders.Lossy
{
    /// <summary>Port of coders/webp.c on top of managed VP8 and VP8L codecs.</summary>
    internal sealed partial class WebPCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["WEBP"];
        public bool CanWrite => true;

        public bool Matches(ReadOnlySpan<byte> header)
            => header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..].StartsWith("WEBP"u8);

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 12) throw CoderSupport.Truncated();
            if (!Matches(data.Span)) throw CoderSupport.Corrupt("not a WebP file");
            long length = BinaryPrimitives.ReadUInt32LittleEndian(data.Span[4..]) + 8L;
            if (length < 12) throw CoderSupport.Corrupt("RIFF size");
            if (length > data.Length)
            {
                // Some writers count the header twice.
                if (length - data.Length is not (12 or 20)) throw CoderSupport.Truncated();
                byte[] copy = data.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(4), (uint)data.Length - 8);
                data = copy;
                length = data.Length;
            }
            data = data[..(int)length];

            List<Image> images = [];
            try
            {
                Dictionary<uint, ReadOnlyMemory<byte>> chunks;
                int flags;
                if (WebPContainer.TryReadExtended(data.Span, out int features, out int width, out int height)
                    && (features & WebPContainer.Animated) != 0)
                {
                    List<WebPContainer.Frame> frames = WebPContainer.ReadFrames(data, width, height);
                    chunks = WebPContainer.ReadChunks(data, out flags);
                    foreach (WebPContainer.Frame f in frames) images.Add(ReadFrame(f, width, height, images.Count == 0, data.Length));
                    if (chunks.TryGetValue(WebPContainer.Tag("ANIM"u8), out ReadOnlyMemory<byte> anim) && anim.Length >= 6)
                        images[0].Attributes.Iterations = BinaryPrimitives.ReadUInt16LittleEndian(anim.Span[4..]);
                    // CloneImageProperties(): later frames begin with what the first has.
                    ImageAttributes first = images[0].Attributes;
                    foreach (Image image in images)
                    {
                        image.Attributes.Iterations = first.Iterations;
                        if (first.Quality != 0) image.Attributes.Quality = first.Quality;
                    }
                }
                else
                {
                    WebPContainer.Picture picture = WebPContainer.ReadPicture(data, true);
                    images.Add(Decode(picture, picture.HasAlpha));
                    if (picture.Lossless) images[0].Attributes.Quality = 100;
                    chunks = WebPContainer.ReadChunks(data, out flags);
                }
                foreach (Image image in images)
                {
                    AddProfile("icc", "ICCP"u8);
                    AddProfile("exif", "EXIF"u8);
                    AddProfile("xmp", "XMP "u8);

                    void AddProfile(string name, ReadOnlySpan<byte> tag)
                    {
                        if (chunks.TryGetValue(WebPContainer.Tag(tag), out ReadOnlyMemory<byte> value) && value.Length > 0)
                            ProfileReader.Set(image.Attributes, name, value.ToArray());
                    }
                }
                return images;
            }
            catch
            {
                foreach (Image image in images) image.Dispose();
                throw;
            }
        }

        private static Image ReadFrame(WebPContainer.Frame f, int canvasWidth, int canvasHeight, bool first, int length)
        {
            WebPContainer.Picture p = f.Picture;
            bool whole = !first || (p.Width == canvasWidth && p.Height == canvasHeight);
            Image image = Decode(p, p.HasAlpha || !whole);
            if (!whole)
            {
                // The first frame is extended to the canvas; later ones keep their place in the page geometry.
                using Image part = image;
                // A few bytes may announce any canvas; one with 4000 pixels to the byte is still believed.
                if ((long)canvasWidth * canvasHeight > (4L << 20) + 4096L * length) throw CoderSupport.Corrupt("canvas size");
                image = new Image(canvasWidth, canvasHeight, Colorspace.sRGB, true);
                for (int y = 0; y < part.Height; y++) part.Row(y).CopyTo(image.MutableRow(y + f.Y)[(f.X * image.Channels)..]);
                image.Attributes.Depth = 8;
            }
            ImageAttributes a = image.Attributes;
            if (p.Lossless && f.Picture.Alpha.IsEmpty) a.Quality = 100;
            a.Page = first ? new Rect(0, 0, canvasWidth, canvasHeight) : new Rect(f.X, f.Y, canvasWidth, canvasHeight);
            a.TicksPerSecond = 1000;
            a.Delay = f.Duration;
            a.Dispose = f.DisposeToBackground ? DisposeMethod.Background : DisposeMethod.None;
            a.Properties["webp:mux-blend"] = f.Blend ? "AtopBackgroundAlphaBlend" : "AtopPreviousAlphaBlend";
            return image;
        }

        private static Image Decode(WebPContainer.Picture p, bool alpha)
        {
            Image? image = null;
            try
            {
                if (p.Lossless) DecodeLossless(p, alpha, ref image);
                else DecodeLossy(p, alpha, ref image);
                image!.Attributes.Depth = 8;
                return image;
            }
            catch
            {
                image?.Dispose();
                throw;
            }
        }

        /// <summary>Decodes a WebP file of a known size to interleaved RGB or RGBA bytes, with the checks and messages of libtiff.</summary>
        internal static void DecodeBytes(ReadOnlyMemory<byte> data, int width, int height, int channels, Span<byte> target)
        {
            WebPContainer.Picture p;
            try { p = WebPContainer.ReadPicture(data, true, true); }
            catch (MagickException) { throw Bad("WebPGetInfo() failed."); }
            if (p.Width != width || p.Height != height) throw Bad($"WebP blob dimension is {p.Width}x{p.Height}. Expected {width}x{height}.");
            if (p.HasAlpha && channels < 4) throw Bad($"WebP blob band count is 4. Expected {channels}.");
            if (target.Length < (long)width * height * channels) throw Bad("Fractional scanlines cannot be read.");
            Image decoded;
            try { decoded = Decode(p, channels == 4); }
            catch (MagickException e) { throw Bad((p.Lossless ? p.Short : e.Message == CoderSupport.Truncated().Message && !e.Data.Contains(Vp8Decoder.ModesEnded)) ? "Unable to decode WebP data.." : "Unrecognized error.."); }
            using Image image = decoded;
            byte[] row = ArrayPool<byte>.Shared.Rent(image.Stride);
            for (int y = 0; y < height; y++)
            {
                CodecSimd.QuantaToBytes(image.Row(y), row.AsSpan(0, image.Stride));
                row.AsSpan(0, image.Stride).CopyTo(target[(y * image.Stride)..]);
            }
            ArrayPool<byte>.Shared.Return(row);

            static MagickException Bad(string text) => new($"{text} `WebPDecode'");
        }

        private static void DecodeLossless(WebPContainer.Picture p, bool alpha, ref Image? result)
        {
            using Vp8LDecoder decoder = new(p.Data);
            decoder.ReadHeader();
            Image? image = null;
            byte[] bytes = [];
            try
            {
                decoder.Decode((y, rows, argb) =>
                {
                    // Not before the first rows are there: the header alone may promise anything.
                    image ??= new Image(p.Width, p.Height, Colorspace.sRGB, alpha, clear: false);
                    int stride = image.Stride;
                    if (bytes.Length == 0) bytes = ArrayPool<byte>.Shared.Rent(stride + 16);
                    for (int i = 0; i < rows; i++)
                    {
                        Unpack(argb.Slice(i * p.Width, p.Width), alpha, bytes);
                        CodecSimd.BytesToQuanta(bytes.AsSpan(0, stride), image.MutableRow(y + i));
                    }
                });
            }
            finally
            {
                result = image;
                if (bytes.Length > 0) ArrayPool<byte>.Shared.Return(bytes);
            }
        }

        /// <summary>0xAARRGGBB to bytes. The target needs 16 spare bytes.</summary>
        private static void Unpack(ReadOnlySpan<uint> argb, bool alpha, Span<byte> target)
        {
            int x = 0, channels = alpha ? 4 : 3;
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<byte> order = alpha ? Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15)
                    : Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 255, 255, 255, 255);
                for (; x <= argb.Length - 4; x += 4)
                    Vector128.Shuffle(Vector128.Create(argb.Slice(x, 4)).AsByte(), order).CopyTo(target.Slice(x * channels, 16));
            }
            for (; x < argb.Length; x++)
            {
                uint v = argb[x];
                int at = x * channels;
                (target[at], target[at + 1], target[at + 2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
                if (alpha) target[at + 3] = (byte)(v >> 24);
            }
        }

        private static void DecodeLossy(WebPContainer.Picture p, bool alpha, ref Image? result)
        {
            using Vp8Decoder decoder = new(p.Data);
            decoder.ReadHeader();
            decoder.Decode();
            int width = p.Width;
            byte[]? plane = p.Alpha.IsEmpty ? null : WebPAlpha.Decode(p.Alpha, width, p.Height);
            Image image = result = new Image(width, p.Height, Colorspace.sRGB, alpha, clear: false);
            try
            {
                RowParallel.ForRange(p.Height, width * 6L, (from, to) =>
                {
                    int stride = image.Stride;
                    byte[] scratch = ArrayPool<byte>.Shared.Rent(decoder.ScratchSize + width + stride);
                    Span<byte> opaque = scratch.AsSpan(decoder.ScratchSize, width), bytes = scratch.AsSpan(decoder.ScratchSize + width, stride);
                    opaque.Fill(255);
                    for (int y = from; y < to; y++)
                    {
                        ReadOnlySpan<byte> a = !alpha ? [] : plane == null ? opaque : plane.AsSpan(y * width, width);
                        decoder.ReadRow(y, scratch, a, bytes);
                        CodecSimd.BytesToQuanta(bytes, image.MutableRow(y));
                    }
                    ArrayPool<byte>.Shared.Return(scratch);
                });
            }
            finally
            {
                if (plane != null) ArrayPool<byte>.Shared.Return(plane);
            }
        }
    }
}
