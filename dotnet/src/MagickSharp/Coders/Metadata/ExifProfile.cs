using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Metadata;

/// <summary>The EXIF profile: its tags as properties (property.c) and its update before writing (profile.c).</summary>
internal static class ExifProfile
{
    private const int MaxDirectoryStack = 16, MaxValue = 4095;
    private const int GpsLatitude = 0x10002, GpsLongitude = 0x10004, GpsTimeStamp = 0x10007;
    private const int ExifOffset = 0x8769, GpsOffset = 0x8825, InteropOffset = 0xa005;

    private static ReadOnlySpan<byte> FormatBytes => [0, 1, 1, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8];

    /// <summary>Numbers in the byte order of the profile.</summary>
    private readonly ref struct Tiff(ReadOnlySpan<byte> data, bool big)
    {
        internal readonly ReadOnlySpan<byte> Data = data;
        private readonly bool _big = big;
        internal ushort U16(int p) => _big ? BinaryPrimitives.ReadUInt16BigEndian(Data[p..]) : BinaryPrimitives.ReadUInt16LittleEndian(Data[p..]);
        internal uint U32(int p) => _big ? BinaryPrimitives.ReadUInt32BigEndian(Data[p..]) : BinaryPrimitives.ReadUInt32LittleEndian(Data[p..]);
        internal int I32(int p) => (int)U32(p);
        internal float Single(int p) => BitConverter.UInt32BitsToSingle(U32(p));
        internal double Double(int p) => _big ? BinaryPrimitives.ReadDoubleBigEndian(Data[p..]) : BinaryPrimitives.ReadDoubleLittleEndian(Data[p..]);
    }

    /// <summary>The TIFF structure after the "Exif" header, or nothing when it is not one.</summary>
    private static bool TryOpen(ReadOnlySpan<byte> d, out bool big)
    {
        big = false;
        if (d.Length < 16) return false;
        if (d.StartsWith("MM"u8)) big = true;
        else if (!d.StartsWith("II"u8)) return false;
        return d[2..4].SequenceEqual(big ? "\0*"u8 : "*\0"u8);
    }

    /// <summary>GetEXIFProperty(): "exif:Name", "exif:#hhhh", or "exif:*" and "exif:!" for all tags.</summary>
    internal static void Load(ImageAttributes a, string property)
    {
        if (!a.Profiles.TryGetValue("exif", out byte[]? profile) || property.Length <= 5) return;
        const int none = -1;
        int tag = none, alias = none;
        bool all = false, numbers = false;
        string key = property;
        switch (property[5])
        {
            case '*': all = true; break;
            case '!': all = numbers = true; break;
            // The original loses the name of the property here, so there is no value to be had.
            case '#' or '@': return;
            default:
                foreach ((int t, string name) in ExifTags.All)
                {
                    if (!property.AsSpan(5).Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (tag == none) tag = t;
                    else
                    {
                        alias = t;
                        break;
                    }
                }
                if (tag == none) return;
                break;
        }
        int header = profile.AsSpan().IndexOf("Exif\0\0"u8);
        if (header < 0) return;
        ReadOnlySpan<byte> data = profile.AsSpan(header + 6);
        if (!TryOpen(data, out bool big)) return;
        Tiff d = new(data, big);
        int directory = d.I32(4);
        if (directory < 0 || directory >= data.Length) return;

        Span<(int Directory, int Entry, int TagOffset)> stack = stackalloc (int, int, int)[MaxDirectoryStack];
        HashSet<int> seen = [];
        int level = 0, entry = 0, tagOffset = 0;
        do
        {
            if (level > 0) (directory, entry, tagOffset) = stack[--level];
            if (directory > data.Length - 2) break;
            int entries = d.U16(directory);
            for (; entry < entries; entry++)
            {
                int q = directory + 12 * entry + 2;
                if (q > data.Length - 12 || !seen.Add(q)) break;
                int id = d.U16(q) + tagOffset, format = d.U16(q + 2), components = d.I32(q + 4);
                if (format == 0 || format >= FormatBytes.Length || components < 0) break;
                long bytes = (long)components * FormatBytes[format];
                int p = q + 8;
                if (bytes > 4)
                {
                    p = d.I32(q + 8);
                    if (p < 0 || p >= data.Length || bytes > data.Length - p) continue;
                }
                if (all || id == tag || id == alias)
                {
                    if (p > data.Length - FormatBytes[format]) break;
                    if (Value(d, id, format, components, (int)bytes, p) is { } value)
                    {
                        string name = key;
                        if (numbers) name = id < 0x10000 ? $"#{id:x4}" : $"@{id & 0xffff:x4}";
                        else
                        {
                            if (all) name = ExifTags.Name(id);
                            if (level == 2) name = name.Replace("exif:", "exif:Thumbnail.", StringComparison.Ordinal);
                        }
                        a.Properties.TryAdd(name, value);
                    }
                }
                if (id is not (ExifOffset or InteropOffset or GpsOffset)) continue;
                int next = d.I32(p);
                if ((uint)next < (uint)data.Length && level < MaxDirectoryStack - 2)
                {
                    int offset = id == GpsOffset ? 0x10000 : 0;
                    stack[level++] = (directory, ++entry, tagOffset);
                    bool duplicate = false;
                    foreach ((int visited, _, _) in stack[..level]) duplicate |= visited == next;
                    if (duplicate) break;
                    stack[level++] = (next, 0, offset);
                    int end = directory + 2 + 12 * entries;
                    if (end + 4 > data.Length) break;
                    next = d.I32(end);
                    if (next != 0 && (uint)next < (uint)data.Length && level < MaxDirectoryStack - 2) stack[level++] = (next, 0, offset);
                }
                break;
            }
        } while (level > 0);
    }

    private static string? Value(Tiff d, int id, int format, int components, int bytes, int p)
    {
        switch (format)
        {
            case 1 or 2 or 7:
            {
                ReadOnlySpan<byte> text = d.Data.Slice(p, bytes);
                int nul = format == 1 ? -1 : text.IndexOf((byte)0);
                if (nul >= 0) text = text[..nul];
                return string.Create(text.Length, text, static (s, t) =>
                {
                    for (int i = 0; i < s.Length; i++) s[i] = t[i] is >= 32 and < 127 ? (char)t[i] : '.';
                });
            }
            case 5 when id is GpsLatitude or GpsLongitude or GpsTimeStamp:
                return d.Data.Length - p < 24 ? null
                    : string.Create(CultureInfo.InvariantCulture, $"{d.U32(p)}/{d.U32(p + 4)},{d.U32(p + 8)}/{d.U32(p + 12)},{d.U32(p + 16)}/{d.U32(p + 20)}");
        }
        StringBuilder b = new();
        for (int i = 0, size = FormatBytes[format]; i < components && b.Length < MaxValue; i++, p += size)
        {
            if (i > 0) b.Append(", ");
            IFormatProvider c = CultureInfo.InvariantCulture;
            _ = format switch
            {
                3 => b.Append(d.U16(p)),
                4 => b.Append(d.U32(p)),
                5 => b.Append(c, $"{d.U32(p)}/{d.U32(p + 4)}"),
                6 => b.Append(c, $"{(sbyte)d.Data[p]}"),
                8 => b.Append(c, $"{(short)d.U16(p)}"),
                9 => b.Append(c, $"{d.I32(p)}"),
                10 => b.Append(c, $"{d.I32(p)}/{d.I32(p + 4)}"),
                11 => b.Append(CFormat.G(d.Single(p), 9)),
                _ => b.Append(CFormat.G(d.Double(p), 17)),
            };
        }
        if (b.Length > MaxValue) b.Length = MaxValue;
        return b.ToString();
    }

    /// <summary>SyncExifProfile(): size, resolution, orientation, chromaticities and gamma of the image, written into the profile.</summary>
    internal static void Update(Image image, Span<byte> data)
    {
        if (data.Length < 16) return;
        if (!data.StartsWith("II"u8) && !data.StartsWith("MM"u8))
        {
            int header = data.IndexOf("Exif\0\0"u8);
            if (header < 0) return;
            data = data[(header + 6)..];
        }
        if (!TryOpen(data, out bool big)) return;
        Tiff d = new(data, big);
        int directory = d.I32(4), first = directory, exif = -1;
        if (directory < 0 || directory >= data.Length) return;
        ImageAttributes a = image.Attributes;
        Span<(int Directory, int Entry)> stack = stackalloc (int, int)[MaxDirectoryStack];
        Span<double> values = stackalloc double[6];
        HashSet<int> seen = [];
        int level = 0, entry = 0;
        do
        {
            if (level > 0) (directory, entry) = stack[--level];
            if (directory > data.Length - 2) break;
            int room = data.Length - directory;
            if (room < 6) continue;
            int entries = d.U16(directory);
            if (entries > (room - 6) / 12) continue;
            for (; entry < entries; entry++)
            {
                int q = directory + 2 + 12 * entry;
                if (q > data.Length - 12 || !seen.Add(q)) break;
                int tag = d.U16(q), format = (short)d.U16(q + 2), components = d.I32(q + 4);
                if (format is < 1 or > 12 || components < 0) break;
                if (components > data.Length / FormatBytes[format]) continue;
                int bytes = components * FormatBytes[format], p = q + 8;
                if (bytes > 4)
                {
                    p = d.I32(q + 8);
                    if (p < 0 || p > data.Length || bytes > data.Length - p) continue;
                }
                bool main = directory == first;
                switch (tag)
                {
                    case 0x100 or 0x101 when main:
                        Dimension(data, big, tag == 0x100 ? image.Width : image.Height, format, components, q, p);
                        break;
                    case 0xa002 or 0xa003 when directory == exif:
                        Dimension(data, big, tag == 0xa002 ? image.Width : image.Height, format, components, q, p);
                        break;
                    case 0x11a or 0x11b when main && format == 5 && components == 1:
                        double resolution = tag == 0x11a ? a.ResolutionX : a.ResolutionY;
                        Put32(data, p, (uint)Math.Max(ToInt64(resolution + 0.5), 0), big);
                        Put32(data, p + 4, 1, big);
                        break;
                    case 0x13e when main && format == 5 && components == 2:
                        Chromaticities(a)[6..].CopyTo(values);
                        if (values[1] > 0) Rationals(data, big, values[..2], p);
                        break;
                    case 0x13f when main && format == 5 && components == 6:
                        Chromaticities(a)[..6].CopyTo(values);
                        if (values[1] > 0 && values[3] > 0 && values[5] > 0) Rationals(data, big, values, p);
                        break;
                    case 0xa500 when directory == exif && format == 5 && components == 1 && a.Gamma >= 1e-12:
                        values[0] = 1 / a.Gamma;
                        Rationals(data, big, values[..1], p);
                        break;
                    case 0x112 or 0x128 when main && components == 1:
                        int value = tag == 0x112 ? (int)a.Orientation : (int)a.Units + 1;
                        if (format == 4) Put32(data, p, (uint)value, big);
                        else if (format == 3) Put16(data, p, (ushort)value, big);
                        break;
                }
                if (tag is not (ExifOffset or InteropOffset) || format != 4 || components != 1) continue;
                int next = d.I32(p);
                if ((uint)next >= (uint)(data.Length - 1) || level >= MaxDirectoryStack - 2) continue;
                if (main && tag == ExifOffset) exif = next;
                stack[level++] = (directory, ++entry);
                stack[level++] = (next, 0);
                int end = directory + 2 + 12 * entries;
                if (end + 4 > data.Length) break;
                next = d.I32(end);
                if (next != 0 && (uint)next < (uint)(data.Length - 1) && level < MaxDirectoryStack - 2) stack[level++] = (next, 0);
                break;
            }
        } while (level > 0);
    }

    private static ReadOnlySpan<double> Chromaticities(ImageAttributes a) => a.Chromaticities ?? ImageAttributes.SrgbChromaticities;

    /// <summary>CastDoubleToSsizeT()</summary>
    internal static long ToInt64(double v) => double.IsNaN(v) ? 0 : v >= long.MaxValue ? long.MaxValue : v <= long.MinValue ? long.MinValue : (long)v;

    private static void Dimension(Span<byte> d, bool big, int size, int format, int components, int entry, int p)
    {
        if (components != 1 || format is not (3 or 4)) return;
        if (format == 3 && size <= ushort.MaxValue) Put16(d, p, (ushort)size, big);
        else
        {
            if (format == 3) Put16(d, entry + 2, 4, big);
            Put32(d, p, (uint)size, big);
        }
    }

    private static void Rationals(Span<byte> d, bool big, ReadOnlySpan<double> values, int p)
    {
        const double denominator = 100000;
        foreach (double v in values) if (!(v >= 0) || v * denominator + 0.5 >= 4294967296.0) return;
        foreach (double v in values)
        {
            Put32(d, p, (uint)Math.Floor(v * denominator + 0.5), big);
            Put32(d, p + 4, (uint)denominator, big);
            p += 8;
        }
    }

    private static void Put16(Span<byte> d, int p, ushort v, bool big)
    {
        if (big) BinaryPrimitives.WriteUInt16BigEndian(d[p..], v);
        else BinaryPrimitives.WriteUInt16LittleEndian(d[p..], v);
    }

    private static void Put32(Span<byte> d, int p, uint v, bool big)
    {
        if (big) BinaryPrimitives.WriteUInt32BigEndian(d[p..], v);
        else BinaryPrimitives.WriteUInt32LittleEndian(d[p..], v);
    }
}
