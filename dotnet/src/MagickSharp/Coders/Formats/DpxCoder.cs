using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>SMPTE 268M Digital Moving Picture Exchange (coders/dpx.c).</summary>
internal sealed class DpxCoder : IImageCoder
{
    private const int Luma = 6, Rgb = 50, Rgba = 51, Abgr = 52, CbYCrY422 = 100, CbYACrYA4224 = 101, CbYCr444 = 102;
    private const int HeaderSize = 0x2000;

    public IReadOnlyList<string> Formats { get; } = ["DPX"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("SDPX"u8) || header.StartsWith("XPDS"u8);

    private static readonly FilmProperty[] File =
    [
        new(8, FilmField.Text, "dpx:file.version", 8, Always: true), new(20, FilmField.U32, "dpx:file.ditto.key"),
        new(36, FilmField.Text, "dpx:file.filename", 100, Always: true), new(36, FilmField.Text, "document", 100, Always: true),
        new(136, FilmField.Text, "dpx:file.timestamp", 24), new(160, FilmField.Text, "dpx:file.creator", 100), new(160, FilmField.Text, "software", 100),
        new(260, FilmField.Text, "dpx:file.project", 200), new(260, FilmField.Text, "comment", 200, 100),
        new(460, FilmField.Text, "dpx:file.copyright", 200), new(460, FilmField.Text, "copyright", 200, 100), new(660, FilmField.U32, "dpx:file.encrypt_key"),
    ];

    private static readonly FilmProperty[] Position =
    [
        new(1408, FilmField.U32, "dpx:orientation.x_offset"), new(1412, FilmField.U32, "dpx:orientation.y_offset"),
        new(1416, FilmField.Float, "dpx:orientation.x_center"), new(1420, FilmField.Float, "dpx:orientation.y_center"),
        new(1424, FilmField.U32, "dpx:orientation.x_size"), new(1428, FilmField.U32, "dpx:orientation.y_size"),
    ];

    private static readonly FilmProperty[] Source =
    [
        new(1432, FilmField.Text, "dpx:orientation.filename", 100), new(1532, FilmField.Text, "dpx:orientation.timestamp", 24),
        new(1556, FilmField.Text, "dpx:orientation.device", 32), new(1588, FilmField.Text, "dpx:orientation.serial", 32),
    ];

    private static readonly FilmProperty[] Film =
    [
        new(1664, FilmField.Text, "dpx:film.id", 2), new(1666, FilmField.Text, "dpx:film.type", 2), new(1668, FilmField.Text, "dpx:film.offset", 2),
        new(1670, FilmField.Text, "dpx:film.prefix", 6), new(1676, FilmField.Text, "dpx:film.count", 4), new(1680, FilmField.Text, "dpx:film.format", 32, 4),
        new(1712, FilmField.U32, "dpx:film.frame_position"), new(1716, FilmField.U32, "dpx:film.sequence_extent"), new(1720, FilmField.U32, "dpx:film.held_count"),
        new(1724, FilmField.Float, "dpx:film.frame_rate"), new(1728, FilmField.Float, "dpx:film.shutter_angle"),
        new(1732, FilmField.Text, "dpx:film.frame_id", 32), new(1764, FilmField.Text, "dpx:film.slate", 100),
    ];

    private static readonly FilmProperty[] Television =
    [
        new(1920, FilmField.TimeCode, "dpx:television.time.code"), new(1924, FilmField.TimeCode, "dpx:television.user.bits"),
        new(1928, FilmField.U8, "dpx:television.interlace"), new(1929, FilmField.U8, "dpx:television.field_number"),
        new(1930, FilmField.U8, "dpx:television.video_signal"), new(1931, FilmField.U8, "dpx:television.padding"),
        new(1932, FilmField.Float, "dpx:television.horizontal_sample_rate"), new(1936, FilmField.Float, "dpx:television.vertical_sample_rate"),
        new(1940, FilmField.Float, "dpx:television.frame_rate"), new(1944, FilmField.Float, "dpx:television.time_offset"),
        new(1948, FilmField.Float, "dpx:television.gamma"), new(1952, FilmField.Float, "dpx:television.black_level"),
        new(1956, FilmField.Float, "dpx:television.black_gain"), new(1960, FilmField.Float, "dpx:television.break_point"),
        new(1964, FilmField.Float, "dpx:television.white_level"), new(1968, FilmField.Float, "dpx:television.integration_times"),
    ];

    private static readonly FilmProperty[] User = [new(2048, FilmField.Text, "dpx:user.id", 32)];

    private static string TransferName(int v) => v switch
    {
        0 => "UserDefined", 1 => "PrintingDensity", 2 => "Linear", 3 => "Logarithmic", 4 => "UnspecifiedVideo", 5 => "SMTPE274M", 6 => "ITU-R709",
        7 => "ITU-R601-625L", 8 => "ITU-R601-525L", 9 => "NTSCCompositeVideo", 10 => "PALCompositeVideo", 11 => "ZDepthLinear",
        12 => "ZDepthHomogeneous", _ => "Reserved",
    };

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> h = data.Span;
        if (h.Length < 1408) throw CoderSupport.Truncated();
        if (!Matches(h)) throw CoderSupport.Corrupt("improper image header");
        bool big = h[0] == 'S';
        uint start = FilmHeader.U32(h[4..], big);
        if (start > data.Length || start >= 1664 && data.Length < Math.Min(start, 2080)) throw CoderSupport.Truncated();
        ImageAttributes a = new() { Endian = big ? "MSB" : "LSB" };
        FilmHeader.Read(h, File, big, a);
        int orientation = FilmHeader.U16(h[768..], big), elements = FilmHeader.U16(h[770..], big);
        if (orientation > 7 || elements is < 1 or > 8) throw CoderSupport.Corrupt("improper image header");
        a.Properties["dpx:image.orientation"] = orientation.ToString(CultureInfo.InvariantCulture);
        a.Orientation = FilmHeader.ToOrientation(orientation);
        uint width = FilmHeader.U32(h[772..], big), height = FilmHeader.U32(h[776..], big);
        for (int i = 0; i < 8; i++) a.Properties[$"dpx:image.element[{i}].transfer-characteristic"] = TransferName(h[780 + 72 * i + 21]);
        if (start >= 1664)
        {
            FilmHeader.Read(h, Position, big, a);
            FilmHeader.Read(h, Source, big, a);
            Span<int> border = [FilmHeader.U16(h[1620..], big), FilmHeader.U16(h[1622..], big), FilmHeader.U16(h[1624..], big), FilmHeader.U16(h[1626..], big)];
            if (border[0] != 65535 && border[1] != 65535)
                a.Properties["dpx:orientation.border"] = $"{border[0]}x{border[1]}{CFormat.Signed(border[2])}{CFormat.Signed(border[3])}";
            uint x = FilmHeader.U32(h[1628..], big), y = FilmHeader.U32(h[1632..], big);
            if (x != uint.MaxValue && y != uint.MaxValue) a.Properties["dpx:orientation.aspect_ratio"] = string.Create(CultureInfo.InvariantCulture, $"{x}x{y}");
        }
        if (start >= 1920) FilmHeader.Read(h, Film, big, a);
        if (start >= 2048) FilmHeader.Read(h, Television, big, a);
        long at = Math.Max(start, start > 2080 ? 2080 : start >= 2048 ? 2048 : start >= 1920 ? 1920 : start >= 1664 ? 1664 : 1408);
        if (start > 2080)
        {
            FilmHeader.Read(h, User, big, a);
            uint user = FilmHeader.U32(h[32..], big);
            if (user != uint.MaxValue && user > 32)
            {
                if (user - 32 > data.Length - 2080) throw CoderSupport.Truncated();
                a.Profiles["dpx:user-data"] = h.Slice(2080, (int)user - 32).ToArray();
                at = Math.Max(at, 2080 + (long)user - 32);
            }
        }
        List<Image> images = [];
        try
        {
            for (int i = 0; i < elements; i++) images.Add(ReadElement(data, h.Slice(780 + 72 * i, 72), big, a, width, height, settings, ref at));
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    private static Image ReadElement(ReadOnlyMemory<byte> data, ReadOnlySpan<byte> e, bool big, ImageAttributes a, uint width, uint height, MagickSettings settings, ref long at)
    {
        uint offset = FilmHeader.U32(e[28..], big);
        if (offset is not (0 or uint.MaxValue)) at = offset;
        int descriptor = e[20], transfer = e[21], bits = e[23];
        bool pad = FilmHeader.U16(e[24..], big) != 0;
        if (bits is < 1 or > 32) throw CoderSupport.Corrupt("improper image header");
        int samples = descriptor switch { CbYCrY422 => 2, CbYACrYA4224 or CbYCr444 or Rgb => 3, Abgr or Rgba => 4, _ => 1 };
        Colorspace space = descriptor switch
        {
            CbYCrY422 or CbYACrYA4224 or CbYCr444 => Colorspace.Rec709YCbCr,
            Luma => Colorspace.Gray,
            _ => transfer is 1 or 3 ? Colorspace.Log : Colorspace.sRGB,
        };
        long row = FilmHeader.RowBytes(width, samples, bits, pad);
        if (at > data.Length || row * height > data.Length - at) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, space, samples == 4, data.Length, 8, clear: true);
        image.Attributes = a.Clone();
        image.Attributes.Describe(space);
        image.Attributes.Depth = bits;
        image.Attributes.Type = samples > 1 ? ImageType.TrueColor : bits == 1 ? ImageType.Bilevel : ImageType.Grayscale;
        QuantumFormat real = new(settings, bits, big);
        if (real.Depth != bits) real = default;
        // 12-bit samples of four channels are one stream of bits, whatever the header says.
        SamplePacker packer = new(bits, samples == 4 && bits == 12 ? SamplePacking.Stream : pad ? samples == 1 && big ? SamplePacking.PaddedReversed : SamplePacking.Padded
            : samples is 3 or 4 or 2 ? SamplePacking.Words : SamplePacking.Stream, big, real);
        ReadOnlyMemory<byte> source = data.Slice((int)at, (int)(row * height));
        at += row * height;
        int columns = image.Width, count = columns * samples;
        bool isInverted = samples == 1 && new QuantumFormat(settings, bits, big).IsMinWhite;
        RowParallel.ForRange(image.Height, count * 2L, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(count);
            Span<float> s = scratch.AsSpan(0, count);
            for (int y = from; y < to; y++)
            {
                packer.Unpack(source.Span.Slice((int)(y * row), (int)row), s);
                if (isInverted) QuantumFormat.Invert(s, 1);
                Span<float> t = image.MutableRow(y);
                if (descriptor == CbYCrY422) Expand422(s, t);
                else if (samples == 1 && image.ColorChannels > 1) Planes.Insert(s, t, 0, image.Channels);
                else
                {
                    s.CopyTo(t);
                    // Stored as Cb, Y, Cr.
                    if (space == Colorspace.Rec709YCbCr) for (int x = 0; x + 1 < t.Length; x += 3) (t[x], t[x + 1]) = (t[x + 1], t[x]);
                }
            }
            ArrayPool<float>.Shared.Return(scratch);
        });
        return image;
    }

    private static void Expand422(ReadOnlySpan<float> s, Span<float> t)
    {
        for (; s.Length >= 4; s = s[4..], t = t[6..])
        {
            (t[0], t[1], t[2]) = (s[1], s[0], s[2]);
            (t[3], t[4], t[5]) = (s[3], s[0], s[2]);
        }
        // The last pixel of an odd row has no Cr.
        if (s.Length >= 2) (t[0], t[1], t[2]) = (s[1], s[0], 0);
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image image = images[0];
        using Image? converted = image.HasAlpha && image.Colorspace is Colorspace.YCbCr or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr ? image.Clone() : null;
        if (converted is not null)
        {
            // The original writes a file here that it cannot read: samples of alpha are missing.
            ColorspaceTransform.Convert(converted, Colorspace.sRGB);
            image = converted;
        }
        ImageAttributes a = image.Attributes;
        byte[]? profile = a.Profiles.GetValueOrDefault("dpx:user-data");
        if (profile?.Length > 1048576) throw new MagickException("profile size exceeds limit");
        int start = profile is null ? HeaderSize : (HeaderSize + profile.Length + HeaderSize - 1) / HeaderSize * HeaderSize;
        byte[] header = new byte[start];
        Span<byte> h = header;
        int bits = Math.Clamp(a.Depth, 1, 32);
        bool ycc = image.Colorspace is Colorspace.YCbCr or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr, pad = bits is 10 or 12;
        int descriptor = ycc ? CbYCr444 : image.HasAlpha ? Rgba : !IsTrueColor(settings) && CoderSupport.IdentifyGray(image) != GrayKind.Color ? Luma : Rgb;
        int samples = descriptor switch { Luma => 1, Rgba => 4, _ => 3 };
        long channels = (ImageTypes.IsGray(a.Type) ? 1 : 3) + (image.HasAlpha ? 1 : 0);
        bool big = a.Endian != "LSB";
        (big ? "SDPX"u8 : "XPDS"u8).CopyTo(h);
        FilmHeader.PutU32(h[4..], (uint)start, big);
        "V2.0"u8.CopyTo(h[8..]);
        FilmHeader.PutU32(h[16..], (uint)(channels * image.Width * image.Height + start), big);
        FilmHeader.PutU32(h[20..], 1, big);
        FilmHeader.PutU32(h[24..], 0x680, big);
        FilmHeader.PutU32(h[28..], 0x180, big);
        if (profile is not null) FilmHeader.PutU32(h[32..], (uint)((profile.Length + HeaderSize - 1) / HeaderSize * HeaderSize), big);
        FilmHeader.PutText(h.Slice(136, 24), DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture));
        FilmHeader.PutText(h.Slice(160, 100), "MagickSharp");
        FilmHeader.Write(h, Array.FindAll(File, static f => f.Name is "dpx:file.filename" or "dpx:file.creator" or "dpx:file.project" or "dpx:file.copyright"), big, Find);
        FilmHeader.PutU32(h[660..], uint.MaxValue, big);
        FilmHeader.PutU16(h[768..], (ushort)FilmHeader.FromOrientation(a.Orientation), big);
        FilmHeader.PutU16(h[770..], 1, big);
        FilmHeader.PutU32(h[772..], (uint)image.Width, big);
        FilmHeader.PutU32(h[776..], (uint)image.Height, big);
        h[800] = (byte)descriptor;
        h[801] = image.Colorspace == Colorspace.Log ? (byte)1 : (byte)0;
        h[803] = (byte)bits;
        h[805] = pad ? (byte)1 : (byte)0;
        FilmHeader.PutU32(h[808..], (uint)start, big);
        if (a.SourceWidth == image.Width && a.SourceHeight == image.Height) FilmHeader.Write(h, Position, big, Find);
        FilmHeader.Write(h, Array.FindAll(Source, static f => f.Name != "dpx:orientation.timestamp"), big, Find);
        if (Find("dpx:orientation.border") is { } border)
        {
            Geometry.Parse(border, out GeometryInfo g);
            double sigma = border.Contains('x') ? g.Sigma : g.Rho;
            int at = 1620;
            foreach (double v in (ReadOnlySpan<double>)[g.Rho, sigma, g.Xi, g.Psi])
            {
                FilmHeader.PutU16(h[at..], (ushort)(int)Math.Clamp(v + 0.5, 0, 65535), big);
                at += 2;
            }
        }
        if (Find("dpx:orientation.aspect_ratio") is { } ratio)
        {
            GeometryFlags f = Geometry.Parse(ratio, out GeometryInfo g);
            FilmHeader.PutU32(h[1628..], (uint)Math.Clamp(g.Rho + 0.5, 0, uint.MaxValue), big);
            FilmHeader.PutU32(h[1632..], (uint)Math.Clamp(((f & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho) + 0.5, 0, uint.MaxValue), big);
        }
        FilmHeader.Write(h, Film, big, Find);
        FilmHeader.Write(h, Television, big, Find);
        FilmHeader.Write(h, User, big, Find);
        profile?.CopyTo(h[2080..]);
        output.Write(header);

        // Floating-point numbers of another size than the header says cannot be read.
        QuantumFormat real = new(settings, bits, big);
        bool isInverted = samples == 1 && real.IsMinWhite;
        if (real.Depth != bits) real = default;
        SamplePacker packer = new(bits, !pad || samples == 4 && bits == 12 ? SamplePacking.Stream : samples == 1 && big ? SamplePacking.PaddedReversed : SamplePacking.Padded, big, real);
        SampleLayout layout = descriptor switch { Luma => SampleLayout.Gray, Rgba => SampleLayout.Rgba, _ => SampleLayout.Rgb };
        WriteRows(image, output, CoderSupport.Size(FilmHeader.RowBytes(image.Width, samples, bits, pad)), layout, packer, ycc, isInverted);

        string? Find(string key) => a.Artifacts.GetValueOrDefault(key) ?? a.Properties.GetValueOrDefault(key);
    }

    private static bool IsTrueColor(MagickSettings settings) => string.Equals(settings.Type, "TrueColor", StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes all rows through a packer, in parallel bands.</summary>
    internal static void WriteRows(Image image, IBufferWriter<byte> output, int rowBytes, SampleLayout layout, SamplePacker packer, bool swapLuma = false, bool isInverted = false)
    {
        int count = image.Width * SampleConversion.ChannelCount(layout), band = Math.Max(1, Math.Min(image.Height, (1 << 22) / Math.Max(rowBytes, 1)));
        byte[] data = ArrayPool<byte>.Shared.Rent(CoderSupport.Size((long)rowBytes * band));
        try
        {
            for (int top = 0; top < image.Height; top += band)
            {
                int rows = Math.Min(band, image.Height - top);
                RowParallel.ForRange(rows, count * 2L, (from, to) =>
                {
                    float[] scratch = ArrayPool<float>.Shared.Rent(count);
                    Span<float> s = scratch.AsSpan(0, count);
                    for (int y = from; y < to; y++)
                    {
                        SampleConversion.SelectChannels(image, top + y, s, layout);
                        if (swapLuma) for (int x = 0; x + 1 < s.Length; x += 3) (s[x], s[x + 1]) = (s[x + 1], s[x]);
                        if (isInverted) QuantumFormat.Invert(s, 1);
                        Span<byte> t = data.AsSpan(y * rowBytes, rowBytes);
                        t.Clear();
                        packer.Pack(s, t);
                    }
                    ArrayPool<float>.Shared.Return(scratch);
                });
                output.Write(data.AsSpan(0, rows * rowBytes));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }
}
