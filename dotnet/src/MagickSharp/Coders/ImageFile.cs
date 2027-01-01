using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using MagickSharp.Coders.Lossy;
using MagickSharp.Coders.Metadata;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>Format lookup plus file and memory entry points (constitute.c).</summary>
public static partial class ImageFile
{
    private static readonly List<IImageCoder> Coders = Build();

    /// <summary>Formats that hold one image, so that a list is written to several files.</summary>
    private static readonly FrozenSet<string> SingleImage = FrozenSet.ToFrozenSet(
        ["AI", "ART", "BIE", "BMP", "BMP2", "BMP3", "CIN", "CUR", "DIB", "DPX", "EPDF", "EPI", "EPS", "EPS2", "EPSF", "EPSI", "EPT", "EPT2", "EPT3",
            "EXR", "FARBFELD", "FF", "FL32",
            "GIF87", "GROUP4", "HRZ", "ICB", "ICODIB", "ICON", "J2C", "J2K", "JBG", "JBIG", "JNG", "JP2", "JPC", "JPE", "JPEG",
            "JPG", "JPM", "JPS", "JPT", "MAP", "MONO", "MPR", "MPRI", "NULL", "OTB", "PAL", "PCD", "PCDS", "PCT", "PCX", "PICON",
            "PICT", "PJPEG", "PM", "PNG", "PNG00", "PNG24", "PNG32", "PNG48", "PNG64", "PNG8", "QOI", "RGF", "RLA", "RLE", "SCR", "SIX", "SIXEL", "TGA",
            "UYVY", "VDA", "VICAR", "VST", "WBMP", "XBM", "XPM", "XPS", "XWD", "YUV"], StringComparer.OrdinalIgnoreCase);

    private static List<IImageCoder> Build()
    {
        List<IImageCoder> l = [];
        BuiltinCoders.RegisterAll(l);
        return l;
    }

    public static IEnumerable<string> SupportedFormats => Coders.SelectMany(c => c.Formats);

    private static readonly FrozenSet<string> WriteOnly = FrozenSet.ToFrozenSet(
        ["ASHLAR", "BRF", "CIP", "EPS2", "EPS3", "HISTOGRAM", "HTM", "HTML", "INFO", "ISOBRL", "ISOBRL6", "JSON", "KERNEL", "MATTE", "PS2",
            "PS3", "SHTML", "SPARSE-COLOR", "THUMBNAIL", "UBRL", "UBRL6", "UIL", "YAML"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Formats whose readers conclude the type of the image from the layout of the samples (SetQuantumImageType).</summary>
    private static readonly FrozenSet<string> TypedByLayout = FrozenSet.ToFrozenSet(
        ["ART", "BGR", "BGRA", "BGRO", "CMYK", "CMYKA", "FARBFELD", "FF", "FL32", "GRAYA", "IPL", "PFM", "PHM", "RGB", "RGBA", "RGBO", "YCBCR", "YCBCRA"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a format can be read, can be written, and holds several images.</summary>
    internal static (bool Reads, bool Writes, bool Several) Abilities(string format) => format.ToUpperInvariant() switch
    {
        // Without the codec of MagickSharp.Hevc; HEIF files with AV1 images can still be read.
        "HEIC" when Heif.HeifCodecs.ForBrand("heic") is null => (false, false, false),
        "HEIF" when Heif.HeifCodecs.ForBrand("heic") is null => (true, false, false),
        _ => (!WriteOnly.Contains(format), Writes(format), !SingleImage.Contains(format)),
    };

    public static IImageCoder? Find(string format)
        => Coders.Find(c => c.Formats.Contains(format, StringComparer.OrdinalIgnoreCase));

    internal static IImageCoder? Sniff(ReadOnlySpan<byte> data)
    {
        data = data[..Math.Min(data.Length, 512)];
        foreach (IImageCoder c in Coders) if (c.Matches(data)) return c;
        return null;
    }

    /// <summary>Decodes a file in memory. Without a format it is told by the data.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static List<Image> Read(ReadOnlyMemory<byte> data, string? format = null, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        Cancellation.Check();
        IImageCoder? coder = format is null ? Sniff(data.Span) : Find(format);
        if (coder is null) throw new MagickException($"no decode delegate for this image format `{format ?? ""}'");
        format = (format ?? coder.Name(data.Span)).ToUpperInvariant();
        settings ??= new();
        List<Image> images = coder.Read(data, format, settings);
        for (int i = 0; i < images.Count; i++)
        {
            ImageAttributes a = images[i].Attributes;
            if (a.Format.Length == 0) a.Format = format;
            // These say nothing about the depth, so -depth does.
            if (settings.Depth is { } depth && coder is (Formats.ExrCoder or Formats.HdrCoder or Formats.SixelCoder or Formats.WbmpCoder or Formats.PalmCoder)) a.Depth = depth;
            if (a.Type == ImageType.Undefined && TypedByLayout.Contains(a.Format))
                a.Type = images[i].Colorspace == Colorspace.CMYK ? ImageType.ColorSeparation : !images[i].IsGray ? ImageType.TrueColor
                    : a.Depth == 1 ? ImageType.Bilevel : ImageType.Grayscale;
            MetadataSync.AfterRead(images[i], settings);
            // The original opens a multi-picture file once for every picture.
            int first = coder switch { Lossy.WebPCoder or Lossy.TiffCoder or Formats.PsdCoder => 0, Formats.MatCoder => -1, _ => images.Count - 1 };
            Finish(images[i], settings, settings.Option("extract"), "", coder is MpoCoder || a.Artifacts.ContainsKey("tiff:has-layers") || i == first ? data.Length : 0);
        }
        return images;
    }

    /// <summary>What ReadImage() does with every image that a coder returns.</summary>
    private static void Finish(Image image, MagickSettings settings, string? extract, string source, long size)
    {
        ImageAttributes a = image.Attributes;
        a.SourceName = source;
        a.FileSize = a.IsDetached ? 0 : size;
        (a.SourceWidth, a.SourceHeight) = (image.Width, image.Height);
        Rect page = a.Page;
        // -page is for images that say nothing about their canvas; an unset canvas is the image itself.
        if (page is { Width: 0, Height: 0 } && (page is { X: 0, Y: 0 } || a.HasOwnOffset) && settings.Page is { } geometry)
        {
            // What the geometry leaves out is that of a region to be extracted.
            Rect area = default;
            if (extract is not null && (Geometry.ParseRect(extract, ref area) & (GeometryFlags.X | GeometryFlags.Y)) != 0) page = area;
            PageGeometry.Apply(geometry, ref page);
            if (a.HasOwnOffset) page = page with { X = a.Page.X, Y = a.Page.Y };
        }
        if (page.Width == 0) page.Width = image.Width;
        if (page.Height == 0) page.Height = image.Height;
        a.Page = page;
    }

    /// <summary>
    /// Reads "path", "FORMAT:path", or a pseudo image such as "xc:red". A modifier in brackets selects images ("[0]",
    /// "[1-3,-1]"), a region ("[64x64+8+8]") or a size ("[50%]"). With a "%d" in the name the numbers select files.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static List<Image> ReadFile(string spec, MagickSettings? settings = null, CancellationToken cancellationToken = default)
        => ReadFile(spec, settings, null, cancellationToken);

    /// <param name="loaded">A file that is in memory already.</param>
    private static List<Image> ReadFile(string spec, MagickSettings? settings, LoadedFile? loaded, CancellationToken cancellationToken)
    {
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        Cancellation.Check();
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
                try { images.AddRange(ReadOne(file, format, null, extract, format is null ? file : $"{format}:{file}", settings, null)); }
                // The other files are read, too.
                catch (MagickException e) when (e is not UsageException) { settings.Session.Error(e.Message); }
            }
            return images;
        }
        return ReadOne(path, format, scenes, extract, spec, settings, loaded);
    }

    private static List<Image> ReadOne(string path, string? format, string? scenes, string? extract, string spec, MagickSettings settings, LoadedFile? loaded)
    {
        List<Image> images;
        IImageCoder? coder = format is null ? null : Find(format);
        // Coders that read a file of the program.
        bool pseudoFile = coder is BuiltInCoder || coder is PatternCoder && settings.Size is null;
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
            if (scenes is not null && PathParts.SceneRange(scenes) is { } wanted) (sized = sized.Clone()).FirstScene = wanted.First;
            // A built-in file is extracted from twice: when it is read within, and below.
            if (extract is not null && pseudoFile && settings.Option("extract") != extract) (sized = sized.Clone()).Options["extract"] = extract;
            images = pseudo.Read(path, format!, sized);
            if (extract is not null && pseudoFile)
                foreach (Image i in images) Extract(i, extract);
            foreach (Image i in images) i.Attributes.IsGenerated = i.Attributes.FileSize == 0;
            if (settings.Depth is { } depth && !pseudoFile) foreach (Image i in images) i.Attributes.Depth = depth;
        }
        else
        {
            // The original drops a prefix that is no format when the name ends in one: it looks for "a.gif" with "foo:a.gif".
            if (format is null && LooksPrefixed(path, out int colon) && !File.Exists(path) && Extension(path[(colon + 1)..]) is { } real && Find(real) is not null
                && !IsRemote(path[..colon])) path = path[(colon + 1)..];
            byte[]? rented = null;
            MagickSettings reader = settings;
            string[]? partitions = RawPartitions.Names(format ?? Extension(path)?.ToUpperInvariant(), path, settings);
            ReadOnlyMemory<byte> data = loaded is not null && partitions is null && loaded.Path == path ? loaded.Data
                : partitions is not null ? RawPartitions.Read(partitions, (format ?? Extension(path))!.ToUpperInvariant(), settings, out reader)
                : (coder ?? (Extension(path) is { } x ? Find(x) : null)) is { CopiesData: true } && TryRent(path, out rented, out int length) ? rented.AsMemory(0, length)
                // Without a name the original makes an empty file for itself.
                : path.Length == 0 ? default
                : path == "-" ? ReadStandardInput() : ReadBytes(path, format ?? Extension(path) ?? "", settings.Session);
            size = data.Length;
            if (format is null && Extension(path) is { } e && Find(e) is { } named && Sniff(data.Span) is var sniffed
                && (sniffed is null || named is MpoCoder && sniffed is JpegCoder || sniffed == named && named.TrustsExtension(e.ToUpperInvariant(), data.Span))) format = e;
            if (scenes is not null && PathParts.SceneRange(scenes) is { } range)
            {
                reader = reader.Clone();
                reader.FirstScene = range.First;
                reader.SceneCount = range.Count;
            }
            if (extract is not null && settings.Option("extract") != extract) (reader = reader.Clone()).Options["extract"] = extract;
            // Coders do not know the name of the file, but some messages of the original contain it.
            string? outer = settings.Session.FileName;
            settings.Session.FileName = path;
            try { images = Read(data, format, reader); }
            catch (MagickException error) when (error.Message.EndsWith(Session.NoName, StringComparison.Ordinal)) { throw new MagickException($"{error.Message[..^1]}{path}'"); }
            finally { settings.Session.FileName = outer; }
            // After an error it is left to the collector: something may still work on it.
            if (rented is not null && (format is null ? Sniff(rented.AsSpan(0, (int)size)) : Find(format)) is { CopiesData: true }) ArrayPool<byte>.Shared.Return(rented);
        }
        if (images.Count == 0 && settings.Session.CollectsErrors) return images;
        if (scenes is not null && images.Count != 1)
        {
            List<Image> all = images;
            int step = settings.Option("frames:step") is { } s ? Math.Max(Math.Abs(OptionParser.Integer(s)), 1) : 1;
            images = [.. PathParts.Scenes(scenes, all.Count, step, n => throw new MagickException($"invalid image index {n} `{path}'")).Select(k => all[k].Clone())];
            foreach (Image i in all) i.Dispose();
            if (images.Count == 0) throw new MagickException($"no images found for '{spec}'");
        }
        long whole = pseudoFile && extract is not null ? 0 : images.Select(static i => i.Attributes.FileSize).DefaultIfEmpty().Max();
        foreach (Image image in images)
        {
            ImageAttributes a = image.Attributes;
            // Only the last image of a sequence knows the size of the file.
            Finish(image, settings, extract, spec, a.FileSize);
            if (!IsRegistry(format)) a.FileName = BuiltInCoder.NameOf(format, path);
            if (scenes is null || images.Count == 1) a.OpenSize = whole;
            SetTexts(image, settings, images, whole, pseudoFile);
            // Text has no canvas.
            if (format?.ToUpperInvariant() == "TEXT") a.Page = default;
            settings.ApplyToNew(image);
            if (Metadata.XmpProfile.Validate(a, settings, path)) MetadataSync.Load(image, "xmp:*", settings.Session);
            if (extract is not null) Extract(image, extract);
            SetDates(a, size > 0 && path != "-" && !a.IsDetached ? path : null);
            Rect tile = default;
            if (settings.Size is { } canvas) PageGeometry.Apply(canvas, ref tile);
            a.TileGeometry = new(0, 0, tile.Width, tile.Height);
            FormatInfo? info = FormatInfo.Find(format ?? a.FormatName);
            if (settings.Option("endian") is { } endian) a.Endian = endian.ToUpperInvariant();
            else if (info is { HasEndian: true, IsRaw: true } && a.Endian == "Undefined") a.Endian = "LSB";
            image.IsTainted = false;
            if (!settings.IsVerbose) continue;
            if (coder is BuiltInCoder || format == "PATTERN" && a.FormatName != "PATTERN")
            {
                // The original says it twice: also when it decodes the file within.
                Announce(image, format == "PATTERN" ? path : BuiltInCoder.NameOf(format, path).ToUpperInvariant(), images.Count, settings);
            }
            settings.Session.Log?.Invoke(Line(image, images.Count, settings));
        }
        return images;
    }

    private static readonly string[] Texts = ["caption", "comment", "label"];

    /// <summary>
    /// Interprets -caption, -comment and -label. The original does so as soon as the file is decoded: what the file does not
    /// state has the value of the settings already, and the file is still open.
    /// </summary>
    private static void SetTexts(Image image, MagickSettings settings, List<Image> images, long size, bool builtIn)
    {
        if (!Array.Exists(Texts, key => settings.Option(key) is not null)) return;
        ImageAttributes own = image.Attributes;
        using Image open = image.Clone();
        MagickSettings early = settings.Clone();
        (early.PendingPage, early.VirtualPixel) = (null, null);
        if (own.ResolutionX != 0) (early.Density, early.Units) = (null, null);
        if (own.Units != ResolutionUnits.Undefined) (early.Density, early.Units) = (own.Format == "TIFF" ? early.Density : null, null);
        early.ApplyTo(open);
        ImageAttributes a = open.Attributes;
        (a.OpenSize, a.FileSize) = (size, images.Max(static i => i.Attributes.FileSize));
        if (settings.Option("scene") is not null && !own.IsGenerated)
            a.Scene = own.Format != "MIFF" ? a.Scene + own.Scene : own.Scene != 0 ? own.Scene : a.Scene;
        if (own.Quality != 0) a.Quality = own.Quality;
        a.Compression = own.Compression ?? a.Compression;
        if (own.Interlace != Interlace.None || own.Format is "GIF" or "PNG" or "JPEG" or "JPG") a.Interlace = own.Interlace;
        if (own.Orientation != Orientation.Undefined) a.Orientation = own.Orientation;
        if (own.Format != "GIF" || builtIn) settings.ApplyToNew(open);
        List<Image> list = images.ConvertAll(i => ReferenceEquals(i, image) ? open : i);
        foreach (string key in Texts)
            if (settings.Option(key) is { } text) own.Properties[key] = open.Attributes.Properties[key] = PropertyText.Interpret(text, open, settings, list);
    }

    /// <summary>With -verbose, the line about a file that is part of the program.</summary>
    internal static void Announce(Image image, string name, int count, MagickSettings settings)
    {
        ImageAttributes a = image.Attributes;
        (string source, string file) = (a.SourceName, a.FileName);
        (a.SourceName, a.FileName) = ($"{a.FormatName}:{name}", name);
        settings.Session.Log?.Invoke(Line(image, count, settings));
        (a.SourceName, a.FileName) = (source, file);
    }

    /// <summary>"[WxH+X+Y]" crops and "[WxH]" resizes.</summary>
    private static void Extract(Image image, string geometry)
    {
        Image[] planes = [.. Enumerable.Range(0, image.MetaChannels).Select(m => image.MetaPlane(m, withAlpha: true))];
        ExtractPixels(image, geometry);
        for (int m = 0; m < planes.Length; m++)
        {
            ExtractPixels(planes[m], geometry);
            image.SetMetaPlane(m, planes[m]);
            planes[m].Dispose();
        }
    }

    private static void ExtractPixels(Image image, string geometry)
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

    private static void SetDates(ImageAttributes a, string? path)
    {
        string now = Format(DateTime.UtcNow);
        a.Properties["date:timestamp"] = a.Properties["date:modify"] = a.Properties["date:create"] = now;
        if (path is null) return;
        FileInfo info = new(path);
        if (!OperatingSystem.IsWindows() && info.Exists) a.FileMode = (int)File.GetUnixFileMode(path) & 0x1ff;
        a.Properties["date:modify"] = a.Properties["date:create"] = Format(info.LastWriteTimeUtc);

        static string Format(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
    }

    /// <param name="path">The file.</param>
    /// <param name="format">What the name of the file says about its format; null if that does not matter.</param>
    /// <param name="session">Takes a first message where the original has two.</param>
    internal static byte[] ReadBytes(string path, string? format = null, Session? session = null)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Without a format there is no coder that would open the file.
            bool folder = Directory.Exists(path);
            if (format is not null && !File.Exists(path) && Find(format) is null && FormatInfo.Find(format) is null)
                throw new MagickException($"no decode delegate for this image format `{path}'");
            // A folder can be opened, but holds nothing to read.
            if (format is not null && folder) return [];
            if (format == "MSL" && session is { CollectsErrors: true })
            {
                session.Error(CannotOpen(path, e));
                throw new MagickException(CannotOpen(path, e).Replace("open image", "open file", StringComparison.Ordinal));
            }
            // Nothing is loaded from the network.
            if (LooksPrefixed(path, out int colon) && IsRemote(path[..colon]))
                throw new MagickException($"no decode delegate for this image format `{path}'");
            throw new MagickException(CannotOpen(path, e));
        }
    }

    /// <summary>Reads a file into a buffer of the pool. Whatever is wrong with the file is left to <see cref="ReadBytes"/>.</summary>
    private static bool TryRent(string path, [NotNullWhen(true)] out byte[]? data, out int length)
    {
        (data, length) = (null, 0);
        if (path == "-") return false;
        try
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            if (!file.CanSeek || file.Length is <= 0 or > int.MaxValue / 2) return false;
            length = (int)file.Length;
            data = ArrayPool<byte>.Shared.Rent(length);
            file.ReadExactly(data, 0, length);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (data is not null) ArrayPool<byte>.Shared.Return(data);
            data = null;
            return false;
        }
    }

    internal static string CannotOpen(string path, Exception e) => $"unable to open image '{path}': {Reason(path, e)}";

    /// <summary>What the C library calls it.</summary>
    internal static string Reason(string path, Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        UnauthorizedAccessException => Directory.Exists(path) ? "Is a directory" : "Permission denied",
        _ => e.Message,
    };

    private static byte[] ReadStandardInput()
    {
        MemoryStream m = new();
        Stream input = Console.OpenStandardInput();
        // Reading a terminal or a pipe cannot be interrupted, only left behind.
        if (Cancellation.Token is { CanBeCanceled: true } token) input.CopyToAsync(m, token).WaitAsync(token).GetAwaiter().GetResult();
        else input.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>Encodes images into memory.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        Cancellation.Check();
        IImageCoder? coder = Find(format);
        if (coder is not { CanWrite: true }) throw new MagickException($"no encode delegate for this image format `{format}'");
        foreach (Image image in images) MetadataSync.BeforeWrite(image);
        coder.Write(images, output, format.ToUpperInvariant(), settings ?? new());
    }

    /// <summary>WriteImage() with the first image of a list: formats of one image leave out the others.</summary>
    internal static void WriteList(IReadOnlyList<Image> images, string spec, MagickSettings settings)
    {
        (string? prefix, string path) = SplitPrefix(spec, writing: true);
        string format = prefix ?? (Extension(path) is { } e && Writes(e) ? e : images[0].Attributes.FormatName);
        bool all = !SingleImage.Contains(format) && settings.Option("adjoin") != "false";
        if (!all && images.Count > 1 && !path.Contains('%'))
        {
            PathParts parts = new(path);
            spec = $"{(prefix is null ? "" : prefix + ":")}{parts.Root}-{images[0].Attributes.Scene}{(parts.Extension.Length > 0 ? "." + parts.Extension : "")}";
        }
        long size = Write(all ? images : [images[0]], spec, settings, null);
        if (prefix?.ToUpperInvariant() is not ("INFO" or "NULL")) images[0].Attributes.FileSize = size;
    }

    /// <summary>Whether a list goes into one file of this name; <paramref name="image"/> says the format if the name does not.</summary>
    internal static bool Adjoins(Image image, string spec)
    {
        (string? prefix, string path) = SplitPrefix(spec, writing: true);
        return !path.Contains('%') && !SingleImage.Contains(prefix ?? (Extension(path) is { } e && Writes(e) ? e : image.Attributes.FormatName));
    }

    /// <summary>
    /// Writes to "path", "FORMAT:path", "-", "info:", "null:" or "mpr:NAME". A list goes to several files when the format
    /// holds one image, after +adjoin, or when the name has a scene number ("out-%03d.png").
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. A file is opened when its contents are complete and then always
    /// written to the end, so none is left cut off.
    /// </exception>
    public static void WriteFile(IReadOnlyList<Image> images, string spec, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        using IDisposable? scope = Cancellation.Enter(cancellationToken);
        Cancellation.Check();
        Write(images, spec, settings, null);
    }

    /// <param name="files">Takes the files instead of the disk.</param>
    /// <returns>The size of the last file.</returns>
    private static long Write(IReadOnlyList<Image> images, string spec, MagickSettings? settings, List<EncodedFile>? files)
    {
        settings ??= new();
        (string? prefix, string path) = SplitPrefix(spec, writing: true);
        if (images.Count == 0) throw new MagickException($"no images for write '{spec}'");
        string format = prefix ?? (Extension(path) is { } e && Writes(e) ? e.ToUpperInvariant() : images[0].Attributes.FormatName);
        // A format that can only be read is replaced by that of the image, and the file is named as it was asked for.
        string? asked = !Writes(format) ? format : prefix is null && Extension(path) is { } ending && FormatInfo.Find(ending.ToUpperInvariant()) is not null && !Writes(ending) ? ending.ToUpperInvariant() : null;
        if (asked is not null)
        {
            // This would be a file in another format than it says, which the original writes only where it cannot do better.
            if (OnlyOriginalWrites.Contains(asked.ToUpperInvariant())) throw new MagickException($"no encode delegate for this image format `{asked}'");
            settings.Session.Warn($"no encode delegate for this image format `{asked}'");
            format = images[0].Attributes.FormatName;
            if (!Writes(format)) throw new MagickException($"no encode delegate for this image format `{asked}'");
            path = spec;
        }
        bool stored = IsRegistry(format);

        int[] scenes = [.. images.Select(static i => i.Attributes.Scene)];
        for (int i = 1; i < scenes.Length; i++)
        {
            if (scenes[i - 1] < scenes[i]) continue;
            for (int k = 1; k < scenes.Length; k++) scenes[k] = scenes[0] + k;
            break;
        }
        if (format == "NULL")
        {
            if (settings.IsVerbose)
                for (int i = 0; i < images.Count; i++) LogWritten(images[i], images.Count, path, images[i].Attributes.FileSize, settings, scenes[i]);
            return 0;
        }

        // The registry always takes the whole list.
        bool adjoin = stored || settings.Option("adjoin") != "false" && !SingleImage.Contains(format);
        if (adjoin && !stored && images.Count > 1 && PropertyText.FileName(path, scenes[0]) is { } first && first != path && !first.Contains('%')) adjoin = false;

        settings = settings.Clone();
        long size = 0;
        // Each picture of a JPS list is written together with those after it, and only the last one by its number.
        bool stereo = format == "JPS";
        for (int i = 0; i < images.Count; i++)
        {
            string name = path;
            if (!stored && path is not ("" or "-") && (!adjoin || path.Contains('%')))
            {
                name = PropertyText.FileName(path, scenes[i], images[i], settings);
                if (name == path && images.Count > 1 && !(stereo && i < images.Count - 1))
                {
                    PathParts parts = new(path);
                    name = $"{parts.Root}-{scenes[i]}" + (parts.Extension.Length > 0 ? "." + parts.Extension : "");
                }
            }
            settings.OutputName = name;
            size = WriteOne(images, adjoin ? 0 : i, adjoin ? images.Count : stereo ? images.Count - i : 1, scenes, name, spec, format, settings, files);
            if (settings.IsVerbose && format != "INFO") 
            {
                // The original describes PNG files by the name before numbering, and does not know the size
                // of all files but the last with BMP, nor that of a file with several images in some formats.
                bool png = format.StartsWith("PNG", StringComparison.Ordinal), bmp = format.StartsWith("BMP", StringComparison.Ordinal);
                LogWritten(images[i], images.Count, adjoin || png ? path : name, images.Count > 1 && (adjoin ? Streams.Contains(format) : bmp && i < images.Count - 1) ? images[i].Attributes.FileSize : size, settings, scenes[i]);
            }
            if (adjoin) break;
        }
        return size;
    }

    /// <summary>Formats whose coders do not notice the size of what they wrote when there are several images.</summary>
    private static readonly HashSet<string> Streams = ["GIF", "GIF87", "MIFF", "PNM", "PPM", "PGM", "PBM", "PAM", "PFM", "SGI"];

    /// <summary>With -verbose the original describes what it wrote, on the standard output.</summary>
    internal static void LogWritten(Image image, int total, string name, long size, MagickSettings settings, int scene)
    {
        using Image written = image.Clone();
        written.Attributes.Scene = scene;
        written.Attributes.FileName = name;
        // The coders of other formats convert the image to sRGB.
        if (!written.IsGray && new PathParts(name).Extension.ToUpperInvariant() is not ("" or "MIFF" or "TIF" or "TIFF" or "JPG" or "JPEG" or "PSD"))
            ColorspaceTransform.Convert(written, Colorspace.sRGB);
        written.Attributes.FileSize = size;
        if (new PathParts(name).Extension.Equals("miff", StringComparison.OrdinalIgnoreCase))
            written.Attributes.Depth = written.Attributes.Depth <= 8 ? 8 : written.Attributes.Depth <= 16 ? 16 : 32;
        settings.StandardOutput.Write(Encoding.UTF8.GetBytes(Line(written, total, settings)));
    }

    /// <returns>The size of the file.</returns>
    private static long WriteOne(IReadOnlyList<Image> all, int first, int count, int[] scenes, string name, string spec, string format, MagickSettings settings, List<EncodedFile>? files)
    {
        List<Image> images = [];
        PooledBufferWriter? w = null;
        long size;
        try
        {
            for (int i = first; i < first + count; i++)
            {
                images.Add(all[i].Clone());
                images[^1].Attributes.Scene = scenes[i];
                // What was known about the file that was read is lost by opening another one.
                if (!settings.KeepsFileMode) images[^1].Attributes.FileMode = 0;
                if (i == first && FormatInfo.Find(format) is { HasEndian: false }) images[^1].Attributes.Endian = "Undefined";
                else if (settings.Option("endian") is { } endian) images[^1].Attributes.Endian = endian.ToUpperInvariant();
            }
            if (IsRegistry(format))
            {
                if (settings.Session.Images.TryRemove(name, out List<Image>? old)) foreach (Image i in old) i.Dispose();
                settings.Session.Images[name] = images;
                images = [];
                return 0;
            }
            if (RawPartitions.Names(format, name, settings) is { } partitions) return RawPartitions.Write(partitions, images, format, settings);
            w = new();
            if (format == "INFO")
            {
                foreach (Image i in images)
                {
                    MetadataSync.BeforeWrite(i);
                    // "magick" writes copies that are not connected to the file.
                    if (!settings.Session.IsOlder) i.Attributes.OpenSize = 0;
                }
                Encoding.UTF8.GetBytes(Describe(images, all.Count, name, spec, settings), w);
            }
            else
            {
                // Formats made of C source name their variables after the file; others store the name.
                foreach (Image i in images) i.Attributes.FileName = name;
                Write(images, w, format, settings);
            }
            if (name is "" or "-")
            {
                settings.StandardOutput.Write(w.WrittenSpan);
                settings.StandardOutput.Flush();
                return 0;
            }
            Cancellation.Check();
            size = w.WrittenCount;
            if (files is not null)
            {
                files.Add(new(name, format, w));
                w = null;
            }
            else
            {
                try
                {
                    using FileStream f = File.Create(name);
                    f.Write(w.WrittenSpan);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw CannotWrite(name, format, e, settings.Session); }
            }
            return format == "HISTOGRAM" ? all[first].Attributes.FileSize : size;
        }
        finally
        {
            w?.Dispose();
            foreach (Image i in images) i.Dispose();
        }
    }

    private static MagickException CannotWrite(string name, string format, Exception e, Session session)
    {
        // The original knows by itself that it cannot write directories, and gives the reason of an earlier failure.
        string message = Directory.Exists(name) ? $"unable to open image '{name}': Invalid argument" : CannotOpen(name, e);
        if (!format.StartsWith("PNG", StringComparison.Ordinal)) return new(message);
        session.Error(message);
        return new($"WriteBlob Failed `{name}'");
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
            b.Append(Identify(image, images, settings));
        }
        return b.ToString();
    }

    /// <summary>IdentifyImage()</summary>
    internal static string Identify(Image image, IReadOnlyList<Image> list, MagickSettings settings)
        => image.Attributes.Artifacts.TryGetValue("identify:locate", out string? statistic) ? VerboseDescription.Locate(image, statistic, settings.Precision)
            : settings.IsVerbose ? VerboseDescription.Create(image, list, settings) : Line(image, list.Count, settings);

    private static string Line(Image image, int total, MagickSettings settings)
        => PropertyText.Identify(image, total == 1, settings.Precision) + "0.000u 0:00.000\n";

    /// <summary>Formats that the original writes, and this library does not.</summary>
    private static readonly HashSet<string> OnlyOriginalWrites =
    [
        "A", "APNG", "ASE", "ASEPRITE", "ASHLAR", "B", "BAYER", "BAYERA", "BRF", "C", "CAL", "CALS", "CIP", "CLIP", "FAX", "FLV", "FTXT",
        "G", "G3", "G4", "HTM", "HTML", "ICN", "ISOBRL", "ISOBRL6", "K", "KERNEL", "M", "M2V", "M4V", "MASK", "MATTE", "MKV", "MOV", "MP4",
        "MPC", "MPEG", "MPG", "O", "PCL", "PDB", "PGX", "R", "RGF", "SF3", "SHTML", "STRIMG", "THUMBNAIL", "UBRL", "UBRL6", "UIL", "VID",
        "VIPS", "WEBM", "WMV", "WPG", "X", "Y",
    ];

    private static bool IsRegistry(string? format) => format is "MPR" or "MPRI";

    /// <summary>Whether the name of a format is known.</summary>
    internal static bool Knows(string format) => Writes(format) || Find(format) is not null;

    private static bool Writes(string format) => format.ToUpperInvariant() is "INFO" or "NULL" or "MPR" or "MPRI" || Find(format) is { CanWrite: true };

    /// <summary>The extension that may select a format; MVG and MSL need their prefix.</summary>
    private static string? Extension(string path) => new PathParts(path).Extension is { Length: > 0 } e && e.ToUpperInvariant() is not ("MVG" or "MSL") ? e : null;

    private static (string? Prefix, string Path) SplitPrefix(string spec, bool writing = false)
    {
        if (!LooksPrefixed(spec, out int colon)) return (null, spec);
        string prefix = spec[..colon].ToUpperInvariant();
        return prefix is "INFO" or "MPR" or "MPRI" || Find(prefix) is not null || writing && FormatInfo.Find(prefix) is not null ? (prefix, spec[(colon + 1)..]) : (null, spec);
    }

    private static bool IsRemote(string prefix) => prefix.ToUpperInvariant() is "HTTP" or "HTTPS" or "FTP" or "FILE";

    private static bool LooksPrefixed(string spec, out int colon)
    {
        colon = spec.IndexOf(':');
        // A single letter before ':' is a drive, not a format.
        return colon > 1 && !spec.AsSpan(0, colon).ContainsAnyExcept(PrefixCharacters);
    }

    private static readonly SearchValues<char> PrefixCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");
}
