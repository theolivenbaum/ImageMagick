using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>Format lookup plus file and memory entry points (constitute.c).</summary>
public static class ImageFile
{
    private static readonly List<IImageCoder> Coders = Build();

    /// <summary>Formats that hold one image, so that a list is written to several files.</summary>
    private static readonly FrozenSet<string> SingleImage = FrozenSet.ToFrozenSet(
        ["BMP", "BMP2", "BMP3", "CUR", "DIB", "FARBFELD", "FF", "GIF87", "GROUP4", "ICB", "ICODIB", "ICON", "J2C", "J2K", "JNG", "JP2", "JPC", "JPE",
            "JPEG", "JPG", "JPM", "JPS", "JPT", "MAP", "MONO", "MPR", "MPRI", "NULL", "PAL", "PCX", "PICON", "PJPEG", "PM", "PNG", "PNG00", "PNG24", "PNG32",
            "PNG48", "PNG64", "PNG8", "QOI", "TGA", "VDA", "VST", "WBMP", "XBM", "XPM", "XWD", "YUV"], StringComparer.OrdinalIgnoreCase);

    private static List<IImageCoder> Build()
    {
        List<IImageCoder> l = [];
        BuiltinCoders.RegisterAll(l);
        return l;
    }

    public static IEnumerable<string> SupportedFormats => Coders.SelectMany(c => c.Formats);

    public static IImageCoder? Find(string format)
        => Coders.Find(c => c.Formats.Contains(format, StringComparer.OrdinalIgnoreCase));

    private static IImageCoder? Sniff(ReadOnlySpan<byte> data)
    {
        data = data[..Math.Min(data.Length, 512)];
        foreach (IImageCoder c in Coders) if (c.Matches(data)) return c;
        return null;
    }

    public static List<Image> Read(ReadOnlyMemory<byte> data, string? format = null, MagickSettings? settings = null)
    {
        IImageCoder? coder = format is null ? Sniff(data.Span) : Find(format);
        if (coder is null) throw new MagickException($"no decode delegate for this image format `{format ?? ""}'");
        format = (format ?? coder.Name(data.Span)).ToUpperInvariant();
        settings ??= new();
        List<Image> images = coder.Read(data, format, settings);
        for (int i = 0; i < images.Count; i++)
        {
            ImageAttributes a = images[i].Attributes;
            if (a.Format.Length == 0) a.Format = format;
            Finish(images[i], settings, "", i == images.Count - 1 ? data.Length : 0);
        }
        return images;
    }

    /// <summary>What ReadImage() does with every image that a coder returns.</summary>
    private static void Finish(Image image, MagickSettings settings, string source, long size)
    {
        ImageAttributes a = image.Attributes;
        a.SourceName = source;
        a.FileSize = size;
        (a.SourceWidth, a.SourceHeight) = (image.Width, image.Height);
        Rect page = a.Page;
        // -page is for images that say nothing about their canvas; an unset canvas is the image itself.
        if (page == default && settings.Page is { } geometry) PageGeometry.Apply(geometry, ref page);
        if (page.Width == 0) page.Width = image.Width;
        if (page.Height == 0) page.Height = image.Height;
        a.Page = page;
    }

    /// <summary>
    /// Reads "path", "FORMAT:path", or a pseudo image such as "xc:red". A modifier in brackets selects images ("[0]",
    /// "[1-3,-1]"), a region ("[64x64+8+8]") or a size ("[50%]"). With a "%d" in the name the numbers select files.
    /// </summary>
    public static List<Image> ReadFile(string spec, MagickSettings? settings = null)
    {
        settings ??= new();
        PathParts parts = new(spec);
        (string? format, string path) = SplitPrefix(parts.Modifier.Length == 0 ? spec : spec[..^(parts.Modifier.Length + 2)]);
        string? scenes = PathParts.IsSceneList(parts.Modifier) ? parts.Modifier : null;
        string? extract = scenes is null && parts.Modifier.Length > 0 ? parts.Modifier : settings.Option("extract");
        List<Image> images = [];
        if (scenes is not null && PropertyText.FileName(path, 0) != path)
        {
            int[] numbers = [.. PathParts.Scenes(scenes, int.MaxValue)];
            if (numbers.Length == 0) return images;
            for (int n = numbers.Min(), last = numbers.Max(); n <= last; n++)
            {
                string file = PropertyText.FileName(path, n);
                try { images.AddRange(ReadOne(file, format, null, extract, format is null ? file : $"{format}:{file}", settings)); }
                // The other files are read, too.
                catch (MagickException e) when (e is not UsageException) { settings.Session.Error(e.Message); }
            }
            return images;
        }
        return ReadOne(path, format, scenes, extract, spec, settings);
    }

    private static List<Image> ReadOne(string path, string? format, string? scenes, string? extract, string spec, MagickSettings settings)
    {
        List<Image> images;
        IImageCoder? coder = format is null ? null : Find(format);
        long size = 0;
        if (IsRegistry(format))
        {
            if (!settings.Session.Images.TryGetValue(path, out List<Image>? stored)) throw new MagickException($"unable to open file `{path}'");
            images = stored.ConvertAll(static i => i.Clone());
            settings.ApplyTo(images[0]);
        }
        else if (coder is IPseudoCoder pseudo)
        {
            if (format is "XC" or "CANVAS" && path.Length > 0 && settings.Session.CollectsErrors && !ColorParser.TryParse(path, out _, out string rejected))
            {
                // Only a warning; the image is missing afterwards.
                settings.Session.Warn($"unrecognized color `{rejected}'");
                return [];
            }
            MagickSettings sized = settings;
            Rect area = default;
            // "xc:red[8x8+2+2]" is not a crop: the image is made in that size.
            if (extract is not null && (Geometry.ParseRect(extract, ref area) & (GeometryFlags.X | GeometryFlags.Y)) != 0)
                (sized = settings.Clone()).Size = $"{area.Width}x{area.Height}";
            images = pseudo.Read(path, format!, sized);
            if (settings.Depth is { } depth) foreach (Image i in images) i.Attributes.Depth = depth;
        }
        else
        {
            byte[] data = path == "-" ? ReadStandardInput() : ReadBytes(path);
            size = data.Length;
            if (format is null && Sniff(data) is null && Extension(path) is { } e && Find(e) is not null) format = e;
            images = Read(data, format, settings);
        }
        if (scenes is not null && images.Count != 1)
        {
            List<Image> all = images;
            int step = settings.Option("frames:step") is { } s ? Math.Max(Math.Abs(OptionParser.Integer(s)), 1) : 1;
            images = [.. PathParts.Scenes(scenes, all.Count, step).Select(k => all[k].Clone())];
            foreach (Image i in all) i.Dispose();
            if (images.Count == 0) throw new MagickException($"no images found for '{spec}'");
        }
        foreach (Image image in images)
        {
            ImageAttributes a = image.Attributes;
            // Only the last image of a sequence knows the size of the file.
            Finish(image, settings, spec, a.FileSize);
            if (!IsRegistry(format)) a.FileName = path;
            settings.ApplyToNew(image);
            foreach (string key in (ReadOnlySpan<string>)["caption", "comment", "label"])
                if (settings.Option(key) is { } text) a.Properties[key] = PropertyText.Interpret(text, image, settings, images);
            if (extract is not null) Extract(image, extract);
            if (size > 0 && path != "-") SetDates(a, path);
        }
        return images;
    }

    /// <summary>"[WxH+X+Y]" crops and "[WxH]" resizes.</summary>
    private static void Extract(Image image, string geometry)
    {
        Rect r = new(0, 0, image.Width, image.Height);
        GeometryFlags f = Geometry.ParseRect(geometry, ref r);
        if (r.Width == image.Width && r.Height == image.Height) return;
        if ((f & (GeometryFlags.X | GeometryFlags.Y)) != 0) Transform.Crop(image, r);
        else if ((f & (GeometryFlags.Width | GeometryFlags.Height)) != 0)
        {
            ImageGeometry.ParseRegion(image, geometry, out r);
            if (r.Width != 0 && r.Height != 0) Resize.Apply(image, r.Width, r.Height, image.Attributes.Filter);
        }
    }

    private static void SetDates(ImageAttributes a, string path)
    {
        FileInfo info = new(path);
        a.Properties["date:timestamp"] = Format(DateTime.UtcNow);
        a.Properties["date:modify"] = a.Properties["date:create"] = Format(info.LastWriteTimeUtc);

        static string Format(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
    }

    private static byte[] ReadBytes(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // What looks like a format that nobody reads.
            if (path.IndexOf(':') is > 1 and int colon && !path.AsSpan(0, colon).ContainsAnyExcept(PrefixCharacters))
                throw new MagickException($"no decode delegate for this image format `{path}'");
            throw new MagickException(CannotOpen(path, e));
        }
    }

    private static string CannotOpen(string path, Exception e) => $"unable to open image '{path}': " + e switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        UnauthorizedAccessException => Directory.Exists(path) ? "Is a directory" : "Permission denied",
        _ => e.Message,
    };

    private static byte[] ReadStandardInput()
    {
        using MemoryStream m = new();
        using Stream input = Console.OpenStandardInput();
        input.CopyTo(m);
        return m.ToArray();
    }

    public static void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings? settings = null)
    {
        IImageCoder? coder = Find(format);
        if (coder is not { CanWrite: true }) throw new MagickException($"no encode delegate for this image format `{format}'");
        coder.Write(images, output, format.ToUpperInvariant(), settings ?? new());
    }

    /// <summary>
    /// Writes to "path", "FORMAT:path", "-", "info:", "null:" or "mpr:NAME". A list goes to several files when the format
    /// holds one image, after +adjoin, or when the name has a scene number ("out-%03d.png").
    /// </summary>
    public static void WriteFile(IReadOnlyList<Image> images, string spec, MagickSettings? settings = null)
    {
        settings ??= new();
        (string? prefix, string path) = SplitPrefix(spec);
        if (images.Count == 0) throw new MagickException($"no images for write '{spec}'");
        string format = prefix ?? (Extension(path) is { } e && Writes(e) ? e.ToUpperInvariant() : images[0].Attributes.FormatName);
        if (!Writes(format))
        {
            settings.Session.Warn($"no encode delegate for this image format `{format}'");
            throw new MagickException($"no encode delegate for this image format `{format}'");
        }
        if (format == "NULL") return;
        bool stored = IsRegistry(format);

        int[] scenes = [.. images.Select(static i => i.Attributes.Scene)];
        for (int i = 1; i < scenes.Length; i++)
        {
            if (scenes[i - 1] < scenes[i]) continue;
            for (int k = 1; k < scenes.Length; k++) scenes[k] = scenes[0] + k;
            break;
        }
        // The registry always takes the whole list.
        bool adjoin = stored || settings.Option("adjoin") != "false" && !SingleImage.Contains(format);
        if (adjoin && !stored && images.Count > 1 && PropertyText.FileName(path, scenes[0]) is { } first && first != path && !first.Contains('%')) adjoin = false;

        settings = settings.Clone();
        for (int i = 0; i < images.Count; i++)
        {
            string name = path;
            if (!stored && (!adjoin || path.Contains('%')))
            {
                name = PropertyText.FileName(path, scenes[i], images[i], settings);
                if (name == path && images.Count > 1)
                {
                    PathParts parts = new(path);
                    name = $"{parts.Root}-{scenes[i]}" + (parts.Extension.Length > 0 ? "." + parts.Extension : "");
                }
            }
            settings.OutputName = name;
            WriteOne(images, adjoin ? 0 : i, adjoin ? images.Count : 1, scenes, name, spec, format, settings);
            if (adjoin) return;
        }
    }

    private static void WriteOne(IReadOnlyList<Image> all, int first, int count, int[] scenes, string name, string spec, string format, MagickSettings settings)
    {
        List<Image> images = [];
        try
        {
            for (int i = first; i < first + count; i++)
            {
                images.Add(all[i].Clone());
                images[^1].Attributes.Scene = scenes[i];
            }
            if (IsRegistry(format))
            {
                if (settings.Session.Images.Remove(name, out List<Image>? old)) foreach (Image i in old) i.Dispose();
                settings.Session.Images[name] = images;
                images = [];
                return;
            }
            using PooledBufferWriter w = new();
            if (format == "INFO") Encoding.UTF8.GetBytes(Describe(images, all.Count, name, spec, settings), w);
            else Write(images, w, format, settings);
            if (name is "" or "-")
            {
                settings.StandardOutput.Write(w.WrittenSpan);
                settings.StandardOutput.Flush();
                return;
            }
            try
            {
                using FileStream f = File.Create(name);
                f.Write(w.WrittenSpan);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new MagickException(CannotOpen(name, e)); }
        }
        finally { foreach (Image i in images) i.Dispose(); }
    }

    /// <summary>info: writes one line per image, or the text of -format.</summary>
    private static string Describe(List<Image> images, int total, string name, string spec, MagickSettings settings)
    {
        StringBuilder b = new();
        foreach (Image image in images)
        {
            ImageAttributes a = image.Attributes;
            if (settings.Option("format") is { } format)
            {
                // The original resolves the output name for the first image only.
                a.FileName = b.Length == 0 && image == images[0] ? name : spec;
                b.Append(PropertyText.Interpret(format, image, settings, images));
                continue;
            }
            a.FileName = a.SourceName;
            (a.SourceWidth, a.SourceHeight) = (image.Width, image.Height);
            b.Append(Identify(image, total, settings));
        }
        return b.ToString();
    }

    internal static string Identify(Image image, int total, MagickSettings settings)
        => settings.Option("verbose") == "true" ? throw new MagickException("the detailed description of -verbose is not supported yet")
            : PropertyText.Identify(image, total == 1, settings.Precision) + "0.000u 0:00.000\n";

    private static bool IsRegistry(string? format) => format is "MPR" or "MPRI";

    private static bool Writes(string format) => format.ToUpperInvariant() is "INFO" or "NULL" or "MPR" or "MPRI" || Find(format) is { CanWrite: true };

    private static string? Extension(string path) => new PathParts(path).Extension is { Length: > 0 } e ? e : null;

    private static (string? Prefix, string Path) SplitPrefix(string spec)
    {
        int colon = spec.IndexOf(':');
        // A single letter before ':' is a drive, not a format.
        if (colon <= 1 || spec.AsSpan(0, colon).ContainsAnyExcept(PrefixCharacters)) return (null, spec);
        string prefix = spec[..colon].ToUpperInvariant();
        return prefix is "INFO" or "MPR" or "MPRI" || Find(prefix) is not null ? (prefix, spec[(colon + 1)..]) : (null, spec);
    }

    private static readonly SearchValues<char> PrefixCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");
}
