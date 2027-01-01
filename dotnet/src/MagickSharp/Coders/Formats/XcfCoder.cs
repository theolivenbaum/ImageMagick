using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>GIMP documents (coders/xcf.c): gray and RGB with 8 bits, one image per layer from the bottom up. Read only.</summary>
internal sealed class XcfCoder : IImageCoder
{
    private const int TileSize = 64;

    private enum Property : uint
    {
        End = 0, Opacity = 6, Mode = 7, Visible = 8, Offsets = 15, Compression = 17, Resolution = 19, UserUnit = 24, FloatOpacity = 33,
    }

    private enum Packing { None, Rle }

    public IReadOnlyList<string> Formats { get; } = ["XCF"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => header.Length >= 8 && System.Text.Ascii.EqualsIgnoreCase(header[..8], "gimp xcf"u8);

    /// <summary>What the layers need to know of the document.</summary>
    private readonly record struct Document(bool Wide, bool Gray, Packing Packing, double ResolutionX, double ResolutionY)
    {
        /// <summary>Offsets are 64-bit from version 11 on.</summary>
        public int Offset(ref ByteReader r)
        {
            ulong v = Wide ? (ulong)r.U32BE() << 32 | r.U32BE() : r.U32BE();
            return v <= int.MaxValue ? (int)v : throw CoderSupport.Truncated();
        }
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (!Matches(s) || s.Length < 26) throw CoderSupport.Corrupt("improper image header");
        long version = FormatSupport.Integer(CoderSupport.Latin1(s[10..13]));
        ByteReader r = new(s) { Position = 14 };
        uint width = r.U32BE(), height = r.U32BE(), type = r.U32BE();
        if (width > 262144 || height > 262144) throw CoderSupport.Corrupt("improper image header");
        if (type == 2) throw new MagickException("colormap type not supported");
        if (type > 2) throw CoderSupport.Corrupt("improper image header");
        if (version >= 4)
        {
            uint precision = r.U32BE();
            if (!(precision == 150 || precision == 0 && version == 4 || precision == 100 && version < 7)) throw new MagickException("data storage type is not supported");
        }
        if (width > data.Length || height > data.Length) throw CoderSupport.Truncated();
        Document document = ReadDocument(ref r, version >= 11, type == 1);

        List<int> layers = [];
        while (document.Offset(ref r) is not 0 and int offset) layers.Add(offset);
        using Frames frames = new();
        if (layers.Count == 0)
        {
            Image canvas = frames.Add(CoderSupport.NewImage(width, height, document.Gray ? Colorspace.Gray : Colorspace.sRGB, true, data.Length, 1024));
            canvas.Attributes.Endian = "MSB";
            PixelColor c = settings.Background ?? PixelColor.FromBytes(255, 255, 255);
            ReadOnlySpan<float> pixel = document.Gray ? [(float)PixelLuma(c), Quantum.Opaque] : [(float)c.Red, (float)c.Green, (float)c.Blue, Quantum.Opaque];
            for (int y = 0; y < canvas.Height; y++)
                for (Span<float> t = canvas.MutableRow(y); t.Length > 0; t = t[pixel.Length..]) pixel.CopyTo(t);
            Describe(canvas, document);
            if (document.Gray) canvas.Attributes.Type = ImageType.Grayscale;
            return frames.Take();
        }
        // Many layers may refer to the same tiles.
        long budget = 1024L * data.Length + (1 << 26);
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            r.Position = Math.Min(layers[i], r.Length);
            frames.Add(ReadLayer(ref r, document, ref budget));
            if (document.Gray && frames.Count == 1) frames.Last.Attributes.Type = ImageType.Grayscale;
        }
        return frames.Take();
    }

    private static double PixelLuma(PixelColor c) => 0.212656 * c.Red + 0.715158 * c.Green + 0.072186 * c.Blue;

    private static void Describe(Image image, Document document)
    {
        ImageAttributes a = image.Attributes;
        a.Depth = 8;
        a.Compression = "None";
        if (document.ResolutionX <= 0) return;
        a.ResolutionX = document.ResolutionX;
        a.ResolutionY = document.ResolutionY;
        a.Units = ResolutionUnits.PixelsPerInch;
    }

    private static Document ReadDocument(ref ByteReader r, bool wide, bool gray)
    {
        Packing packing = Packing.None;
        double x = 0, y = 0;
        while (true)
        {
            Property property = (Property)r.U32BE();
            uint size = r.U32BE();
            switch (property)
            {
                case Property.End: return new(wide, gray, packing, x, y);
                case Property.Compression:
                    byte kind = r.Byte();
                    if (kind > 1) throw new MagickException(kind > 3 ? "unrecognized image compression" : "this XCF compression is not supported");
                    packing = (Packing)kind;
                    break;
                case Property.Resolution:
                    float rx = BinaryPrimitives.ReadSingleBigEndian(r.Take(4)), ry = BinaryPrimitives.ReadSingleBigEndian(r.Take(4));
                    if (rx is >= 5e-3f and <= 65536 && ry is >= 5e-3f and <= 65536) (x, y) = (rx, ry);
                    break;
                case Property.UserUnit:
                    r.Skip(8);
                    for (int i = 0; i < 5; i++) Text(ref r);
                    break;
                default: r.Skip(Length(size)); break;
            }
        }
    }

    private static int Length(uint size) => size <= int.MaxValue ? (int)size : throw CoderSupport.Truncated();

    private static ReadOnlySpan<byte> Text(ref ByteReader r) => r.Take(Length(r.U32BE()));

    private static Image ReadLayer(ref ByteReader r, Document document, ref long budget)
    {
        uint width = r.U32BE(), height = r.U32BE();
        r.Skip(4);
        ReadOnlySpan<byte> name = Text(ref r);
        if (name.IndexOf((byte)0) is >= 0 and int zero) name = name[..zero];
        if (width == 0 || height == 0) throw CoderSupport.Corrupt("improper image header");
        double opacity = 1;
        uint mode = 0;
        bool visible = false, more = true;
        int x = 0, y = 0;
        while (more)
        {
            Property property = (Property)r.U32BE();
            uint size = r.U32BE();
            switch (property)
            {
                case Property.End: more = false; break;
                case Property.Opacity: opacity = r.U32BE() / 255.0; break;
                case Property.FloatOpacity: opacity = BinaryPrimitives.ReadSingleBigEndian(r.Take(4)); break;
                case Property.Visible: visible = r.U32BE() != 0; break;
                case Property.Mode: mode = r.U32BE(); break;
                case Property.Offsets: (x, y) = ((int)r.U32BE(), (int)r.U32BE()); break;
                default: r.Skip(Length(size)); break;
            }
        }
        if (!(opacity is >= 0 and <= 1)) throw CoderSupport.Corrupt("improper image header");
        if (width > r.Length || height > r.Length || (budget -= (long)width * height) < 0) throw CoderSupport.Truncated();
        int hierarchy = document.Offset(ref r);
        document.Offset(ref r);
        if (hierarchy == 0 || hierarchy >= r.Length) throw CoderSupport.Corrupt("improper image header");
        Image image = CoderSupport.NewImage(width, height, document.Gray ? Colorspace.Gray : Colorspace.sRGB, true, long.MaxValue, 1, clear: true);
        image.Attributes.Endian = "MSB";
        try
        {
            Describe(image, document);
            image.Attributes.Page = new(x, y, image.Width, image.Height);
            image.Attributes.Properties["label"] = System.Text.Encoding.UTF8.GetString(name);
            image.Attributes.Compose = visible ? Composition(mode) : "None";
            r.Position = hierarchy;
            r.Skip(8);
            uint bytes = r.U32BE();
            if (document.Gray ? bytes is not (1 or 2) : bytes is not (3 or 4)) throw CoderSupport.Corrupt("improper image header");
            int level = document.Offset(ref r);
            if (level == 0 || level >= r.Length) throw CoderSupport.Truncated();
            r.Position = level;
            ReadLevel(ref r, image, document, (int)bytes, opacity);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void ReadLevel(ref ByteReader r, Image image, Document document, int bytes, double opacity)
    {
        uint width = r.U32BE(), height = r.U32BE();
        if (width == 0 || height == 0 || width > image.Width || height > image.Height) throw CoderSupport.Corrupt("improper image header");
        int offset = document.Offset(ref r);
        if (offset == 0)
        {
            // No tiles: only a layer that is not opaque gets a colour, the background's.
            if (opacity != 1)
                for (int y = 0; y < image.Height; y++)
                {
                    Span<float> t = image.MutableRow(y);
                    t.Fill(Quantum.Range);
                    for (int x = image.AlphaIndex; x < t.Length; x += image.Channels) t[x] = (float)(Quantum.Range * opacity);
                }
            return;
        }
        ReadOnlySpan<byte> data = r.Take(0);
        byte[] planes = Zlib.Pool.Rent(4 * TileSize * TileSize);
        try
        {
            for (int top = 0; top < height; top += TileSize)
                for (int left = 0; left < width; left += TileSize)
                {
                    if (offset == 0 || offset >= r.Length) throw CoderSupport.Truncated();
                    int saved = r.Position, end = document.Offset(ref r);
                    if (end >= r.Length) throw CoderSupport.Truncated();
                    if (end == 0) end = offset + TileSize * TileSize * 6;
                    if (offset > end) throw CoderSupport.Truncated();
                    int w = Math.Min(TileSize, (int)width - left), h = Math.Min(TileSize, (int)height - top), n = w * h;
                    r.Position = offset;
                    data = r.Take(Math.Min(end - offset, r.Remaining));
                    if (document.Packing == Packing.Rle) Unpack(data, planes, n, bytes, end - offset);
                    else
                    {
                        if (data.Length < n * bytes) throw CoderSupport.Truncated();
                        for (int c = 0; c < bytes; c++) Planes.Extract(data, planes.AsSpan(c * n, n), c, bytes, 1);
                    }
                    Store(image, planes, left, top, w, h, bytes, opacity);
                    r.Position = saved;
                    offset = document.Offset(ref r);
                }
        }
        finally { Zlib.Pool.Return(planes); }
        if (offset != 0) throw CoderSupport.Corrupt("corrupt image");
    }

    /// <summary>load_tile_rle(): each channel by itself, runs of 1 to 127 or, with a 16-bit length, up to 65535 bytes.</summary>
    private static void Unpack(ReadOnlySpan<byte> s, Span<byte> planes, int n, int channels, int limit)
    {
        for (int c = 0; c < channels; c++)
            for (Span<byte> t = planes.Slice(c * n, n); t.Length > 0;)
            {
                if (s.Length == 0) throw CoderSupport.Truncated();
                int code = s[0], length = code >= 128 ? 256 - code : code + 1;
                s = s[1..];
                if (length == 128)
                {
                    if (s.Length < 2) throw CoderSupport.Truncated();
                    length = BinaryPrimitives.ReadUInt16BigEndian(s);
                    s = s[2..];
                }
                if (length > t.Length || s.Length == 0) throw CoderSupport.Truncated();
                if (code >= 128)
                {
                    if (length == 0 || length > limit || length > s.Length) throw CoderSupport.Truncated();
                    s[..length].CopyTo(t);
                    s = s[length..];
                }
                else
                {
                    t[..length].Fill(s[0]);
                    s = s[1..];
                }
                t = t[length..];
            }
    }

    private static void Store(Image image, ReadOnlySpan<byte> planes, int left, int top, int width, int height, int bytes, double opacity)
    {
        int n = image.Channels, size = width * height, colors = n - 1;
        float solid = (float)(Quantum.Range * opacity);
        for (int y = 0; y < height; y++)
        {
            Span<float> t = image.MutableRow(top + y).Slice(left * n, width * n);
            ReadOnlySpan<byte> red = planes.Slice(y * width, width), alpha = bytes > colors ? planes.Slice(colors * size + y * width, width) : default;
            if (colors == 1)
                for (int x = 0; x < red.Length && t.Length >= 2; x++, t = t[2..]) t[0] = red[x] * 257f;
            else
            {
                ReadOnlySpan<byte> green = planes.Slice(size + y * width, width)[..red.Length], blue = planes.Slice(2 * size + y * width, width)[..red.Length];
                for (int x = 0; x < red.Length && t.Length >= 4; x++, t = t[4..]) (t[2], t[1], t[0]) = (blue[x] * 257f, green[x] * 257f, red[x] * 257f);
            }
            t = image.MutableRow(top + y).Slice(left * n, width * n);
            for (int x = 0, o = colors; x < width; x++, o += n) t[o] = alpha.Length == 0 ? solid : opacity == 1 ? alpha[x] * 257f : (float)(opacity * (alpha[x] * 257f));
        }
    }

    /// <summary>GIMPBlendModeToCompositeOperator()</summary>
    private static string Composition(uint mode) => (mode switch
    {
        1 => ComposeOperator.Dissolve,
        3 or 30 => ComposeOperator.Multiply,
        4 or 31 => ComposeOperator.Screen,
        5 or 23 => ComposeOperator.Overlay,
        6 or 32 => ComposeOperator.Difference,
        7 or 33 => ComposeOperator.ModulusAdd,
        8 or 34 => ComposeOperator.ModulusSubtract,
        9 or 35 or 54 => ComposeOperator.Darken,
        10 or 36 or 55 => ComposeOperator.Lighten,
        11 or 37 => ComposeOperator.Hue,
        12 or 38 => ComposeOperator.Saturate,
        13 or 39 => ComposeOperator.Colorize,
        16 or 42 => ComposeOperator.ColorDodge,
        17 or 43 => ComposeOperator.ColorBurn,
        18 or 44 => ComposeOperator.HardLight,
        19 or 45 => ComposeOperator.SoftLight,
        52 => ComposeOperator.Exclusion,
        48 => ComposeOperator.VividLight,
        49 => ComposeOperator.PinLight,
        50 => ComposeOperator.LinearLight,
        53 => ComposeOperator.LinearBurn,
        2 or 29 => ComposeOperator.DstOver,
        15 or 41 => ComposeOperator.DivideDst,
        _ => ComposeOperator.Over,
    }).ToString();

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
