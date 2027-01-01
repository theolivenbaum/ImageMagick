using System.Globalization;
using System.Text;
using MagickSharp.Coders;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>IdentifyImage() with -verbose, and with "identify:locate" (MagickCore/identify.c).</summary>
internal static class VerboseDescription
{
    /// <summary>
    /// Everything known about an image. Its hull and its hash become properties of the image, as in the original.
    /// </summary>
    public static string Create(Image image, IReadOnlyList<Image> list, MagickSettings settings)
    {
        ImageAttributes a = image.Attributes;
        int precision = settings.Precision;
        StringBuilder b = new();
        void Line(string text) => b.Append("  ").Append(text).Append('\n');
        string G(double v) => Number(v, precision);
        a.Properties["signature"] = ImageProperties.Signature(image);

        b.Append("Image:\n");
        Line($"Filename: {a.FileName}");
        if (a.SourceName.Length > 0 && !a.SourceName.Equals(a.FileName, StringComparison.OrdinalIgnoreCase)) Line($"Base filename: {new PathParts(a.SourceName).Name}");
        if (a.FileMode != 0) Line($"Permissions: {Permissions(a.FileMode)}");
        FormatInfo? format = FormatInfo.Find(a.FormatName);
        Line($"Format: {a.FormatName}{(format is { } f ? $" ({f.Description})" : "")}");
        if (format?.MimeType is { } mime) Line($"Mime type: {mime}");
        Line($"Class: {a.StorageClass}Class");
        Line($"Geometry: {image.Width}x{image.Height}+0+0");
        if ((a.SourceWidth != 0 || a.SourceHeight != 0) && (a.SourceWidth != image.Width || a.SourceHeight != image.Height))
            Line($"Base geometry: {a.SourceWidth}x{a.SourceHeight}");
        if (a.ResolutionX != 0 && a.ResolutionY != 0)
        {
            Line($"Resolution: {CFormat.G(a.ResolutionX)}x{CFormat.G(a.ResolutionY)}");
            Line($"Print size: {CFormat.G(image.Width / a.ResolutionX)}x{CFormat.G(image.Height / a.ResolutionY)}");
        }
        Line($"Units: {a.Units}");
        Line($"Colorspace: {ColorspaceTransform.Name(image.Colorspace)}");
        ImageType type = ImageTypes.Identify(image);
        Line($"Type: {ImageTypes.Name(type)}");
        if (a.Type != type) Line($"Base type: {ImageTypes.Name(a.Type)}");
        Line($"Endianness: {a.Endian}");
        int depth = ImageTypes.IdentifyDepth(image);
        Line(depth == a.Depth ? $"Depth: {depth}-bit" : $"Depth: {a.Depth}/{depth}-bit");
        Line($"Channels: {image.ChannelsWithMasks + (a.StorageClass == StorageClass.Pseudo ? 1 : 0)}.{image.MetaChannels}");

        (string Name, int Channel)[] channels = Channels(image);
        PixelStatistics statistics = PixelStatistics.Measure(image);
        Line("Channel depth:");
        foreach ((string name, int c) in channels) b.Append($"    {name}: {statistics[c].Depth}-bit\n");
        // Masks are listed, but not measured.
        string[] masks = image.Masks is { } m ? [.. new[] { ("Read", m.Read), ("Write", m.Write), ("Composite", m.Composite) }.Where(static p => p.Item2 is not null).Select(static p => p.Item1 + " mask")] : [];
        foreach (string name in masks) b.Append($"    {name}: 1-bit\n");
        for (int i = 0; i < image.MetaChannels; i++) b.Append($"    Meta channel[{i}]: {statistics[PixelStatistics.FirstMeta + i].Depth}-bit\n");
        double scale = SampleScale(a.Depth);
        Line("Channel statistics:");
        b.Append(CultureInfo.InvariantCulture, $"    Pixels: {(long)image.Width * image.Height}\n");
        foreach ((string name, int c) in channels) Statistics(name, statistics[c]);
        foreach (string name in masks) Statistics(name, new());
        for (int i = 0; i < image.MetaChannels; i++) Statistics($"Meta channel[{i}]", statistics[PixelStatistics.FirstMeta + i]);
        if (!image.IsGray)
        {
            Line("Image statistics:");
            Statistics("Overall", statistics.Composite);
        }

        if (a.Artifacts.ContainsKey("identify:moments"))
        {
            double range = Math.Pow(2.0, a.Depth) - 1.0;
            ChannelMoments?[] moments = ImageMoments.Measure(image, out ChannelMoments composite);
            Line("Channel Hu moments:");
            foreach ((string name, int c) in channels) Moments(name, moments[c]!, range);
            if (!image.IsGray)
            {
                Line("Image moments:");
                Moments("Overall", composite, range);
            }
            double[,,] hash = ImageMoments.PerceptualHash(image, out List<Colorspace> spaces);
            Line($"Channel perceptual hash: {string.Join(", ", spaces.Select(ColorspaceTransform.Name))}");
            foreach (int c in ChannelNumbers(image))
            {
                b.Append($"    Channel {c}:\n");
                // Masks have no moments.
                for (int k = 0; k < ImageMoments.HashCount; k++)
                    b.Append($"      PH{k + 1}: {string.Join(", ", Enumerable.Range(0, spaces.Count).Select(j => G(c is < 5 or >= PixelStatistics.FirstMeta ? hash[c, j, k] : -Math.Log10(double.Epsilon))))}\n");
            }
        }
        if (a.Artifacts.TryGetValue("identify:features", out string? distance))
            b.Append(ImageFeatures.Describe(image, OptionParser.Integer(distance), precision));

        if (image.Colorspace == Colorspace.CMYK) Line($"Total ink density: {G(100.0 * InkDensity(image) / Quantum.Range)}%");
        if (FirstTransparent(image) is { } clear) Line($"Alpha: {ColorText.Name(clear, a.Depth, precision)}   {ColorText.Hex(clear, a.Depth)}");
        bool small = ColorHistogram.IsSmall(image);
        if (small || IsTrue(a.Artifacts.GetValueOrDefault("identify:unique-colors")))
        {
            using ColorSet colors = new(image);
            Line($"Colors: {colors.Count}");
        }
        if (small)
        {
            Line("Histogram:");
            ColorHistogram.Append(b, image, precision);
        }
        if (a.StorageClass == StorageClass.Pseudo && a.Colormap is { } map)
        {
            Line($"Colormap entries: {map.Length}");
            Line("Colormap:");
            for (int i = 0; i < map.Length && map.Length <= 1024; i++)
            {
                PixelColor c = map[i] with { HasAlpha = true, Alpha = map[i].HasAlpha ? map[i].Alpha : Quantum.Opaque };
                b.Append($"    {i}: {ColorText.Components(c, a.Depth, standard: true, precision)} {ColorText.Hex(c, a.Depth)} {ColorText.Name(c, a.Depth, precision)}\n");
            }
        }
        if (a.QuantizeError.Mean != 0) Line($"Mean error per pixel: {CFormat.G(a.QuantizeError.Mean)}");
        if (a.QuantizeError.Normalized != 0) Line($"Normalized mean error: {CFormat.G(a.QuantizeError.Normalized)}");
        if (a.QuantizeError.Maximum != 0) Line($"Normalized maximum error: {CFormat.G(a.QuantizeError.Maximum)}");
        Line($"Rendering intent: {a.RenderingIntent}");
        if (a.Gamma != 0) Line($"Gamma: {CFormat.G(a.Gamma)}");
        Chromaticity q = a.Chromaticity;
        if (q.RedX != 0 || q.GreenX != 0 || q.BlueX != 0 || q.WhiteX != 0)
        {
            Line("Chromaticity:");
            Point("red primary", q.RedX, q.RedY, 0.03);
            Point("green primary", q.GreenX, q.GreenY, 0.1);
            Point("blue primary", q.BlueX, q.BlueY, 0.79);
            Point("white point", q.WhiteX, q.WhiteY, 0.3583);
        }
        if (a.TileGeometry is { Width: > 0, Height: > 0 } tile) Line($"Tile geometry: {tile.Width}x{tile.Height}{CFormat.Signed(tile.X)}{CFormat.Signed(tile.Y)}");
        Line($"Matte color: {ColorName(a.MatteColor)}");
        Line($"Background color: {ColorName(a.Background)}");
        Line($"Border color: {ColorName(a.BorderColor)}");
        Line($"Transparent color: {ColorName(Plain(a.TransparentColor))}");
        Line($"Interlace: {a.Interlace}");
        Line($"Intensity: {a.Intensity}");
        Line($"Compose: {PropertyText.ComposeName(a.Compose)}");
        if (a.Page != default) Line($"Page geometry: {a.Page.Width}x{a.Page.Height}{CFormat.Signed(a.Page.X)}{CFormat.Signed(a.Page.Y)}");
        if (a.Page.X != 0 || a.Page.Y != 0) Line($"Origin geometry: {CFormat.Signed(a.Page.X)}{CFormat.Signed(a.Page.Y)}");
        Line($"Dispose: {a.Dispose}");
        if (a.Delay != 0) Line($"Delay: {a.Delay}x{a.TicksPerSecond}");
        if (a.Iterations != 1) Line($"Iterations: {a.Iterations}");
        if (list.Count > 1) Line($"Scene: {a.Scene} of {list.Count}");
        else if (a.Scene != 0) Line($"Scene: {a.Scene}");
        Line($"Compression: {PropertyText.CompressionName(a.Compression)}");
        if (a.Quality != 0) Line($"Quality: {a.Quality}");
        Line($"Orientation: {a.Orientation}");
        if (a.Montage is not null) Line($"Montage: {a.Montage}");
        if (a.MontageDirectory is { } directory)
        {
            Line("Directory:");
            foreach (string name in Tiles(directory))
            {
                b.Append("    ").Append(name);
                using Image? t = ReadTile(name);
                if (t is null) { b.Append('\n'); continue; }
                b.Append($" {t.Attributes.SourceWidth}x{t.Attributes.SourceHeight} {t.Attributes.FormatName}\n");
                foreach ((string key, string value) in Sorted(t.Attributes.Properties)) b.Append("  ").Append(key).Append(":\n").Append(value).Append('\n');
            }
        }
        if (ImageProperties.Get(image, "8BIM:1999,2998:#1") is { } path) Line($"Clipping path: {(path.Length > 80 ? "\n" : "")}{path}");
        if (IsTrue(a.Artifacts.GetValueOrDefault("identify:convex-hull")))
        {
            Line($"Convex hull: {ImageOutline.Describe(ImageOutline.ConvexHull(image))}");
            if (ImageOutline.MinimumBoundingBox(image, precision) is { } corners) Line($"Minimum bounding box: {ImageOutline.Describe(corners)}");
        }
        if (a.Profiles.Count > 0)
        {
            Line("Profiles:");
            foreach ((string name, byte[] profile) in a.Profiles.OrderBy(static p => p.Key, LowerCase.Instance))
            {
                b.Append($"    Profile-{name}: {profile.Length} bytes\n");
                if (!name.Equals("iptc", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (IptcEntry e in IptcEntry.Read(profile))
                {
                    b.Append($"      {(IptcEntry.TagName(e.DataSet) ?? "unknown")}[{e.Record},{e.DataSet}]: ");
                    foreach (string line in e.Lines) b.Append(line).Append('\n');
                }
            }
        }
        if (a.Properties.Count > 0)
        {
            Line("Properties:");
            foreach ((string name, string value) in Sorted(a.Properties)) b.Append($"    {name}: {value}\n");
        }
        KeyValuePair<string, string>[] artifacts = [.. a.OwnArtifacts];
        if (artifacts.Length > 0) Line("Artifacts:");
        foreach ((string name, string value) in artifacts) b.Append($"    {name}: {value}\n");
        KeyValuePair<string, string>[] registry = [.. settings.Session.Entries()];
        if (registry.Length > 0) Line("Registry:");
        foreach ((string name, string value) in registry) b.Append($"    {name}: {value}\n");
        Line($"Tainted: {(image.IsTainted ? "True" : "False")}");
        Line($"Filesize: {CFormat.Size(a.FileSize, binary: true, precision)}");
        Line($"Number pixels: {CFormat.Size((long)image.Width * image.Height, binary: false, precision)[..^1]}");
        Line("Pixel cache type: Memory");
        (string user, string elapsed, double perSecond) = Times(image, settings);
        if (perSecond > 0) Line($"Pixels per second: {CFormat.Size((long)(perSecond + 0.5), binary: false, precision)[..^1]}P");
        Line($"User time: {user}");
        Line($"Elapsed time: {elapsed}");
        Line($"Version: {PropertyText.Version}");
        return b.ToString();

        string ColorName(PixelColor c) => ColorText.Name(c, c.Depth == 0 ? 16 : c.Depth, precision);

        void Point(string name, double x, double y, double z)
        {
            b.Append($"    {name}: ({CFormat.G(x)},{CFormat.G(y)},{CFormat.G(q.IsWithoutZ ? 0 : z)})\n");
        }

        void Statistics(string name, ChannelStatistics s)
        {
            string Pair(double v) => $"{G(v / scale)} ({G(v / Quantum.Range)})";
            b.Append($"    {name}:\n      min: {G((float)(s.Minima / scale))}  ({G(s.Minima / Quantum.Range)})\n");
            b.Append($"      max: {G((float)(s.Maxima / scale))} ({G(s.Maxima / Quantum.Range)})\n");
            b.Append($"      mean: {Pair(s.Mean)}\n      median: {Pair(s.Median)}\n      standard deviation: {Pair(s.StandardDeviation)}\n");
            b.Append($"      kurtosis: {G(s.Kurtosis)}\n      skewness: {G(s.Skewness)}\n      entropy: {G(s.Entropy)}\n");
        }

        void Moments(string name, ChannelMoments m, double range)
        {
            b.Append($"    {name}:\n      Centroid: {G(m.CentroidX)},{G(m.CentroidY)}\n");
            b.Append($"      Ellipse Semi-Major/Minor axis: {G(m.MajorAxis)},{G(m.MinorAxis)}\n      Ellipse angle: {G(m.Angle)}\n");
            b.Append($"      Ellipse eccentricity: {G(m.Eccentricity)}\n      Ellipse intensity: {G(range * m.Intensity)} ({G(m.Intensity)})\n");
            ReadOnlySpan<double> powers = [1.0, 2.0, 3.0, 3.0, 6.0, 4.0, 6.0, 4.0];
            for (int i = 0; i < powers.Length; i++) b.Append($"      I{i + 1}: {G(m.Invariants[i] / Math.Pow(range, powers[i]))} ({G(m.Invariants[i])})\n");
        }
    }

    /// <summary>"identify:locate" lists where a channel has its largest or smallest value, instead of anything else.</summary>
    public static string Locate(Image image, string statistic, int precision)
    {
        int limit = image.Attributes.Artifacts.TryGetValue("identify:limit", out string? text) ? OptionParser.Integer(text) : 0;
        StringBuilder b = new($"Channel {statistic} locations:\n");
        foreach ((string name, int channel) in Channels(image))
        {
            double target = Extreme(image, channel, statistic);
            b.Append($"  {(image.Colorspace is Colorspace.sRGB or Colorspace.RGB or Colorspace.CMYK || image.IsGray || name == "Alpha" ? name : "Channel")}: ")
                .Append($"{CFormat.G(target, precision)} ({CFormat.G(Quantum.Scale * target, precision)})");
            foreach ((int x, int y) in Locations(image, channel, target, Quantum.Epsilon, limit)) b.Append($" {x},{y}");
            b.Append('\n');
        }
        return b.ToString();
    }

    /// <summary>All channels, whatever the channel mask. "minimum" gives the smallest sample, any other statistic the largest.</summary>
    public static double Extreme(Image image, int channel, string statistic)
    {
        if (channel >= PixelStatistics.FirstMeta)
        {
            using Image plane = Plane(image, channel);
            return Extreme(plane, 0, statistic);
        }
        int index = channel == 4 ? image.AlphaIndex : channel;
        (float low, float high) = (float.PositiveInfinity, float.NegativeInfinity);
        if (image.Masks?.Read is not { } read) (low, high) = ChannelMeasure.Range(image, 1 << index);
        else
        {
            ReadOnlySpan<float> pixels = image.Pixels;
            for (int i = 0; i < read.Length; i++)
                if (PixelMasks.IsReadable(read, i) && pixels[i * image.Channels + index] is var v) (low, high) = (Math.Min(low, v), Math.Max(high, v));
        }
        return statistic.Equals("minimum", StringComparison.OrdinalIgnoreCase) ? low : high;
    }

    /// <summary>A meta channel as a gray image under the read mask of its image.</summary>
    private static Image Plane(Image image, int channel)
    {
        Image plane = image.MetaPlane(channel - PixelStatistics.FirstMeta);
        plane.Masks = image.Masks;
        return plane;
    }

    public static IEnumerable<(int X, int Y)> Locations(Image image, int channel, double target, double tolerance, int limit, bool readable = true)
    {
        if (channel >= PixelStatistics.FirstMeta)
        {
            using Image plane = Plane(image, channel);
            foreach ((int, int) place in Locations(plane, 0, target, tolerance, limit, readable)) yield return place;
            yield break;
        }
        float[]? read = readable ? image.Masks?.Read : null;
        int found = 0, index = channel == 4 ? image.AlphaIndex : channel;
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (!PixelMasks.IsReadable(read, y * image.Width + x)) continue;
                if (!(Math.Abs(image.Row(y)[x * image.Channels + index] - target) < tolerance)) continue;
                if (limit != 0 && found++ >= limit) yield break;
                yield return (x, y);
            }
    }

    /// <summary>The channels to report and their numbers (red, green, blue, black, alpha).</summary>
    private static (string Name, int Channel)[] Channels(Image image)
    {
        string[] names = image.Colorspace switch
        {
            Colorspace.RGB or Colorspace.sRGB => ["Red", "Green", "Blue"],
            Colorspace.CMYK => ["Cyan", "Magenta", "Yellow", "Black"],
            Colorspace.Gray or Colorspace.LinearGray => ["Gray"],
            // The others are numbered, and so is alpha before it gets its own section.
            _ => [.. Enumerable.Range(0, image.Channels).Select(static i => $"Channel {i}")],
        };
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        List<(string, int)> result = [];
        for (int i = 0; i < names.Length; i++) if (update[i]) result.Add((names[i], i == image.AlphaIndex ? 4 : i));
        if (names[0] == "Channel 0")
        {
            int first = image.ChannelsWithMasks - image.MetaChannels + (image.Attributes.StorageClass == StorageClass.Pseudo ? 1 : 0);
            for (int i = 0; i < image.MetaChannels; i++) if (image.UpdatesMeta(i)) result.Add(($"Channel {first + i}", PixelStatistics.FirstMeta + i));
        }
        if (image.HasAlpha) result.Add(("Alpha", 4));
        return [.. result];
    }

    /// <summary>Every channel of the image by number; masks are 6, 7 and 9, meta channels follow from 10.</summary>
    internal static IEnumerable<int> ChannelNumbers(Image image)
    {
        for (int i = 0; i < image.Channels; i++) yield return i == image.AlphaIndex ? 4 : i;
        if (image.Masks?.Read is not null) yield return 6;
        if (image.Masks?.Write is not null) yield return 7;
        if (image.Masks?.Composite is not null) yield return 9;
        for (int i = 0; i < image.MetaChannels; i++) yield return PixelStatistics.FirstMeta + i;
    }

    /// <summary>What a quantum is divided by to give a value in the image's own depth.</summary>
    internal static double SampleScale(int depth) => depth is > 0 and <= 16 ? 65535 / ((1 << depth) - 1) : 1;

    internal static PixelColor? FirstTransparent(Image image)
    {
        if (!image.HasAlpha) return null;
        ReadOnlySpan<float> pixels = image.Pixels;
        for (int i = image.AlphaIndex; i < pixels.Length; i += image.Channels)
            if (pixels[i] == 0) return ColorText.Pixel(image, pixels.Slice(i - image.AlphaIndex, image.Channels));
        return null;
    }

    /// <summary>GetImageTotalInkDensity(): the largest sum of the four colours.</summary>
    internal static double InkDensity(Image image)
    {
        double most = 0;
        ReadOnlySpan<float> pixels = image.Pixels;
        for (int i = 0; i + 3 < pixels.Length; i += image.Channels)
            most = Math.Max(most, (double)pixels[i] + pixels[i + 1] + pixels[i + 2] + pixels[i + 3]);
        return most;
    }

    /// <summary>The initial transparent colour is black; its alpha is only noted when it was set.</summary>
    internal static PixelColor Plain(PixelColor color) => color.Depth == 0 ? color with { HasAlpha = false, Alpha = Quantum.Opaque } : color;

    internal static IEnumerable<KeyValuePair<string, string>> Sorted(Dictionary<string, string> values)
        => values.OrderBy(static p => p.Key, LowerCase.Instance);

    internal static bool IsTrue(string? text) => text?.ToLowerInvariant() is "true" or "on" or "yes" or "1";

    internal static string[] Tiles(string directory) => directory.Split('\u00ff', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A tile of a montage, if its file is still there.</summary>
    internal static Image? ReadTile(string name)
    {
        try
        {
            List<Image> images = ImageFile.ReadFile(name, new() { Size = "64x64" });
            foreach (Image image in images.Skip(1)) image.Dispose();
            if (images.Count == 0) return null;
            images[0].Attributes.Properties["signature"] = ImageProperties.Signature(images[0]);
            return images[0];
        }
        catch (MagickException) { return null; }
    }

    /// <summary>%.*g; glibc shows the sign that invalid operations give their result.</summary>
    internal static string Number(double v, int precision) => double.IsNaN(v) ? "-nan" : CFormat.G(v, precision);

    /// <summary>
    /// The processing times. The original has a timer in every image; this is the time since the start of the command.
    /// </summary>
    internal static (string User, string Elapsed, double PixelsPerSecond) Times(Image image, MagickSettings settings)
    {
        TimeSpan elapsed = settings.Session.Elapsed;
        double user = Environment.CpuUsage.UserTime.TotalSeconds, total = Math.Max(elapsed.TotalSeconds, Quantum.Epsilon);
        return (user.ToString("F3", CultureInfo.InvariantCulture) + "u",
            string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}"), (double)image.Width * image.Height / total);
    }

    private static string Permissions(int mode)
    {
        Span<char> text = stackalloc char[9];
        for (int i = 0; i < 9; i++) text[i] = (mode & 0x100 >> i) == 0 ? '-' : "rwx"[i % 3];
        return text.ToString();
    }
}

/// <summary>A dataset of an IPTC profile with its text split into lines.</summary>
internal readonly record struct IptcEntry(int Record, int DataSet, string[] Lines)
{
    public static List<IptcEntry> Read(ReadOnlySpan<byte> s)
    {
        List<IptcEntry> entries = [];
        for (int i = 0; i + 5 <= s.Length;)
        {
            if (s[i++] != 0x1c) continue;
            if (i + 4 > s.Length) break;
            int record = s[i], set = s[i + 1], length = Math.Min(s[i + 2] << 8 | s[i + 3], s.Length - i - 4);
            i += 4;
            ReadOnlySpan<byte> text = s.Slice(i, length);
            int end = text.IndexOf((byte)0);
            entries.Add(new(record, set, Encoding.UTF8.GetString(end < 0 ? text : text[..end]).Split('\n')));
            i += length;
        }
        return entries;
    }

    public static string? TagName(int set) => set switch
    {
        5 => "Image Name", 7 => "Edit Status", 10 => "Priority", 15 => "Category", 20 => "Supplemental Category", 22 => "Fixture Identifier",
        25 => "Keyword", 30 => "Release Date", 35 => "Release Time", 40 => "Special Instructions", 45 => "Reference Service",
        47 => "Reference Date", 50 => "Reference Number", 55 => "Created Date", 60 => "Created Time", 65 => "Originating Program",
        70 => "Program Version", 75 => "Object Cycle", 80 => "Byline", 85 => "Byline Title", 90 => "City", 92 => "Sub-Location",
        95 => "Province State", 100 => "Country Code", 101 => "Country", 103 => "Original Transmission Reference", 105 => "Headline",
        110 => "Credit", 115 => "Src", 116 => "Copyright String", 120 => "Caption", 121 => "Local Caption", 122 => "Caption Writer",
        >= 200 and <= 219 => $"Custom Field {set - 199}", _ => null,
    };
}
