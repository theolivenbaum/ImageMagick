using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MagickSharp.Coders.Lossy;

internal sealed partial class JpegCoder
{
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        // The pictures of a stereo pair, side by side.
        using Image image = format == "JPS" && images.Count > 1 ? Operators.ImageJoiner.Append(images, stack: false) : images[0].Clone();
        ImageAttributes a = image.Attributes;
        bool trueColor = string.Equals(settings.Type, "TrueColor", StringComparison.OrdinalIgnoreCase);
        JpegColorSpace input = InputSpace(image, trueColor, a);

        int quality = a.Quality switch { > 100 => 100, > 0 => a.Quality, _ => 92 };
        if (string.Equals(settings.Compression, "LosslessJPEG", StringComparison.OrdinalIgnoreCase)) quality = 100;
        if (settings.Option("jpeg:extent") is { } extent) quality = SearchQuality(image, format, settings, input, extent);
        Encode(image, output, format, settings, input, quality);
    }

    private static JpegColorSpace InputSpace(Image image, bool trueColor, ImageAttributes a)
    {
        switch (image.Colorspace)
        {
            case Colorspace.CMYK: return JpegColorSpace.Cmyk;
            case Colorspace.YCbCr or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr: return JpegColorSpace.YCbCr;
            case Colorspace.Gray or Colorspace.LinearGray: return trueColor ? JpegColorSpace.Rgb : JpegColorSpace.Grayscale;
            case Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Transparent: break;
            default:
                ColorspaceTransform.Convert(image, Colorspace.sRGB);
                break;
        }
        bool keep = trueColor || a.Properties.GetValueOrDefault("colorspace:auto-grayscale")?.ToLowerInvariant() is "false" or "off" or "no" or "0";
        return !keep && CodecSimd.IsGray(image) ? JpegColorSpace.Grayscale : JpegColorSpace.Rgb;
    }

    /// <summary>-define jpeg:extent: the best quality whose file is not larger.</summary>
    private static int SearchQuality(Image image, string format, MagickSettings settings, JpegColorSpace input, string extent)
    {
        double limit = ParseSize(extent);
        int minimum = 2, maximum = settings.Quality is >= 2 and <= 100 ? settings.Quality.Value : 100;
        using PooledBufferWriter trial = new();
        while (minimum < maximum)
        {
            int quality = minimum + (maximum - minimum + 1) / 2;
            trial.Clear();
            Encode(image, trial, format, settings, input, quality);
            if (trial.WrittenCount <= limit) minimum = quality;
            else maximum = quality - 1;
        }
        return minimum;
    }

    /// <summary>SiPrefixToDoubleInterval(): "200kb", "1.5MiB".</summary>
    internal static double ParseSize(string text)
    {
        int p = 0;
        double v = Geometry.ReadDouble(text, ref p);
        ReadOnlySpan<char> rest = text.AsSpan(p).Trim();
        if (rest.IsEmpty) return v;
        if (rest[0] == '%') return v; // of the interval 100
        int power = "kmgtpezy".IndexOf(char.ToLowerInvariant(rest[0])) + 1;
        return power == 0 ? v : v * Math.Pow(rest.Length > 1 && rest[1] is 'i' or 'I' ? 1024 : 1000, power);
    }

    private static void Encode(Image image, IBufferWriter<byte> output, string format, MagickSettings settings, JpegColorSpace input, int quality)
    {
        if (image.Width > 65500 || image.Height > 65500) throw new MagickException($"Maximum supported image dimension is 65500 pixels `{settings.OutputName}'");
        ImageAttributes a = image.Attributes;
        bool expandGray = input == JpegColorSpace.Rgb && image.IsGray;
        int step = expandGray ? 3 : input == JpegColorSpace.Grayscale ? 1 : image.Channels;
        JpegEncoder encoder = new(image.Width, image.Height, input, step)
        {
            DctMethod = DctMethod(settings, quality <= 90 ? JpegDctMethod.Fast : JpegDctMethod.Slow),
            Optimize = settings.Option("jpeg:optimize-coding") is not { } optimize || IsTrue(optimize),
            Arithmetic = IsTrue(settings.Option("jpeg:arithmetic-coding")),
            Progressive = format == "PJPEG" || settings.Interlace is not (null or Interlace.None),
        };
        if (settings.Option("jpeg:restart-interval") is { } restart)
        {
            if (ToInteger(restart) is >= 0 and <= 65535 and long interval) encoder.RestartInterval = (int)interval;
            else settings.Session.Warn($"InvalidArgument 'jpeg:restart-interval': '{restart}'");
        }
        if (a.ResolutionX is > 0 and < 32767 && a.ResolutionY is > 0 and < 32767 && (int)a.ResolutionX > 0 && (int)a.ResolutionY > 0)
        {
            encoder.WriteJfif = true;
            (encoder.DensityX, encoder.DensityY) = ((int)a.ResolutionX, (int)a.ResolutionY);
            encoder.DensityUnit = a.Units switch
            {
                ResolutionUnits.PixelsPerInch => 1,
                ResolutionUnits.PixelsPerCentimeter => 2,
                _ => 0,
            };
        }

        int chroma = quality, luma = quality;
        if (settings.Option("quality") is { } pair && Geometry.Parse(pair, out GeometryInfo q) is var f
            && (f & GeometryFlags.Rho) != 0 && (f & GeometryFlags.Sigma) != 0)
            (luma, chroma) = ((int)(q.Rho + 0.5), (int)(q.Sigma + 0.5));
        encoder.SetQuality(luma, chroma);
        SetSampling(encoder, a, settings, input, quality);
        if (settings.Option("jpeg:q-table") is { } tables) SetTables(encoder, tables, quality);
        encoder.Encode(RowSource(image, input, expandGray), output, o => WriteMarkers(o, a, settings));
    }

    private static void SetSampling(JpegEncoder encoder, ImageAttributes a, MagickSettings settings, JpegColorSpace input, int quality)
    {
        string? factors = null, space = settings.Option("jpeg:colorspace") ?? a.Properties.GetValueOrDefault("jpeg:colorspace");
        if (space is null || int.TryParse(space, out int number) && number == (int)input)
            factors = settings.Option("jpeg:sampling-factor") ?? a.Properties.GetValueOrDefault("jpeg:sampling-factor");
        factors = settings.SamplingFactor ?? factors;
        if (factors is null)
        {
            if (quality < 90) return;
            foreach (JpegEncoder.Component c in encoder.Components) c.H = c.V = 1;
            return;
        }
        string[] list = factors.Split(',');
        for (int i = 0; i < encoder.Components.Length; i++)
        {
            JpegEncoder.Component c = encoder.Components[i];
            (c.H, c.V) = (1, 1);
            if (i >= list.Length) continue;
            GeometryFlags f = Geometry.Parse(list[i], out GeometryInfo g);
            c.H = (int)g.Rho;
            c.V = (f & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : c.H;
        }
    }

    /// <summary>GetQuantizationTable(): config/quantization-table.xml describes the format. Unusable tables are ignored.</summary>
    private static void SetTables(JpegEncoder encoder, string path, int quality)
    {
        XElement root;
        try
        {
            using XmlReader reader = XmlReader.Create(path, new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            root = XElement.Load(reader);
        }
        catch (Exception e) when (e is IOException or XmlException or UnauthorizedAccessException) { return; }
        Span<uint> levels = stackalloc uint[64];
        for (int slot = 0; slot < 4; slot++)
        {
            string name = slot.ToString();
            XElement? table = root.Elements("table").FirstOrDefault(t => (string?)t.Attribute("slot") == name || (string?)t.Attribute("alias") == name);
            if (table?.Element("description") is null || table.Element("levels") is not { } values) continue;
            if (!int.TryParse((string?)values.Attribute("width"), out int w) || !int.TryParse((string?)values.Attribute("height"), out int h)
                || !double.TryParse((string?)values.Attribute("divisor"), CultureInfo.InvariantCulture, out double divisor)
                || w <= 0 || h <= 0 || divisor == 0) continue;
            string[] items = values.Value.Split((char[])[',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            long count = Math.Min((long)w * h, items.Length);
            if (items.Length > (long)w * h || count == 0) continue;
            for (int i = 0; i < 64; i++)
                levels[i] = i < count && double.TryParse(items[i], CultureInfo.InvariantCulture, out double v) ? (uint)(v / divisor + 0.5)
                    : i < count || i == 0 ? 0 : levels[i - 1];
            encoder.SetTable(slot, levels, quality);
        }
    }

    private static JpegEncoder.RowSource RowSource(Image image, JpegColorSpace input, bool expandGray)
    {
        if (input == JpegColorSpace.Grayscale && image.Channels > 1)
        {
            // Only equal samples get here (or gray with alpha), so any of them is the luma.
            int step = image.Channels;
            return (y, d) =>
            {
                ReadOnlySpan<float> s = image.Row(y);
                for (int x = 0, i = 0; x < d.Length; x++, i += step) d[x] = Quantum.ToByte(s[i]);
            };
        }
        if (expandGray)
        {
            int step = image.Channels;
            return (y, d) =>
            {
                ReadOnlySpan<float> s = image.Row(y);
                for (int x = 0, i = 0; x < d.Length; x += 3, i += step) d.Slice(x, 3).Fill(Quantum.ToByte(s[i]));
            };
        }
        if (input == JpegColorSpace.Cmyk) return (y, d) => CodecSimd.QuantaToInvertedBytes(image.Row(y), d);
        return (y, d) => CodecSimd.QuantaToBytes(image.Row(y), d);
    }

    // ---- Comment and profiles ------------------------------------------------------------------------------------

    private static void WriteMarkers(IBufferWriter<byte> o, ImageAttributes a, MagickSettings settings)
    {
        if (a.Properties.TryGetValue("comment", out string? comment)) WriteChunks(o, 0xFE, Metadata.ProfileReader.Bytes(comment));
        bool photoshop = false;
        foreach ((string name, byte[] data) in a.Profiles.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            switch (name.ToLowerInvariant())
            {
                case ['a', 'p', 'p', .. string number]:
                    if (ToInteger(number) is >= 0 and <= 15 and long marker) WriteChunks(o, 0xE0 + (int)marker, data);
                    else settings.Session.Warn($"InvalidAPPMarker `{settings.OutputName}'");
                    break;
                case "exif":
                    if (data.Length <= 65533) WriteMarker(o, 0xE1, [], data);
                    else settings.Session.Warn($"exif profile size exceeds limit and will be truncated `{settings.OutputName}'");
                    break;
                case "icc" when data.Length <= 255 * 65519:
                    for (int i = 0, n = 1; i < data.Length; i += 65519, n++)
                        WriteMarker(o, 0xE2, [.. "ICC_PROFILE\0"u8, (byte)n, (byte)((data.Length + 65518) / 65519)],
                            data.AsSpan(i, Math.Min(data.Length - i, 65519)));
                    break;
                case "icc": settings.Session.Warn($"ProfileSizeExceedsLimit `{settings.OutputName}'"); break;
                case "iptc" or "8bim" when !photoshop:
                    photoshop = true;
                    for (int i = 0; i < data.Length; i += 65500)
                    {
                        ReadOnlySpan<byte> part = data.AsSpan(i, Math.Min(data.Length - i, 65500));
                        byte[] head = data.AsSpan().StartsWith("8BIM"u8) ? [.. "Photoshop 3.0\0"u8]
                            : [.. "Photoshop 3.0\0"u8, .. "8BIM\x04\x04\0\0\0\0"u8, (byte)(part.Length >> 8), (byte)part.Length];
                        WriteMarker(o, 0xED, head, part, pad: (part.Length & 1) != 0);
                    }
                    break;
                case "xmp":
                    ReadOnlySpan<byte> space = "http://ns.adobe.com/xap/1.0/\0"u8;
                    if (data.Length + space.Length <= 65533) WriteMarker(o, 0xE1, space, data);
                    else settings.Session.Warn($"XmpProfileSizeExceedsLimit `{settings.OutputName}'");
                    break;
            }
        }
    }

    /// <summary>strtol(): what follows the number does not matter.</summary>
    private static long ToInteger(string text)
    {
        ReadOnlySpan<char> t = text.AsSpan().TrimStart();
        int end = t.Length > 0 && t[0] is '-' or '+' ? 1 : 0;
        while (end < t.Length && char.IsAsciiDigit(t[end])) end++;
        return long.TryParse(t[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) ? value : end > 1 ? long.MaxValue : 0;
    }

    private static void WriteChunks(IBufferWriter<byte> o, int marker, ReadOnlySpan<byte> data)
    {
        for (; !data.IsEmpty; data = data[Math.Min(data.Length, 65533)..])
            WriteMarker(o, marker, [], data[..Math.Min(data.Length, 65533)]);
    }

    private static void WriteMarker(IBufferWriter<byte> o, int marker, ReadOnlySpan<byte> head, ReadOnlySpan<byte> data, bool pad = false)
    {
        Span<byte> d = o.GetSpan(4);
        d[0] = 0xFF;
        d[1] = (byte)marker;
        BinaryPrimitives.WriteUInt16BigEndian(d[2..], (ushort)(2 + head.Length + data.Length + (pad ? 1 : 0)));
        o.Advance(4);
        o.Write(head);
        o.Write(data);
        if (pad) o.Write<byte>([0]);
    }
}
