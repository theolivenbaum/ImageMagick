using System.Buffers.Binary;
using System.Text;

namespace MagickSharp.Coders.Lossy;

/// <summary>Attaches embedded profiles to an image and takes over what they say about it (MagickCore/profile.c).</summary>
internal static class ProfileReader
{
    internal static void Set(ImageAttributes a, string name, byte[] data)
    {
        // PatchCorruptProfile(): a bare TIFF header gets the prefix that EXIF has in JPEG files.
        if ((name is "exif" or "app1") && data.Length > 2 && (data[0] | 32) == (data[1] | 32) && (data[0] | 32) is ('m' or 'i'))
            data = [.. "Exif\0\0"u8, .. data];
        if (name == "app1" && data.AsSpan().StartsWith("Exif"u8)) name = "exif";
        if (name == "xmp")
        {
            int end = data.AsSpan().IndexOf("<?xpacket end=\"w\"?>"u8);
            if (end >= 0) data = data[..(end + 19)];
        }
        a.Profiles[name] = data;
        if (name == "8bim") ReadResources(a, data);
    }

    /// <summary>Photoshop image resources: resolution and nested profiles.</summary>
    private static void ReadResources(ImageAttributes a, byte[] block)
    {
        ReadOnlySpan<byte> d = block;
        while (d.Length >= 12 && d.StartsWith("8BIM"u8))
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), name = d[6];
            d = d[7..];
            int skip = name + ((name + 1) & 1);
            if (name >= d.Length || d.Length - skip < 4) return;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d[skip..]);
            d = d[(skip + 4)..];
            if (size > d.Length) return;
            ReadOnlySpan<byte> value = d[..(int)size];
            if (size > 0)
            {
                switch (id)
                {
                    case 0x03ed when size >= 16:
                    {
                        bool metric = BinaryPrimitives.ReadUInt16BigEndian(value[4..]) == 2;
                        double unit = metric ? 65536.0 * 2.54 : 65536.0;
                        a.ResolutionX = BinaryPrimitives.ReadUInt32BigEndian(value) / unit;
                        a.ResolutionY = BinaryPrimitives.ReadUInt32BigEndian(value[8..]) / unit;
                        a.Units = metric ? ResolutionUnits.PixelsPerCentimeter : ResolutionUnits.PixelsPerInch;
                        break;
                    }
                    case 0x0404: a.Profiles["iptc"] = value.ToArray(); break;
                    case 0x040f: a.Profiles["icc"] = value.ToArray(); break;
                    case 0x0422: a.Profiles["exif"] = value.ToArray(); break;
                    case 0x0424: a.Profiles["xmp"] = value.ToArray(); break;
                }
            }
            d = d[Math.Min((int)size + ((int)size & 1), d.Length)..];
        }
    }

    /// <summary>What ReadImage() does after every decoder: the page, and orientation and resolution from EXIF.</summary>
    internal static void Finish(Image image)
    {
        ImageAttributes a = image.Attributes;
        Rect page = a.Page;
        if (page.Width == 0) page.Width = image.Width;
        if (page.Height == 0) page.Height = image.Height;
        a.Page = page;
        if (a.Profiles.TryGetValue("exif", out byte[]? exif)) ReadExif(a, exif);
    }

    private static void ReadExif(ImageAttributes a, ReadOnlySpan<byte> d)
    {
        int start = d.IndexOf("Exif\0\0"u8);
        if (start >= 0) d = d[(start + 6)..];
        if (d.Length < 8) return;
        bool big = d[0] == 'M';
        if (!(d[..4].SequenceEqual("MM\0*"u8) || d[..4].SequenceEqual("II*\0"u8))) return;
        uint offset = U32(d, 4, big);
        if (offset > d.Length - 2) return;
        int entries = U16(d, (int)offset, big);
        double x = 0, y = 0;
        for (int i = 0, p = (int)offset + 2; i < entries && p <= d.Length - 12; i++, p += 12)
        {
            int tag = U16(d, p, big), type = U16(d, p + 2, big);
            switch (tag)
            {
                case 0x112 when type == 3:
                    int o = U16(d, p + 8, big);
                    if (o <= 8) a.Orientation = (Orientation)o;
                    break;
                case 0x11a or 0x11b when type == 5:
                    uint at = U32(d, p + 8, big);
                    if (at > d.Length - 8) break;
                    double n = U32(d, (int)at, big), m = U32(d, (int)at + 4, big), v = m != 0 ? n / m : 0;
                    if (tag == 0x11a) x = v; else y = v;
                    break;
                case 0x128 when type == 3:
                    int unit = U16(d, p + 8, big);
                    if (unit is 2 or 3) a.Units = (ResolutionUnits)(unit - 1);
                    break;
            }
        }
        if (x > 0 && y > 0) (a.ResolutionX, a.ResolutionY) = (x, y);

        static int U16(ReadOnlySpan<byte> d, int p, bool big)
            => big ? BinaryPrimitives.ReadUInt16BigEndian(d[p..]) : BinaryPrimitives.ReadUInt16LittleEndian(d[p..]);
        static uint U32(ReadOnlySpan<byte> d, int p, bool big)
            => big ? BinaryPrimitives.ReadUInt32BigEndian(d[p..]) : BinaryPrimitives.ReadUInt32LittleEndian(d[p..]);
    }

    /// <summary>A comment or label as text: up to the first NUL, bytes kept one to one when they are not UTF-8.</summary>
    internal static string Text(ReadOnlySpan<byte> d)
    {
        int nul = d.IndexOf((byte)0);
        if (nul >= 0) d = d[..nul];
        return System.Text.Unicode.Utf8.IsValid(d) ? Encoding.UTF8.GetString(d) : Encoding.Latin1.GetString(d);
    }
}
