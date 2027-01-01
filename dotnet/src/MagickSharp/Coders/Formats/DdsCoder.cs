using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Microsoft DirectDraw Surface (coders/dds.c): block compression in <see cref="DdsBlocks"/> and <see cref="DdsEncoder"/>.</summary>
internal sealed class DdsCoder : IImageCoder
{
    private const uint AlphaPixels = 1, AlphaOnly = 2, FourCC = 4, RgbPixels = 0x40, Luminance = 0x20000;
    private const uint Dxt1 = 0x31545844, Dxt3 = 0x33545844, Dxt5 = 0x35545844, Dx10 = 0x30315844, Ati2 = 0x32495441, Bc5U = 0x55354342;
    private const uint Mipmap = 0x400000, Texture = 0x1000, Complex = 8, Cubemap = 0x200, Volume = 0x200000;

    private enum Layout { Rgb, Rgba, Alpha, Dxt1, Dxt3, Dxt5, Bc5, Bc7 }

    public IReadOnlyList<string> Formats { get; } = ["DDS", "DXT1", "DXT5"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("DDS "u8);

    private struct Header
    {
        public uint Width, Height, Depth, Mipmaps, Flags, Code, Bits, Red, Green, Blue, Alpha, Caps, Caps2, Extended, ExtendedFlags;

        public readonly bool HasMasks(uint r, uint g, uint b, uint a) => Red == r && Green == g && Blue == b && Alpha == a;
        public readonly bool HasMipmaps => (Caps & Mipmap) != 0 && ((Caps & Texture) != 0 || (Caps2 & Cubemap) != 0);
    }

    private static uint Half(uint v) => v > 1 ? v >> 1 : 1;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> d = data.Span;
        if (d.Length < 128) throw CoderSupport.Corrupt("improper image header");
        Header h = new()
        {
            Height = U32(d, 12), Width = U32(d, 16), Depth = U32(d, 24), Mipmaps = U32(d, 28), Flags = U32(d, 80), Code = U32(d, 84), Bits = U32(d, 88),
            Red = U32(d, 92), Green = U32(d, 96), Blue = U32(d, 100), Alpha = U32(d, 104), Caps = U32(d, 108), Caps2 = U32(d, 112),
        };
        if (U32(d, 4) != 124 || (U32(d, 8) & 0x1007) != 0x1007 || U32(d, 76) != 32 || h.Width == 0 || h.Height == 0)
            throw CoderSupport.Corrupt("improper image header");
        long at = 128;
        bool cube = (h.Caps2 & Cubemap) != 0;
        Layout layout;
        if ((h.Flags & (RgbPixels | Luminance)) != 0 && ((h.Flags & RgbPixels) != 0 || (h.Flags & AlphaOnly) == 0))
            layout = (h.Flags & AlphaPixels) != 0 ? Layout.Rgba : Layout.Rgb;
        else if ((h.Flags & AlphaOnly) != 0) layout = Layout.Alpha;
        else if ((h.Flags & FourCC) != 0)
        {
            if (h.Code == Dx10)
            {
                if (d.Length < 148) throw CoderSupport.Truncated();
                if (U32(d, 132) != 3) throw new MagickException("image type not supported");
                (h.Extended, h.ExtendedFlags) = (U32(d, 128), U32(d, 136));
                if (h.Extended is 29 or 91 or 93) h.Extended = h.Extended == 29 ? 28 : h.Extended == 91 ? 87u : 88;
                cube |= (h.ExtendedFlags & 4) != 0;
                at = 148;
            }
            layout = h.Code switch
            {
                Ati2 or Bc5U => Layout.Bc5, Dxt1 => Layout.Dxt1, Dxt3 => Layout.Dxt3, Dxt5 => Layout.Dxt5,
                Dx10 => h.Extended switch
                {
                    61 or 85 or 88 => Layout.Rgb, 86 or 87 or 28 or 24 => Layout.Rgba, 71 or 72 => Layout.Dxt1, 74 or 75 => Layout.Dxt3,
                    77 or 78 => Layout.Dxt5, 83 => Layout.Bc5, 98 or 99 => Layout.Bc7, _ => throw new MagickException("image type not supported"),
                },
                _ => throw new MagickException("image type not supported"),
            };
        }
        else throw new MagickException("image type not supported");
        if (layout == Layout.Rgb && h.Bits == 16 && !h.HasMasks(0xf800, 0x07e0, 0x001f, 0) || layout == Layout.Alpha && h.Bits != 8)
            throw new MagickException("image type not supported");
        long count = cube ? long.PopCount(h.Caps2 & 0xfc00) : 1;
        if ((h.Caps2 & Volume) != 0 && h.Depth > 0)
        {
            count = h.Depth;
            h.Caps &= ~Mipmap;
        }
        if (count == 0 || count > data.Length) throw CoderSupport.Corrupt("improper image header");
        bool mipmaps = Compositor.IsFalse(settings.Option("dds:skip-mipmaps"));
        List<Image> images = [];
        try
        {
            bool isCut = false;
            for (int n = 0; n < count && !isCut; n++)
            {
                bool alpha = layout is Layout.Rgba or Layout.Alpha or Layout.Dxt3 or Layout.Dxt5 or Layout.Bc7;
                Add(h.Width, h.Height, alpha);
                if (!h.HasMipmaps) continue;
                (uint w, uint v) = (Half(h.Width), Half(h.Height));
                for (int i = 1; i < h.Mipmaps; i++)
                {
                    if (mipmaps) Add(w, v, images[^1].HasAlpha);
                    else at += SurfaceSize(h, layout, w, v);
                    if (isCut || w == 1 && v == 1) break;
                    (w, v) = (Half(w), Half(v));
                }

                // Only a first surface that is cut off is an error. Of a later one the original keeps what there is.
                void Add(uint width, uint height, bool hasAlpha)
                {
                    long size = width <= int.MaxValue && height <= int.MaxValue ? SurfaceSize(h, layout, width, height) : long.MaxValue;
                    isCut = at > data.Length || size > data.Length - at;
                    if (!isCut || n == 0) images.Add(ReadSurface(data, ref at, h, layout, width, height, hasAlpha));
                    else images.Add(ReadCut(data[(int)Math.Min(at, data.Length)..], h, layout, width, height, hasAlpha, settings.Background ?? White));
                }
            }
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static uint U32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);

    private static int PixelSize(in Header h, Layout layout) => layout switch
    {
        Layout.Alpha => 1,
        Layout.Rgba => h.Bits == 16 || h.Extended == 86 ? 2 : 4,
        _ => h.Bits == 8 || h.Extended == 61 ? 1 : h.Bits == 16 || h.Extended == 85 ? 2 : h.Bits == 32 || h.Extended == 88 ? 4 : 3,
    };

    private static long SurfaceSize(in Header h, Layout layout, uint width, uint height)
        => layout >= Layout.Dxt1 ? ((long)width + 3) / 4 * (((long)height + 3) / 4) * (layout == Layout.Dxt1 ? 8 : 16) : (long)width * height * PixelSize(h, layout);

    private static PixelColor White => PixelColor.FromBytes(255, 255, 255);

    /// <summary>A surface that the file ends in: whole blocks, or rows up to the one with the end, before the background.</summary>
    private static Image ReadCut(ReadOnlyMemory<byte> data, in Header h, Layout layout, uint width, uint height, bool alpha, PixelColor background)
    {
        // The data of the surfaces before this one is as long as this should be, which bounds the memory.
        byte[] whole = new byte[CoderSupport.Size(SurfaceSize(h, layout, width, height))];
        bool isPacked = layout >= Layout.Dxt1;
        int unit = isPacked ? layout == Layout.Dxt1 ? 8 : 16 : PixelSize(h, layout), count = data.Length;
        // The end of the file reads as 255 byte by byte, as 0 in larger units.
        if (isPacked || unit == 2 || h.Extended == 24 && layout == Layout.Rgba) count -= count % unit;
        else whole.AsSpan(count).Fill(255);
        data.Span[..count].CopyTo(whole);
        long at = 0;
        Image image = ReadSurface(whole, ref at, h, layout, width, height, alpha);
        using Image rest = image.CloneEmpty(image.Width, image.Height);
        FormatSupport.Fill(rest, background);
        int across = isPacked ? (image.Width + 3) / 4 : image.Width, first = count / unit;
        for (int y = 0; y < image.Height; y++)
        {
            int row = isPacked ? y / 4 : y, x = isPacked ? Math.Clamp(first - row * across, 0, across) * 4 : row <= data.Length / (across * unit) ? across : 0;
            if (x < image.Width) rest.Row(y)[(x * image.Channels)..].CopyTo(image.MutableRow(y)[(x * image.Channels)..]);
        }
        return image;
    }

    private static Image ReadSurface(ReadOnlyMemory<byte> data, ref long at, in Header h, Layout layout, uint width, uint height, bool alpha)
    {
        if (width > int.MaxValue || height > int.MaxValue) throw CoderSupport.Truncated();
        long size = SurfaceSize(h, layout, width, height);
        if (at > data.Length || size > data.Length - at) throw CoderSupport.Truncated();
        ReadOnlyMemory<byte> source = data.Slice((int)at, (int)size);
        at += size;
        Image image;
        if (layout >= Layout.Dxt1)
        {
            if (layout == Layout.Dxt1) alpha |= DdsBlocks.HasTransparency(source.Span, (int)width, (int)height);
            image = CoderSupport.NewImage(width, height, Colorspace.sRGB, alpha, data.Length, 2);
            image.Attributes.Endian = "LSB";
            DdsBlocks.Decode(image, source, layout == Layout.Dxt1 ? 1 : layout == Layout.Dxt3 ? 3 : layout == Layout.Bc5 ? 5 : layout == Layout.Bc7 ? 7 : 4);
        }
        else image = ReadPlain(source, h, layout, width, height, alpha, data.Length);
        ImageAttributes a = image.Attributes;
        a.Depth = 8;
        a.Compression = layout switch { Layout.Dxt1 => "DXT1", Layout.Dxt3 => "DXT3", Layout.Dxt5 => "DXT5", Layout.Bc5 => "Unrecognized", Layout.Bc7 => "BC7", _ => "None" };
        return image;
    }

    /// <summary>A channel of a 16-bit pixel, scaled to 8 bits.</summary>
    private readonly struct Mask(uint mask)
    {
        private readonly int _shift = mask == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(mask);
        private readonly uint _max = mask == 0 ? 0 : mask >> System.Numerics.BitOperations.TrailingZeroCount(mask);

        public float Get(uint color) => _max == 0 ? 0 : 257f * (byte)((((color & mask) >> _shift) * 255 + _max / 2) / _max);
    }

    private static Image ReadPlain(ReadOnlyMemory<byte> source, Header h, Layout layout, uint width, uint height, bool alpha, int length)
    {
        int size = PixelSize(h, layout), row = CoderSupport.Size((long)width * size);
        bool gray = layout == Layout.Rgb && size == 1;
        if (size == 2 && layout == Layout.Rgb && (h.Red | h.Green | h.Blue) == 0) (h.Red, h.Green, h.Blue) = (0xf800, 0x07e0, 0x001f);
        if (size == 2 && layout == Layout.Rgba)
        {
            if ((h.Red | h.Green | h.Blue | h.Alpha) == 0) (h.Red, h.Green, h.Blue, h.Alpha) = (0x7c00, 0x03e0, 0x001f, 0x8000);
            gray = h.Red == h.Green && h.Green == h.Blue || (h.Green | h.Blue) == 0;
        }
        Image image = CoderSupport.NewImage(width, height, gray ? Colorspace.Gray : Colorspace.sRGB, alpha, length, 1);
        image.Attributes.Endian = "LSB";
        if (gray) image.Attributes.Type = alpha ? ImageType.GrayscaleAlpha : ImageType.Grayscale;
        if (size != 2 && !(h.Extended == 24 && layout == Layout.Rgba))
        {
            SampleLayout samples = layout switch
            {
                Layout.Alpha => SampleLayout.Gray,
                Layout.Rgba => h.Extended == 28 || h.HasMasks(0xff, 0xff00, 0xff0000, 0xff000000) ? SampleLayout.Rgba : SampleLayout.Bgra,
                _ => gray ? SampleLayout.Gray : size == 4 ? SampleLayout.Bgra : h.HasMasks(0xff, 0xff00, 0xff0000, 0) ? SampleLayout.Rgb : SampleLayout.Bgr,
            };
            if (samples == SampleLayout.Bgra && layout == Layout.Rgb && h.HasMasks(0xff, 0xff00, 0xff0000, 0)) samples = SampleLayout.Rgba;
            RowParallel.ForRange(image.Height, row, (from, to) =>
            {
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> s = source.Span.Slice(y * row, row);
                    if (layout != Layout.Alpha)
                    {
                        SampleConversion.UnpackRow(s, samples, SampleFormat.UInt8, image, y);
                        continue;
                    }
                    Span<float> t = image.MutableRow(y);
                    t.Fill(Quantum.Range);
                    for (int x = 0; x < s.Length; x++) t[4 * x + 3] = 257f * s[x];
                }
            });
            return image;
        }
        Mask red = new(h.Red), green = new(h.Green), blue = new(h.Blue), opacity = new(h.Alpha);
        RowParallel.ForRange(image.Height, row * 4L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = source.Span.Slice(y * row, row);
                for (Span<float> t = image.MutableRow(y); t.Length > 0; t = t[image.Channels..], s = s[size..])
                {
                    if (size == 4)
                    {
                        uint v = U32(s, 0);
                        for (int c = 0; c < 3; c++) t[c] = (int)((v >> (10 * c) & 0x3ff) / 1023.0 * 65535.0 + 0.5);
                        t[3] = (int)((v >> 30) / 3.0 * 65535.0 + 0.5);
                        continue;
                    }
                    uint color = BinaryPrimitives.ReadUInt16LittleEndian(s);
                    if (gray) t[0] = 257f * (byte)color;
                    else (t[0], t[1], t[2]) = (red.Get(color), green.Get(color), blue.Get(color));
                    if (image.HasAlpha) t[image.AlphaIndex] = opacity.Get(color);
                }
            }
        });
        return image;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image image = CoderSupport.ToRgbCompatible(images[0]);
        try
        {
            string? option = settings.Option("dds:compression")?.ToLowerInvariant();
            bool plain = false, dxt5 = image.HasAlpha;
            if (format == "DXT1" || string.Equals(settings.Compression, "DXT1", StringComparison.OrdinalIgnoreCase)) dxt5 = false;
            else plain = string.Equals(settings.Compression, "None", StringComparison.OrdinalIgnoreCase);
            if (option is "dxt1" or "dxt5") dxt5 = option == "dxt5";
            plain |= option == "none";
            bool cluster = !plain && Compositor.IsTrue(settings.Option("dds:cluster-fit"));
            bool weigh = cluster && dxt5 && Compositor.IsTrue(settings.Option("dds:weight-by-alpha"));
            option = settings.Option("dds:mipmaps");
            bool fromList = option?.StartsWith("fromlist", StringComparison.OrdinalIgnoreCase) == true;
            int mipmaps = fromList ? images.Count - 1 : 0;
            if (mipmaps == 0 && int.IsPow2(image.Width) && int.IsPow2(image.Height))
            {
                double most = option is null ? int.MaxValue : OptionParser.Number(option);
                for (int w = image.Width, h = image.Height; (w != 1 || h != 1) && mipmaps < most; mipmaps++) (w, h) = (Math.Max(w / 2, 1), Math.Max(h / 2, 1));
            }
            if (Compositor.IsTrue(settings.Option("dds:raw"))) mipmaps = 0;
            else WriteHeader(image, output, plain, dxt5, mipmaps);
            WriteSurface(image);
            bool fast = Compositor.IsTrue(settings.Option("dds:fast-mipmaps"));
            Image source = image;
            for (int i = 0, w = image.Width, h = image.Height; i < mipmaps; i++)
            {
                (w, h) = (Math.Max(w / 2, 1), Math.Max(h / 2, 1));
                if (fromList)
                {
                    if (images[i + 1].Width != w || images[i + 1].Height != h) throw new MagickException("image column or row size is not supported");
                    WriteSurface(images[i + 1]);
                    continue;
                }
                Image level = CommandLine.Apply([source.Clone()], ["-filter", "Triangle", "-resize", $"{w}x{h}!"], new())[0];
                WriteSurface(level);
                if (!fast) { level.Dispose(); continue; }
                if (!ReferenceEquals(source, image)) source.Dispose();
                source = level;
            }
            if (!ReferenceEquals(source, image)) source.Dispose();

            void WriteSurface(Image surface)
            {
                if (plain) CoderSupport.PackRows(surface, output, surface.Width * (surface.HasAlpha ? 4 : 3), surface.HasAlpha ? SampleLayout.Bgra : SampleLayout.Bgr, SampleFormat.UInt8);
                else DdsEncoder.Encode(surface, output, dxt5, cluster, weigh);
            }
        }
        finally { if (!ReferenceEquals(image, images[0])) image.Dispose(); }
    }

    private static void WriteHeader(Image image, IBufferWriter<byte> output, bool plain, bool dxt5, int mipmaps)
    {
        Span<byte> h = stackalloc byte[128];
        h.Clear();
        bool alpha = image.HasAlpha;
        int width = image.Width, height = image.Height;
        "DDS "u8.CopyTo(h);
        Put(h, 4, 124);
        Put(h, 8, 0x1007u | (plain ? 8u : 0x80000) | (mipmaps > 0 ? 0x20000u : 0));
        Put(h, 12, (uint)height);
        Put(h, 16, (uint)width);
        Put(h, 20, plain ? (uint)width * (alpha ? 4u : 3) : (uint)((width + 3) / 4) * (uint)((height + 3) / 4) * (dxt5 ? 16u : 8));
        Put(h, 28, (uint)mipmaps + 1);
        "IMAGEMAGICK"u8.CopyTo(h[32..]);
        Put(h, 76, 32);
        Put(h, 80, plain ? RgbPixels | (alpha ? AlphaPixels : 0) : FourCC);
        if (!plain) Put(h, 84, dxt5 ? Dxt5 : Dxt1);
        else
        {
            Put(h, 88, alpha ? 32u : 24);
            Put(h, 92, 0xff0000);
            Put(h, 96, 0xff00);
            Put(h, 100, 0xff);
            Put(h, 104, alpha ? 0xff000000 : 0);
        }
        Put(h, 108, Texture | (mipmaps > 0 ? Mipmap | Complex : 0));
        output.Write(h);

        static void Put(Span<byte> h, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(h[at..], v);
    }
}
