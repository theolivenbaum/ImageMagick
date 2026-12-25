using System.Globalization;
using System.Text;
using System.Xml;

namespace MagickSharp.Coders.Metadata;

/// <summary>The XMP profile: its simple elements as properties (property.c) and its update before writing (profile.c).</summary>
internal static class XmpProfile
{
    private sealed class Node(string tag)
    {
        internal readonly string Tag = tag;
        internal readonly StringBuilder Text = new();
        internal readonly List<Node> Children = [];

        /// <summary>The first child of each name, which is what walking the siblings of the original's tree gives.</summary>
        internal IEnumerable<Node> Distinct => Children.DistinctBy(static c => c.Tag);
        internal string? Content => Text.ToString() is { } t && t.AsSpan().Trim(" \t\n\v\f\r").Length > 0 ? t : null;
    }

    /// <summary>GetXMPProperty(): all elements that hold plain text become properties, those of "exif:" as "xmp:".</summary>
    internal static void Load(ImageAttributes a)
    {
        if (!a.Profiles.TryGetValue("xmp", out byte[]? profile) || profile.Length < 17) return;
        string text = ProfileReader.Text(profile);
        int start = text.IndexOf("<x:xmpmeta", StringComparison.OrdinalIgnoreCase), rdf = text.IndexOf("<rdf:RDF", StringComparison.OrdinalIgnoreCase);
        if (start < 0 || rdf >= 0 && rdf < start) start = rdf;
        if (Parse(start < 0 ? text : text[start..]) is not { } root) return;
        Node? top = root.Tag.Equals("rdf:RDF", StringComparison.OrdinalIgnoreCase) ? root : root.Children.Find(static c => c.Tag == "rdf:RDF");
        if (top is null) return;
        foreach (Node description in top.Children)
        {
            if (description.Tag != "rdf:Description") continue;
            foreach (Node node in description.Distinct)
            {
                string name = node.Tag.Replace("exif:", "xmp:", StringComparison.Ordinal);
                if (name.EndsWith(":*", StringComparison.Ordinal)) continue;
                if (node.Children.Count == 0 && node.Content is { } own) a.Properties[name] = own;
                foreach (Node child in node.Distinct) if (child.Content is { } content) a.Properties[name] = content;
            }
        }
    }

    /// <summary>ValidateXMPProfile(): with "-define xmp:validate=true" a profile that is not well-formed is dropped with a warning.</summary>
    internal static void Validate(ImageAttributes a, MagickSettings settings, string file)
    {
        if (!Operators.Compositor.IsTrue(settings.Option("xmp:validate")) || !a.Profiles.TryGetValue("xmp", out byte[]? profile)) return;
        ReadOnlySpan<byte> text = profile.AsSpan().TrimEnd((byte)0);
        WellFormed check = new();
        if (!text.Contains((byte)0)) MslParser.Parse(text, check, expandAttributes: false);
        if (check.Seen && !check.Wrong) return;
        a.Profiles.Remove("xmp");
        settings.Session.Warn($"CorruptImageProfile `{file}' (XMP)");
    }

    /// <summary>Only looks whether the parser finds an error.</summary>
    private sealed class WellFormed : IMslSink
    {
        private int _depth;
        public bool Seen { get; private set; }
        public bool Wrong { get; private set; }
        public bool HasError => Wrong;
        public bool HasMessage => Wrong;
        public void Start(string name, List<(string Name, string Value)> attributes)
        {
            Seen = true;
            if (++_depth > MaxDepth) Wrong = true;
        }
        public void End(string name) => _depth--;
        public void Text(string text) { }
        public void Malformed(string message) => Wrong = true;
    }

    private const int MaxDepth = 256;

    private static Node? Parse(string text)
    {
        Stack<Node> open = [];
        try
        {
            using XmlTextReader r = new(new StringReader(text)) { Namespaces = false, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            while (r.Read())
            {
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        Node node = new(r.Name);
                        if (open.Count >= MaxDepth) return null;
                        if (open.Count > 0) open.Peek().Children.Add(node);
                        else if (r.IsEmptyElement) return node;
                        if (!r.IsEmptyElement) open.Push(node);
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                        if (open.Count > 0) open.Peek().Text.Append(r.Value);
                        break;
                    case XmlNodeType.EndElement:
                        Node done = open.Pop();
                        if (open.Count == 0) return done;
                        break;
                }
            }
        }
        catch (XmlException) { }
        return null;
    }

    /// <summary>SyncXMPProfile(): resolution, its unit and the orientation as they are now.</summary>
    internal static byte[] Update(ImageAttributes a, byte[] profile)
    {
        string? value = null;
        if (Find(profile, "tiff:XResolution"u8, out Range r)) profile = Replace(profile, r, value = Fraction(a.ResolutionX));
        if (Find(profile, "tiff:YResolution"u8, out r))
        {
            if (value is null || Math.Abs(a.ResolutionX - a.ResolutionY) > 1e-12) value = Fraction(a.ResolutionY);
            profile = Replace(profile, r, value);
        }
        if (Find(profile, "tiff:ResolutionUnit"u8, out r)) profile = Replace(profile, r, ((int)a.Units + 1).ToString(CultureInfo.InvariantCulture));
        if (Find(profile, "tiff:Orientation"u8, out r)) profile = Replace(profile, r, ((int)a.Orientation).ToString(CultureInfo.InvariantCulture));
        return profile;
    }

    /// <summary>GetXMPOffsets(): the content of the first element of this name.</summary>
    private static bool Find(ReadOnlySpan<byte> d, ReadOnlySpan<byte> tag, out Range range)
    {
        range = default;
        int nul = d.IndexOf((byte)0);
        if (nul >= 0) d = d[..nul];
        for (int at = 0; d[at..].IndexOf(tag) is >= 0 and int i; at++)
        {
            at += i;
            int start = at + tag.Length + 1;
            if (at == 0 || d[at - 1] != '<') continue;
            if (start > d.Length) return false;
            if (d[start - 1] != '>') continue;
            int length = d[start..].IndexOf((byte)'<');
            if (length < 0) return false;
            range = start..(start + length);
            return true;
        }
        return false;
    }

    private static byte[] Replace(byte[] profile, Range r, string value) => [.. profile[..r.Start], .. Encoding.ASCII.GetBytes(value), .. profile[r.End..]];

    /// <summary>GetXMPNumeratorAndDenominator(): a continued fraction.</summary>
    private static string Fraction(double value)
    {
        const double epsilon = 1e-12;
        ulong n = 1, d = 0;
        if (!(value > epsilon)) (n, d) = (0, 1);
        else if (value >= ulong.MaxValue) (n, d) = (ulong.MaxValue, 1);
        else if (Math.Floor(value) == value) (n, d) = ((ulong)value, 1);
        else
        {
            ulong previousN = 0, previousD = 1;
            double rest = value;
            for (int i = 0; i < 128; i++)
            {
                double term = Math.Floor(rest);
                if (!TryAdd(term, n, previousN, out ulong nextN) || !TryAdd(term, d, previousD, out ulong nextD) || nextD == 0) break;
                (previousN, n, previousD, d) = (n, nextN, d, nextD);
                if (Math.Abs(n / (double)d - value) <= epsilon || rest - term <= 0) break;
                rest = 1 / (rest - term);
            }
            if (d == 0) d = 1;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{n}/{d}");

        static bool TryAdd(double term, ulong previous, ulong before, out ulong result)
        {
            double sum = term * previous + before;
            bool fits = term < ulong.MaxValue && sum is >= 0 and < ulong.MaxValue;
            result = fits ? (ulong)sum : 0;
            return fits;
        }
    }
}
