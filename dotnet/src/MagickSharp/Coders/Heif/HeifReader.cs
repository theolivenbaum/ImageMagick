using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Heif;

/// <summary>Turns the items of a file into images: coded items, grids, overlays, identities, their transformations and alpha.</summary>
internal sealed class HeifReader
{
    private readonly HeifFile _file;
    private readonly ChromaUpsampling _upsampling;
    private readonly bool _ignoreTransformations;

    public HeifReader(HeifFile file, ChromaUpsampling upsampling, bool ignoreTransformations)
    {
        (_file, _upsampling, _ignoreTransformations) = (file, upsampling, ignoreTransformations);
        _alpha = new(() => Auxiliaries(AlphaUrns));
        _depth = new(() => Auxiliaries(DepthUrns));
        _metadata = new(() => _file.Items.Values.Where(static i => i.Type is "Exif" or "mime")
            .SelectMany(static i => i.ReferencesTo("cdsc"u8), static (i, id) => (Item: i, Id: id)).ToLookup(static p => p.Id, static p => p.Item));
    }

    private const int MaxDepth = 8;
    /// <summary>
    /// Samples that one file may make us work on, so that a small file cannot order the same tile a million times.
    /// </summary>
    private long _budget = 1L << 30;

    private static readonly string[] AlphaUrns =
        ["urn:mpeg:avc:2015:auxid:1", "urn:mpeg:hevc:2015:auxid:1", "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha"];

    private static readonly string[] DepthUrns =
        ["urn:mpeg:hevc:2015:auxid:2", "urn:mpeg:mpegB:cicp:systems:auxiliary:depth"];

    private static bool IsImage(HeifItem item) => item.Type is "grid" or "iovl" or "iden" || HeifCodecs.IsHevc(item.Type) || HeifCodecs.ForItem(item.Type) is not null;

    /// <summary>The images a file consists of: neither hidden nor thumbnails nor auxiliary images; the primary one is first.</summary>
    public List<HeifItem> TopLevelImages()
    {
        HeifItem? primary = _file.Items.GetValueOrDefault(_file.PrimaryId);
        if (primary is null || primary.IsHidden || !IsImage(primary)) throw new MagickException("Invalid input: Non-existing item ID referenced: 'pitm' box references a non-existing image");
        List<HeifItem> images = [primary];
        foreach (HeifItem item in _file.Items.Values)
        {
            if (item == primary || item.IsHidden || !IsImage(item) || item.ReferencesTo("thmb"u8).Length > 0) continue;
            if (item.ReferencesTo("auxl"u8).Length > 0)
            {
                if (AuxiliaryType(item) is null) throw new MagickException($"Invalid input: Type of auxiliary image unspecified: No auxC property for image {item.Id}");
                continue;
            }
            images.Add(item);
        }
        return images;
    }

    private static string? AuxiliaryType(HeifItem item)
    {
        if (item.Property("auxC"u8) is not { Length: > 4 } p) return null;
        ReadOnlySpan<byte> s = p.Span[4..];
        int end = s.IndexOf((byte)0);
        return CoderSupport.Latin1(end < 0 ? s : s[..end]);
    }

    /// <summary>The first auxiliary image of one of the types for every image that has one.</summary>
    private Dictionary<uint, HeifItem> Auxiliaries(string[] types)
    {
        Dictionary<uint, HeifItem> found = [];
        foreach (HeifItem item in _file.Items.Values)
        {
            uint[] images = item.ReferencesTo("auxl"u8);
            if (images.Length == 0 || !IsImage(item) || AuxiliaryType(item) is not { } t || Array.IndexOf(types, t) < 0) continue;
            foreach (uint image in images) found.TryAdd(image, item);
        }
        return found;
    }

    // Made once, because a grid asks for each of its tiles, on several threads.
    private readonly Lazy<Dictionary<uint, HeifItem>> _alpha, _depth;
    private readonly Lazy<ILookup<uint, HeifItem>> _metadata;

    public HeifItem? AlphaOf(HeifItem image) => _alpha.Value.GetValueOrDefault(image.Id);
    public HeifItem? DepthMapOf(HeifItem image) => _depth.Value.GetValueOrDefault(image.Id);

    /// <summary>The metadata items that describe an image.</summary>
    public IEnumerable<HeifItem> MetadataOf(HeifItem image, string type) => _metadata.Value[image.Id].Where(i => i.Type == type);

    /// <summary>The nclx colour property of an item.</summary>
    public static NclxColor? Nclx(HeifItem item)
    {
        foreach (HeifProperty p in item.Properties)
        {
            if (p.Type != HeifFile.Tag("colr"u8) || p.Data.Length < 11 || !p.Data.Span.StartsWith("nclx"u8)) continue;
            ReadOnlySpan<byte> s = p.Data.Span;
            int primaries = BinaryPrimitives.ReadUInt16BigEndian(s[4..]), transfer = BinaryPrimitives.ReadUInt16BigEndian(s[6..]), matrix = BinaryPrimitives.ReadUInt16BigEndian(s[8..]);
            if (primaries is not (1 or 2 or (>= 4 and <= 12) or 22)) throw new MagickException("Invalid input: Unknown NCLX color primaries");
            if (transfer is < 1 or 3 or > 18) throw new MagickException("Invalid input: Unknown NCLX transfer characteristics");
            if (matrix is 3 or > 14) throw new MagickException("Invalid input: Unknown NCLX matrix coefficients");
            return new(primaries, transfer, matrix, (s[10] & 0x80) != 0);
        }
        return null;
    }

    public static ReadOnlyMemory<byte> IccProfile(HeifItem item)
    {
        foreach (HeifProperty p in item.Properties)
            if (p.Type == HeifFile.Tag("colr"u8) && p.Data.Length > 4 && (p.Data.Span.StartsWith("prof"u8) || p.Data.Span.StartsWith("rICC"u8))) return p.Data[4..];
        return default;
    }

    /// <summary>Bits per sample of an image; those of its first source for derived images.</summary>
    public int DepthOf(HeifItem item)
    {
        for (int level = 0; level < MaxDepth; level++)
        {
            if (HeifCodecs.ForItem(item.Type) is { } codec) return codec.Inspect(Configuration(item, codec).Span).LumaDepth;
            uint[] sources = item.ReferencesTo("dimg"u8);
            if (sources.Length == 0 || !_file.Items.TryGetValue(sources[0], out HeifItem? source)) break;
            item = source;
        }
        return 8;
    }

    private static ReadOnlyMemory<byte> Configuration(HeifItem item, IHeifCodec codec)
    {
        uint tag = HeifFile.Tag(System.Text.Encoding.Latin1.GetBytes(codec.ConfigType));
        foreach (HeifProperty p in item.Properties) if (p.Type == tag) return p.Data;
        throw new MagickException($"Invalid input: No '{codec.ConfigType}' box");
    }

    /// <summary>Decodes an image with everything that belongs to it.</summary>
    public Image Read(HeifItem item) => Render(item, AlphaChannel.Own, 0);

    /// <summary>What to do about alpha: take it from the item, or make a gray image of the luma alone.</summary>
    private enum AlphaChannel { Own, Gray }

    private void Spend(long samples)
    {
        if (Interlocked.Add(ref _budget, -Math.Max(samples, 4096)) < 0) throw new MagickException("image is too large: limit of decoded samples exceeded");
    }

    private Image Render(HeifItem item, AlphaChannel alpha, int depth)
    {
        if (depth > MaxDepth) throw CoderSupport.Corrupt("derived images are nested too deeply");
        List<HeifProperty> transformations = _ignoreTransformations ? [] : item.Properties.FindAll(static p =>
            p.Type == HeifFile.Tag("clap"u8) || p.Type == HeifFile.Tag("irot"u8) || p.Type == HeifFile.Tag("imir"u8));
        HeifItem? mask = alpha == AlphaChannel.Own ? AlphaOf(item) : null;
        Image image = item.Type switch
        {
            "grid" => Grid(item, alpha, mask is not null, depth),
            "iovl" => Overlay(item, alpha, depth),
            "iden" => Identity(item, alpha, depth),
            _ => Coded(item, alpha, mask is not null, transformations),
        };
        try
        {
            foreach (HeifProperty p in transformations) Transform(image, p);
            if (mask is not null)
            {
                using Image a = Render(mask, AlphaChannel.Gray, depth + 1);
                SetAlpha(image, a);
            }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static Image NewImage(int width, int height, bool gray, bool alpha) => new(width, height, gray ? Colorspace.Gray : Colorspace.sRGB, alpha, clear: false);

    private YuvPicture Decode(HeifItem item)
    {
        IHeifCodec codec = HeifCodecs.ForItem(item.Type)
            ?? throw (HeifCodecs.IsHevc(item.Type) ? HeifCodecs.MissingHevc() : new MagickException($"Unsupported feature: Unsupported image type '{item.Type}'"));
        YuvPicture picture = codec.Decode(Configuration(item, codec), _file.Content(item));
        try { Spend((long)picture.Width * picture.Height); }
        catch { picture.Dispose(); throw; }
        return picture;
    }

    private Image Coded(HeifItem item, AlphaChannel alpha, bool hasAlpha, List<HeifProperty> transformations)
    {
        using YuvPicture picture = Decode(item);
        // A crop, which encoders use to remove their padding, needs no picture of its own.
        Rect area = new(0, 0, picture.Width, picture.Height);
        if (transformations.Count > 0 && transformations[0].Type == HeifFile.Tag("clap"u8))
        {
            area = CleanAperture(transformations[0].Data.Span, picture.Width, picture.Height);
            transformations.RemoveAt(0);
        }
        Image image = NewImage(area.Width, area.Height, alpha == AlphaChannel.Gray, hasAlpha);
        try { new YuvToRgb(picture, Nclx(item) ?? picture.Color ?? NclxColor.Default, _upsampling).Convert(area.X, area.Y, image, 0, 0, area.Width, area.Height); }
        catch { image.Dispose(); throw; }
        return image;
    }

    private HeifItem[] Sources(HeifItem item) => Array.ConvertAll(item.ReferencesTo("dimg"u8), id =>
        _file.Items.TryGetValue(id, out HeifItem? s) && IsImage(s) ? s : throw new MagickException("Invalid input: Non-existing item ID referenced"));

    private Image Grid(HeifItem item, AlphaChannel alpha, bool hasAlpha, int depth)
    {
        ByteReader r = new(_file.Content(item).Span);
        if (r.Byte() != 0) throw new MagickException("Unsupported feature: Unsupported data version: Grid image version is not supported");
        bool wide = (r.Byte() & 1) != 0;
        int rows = r.Byte() + 1, columns = r.Byte() + 1;
        long width = wide ? r.U32BE() : r.U16BE(), height = wide ? r.U32BE() : r.U16BE();
        HeifItem[] tiles = Sources(item);
        if (tiles.Length != rows * columns) throw new MagickException($"Invalid input: Missing grid images: Tiled image with {rows}x{columns}={rows * columns} tiles, but only {tiles.Length} tile images in file");
        bool gray = alpha == AlphaChannel.Gray;
        hasAlpha |= !gray && Array.Exists(tiles, t => AlphaOf(t) is not null);

        // The first tile gives the size of all of them, and shows that there is data before the canvas is allocated.
        Image? canvas = null;
        try
        {
            int tileWidth, tileHeight;
            using (Image first = Render(tiles[0], alpha, depth + 1))
            {
                (tileWidth, tileHeight) = (first.Width, first.Height);
                if (width <= 0 || height <= 0 || width > (long)tileWidth * columns || height > (long)tileHeight * rows)
                    throw new MagickException("Invalid input: Invalid grid data: Grid image size exceeds the size of its tiles");
                HeifCodecs.CheckSize(width, height, _file.Length);
                Spend(width * height);
                if (width * height * 4 > Array.MaxLength) throw new MagickException($"image is too large {width}x{height}");
                canvas = NewImage((int)width, (int)height, gray, hasAlpha);
                Place(first, canvas, 0, 0);
            }
            Image target = canvas;
            void One(int i)
            {
                Cancellation.Check();
                int x = i % columns * tileWidth, y = i / columns * tileHeight;
                if (x >= target.Width || y >= target.Height) return;
                bool simple = tiles[i].Type is not ("grid" or "iovl" or "iden") && (gray || AlphaOf(tiles[i]) is null)
                    && (_ignoreTransformations || tiles[i].Property("clap"u8) is null && tiles[i].Property("irot"u8) is null && tiles[i].Property("imir"u8) is null);
                if (simple)
                {
                    using YuvPicture p = Decode(tiles[i]);
                    if (p.Width != tileWidth || p.Height != tileHeight) throw new MagickException("Invalid input: Invalid grid data: Grid tiles differ in size");
                    new YuvToRgb(p, Nclx(tiles[i]) ?? p.Color ?? NclxColor.Default, _upsampling)
                        .Convert(0, 0, target, x, y, Math.Min(tileWidth, target.Width - x), Math.Min(tileHeight, target.Height - y));
                    return;
                }
                using Image tile = Render(tiles[i], alpha, depth + 1);
                if (tile.Width != tileWidth || tile.Height != tileHeight) throw new MagickException("Invalid input: Invalid grid data: Grid tiles differ in size");
                Place(tile, target, x, y);
            }
            RowParallel.ForRange(tiles.Length - 1, tileWidth * (long)tileHeight * 16, (from, to) =>
            {
                for (int i = from; i < to; i++) One(i + 1);
            });
            return canvas;
        }
        catch { canvas?.Dispose(); throw; }
    }

    private static void Place(Image tile, Image canvas, int x, int y)
    {
        int width = Math.Min(tile.Width, canvas.Width - x), height = Math.Min(tile.Height, canvas.Height - y);
        int from = tile.Channels, to = canvas.Channels;
        for (int i = 0; i < height; i++)
        {
            ReadOnlySpan<float> s = tile.Row(i)[..(width * from)];
            Span<float> d = canvas.MutableRow(y + i).Slice(x * to, width * to);
            if (from == to) { s.CopyTo(d); continue; }
            for (; s.Length >= 3 && d.Length >= 4; s = s[from..], d = d[to..]) (d[0], d[1], d[2], d[3]) = (s[0], s[1], s[2], Quantum.Opaque);
        }
    }

    private Image Overlay(HeifItem item, AlphaChannel alpha, int depth)
    {
        ReadOnlyMemory<byte> data = _file.Content(item);
        ByteReader r = new(data.Span);
        if (r.Byte() != 0) throw new MagickException("Unsupported feature: Unsupported data version: Overlay image data version is not implemented yet");
        bool wide = (r.Byte() & 1) != 0;
        HeifItem[] sources = Sources(item);
        int bits = DepthOf(item);
        double unit = (double)Quantum.Range / ((1 << bits) - 1);
        // The fourth value is an opacity, which the original ignores.
        float red = (float)((r.U16BE() >> 16 - bits) * unit), green = (float)((r.U16BE() >> 16 - bits) * unit), blue = (float)((r.U16BE() >> 16 - bits) * unit);
        r.Skip(2);
        long width = wide ? r.U32BE() : r.U16BE(), height = wide ? r.U32BE() : r.U16BE();
        HeifCodecs.CheckSize(width, height, _file.Length);
        // Nothing says that the layers fill the canvas: a large one has to come with more data than a flat picture would need.
        if (width * height > 1L << 26 && width * height / 4096 > _file.Length) throw CoderSupport.Truncated();
        Spend(width * height);
        bool gray = alpha == AlphaChannel.Gray;
        Image canvas = NewImage((int)width, (int)height, gray, false);
        try
        {
            for (int y = 0; y < canvas.Height; y++)
            {
                Span<float> row = canvas.MutableRow(y);
                if (gray) row.Fill(red);
                else for (; row.Length >= 3; row = row[3..]) (row[0], row[1], row[2]) = (red, green, blue);
            }
            foreach (HeifItem source in sources)
            {
                int x = wide ? (int)r.U32BE() : (short)r.U16BE(), y = wide ? (int)r.U32BE() : (short)r.U16BE();
                using Image layer = Render(source, alpha, depth + 1);
                if (Math.Abs((long)x) > 1 << 24 || Math.Abs((long)y) > 1 << 24) continue;
                Blend(layer, canvas, x, y, unit);
            }
            return canvas;
        }
        catch { canvas.Dispose(); throw; }
    }

    private static void Blend(Image layer, Image canvas, int x, int y, double unit)
    {
        int left = Math.Max(0, -x), right = Math.Min(layer.Width, canvas.Width - x), n = layer.Channels, m = canvas.Channels;
        if (left >= right) return;
        int max = (int)Math.Round(Quantum.Range / unit);
        for (int i = Math.Max(0, -y); i < layer.Height && y + i < canvas.Height; i++)
        {
            ReadOnlySpan<float> s = layer.Row(i)[(left * n)..(right * n)];
            Span<float> d = canvas.MutableRow(y + i).Slice((x + left) * m, (right - left) * m);
            if (n == m) { s.CopyTo(d); continue; }
            for (; s.Length >= 4 && d.Length >= 3; s = s[4..], d = d[3..])
            {
                // In whole samples of the depth of the image, rounded down, as the original does.
                int a = (int)Math.Round(s[3] / unit);
                for (int c = 0; c < 3; c++)
                    d[c] = (float)((((long)Math.Round(s[c] / unit) * a + (long)Math.Round(d[c] / unit) * (max - a)) / max) * unit);
            }
        }
    }

    private Image Identity(HeifItem item, AlphaChannel alpha, int depth)
    {
        HeifItem[] sources = Sources(item);
        if (sources.Length != 1) throw new MagickException("Invalid input: 'iden' image with more than one reference image");
        return Render(sources[0], alpha, depth + 1);
    }

    /// <summary>The rectangle of a clap box, with the rounding of the original.</summary>
    private static Rect CleanAperture(ReadOnlySpan<byte> s, int width, int height)
    {
        if (s.Length < 32) throw CoderSupport.Truncated();
        double w = Fraction(s), h = Fraction(s[8..]), x = Fraction(s[16..]), y = Fraction(s[24..]);
        long columns = (long)(w + 0.5), rows = (long)(h + 0.5);
        if (columns <= 0 || rows <= 0) throw new MagickException("Invalid input: Invalid clean-aperture specification: Clean aperture (clap) reduces image to zero size");
        long left = (long)(x + (width - 1) / 2.0 - (w - 1) / 2), top = (long)(y + (height - 1) / 2.0 - (h - 1) / 2 + 0.5);
        long right = Math.Min(left + columns, width), bottom = Math.Min(top + rows, height);
        left = Math.Max(left, 0);
        top = Math.Max(top, 0);
        if (left >= right || top >= bottom) throw new MagickException("Invalid input: Invalid clean-aperture specification");
        return new((int)left, (int)top, (int)(right - left), (int)(bottom - top));

        static double Fraction(ReadOnlySpan<byte> s)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(s), d = BinaryPrimitives.ReadInt32BigEndian(s[4..]);
            return d <= 0 ? throw new MagickException("Invalid input: Invalid fractional number") : (double)n / d;
        }
    }

    private static void Transform(Image image, HeifProperty p)
    {
        if (p.Data.Length < 1) throw CoderSupport.Truncated();
        if (p.Type == HeifFile.Tag("clap"u8)) Operators.Transform.Crop(image, CleanAperture(p.Data.Span, image.Width, image.Height));
        // Counterclockwise in the file.
        else if (p.Type == HeifFile.Tag("irot"u8)) Operators.Transform.RotateQuarterTurns(image, 4 - (p.Data.Span[0] & 3) & 3);
        else if ((p.Data.Span[0] & 1) == 0) Operators.Transform.Flip(image);
        else Operators.Transform.Flop(image);
        image.Attributes.Page = default;
    }

    /// <summary>The alpha image is brought to the size of the other one by taking the nearest sample above and to the left.</summary>
    private static void SetAlpha(Image image, Image alpha)
    {
        if (!image.HasAlpha) image.AddAlpha();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            int width = image.Width, n = image.Channels;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = alpha.Row((int)((long)y * alpha.Height / image.Height))[..alpha.Width];
                Span<float> d = image.MutableRow(y);
                if (alpha.Width == width)
                    for (int x = 0; x < s.Length && d.Length >= n; x++, d = d[n..]) d[n - 1] = s[x];
                else
                    for (int x = 0; x < width; x++) d[x * n + n - 1] = s[(int)((long)x * alpha.Width / width)];
            }
        });
    }

    /// <summary>What heic:preserve-orientation makes of the transformations: a crop of the coded image, and an orientation to report.</summary>
    public static (Rect Crop, Orientation? Orientation) Reduce(HeifItem item, int width, int height)
    {
        Rect crop = default;
        int rotation = 0;
        bool mirror = false, oriented = false;
        foreach (HeifProperty p in item.Properties)
        {
            if (p.Data.Length < 1) continue;
            if (p.Type == HeifFile.Tag("clap"u8))
            {
                // The crop is relative to the untransformed image.
                if (!oriented && crop.Width == 0) crop = CleanAperture(p.Data.Span, width, height);
            }
            else if (p.Type == HeifFile.Tag("irot"u8))
            {
                int angle = 90 * (p.Data.Span[0] & 3);
                rotation += mirror ? 360 - angle : angle;
                oriented = true;
            }
            else if (p.Type == HeifFile.Tag("imir"u8))
            {
                // A vertical mirror is a 180 degree rotation and a horizontal mirror.
                if ((p.Data.Span[0] & 1) == 0) rotation += 180;
                mirror = !mirror;
                oriented = true;
            }
        }
        if (!oriented) return (crop, null);
        return (crop, (rotation % 360) switch
        {
            0 => mirror ? Orientation.TopRight : Orientation.TopLeft,
            90 => mirror ? Orientation.RightBottom : Orientation.LeftBottom,
            180 => mirror ? Orientation.BottomLeft : Orientation.BottomRight,
            _ => mirror ? Orientation.LeftTop : Orientation.RightTop,
        });
    }
}
