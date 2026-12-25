using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>"8BIM:first,last:name" properties: Photoshop resources, clipping paths among them as SVG (Get8BIMProperty()).</summary>
internal static class PhotoshopPaths
{
    /// <summary>Bytes of a path record: a selector and three points, or a number of knots.</summary>
    private const int RecordSize = 26;

    /// <summary>
    /// The first resource with a number in the range that has the name; "#2" is the second whatever its name. Null if there
    /// is none. PostScript output, which a second line "PS" asks for, is not available.
    /// </summary>
    public static string? Find(Image image, string property)
    {
        if (!property.StartsWith("8bim:", StringComparison.OrdinalIgnoreCase) || !image.Attributes.Profiles.TryGetValue("8bim", out byte[]? profile)) return null;
        string[] parts = property[5..].Split(':', 2), range = parts[0].Split(',');
        if (range.Length != 2 || !int.TryParse(range[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int first)
            || !int.TryParse(range[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int last)) return null;
        string name = parts.Length > 1 ? parts[1] : "";
        if (name.Contains('\n')) return null;
        int number = name.StartsWith('#') && int.TryParse(name.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? Math.Max(n, 1) : 1;
        ReadOnlySpan<byte> d = profile;
        while (d.IndexOf("8BIM"u8) is >= 0 and int at)
        {
            d = d[(at + 4)..];
            if (d.Length < 2) return null;
            int id = BinaryPrimitives.ReadInt16BigEndian(d);
            d = d[2..];
            if (id < first || id > last) continue;
            if (d.IsEmpty || d[0] >= d.Length) return null;
            ReadOnlySpan<byte> label = d.Slice(1, d[0]);
            // The name and its length byte fill up to an even number.
            d = d[Math.Min((label.Length + 2) & ~1, d.Length)..];
            if (d.Length < 4) return null;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[4..];
            if (size > d.Length) return null;
            ReadOnlySpan<byte> data = d[..(int)size];
            d = d[(int)size..];
            if (name.Length > 0 && (name[0] != '#' ? !name.Equals(Label(label), StringComparison.OrdinalIgnoreCase) : --number > 0)) continue;
            string text = id is <= 1999 or >= 2999 ? Text(data) : ToSvg(data, image.Width, image.Height);
            // As in the original it stays behind as a property of the image.
            return image.Attributes.Properties[property] = text;
        }
        return null;
    }

    private static string Label(ReadOnlySpan<byte> name) => CodePagesEncodingProvider.Instance.GetEncoding(10000)!.GetString(name);

    private static string Text(ReadOnlySpan<byte> data)
        => Encoding.UTF8.GetString(data.IndexOf((byte)0) is >= 0 and int end ? data[..end] : data);

    /// <summary>TraceSVGClippath()</summary>
    private static string ToSvg(ReadOnlySpan<byte> records, int width, int height)
    {
        StringBuilder b = new("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\"");
        b.Append(CultureInfo.InvariantCulture, $" width=\"{width}\" height=\"{height}\">\n<g>\n");
        b.Append("<path fill-rule=\"evenodd\" style=\"fill:#000000;stroke:#000000;stroke-width:0;shape-rendering:crispEdges\" d=\"\n");
        int knots = 0;
        bool inside = false;
        Knot start = default, previous = default;
        for (; records.Length >= RecordSize; records = records[RecordSize..])
        {
            int selector = BinaryPrimitives.ReadInt16BigEndian(records);
            ReadOnlySpan<byte> r = records.Slice(2, RecordSize - 2);
            if (selector is 0 or 3 && knots == 0) knots = Math.Max((int)BinaryPrimitives.ReadInt16BigEndian(r), 0);
            if (selector is not (1 or 2 or 4 or 5) || knots == 0) continue;
            Knot knot = new(Point(r), Point(r[8..]), Point(r[16..]));
            if (inside) Curve(previous, knot);
            else
            {
                b.Append($"M {G(knot.On.X)} {G(knot.On.Y)}\n");
                start = knot;
            }
            previous = knot;
            inside = true;
            if (--knots > 0) continue;
            Curve(previous, start);
            inside = false;
        }
        return b.Append("\"/>\n</g>\n</svg>\n").ToString();

        // Fractions of the picture with 24 bits after the point, y before x.
        (double X, double Y) Point(ReadOnlySpan<byte> r)
            => ((double)BinaryPrimitives.ReadInt32BigEndian(r[4..]) * width / 4096.0 / 4096.0, (double)BinaryPrimitives.ReadInt32BigEndian(r) * height / 4096.0 / 4096.0);

        void Curve(in Knot from, in Knot to)
        {
            if (from.On == from.Out && to.In == to.On) b.Append($"L {G(to.On.X)} {G(to.On.Y)}\n");
            else b.Append($"C {G(from.Out.X)} {G(from.Out.Y)} {G(to.In.X)} {G(to.In.Y)} {G(to.On.X)} {G(to.On.Y)}\n");
        }

        static string G(double v) => CFormat.G(v);
    }

    private readonly record struct Knot((double X, double Y) In, (double X, double Y) On, (double X, double Y) Out);
}
