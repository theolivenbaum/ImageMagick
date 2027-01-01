using System.Globalization;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// InterpretImageProperties() and InterpretImageFilename(): text with percent escapes, as used by -format, -annotate, -set,
/// -label and output names.
/// </summary>
public static class PropertyText
{
    internal const string Version = "MagickSharp Q16-HDRI, port of ImageMagick 7";

    /// <summary>
    /// Replaces backslash escapes, &amp;lt; &amp;gt; &amp;amp;, %-letters and %[name] by their values. "@file" gives the
    /// file's text as it is. Unknown names become nothing, as in the original, which also warns.
    /// </summary>
    /// <param name="list">The sequence the image belongs to, for %n, %p and %[scenes]; the image alone by default.</param>
    public static string Interpret(string text, Image? image, MagickSettings? settings = null, IReadOnlyList<Image>? list = null)
    {
        ReadOnlySpan<char> t = text.AsSpan().TrimStart(" \t\n\v\f\r");
        if (t.IsEmpty) return "";
        if (t[0] == '@' && File.Exists(t[1..].ToString())) return File.ReadAllText(t[1..].ToString());
        if (t.IndexOfAny('\\', '&', '%') < 0) return t.ToString();
        settings ??= new();
        list ??= image is null ? [] : [image];
        Image? standIn = null;
        StringBuilder r = new(t.Length);
        try
        {
            for (int p = 0; p < t.Length; p++)
            {
                ReadOnlySpan<char> rest = t[p..];
                char next = rest.Length > 1 ? rest[1] : '\0';
                if (rest[0] == '\\')
                {
                    if (next == '\0') continue;
                    p++;
                    if (next is not ('\n' or '\r')) r.Append(next == 'r' ? '\r' : next == 'n' ? '\n' : next);
                }
                else if (rest[0] == '&')
                {
                    (char c, int length) = rest.StartsWith("&lt;", StringComparison.OrdinalIgnoreCase) ? ('<', 4)
                        : rest.StartsWith("&gt;", StringComparison.OrdinalIgnoreCase) ? ('>', 4)
                        : rest.StartsWith("&amp;", StringComparison.OrdinalIgnoreCase) ? ('&', 5) : ('&', 1);
                    r.Append(c);
                    p += length - 1;
                }
                else if (rest[0] != '%') r.Append(rest[0]);
                else if (next is '\0' or '\'' or '"') r.Append('%');
                else if (next == '%')
                {
                    r.Append('%');
                    p++;
                }
                else if (next == '[')
                {
                    string? name = Bracketed(rest[2..], out int length)
                        ?? throw new MagickException($"unbalanced braces \"%[{(rest.Length < 66 ? rest[2..] : $"{rest[2..63]}...")}\"");
                    p += length + 2;
                    // The original calls whatever has no value unknown.
                    string? value = name.Length == 0 ? null : Lookup(name, image ?? (standIn ??= Blank()), image, settings, list);
                    if (value is null) settings.Session.Warn($"unknown image property \"%[{(name.Length < 64 ? name : name[..61] + "...")}]\"");
                    r.Append(value);
                }
                // "50%w" is a percentage, not an escape.
                else if (p > 0 && char.IsAsciiDigit(t[p - 1])) r.Append('%');
                else
                {
                    string? value = Letter(next, image, settings, list);
                    if (value is null) settings.Session.Warn($"unknown image property \"%{next}\"");
                    r.Append(value);
                    p++;
                }
            }
        }
        finally { standIn?.Dispose(); }
        return r.ToString();
    }

    private static Image Blank()
    {
        Image image = new(1, 1);
        image.MutableRow(0).Fill(Quantum.Range);
        return image;
    }

    /// <summary>The text up to the matching bracket. <paramref name="length"/> is its length in the source.</summary>
    private static string? Bracketed(ReadOnlySpan<char> s, out int length)
    {
        int depth = 1;
        for (length = 0; length < s.Length; length++)
        {
            if (s[length] == '\\' && length + 1 < s.Length) length++;
            else if (s[length] == '[') depth++;
            else if (s[length] == ']' && --depth == 0) return s[..length].ToString();
        }
        return null;
    }

    private static string? Lookup(string name, Image image, Image? actual, MagickSettings settings, IReadOnlyList<Image> list)
    {
        ImageAttributes a = image.Attributes;
        foreach (string prefix in (ReadOnlySpan<string>)["fx:", "hex:", "pixel:"])
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            // An expression that fails leaves nothing, and the text goes on.
            try { return Expression(prefix, name[prefix.Length..], image, settings, list); }
            catch (MagickException e)
            {
                settings.Session.Error(e.Message);
                return "";
            }
        }
        if (Values("option:", settings.Options, out string? v) || Values("artifact:", a.Artifacts, out v) || Values("property:", a.Properties, out v))
            return v;
        if (ImageProperties.Get(image, name, settings.Session) is { } property) return property;
        if (IsGlob(name)) return Matching(a.Properties, name);
        return Known(name, image, actual, settings, list) ?? a.Artifacts.GetValueOrDefault(name) ?? settings.Option(name);

        bool Values(string prefix, Dictionary<string, string> source, out string? value)
        {
            value = null;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string key = name[prefix.Length..];
            value = IsGlob(key) ? Matching(source, key) : source.GetValueOrDefault(key);
            return true;
        }

        static bool IsGlob(string s) => s.AsSpan().ContainsAny("*?{}[]");

        static string Matching(Dictionary<string, string> source, string pattern)
            => string.Concat(source.Where(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, p.Key))
                .OrderBy(p => p.Key, LowerCase.Instance).Select(p => $"{p.Key}={p.Value}\n"));
    }

    /// <summary>%[fx:...] gives a number, %[pixel:...] a colour and %[hex:...] its hexadecimal digits.</summary>
    private static string Expression(string prefix, string text, Image image, MagickSettings settings, IReadOnlyList<Image> list)
    {
        int index = IndexIn(list, image);
        FxExpression fx = new(index < 0 ? [image] : list, Math.Max(index, 0), text, settings, (i, escape) => Interpret(escape, i, settings, list));
        if (fx.IsEmpty) return "";
        if (prefix == "fx:") return CFormat.G(fx.Evaluate(FxExpression.CompositeChannel), settings.Precision);
        double Value(int channel) => Quantum.Range * fx.Evaluate(channel);
        double red = Value(0), green = Value(1), blue = Value(2), black = image.Colorspace == Colorspace.CMYK ? Value(3) : 0;
        PixelColor color = new(red, green, blue, Value(4), black, image.Colorspace, image.HasAlpha);
        int depth = image.Attributes.Depth;
        if (prefix == "hex:") return ColorText.Hex(color, depth)[1..];
        return image.Attributes.Artifacts.GetValueOrDefault("pixel:compliance")?.ToLowerInvariant() switch
        {
            null => ColorText.Tuple(color, depth, settings.Precision),
            "x11" or "css" => ColorText.Name(color, depth, settings.Precision, ColorNames.X11),
            "xpm" => ColorText.Name(color, depth, settings.Precision, ColorNames.Xpm),
            _ => ColorText.Name(color, depth, settings.Precision),
        };
    }

    private static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string G17(double v) => CFormat.G(v, 17);
    private static string Rectangle(Rect r) => $"{r.Width}x{r.Height}{CFormat.Signed(r.X)}{CFormat.Signed(r.Y)}";

    /// <summary>GetMagickPropertyLetter()</summary>
    private static string? Letter(char letter, Image? image, MagickSettings settings, IReadOnlyList<Image> list)
    {
        switch (letter)
        {
            case 'n': return Text(list.Count);
            case 'o': return settings.OutputName;
            case 'u': return "";
            case 'S': return "2147483647";
        }
        if (image is null)
        {
            if ("bcdefghiklmpqrstwxyzABCDGHMNOPQTUWXY@#".Contains(letter)) settings.Session.Warn($"no image to apply a property \"%{letter}\"");
            return null;
        }
        ImageAttributes a = image.Attributes;
        PathParts Source() => new(a.SourceName);
        switch (letter)
        {
            case 'b': return CFormat.Size(a.OpenSize != 0 ? a.OpenSize : a.FileSize, binary: false, settings.Precision);
            case 'c': return ImageProperties.Get(image, "comment") ?? "";
            case 'd': return Source().Folder;
            case 'e': return Source().Extension;
            case 'f': return Source().Name;
            case 'g': return Rectangle(a.Page);
            case 'h': return Text(image.Height);
            case 'i': return a.FileName;
            case 'k': return Text(CountColors(image));
            case 'l': return ImageProperties.Get(image, "label") ?? "";
            case 'm': return a.FormatName;
            case 'p': return Text(Math.Max(IndexIn(list, image), 0));
            case 'q': return "16";
            case 'r': return $"{a.StorageClass}Class {ColorspaceTransform.Name(image.Colorspace)} {(image.HasAlpha ? "Alpha" : "")}";
            case 's': return Text(a.Scene);
            case 't': return Source().BaseName;
            case 'w': return Text(image.Width);
            case 'x': return G17(Resolution(a.ResolutionX));
            case 'y': return G17(Resolution(a.ResolutionY));
            case 'z': return Text(a.Depth);
            case 'A': return image.HasAlpha ? a.AlphaTrait.ToString() : "Undefined";
            case 'B': return (a.OpenSize != 0 ? a.OpenSize : a.FileSize).ToString(CultureInfo.InvariantCulture);
            case 'C': return CompressionName(a.Compression);
            case 'D': return a.DisposeName;
            case 'G': return $"{a.SourceWidth}x{a.SourceHeight}";
            case 'H': return Text(a.Page.Height);
            case 'M': return a.SourceName;
            case 'N': return IndexIn(list, image) == list.Count - 1 ? Text(list.Count) + "\n" : "";
            case 'O': return CFormat.Signed(a.Page.X) + CFormat.Signed(a.Page.Y);
            case 'P': return $"{a.Page.Width}x{a.Page.Height}";
            case 'Q': return Text(a.Quality == 0 ? 92 : a.Quality);
            case 'T': return Text(a.Delay);
            case 'U': return a.Units.ToString();
            case 'W': return Text(a.Page.Width);
            case 'X': return CFormat.Signed(a.Page.X);
            case 'Y': return CFormat.Signed(a.Page.Y);
            case '@': return Rectangle(BoundingBox.Find(image));
            case '#': return ImageProperties.Signature(image);
            default: return null;
        }

        double Resolution(double r) => Math.Abs(r) > Quantum.Epsilon ? r : a.Units == ResolutionUnits.PixelsPerCentimeter ? 72.0 / 2.54 : 72.0;
    }

    private static int IndexIn(IReadOnlyList<Image> list, Image image)
    {
        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], image)) return i;
        return -1;
    }

    internal static int CountColors(Image image)
    {
        using ColorSet colors = new(image);
        return colors.Count;
    }

    /// <summary>GetMagickProperty(): computed values by name; null for a name it does not know.</summary>
    private static string? Known(string name, Image image, Image? actual, MagickSettings settings, IReadOnlyList<Image> list)
    {
        if (name.Length == 1) return Letter(name[0], actual, settings, list);
        ImageAttributes a = image.Attributes;
        string Precise(double v) => CFormat.G(v, settings.Precision);
        ChannelStatistics Overall() => PixelStatistics.Measure(image).Composite;
        string key = name.ToLowerInvariant();
        if (key.StartsWith("papersize:", StringComparison.Ordinal))
        {
            Rect page = default;
            PageGeometry.Apply(name[10..], ref page);
            return $"{page.Width}x{page.Height}";
        }
        if (key.StartsWith("minimum-bounding-box", StringComparison.Ordinal))
            return ImageOutline.MinimumBoundingBox(image, settings.Precision) is { } corners ? a.Properties["minimum-bounding-box"] = ImageOutline.Describe(corners) : null;
        switch (key)
        {
            case "basename": return new PathParts(a.SourceName).BaseName;
            case "bit-depth": return Text(ImageTypes.IdentifyDepth(image));
            case "bounding-box":
                Rect box = BoundingBox.Find(image);
                return $"{CFormat.G(box.X)},{CFormat.G(box.Y)} {CFormat.G((double)box.X + box.Width)},{CFormat.G((double)box.Y + box.Height)}";
            case "channels":
                // An image with a colormap also has a channel of indices.
                int channels = image.ChannelsWithMasks;
                return $"{ColorspaceTransform.Name(image.Colorspace)}{(image.HasAlpha ? "a" : " ")} {channels}.{image.MetaChannels}".ToLowerInvariant();
            case "colors": return Text(CountColors(image));
            case "colorspace": return ColorspaceTransform.Name(image.Colorspace);
            case "compose": return ComposeName(a.Compose);
            case "compression": return CompressionName(a.Compression);
            // As in the original these stay behind as properties of the image.
            case "convex-hull": return a.Properties["convex-hull"] = ImageOutline.Describe(ImageOutline.ConvexHull(image));
            case "convex-hull:extreme-points":
                return ImageOutline.ExtremePoints(image) is { } extremes ? a.Properties[key] = extremes : null;
            case "profile:icc" or "profile:icm":
                return a.Profiles.TryGetValue(key[8..], out byte[]? profile) ? Coders.Metadata.IccDescription.Of(profile) ?? "" : null;
            case "copyright": return "Port of ImageMagick, copyright ImageMagick Studio LLC";
            case "depth": return Text(a.Depth);
            case "directory": return new PathParts(a.SourceName).Folder;
            case "entropy": return Precise(Overall().Entropy);
            case "extension": return new PathParts(a.SourceName).Extension;
            case "gamma": return Precise(a.Gamma);
            case "height": return Text(a.SourceHeight != 0 ? a.SourceHeight : 256);
            case "input": return a.FileName;
            case "interlace": return a.Interlace.ToString();
            case "kurtosis": return Precise(Overall().Kurtosis);
            case "magick": return a.FormatName;
            case "max" or "maxima": return Precise(Overall().Maxima);
            case "mean": return Precise(Overall().Mean);
            case "median": return Precise(Overall().Median);
            case "mime:type": return Coders.FormatInfo.Find(a.FormatName)?.MimeType;
            case "min" or "minima": return Precise(Overall().Minima);
            case "opaque": return Coders.CoderSupport.IsOpaque(image) ? "True" : "False";
            case "orientation": return a.Orientation.ToString();
            case "output": return settings.OutputName;
            case "page": return $"{a.Page.Width}x{a.Page.Height}";
            case "printsize.x": return Precise(Quantum.SafeReciprocal(a.ResolutionX) * image.Width);
            case "printsize.y": return Precise(Quantum.SafeReciprocal(a.ResolutionY) * image.Height);
            case "profiles": return a.Profiles.Count == 0 ? null : string.Join(',', a.Profiles.Keys.Order(LowerCase.Instance));
            case "quality": return Text(a.Quality);
            case "resolution.x": return CFormat.G(a.ResolutionX);
            case "resolution.y": return CFormat.G(a.ResolutionY);
            case "scene": return Text(a.Scene);
            case "scenes": return Text(list.Count);
            case "size": return CFormat.Size(a.OpenSize, binary: false, settings.Precision);
            case "skewness": return Precise(Overall().Skewness);
            case "standard-deviation": return Precise(Overall().StandardDeviation);
            case "type": return ImageTypes.Name(ImageTypes.Identify(image));
            case "unique": return "";
            case "units": return a.Units.ToString();
            case "version": return Version;
            case "width": return Text(a.SourceWidth != 0 ? a.SourceWidth : 256);
            default: return null;
        }
    }

    /// <summary>The names of option.c for -compress, in its spelling.</summary>
    private static readonly string[] Compressions =
        ["Undefined", "B44A", "B44", "BZip", "DWAA", "DWAB", "DXT1", "DXT3", "DXT5", "BC7", "Fax", "Group4", "JBIG1", "JBIG2", "JPEG2000",
            "JPEG", "LERC", "LosslessJPEG", "LZMA", "LZW", "None", "Piz", "Pxr24", "RLE", "WebP", "ZipS", "Zip", "Zstd"];

    internal static string CompressionName(string? name)
    {
        if (name is null) return "Undefined";
        return TryCompression(name, out string method) ? method : name;
    }

    /// <summary>Whether a name is one of -compress, and how option.c spells it. Hyphens and underscores do not count.</summary>
    internal static bool TryCompression(string name, out string method)
    {
        string plain = name.Replace("-", "").Replace("_", "");
        if (plain.Equals("Lossless", StringComparison.OrdinalIgnoreCase)) plain = "LosslessJPEG";
        if (plain.Equals("RunlengthEncoded", StringComparison.OrdinalIgnoreCase)) plain = "RLE";
        string? found = Array.Find(Compressions, c => c.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? Array.Find(Compressions, c => c.Equals(plain, StringComparison.OrdinalIgnoreCase));
        method = found ?? name;
        return found is not null;
    }

    /// <summary>The name of a compose operator in the spelling of option.c, which prefers the first of several names.</summary>
    internal static string ComposeName(string? name) => name?.Replace("-", "").Replace("_", "").ToLowerInvariant() switch
    {
        null => "Over",
        "copyopacity" => "CopyAlpha",
        "minus" => "MinusDst",
        "subtract" => "ModulusSubtract",
        "add" or "modulusadd" => "Add",
        "divide" => "Divide",
        "threshold" => "Threshold",
        "undefined" => "Undefined",
        string plain => Listings.Spelling("Compose", plain) ?? name,
    };

    /// <summary>
    /// InterpretImageFilename(): %d, %03d, %o and %x become the scene number, %[name] a property, artifact or option. What
    /// it does not know stays.
    /// </summary>
    public static string FileName(string pattern, int scene, Image? image = null, MagickSettings? settings = null)
    {
        if (!pattern.Contains('%')) return pattern;
        StringBuilder r = new(pattern.Length + 8);
        for (int p = 0; p < pattern.Length; p++)
        {
            if (pattern[p] != '%') { r.Append(pattern[p]); continue; }
            int q = p + 1;
            if (q < pattern.Length && pattern[q] == '%') { r.Append('%'); p = q; continue; }
            while (q < pattern.Length && char.IsAsciiDigit(pattern[q])) q++;
            if (q < pattern.Length && pattern[q] is 'd' or 'o' or 'x')
            {
                string digits = pattern[(p + 1)..q];
                // More digits than any name could hold are left alone.
                if (digits.Length <= 4)
                {
                    string number = pattern[q] switch { 'd' => Text(scene), 'o' => Convert.ToString(scene, 8), _ => scene.ToString("x", CultureInfo.InvariantCulture) };
                    _ = int.TryParse(digits, out int width);
                    width = Math.Min(width, 4096);
                    if (!digits.StartsWith('0')) r.Append(number.PadLeft(width));
                    else if (number[0] == '-') r.Append('-').Append(number[1..].PadLeft(width - 1, '0'));
                    else r.Append(number.PadLeft(width, '0'));
                    p = q;
                    continue;
                }
            }
            else if (q < pattern.Length && pattern[q] == '[' && pattern.IndexOf(']', q) is > 0 and int end)
            {
                string name = pattern[(q + 1)..end];
                string? value = image is null ? null : ImageProperties.Get(image, name) ?? image.Attributes.Artifacts.GetValueOrDefault(name);
                value ??= settings?.Option(name);
                // The original drops the "%" of a name it cannot find.
                r.Append(value ?? pattern[q..(end + 1)]);
                p = end;
                continue;
            }
            // Also drops the "%" of a name without its closing bracket.
            if (q >= pattern.Length || pattern[q] != '[') r.Append('%');
        }
        return r.ToString();
    }

    /// <summary>IdentifyImage() without -verbose: the line that `identify` prints, without its timings.</summary>
    internal static string Identify(Image image, bool alone, int precision)
    {
        ImageAttributes a = image.Attributes;
        StringBuilder b = new();
        if (a.SourceName.Length > 0 && !a.SourceName.Equals(a.FileName, StringComparison.OrdinalIgnoreCase)) b.Append(a.SourceName).Append("=>");
        b.Append(a.FileName);
        if (!alone || a.Scene != 0) b.Append(CultureInfo.InvariantCulture, $"[{a.Scene}]");
        b.Append(' ').Append(a.FormatName).Append(' ');
        if ((a.SourceWidth != 0 || a.SourceHeight != 0) && (a.SourceWidth != image.Width || a.SourceHeight != image.Height))
            b.Append(CultureInfo.InvariantCulture, $"{a.SourceWidth}x{a.SourceHeight}=>");
        b.Append(CultureInfo.InvariantCulture, $"{image.Width}x{image.Height} ");
        if (a.Page != default) b.Append(Rectangle(a.Page)).Append(' ');
        b.Append(CultureInfo.InvariantCulture, $"{a.Depth}-bit ");
        if (a.Type != ImageType.Undefined) b.Append(ImageTypes.Name(a.Type)).Append(' ');
        b.Append(ColorspaceTransform.Name(image.Colorspace)).Append(' ');
        int entries = a.Colormap?.Length ?? 0;
        if (a.StorageClass == StorageClass.Pseudo) b.Append(CultureInfo.InvariantCulture, $"{(a.TotalColors > entries ? $"{a.TotalColors}=>" : "")}{entries}c ");
        else if (a.TotalColors != 0) b.Append(CFormat.Size(a.TotalColors, binary: false, precision)).Append(' ');
        if (a.QuantizeError.Mean != 0)
            b.Append(CultureInfo.InvariantCulture, $"{G17(a.QuantizeError.Mean + 0.5)}/{a.QuantizeError.Normalized:F6}/{a.QuantizeError.Maximum:F6}db ");
        if (a.FileSize != 0) b.Append(CFormat.Size(a.FileSize, binary: true, precision)).Append(' ');
        return b.ToString();
    }
}
