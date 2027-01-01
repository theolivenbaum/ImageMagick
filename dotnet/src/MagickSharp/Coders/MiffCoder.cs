using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterMiff(List<IImageCoder> coders) => coders.Add(new MiffCoder());
}

/// <summary>
/// Magick Image File Format (coders/miff.c): a text header, then big-endian samples that are stored plainly, as runs or
/// deflated, or compressed with bzip2 or LZMA.
/// </summary>
internal sealed class MiffCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MIFF"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h)
        => h.Length >= 14 && Ascii.EqualsIgnoreCase(h[..14], "id=ImageMagick"u8);

    private sealed class Header
    {
        public readonly ImageAttributes Attributes = new() { Compression = "None", Depth = 8, Orientation = Orientation.Undefined };
        public string Id = "", Compression = "none";
        public bool Pseudo, Alpha, Versioned, LittleEndian;
        public bool? Floating;
        public Colorspace Colorspace = Colorspace.sRGB;
        public double Columns, Rows, Colors, MetaChannels;
        public readonly List<string> Profiles = [];
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        List<Image> images = [];
        try
        {
            while (true)
            {
                images.Add(ReadFrame(data, settings, ref r));
                int c;
                do c = r.TryByte(); while (c is >= 0 and (<= 32 or >= 127));
                if (c is not ('i' or 'I')) return images;
                r.Position--;
            }
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Header ReadHeader(ref ByteReader r)
    {
        Header h = new();
        StringBuilder key = new(), value = new();
        int c = r.TryByte();
        while (c is > 32 and < 127 and not ':')
        {
            if (c == '{')
            {
                value.Clear();
                while (true)
                {
                    c = r.TryByte();
                    if (c == '\\') c = r.TryByte();
                    else if (c == '}') break;
                    if (c < 0) break;
                    value.Append((char)c);
                }
                h.Attributes.Properties["comment"] = CoderSupport.Text(value.ToString());
                c = r.TryByte();
            }
            else if (char.IsAsciiLetterOrDigit((char)c))
            {
                key.Clear();
                value.Clear();
                while (c >= 0 && c != '=')
                {
                    if (key.Length < 4095) key.Append((char)c);
                    c = r.TryByte();
                }
                c = r.TryByte();
                bool braces = c == '{';
                if (braces) c = r.TryByte();
                while (c >= 0)
                {
                    if (c == '\\')
                    {
                        c = r.TryByte();
                        if (c < 0) break;
                    }
                    else if (c is '{' or '}') break;
                    value.Append((char)c);
                    c = r.TryByte();
                    if (!braces && IsSpace(c)) break;
                }
                Set(h, CoderSupport.Text(key.ToString()), CoderSupport.Text(value.ToString()));
            }
            else c = r.TryByte();
            while (IsSpace(c)) c = r.TryByte();
        }
        // Old files end the header with ":\n", current ones with ":\x1a"; what else is not a letter ends it, too.
        if (c < 0) throw CoderSupport.Truncated();
        r.Skip(1);
        return h;

        static bool IsSpace(int c) => c is 32 or >= 9 and <= 13;
    }

    private static double Size(string s) => Math.Max(0, OptionParser.Number(s));

    private static void Set(Header h, string key, string v)
    {
        ImageAttributes a = h.Attributes;
        switch (key.ToLowerInvariant())
        {
            case "alpha-trait": h.Alpha = !v.Equals("Undefined", StringComparison.OrdinalIgnoreCase); break;
            case "matte": h.Alpha = v.ToLowerInvariant() is "true" or "on" or "yes" or "1"; break;
            case "background-color": if (ColorParser.TryParse(v, out PixelColor background)) a.Background = background; break;
            case "border-color": if (ColorParser.TryParse(v, out PixelColor border)) a.BorderColor = border; break;
            case "mattecolor": if (ColorParser.TryParse(v, out PixelColor matte)) a.MatteColor = matte; break;
            case "class": h.Pseudo = v.Equals("PseudoClass", StringComparison.OrdinalIgnoreCase); break;
            case "colors": h.Colors = Size(v); break;
            case "colorspace":
                if (!OptionParser.TryEnum(v, out Colorspace space)) throw new MagickException($"unsupported MIFF colorspace '{v}'");
                h.Colorspace = space;
                break;
            case "columns": h.Columns = Size(v); break;
            case "rows": h.Rows = Size(v); break;
            case "compression":
                // What is no method at all leaves the image without compression.
                if (!PropertyText.TryCompression(v, out string method)) break;
                h.Compression = method.ToLowerInvariant();
                a.Compression = method;
                break;
            case "delay": a.Delay = Integer(v); break;
            case "type": if (OptionParser.TryEnum(v, out ImageType type)) a.Type = type; break;
            case "depth": a.Depth = Integer(v); break;
            case "dispose": if (OptionParser.TryEnum(v, out DisposeMethod dispose)) a.Dispose = dispose; break;
            case "endian": h.LittleEndian = v.Equals("LSB", StringComparison.OrdinalIgnoreCase); break;
            case "gamma": a.Gamma = OptionParser.Number(v); break;
            case "gravity": if (OptionParser.TryEnum(v, out Gravity gravity)) a.Gravity = gravity; break;
            case "id": h.Id = h.Id.Length == 0 ? v : throw new MagickException("improper image header `'"); break;
            case "iterations": a.Iterations = Integer(v); break;
            case "montage": a.Montage = v; break;
            case "number-meta-channels": h.MetaChannels = Size(v); break;
            case "orientation": if (OptionParser.TryEnum(v, out Orientation orientation)) a.Orientation = orientation; break;
            case "page":
                Rect page = default;
                Geometry.ParseRect(v, ref page);
                a.Page = page;
                break;
            case "pixel-intensity": if (OptionParser.TryEnum(v, out PixelIntensity intensity)) a.Intensity = intensity; break;
            case "profile": if (h.Profiles.Count < 1024) h.Profiles.Add(v); else throw new MagickException("too many profiles"); break;
            case "quality": a.Quality = Integer(v); break;
            case "quantum-format" or "quantum:format": h.Floating = v.Replace("-", "").Equals("FloatingPoint", StringComparison.OrdinalIgnoreCase); break;
            case "resolution":
                GeometryFlags f = Geometry.Parse(v, out GeometryInfo g);
                a.ResolutionX = g.Rho;
                a.ResolutionY = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho;
                break;
            case "scene": a.Scene = Integer(v); break;
            case "ticks-per-second": a.TicksPerSecond = Integer(v); break;
            case "units": if (OptionParser.TryEnum(v, out ResolutionUnits units)) a.Units = units; break;
            case "version": h.Versioned = OptionParser.Number(v) != 0; break;
            case "red-primary": a.Chromaticity = a.Chromaticity with { RedX = Point(v).X, RedY = Point(v).Y }; break;
            case "green-primary": a.Chromaticity = a.Chromaticity with { GreenX = Point(v).X, GreenY = Point(v).Y }; break;
            case "blue-primary": a.Chromaticity = a.Chromaticity with { BlueX = Point(v).X, BlueY = Point(v).Y }; break;
            case "white-point": a.Chromaticity = a.Chromaticity with { WhiteX = Point(v).X, WhiteY = Point(v).Y }; break;
            case "rendering-intent": if (OptionParser.TryEnum(v, out RenderingIntent intent)) a.RenderingIntent = intent; break;
            case "channel-mask": a.ChannelMask = (ChannelMask)Hexadecimal(v); break;
            // Known to the original, but without a counterpart here.
            case "tile-offset" or "number-channels": break;
            default: a.Properties[key] = v; break;
        }

        static (double X, double Y) Point(string s)
        {
            GeometryFlags f = Geometry.Parse(s, out GeometryInfo g);
            return (g.Rho, (f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho);
        }

        // strtoull() with base 16
        static uint Hexadecimal(string s)
        {
            ReadOnlySpan<char> digits = s.AsSpan().TrimStart();
            if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
            ulong n = 0;
            foreach (char c in digits)
            {
                if (!char.IsAsciiHexDigit(c)) break;
                n = n << 4 | (uint)(char.IsAsciiDigit(c) ? c - '0' : (c | 32) - 'a' + 10);
            }
            return (uint)n;
        }

        static int Integer(string s) => (int)Math.Clamp(OptionParser.Number(s), 0, int.MaxValue);
    }

    private static Image ReadFrame(ReadOnlyMemory<byte> data, MagickSettings settings, ref ByteReader r)
    {
        Header h = ReadHeader(ref r);
        ImageAttributes a = h.Attributes;
        if (!h.Id.Equals("ImageMagick", StringComparison.OrdinalIgnoreCase) || a.Depth is < 1 or > 64 || h.Columns < 1 || h.Rows < 1)
            throw new MagickException("improper image header `'");
        if (h.MetaChannels > Image.MaxMetaChannels) throw new MagickException("improper image header `'");
        int meta = (int)h.MetaChannels;
        if (a.Montage is not null)
        {
            int length = data.Span[r.Position..].IndexOf((byte)0);
            if (length < 0) throw CoderSupport.Truncated();
            StringBuilder names = new();
            ReadOnlySpan<byte> s = r.Take(length);
            foreach (Range part in s.Split((byte)0xff)) names.Append(names.Length > 0 ? "\u00ff" : "").Append(Encoding.UTF8.GetString(s[part]));
            a.MontageDirectory = names.ToString();
            r.Skip(1);
        }
        foreach (string name in h.Profiles)
        {
            uint length = r.U32BE();
            if (length > r.Remaining) throw CoderSupport.Truncated();
            if (length > 0) Metadata.ProfileReader.Set(a, name, r.Take((int)length).ToArray());
        }
        int depth = a.Depth <= 8 ? 8 : a.Depth <= 16 ? 16 : a.Depth <= 32 ? 32 : 64, bytes = depth / 8;
        // Floating-point numbers of eight bits take two bytes in the original, which the file does not have.
        bool floating = h.Floating ?? QuantumFormat.AsksForFloat(settings);
        if (floating && depth == 8 && h.Compression != "rle") throw new MagickException("improper image header `'");
        if (depth == 64 && !floating) throw new MagickException("64-bit MIFF samples are not supported");
        a.Depth = depth;
        float[]? map = h.Pseudo ? ReadColormap(ref r, h, bytes) : null;
        // Samples are stored plainly with the other methods, whose names come from the files that the images were read from.
        bool runs = h.Compression == "rle", deflated = h.Compression is "zip" or "lzw", sorted = h.Compression == "bzip", ranged = h.Compression == "lzma";
        if (runs && (floating || meta > 0)) throw new MagickException("improper image header `'");
        // Runs are always written with the high byte first.
        bool bigEndian = runs || !h.LittleEndian;
        int samples = (h.Pseudo ? 1 : Image.ColorChannelCount(h.Colorspace)) + (h.Alpha ? 1 : 0), pixel = samples * bytes;
        // The original makes room for black next to an index, too, and leaves it empty: the rows are longer than what they hold. Its runs are not.
        if (h.Pseudo && h.Colorspace == Colorspace.CMYK && !runs) pixel += bytes;
        // With meta channels every pixel has room for the channels that the mask in the file lets through, even if it is an index.
        if (meta > 0) pixel = CountSelected(a.ChannelMask, Image.ColorChannelCount(h.Colorspace), h.Alpha, meta) * bytes;
        if (pixel == 0) throw new MagickException("memory allocation failed");
        // Little limits what sorted blocks and LZMA can expand to: they are expanded first, into memory that grows with them.
        double wanted = h.Rows * h.Columns * pixel;
        if ((sorted || ranged) && !(wanted <= int.MaxValue - 1024)) throw new MagickException("cache resources exhausted");
        using PooledBufferWriter? blocks = sorted || ranged ? new((int)Math.Min(wanted, 32.0 * r.Remaining)) : null;
        if (sorted) Bzip2.Bzip2Decoder.Decompress(ref r, (int)wanted, h.Versioned, blocks!);
        else if (ranged) Unpack(ref r, (int)wanted, CoderSupport.Size((long)h.Columns * pixel), blocks!);
        Image image = CoderSupport.NewImage((long)Math.Min(h.Columns, int.MaxValue), (long)Math.Min(h.Rows, int.MaxValue), h.Colorspace, h.Alpha,
            blocks is not null ? data.Length : r.Remaining, blocks is not null ? double.MaxValue / data.Length / 2 : runs ? 256 : deflated ? Zlib.MaxRatio : 1);
        byte[]? expanded = null;
        try
        {
            image.Attributes = a;
            image.SetMetaChannels(meta);
            int width = image.Width, height = image.Height, row = CoderSupport.Size((long)width * pixel), total = CoderSupport.Size((long)row * height);
            ReadOnlyMemory<byte> pixels;
            if (blocks is not null) pixels = blocks.WrittenMemory;
            else if (!runs && !deflated)
            {
                if (total > r.Remaining) throw CoderSupport.Truncated();
                pixels = data.Slice(r.Position, total);
                r.Skip(total);
            }
            else
            {
                if (runs && total / pixel / 256 * (pixel + 1L) > r.Remaining || deflated && total / Zlib.MaxRatio > r.Remaining) throw CoderSupport.Truncated();
                expanded = Zlib.Pool.Rent(total);
                Span<byte> t = expanded.AsSpan(0, total);
                if (runs) Expand(ref r, t, pixel);
                else Inflate(ref r, t, h.Versioned);
                pixels = expanded.AsMemory(0, total);
            }
            SampleLayout layout = SampleConversion.LayoutOf(image);
            SampleFormat format = bytes == 1 ? SampleFormat.UInt8 : bigEndian ? SampleFormat.UInt16BigEndian : SampleFormat.UInt16LittleEndian;
            // The alpha samples of the file do not become part of the colormap.
            a.ColormapAlphaIsStale = map is not null && h.Alpha;
            byte[]? indices = map is { Length: <= 3 * 256 } && meta == 0 && image.ColorChannels <= 3 ? IndexPlane.Rent(width * height) : null;
            PaletteReader? palette = indices is not null && bytes == 1 && image.Channels == 3 ? new(a.Colormap) : null;
            int failed = 0;
            QuantumFormat numbers = new(settings, depth, bigEndian, floating);
            bool isInverted = numbers.IsMinWhite && image.ColorChannels == 1 && map is null && meta == 0 && !runs;
            RowParallel.ForRange(height, image.Stride, (from, to) =>
            {
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> s = pixels.Span.Slice(y * row, row);
                    Span<float> t = image.MutableRow(y);
                    if (meta > 0 && map is null) ReadWithMeta(s, image, y, bytes, bigEndian, floating);
                    else if (palette is not null)
                    {
                        Span<byte> kept = indices.AsSpan(y * width, width);
                        s.CopyTo(kept);
                        palette.Constrain(kept);
                        palette.Expand(kept, t, alpha: false);
                    }
                    else if (map is not null)
                    {
                        Span<byte> kept = indices is null ? default : indices.AsSpan(y * width, width);
                        if (!Lookup(s, t, map, image.ColorChannels, h.Alpha, bytes, bigEndian, floating, kept)) Volatile.Write(ref failed, 1);
                    }
                    else if (floating || bytes == 4) numbers.Unpack(s, t);
                    else SampleConversion.UnpackRow(s, layout, format, image, y);
                    if (isInverted) QuantumFormat.Invert(t, image.Channels);
                }
            });
            if (indices is not null) PaletteReader.AttachIndices(image, indices);
            palette?.Report(settings);
            if (failed != 0) PaletteReader.ReportIndex(settings);
            // SetQuantumImageType() goes by the layout of the samples, whatever the header says.
            a.Type = h.Pseudo ? ImageType.Palette : image.Colorspace == Colorspace.CMYK || meta > 0 ? ImageType.ColorSeparation
                : image.IsGray ? a.Depth == 1 ? ImageType.Bilevel : ImageType.Grayscale : ImageType.TrueColor;
            return image;
        }
        catch { image.Dispose(); throw; }
        finally { if (expanded is not null) Zlib.Pool.Return(expanded); }
    }

    /// <summary>GetImageChannels(): the channels that the channel mask selects.</summary>
    private static int CountSelected(ChannelMask mask, int colors, bool alpha, int meta)
    {
        int count = BitOperations.PopCount((uint)mask & ((1u << colors) - 1)) + (alpha && (mask & ChannelMask.Alpha) != 0 ? 1 : 0);
        for (int m = 0; m < Math.Min(meta, 22); m++) if (((uint)mask >> (Operators.MetaPlanes.FirstChannel + m) & 1) != 0) count++;
        return count;
    }

    /// <summary>ImportMultispectralQuantum(): all channels of a pixel one after another. The last ones may not be in the file.</summary>
    private static void ReadWithMeta(ReadOnlySpan<byte> s, Image image, int y, int bytes, bool bigEndian, bool floating)
    {
        int count = s.Length / bytes, step = count / image.Width, own = image.Channels;
        float[] scratch = ArrayPool<float>.Shared.Rent(count);
        Span<float> all = scratch.AsSpan(0, count);
        if (bytes == 1) SampleConversion.FromBytes(s, all);
        else if (floating && bytes == 2) SampleConversion.FromHalf(s, all, bigEndian);
        else if (floating && bytes == 4) SampleConversion.FromSingle(s, all, bigEndian);
        else if (floating) for (int i = 0; i < all.Length; i++) all[i] = ReadDouble(s[(8 * i)..], bigEndian);
        else if (bytes == 2) SampleConversion.FromUInt16(s, all, bigEndian);
        else SampleConversion.FromUInt32(s, all, bigEndian);
        Span<float> row = image.MutableRow(y);
        if (step < own) row.Clear();
        for (int i = 0, o = 0; o < row.Length; i += step, o += own) all.Slice(i, Math.Min(own, step)).CopyTo(row[o..]);
        for (int m = 0; own + m < step; m++)
        {
            Span<float> plane = image.MutableMetaRow(m, y);
            for (int x = 0, i = own + m; x < plane.Length; x++, i += step) plane[x] = all[i];
        }
        ArrayPool<float>.Shared.Return(scratch);
    }

    private static float ReadDouble(ReadOnlySpan<byte> s, bool bigEndian)
        => Quantum.FromDouble((bigEndian ? BinaryPrimitives.ReadDoubleBigEndian(s) : BinaryPrimitives.ReadDoubleLittleEndian(s)) * Quantum.Range);

    /// <summary>The counterpart of <see cref="ReadWithMeta"/>: the first samples of each pixel, as many as fit.</summary>
    private static void WriteWithMeta(Image image, int y, Span<byte> t, int bytes, bool floating)
    {
        int count = t.Length / bytes, step = count / image.Width, own = image.Channels;
        float[] scratch = ArrayPool<float>.Shared.Rent(count);
        Span<float> all = scratch.AsSpan(0, count);
        ReadOnlySpan<float> row = image.Row(y);
        for (int i = 0, o = 0; o < row.Length; i += step, o += own) row.Slice(o, Math.Min(own, step)).CopyTo(all[i..]);
        for (int m = 0; own + m < step; m++)
        {
            ReadOnlySpan<float> plane = image.MetaRow(m, y);
            for (int x = 0, i = own + m; x < plane.Length; x++, i += step) all[i] = plane[x];
        }
        if (bytes == 1) SampleConversion.ToBytes(all, t);
        else if (bytes == 2 && floating) SampleConversion.ToHalf(all, t, bigEndian: true);
        else if (floating) SampleConversion.ToSingle(all, t, bigEndian: true);
        else if (bytes == 2) SampleConversion.ToUInt16(all, t, bigEndian: true);
        else SampleConversion.ToUInt32(all, t, bigEndian: true);
        ArrayPool<float>.Shared.Return(scratch);
    }

    /// <summary>GetImageChannels(): the channels that the channel mask selects.</summary>
    internal static int CountSelected(Image image)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        int count = update[..image.Channels].Count(true);
        for (int m = 0; m < image.MetaChannels; m++) if (image.UpdatesMeta(m)) count++;
        return count;
    }

    /// <summary>The colormap as three quanta per entry. Without entries it is a gray ramp.</summary>
    private static float[] ReadColormap(ref ByteReader r, Header h, int bytes)
    {
        if (bytes == 8 || h.Colors * 3 * bytes > r.Remaining) throw CoderSupport.Truncated();
        int colors = h.Colors == 0 ? 256 : (int)h.Colors;
        float[] map = new float[3 * colors];
        if (h.Colors == 0) for (int i = 0; i < map.Length; i++) map[i] = i / 3 * 257f;
        else
        {
            ReadOnlySpan<byte> s = r.Take(map.Length * bytes);
            if (bytes == 1) SampleConversion.FromBytes(s, map);
            else if (bytes == 2) SampleConversion.FromUInt16(s, map, bigEndian: true);
            else SampleConversion.FromUInt32(s, map, bigEndian: true);
        }
        PixelColor[] colormap = new PixelColor[colors];
        for (int i = 0; i < colors; i++) colormap[i] = new(map[3 * i], map[3 * i + 1], map[3 * i + 2]);
        h.Attributes.Colormap = colormap;
        h.Attributes.StorageClass = StorageClass.Pseudo;
        return map;
    }

    /// <summary>The colours of indices. False when the colormap lacks one; it becomes 0.</summary>
    private static bool Lookup(ReadOnlySpan<byte> s, Span<float> t, float[] map, int colorChannels, bool alpha, int bytes, bool bigEndian, bool floating, Span<byte> kept)
    {
        int step = colorChannels + (alpha ? 1 : 0), used = Math.Min(colorChannels, 3);
        bool isRight = true;
        for (; !t.IsEmpty; t = t[step..])
        {
            uint index = Sample(s, bytes, bigEndian);
            if (floating)
                index = Index(Quantum.Range * (double)(bytes == 2 ? (float)BitConverter.UInt16BitsToHalf((ushort)index) : BitConverter.UInt32BitsToSingle(index)));
            s = s[bytes..];
            // ConstrainColormapIndex()
            if (index >= (uint)map.Length / 3) (index, isRight) = (0, false);
            if (!kept.IsEmpty)
            {
                kept[0] = (byte)index;
                kept = kept[1..];
            }
            map.AsSpan((int)index * 3, used).CopyTo(t);
            if (colorChannels == 4) t[3] = 0;
            if (!alpha) continue;
            uint v = Sample(s, bytes, bigEndian);
            s = s[bytes..];
            if (floating) t[colorChannels] = Quantum.Range * (bytes == 2 ? (float)BitConverter.UInt16BitsToHalf((ushort)v) : BitConverter.UInt32BitsToSingle(v));
            else t[colorChannels] = bytes switch { 1 => v * 257f, 2 => v, _ => (float)(v * (Quantum.Range / 4294967295.0)) };
        }

        return isRight;

        static uint Index(double v) => double.IsNaN(v) ? 0 : v > -0.5 && v < int.MaxValue ? (uint)(v + 0.5) : uint.MaxValue;

        static uint Sample(ReadOnlySpan<byte> s, int bytes, bool bigEndian) => (bytes, bigEndian) switch
        {
            (1, _) => s[0],
            (2, true) => BinaryPrimitives.ReadUInt16BigEndian(s),
            (2, false) => BinaryPrimitives.ReadUInt16LittleEndian(s),
            (_, true) => BinaryPrimitives.ReadUInt32BigEndian(s),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(s),
        };
    }

    /// <summary>Packets of one pixel and a repeat count less one; they may continue on the next row.</summary>
    private static void Expand(ref ByteReader r, Span<byte> t, int pixel)
    {
        while (!t.IsEmpty)
        {
            ReadOnlySpan<byte> s = r.Take(pixel + 1);
            int n = Math.Min((s[pixel] + 1) * pixel, t.Length);
            PixelRuns.Fill(t[..n], s[..pixel]);
            t = t[n..];
        }
    }

    /// <summary>One zlib stream, cut into pieces with a length in front of each unless the file has no version.</summary>
    private static void Inflate(ref ByteReader r, Span<byte> t, bool versioned)
    {
        using ZLibDecoder decoder = new();
        ReadOnlySpan<byte> s = default;
        while (!t.IsEmpty)
        {
            if (s.IsEmpty)
            {
                uint length = versioned ? r.U32BE() : (uint)r.Remaining;
                if (length == 0 || length > r.Remaining) throw CoderSupport.Truncated();
                s = r.Take((int)length);
            }
            OperationStatus status = decoder.Decompress(s, t, out int read, out int written);
            s = s[read..];
            t = t[written..];
            if (status == OperationStatus.InvalidData || t.Length > 0 && (status == OperationStatus.Done || read == 0 && written == 0))
                throw CoderSupport.Corrupt("damaged deflate stream");
        }
        if (!versioned) r.Position -= s.Length;
    }

    /// <summary>One xz stream in pieces, each with its length in front. A piece is never longer than the original's buffer.</summary>
    private static void Unpack(ref ByteReader r, int wanted, int row, PooledBufferWriter output)
    {
        double longest = Math.Max(row + row / 3 + 128.0, row * 1.01 + 600);
        int start = r.Position, size = 0, limit = CoderSupport.Size(Lossy.LzmaEncoder.MaxBytes(wanted));
        byte[] packed = Zlib.Pool.Rent(Math.Min(r.Remaining, limit) + 1);
        try
        {
            // The stream ends where its parts say so. The pieces after that belong to it no longer.
            Lossy.LzmaDecoder.Extent extent = new();
            while (true)
            {
                uint length = r.U32BE();
                if (length == 0 || length > r.Remaining || length > longest || length > packed.Length - size) throw CoderSupport.Truncated();
                r.Take((int)length).CopyTo(packed.AsSpan(size));
                size += (int)length;
                if (extent.Covers(packed.AsSpan(0, size), wanted)) break;
            }
            if (!extent.Holds(wanted)) throw CoderSupport.Corrupt("damaged LZMA stream");
            Span<byte> target = output.GetSpan(wanted)[..wanted];
            if (!Lossy.LzmaDecoder.Decode(packed.AsSpan(0, size), target)) throw CoderSupport.Corrupt("damaged LZMA stream");
            output.Advance(wanted);
        }
        finally { Zlib.Pool.Return(packed); }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image image in images) WriteFrame(image, output, settings, images.Count > 1);
    }

    private static void WriteFrame(Image image, IBufferWriter<byte> output, MagickSettings settings, bool sequence)
    {
        ImageAttributes a = image.Attributes;
        int depth = a.Depth <= 8 ? 8 : a.Depth <= 16 ? 16 : 32, bytes = depth / 8;
        bool floating = depth >= 16 && QuantumFormat.AsksForFloat(settings);
        // The original stores the image directly when the depth cannot count the colours, as for PCX with one bit in each of four planes.
        bool countable = image.Attributes.Depth >= 31 || (image.Attributes.Colormap?.Length ?? 0) <= 1 << image.Attributes.Depth;
        // Of an image with a colormap and meta channels the original writes a file that it cannot read: it announces indexes, but
        // stores samples. It is stored directly here.
        using Indices? indexed = countable && image.MetaChannels == 0 ? Indices.Of(image) : null;
        floating |= depth >= 16 && indexed is null && IsHighDynamicRange(image);
        string compression = settings.Compression?.ToUpperInvariant() switch
        {
            null or "UNDEFINED" => "", "RLE" => floating || image.MetaChannels > 0 ? "None" : "RLE", "ZIP" => "Zip", "LZW" => "LZW", "NONE" => "None", "BZIP" => "BZip", "LZMA" => "LZMA",
            // The other methods are stored plainly by the original as well.
            _ => "None",
        };
        WriteHeader(image, output, depth, indexed, floating, compression, sequence);
        if (a.Montage is not null)
        {
            string[] names = a.MontageDirectory?.Split('\u00ff') ?? [];
            for (int i = 0; i < names.Length; i++)
            {
                if (i > 0) output.WriteByte(0xff);
                output.Write(Encoding.UTF8.GetBytes(names[i]));
            }
            output.WriteByte(0);
        }
        foreach (byte[] profile in a.Profiles.Values)
        {
            output.WriteU32BE((uint)profile.Length);
            output.Write(profile);
        }
        for (int i = 0; i < (indexed?.Count ?? 0); i++)
        {
            PixelColor c = a.Colormap![i];
            foreach (double v in (ReadOnlySpan<double>)[c.Red, c.Green, c.Blue])
            {
                WriteSample(output.GetSpan(4), (float)v, bytes);
                output.Advance(bytes);
            }
        }
        int samples = image.MetaChannels > 0 ? CountSelected(image) : indexed is null ? image.Channels : 1 + (image.HasAlpha ? 1 : 0) + (image.Colorspace == Colorspace.CMYK ? 1 : 0), width = image.Width, height = image.Height;
        int row = CoderSupport.Size((long)width * samples * bytes), total = CoderSupport.Size((long)row * height);
        if (compression == "RLE") { WriteRuns(image, output, indexed, bytes); return; }
        bool deflated = compression is "Zip" or "LZW" or "BZip" or "LZMA";
        byte[]? whole = deflated ? Zlib.Pool.Rent(total) : null;
        Memory<byte> target = whole is null ? output.GetMemory(total)[..total] : whole.AsMemory(0, total);
        SampleLayout layout = SampleConversion.LayoutOf(image);
        QuantumFormat numbers = new(settings, depth, isBigEndian: true, floating);
        bool isInverted = numbers.IsMinWhite && image.ColorChannels == 1;
        RowParallel.ForRange(height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<byte> t = target.Span.Slice(y * row, row);
                // The room for black is not used, see ReadFrame.
                if (indexed is not null && image.Colorspace == Colorspace.CMYK) t[(row / samples * (samples - 1))..].Clear();
                if (image.MetaChannels > 0) WriteWithMeta(image, y, t, bytes, floating);
                else if (indexed is not null) indexed.Pack(image, y, t, bytes, floating);
                else if (isInverted)
                {
                    float[] scratch = ArrayPool<float>.Shared.Rent(image.Stride);
                    image.Row(y).CopyTo(scratch);
                    QuantumFormat.Invert(scratch.AsSpan(0, image.Stride), image.Channels);
                    numbers.Pack(scratch.AsSpan(0, image.Stride), t);
                    ArrayPool<float>.Shared.Return(scratch);
                }
                else if (floating || bytes == 4) numbers.Pack(image.Row(y), t);
                else SampleConversion.PackRow(image, y, t, layout, bytes == 1 ? SampleFormat.UInt8 : SampleFormat.UInt16BigEndian);
            }
        });
        if (whole is null) { output.Advance(total); return; }
        if (compression == "BZip")
        {
            Bzip2.Bzip2Encoder.Compress(whole.AsMemory(0, total), row, a.Quality == 0 ? 7 : Math.Clamp(a.Quality / 10, 1, 9), output);
            Zlib.Pool.Return(whole);
            return;
        }
        if (compression == "LZMA")
        {
            byte[] packed = Zlib.Pool.Rent(CoderSupport.Size(Lossy.LzmaEncoder.MaxBytes(total)));
            // The original takes a quality that is not set for the lowest one here.
            int n = Lossy.LzmaEncoder.Encode(whole.AsSpan(0, total), packed, Math.Clamp(a.Quality / 10, 0, 9), 0, sha: true);
            Zlib.Pool.Return(whole);
            WritePieces(packed.AsSpan(0, n), Math.Max(row, 256), output);
            Zlib.Pool.Return(packed);
            return;
        }
        using PooledBufferWriter stream = new(total / 2 + 64);
        Zlib.Compress(whole.AsMemory(0, total), a.Quality <= 0 ? 7 : Math.Min(a.Quality / 10, 9), ZLibCompressionStrategy.Default, m => stream.Write(m.Span));
        Zlib.Pool.Return(whole);
        // The original's reader has a buffer of this size.
        WritePieces(stream.WrittenSpan, CoderSupport.Size(row + row / 100L + 600), output);
    }

    /// <summary>A compressed stream in pieces, each with its length in front.</summary>
    private static void WritePieces(ReadOnlySpan<byte> s, int limit, IBufferWriter<byte> output)
    {
        while (!s.IsEmpty)
        {
            // The original's reader stops after the piece that completes the image: the last piece must not consist of the checksum alone.
            int n = Math.Min(limit, s.Length);
            if (s.Length - n is > 0 and < 128) n -= 128;
            output.WriteU32BE((uint)n);
            output.Write(s[..n]);
            s = s[n..];
        }
    }

    /// <summary>Colormap indices of an image, as bytes when there are at most 256 colours.</summary>
    private sealed class Indices : IDisposable
    {
        private IndexedImage? _narrow;
        private int[]? _wide;

        public int Count { get; private init; }

        /// <summary>Null when the image is not, or no longer, made of the colours of its colormap.</summary>
        public static Indices? Of(Image image)
        {
            if (image.Attributes is not { StorageClass: StorageClass.Pseudo, Colormap: { Length: > 256 } map })
                return IndexedImage.ForWriter(image) is { } narrow ? new() { _narrow = narrow, Count = narrow.Count } : null;
            Dictionary<Vector128<float>, int> places = new(map.Length);
            for (int i = 0; i < map.Length; i++)
                places.TryAdd(Vector128.Create((float)map[i].Red, (float)map[i].Green, (float)map[i].Blue, 0f), i);
            int width = image.Width, n = image.Channels, gray = image.ColorChannels == 1 ? 0 : 1, missing = 0;
            int[] wide = ArrayPool<int>.Shared.Rent(checked(width * image.Height));
            RowParallel.ForRange(image.Height, image.Stride * 8L, (from, to) =>
            {
                for (int y = from; y < to && Volatile.Read(ref missing) == 0; y++)
                {
                    ReadOnlySpan<float> s = image.Row(y);
                    Span<int> t = wide.AsSpan(y * width, width);
                    for (int x = 0; x < t.Length; x++, s = s[n..])
                        if (!places.TryGetValue(Vector128.Create(s[0], s[gray], s[2 * gray], 0f), out t[x])) { Volatile.Write(ref missing, 1); break; }
                }
            });
            if (missing == 0) return new() { _wide = wide, Count = map.Length };
            ArrayPool<int>.Shared.Return(wide);
            Operators.ImageTypes.SetDirect(image);
            return null;
        }

        /// <summary>The indices of a row, each followed by the alpha sample if there is one.</summary>
        public void Pack(Image image, int y, Span<byte> t, int bytes, bool floating)
        {
            int width = image.Width;
            if (_narrow is not null && bytes == 1 && !image.HasAlpha) { _narrow.Indices.AsSpan(y * width, width).CopyTo(t); return; }
            if (_narrow is not null && bytes == 2 && !image.HasAlpha && !floating)
            {
                ReadOnlySpan<byte> s = _narrow.Indices.AsSpan(y * width, width);
                for (; s.Length >= 16; s = s[16..], t = t[32..])
                {
                    // The index is the second, low byte.
                    (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.Create(s));
                    (low << 8).AsByte().CopyTo(t);
                    (high << 8).AsByte().CopyTo(t[16..]);
                }
                for (int x = 0; x < s.Length; x++) (t[2 * x], t[2 * x + 1]) = (0, s[x]);
                return;
            }
            ReadOnlySpan<float> row = image.Row(y);
            for (int x = 0; x < width; x++)
            {
                int index = _narrow is not null ? _narrow.Indices[y * width + x] : _wide![y * width + x];
                if (bytes == 1) t[0] = (byte)index;
                else if (bytes == 2) BinaryPrimitives.WriteUInt16BigEndian(t, floating ? BitConverter.HalfToUInt16Bits((Half)(float)(Quantum.Scale * index)) : (ushort)index);
                else if (floating) BinaryPrimitives.WriteSingleBigEndian(t, (float)(Quantum.Scale * index));
                else BinaryPrimitives.WriteUInt32BigEndian(t, (uint)index);
                t = t[bytes..];
                if (!image.HasAlpha) continue;
                ReadOnlySpan<float> alpha = row.Slice((x + 1) * image.Channels - 1, 1);
                if (!floating) WriteSample(t, alpha[0], bytes);
                else if (bytes == 2) SampleConversion.ToHalf(alpha, t[..2], bigEndian: true);
                else SampleConversion.ToSingle(alpha, t[..4], bigEndian: true);
                t = t[bytes..];
            }
        }

        public void Dispose()
        {
            _narrow?.Dispose();
            if (_wide is not null) ArrayPool<int>.Shared.Return(_wide);
            (_narrow, _wide) = (null, null);
        }
    }

    private static void WriteSample(Span<byte> t, float value, int bytes)
    {
        if (bytes == 1) t[0] = Quantum.ToByte(value);
        else if (bytes == 2) BinaryPrimitives.WriteUInt16BigEndian(t, Quantum.ToUInt16(value));
        else SampleConversion.ToUInt32([value], t[..4], bigEndian: true);
    }

    /// <summary>IsHighDynamicRangeImage(): any sample that is not an integer in the quantum range.</summary>
    private static bool IsHighDynamicRange(Image image)
    {
        int found = 0;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to && Volatile.Read(ref found) == 0; y++)
                if (!SampleConversion.AreIntegers(image.Row(y))) Volatile.Write(ref found, 1);
        });
        for (int m = 0; m < image.MetaChannels && found == 0; m++) if (!SampleConversion.AreIntegers(image.MetaPixels(m))) found = 1;
        return found != 0;
    }

    private static void WriteHeader(Image image, IBufferWriter<byte> output, int depth, Indices? indexed, bool floating, string compression, bool sequence)
    {
        ImageAttributes a = image.Attributes;
        StringBuilder b = new();
        CultureInfo c = CultureInfo.InvariantCulture;
        b.Append(c, $"id=ImageMagick version=1.0\nclass={(indexed is null ? "DirectClass" : "PseudoClass")} colors={indexed?.Count ?? a.Colors} alpha-trait={(image.HasAlpha ? "Blend" : "Undefined")}\n");
        b.Append(c, $"number-channels={image.ChannelsWithMasks + (indexed is null ? 0 : 1) - (a.StorageClass == StorageClass.Pseudo ? 1 : 0)} number-meta-channels={image.MetaChannels} channel-mask=0x{(long)a.ChannelMask:x16}\n");
        if (image.HasAlpha) b.Append("matte=True\n");
        b.Append(c, $"columns={image.Width} rows={image.Height} depth={depth}\n{(a.Type == ImageType.Undefined ? "" : $"type={Operators.ImageTypes.Name(a.Type)}\n")}colorspace={ColorspaceTransform.Name(image.Colorspace)}\n");
        if (a.Intensity != PixelIntensity.Undefined) b.Append(c, $"pixel-intensity={a.Intensity}\n");
        if (compression.Length > 0) b.Append(c, $"compression={compression}  quality={a.Quality}\n");
        if (a.Units != ResolutionUnits.Undefined) b.Append(c, $"units={a.Units}\n");
        if (a.ResolutionX != 0 || a.ResolutionY != 0) b.Append(c, $"resolution={CFormat.G(a.ResolutionX)}x{CFormat.G(a.ResolutionY)}\n");
        Rect p = a.Page;
        if (p.Width != 0 || p.Height != 0) b.Append(c, $"page={p.Width}x{p.Height}{p.X:+0;-0;+0}{p.Y:+0;-0;+0}\n");
        else if (p.X != 0 || p.Y != 0) b.Append(c, $"page={p.X:+0;-0;+0}{p.Y:+0;-0;+0}\n");
        if (sequence) b.Append(c, $"{(a.Scene == 0 ? "" : $"scene={a.Scene}  ")}iterations={a.Iterations} delay={a.Delay} ticks-per-second={a.TicksPerSecond}\n");
        else
        {
            if (a.Scene != 0) b.Append(c, $"scene={a.Scene}\n");
            if (a.Iterations != 0) b.Append(c, $"iterations={a.Iterations}\n");
            if (a.Delay != 0) b.Append(c, $"delay={a.Delay}\n");
            if (a.TicksPerSecond != 100) b.Append(c, $"ticks-per-second={a.TicksPerSecond}\n");
        }
        if (a.Gravity != Gravity.Undefined) b.Append(c, $"gravity={a.Gravity}\n");
        if (a.Dispose != DisposeMethod.Undefined) b.Append(c, $"dispose={a.DisposeName}\n");
        if (a.RenderingIntent != RenderingIntent.Undefined) b.Append(c, $"rendering-intent={a.RenderingIntent}\n");
        if (a.Gamma != 0) b.Append(c, $"gamma={CFormat.G(a.Gamma)}\n");
        Chromaticity q = a.Chromaticity;
        if (q.WhiteX != 0)
            b.Append($"red-primary={CFormat.G(q.RedX)},{CFormat.G(q.RedY)} green-primary={CFormat.G(q.GreenX)},{CFormat.G(q.GreenY)} blue-primary={CFormat.G(q.BlueX)},{CFormat.G(q.BlueY)}\n")
                .Append($"white-point={CFormat.G(q.WhiteX)},{CFormat.G(q.WhiteY)}\n");
        if (a.Orientation != Orientation.Undefined) b.Append(c, $"orientation={a.Orientation}\n");
        foreach (string name in a.Profiles.Keys) b.Append(c, $"profile={name}\n");
        if (a.Montage is not null) b.Append(c, $"montage={a.Montage}\n");
        if (floating) b.Append("quantum:format=floating-point\n");
        foreach ((string key, string value) in a.Properties.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (key.Equals("quantum:format", StringComparison.OrdinalIgnoreCase) || key.Length == 0 || !char.IsAsciiLetterOrDigit(key[0]) || key.Contains('=')) continue;
            b.Append(key).Append('=');
            bool plain = value.Length > 0;
            foreach (char v in value) if (v is ' ' or >= '\t' and <= '\r' || v is '{' or '}' or '\\') plain = false;
            if (plain) b.Append(value);
            else
            {
                b.Append('{');
                foreach (char v in value)
                {
                    if (v is '{' or '}' or '\\') b.Append('\\');
                    b.Append(v);
                }
                b.Append('}');
            }
            b.Append('\n');
        }
        b.Append("\f\n:\x1a");
        output.Write(Encoding.UTF8.GetBytes(b.ToString()));
    }

    private static void WriteRuns(Image image, IBufferWriter<byte> output, Indices? indexed, int bytes)
    {
        int width = image.Width, channels = indexed is null ? image.Channels : image.HasAlpha ? 2 : 1, pixel = channels * bytes, alpha = indexed is null ? image.AlphaIndex : -1;
        byte[] packed = Zlib.Pool.Rent(width * pixel);
        SampleLayout layout = SampleConversion.LayoutOf(image);
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> f = image.Row(y);
            Span<byte> s = packed.AsSpan(0, width * pixel);
            if (indexed is not null) indexed.Pack(image, y, s, bytes, floating: false);
            else if (bytes == 4) SampleConversion.ToUInt32(f, s, bigEndian: true);
            else SampleConversion.PackRow(image, y, s, layout, bytes == 1 ? SampleFormat.UInt8 : SampleFormat.UInt16BigEndian);
            Span<byte> t = output.GetSpan(width * (pixel + 1));
            int o = 0;
            for (int x = 0; x < width;)
            {
                int limit = Math.Min(256, width - x), n;
                if (indexed is null) n = Run(f.Slice(x * channels, limit * channels), channels, alpha);
                else n = 1 + s.Slice((x + 1) * pixel, (limit - 1) * pixel).CommonPrefixLength(s[(x * pixel)..]) / pixel;
                // The last pixel of the run, which matters when transparent pixels differ in colour.
                s.Slice((x + n - 1) * pixel, pixel).CopyTo(t[o..]);
                o += pixel;
                t[o++] = (byte)(n - 1);
                x += n;
            }
            output.Advance(o);
        }
        Zlib.Pool.Return(packed);
    }

    /// <summary>
    /// Pixels at the start of the row that are pairwise equal as IsPixelInfoEquivalent() sees it: colours of transparent
    /// pixels do not matter.
    /// </summary>
    private static int Run(ReadOnlySpan<float> f, int channels, int alpha)
    {
        if (alpha < 0 || f[alpha] != 0) return PixelRuns.Length(f, channels);
        int i = alpha + channels;
        while (i < f.Length && f[i] == 0) i += channels;
        return i / channels;
    }
}
