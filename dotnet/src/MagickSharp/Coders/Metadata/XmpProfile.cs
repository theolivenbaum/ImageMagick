using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Metadata;

/// <summary>The XMP profile: its simple elements as properties (property.c) and its update before writing (profile.c).</summary>
internal static class XmpProfile
{
    /// <summary>GetXMPProperty(): all elements that hold plain text become properties, those of "exif:" as "xmp:".</summary>
    /// <returns>What is wrong with the profile, if anything. What comes before the mistake counts.</returns>
    internal static string? Load(ImageAttributes a)
    {
        if (!a.Profiles.TryGetValue("xmp", out byte[]? profile) || profile.Length < 17) return null;
        XmlTree tree = XmlTree.Parse(Packet(profile));
        if (tree.Root is not { } root) return tree.Problem;
        XmlTree.Node? top = root.Tag.Equals("rdf:RDF", StringComparison.OrdinalIgnoreCase) ? root : root.Child("rdf:RDF");
        if (top is null) return tree.Problem;
        foreach (XmlTree.Node description in top.Children)
        {
            if (description.Tag != "rdf:Description") continue;
            foreach (XmlTree.Node node in Distinct(description))
            {
                string name = node.Tag.Replace("exif:", "xmp:", StringComparison.Ordinal);
                if (name.EndsWith(":*", StringComparison.Ordinal)) continue;
                if (node.Children.Count == 0 && Content(node) is { } own) a.Properties[name] = own;
                foreach (XmlTree.Node child in Distinct(node)) if (Content(child) is { } content) a.Properties[name] = content;
            }
        }
        return tree.Problem;

        // The first child of each name, which is what walking the siblings of the original's tree gives.
        static IEnumerable<XmlTree.Node> Distinct(XmlTree.Node node) => node.Children.DistinctBy(static c => c.Tag);
        static string? Content(XmlTree.Node node) => node.Content is { } t && t.AsSpan().Trim(" \t\n\v\f\r").Length > 0 ? t : null;
    }

    /// <summary>The profile from its first element that is known, if there is one.</summary>
    private static ReadOnlySpan<byte> Packet(ReadOnlySpan<byte> profile)
    {
        for (ReadOnlySpan<byte> rest = profile; rest.IndexOf((byte)'<') is >= 0 and int i; rest = rest[1..])
        {
            rest = rest[i..];
            if (Starts(rest, "<x:xmpmeta"u8) || Starts(rest, "<rdf:RDF"u8)) return rest;
        }
        return profile;

        static bool Starts(ReadOnlySpan<byte> s, ReadOnlySpan<byte> tag) => s.Length >= tag.Length && Ascii.EqualsIgnoreCase(s[..tag.Length], tag);
    }

    /// <summary>ValidateXMPProfile(): with "-define xmp:validate=true" a profile that is not well-formed is dropped with a warning.</summary>
    /// <returns>Whether a profile was looked at and is kept.</returns>
    internal static bool Validate(ImageAttributes a, MagickSettings settings, string file)
    {
        if (!Operators.Compositor.IsTrue(settings.Option("xmp:validate")) || !a.Profiles.TryGetValue("xmp", out byte[]? profile)) return false;
        ReadOnlySpan<byte> text = profile.AsSpan().TrimEnd((byte)0);
        WellFormed check = new();
        if (!text.Contains((byte)0)) MslParser.Parse(text, check, expandAttributes: false);
        if (check.Seen && !check.Wrong) return true;
        a.Profiles.Remove("xmp");
        settings.Session.Warn($"CorruptImageProfile `{file}' (XMP)");
        return false;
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
