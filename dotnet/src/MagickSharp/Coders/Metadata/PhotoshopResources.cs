using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Metadata;

/// <summary>The "8bim" profile: Photoshop image resources, their clipping paths and the IPTC records in them.</summary>
internal static class PhotoshopResources
{
    /// <summary>GetIPTCProperty(): "iptc:dataset:record", several values joined with ";".</summary>
    internal static void LoadIptc(ImageAttributes a, string property)
    {
        if (!a.Profiles.TryGetValue("iptc", out byte[]? d) && !a.Profiles.TryGetValue("8bim", out d) || property.Length <= 5) return;
        ReadOnlySpan<char> s = property.AsSpan(5);
        int position = 0;
        if (!Integer(s, ref position, out long dataset) || !Match(s, ref position, ':') || !Integer(s, ref position, out long record)) return;
        StringBuilder text = new();
        for (int i = 0; i < d.Length - 4;)
        {
            if (d[i] != 0x1c)
            {
                i++;
                continue;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i + 3));
            if (d[i + 1] == dataset && d[i + 2] == record)
                text.Append(ProfileReader.Text(d.AsSpan(i + 5, Math.Min(length, d.Length - i - 5)))).Append(';');
            i += length + 5;
        }
        if (text.Length > 0 && text[0] != ';') a.Properties[property] = text.ToString(0, text.Length - 1);
    }

    /// <summary>Get8BIMProperty(): "8BIM:first,last[:name or #n]", which gives clipping paths as SVG, or as PostScript on request.</summary>
    internal static void Load(Image image, string property)
    {
        ImageAttributes a = image.Attributes;
        if (!a.Profiles.TryGetValue("8bim", out byte[]? profile) || property.Length <= 5) return;
        ReadOnlySpan<char> s = property.AsSpan(5);
        int position = 0;
        if (!Integer(s, ref position, out long start) || !Match(s, ref position, ',') || !Integer(s, ref position, out long stop)) return;
        string name = "", format = "SVG";
        if (Match(s, ref position, ':') && position < s.Length)
        {
            string[] lines = s[position..].ToString().Split('\n', 2);
            name = lines[0];
            if (name.Length > 0 && lines.Length > 1 && lines[1].TrimStart().Split('\n')[0] is { Length: > 0 } f) format = f;
        }
        int number = 1, digits = 1;
        if (name.StartsWith('#')) number = (int)Math.Clamp(Integer(name, ref digits, out long n) ? n : 1, 1, int.MaxValue);

        ByteReader r = new(profile);
        while (!r.AtEnd)
        {
            if (r.TryByte() != '8' || r.TryByte() != 'B' || r.TryByte() != 'I' || r.TryByte() != 'M') continue;
            if (r.Remaining < 2) return;
            int id = (short)r.U16BE();
            if (id < start || id > stop) continue;
            int count = r.TryByte();
            if (count < 0 || count > r.Remaining) return;
            ReadOnlySpan<byte> resource = r.Take(count);
            if ((count & 1) == 0) r.TryByte();
            if (r.Remaining < 4) return;
            uint size = r.U32BE();
            if (size > r.Remaining) return;
            ReadOnlySpan<byte> value = r.Take((int)size);
            if (name.Length > 0 && name[0] != '#' && (count == 0 || !name.Equals(ProfileReader.Text(resource), StringComparison.OrdinalIgnoreCase)
                && !name.Equals(MacRoman(resource), StringComparison.OrdinalIgnoreCase))) continue;
            if (name.StartsWith('#') && number != 1)
            {
                number--;
                continue;
            }
            a.Properties[property] = id is <= 1999 or >= 2999 ? ProfileReader.Text(value)
                : format.Equals("svg", StringComparison.OrdinalIgnoreCase) ? Svg(value, image.Width, image.Height) : PostScript(value);
            return;
        }
    }

    private static bool Match(ReadOnlySpan<char> s, ref int position, char c)
    {
        if (position >= s.Length || s[position] != c) return false;
        position++;
        return true;
    }

    private static bool Integer(ReadOnlySpan<char> s, ref int position, out long value)
    {
        while (position < s.Length && char.IsWhiteSpace(s[position])) position++;
        int start = position;
        if (position < s.Length && s[position] is '+' or '-') position++;
        while (position < s.Length && char.IsAsciiDigit(s[position])) position++;
        return long.TryParse(s[start..position], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static string MacRoman(ReadOnlySpan<byte> d)
    {
        const string upper = "ÄÅÇÉÑÖÜáàâäãåçéèêëíìîïñóòôöõúùûü†°¢£§•¶ß®©™´¨≠ÆØ∞±≤≥¥µ∂∑∏π∫ªºΩæø¿¡¬√ƒ≈∆«»…\u00a0ÀÃÕŒœ–—“”‘’÷◊ÿŸ⁄€‹›ﬁﬂ‡·‚„‰ÂÊÁËÈÍÎÏÌÓÔ\uf8ffÒÚÛÙıˆ˜¯˘˙˚¸˝˛ˇ";
        return string.Create(d.Length, d, static (s, d) =>
        {
            for (int i = 0; i < s.Length; i++) s[i] = d[i] < 128 ? (char)d[i] : upper[d[i] - 128];
        });
    }

    private const int PathRecord = 26;

    private readonly record struct Knot(double X0, double Y0, double X1, double Y1, double X2, double Y2)
    {
        internal bool StraightBefore => X0 == X1 && Y0 == Y1;
        internal bool StraightAfter => X1 == X2 && Y1 == Y2;
    }

    /// <summary>TraceSVGClippath()</summary>
    private static string Svg(ReadOnlySpan<byte> d, int width, int height)
    {
        StringBuilder b = new();
        b.Append(CultureInfo.InvariantCulture, $"<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\">\n");
        b.Append("<g>\n<path fill-rule=\"evenodd\" style=\"fill:#000000;stroke:#000000;stroke-width:0;shape-rendering:crispEdges\" d=\"\n");
        Trace(d, (x, y) => (x * (double)width / 4096 / 4096, y * (double)height / 4096 / 4096),
            k => b.Append($"M {G(k.X1)} {G(k.Y1)}\n"), (last, k, _) =>
            {
                if (last.StraightAfter && k.StraightBefore) b.Append($"L {G(k.X1)} {G(k.Y1)}\n");
                else b.Append($"C {G(last.X2)} {G(last.Y2)} {G(k.X0)} {G(k.Y0)} {G(k.X1)} {G(k.Y1)}\n");
            });
        return b.Append("\"/>\n</g>\n</svg>\n").ToString();
    }

    /// <summary>TracePSClippath()</summary>
    private static string PostScript(ReadOnlySpan<byte> d)
    {
        StringBuilder b = new("/ClipImage\n{\n  /c {curveto} bind def\n  /l {lineto} bind def\n  /m {moveto} bind def\n"
            + "  /v {currentpoint 6 2 roll curveto} bind def\n  /y {2 copy curveto} bind def\n  /z {closepath} bind def\n  newpath\n");
        Trace(d, static (x, y) => (x / 4096.0 / 4096.0, 1 - y / 4096.0 / 4096.0),
            k => b.Append($"  {G(k.X1)} {G(k.Y1)} m\n"), (last, k, closes) =>
            {
                b.Append((last.StraightAfter, k.StraightBefore) switch
                {
                    (true, true) => $"  {G(k.X1)} {G(k.Y1)} l",
                    (true, false) => $"  {G(k.X0)} {G(k.Y0)} {G(k.X1)} {G(k.Y1)} v",
                    (false, true) => $"  {G(last.X2)} {G(last.Y2)} {G(k.X1)} {G(k.Y1)} y",
                    _ => $"  {G(last.X2)} {G(last.Y2)} {G(k.X0)} {G(k.Y0)} {G(k.X1)} {G(k.Y1)} c",
                }).Append(closes ? " z\n" : "\n");
            });
        return b.Append("  eoclip\n} bind def").ToString();
    }

    private static string G(double v) => CFormat.G(v);

    private static void Trace(ReadOnlySpan<byte> d, Func<int, int, (double X, double Y)> map, Action<Knot> begin, Action<Knot, Knot, bool> segment)
    {
        int knots = 0;
        bool inside = false;
        Knot first = default, last = default;
        for (; d.Length >= PathRecord; d = d[PathRecord..])
        {
            int selector = BinaryPrimitives.ReadInt16BigEndian(d);
            if (selector is 0 or 3)
            {
                if (knots == 0) knots = Math.Max(BinaryPrimitives.ReadInt16BigEndian(d[2..]), (short)0);
                continue;
            }
            if (selector is not (1 or 2 or 4 or 5) || knots == 0) continue;
            (double x0, double y0) = Point(d, 2);
            (double x1, double y1) = Point(d, 10);
            (double x2, double y2) = Point(d, 18);
            Knot k = new(x0, y0, x1, y1, x2, y2);
            if (inside) segment(last, k, false);
            else
            {
                begin(k);
                first = k;
            }
            last = k;
            inside = true;
            if (--knots > 0) continue;
            segment(last, first, true);
            inside = false;
        }

        (double X, double Y) Point(ReadOnlySpan<byte> d, int p) => map(BinaryPrimitives.ReadInt32BigEndian(d[(p + 4)..]), BinaryPrimitives.ReadInt32BigEndian(d[p..]));
    }

    /// <summary>Update8BIMClipPath(): moves the clipping paths with the image after its size has changed.</summary>
    internal static void MoveClipPaths(Image image, int oldWidth, int oldHeight, Rect area)
    {
        if (area.Width <= 0 || area.Height <= 0 || !image.Attributes.Profiles.TryGetValue("8bim", out byte[]? profile)) return;
        profile = [.. profile];
        Visit(profile, (id, data) =>
        {
            if (id is <= 1999 or >= 2999) return;
            int knots = 0;
            for (; data.Length >= PathRecord; data = data[PathRecord..])
            {
                int selector = BinaryPrimitives.ReadInt16BigEndian(data);
                if (selector is 0 or 3)
                {
                    if (knots == 0) knots = Math.Max(BinaryPrimitives.ReadInt16BigEndian(data[2..]), (short)0);
                    continue;
                }
                if (selector is not (1 or 2 or 4 or 5) || knots == 0) continue;
                for (int p = 2; p < PathRecord; p += 8)
                {
                    Move(data[p..], oldHeight, area.Y, area.Height);
                    Move(data[(p + 4)..], oldWidth, area.X, area.Width);
                }
                knots--;
            }
        });
        image.Attributes.Profiles["8bim"] = profile;

        static void Move(Span<byte> d, int oldSize, int offset, int size)
        {
            double v = BinaryPrimitives.ReadInt32BigEndian(d) * (double)oldSize / 4096.0 / 4096.0 - offset;
            BinaryPrimitives.WriteInt32BigEndian(d, (int)Math.Clamp(v * 4096 * 4096 / size, int.MinValue, int.MaxValue));
        }
    }

    internal delegate void ResourceVisitor(int id, Span<byte> data);

    /// <summary>The loop that Sync8BimProfile() and Update8BIMClipPath() share.</summary>
    internal static void Visit(Span<byte> d, ResourceVisitor visitor)
    {
        while (true)
        {
            int at = d.IndexOf("8BIM"u8);
            if (at < 0 || d.Length - at - 4 < 7) return;
            d = d[(at + 4)..];
            int id = BinaryPrimitives.ReadUInt16BigEndian(d), name = d[2];
            d = d[3..];
            if (name >= d.Length) return;
            d = d[name..];
            if ((name & 1) == 0 && d.Length > 0) d = d[1..];
            if (d.Length < 4) return;
            int size = BinaryPrimitives.ReadInt32BigEndian(d);
            d = d[4..];
            if (size < 0 || size > d.Length) return;
            visitor(id, d[..size]);
            d = d[size..];
        }
    }

    /// <summary>Sync8BimProfile(): resolution and EXIF data as they are now.</summary>
    internal static void Update(Image image, Span<byte> profile) => Visit(profile, (id, d) =>
    {
        ImageAttributes a = image.Attributes;
        if (id == 0x3ed && d.Length == 16)
        {
            double unit = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2.54 : 1;
            BinaryPrimitives.WriteUInt32BigEndian(d, (uint)ExifProfile.ToInt64(a.ResolutionX * unit * 65536));
            BinaryPrimitives.WriteUInt16BigEndian(d[4..], (ushort)a.Units);
            BinaryPrimitives.WriteUInt32BigEndian(d[8..], (uint)ExifProfile.ToInt64(a.ResolutionY * unit * 65536));
            BinaryPrimitives.WriteUInt16BigEndian(d[12..], (ushort)a.Units);
        }
        else if (id == 0x422) ExifProfile.Update(image, d);
    });

    /// <summary>WriteTo8BimProfile(): replaces the copy of another profile that the resources hold, or removes it.</summary>
    internal static void Replace(ImageAttributes a, string name, byte[]? profile)
    {
        int wanted = name switch { "icc" => 0x40f, "iptc" => 0x404, "xmp" => 0x424, _ => 0 };
        if (wanted == 0 || !a.Profiles.TryGetValue("8bim", out byte[]? block)) return;
        for (int p = 0; block.Length - p >= 12;)
        {
            int start = p;
            if (!block.AsSpan(p).StartsWith("8BIM"u8)) return;
            int id = BinaryPrimitives.ReadUInt16BigEndian(block.AsSpan(p + 4)), length = block[p + 6];
            p += 7;
            if (length >= block.Length - p) return;
            p += length + ((length + 1) & 1);
            if (block.Length - p < 4) return;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(p));
            p += 4;
            if (size > block.Length) return;
            int count = (int)size + ((int)size & 1);
            if (count > block.Length - p) return;
            if (id == wanted)
            {
                if (profile is null) block = [.. block[..start], .. block[(p + count)..]];
                else
                {
                    byte[] padding = new byte[profile.Length & 1];
                    block = [.. block[..p], .. profile, .. padding, .. block[(p + count)..]];
                    BinaryPrimitives.WriteInt32BigEndian(block.AsSpan(p - 4), profile.Length);
                }
                a.Profiles["8bim"] = block;
                return;
            }
            p += count;
        }
    }
}
