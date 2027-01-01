using System.Buffers;
using System.Globalization;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    private static void RegisterListings(List<IImageCoder> coders)
    {
        coders.Add(new ListingCoder());
        coders.Add(new HistogramCoder());
    }
}

/// <summary>JSON: and YAML: write everything known about the images (coders/json.c and coders/yaml.c).</summary>
internal sealed class ListingCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["JSON", "YAML"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        => throw new MagickException($"no decode delegate for this image format `{format}'");

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        bool json = format == "JSON";
        for (int i = 0; i < images.Count; i++)
        {
            if (json) output.Write(i == 0 ? "["u8 : ",\n"u8);
            Encoding.UTF8.GetBytes(new ImageListing(json, settings.Precision).Create(images[i], images, settings), output);
        }
        if (json) output.Write("]"u8);
    }
}

/// <summary>One image as JSON or as YAML, which have the same structure.</summary>
internal sealed class ImageListing(bool json, int precision)
{
    private readonly StringBuilder _b = new();

    private string G(double v) => VerboseDescription.Number(v, precision);

    /// <summary>JSON has no notation for infinity and not-a-number.</summary>
    private string Real(double v) => json && !double.IsFinite(v) ? "null" : G(v);

    private ImageListing Space(int depth) { _b.Append(' ', depth); return this; }

    private void Open(int depth, string name) => Space(depth)._b.Append(json ? $"\"{name}\": {{\n" : $"{name}: \n");

    /// <param name="more">Whether a sibling follows.</param>
    /// <param name="spaced">In YAML, an additional blank stands for the comma between some siblings.</param>
    private void Close(int depth, bool more = true, bool spaced = false)
        => Space(depth)._b.Append(json ? more ? "},\n" : "}\n" : more && spaced ? " \n" : "\n");

    /// <summary>A number or a text that is not escaped.</summary>
    private void Plain(int depth, string name, string text, bool more = true)
        => Space(depth)._b.Append(json ? $"\"{name}\": {text}{(more ? "," : "")}\n" : $"{name}: {text}\n");

    /// <summary>A text that JSON puts in quotes and YAML leaves as it is.</summary>
    private void Quoted(int depth, string name, string text) => Plain(depth, name, json ? $"\"{text}\"" : text);

    private void Text(int depth, string name, string? text) => Plain(depth, name, Escape(text));

    private void Color(string name, PixelColor c)
    {
        string hex = ColorText.Hex(c, c.Depth == 0 ? 16 : c.Depth);
        Plain(4, name, json ? $"\"{hex}\"" : $"'{hex}'");
    }

    private string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "null";
        if (!json && !NeedsQuotes(text)) return text;
        StringBuilder r = new("\"");
        foreach (char c in text)
        {
            string? short_ = c switch { '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => null };
            if (short_ is not null) r.Append(short_);
            else if (c < 0x20) r.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            // What was not valid UTF-8.
            else if (json && c == '\ufffd') r.Append("\\uFFFD");
            else r.Append(c);
        }
        return r.Append('"').ToString();
    }

    private static bool NeedsQuotes(string text)
        => text[0] == ' ' || text[^1] == ' ' || "?|>!&*%@`'\"#,[]{}~".Contains(text[0]) || text[0] == '-' && (text.Length == 1 || text[1] == ' ')
            || text.AsSpan().ContainsAny(":#\"\\,[]{}") || text.Any(static c => c < 0x20);

    public string Create(Image image, IReadOnlyList<Image> list, MagickSettings settings)
    {
        ImageAttributes a = image.Attributes;
        string prefix = json ? "json:" : "yaml:";
        string? Artifact(string name) => a.Artifacts.GetValueOrDefault(name);
        string? Tuning(string name) => Artifact("identify:" + name) ?? Artifact(prefix + name);
        (a.SourceWidth, a.SourceHeight) = (image.Width, image.Height);
        a.Properties["signature"] = ImageProperties.Signature(image);

        _b.Append(json ? "{\n" : "---\n");
        double version = Artifact(prefix + "version") is { } wanted ? OptionParser.Number(wanted) : 1.0;
        if (version >= 1.0) Quoted(2, "version", version.ToString("F1", CultureInfo.InvariantCulture));
        Open(2, "image");
        Text(4, "name", a.SourceName.Length > 0 ? a.SourceName : a.FileName);
        if (a.SourceName.Length > 0) Text(4, "baseName", new PathParts(a.SourceName).Name);
        Text(4, "format", a.FormatName);
        FormatInfo? format = FormatInfo.Find(a.FormatName);
        if (format is { } known) Text(4, "formatDescription", known.Description);
        if (format?.MimeType is { } mime) Text(4, "mimeType", mime);
        Text(4, "class", a.StorageClass + "Class");
        Area("geometry", image.Width, image.Height, 0, 0);
        if (a.ResolutionX != 0 && a.ResolutionY != 0)
        {
            Open(4, "resolution");
            Plain(6, "x", CFormat.G(a.ResolutionX));
            Plain(6, "y", CFormat.G(a.ResolutionY), more: false);
            Close(4);
            Open(4, "printSize");
            Plain(6, "x", G(image.Width / a.ResolutionX));
            Plain(6, "y", G(image.Height / a.ResolutionY), more: false);
            Close(4);
        }
        Text(4, "units", a.Units.ToString());
        ImageType type = ImageTypes.Identify(image);
        Text(4, "type", ImageTypes.Name(type));
        if (a.Type != type) Text(4, "baseType", ImageTypes.Name(a.Type));
        Text(4, version < 1.0 ? "endianess" : "endianness", a.Endian);

        (string Name, int Channel)[] channels = Channels(image);
        if (Tuning("locate") is { } statistic)
        {
            int limit = Tuning("limit") is { } most ? OptionParser.Integer(most) : 0;
            Open(4, "channel" + statistic);
            foreach ((string name, int c) in channels) Locations(image, name, c, statistic, limit, more: (name, c) != channels[^1]);
            Close(4);
        }
        Text(4, "colorspace", ColorspaceTransform.Name(image.Colorspace));
        PixelStatistics statistics = PixelStatistics.Measure(image);
        Plain(4, "depth", $"{ImageTypes.IdentifyDepth(image)}");
        Plain(4, "baseDepth", $"{a.Depth}");
        Open(4, "channelDepth");
        foreach ((string name, int c) in channels) Plain(6, name, $"{ReportedDepth(statistics, c)}", more: (name, c) != channels[^1]);
        Close(4);
        double scale = VerboseDescription.SampleScale(a.Depth);
        Plain(4, "pixels", CFormat.G(statistics.Composite.Area, 17));
        if (!image.IsGray)
        {
            Open(4, "imageStatistics");
            Statistics(json ? "Overall" : "overall", statistics.Composite, scale, more: false);
            Close(4);
        }
        Open(4, "channelStatistics");
        foreach ((string name, int c) in channels) Statistics(name, statistics[c], scale, more: (name, c) != channels[^1]);
        Close(4);
        if (Tuning("moments") is not null)
        {
            ChannelMoments?[] moments = ImageMoments.Measure(image, out _);
            Open(4, "channelMoments");
            foreach ((string name, int c) in channels) Moments(name, moments[c] ?? new(default), more: (name, c) != channels[^1]);
            Close(4);
            Open(4, "channelPerceptualHash");
            Hash(image);
            Close(4);
        }
        if (Tuning("features") is { } text)
        {
            int distance = OptionParser.Integer(text);
            ChannelFeatures[] features = ImageFeatures.Measure(image, json && distance == 0 ? 1 : distance);
            if (features.Length > 0)
            {
                Open(4, "channelFeatures");
                foreach ((string name, int c) in channels) Features(name, features[c == 4 ? image.AlphaIndex : c], more: (name, c) != channels[^1]);
                Close(4);
            }
        }
        if (image.Colorspace == Colorspace.CMYK) Quoted(4, "totalInkDensity", G(100.0 * VerboseDescription.InkDensity(image) / Quantum.Range) + "%");
        if (VerboseDescription.FirstTransparent(image) is { } clear) Color("alpha", clear with { Depth = a.Depth });
        if (a is { StorageClass: StorageClass.Pseudo, Colormap: { } map }) Colormap(map, a.Depth);
        if (a.QuantizeError.Mean != 0) Plain(4, "meanErrorPerPixel", CFormat.G(a.QuantizeError.Mean));
        if (a.QuantizeError.Normalized != 0) Plain(4, "normalizedMeanError", CFormat.G(a.QuantizeError.Normalized));
        if (a.QuantizeError.Maximum != 0) Plain(4, "normalizedMaximumError", CFormat.G(a.QuantizeError.Maximum));
        Text(4, "renderingIntent", a.RenderingIntent.ToString());
        if (a.Gamma != 0) Plain(4, "gamma", CFormat.G(a.Gamma));
        Chromaticity q = a.Chromaticity;
        if (q.RedX != 0 || q.GreenX != 0 || q.BlueX != 0 || q.WhiteX != 0)
        {
            Open(4, "chromaticity");
            Primary("redPrimary", q.RedX, q.RedY);
            Primary("greenPrimary", q.GreenX, q.GreenY);
            Primary("bluePrimary", q.BlueX, q.BlueY);
            Primary("whitePrimary", q.WhiteX, q.WhiteY, more: false);
            Close(4);
        }
        if (a.TileGeometry is { Width: > 0, Height: > 0 } tile) Area("tileGeometry", tile.Width, tile.Height, tile.X, tile.Y);
        Color("matteColor", a.MatteColor);
        Color("backgroundColor", a.Background);
        Color("borderColor", a.BorderColor);
        Color("transparentColor", VerboseDescription.Plain(a.TransparentColor));
        Text(4, "interlace", a.Interlace.ToString());
        Text(4, "intensity", a.Intensity.ToString());
        Text(4, "compose", PropertyText.ComposeName(a.Compose));
        if (a.Page != default) Area("pageGeometry", a.Page.Width, a.Page.Height, a.Page.X, a.Page.Y);
        if (a.Page.X != 0 || a.Page.Y != 0) Quoted(4, "originGeometry", CFormat.Signed(a.Page.X) + CFormat.Signed(a.Page.Y));
        Text(4, "dispose", a.Dispose.ToString());
        if (a.Delay != 0) Quoted(4, "delay", $"{a.Delay}x{a.TicksPerSecond}");
        if (a.Iterations != 1) Plain(4, "iterations", $"{a.Iterations}");
        if (list.Count > 1 || a.Scene != 0) Plain(4, "scene", $"{a.Scene}");
        if (list.Count > 1) Plain(4, "scenes", $"{list.Count}");
        Text(4, "compression", PropertyText.CompressionName(a.Compression));
        if (a.Quality != 0) Plain(4, "quality", $"{a.Quality}");
        Text(4, "orientation", a.Orientation.ToString());
        if (a.Montage is not null) Text(4, "montage", a.Montage);
        if (a.MontageDirectory is { } directory) Directory(directory);
        Values("properties", VerboseDescription.Sorted(a.Properties));
        if (ImageProperties.Get(image, "8BIM:1999,2998:#1") is { } path) Text(4, json ? "clipping path" : "clippingPath", path);
        Profiles(a);
        Values("artifacts", a.OwnArtifacts);
        Values("registry", settings.Session.Entries());
        Plain(4, "tainted", image.IsTainted ? "true" : "false");
        Text(4, "filesize", CFormat.Size(a.FileSize, binary: false, precision));
        Text(4, "numberPixels", CFormat.Size((long)image.Width * image.Height, binary: false, precision)[..^1]);
        (string user, string elapsed, double perSecond) = VerboseDescription.Times(image, settings);
        Text(4, "pixelsPerSecond", CFormat.Size((long)(perSecond + 0.5), binary: false, precision));
        Quoted(4, "userTime", user);
        Quoted(4, "elapsedTime", elapsed);
        Plain(4, "version", Escape(PropertyText.Version), more: false);
        _b.Append(json ? "  }\n}" : "...\n");
        return _b.ToString();
    }

    /// <summary>Alpha comes first; colorspaces other than gray and CMYK count as red, green and blue.</summary>
    private static (string, int)[] Channels(Image image)
    {
        List<(string, int)> result = [];
        if (image.HasAlpha) result.Add(("alpha", 4));
        string[] names = image.ColorChannels switch { 1 => ["gray"], 4 => ["cyan", "magenta", "yellow", "black"], _ => ["red", "green", "blue"] };
        for (int i = 0; i < names.Length; i++) result.Add((names[i], i));
        return [.. result];
    }

    /// <summary>
    /// yaml.c uses the bits of the channel mask as channel numbers for the colours: 1 (green) for red, 2 (blue) for green, 4
    /// (alpha) for blue and 8 (never set) for black.
    /// </summary>
    private int ReportedDepth(PixelStatistics s, int channel) => json || channel == 4 ? s[channel].Depth : channel == 3 ? 1 : s[channel == 2 ? 4 : channel + 1].Depth;

    private void Area(string name, int width, int height, int x, int y)
    {
        Open(4, name);
        Plain(6, "width", $"{width}");
        Plain(6, "height", $"{height}");
        Plain(6, "x", $"{x}");
        Plain(6, "y", $"{y}", more: false);
        Close(4);
    }

    private void Primary(string name, double x, double y, bool more = true)
    {
        Open(6, name);
        Plain(8, "x", CFormat.G(x));
        Plain(8, "y", CFormat.G(y), more: false);
        Close(6, more);
    }

    private void Statistics(string name, ChannelStatistics s, double scale, bool more)
    {
        // A channel that was not measured still has its extremes the wrong way round.
        double Bound(double v) => json && Math.Abs(v) == double.MaxValue ? 0 : (float)(v / scale);
        Open(6, name);
        Plain(8, "min", Real(Bound(s.Minima)));
        Plain(8, "max", Real(Bound(s.Maxima)));
        Plain(8, "mean", Real(s.Mean / scale));
        Plain(8, "median", Real(s.Median / scale));
        Plain(8, "standardDeviation", Real(double.IsNaN(s.StandardDeviation) ? Quantum.Epsilon : s.StandardDeviation / scale));
        Plain(8, "kurtosis", Real(s.Kurtosis));
        Plain(8, "skewness", Real(s.Skewness));
        Plain(8, "entropy", Real(s.Entropy), more: false);
        Close(6, more, spaced: true);
    }

    private void Moments(string name, ChannelMoments m, bool more)
    {
        Open(6, name);
        Pair("centroid", m.CentroidX, m.CentroidY);
        Pair("ellipseSemiMajorMinorAxis", m.MajorAxis, m.MinorAxis);
        Plain(8, "ellipseAngle", Real(m.Angle));
        Plain(8, "ellipseEccentricity", Real(m.Eccentricity));
        Plain(8, "ellipseIntensity", Real(m.Intensity));
        for (int i = 0; i < 8; i++) Plain(8, $"I{i + 1}", Real(m.Invariants[i]), more: i < 7);
        Close(6, more, spaced: true);

        void Pair(string title, double x, double y)
        {
            Open(8, title);
            Plain(10, "x", Real(x));
            Plain(10, "y", Real(y), more: false);
            Close(8);
        }
    }

    private void Hash(Image image)
    {
        double[,,] hash = ImageMoments.PerceptualHash(image, out List<Colorspace> spaces);
        IEnumerable<string> names = spaces.Select(ColorspaceTransform.Name);
        _b.Append(json ? $"      \"colorspaces\": [ {string.Join(", ", names.Select(static n => $"\"{n}\""))}],\n" : $"      colorspaces: [{string.Join(", ", names)}]\n");
        // The channel of colormap indices is listed, too.
        int[] channels = [.. VerboseDescription.ChannelNumbers(image)];
        if (image.Attributes.StorageClass == StorageClass.Pseudo) channels = [.. channels, 5];
        foreach (int c in channels)
        {
            Open(6, $"Channel{c}");
            for (int k = 0; k < ImageMoments.HashCount; k++)
            {
                IEnumerable<string> values = Enumerable.Range(0, spaces.Count).Select(j => Real(c is < 5 or >= PixelStatistics.FirstMeta ? hash[c, j, k] : -Math.Log10(double.Epsilon)));
                Plain(8, $"PH{k + 1}", $"[{string.Join(", ", values)}]", more: k < ImageMoments.HashCount - 1);
            }
            Close(6, more: c != channels[^1]);
        }
    }

    private void Features(string name, ChannelFeatures f, bool more)
    {
        Open(6, name);
        Feature("angularSecondMoment", f.AngularSecondMoment);
        Feature("contrast", f.Contrast);
        Feature("correlation", f.Correlation);
        Feature("sumOfSquaresVariance", f.VarianceSumOfSquares);
        Feature("inverseDifferenceMoment", f.InverseDifferenceMoment);
        Feature("sumAverage", f.SumAverage);
        Feature("sumVariance", f.SumVariance);
        Feature("sumEntropy", f.SumEntropy);
        Feature("entropy", f.Entropy);
        Feature("differenceVariance", f.DifferenceVariance);
        Feature("differenceEntropy", f.DifferenceEntropy);
        Feature("informationMeasureOfCorrelation1", f.MeasureOfCorrelation1);
        Feature("informationMeasureOfCorrelation2", f.MeasureOfCorrelation2);
        Feature("maximumCorrelationCoefficient", f.MaximumCorrelationCoefficient, last: true);
        Close(6, more, spaced: true);

        void Feature(string title, double[] v, bool last = false)
        {
            Open(8, title);
            Plain(10, "horizontal", Real(v[0]));
            Plain(10, "vertical", Real(v[1]));
            Plain(10, "leftDiagonal", Real(v[2]));
            Plain(10, "rightDiagonal", Real(v[3]));
            Plain(10, "average", Real((v[0] + v[1] + v[2] + v[3]) / 4.0), more: false);
            Close(8, more: !last);
        }
    }

    private void Locations(Image image, string name, int channel, string statistic, int limit, bool more)
    {
        // Colour channels that the image does not have are not looked at.
        // yaml.c looks for the extremes under the read mask, but lists places outside it as well.
        double target = VerboseDescription.Extreme(image, channel, statistic);
        int n = 0;
        Open(6, name);
        Space(8)._b.Append(json ? "\"intensity\": " : "intensity: ").Append(G(Quantum.Scale * target)).Append(json ? "" : "\n");
        foreach ((int x, int y) in VerboseDescription.Locations(image, channel, target, 0.5, limit, readable: json))
        {
            if (json) _b.Append($",\n        \"location{n}\": {{\n          \"x\": {x},\n          \"y\": {y}\n        }}");
            else _b.Append($"{(n > 0 ? "\n" : "")}        location{n}: \n          x: {x}\n          y: {y}\n        ");
            n++;
        }
        _b.Append('\n');
        Close(6, more, spaced: true);
    }

    private void Colormap(PixelColor[] map, int depth)
    {
        Plain(4, "colormapEntries", $"{map.Length}");
        _b.Append(json ? "    \"colormap\": [\n      " : "    colormap: \n      ");
        for (int i = 0; i < map.Length; i++)
        {
            string hex = ColorText.Hex(map[i] with { HasAlpha = true, Alpha = map[i].HasAlpha ? map[i].Alpha : Quantum.Opaque }, depth);
            if (!json) { _b.Append($"- '{hex}'\n      "); continue; }
            _b.Append('"').Append(hex).Append(i < map.Length - 1 ? "\"," : "\"");
            if ((i + 1) % 5 == 0) _b.Append("\n      ");
        }
        _b.Append(json ? "\n    ],\n" : "\n    \n");
    }

    private void Values(string title, IEnumerable<KeyValuePair<string, string>> values)
    {
        bool any = false;
        foreach ((string name, string value) in values)
        {
            if (any) _b.Append(json ? ",\n" : "\n");
            else Open(4, title);
            any = true;
            Space(6)._b.Append(Escape(name)).Append(": ").Append(Escape(value));
        }
        if (!any) return;
        _b.Append('\n');
        Close(4);
    }

    private void Profiles(ImageAttributes a)
    {
        if (a.Profiles.Count == 0) return;
        Open(4, "profiles");
        bool first = true;
        foreach ((string name, byte[] profile) in a.Profiles.OrderBy(static p => p.Key, LowerCase.Instance))
        {
            if (!first) _b.Append(json ? ",\n" : "\n");
            first = false;
            Space(6)._b.Append(Escape(name)).Append(json ? ": {\n" : ": \n");
            if (name.Equals("iptc", StringComparison.OrdinalIgnoreCase))
                foreach (var set in IptcEntry.Read(profile).GroupBy(static e => (e.Record, e.DataSet)))
                {
                    string tag = $"{(json && set.Key.Record != 2 ? null : IptcEntry.TagName(set.Key.DataSet)) ?? (json ? "Unknown" : "unknown")}[{set.Key.Record},{set.Key.DataSet}]";
                    Plain(8, tag, $"[{string.Join(json ? "," : ", ", set.SelectMany(static e => e.Lines).Select(Escape))}]");
                }
            Space(8)._b.Append(json ? "\"length\": " : "length: ").Append(profile.Length).Append(json ? "\n      }" : "\n      ");
        }
        _b.Append('\n');
        Close(4);
    }

    private void Directory(string directory)
    {
        _b.Append(json ? "    \"montageDirectory\": [" : "    montageDirectory: \n");
        bool first = true;
        foreach (string name in VerboseDescription.Tiles(directory))
        {
            if (json) _b.Append(first ? "" : ",").Append("{\n       \"name\": ").Append(Escape(name));
            else _b.Append($"      - name: {Escape(name)}\n");
            first = false;
            using Image? tile = VerboseDescription.ReadTile(name);
            if (tile is not null)
            {
                ImageAttributes t = tile.Attributes;
                string info = $"{t.SourceWidth}x{t.SourceHeight} {t.FormatName}";
                _b.Append(json ? $",\n       \"info\": \"{info}\"" : $"        info: {info}\n");
                foreach ((string key, string value) in VerboseDescription.Sorted(t.Properties))
                    _b.Append(json ? $",\n       {Escape(key)}: {Escape(value)}" : $"        {Escape(key)}: {Escape(value)}\n");
            }
            if (json) _b.Append("\n    }");
        }
        if (json) _b.Append("],\n");
    }
}

/// <summary>
/// HISTOGRAM: draws how often each level occurs in each of the colours, and lists the colours in the comment
/// (coders/histogram.c). Written as the format of the output's extension, else as MIFF.
/// </summary>
internal sealed class HistogramCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["HISTOGRAM"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        => throw new MagickException($"no decode delegate for this image format `{format}'");

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image chart = Draw(images[0], settings);
        string? extension = settings.OutputName is { } name ? new PathParts(name).Extension : null;
        using PooledBufferWriter file = new();
        ImageFile.Write([chart], file, extension is { Length: > 0 } && ImageFile.Find(extension) is { CanWrite: true } ? extension : "MIFF", settings);
        output.Write(file.WrittenSpan);
        if (!settings.IsVerbose) return;
        ImageAttributes a = chart.Attributes;
        (a.SourceWidth, a.SourceHeight) = (images[0].Width, images[0].Height);
        ImageFile.LogWritten(chart, 1, settings.OutputName ?? "", file.WrittenSpan.Length, settings, chart.Attributes.Scene);
    }

    private static Image Draw(Image image, MagickSettings settings)
    {
        Rect size = new(0, 0, 256, 200);
        if (settings.Density is { } density)
        {
            size = new(0, 0, image.Width, image.Height);
            PageGeometry.Apply(density, ref size);
        }
        if (size.Width <= 0 || size.Height <= 0) throw new MagickException("invalid geometry");
        int n = image.Channels, colors = Math.Min(image.ColorChannels, 3), length = Math.Max(256, size.Width);
        double[] histogram = new double[3 * length];
        bool[] update = new bool[n];
        image.GetUpdateFlags(update);
        ReadOnlySpan<float> pixels = image.Pixels;
        for (int i = 0; i < pixels.Length; i += n)
            for (int c = 0; c < 3; c++)
                if (update[colors == 1 ? 0 : c]) histogram[3 * Quantum.ToByte(pixels[i + (colors == 1 ? 0 : c)]) + c]++;
        double maximum = 0;
        for (int i = 0; i < 3 * size.Width; i++) maximum = Math.Max(maximum, histogram[i]);
        double scale = maximum >= Quantum.Epsilon ? size.Height / maximum : 0;

        Image chart = image.CloneEmpty(size.Width, size.Height, clear: true);
        ImageAttributes a = chart.Attributes;
        a.StorageClass = StorageClass.Direct;
        a.Type = ImageType.Undefined;
        a.Depth = Math.Max(a.Depth, 8);
        a.Background = PixelColor.FromBytes(0, 0, 0) with { Depth = 8 };
        a.Page = default;
        Span<int> tops = stackalloc int[3];
        for (int x = 0; x < size.Width; x++)
        {
            for (int c = 0; c < 3; c++) tops[c] = (int)Math.Clamp(Math.Ceiling(size.Height - scale * histogram[3 * x + c] - 0.5), 0, size.Height);
            for (int y = 0; y < size.Height; y++)
            {
                Span<float> t = chart.MutableRow(y).Slice(x * n, n);
                for (int c = 0; c < 3; c++) if (update[colors == 1 ? 0 : c] && y >= tops[c]) t[colors == 1 ? 0 : c] = Quantum.Range;
                if (image.ColorChannels == 4) t[3] = Quantum.Range;
                if (image.HasAlpha) t[^1] = Quantum.Opaque;
            }
        }
        if (ColorHistogram.IsSmall(image) || VerboseDescription.IsTrue(settings.Option("histogram:unique-colors")) || settings.Option("format") is not null)
        {
            StringBuilder text = new();
            ColorHistogram.Append(text, image, settings.Precision);
            a.Properties["comment"] = text.ToString();
        }
        return chart;
    }
}
