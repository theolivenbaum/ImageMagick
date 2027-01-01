using System.Buffers;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterPnm(List<IImageCoder> coders) => coders.Add(new PnmCoder());
}

/// <summary>PBM, PGM, PPM (plain and raw), PAM, PFM and PHM (coders/pnm.c).</summary>
internal sealed class PnmCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["PNM", "PBM", "PGM", "PPM", "PAM", "PFM", "PHM"];
    public bool TrustsExtension(string format, ReadOnlySpan<byte> header) => false;
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 2 && h[0] == 'P' && "1234567FfHh"u8.Contains(h[1]);

    public string Name(ReadOnlySpan<byte> h) => (char)h[1] switch
    {
        '1' or '4' => "PBM", '2' or '5' => "PGM", '3' or '6' => "PPM", '7' => "PAM", 'F' or 'f' => "PFM", _ => "PHM",
    };

    /// <summary>Header and plain-text tokenizer; collects comments like PNMComment().</summary>
    private ref struct Parser(ReadOnlySpan<byte> data, int position)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position = position;
        public StringBuilder? Comment;

        public int Next() => Position < _data.Length ? _data[Position++] : -1;

        public int SkipComment()
        {
            Comment ??= new();
            int c;
            do
            {
                c = Next();
                if (c >= 0) Comment.Append((char)c);
            } while (c is not (-1 or '\n' or '\r'));
            return c;
        }

        /// <summary>First character of the next token, or -1.</summary>
        private int Token()
        {
            int c;
            do
            {
                c = Next();
                if (c == '#') c = SkipComment();
            } while (c is ' ' or '\t' or '\n' or '\r');
            return c;
        }

        public uint Bit() => Token() is var c && c < 0 ? 0 : (uint)(c - '0');

        /// <summary>PNMInteger(): decimal digits; one following character is consumed.</summary>
        public uint Integer()
        {
            int c = Token();
            uint v = 0;
            while (c is >= '0' and <= '9')
            {
                uint d = (uint)(c - '0');
                if (v <= int.MaxValue / 10)
                {
                    v *= 10;
                    if (v <= int.MaxValue - d) v += d;
                }
                c = Next();
            }
            if (c == '#') SkipComment();
            return v;
        }

        public string Line()
        {
            int start = Position, c;
            while ((c = Next()) >= 0 && c is not ('\n' or '\r') && Position - start < 31) { }
            return Encoding.Latin1.GetString(_data[start..Position]).Trim();
        }
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        List<Image> images = [];
        int position = 0;
        try
        {
            do images.Add(ReadOne(data, settings, ref position)); while (position < data.Length && data.Span[position] == 'P');
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadOne(ReadOnlyMemory<byte> memory, MagickSettings settings, ref int position)
    {
        ReadOnlySpan<byte> data = memory.Span;
        Parser p = new(data, position);
        if (p.Next() != 'P') throw CoderSupport.Corrupt("improper image header");
        int format = p.Next();
        if (format < 0 || !"1234567FfHh"u8.Contains((byte)format)) throw CoderSupport.Corrupt("improper image header");
        uint width, height, max = 1;
        double scale = 1;
        bool alpha = false;
        Colorspace colorspace = Colorspace.sRGB;
        if (format == '7') PamHeader(ref p, out width, out height, out max, out colorspace, out alpha);
        else
        {
            int c = p.Next();
            if (c == '#') p.SkipComment();
            else if (c == '4' && format is 'F' or 'H') alpha = true;
            width = p.Integer();
            height = p.Integer();
            if (format is 'f' or 'F' or 'h' or 'H')
            {
                string line = p.Line();
                if (line.Length > 0) scale = OptionParser.Number(line);
                if (!double.IsFinite(scale) || scale == 0) throw CoderSupport.Corrupt("improper image header");
            }
            else if (format is not ('1' or '4')) max = p.Integer();
            if (format is '1' or '2' or '4' or '5' or 'f' or 'h') colorspace = Colorspace.Gray;
        }
        if (max == 0) throw CoderSupport.Corrupt("improper image header");
        int depth = 32 - System.Numerics.BitOperations.LeadingZeroCount(max);
        bool exact = max == (depth == 32 ? uint.MaxValue : (1u << depth) - 1);
        // Plain files need at least one byte per sample; raw bitmaps hold eight pixels per byte.
        Image image = CoderSupport.NewImage(width, height, colorspace, alpha, data.Length - p.Position, 8, clear: format <= '3');
        try
        {
            image.Attributes.Depth = depth;
            image.Attributes.Gamma = 1.0 / 2.2;
            int body = p.Position;
            switch (format)
            {
                case '1' or '2' or '3': ReadPlain(image, ref p, data.Length, format, max); body = p.Position; break;
                case '4': body = ReadBitmap(image, memory, body); break;
                case 'F' or 'f' or 'H' or 'h': body = ReadFloat(image, memory, body, scale, half: format is 'H' or 'h', settings); break;
                default:
                    body = ReadRaw(image, memory, body, depth, exact, max);
                    if (max is 255 or 65535 || format == '7' && max == uint.MaxValue) QuantumFormat.PolarizeGray(image, settings);
                    break;
            }
            image.Attributes.Type = format switch
            {
                '1' or '4' => ImageType.Bilevel,
                '2' or '5' or 'f' or 'h' => ImageType.Grayscale,
                '7' => image.HasAlpha ? image.IsGray ? ImageType.GrayscaleAlpha : ImageType.TrueColorAlpha : image.IsGray ? ImageType.Grayscale : ImageType.TrueColor,
                '3' or '6' => CoderSupport.IdentifyGray(image) switch
                {
                    GrayKind.Color => ImageType.Undefined,
                    GrayKind.Gray => ImageType.Grayscale,
                    _ => ImageType.Bilevel,
                },
                _ => ImageType.TrueColor,
            };
            if (p.Comment is { Length: > 0 } comment) image.Attributes.Properties["comment"] = CoderSupport.Text(comment.ToString());
            position = body;
            if (format is '1' or '2' or '3')
                while (position < data.Length && data[position] != 'P') if (data[position++] == '\n') break;
            // One separator may precede the next image.
            if (position < data.Length && data[position] != 'P') position++;
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static void PamHeader(ref Parser p, out uint width, out uint height, out uint max, out Colorspace colorspace, out bool alpha)
    {
        width = height = 0;
        max = 1;
        colorspace = Colorspace.sRGB;
        alpha = false;
        bool hasAlpha = false, known = false, end = false;
        uint depth = 0;
        StringBuilder b = new();
        for (int c = p.Next(); c >= 0; c = p.Next())
        {
            while (IsSpace(c)) c = p.Next();
            while (c == '#') { p.SkipComment(); do c = p.Next(); while (IsSpace(c)); }
            if (c < 0) break;
            b.Clear();
            do { b.Append((char)c); c = p.Next(); } while (IsAlnum(c));
            string keyword = b.ToString().ToUpperInvariant();
            if (keyword == "ENDHDR") { end = true; break; }
            while (IsSpace(c)) c = p.Next();
            b.Clear();
            while (IsAlnum(c) || c == '_') { b.Append((char)c); c = p.Next(); }
            string value = b.ToString().ToUpperInvariant();
            switch (keyword)
            {
                case "DEPTH": depth = Unsigned(value); break;
                case "HEIGHT": height = Unsigned(value); break;
                case "WIDTH": width = Unsigned(value); break;
                case "MAXVAL": max = Unsigned(value); break;
                case "TUPLTYPE":
                    if (value == "ALPHA") hasAlpha = true;
                    if (known) break;
                    known = true;
                    switch (value)
                    {
                        case "RGB": break;
                        case "RGB_ALPHA": alpha = true; break;
                        case "BLACKANDWHITE" or "GRAYSCALE": colorspace = Colorspace.Gray; break;
                        case "BLACKANDWHITE_ALPHA" or "GRAYSCALE_ALPHA": colorspace = Colorspace.Gray; alpha = true; break;
                        case "CMYK": colorspace = Colorspace.CMYK; break;
                        case "CMYK_ALPHA": colorspace = Colorspace.CMYK; alpha = true; break;
                        default: known = false; break;
                    }
                    break;
            }
        }
        if (!end) throw CoderSupport.Corrupt("improper image header");
        if (!known)
            switch (depth)
            {
                case 1: colorspace = Colorspace.Gray; break;
                case 2: colorspace = Colorspace.Gray; alpha = true; break;
                case 4: alpha = true; break;
            }
        alpha |= hasAlpha;
        if (depth != 0 && depth != Image.ColorChannelCount(colorspace) + (alpha ? 1 : 0)) throw CoderSupport.Corrupt("improper image header");

        static uint Unsigned(string s) => uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out uint v)
            ? v : throw CoderSupport.Corrupt("improper image header");
        static bool IsSpace(int c) => c is ' ' or (>= '\t' and <= '\r');
        static bool IsAlnum(int c) => c >= 0 && char.IsAsciiLetterOrDigit((char)c);
    }

    private static void ReadPlain(Image image, ref Parser p, int length, int format, uint max)
    {
        Span<float> pixels = image.MutablePixels;
        for (int i = 0; i < pixels.Length; i++)
        {
            if (p.Position >= length) throw CoderSupport.Truncated();
            pixels[i] = format == '1' ? p.Bit() == 0 ? Quantum.Range : 0 : SampleConversion.FromLevel(p.Integer(), max);
        }
    }

    private static int ReadBitmap(Image image, ReadOnlyMemory<byte> data, int start)
    {
        int stride = (image.Width + 7) / 8;
        long end = start + (long)stride * image.Height;
        if (end > data.Length) throw CoderSupport.Truncated();
        for (int y = 0; y < image.Height; y++)
            BitPacking.UnpackBits(data.Span.Slice(start + y * stride, stride), image.MutableRow(y), zero: Quantum.Range, one: 0);
        return (int)end;
    }

    private static int ReadRaw(Image image, ReadOnlyMemory<byte> data, int start, int depth, bool exact, uint max)
    {
        int size = depth <= 8 ? 1 : depth <= 16 ? 2 : 4;
        long rowBytes = (long)size * image.Stride, end = start + rowBytes * image.Height;
        if (end > data.Length) throw CoderSupport.Truncated();
        int row = (int)rowBytes;
        if (exact && depth is 8 or 16)
        {
            CoderSupport.UnpackRows(image, data[start..], row, SampleConversion.LayoutOf(image),
                depth == 8 ? SampleFormat.UInt8 : SampleFormat.UInt16BigEndian);
            return (int)end;
        }
        RowParallel.ForRange(image.Height, image.Stride * 2L, (from, to) =>
        {
            float[]? levels = null;
            if (size == 1)
            {
                levels = new float[256];
                for (uint i = 0; i < 256; i++) levels[i] = SampleConversion.FromLevel(i, max);
            }
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = data.Span.Slice(start + y * row, row);
                Span<float> t = image.MutableRow(y);
                if (levels is not null) for (int i = 0; i < t.Length; i++) t[i] = levels[s[i]];
                else if (size == 2)
                    for (int i = 0; i < t.Length; i++) t[i] = SampleConversion.FromLevel((uint)(s[2 * i] << 8 | s[2 * i + 1]), max);
                else if (exact) SampleConversion.FromUInt32(s, t, bigEndian: true);
                else
                    for (int i = 0; i < t.Length; i++)
                        t[i] = SampleConversion.FromLevel(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(s[(4 * i)..]), max);
            }
        });
        return (int)end;
    }

    private static int ReadFloat(Image image, ReadOnlyMemory<byte> data, int start, double scale, bool half, MagickSettings settings)
    {
        int size = half ? 2 : 4;
        long rowBytes = (long)size * image.Stride, end = start + rowBytes * image.Height;
        if (end > data.Length) throw CoderSupport.Truncated();
        int row = (int)rowBytes;
        bool bigEndian = scale > 0;
        image.Attributes.Depth = size * 8;
        image.Attributes.Endian = bigEndian ? "MSB" : "LSB";
        // Half samples ignore the scale factor, as ImportQuantumPixels() does.
        QuantumFormat f = new(settings, size * 8, bigEndian, true, Quantum.Range * Math.Abs(scale));
        RowParallel.ForRange(image.Height, image.Stride * 2L, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = data.Span.Slice(start + y * row, row);
                Span<float> t = image.MutableRow(image.Height - 1 - y);
                f.Unpack(s, t);
                if (f.IsMinWhite && image.Stride == image.Width) QuantumFormat.Invert(t, 1);
            }
        });
        return (int)end;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        bool plain = string.Equals(settings.Compression, "None", StringComparison.OrdinalIgnoreCase);
        bool trueColor = settings.ImageType == ImageType.TrueColor;
        foreach (Image image in images)
        {
            char kind = format[1] switch
            {
                'A' => '7',
                'B' => plain ? '1' : '4',
                'F' => !trueColor && CoderSupport.IdentifyGray(image) != GrayKind.Color ? 'f' : 'F',
                'H' => !trueColor && CoderSupport.IdentifyGray(image) != GrayKind.Color ? 'h' : 'H',
                'G' => plain ? '2' : '5',
                'N' when trueColor => '6',
                'N' => CoderSupport.IdentifyGray(image) switch
                {
                    // An image already in a gray colorspace keeps its type: only colour storage is reduced to bilevel.
                    GrayKind.Bilevel when !image.IsGray || image.Attributes.Type == ImageType.Bilevel => plain ? '1' : '4',
                    GrayKind.Color => '6',
                    _ => plain ? '2' : '5',
                },
                _ => plain ? '3' : '6',
            };
            WriteOne(image, output, kind, settings);
        }
    }

    private static void WriteOne(Image source, IBufferWriter<byte> output, char kind, MagickSettings settings)
    {
        output.Write($"P{kind}\n");
        if (source.Attributes.Properties.TryGetValue("comment", out string? comment))
            output.Write("#" + comment.Replace("\n", "\n#").Replace("\r", "\r#") + "\n");
        int depth = Math.Clamp(source.Attributes.Depth, 1, 32);
        uint max = depth == 32 ? uint.MaxValue : (1u << depth) - 1;
        if (kind == '7')
        {
            string type = source.ColorChannels switch { 1 => depth == 1 ? "BLACKANDWHITE" : "GRAYSCALE", 4 => "CMYK", _ => "RGB" };
            output.Write($"WIDTH {source.Width}\nHEIGHT {source.Height}\nDEPTH {source.Channels}\nMAXVAL {max}\nTUPLTYPE {type}{(source.HasAlpha ? "_ALPHA" : "")}\nENDHDR\n");
            using Image samples = source.ColorChannels == 1 && depth is 8 or 16 ? QuantumFormat.Polarize(source, settings) : source.Clone();
            WriteRaw(samples, output, SampleConversion.LayoutOf(source), depth, max);
            return;
        }
        output.Write($"{source.Width} {source.Height}\n");
        using Image image = kind is '3' or '6' ? CoderSupport.ToRgbCompatible(source)
            : kind is '1' or '4' ? CoderSupport.ToBilevel(source) : source.Clone();
        switch (kind)
        {
            case '1' or '2' or '3':
                if (kind != '1') output.Write(depth <= 8 ? "255\n" : depth <= 16 ? "65535\n" : "4294967295\n");
                WritePlain(image, output, kind, depth);
                break;
            case '4':
            {
                int stride = (image.Width + 7) / 8, total = CoderSupport.Size((long)stride * image.Height);
                Span<byte> t = output.GetSpan(total)[..total];
                for (int y = 0; y < image.Height; y++)
                    BitPacking.PackBits(image.Row(y), t.Slice(y * stride, stride), belowThreshold: 1);
                output.Advance(total);
                break;
            }
            case '5' or '6':
                output.Write($"{max}\n");
                using (Image samples = kind == '5' && depth is 8 or 16 ? QuantumFormat.Polarize(image, settings) : image.Clone())
                    WriteRaw(samples, output, kind == '5' ? SampleLayout.Gray : SampleLayout.Rgb, depth, max);
                break;
            default: WriteFloat(image, output, kind is 'f' or 'h', half: kind is 'h' or 'H', settings); break;
        }
    }

    private static void WriteRaw(Image image, IBufferWriter<byte> output, SampleLayout layout, int depth, uint max)
    {
        int channels = SampleConversion.ChannelCount(layout), size = depth <= 8 ? 1 : depth <= 16 ? 2 : 4;
        if (depth is 8 or 16)
        {
            CoderSupport.PackRows(image, output, channels * size * image.Width, layout,
                depth == 8 ? SampleFormat.UInt8 : SampleFormat.UInt16BigEndian);
            return;
        }
        int row = CoderSupport.Size((long)channels * size * image.Width), total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride * 4L, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(channels * image.Width);
            Span<float> s = scratch.AsSpan(0, channels * image.Width);
            for (int y = from; y < to; y++)
            {
                SampleConversion.SelectChannels(image, y, s, layout);
                Span<byte> t = target.Span.Slice(y * row, row);
                if (size == 1) SampleConversion.ToLevels(s, t, (int)max);
                else if (size == 2)
                    for (int i = 0; i < s.Length; i++)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(t[(2 * i)..], (ushort)SampleConversion.ToLevel(s[i], max));
                else if (depth == 32) SampleConversion.ToUInt32(s, t, bigEndian: true);
                else
                    for (int i = 0; i < s.Length; i++)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(t[(4 * i)..], SampleConversion.ToLevel(s[i], max));
            }
            ArrayPool<float>.Shared.Return(scratch);
        });
        output.Advance(total);
    }

    private static void WriteFloat(Image image, IBufferWriter<byte> output, bool gray, bool half, MagickSettings settings)
    {
        SampleLayout layout = gray ? SampleLayout.Gray : image.ColorChannels == 4 ? SampleLayout.Cmyk : SampleLayout.Rgb;
        bool big = image.Attributes.Endian != "LSB";
        output.Write(big ? "1.0\n" : "-1.0\n");
        int channels = gray ? 1 : 3, size = half ? 2 : 4;
        QuantumFormat f = new(settings, size * 8, big, true);
        int row = CoderSupport.Size((long)channels * size * image.Width), total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride * 4L, (from, to) =>
        {
            int n = SampleConversion.ChannelCount(layout) * image.Width;
            float[] scratch = ArrayPool<float>.Shared.Rent(n);
            Span<float> s = scratch.AsSpan(0, n);
            for (int y = from; y < to; y++)
            {
                SampleConversion.SelectChannels(image, image.Height - 1 - y, s, layout);
                if (layout == SampleLayout.Cmyk) for (int x = 0; x < image.Width; x++) s.Slice(4 * x, 3).CopyTo(s[(3 * x)..]);
                Span<byte> t = target.Span.Slice(y * row, row);
                if (gray && f.IsMinWhite) QuantumFormat.Invert(s, 1);
                f.Pack(s[..(channels * image.Width)], t);
            }
            ArrayPool<float>.Shared.Return(scratch);
        });
        output.Advance(total);
    }

    /// <summary>Samples separated by blanks, wrapped below 70 characters like the original.</summary>
    private static void WritePlain(Image image, IBufferWriter<byte> output, char kind, int depth)
    {
        SampleLayout layout = kind == '3' ? SampleLayout.Rgb : SampleLayout.Gray;
        int channels = SampleConversion.ChannelCount(layout), column = 0;
        float[] scratch = ArrayPool<float>.Shared.Rent(channels * image.Width);
        Span<byte> number = stackalloc byte[36];
        try
        {
            Span<float> s = scratch.AsSpan(0, channels * image.Width);
            for (int y = 0; y < image.Height; y++)
            {
                SampleConversion.SelectChannels(image, y, s, layout);
                int worst = s.Length * 12 + 16, used = 0;
                Span<byte> t = output.GetSpan(worst);
                for (int x = 0; x < s.Length; x += channels)
                {
                    int n = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        float q = s[x + c];
                        uint v = kind == '1' ? q >= Quantum.Range / 2f ? 0u : 1u
                            : depth <= 8 ? Quantum.ToByte(q) : depth <= 16 ? Quantum.ToUInt16(q) : SampleConversion.ToLevel(q, uint.MaxValue);
                        if (c > 0) number[n++] = (byte)' ';
                        System.Buffers.Text.Utf8Formatter.TryFormat(v, number[n..], out int written);
                        n += written;
                    }
                    if (column != 0)
                    {
                        if (column + n + 1 < 70) { t[used++] = (byte)' '; column++; }
                        else { t[used++] = (byte)'\n'; column = 0; }
                    }
                    number[..n].CopyTo(t[used..]);
                    used += n;
                    column += n;
                }
                t[used++] = (byte)'\n';
                column = 0;
                output.Advance(used);
            }
        }
        finally { ArrayPool<float>.Shared.Return(scratch); }
    }
}

/// <summary>Bilevel row packing, most significant bit first.</summary>
internal static class BitPacking
{
    /// <summary>Expands bits into single-channel samples.</summary>
    public static void UnpackBits(ReadOnlySpan<byte> source, Span<float> target, float zero, float one)
    {
        int x = 0;
        for (; x + 8 <= target.Length; x += 8)
        {
            int b = source[x >> 3];
            Span<float> t = target.Slice(x, 8);
            t[7] = (b & 1) != 0 ? one : zero;
            t[6] = (b & 2) != 0 ? one : zero;
            t[5] = (b & 4) != 0 ? one : zero;
            t[4] = (b & 8) != 0 ? one : zero;
            t[3] = (b & 16) != 0 ? one : zero;
            t[2] = (b & 32) != 0 ? one : zero;
            t[1] = (b & 64) != 0 ? one : zero;
            t[0] = (b & 128) != 0 ? one : zero;
        }
        for (; x < target.Length; x++) target[x] = (source[x >> 3] & (0x80 >> (x & 7))) != 0 ? one : zero;
    }

    /// <summary>Packs single-channel samples, thresholded at half range.</summary>
    public static void PackBits(ReadOnlySpan<float> source, Span<byte> target, int belowThreshold)
    {
        const float Half = Quantum.Range / 2f;
        int invert = belowThreshold == 1 ? 0 : 0xff, x = 0;
        for (; x + 8 <= source.Length; x += 8)
            target[x >> 3] = (byte)(Reverse(System.Runtime.Intrinsics.Vector256.ExtractMostSignificantBits(
                System.Runtime.Intrinsics.Vector256.LessThan(System.Runtime.Intrinsics.Vector256.Create(source.Slice(x, 8)),
                    System.Runtime.Intrinsics.Vector256.Create(Half)))) ^ invert);
        if (x == source.Length) return;
        int b = 0;
        for (int i = x; i < source.Length; i++) if (source[i] < Half == (belowThreshold == 1)) b |= 0x80 >> (i & 7);
        target[x >> 3] = (byte)b;
    }

    private static int Reverse(uint b)
    {
        b = (b & 0xf0) >> 4 | (b & 0x0f) << 4;
        b = (b & 0xcc) >> 2 | (b & 0x33) << 2;
        return (int)((b & 0xaa) >> 1 | (b & 0x55) << 1);
    }
}
