using System.Buffers.Binary;
using System.Text;

namespace MagickSharp.Coders.Metadata;

/// <summary>Attaches embedded profiles to an image and takes over what they say about it (MagickCore/profile.c).</summary>
internal static class ProfileReader
{
    internal static void Set(ImageAttributes a, string name, byte[] data) => Set(a, name, data, false);

    /// <summary>DeleteImageProfile(): from Photoshop's resources, too.</summary>
    internal static void Remove(ImageAttributes a, string name)
    {
        PhotoshopResources.Replace(a, name, null);
        a.Profiles.Remove(name);
    }

    private static void Set(ImageAttributes a, string name, byte[] data, bool nested)
    {
        // PatchCorruptProfile(): a bare TIFF header gets the prefix that EXIF has in JPEG files.
        if (data.Length == 0) return;
        if ((name is "exif" or "app1") && data.Length > 2 && (data[0] | 32) == (data[1] | 32) && (data[0] | 32) is ('m' or 'i'))
            data = [.. "Exif\0\0"u8, .. data];
        if (name == "app1" && data.Length > 4 && Ascii.EqualsIgnoreCase(data.AsSpan(0, 4), "Exif"u8)) name = "exif";
        if (name == "xmp")
        {
            int end = data.AsSpan().IndexOf("<?xpacket end=\"w\"?>"u8);
            if (end >= 0) data = data[..(end + 19)];
        }
        a.Profiles[name] = data;
        if (name == "8bim") ReadResources(a, data);
        else if (!nested) PhotoshopResources.Replace(a, name, data);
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
                    case 0x0404: Set(a, "iptc", value.ToArray(), true); break;
                    case 0x040f: Set(a, "icc", value.ToArray(), true); break;
                    case 0x0422: Set(a, "exif", value.ToArray(), true); break;
                    case 0x0424: Set(a, "xmp", value.ToArray(), true); break;
                }
            }
            d = d[Math.Min((int)size + ((int)size & 1), d.Length)..];
        }
    }

    /// <summary>A comment or label as text: up to the first NUL, bytes kept one to one when they are not UTF-8.</summary>
    internal static string Text(ReadOnlySpan<byte> d)
    {
        int nul = d.IndexOf((byte)0);
        if (nul >= 0) d = d[..nul];
        if (System.Text.Unicode.Utf8.IsValid(d)) return Encoding.UTF8.GetString(d);
        string text = Encoding.Latin1.GetString(d);
        Originals.AddOrUpdate(text, d.ToArray());
        return text;
    }

    /// <summary>The bytes of texts that were not UTF-8, so that they are written as they were read.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, byte[]> Originals = [];

    /// <summary>The bytes of a text for a file: those that <see cref="Text"/> read, else UTF-8.</summary>
    internal static byte[] Bytes(string text) => Originals.TryGetValue(text, out byte[]? bytes) ? bytes : Encoding.UTF8.GetBytes(text);
}
