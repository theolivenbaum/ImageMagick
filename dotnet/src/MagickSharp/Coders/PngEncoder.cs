using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.IO.Hashing;
using System.Numerics;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>WriteOnePNGImage(): picks the smallest lossless colour type like the original, then filters and deflates.</summary>
internal static class PngEncoder
{
    private const int Gray = PngDecoder.Gray, Rgb = PngDecoder.Rgb, Palette = PngDecoder.Palette, GrayAlpha = PngDecoder.GrayAlpha, Rgba = PngDecoder.Rgba;

    /// <summary>What the scan over all pixels found (packed samples, 8 or 16 bits).</summary>
    private sealed class Census
    {
        public int Opaque, Semitransparent, Transparent;
        public bool HasColor, HasNonBilevel;
        /// <summary>First fully transparent pixel, as R, G, B, A samples.</summary>
        public ulong TransparentColor;
        /// <summary>All colours, transparent ones first; only meaningful when there are at most 256.</summary>
        public ulong[] Colors = [];
        public int Count => Opaque + Semitransparent + Transparent;
        public bool Exact => Count <= 256;
    }

    /// <summary>Open-addressing colour table. Insertion order is kept in <see cref="Keys"/>.</summary>
    private sealed class ColorTable
    {
        private const int Size = 2048;
        private readonly short[] _slots = new short[Size];
        public readonly ulong[] Keys = new ulong[260];
        public int Count;

        private static int Hash(ulong key) => (int)((key * 0x9E3779B97F4A7C15) >> 53);

        /// <summary>Index of the colour, adding it when there is room; the table saturates at 259 colours.</summary>
        public int Add(ulong key)
        {
            for (int h = Hash(key); ; h = (h + 1) & (Size - 1))
            {
                int i = _slots[h] - 1;
                if (i < 0)
                {
                    if (Count >= 259) return -1;
                    Keys[Count++] = key;
                    _slots[h] = (short)Count;
                    return Count - 1;
                }
                if (Keys[i] == key) return i;
            }
        }
    }

    /// <summary>For the images of an MNG file: the chunks to leave out, and the colour type that transparency has forced upon the file.</summary>
    public sealed class Embedding(IReadOnlyCollection<string> without)
    {
        public IReadOnlyCollection<string> Without { get; } = without;
        public int ColorType { get; set; } = -1;
    }

    public static void Write(Image source, IBufferWriter<byte> output, string format, MagickSettings settings, Embedding? embedding = null)
    {
        string kind = settings.Option("png:format")?.ToUpperInvariant() ?? format;
        ImageAttributes a = source.Attributes;
        string? Define(string key) => settings.Option(key) ?? a.Artifacts.GetValueOrDefault(key);
        // Requested colour type and bit depth; -1 and 0 mean "choose".
        (int type, int depth) = kind switch
        {
            "PNG8" => (Palette, 8), "PNG24" => (Rgb, 8), "PNG32" => (Rgba, 8), "PNG48" => (Rgb, 16), "PNG64" => (Rgba, 16),
            "PNG00" => (Original("png:IHDR.color-type-orig", -1), Original("png:IHDR.bit-depth-orig", 0)),
            _ => (-1, 0),
        };
        int Original(string key, int fallback) => a.Properties.TryGetValue(key, out string? v) ? OptionParser.Integer(v) : fallback;
        bool fixedLayout = kind is "PNG8" or "PNG24" or "PNG32" or "PNG48" or "PNG64";
        string? bitDepth = Define("png:bit-depth"), colorType = Define("png:color-type");
        if (bitDepth is "1" or "2" or "4" or "8" or "16") depth = OptionParser.Integer(bitDepth);
        else if (bitDepth is not null) settings.Session.Warn($"ignoring invalid defined png:bit-depth ={bitDepth}");
        if (colorType is "0" or "2" or "3" or "4" or "6") type = OptionParser.Integer(colorType);
        else if (colorType is not null) settings.Session.Warn($"ignoring invalid defined png:color-type ={colorType}");
        bool byType = type < 0;
        if (byType)
            type = settings.ImageType switch { ImageType.TrueColor => Rgb, ImageType.TrueColorAlpha => Rgba, ImageType.Palette or ImageType.PaletteAlpha => Palette, _ => -1 };

        using Image image = CoderSupport.ToRgbCompatible(source);
        if (kind == "PNG8") ImageTypes.SetType(image, image.HasAlpha ? ImageType.PaletteAlpha : ImageType.Palette, settings);
        int samples = a.Depth > 8 ? 16 : 8;
        bool isRounded = false;
        if (fixedLayout) samples = depth > 8 ? 16 : 8;
        else if (samples == 16 && depth != 16 && (FitsInBytes(image) || (isRounded = depth != 0))) samples = 8;
        // The original rounds to 8 bits with SetImageDepth(), which diffuses errors if -dither asks for it. For PNG8 that
        // undoes the quantisation just made, so that the colours have to be reduced again.
        if (samples == 8 && !isRounded && type != Rgba && "FloydSteinberg".Equals(settings.Dither, StringComparison.OrdinalIgnoreCase) && !FitsInBytes(image))
            ImageTypes.SetDepth(image, 8, settings.Dither);
        int size = samples / 8;
        SampleLayout layout = SampleConversion.LayoutOf(image);
        SampleFormat sampleFormat = samples == 8 ? SampleFormat.UInt8 : SampleFormat.UInt16BigEndian;
        using PooledBufferWriter packed = new(CoderSupport.Size((long)SampleConversion.RowBytes(image.Width, layout, sampleFormat) * image.Height));
        CoderSupport.PackRows(image, packed, SampleConversion.RowBytes(image.Width, layout, sampleFormat), layout, sampleFormat);
        Census census = Scan(packed.WrittenSpan, layout, size);
        for (int step = 0; kind == "PNG8" && step < 5; step++)
        {
            if (step == 0)
            {
                if (census.Semitransparent == 0 && census.Transparent <= 1) continue;
                HideTransparentPixels(image);
            }
            else if (census.Exact) break;
            else ReduceColors(image, step);
            packed.Clear();
            CoderSupport.PackRows(image, packed, SampleConversion.RowBytes(image.Width, layout, sampleFormat), layout, sampleFormat);
            census = Scan(packed.WrittenSpan, layout, size);
        }
        // -type only decides when there is no palette; an explicit color type always does.
        if (byType && census.Exact && (!census.HasColor || samples == 8 && type != Palette || type == Rgba)) type = -1;
        // The original builds a colormap when there are few colours and the type is open or a palette, and adds the alpha channel that a type
        // asks for. Both count as a change like other conversions. It makes generated images late.
        bool changed = source.IsTainted || a.IsGenerated || kind == "PNG8" || census.Exact && (fixedLayout || byType || type == Palette) || type >= GrayAlpha && !image.HasAlpha || ImageTypes.IsIndexed(source) || !ReferenceEquals(image, source) && image.Colorspace != source.Colorspace;
        Metadata metadata = new(output, settings, a, changed, embedding?.Without);
        // Without a colour key, transparency needs a channel.
        int asked = byType ? -1 : type;
        bool isReplaced = false;
        if (!fixedLayout && census.Transparent + census.Semitransparent > 0 && metadata.Excludes("tRNS"))
        {
            type = census.HasColor ? Rgba : GrayAlpha;
            isReplaced = asked >= 0 && type != asked;
            asked = type;
        }
        if (embedding is not null)
        {
            if (type >= GrayAlpha) embedding.ColorType = type;
            else if (embedding.ColorType >= 0) type = embedding.ColorType;
        }
        Plan plan = Decide(census, layout, samples, type, depth, fixedLayout, image.HasAlpha);
        if (isReplaced || depth != 0 && plan.Depth != depth || asked is >= 0 and not Rgba && plan.Type != asked && !(asked == GrayAlpha && plan.Type == Gray))
            settings.Session.Warn($"Cannot write image with defined png:bit-depth or png:color-type. `{a.FileName}'");

        if (embedding is null) output.Write(PngCoder.Signature);
        bool difference = embedding is not null && plan.Type is Rgb or Rgba && FilterOf(settings, Define) == 7;
        bool interlaced = settings.Interlace is not (null or Interlace.None or Interlace.Undefined);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], image.Height);
        header[8] = (byte)plan.Depth;
        header[9] = (byte)plan.Type;
        header[10] = 0;
        header[11] = difference ? (byte)64 : (byte)0;
        header[12] = interlaced ? (byte)1 : (byte)0;
        Chunk(output, "IHDR"u8, header);
        metadata.WriteBeforePalette(plan.Type);
        if (plan.Type == Palette) WritePalette(output, census, plan, size, metadata.Excludes("tRNS"));
        else if (plan.TransparentKey is { } key && !metadata.Excludes("tRNS")) WriteTransparentKey(output, key, plan, size);
        metadata.WriteAfterPalette(image, plan.Type, plan.Depth, plan.Type == Palette ? census.Colors : null, size);

        WritePixels(output, image.Width, image.Height, packed.WrittenMemory, layout, size, plan, census, interlaced, settings, Define, difference);
        Chunk(output, "IEND"u8, default);
    }

    /// <summary>PNG8 has one transparent colour: everything below half becomes transparent background colour, the rest opaque.</summary>
    private static void HideTransparentPixels(Image image)
    {
        PixelColor background = image.Attributes.Background with { Alpha = Quantum.Transparent };
        int n = image.Channels;
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> row = image.MutableRow(y);
            for (int i = 0; i < row.Length; i += n)
                if (row[i + n - 1] < Quantum.Opaque / 2) image.SetPixel(row.Slice(i, n), background);
                else row[i + n - 1] = Quantum.Opaque;
        }
    }

    /// <summary>
    /// Cuts opaque pixels and the background to 4 bits per sample (step 1), to 3 (step 2) and blue to 2 (step 3). That can
    /// leave 256 colours and the transparent one; then the darkest red goes (step 4).
    /// </summary>
    private static void ReduceColors(Image image, int step)
    {
        Span<float> levels = stackalloc float[256];
        for (int i = 0; i < 256; i++)
            levels[i] = Quantum.FromByte((byte)(step switch
            {
                1 => (i & 0xf0) | (i & 0xf0) >> 4,
                2 => (i & 0xe0) | (i & 0xe0) >> 3 | (i & 0xe0) >> 6,
                _ => (i & 0xc0) * 0x55 >> 6,
            }));
        Span<float> background = stackalloc float[4];
        PixelColor b = image.Attributes.Background;
        (background[0], background[1], background[2], background[3]) = ((float)b.Red, (float)b.Green, (float)b.Blue, Quantum.Opaque);
        Cut(background, 3, 4, levels);
        image.Attributes.Background = b with { Red = background[0], Green = background[1], Blue = background[2] };
        for (int y = 0; y < image.Height; y++) Cut(image.MutableRow(y), image.ColorChannels, image.Channels, levels);

        void Cut(Span<float> row, int colors, int channels, ReadOnlySpan<float> levels)
        {
            for (int i = 0; i < row.Length; i += channels)
            {
                if (channels > colors && row[i + colors] != Quantum.Opaque) continue;
                Span<float> p = row.Slice(i, colors);
                if (step < 3) for (int c = 0; c < p.Length; c++) p[c] = levels[Quantum.ToByte(p[c])];
                else if (step == 3) p[^1] = levels[Quantum.ToByte(p[^1])];
                else if (colors == 3 && Quantum.ToByte(p[0]) == 0x49 && Quantum.ToByte(p[1]) == 0 && Quantum.ToByte(p[2]) == 0) p[0] = Quantum.FromByte(0x24);
            }
        }
    }

    private readonly record struct Plan(int Type, int Depth, ulong? TransparentKey);

    /// <summary>The colour type decisions of WriteOnePNGImage(), without the libpng plumbing.</summary>
    private static Plan Decide(Census c, SampleLayout layout, int samples, int type, int depth, bool fixedLayout, bool hasAlpha)
    {
        bool translucent = c.Transparent + c.Semitransparent > 0;
        if (type == Palette)
        {
            if (!c.Exact) throw new MagickException("cannot write PNG8 or color-type 3: the image has more than 256 colors");
            return new(Palette, Math.Max(depth, PaletteDepth(c.Count)), null);
        }
        if (type >= 0)
        {
            // An explicitly requested type is honoured unless it would lose colour.
            if (type == Gray && c.HasColor) type = Rgb;
            if (type == GrayAlpha && c.HasColor) type = Rgba;
            int bits = samples;
            if (type == Gray && !hasAlpha && !c.HasNonBilevel) bits = 1;
            else if (type == Gray && c.Exact && samples == 8) bits = GrayDepth(c);
            bits = Math.Max(bits, depth);
            return new(type, bits, type < GrayAlpha && translucent ? c.TransparentColor : null);
        }
        // Fewer than 257 colours: one of them being transparent can be expressed by a colour key.
        bool key = c is { Exact: true, Transparent: 1, Semitransparent: 0 } && KeyIsUnique(c);
        bool matte = hasAlpha && (c.Exact ? translucent : true);
        if (!c.HasColor)
        {
            if (matte && !key) return new(GrayAlpha, samples, null);
            int bits = !hasAlpha && !c.HasNonBilevel ? 1 : samples == 8 && c.Exact ? GrayDepth(c) : samples;
            return new(Gray, Math.Max(bits, depth), matte ? c.TransparentColor : null);
        }
        if (c.Exact && samples == 8 && depth <= 8) return new(Palette, Math.Max(depth, PaletteDepth(c.Count)), null);
        if (matte && !key) return new(Rgba, Math.Max(samples, depth), null);
        return new(Rgb, Math.Max(samples, depth), matte ? c.TransparentColor : null);
    }

    private static int PaletteDepth(int colors) => colors <= 2 ? 1 : colors <= 4 ? 2 : colors <= 16 ? 4 : 8;

    /// <summary>Smallest depth that represents every gray level exactly by bit replication.</summary>
    private static int GrayDepth(Census c)
    {
        if (c.Count > 16) return 8;
        int depth = 1;
        for (int i = 0; i < c.Count; i++)
        {
            int v = (int)(c.Colors[i] >> 48) & 0xff;
            if (v % 17 != 0) return 8;
            if (v % 85 != 0) depth = 4;
            else if (v % 255 != 0) depth = Math.Max(depth, 2);
        }
        return depth;
    }

    private static bool KeyIsUnique(Census c)
    {
        for (int i = 1; i < c.Count; i++) if (c.Colors[i] >> 16 == c.Colors[0] >> 16) return false;
        return true;
    }

    /// <summary>LosslessReduceDepthOK(): every colour sample is an exact 8-bit value.</summary>
    private static bool FitsInBytes(Image image)
    {
        int bad = 0, colors = image.ColorChannels, channels = image.Channels;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to && Volatile.Read(ref bad) == 0; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                if (channels == colors)
                {
                    int n = Vector<float>.Count;
                    for (; s.Length >= n; s = s[n..])
                    {
                        Vector<float> v = new(s), r = Vector.Round(v / new Vector<float>(257f)) * 257f;
                        if (!Vector.EqualsAll(v, r) || Vector.GreaterThanAny(v, new Vector<float>(65535f)) || Vector.LessThanAny(v, Vector<float>.Zero)) { Volatile.Write(ref bad, 1); return; }
                    }
                }
                for (int i = 0; i < s.Length; i += channels)
                    for (int c = i; c < Math.Min(i + colors, s.Length); c++)
                        if (Quantum.ToByte(s[c]) * 257f != s[c]) { Volatile.Write(ref bad, 1); return; }
            }
        });
        return bad == 0;
    }

    /// <summary>
    /// Counts colours and looks for colour, intermediate grays and transparency. Stops as soon as nothing that is still
    /// unknown can change the outcome.
    /// </summary>
    private static Census Scan(ReadOnlySpan<byte> p, SampleLayout layout, int size)
    {
        Census c = new();
        ColorTable opaque = new(), semi = new(), clear = new();
        int channels = SampleConversion.ChannelCount(layout), step = channels * size;
        bool gray = channels <= 2, alpha = channels is 2 or 4, counting = true;
        ulong max = size == 1 ? 0xffu : 0xffffu, previous = 0;
        bool any = false;
        for (; p.Length >= step; p = p[step..])
        {
            ulong key;
            if (size == 1)
                key = channels switch
                {
                    1 => p[0] * 0x0001000100010000ul | 0xff,
                    2 => p[0] * 0x0001000100010000ul | p[1],
                    3 => (ulong)p[0] << 48 | (ulong)p[1] << 32 | (uint)p[2] << 16 | 0xff,
                    _ => (ulong)p[0] << 48 | (ulong)p[1] << 32 | (uint)p[2] << 16 | p[3],
                };
            else
                key = Key16(p, channels);
            if (any && key == previous) continue;
            any = true;
            previous = key;
            ulong rr = key >> 48, gg = key >> 32 & 0xffff, bb = key >> 16 & 0xffff, aa = key & 0xffff;
            if (rr != gg || gg != bb) c.HasColor = c.HasNonBilevel = true;
            else if (rr != 0 && rr != max) c.HasNonBilevel = true;
            if (aa == max) { if (opaque.Count < 257) opaque.Add(key); }
            else if (aa == 0)
            {
                if (clear.Count == 0) c.TransparentColor = key;
                if (clear.Count < 257) clear.Add(key);
            }
            else if (semi.Count < 257) semi.Add(key);
            if (counting && opaque.Count + semi.Count + clear.Count > 256)
            {
                counting = false;
                // With too many colours only gray against colour and "any transparency at all" matter.
            }
            if (!counting && (c.HasColor || gray && c.HasNonBilevel) && (!alpha || clear.Count > 0)) break;
        }
        (c.Opaque, c.Semitransparent, c.Transparent) = (opaque.Count, semi.Count, clear.Count);
        if (c.Exact) c.Colors = [.. clear.Keys.AsSpan(0, clear.Count), .. semi.Keys.AsSpan(0, semi.Count), .. opaque.Keys.AsSpan(0, opaque.Count)];
        return c;
    }

    /// <summary>A pixel of 16-bit samples as R, G, B, A.</summary>
    private static ulong Key16(ReadOnlySpan<byte> p, int channels)
    {
        ulong r = BinaryPrimitives.ReadUInt16BigEndian(p);
        return channels switch
        {
            1 => r * 0x0001000100010000ul | 0xffff,
            2 => r * 0x0001000100010000ul | BinaryPrimitives.ReadUInt16BigEndian(p[2..]),
            3 => r << 48 | (ulong)BinaryPrimitives.ReadUInt16BigEndian(p[2..]) << 32 | (uint)BinaryPrimitives.ReadUInt16BigEndian(p[4..]) << 16 | 0xffff,
            _ => BinaryPrimitives.ReadUInt64BigEndian(p),
        };
    }

    private static void WritePalette(IBufferWriter<byte> output, Census c, Plan plan, int size, bool excludeAlpha)
    {
        Span<byte> palette = stackalloc byte[768], alpha = stackalloc byte[256];
        byte Level(ulong sample) => size == 1 ? (byte)sample : Quantum.ToByte((ushort)sample);
        int translucent = c.Transparent + c.Semitransparent;
        for (int i = 0; i < c.Count; i++)
        {
            ulong k = c.Colors[i];
            palette[3 * i] = Level(k >> 48);
            palette[3 * i + 1] = Level(k >> 32);
            palette[3 * i + 2] = Level(k >> 16);
            alpha[i] = Level(k);
        }
        Chunk(output, "PLTE"u8, palette[..(3 * c.Count)]);
        if (translucent > 0 && !excludeAlpha) Chunk(output, "tRNS"u8, alpha[..translucent]);
    }

    private static void WriteTransparentKey(IBufferWriter<byte> output, ulong key, Plan plan, int size)
    {
        Span<byte> t = stackalloc byte[6];
        int Level(int shift)
        {
            int v = (int)(key >> shift & 0xffff);
            return plan.Depth < 8 ? v * ((1 << plan.Depth) - 1) / 255 : plan.Depth == 16 && size == 1 ? v * 257 : v;
        }
        BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)Level(48));
        BinaryPrimitives.WriteUInt16BigEndian(t[2..], (ushort)Level(32));
        BinaryPrimitives.WriteUInt16BigEndian(t[4..], (ushort)Level(16));
        Chunk(output, "tRNS"u8, plan.Type == Gray ? t[..2] : t);
    }

    internal static void Chunk(IBufferWriter<byte> output, ReadOnlySpan<byte> name, ReadOnlySpan<byte> body)
    {
        Span<byte> t = output.GetSpan(body.Length + 12);
        BinaryPrimitives.WriteInt32BigEndian(t, body.Length);
        name.CopyTo(t[4..]);
        body.CopyTo(t[8..]);
        BinaryPrimitives.WriteUInt32BigEndian(t[(8 + body.Length)..], Crc32.HashToUInt32(t.Slice(4, body.Length + 4)));
        output.Advance(body.Length + 12);
    }

    private static int FilterOf(MagickSettings settings, Func<string, string?> define)
        => define("png:compression-filter") is { } v && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n
            : (settings.Quality is > 0 and { } q ? q : 75) % 10;

    /// <summary>-quality and png:compression-* as WriteOnePNGImage() reads them. Filter 5 is adaptive.</summary>
    private static (int Level, ZLibCompressionStrategy Strategy, int Filter) Compression(MagickSettings settings, Func<string, string?> define, int type, int depth)
    {
        int quality = settings.Quality is > 0 and { } q ? q : 75;
        int level = Setting("png:compression-level", 9), strategy = Setting("png:compression-strategy", 4), filter = Setting("png:compression-filter", int.MaxValue);
        if (quality <= 9) { if (strategy < 0) strategy = 2; }
        else if (level < 0) level = Math.Min(quality / 10, 9);
        if (strategy < 0 && quality % 10 >= 8) strategy = 3;
        if (filter < 0) filter = quality % 10;
        // What the original's png_set_filter() calls amount to, measured on its output: libpng replaces "no filters" by its
        // default when the header is written (adaptive, or none for palettes and packed samples), and treats 1 to 4, which
        // are filter numbers and not the masks it expects, as unfiltered.
        bool byDefault = type != Palette && depth >= 8;
        filter = filter switch
        {
            >= 1 and <= 4 => 0,
            5 => type is Gray or Palette || quality < 50 ? byDefault ? 5 : 0 : 5,
            6 or 9 => 5,
            _ => byDefault ? 5 : 0,
        };
        // Z_FILTERED whenever a filter may be used.
        if (strategy < 0) strategy = filter == 0 ? 0 : 1;
        return (level < 0 ? 6 : level, (ZLibCompressionStrategy)strategy, filter);

        int Setting(string key, int max) => define(key) is { } v && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= max ? n : -1;
    }

    private static void WritePixels(IBufferWriter<byte> output, int width, int height, ReadOnlyMemory<byte> packed, SampleLayout layout, int size,
        Plan plan, Census census, bool interlaced, MagickSettings settings, Func<string, string?> define, bool difference)
    {
        (int level, ZLibCompressionStrategy strategy, int filter) = Compression(settings, define, plan.Type, plan.Depth);
        int channels = plan.Type switch { Gray or Palette => 1, GrayAlpha => 2, Rgb => 3, _ => 4 };
        RowPacker packer = new(packed, layout, size, plan, census, width) { IsDifference = difference, IsMinWhite = QuantumFormat.AsksForMinWhite(settings) };
        int bits = channels * plan.Depth;
        List<(int X, int Y, int Dx, int Dy, int Width, int Height)> passes = [];
        if (!interlaced) passes.Add((0, 0, 1, 1, width, height));
        else
            for (int i = 0; i < 7; i++)
            {
                (int px, int py, int dx, int dy) = (PngDecoder.PassX[i], PngDecoder.PassY[i], PngDecoder.PassDx[i], PngDecoder.PassDy[i]);
                if (px < width && py < height) passes.Add((px, py, dx, dy, (width - px + dx - 1) / dx, (height - py + dy - 1) / dy));
            }
        long total = 0;
        foreach (var p in passes) total += (((long)p.Width * bits + 7) / 8 + 1) * p.Height;
        byte[] filtered = Zlib.Pool.Rent(CoderSupport.Size(total));
        try
        {
            int start = 0;
            foreach (var p in passes)
            {
                int row = (int)(((long)p.Width * bits + 7) / 8), offset = start;
                RowParallel.ForRange(p.Height, row * (filter == 5 ? 4L : 1L), (from, to) => FilterRows(packer, p, from, to, filtered.AsMemory(offset), row, Math.Max(1, bits / 8), filter));
                start += (row + 1) * p.Height;
            }
            Zlib.Compress(filtered.AsMemory(0, (int)total), level, strategy, piece =>
            {
                Chunk(output, "IDAT"u8, piece.Span);
            });
        }
        finally { Zlib.Pool.Return(filtered); }
    }

    private static void FilterRows(RowPacker packer, (int X, int Y, int Dx, int Dy, int Width, int Height) pass, int from, int to,
        Memory<byte> filtered, int row, int bpp, int filter)
    {
        const int Lead = 8;
        int stride = row + Lead;
        byte[] scratch = Zlib.Pool.Rent(CoderSupport.Size(4L * stride + pass.Width * 8L));
        try
        {
            scratch.AsSpan(0, 4 * stride).Clear();
            Span<byte> prior = scratch.AsSpan(0, stride), current = scratch.AsSpan(stride, stride);
            Span<byte> best = scratch.AsSpan(2 * stride, row), trial = scratch.AsSpan(3 * stride, row), wide = scratch.AsSpan(4 * stride, pass.Width * 8);
            if (from > 0 && filter > 1) packer.Pack(pass.Y + (from - 1) * pass.Dy, pass.X, pass.Dx, pass.Width, prior[Lead..], wide);
            for (int y = from; y < to; y++)
            {
                packer.Pack(pass.Y + y * pass.Dy, pass.X, pass.Dx, pass.Width, current[Lead..], wide);
                Span<byte> t = filtered.Span.Slice(y * (row + 1), row + 1);
                if (filter == 0) current[Lead..].CopyTo(t[1..]);
                else if (filter < 5) PngFilters.Filter(filter, current, prior, t[1..], bpp, long.MaxValue);
                else
                {
                    long least = long.MaxValue;
                    // The first row has nothing above it, so only "none" and "sub" differ from the others.
                    int candidates = y == 0 ? 2 : 5;
                    for (int f = 0; f < candidates; f++)
                    {
                        long sum = PngFilters.Filter(f, current, prior, trial, bpp, least);
                        if (sum >= least) continue;
                        least = sum;
                        t[0] = (byte)f;
                        Span<byte> swap = best;
                        best = trial;
                        trial = swap;
                    }
                    best.CopyTo(t[1..]);
                }
                if (filter < 5) t[0] = (byte)filter;
                Span<byte> previous = prior;
                prior = current;
                current = previous;
            }
        }
        finally { Zlib.Pool.Return(scratch); }
    }

    /// <summary>Produces PNG rows (before filtering) from the packed image, optionally subsampled for interlacing.</summary>
    private sealed class RowPacker
    {
        private readonly ReadOnlyMemory<byte> _packed;
        private readonly SampleLayout _from, _to;
        private readonly int _size, _depth, _rowBytes, _pixelBytes;
        private readonly bool _widen;
        private readonly ColorTable? _palette;
        public bool IsDifference { get; init; }
        public bool IsMinWhite { get; init; }

        public RowPacker(ReadOnlyMemory<byte> packed, SampleLayout from, int size, Plan plan, Census census, int width)
        {
            (_packed, _from, _size, _depth) = (packed, from, size, plan.Depth);
            _to = plan.Type switch { Gray or Palette => SampleLayout.Gray, GrayAlpha => SampleLayout.GrayAlpha, Rgb => SampleLayout.Rgb, _ => SampleLayout.Rgba };
            _pixelBytes = SampleConversion.ChannelCount(from) * size;
            _rowBytes = width * _pixelBytes;
            _widen = plan.Depth == 16 && size == 1;
            if (plan.Type != Palette) return;
            _palette = new();
            foreach (ulong k in census.Colors) _palette.Add(k);
        }

        /// <param name="wide">Scratch of 8 bytes per pixel.</param>
        public void Pack(int y, int x0, int dx, int width, Span<byte> target, Span<byte> wide)
        {
            PackPlain(y, x0, dx, width, target, wide);
            if (IsMinWhite && _palette is null && _to is SampleLayout.Gray or SampleLayout.GrayAlpha) Invert(target, width);
            if (!IsDifference) return;
            int bpp = SampleConversion.ChannelCount(_to) * _depth / 8;
            PngFilters.SubtractGreen(target[..(width * bpp)], bpp, _depth);
        }

        private void Invert(Span<byte> t, int width)
        {
            int size = Math.Max(_depth / 8, 1), step = _to == SampleLayout.GrayAlpha ? 2 * size : size;
            t = t[..(_depth < 8 ? (width * _depth + 7) / 8 : width * step)];
            for (; t.Length > 0; t = t[step..]) for (int i = 0; i < size; i++) t[i] ^= 255;
        }

        private void PackPlain(int y, int x0, int dx, int width, Span<byte> target, Span<byte> wide)
        {
            ReadOnlySpan<byte> s = _packed.Span.Slice(y * _rowBytes, _rowBytes);
            if (dx > 1)
            {
                // Subsample in place of the scratch's first half, then continue as for a full row.
                Span<byte> t = wide[..(width * _pixelBytes)];
                for (int i = 0, o = x0 * _pixelBytes; i < t.Length; i += _pixelBytes, o += dx * _pixelBytes)
                    s.Slice(o, _pixelBytes).CopyTo(t[i..]);
                s = t;
            }
            if (_palette is not null) { PackIndices(s, width, target); return; }
            int samples = width * SampleConversion.ChannelCount(_to);
            if (!_widen && _depth >= 8)
            {
                if (_from == _to) s.CopyTo(target);
                else SampleConversion.Swizzle(s, _from, target[..(samples * _size)], _to, _size);
                return;
            }
            if (_widen)
            {
                byte[] narrow = Zlib.Pool.Rent(samples);
                Span<byte> n = narrow.AsSpan(0, samples);
                if (_from == _to) s.CopyTo(n); else SampleConversion.Swizzle(s, _from, n, _to);
                for (int i = 0; i < n.Length; i++) target[2 * i] = target[2 * i + 1] = n[i];
                Zlib.Pool.Return(narrow);
                return;
            }
            // Gray below 8 bits: the top bits, since every level is a bit replication.
            int shift = 8 - _depth, per = 8 / _depth;
            for (int x = 0, o = 0; x < width; o++)
            {
                int b = 0;
                for (int k = 0; k < per; k++, x++) b = b << _depth | (x < width ? s[x * _pixelBytes] >> shift : 0);
                target[o] = (byte)b;
            }
        }

        private void PackIndices(ReadOnlySpan<byte> s, int width, Span<byte> target)
        {
            ulong previous = 0;
            int index = -1, channels = SampleConversion.ChannelCount(_from), b = 0, filled = 0, o = 0;
            for (int x = 0; x < width; x++, s = s[_pixelBytes..])
            {
                ulong key;
                if (_size == 1)
                    key = channels switch
                    {
                        1 => s[0] * 0x0001000100010000ul | 0xff,
                        2 => s[0] * 0x0001000100010000ul | s[1],
                        3 => (ulong)s[0] << 48 | (ulong)s[1] << 32 | (uint)s[2] << 16 | 0xff,
                        _ => (ulong)s[0] << 48 | (ulong)s[1] << 32 | (uint)s[2] << 16 | s[3],
                    };
                else key = Key16(s, channels);
                if (index < 0 || key != previous) { index = _palette!.Add(key); previous = key; }
                if (_depth == 8) { target[x] = (byte)index; continue; }
                b = b << _depth | index;
                if ((filled += _depth) == 8) { target[o++] = (byte)b; b = filled = 0; }
            }
            if (filled > 0) target[o] = (byte)(b << 8 - filled);
        }
    }

    /// <summary>Everything that is not pixels, in the order the original writes it.</summary>
    private sealed class Metadata(IBufferWriter<byte> output, MagickSettings settings, ImageAttributes a, bool changed, IReadOnlyCollection<string>? without)
    {
        private readonly HashSet<string> _excluded = without is null ? Exclusions(settings, a) : new(without, StringComparer.OrdinalIgnoreCase);

        public bool Excludes(string chunk) => _excluded.Contains(chunk);

        private static readonly string[] All = ["bKGD", "caNv", "cHRM", "date", "eXIf", "gAMA", "iCCP", "oFFs", "pHYs", "sRGB", "tEXt", "tIME", "tRNS", "zCCP", "zTXt"];

        private static HashSet<string> Exclusions(MagickSettings settings, ImageAttributes a)
        {
            HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in (string[])["png:exclude-chunks", "png:exclude-chunk", "png:include-chunks", "png:include-chunk"])
            {
                if ((settings.Option(key) ?? a.Artifacts.GetValueOrDefault(key)) is not { } list) continue;
                bool exclude = key.StartsWith("png:ex", StringComparison.Ordinal);
                foreach (string name in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    string n = name.ToLowerInvariant();
                    if (n is "all" or "none") { if (exclude == (n == "all")) set.UnionWith(All); else set.Clear(); }
                    else if (exclude) set.Add(name);
                    else set.Remove(name);
                }
            }
            return set;
        }

        /// <summary>An ICC profile is written twice, as a chunk and as text: libpng drops chunks that do not fit the colour type.</summary>
        private bool _keepsIcc;

        private bool Fits(byte[] icc, int type)
        {
            if (icc.Length < 132 || (icc.Length & 3) != 0 && icc[8] > 3 || BinaryPrimitives.ReadUInt32BigEndian(icc) != icc.Length) return false;
            ReadOnlySpan<byte> s = icc, space = s.Slice(16, 4), use = s.Slice(12, 4);
            if (!s[36..].StartsWith("acsp"u8) || BinaryPrimitives.ReadUInt32BigEndian(s[64..]) >= 0xffff || use.SequenceEqual("abst"u8) || use.SequenceEqual("link"u8)
                || !s[20..].StartsWith("XYZ "u8) && !s[20..].StartsWith("Lab "u8)) return false;
            bool isColor = (type & Rgb) != 0;
            string? problem = space.SequenceEqual("RGB "u8) ? isColor ? null : "RGB color space not permitted on grayscale PNG"
                : space.SequenceEqual("GRAY"u8) ? isColor ? "Gray color space not permitted on RGB PNG" : null : "invalid ICC profile color space";
            if (problem is not null) settings.Session.Warn($"profile 'icc': '{CoderSupport.Latin1(space)}': {problem} `{a.FileName}'");
            return problem is null;
        }

        public void WriteBeforePalette(int type)
        {
            double gamma = a.Gamma;
            bool icc = false;
            if (a.Profiles.TryGetValue("icc", out byte[]? profile) || a.Profiles.TryGetValue("icm", out profile))
            {
                bool standard = settings.Option("png:preserve-iCCP") is null && !Excludes("sRGB") && PngDecoder.IsStandardRgbProfile(profile);
                if (standard)
                {
                    if (!Excludes("gAMA") && gamma > 0) WriteGamma(gamma);
                    Chunk(output, "sRGB"u8, [a.RenderingIntent switch { RenderingIntent.Relative => 1, RenderingIntent.Saturation => 2, RenderingIntent.Absolute => 3, _ => 0 }]);
                    return;
                }
                _keepsIcc = icc = !Excludes("iCCP") && !(Excludes("tEXt") && Excludes("zTXt"));
                if (icc && Fits(profile, type))
                {
                    using PooledBufferWriter w = new();
                    w.Write("icc\0\0"u8);
                    Zlib.Compress(profile, 9, ZLibCompressionStrategy.Default, p => w.Write(p.Span));
                    Chunk(output, "iCCP"u8, w.WrittenSpan);
                }
            }
            Span<byte> t = stackalloc byte[32];
            if (!icc && !Excludes("gAMA") && (gamma < 0.45 || gamma > 0.46) && gamma > 0)
                WriteGamma(gamma);
            Chromaticity c = a.Chromaticity;
            if (!Excludes("cHRM") && c.RedX != 0)
            {
                ReadOnlySpan<double> primaries = [c.WhiteX, c.WhiteY, c.RedX, c.RedY, c.GreenX, c.GreenY, c.BlueX, c.BlueY];
                for (int i = 0; i < 8; i++) BinaryPrimitives.WriteInt32BigEndian(t[(4 * i)..], (int)Math.Floor(Math.Clamp(primaries[i], -20000, 20000) * 100000 + 0.5));
                Chunk(output, "cHRM"u8, t);
            }

            void WriteGamma(double value)
            {
                Span<byte> g = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(g, (uint)Math.Min(value * 100000 + 0.5, int.MaxValue));
                Chunk(output, "gAMA"u8, g);
            }
        }

        /// <summary>What sscanf() finds of "%d-%d-%dT%d:%d:%d%d:%d".</summary>
        private static int DateFields(string date)
        {
            const string After = "--T:: :";
            int at = 0;
            for (int found = 0; ; found++)
            {
                while (at < date.Length && char.IsWhiteSpace(date[at])) at++;
                int start = at;
                if (at < date.Length && (date[at] is '+' or '-')) at++;
                int digits = at;
                while (at < date.Length && char.IsAsciiDigit(date[at])) at++;
                if (at == digits) return start >= date.Length && found == 0 ? -1 : found;
                if (found == After.Length) return found + 1;
                if (After[found] == ' ') continue;
                if (at >= date.Length || date[at] != After[found]) return found + 1;
                at++;
            }
        }

        /// <param name="palette">Colours of a palette image, else null.</param>
        public void WriteAfterPalette(Image image, int type, int depth, ulong[]? palette, int size)
        {
            Span<byte> t = stackalloc byte[16];
            if (!Excludes("bKGD")) WriteBackground(type, depth, palette, size);
            if (!Excludes("pHYs") && a.ResolutionX != 0 && a.ResolutionY != 0)
            {
                double scale = a.Units switch { ResolutionUnits.PixelsPerInch => 100 / 2.54, ResolutionUnits.PixelsPerCentimeter => 100, _ => 1 };
                BinaryPrimitives.WriteUInt32BigEndian(t, (uint)Math.Clamp(scale * a.ResolutionX + 0.5, 0, int.MaxValue));
                BinaryPrimitives.WriteUInt32BigEndian(t[4..], (uint)Math.Clamp(scale * a.ResolutionY + 0.5, 0, int.MaxValue));
                t[8] = a.Units is ResolutionUnits.PixelsPerInch or ResolutionUnits.PixelsPerCentimeter ? (byte)1 : (byte)0;
                Chunk(output, "pHYs"u8, t[..9]);
            }
            if (!Excludes("eXIf") && a.Profiles.TryGetValue("exif", out byte[]? exif) && exif.Length >= 7)
                Chunk(output, "eXIf"u8, exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif.AsSpan(6) : exif);
            if (a.Orientation != Orientation.Undefined) Chunk(output, "orNT"u8, [(byte)a.Orientation]);
            Rect page = a.Page;
            bool virtualCanvas = page.X != 0 || page.Y != 0 || page.Width != 0 && page.Width != image.Width || page.Height != 0 && page.Height != image.Height;
            if (virtualCanvas && !Excludes("caNv"))
            {
                BinaryPrimitives.WriteInt32BigEndian(t, page.Width);
                BinaryPrimitives.WriteInt32BigEndian(t[4..], page.Height);
                BinaryPrimitives.WriteInt32BigEndian(t[8..], page.X);
                BinaryPrimitives.WriteInt32BigEndian(t[12..], page.Y);
                Chunk(output, "caNv"u8, t);
            }
            else if (!Excludes("oFFs") && (page.X != 0 || page.Y != 0))
            {
                BinaryPrimitives.WriteInt32BigEndian(t, page.X);
                BinaryPrimitives.WriteInt32BigEndian(t[4..], page.Y);
                t[8] = 0;
                Chunk(output, "oFFs"u8, t[..9]);
            }
            // The time in the file is that of writing, but only images that have a date get one: that of the pixels once they have changed.
            string? date = Excludes("tIME") ? null : changed ? a.Properties.GetValueOrDefault("date:modify") : settings.Option("png:tIME") ?? a.Properties.GetValueOrDefault("png:tIME");
            if (date is not null && DateFields(date) is < 6 and int fields)
                settings.Session.Error($"Invalid date format specified for png:tIME `{a.FileName}' (ret={fields})");
            else if (date is not null)
            {
                DateTime now = DateTime.UtcNow;
                BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)now.Year);
                (t[2], t[3], t[4], t[5], t[6]) = ((byte)now.Month, (byte)now.Day, (byte)now.Hour, (byte)now.Minute, (byte)now.Second);
                Chunk(output, "tIME"u8, t[..7]);
            }
            if (Excludes("tEXt") && Excludes("zTXt")) return;
            if (!Excludes("iCCP") || !Excludes("zCCP"))
                foreach ((string name, byte[] profile) in a.Profiles)
                    if (name.ToLowerInvariant() is not "exif" and var kind && (_keepsIcc || kind is not ("icc" or "icm"))) WriteRawProfile(name, profile);
            foreach ((string key, string value) in a.Properties) WriteProperty(key, value);
        }

        private void WriteBackground(int type, int depth, ulong[]? palette, int size)
        {
            Span<byte> t = stackalloc byte[6];
            PixelColor b = a.Background;
            if (palette is not null)
            {
                // Only written when the background is one of the colours.
                for (int i = 0; i < palette.Length; i++)
                    if (size == 1 && (palette[i] >> 48) * 257 == b.Red && (palette[i] >> 32 & 0xffff) * 257 == b.Green && (palette[i] >> 16 & 0xffff) * 257 == b.Blue)
                    {
                        t[0] = (byte)i;
                        Chunk(output, "bKGD"u8, t[..1]);
                        return;
                    }
                return;
            }
            int max = (1 << depth) - 1;
            if (type is Gray or GrayAlpha)
            {
                BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)SampleConversion.ToLevel((float)b.Green, max));
                Chunk(output, "bKGD"u8, t[..2]);
                return;
            }
            BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)SampleConversion.ToLevel((float)b.Red, max));
            BinaryPrimitives.WriteUInt16BigEndian(t[2..], (ushort)SampleConversion.ToLevel((float)b.Green, max));
            BinaryPrimitives.WriteUInt16BigEndian(t[4..], (ushort)SampleConversion.ToLevel((float)b.Blue, max));
            Chunk(output, "bKGD"u8, t);
        }

        private void WriteRawProfile(string name, byte[] profile)
        {
            StringBuilder s = new(profile.Length * 2 + profile.Length / 36 + 64);
            s.Append(CultureInfo.InvariantCulture, $"\n{name}\n{profile.Length,8}");
            for (int i = 0; i < profile.Length; i += 36)
                s.Append('\n').Append(Convert.ToHexStringLower(profile.AsSpan(i, Math.Min(36, profile.Length - i))));
            s.Append('\n');
            WriteText("Raw profile type " + name, s.ToString());
        }

        private void WriteProperty(string key, string value)
        {
            string k = key.ToLowerInvariant();
            if (k.StartsWith("png:", StringComparison.Ordinal) || k.StartsWith("jpeg:", StringComparison.Ordinal)) return;
            if (!Excludes("pHYs") && k is "exif:resolutionunit" or "exif:xresolution" or "exif:yresolution" or "tiff:resolutionunit" or "tiff:xresolution"
                or "tiff:yresolution" or "density" or "units") return;
            if (Excludes("date") && k.StartsWith("date:", StringComparison.Ordinal)) return;
            WriteText(key, value);
        }

        private void WriteText(string key, string value)
        {
            if (key.Length is 0 or > 79) return;
            byte[] body = Encoding.UTF8.GetBytes(value);
            bool international = !System.Text.Ascii.IsValid(body);
            bool plain = string.Equals(settings.Compression, "None", StringComparison.OrdinalIgnoreCase)
                || (settings.Compression is null || settings.Compression.Equals("Undefined", StringComparison.OrdinalIgnoreCase)) && body.Length < 128;
            if (Excludes("tEXt")) plain = false;
            else if (Excludes("zTXt")) plain = true;
            using PooledBufferWriter w = new(value.Length + 256);
            w.Write(key);
            w.WriteByte(0);
            if (international)
            {
                w.WriteByte(plain ? 0 : 1);
                w.WriteByte(0);
                w.WriteByte(0);
                w.WriteByte(0);
            }
            else if (!plain) w.WriteByte(0);
            if (plain) w.Write(body);
            else Zlib.Compress(body, 9, ZLibCompressionStrategy.Default, p => w.Write(p.Span));
            Chunk(output, international ? "iTXt"u8 : plain ? "tEXt"u8 : "zTXt"u8, w.WrittenSpan);
        }
    }
}
