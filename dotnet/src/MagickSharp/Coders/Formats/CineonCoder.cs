using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;

namespace MagickSharp.Coders.Formats;

/// <summary>Kodak Cineon (coders/cin.c).</summary>
internal sealed class CineonCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["CIN"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0x80, 0x2a, 0x5f, 0xd7]);

    private static readonly FilmProperty[] Header =
    [
        new(24, FilmField.Text, "dpx:file.version", 8, 7, true), new(32, FilmField.Text, "dpx:file.filename", 100, 99, true),
        new(132, FilmField.Text, "dpx:file.create_date", 12, 11, true), new(144, FilmField.Text, "dpx:file.create_time", 12, 11, true),
        new(452, FilmField.Text, "dpx:image.label", 200, 199, true),
        new(712, FilmField.S32, "dpx:origination.x_offset"), new(716, FilmField.U32, "dpx:origination.y_offset", Always: true),
        new(720, FilmField.Text, "dpx:origination.filename", 100, 99, true), new(820, FilmField.Text, "dpx:origination.create_date", 12, 11, true),
        new(832, FilmField.Text, "dpx:origination.create_time", 12, 11, true), new(844, FilmField.Text, "dpx:origination.device", 64, 63, true),
        new(908, FilmField.Text, "dpx:origination.model", 32, 31, true), new(940, FilmField.Text, "dpx:origination.serial", 32, 31, true),
    ];

    private static readonly FilmProperty[] Film =
    [
        new(1024, FilmField.S8, "dpx:film.id"), new(1025, FilmField.S8, "dpx:film.type"), new(1026, FilmField.S8, "dpx:film.offset"),
        new(1028, FilmField.U32, "dpx:film.prefix", Always: true), new(1036, FilmField.Text, "dpx:film.format", 32, 31, true),
        new(1068, FilmField.U32, "dpx:film.frame_position", Always: true), new(1072, FilmField.Float, "dpx:film.frame_rate"),
        new(1076, FilmField.Text, "dpx:film.frame_id", 32, 31, true), new(1108, FilmField.Text, "dpx:film.slate_info", 200, 199, true),
    ];

    private static long RowBytes(long width, int samples, int bits) => FilmHeader.RowBytes(width, samples, bits, bits != 16);

    /// <summary>"-define quantum:format=floating-point", as far as the numbers have the size that the header says.</summary>
    private static QuantumFormat Real(MagickSettings settings, int bits) => new QuantumFormat(settings, bits, true) is var f && f.Depth == bits ? f : default;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> h = data.Span;
        if (h.Length < 1024) throw CoderSupport.Truncated();
        if (!Matches(h)) throw CoderSupport.Corrupt("improper image header");
        uint start = BinaryPrimitives.ReadUInt32BigEndian(h[4..]), user = BinaryPrimitives.ReadUInt32BigEndian(h[16..]);
        if (start < 712) throw CoderSupport.Corrupt("improper image header");
        ImageAttributes a = new() { Endian = "MSB" };
        FilmHeader.Read(h, Header, true, a);
        if (h[192] != 255) a.Properties["dpx:image.orientation"] = h[192].ToString(CultureInfo.InvariantCulture);
        a.Orientation = FilmHeader.ToOrientation(h[192]);
        long at = 1024;
        if (start > 2048 && user != 0)
        {
            if (h.Length < 2048 || user > data.Length - 2048) throw CoderSupport.Truncated();
            FilmHeader.Read(h, Film, true, a);
            a.Profiles["dpx:user.data"] = h.Slice(2048, (int)user).ToArray();
            at = 2048 + user;
        }
        at = Math.Max(at, start);
        if (at > data.Length) throw CoderSupport.Truncated();
        int bits = h[198], samples = h[193] == 1 ? 1 : 3;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(h[200..]), height = BinaryPrimitives.ReadUInt32BigEndian(h[204..]);
        if (bits is 0 or > 64) throw CoderSupport.Corrupt("improper image header");
        if (bits > 32) throw new MagickException($"Cineon samples of {bits} bits are not supported");
        if ((long)width * height / 8 > data.Length) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.Log, false, data.Length, 8);
        image.Attributes = a;
        a.Describe(Colorspace.Log);
        a.Depth = bits;
        a.Type = samples == 3 ? ImageType.TrueColor : bits == 1 ? ImageType.Bilevel : ImageType.Grayscale;
        SamplePacker packer = new(bits, samples == 1 ? SamplePacking.PaddedReversed : SamplePacking.Padded, true, Real(settings, bits));
        long row = RowBytes(width, samples, bits);
        ReadOnlyMemory<byte> source = data[(int)at..];
        int count = image.Width * samples;
        // A file that ends early keeps the background colour in the missing rows.
        RowParallel.ForRange(image.Height, count * 2L, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(count);
            for (int y = from; y < to; y++)
            {
                Span<float> t = image.MutableRow(y), s = scratch.AsSpan(0, count);
                if (samples == 1 || (y + 1) * row > source.Length) t.Fill(Quantum.Range);
                if ((y + 1) * row > source.Length) continue;
                packer.Unpack(source.Span.Slice((int)(y * row), (int)row), s);
                if (samples == 3) s.CopyTo(t);
                else Planes.Insert(s, t, 0, 3);
            }
            ArrayPool<float>.Shared.Return(scratch);
        });
        if (row * height > source.Length) settings.Session.EndOfFile();
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = images[0].Clone();
        if (image.Colorspace != Colorspace.Log) ColorspaceTransform.Convert(image, Colorspace.Log);
        ImageAttributes a = image.Attributes;
        byte[]? profile = a.Profiles.GetValueOrDefault("dpx:user.data");
        int user = profile is null ? 0 : (int)(((long)profile.Length + 0x2000 - 1) / 0x2000 * 0x2000), start = 0x800 + user;
        byte[] header = new byte[start];
        Span<byte> h = header;
        U32(h, 0, 0x802A5FD7);
        U32(h, 4, (uint)start);
        U32(h, 8, 0x400);
        U32(h, 12, 0x400);
        U32(h, 16, (uint)user);
        U32(h, 20, (uint)(4L * image.Width * image.Height + start));
        FilmHeader.PutText(h.Slice(24, 8), "V4.5");
        FilmHeader.PutText(h.Slice(32, 100), a.FileName);
        FilmHeader.PutText(h.Slice(720, 100), a.FileName);
        string date = DateTime.UtcNow.ToString("yyyy:MM:dd", CultureInfo.InvariantCulture), time = DateTime.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "UTC";
        foreach (int at in (ReadOnlySpan<int>)[132, 820])
        {
            FilmHeader.PutText(h.Slice(at, 12), date);
            FilmHeader.PutText(h.Slice(at + 12, 12), time);
        }
        h[193] = 3;
        int bits = Math.Clamp(a.Depth, 1, 32);
        for (int i = 0; i < 8; i++)
        {
            Span<byte> c = h[(196 + 28 * i)..];
            c[2] = (byte)bits;
            U32(c, 4, (uint)image.Width);
            U32(c, 8, (uint)image.Height);
            Float(c, 20, uint.MaxValue >> (32 - bits));
            Float(c, 24, 2.048);
        }
        Chromaticity p = a.Chromaticity;
        int o = 420;
        foreach (double v in (ReadOnlySpan<double>)[p.WhiteX, p.WhiteY, p.RedX, p.RedY, p.GreenX, p.GreenY, p.BlueX, p.BlueY])
        {
            Float(h, o, v);
            o += 4;
        }
        h[681] = 5;
        FilmHeader.Write(h, Array.FindAll(Header, static f => !f.Name.Contains("create", StringComparison.Ordinal) && f.Name != "dpx:file.version"), true, Find);
        FilmHeader.Write(h, [new(972, FilmField.Float, "dpx:origination.x_pitch"), new(976, FilmField.Float, "dpx:origination.y_pitch"), .. Film,
            new(1032, FilmField.U32, "dpx:film.count")], true, Find);
        Float(h, 980, a.Gamma);
        profile?.CopyTo(h[2048..]);
        output.Write(header);
        DpxCoder.WriteRows(image, output, CoderSupport.Size(RowBytes(image.Width, 3, bits)), SampleLayout.Rgb,
            new(bits, SamplePacking.Padded, true, Real(settings, bits)));

        string? Find(string key) => settings.Option(key) ?? a.Properties.GetValueOrDefault(key);
        static void U32(Span<byte> h, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(h[at..], v);
        static void Float(Span<byte> h, int at, double v) => BinaryPrimitives.WriteSingleBigEndian(h[at..], (float)v);
    }
}
