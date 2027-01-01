using System.Buffers;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Documents;

/// <summary>What the readers know about a document before it is rendered (PDFInfo and PSInfo).</summary>
internal abstract class DocumentInfo
{
    /// <summary>The longest text that the original looks at behind a keyword.</summary>
    private const int Lookahead = 257;
    private const int MaxText = 4096;

    public Dictionary<string, string> Properties { get; } = [];
    public Dictionary<string, byte[]> Profiles { get; } = [];
    public bool IsCmyk { get; protected set; }
    public (double X1, double Y1, double X2, double Y2) Bounds { get; protected set; }

    protected void AddSpotColor(string name)
    {
        if (name.Length > 0) Properties[$"pdf:SpotColor-{_spots}"] = name;
        _spots++;
    }

    private int _spots;

    protected static bool At(ReadOnlySpan<byte> data, int position, ReadOnlySpan<byte> keyword)
        => data.Length - position >= keyword.Length && Ascii.EqualsIgnoreCase(data.Slice(position, keyword.Length), keyword);

    /// <summary>Case matters to sscanf(), so its keywords are compared again.</summary>
    protected static bool Scans(ReadOnlySpan<byte> data, int position, ReadOnlySpan<byte> keyword) => data[position..].StartsWith(keyword);

    /// <summary>Numbers as sscanf("%lf %lf ...") reads them; returns how many there are.</summary>
    protected static int Numbers(ReadOnlySpan<byte> data, int position, Span<double> values)
    {
        ReadOnlySpan<byte> bytes = data[position..Math.Min(data.Length, position + Lookahead)];
        Span<char> text = stackalloc char[Lookahead];
        text = text[..Encoding.Latin1.GetChars(bytes, text)];
        int at = 0, count = 0;
        for (; count < values.Length; count++)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            int start = at;
            double value = Geometry.ReadDouble(text, ref at);
            if (at == start) break;
            values[count] = value;
        }
        return count;
    }

    /// <summary>The text up to a line end.</summary>
    protected static string Line(ReadOnlySpan<byte> data, ref int position)
    {
        ReadOnlySpan<byte> rest = data[position..];
        rest = rest[..Math.Min(rest.Length, MaxText - 1)];
        int end = rest.IndexOfAny((byte)'\r', (byte)'\n');
        if (end >= 0) rest = rest[..end];
        position += rest.Length;
        return Encoding.UTF8.GetString(rest);
    }

    /// <summary>ReadGhostScriptXMPProfile(), behind a "&lt;" at <paramref name="position"/> - 1.</summary>
    protected void ReadXmp(ReadOnlySpan<byte> data, ref int position)
    {
        if (!At(data, position, "?xpacket begin="u8)) return;
        int start = position - 1, end = position;
        while (++end < data.Length && !At(data, end, "<?xpacket end="u8)) { }
        end++;
        while (end < data.Length && data[end] != '>') end++;
        position = Math.Min(end + 1, data.Length);
        Profiles["xmp"] = data[start..position].ToArray();
    }

    protected bool IsLarger((double X1, double Y1, double X2, double Y2) box)
        => Math.Abs(box.X2 - box.X1) > Math.Abs(Bounds.X2 - Bounds.X1) && Math.Abs(box.Y2 - box.Y1) > Math.Abs(Bounds.Y2 - Bounds.Y1);
}

/// <summary>ReadPDFInfo(): looks for keywords in the bytes of the file, without parsing it.</summary>
internal sealed class PdfInfo : DocumentInfo
{
    public double Angle { get; private set; }

    public PdfInfo(ReadOnlySpan<byte> data, DocumentBox wanted, bool cmyk, bool wantsBounds)
    {
        IsCmyk = cmyk;
        ReadOnlySpan<byte> boxName = wanted switch { DocumentBox.Crop => "CropBox"u8, DocumentBox.Trim => "TrimBox"u8, _ => "MediaBox"u8 };
        string version = "";
        int percents = 0;
        Span<double> numbers = stackalloc double[4];
        (double X1, double Y1, double X2, double Y2) box = default;
        for (int i = 0; i < data.Length;)
        {
            // The common case: nothing starts here.
            int skip = data[i..].IndexOfAny((byte)'%', (byte)'<', (byte)'/');
            if (skip != 0)
            {
                percents = 0;
                if (skip < 0) break;
                i += skip;
            }
            byte c = data[i++];
            if (c == '%')
            {
                if (version.Length == 0)
                {
                    version = Line(data, ref i);
                    if (i == data.Length) break;
                    i++;
                }
                if (++percents != 2) continue;
                percents = 0;
            }
            else
            {
                percents = 0;
                if (c == '<')
                {
                    ReadXmp(data, ref i);
                    continue;
                }
            }
            if (Scans(data, i, "Rotate"u8) && Numbers(data, i + 6, numbers[..1]) == 1) Angle = numbers[0];
            if (!IsCmyk && (At(data, i, "DefaultCMYK"u8) || At(data, i, "DeviceCMYK"u8) || At(data, i, "CMYKProcessColor"u8)))
            {
                IsCmyk = true;
                continue;
            }
            if (At(data, i, "Separation"u8))
            {
                int start = Math.Min(i + 11, data.Length), end = start;
                while (end < data.Length && data[end] is not ((byte)' ' or (>= 9 and <= 13) or (byte)'/') && end - start < 4095) end++;
                if (end == data.Length) break;
                AddSpotColor(Encoding.UTF8.GetString(data[start..end]).Replace("#20", " "));
                i = end + 1;
                continue;
            }
            if (!wantsBounds || !At(data, i, boxName)) continue;
            if (!Scans(data, i, boxName)) continue;
            int bracket = i + boxName.Length;
            while (bracket < data.Length && data[bracket] is (byte)' ' or (>= 9 and <= 13)) bracket++;
            if (bracket >= data.Length || data[bracket] != '[') continue;
            int count = Numbers(data, bracket + 1, numbers);
            // As in the original, a box that cannot be read to its end changes the first values of the next one only.
            if (count != 4) continue;
            box = (numbers[0], numbers[1], numbers[2], numbers[3]);
            if (IsLarger(box)) Bounds = box;
        }
        if (version.Length > 0) Properties["pdf:Version"] = version;
    }
}

/// <summary>ReadPSInfo(): the structuring comments of a PostScript file.</summary>
internal sealed class PostScriptInfo : DocumentInfo
{
    /// <summary>Whether a bounding box stands in the comments at the start of the file.</summary>
    public bool HasHeaderBox { get; private set; }
    public int Columns { get; private set; }
    public int Rows { get; private set; }

    public PostScriptInfo(ReadOnlySpan<byte> data, bool cmyk, bool wantsBounds)
    {
        IsCmyk = cmyk;
        string version = "";
        bool lineStart = true, skip = false, header = true;
        int priority = 0;
        Span<double> numbers = stackalloc double[4];
        for (int i = 0; i < data.Length;)
        {
            int next = data[i..].IndexOfAny("<\n\r%"u8);
            if (next < 0) break;
            i += next;
            // Any other character but the four leaves the state as it is, so "  %%" counts as a line start.
            byte c = data[i++];
            if (c == '<')
            {
                ReadXmp(data, ref i);
                continue;
            }
            if (c != '%')
            {
                lineStart = true;
                continue;
            }
            if (!lineStart || i >= data.Length) continue;
            lineStart = false;
            c = data[i];
            if (c is (byte)'%' or (byte)'!') i++;
            else if (c != 'B')
            {
                i++;
                continue;
            }
            if (At(data, i, "BeginDocument:"u8)) skip = true;
            if (At(data, i, "EndDocument:"u8)) skip = false;
            if (skip) continue;
            if (At(data, i, "EndComments"u8)) header = false;
            if (version.Length == 0 && At(data, i, "PS-"u8))
            {
                version = Line(data, ref i);
                if (i < data.Length) i++;
                lineStart = true;
            }
            if (Scans(data, i, "ImageData:"u8))
            {
                int count = Numbers(data, i + 10, numbers[..2]);
                if (count > 0) Columns = Size(numbers[0]);
                if (count > 1) Rows = Size(numbers[1]);
            }
            if (At(data, i, "DocumentProcessColors:"u8))
            {
                string colors = Encoding.Latin1.GetString(data[i..Math.Min(data.Length, i + 257)]);
                foreach (string name in (ReadOnlySpan<string>)["Cyan", "Magenta", "Yellow"])
                    if (colors.Contains(name, StringComparison.OrdinalIgnoreCase)) IsCmyk = true;
            }
            bool custom = At(data, i, "CMYKCustomColor:"u8);
            if (custom || At(data, i, "CMYKProcessColor:"u8)) IsCmyk = true;
            int spot = At(data, i, "DocumentCustomColors:"u8) ? 22 : custom ? 17 : At(data, i, "+ "u8) ? 3 : 0;
            if (spot != 0)
            {
                i = Math.Min(i + spot, data.Length);
                AddSpotColor(Strip(Line(data, ref i)));
                lineStart = true;
                continue;
            }
            if (!Profiles.ContainsKey("icc") && At(data, i, "BeginICCProfile:"u8))
            {
                if (SkipLine(data, ref i)) Profiles["icc"] = Hex(data, ref i, data.Length);
                continue;
            }
            if (!Profiles.ContainsKey("8bim") && At(data, i, "BeginPhotoshop:"u8))
            {
                if (Numbers(data, i + 15, numbers[..1]) == 1 && numbers[0] > 0 && numbers[0] <= data.Length && SkipLine(data, ref i))
                {
                    byte[] profile = new byte[(int)numbers[0]];
                    Hex(data, ref i, profile.Length).CopyTo(profile, 0);
                    Profiles["8bim"] = profile;
                }
                continue;
            }
            (int length, int rank) = At(data, i, "BoundingBox:"u8) ? (12, 2) : At(data, i, "DocumentMedia:"u8) ? (14, 1)
                : At(data, i, "HiResBoundingBox:"u8) ? (17, 3) : At(data, i, "PageBoundingBox:"u8) ? (16, 1)
                : At(data, i, "PageMedia:"u8) ? (10, 1) : (0, 0);
            if (length == 0 || rank < priority || Numbers(data, i + length, numbers) != 4) continue;
            if (header && rank > 1) HasHeaderBox = true;
            if (!wantsBounds) continue;
            (double, double, double, double) box = (numbers[0], numbers[1], numbers[2], numbers[3]);
            if (rank == priority && !IsLarger(box)) continue;
            Bounds = box;
            priority = rank;
        }
        if (version.Length > 0) Properties["ps:Level"] = version;

        static int Size(double v) => v is >= 0 and <= int.MaxValue ? (int)v : 0;

        // StripMagickString()
        static string Strip(string text)
        {
            text = text.Trim();
            if (text.Length > 0 && text[0] is '\'' or '"') text = text[1..];
            if (text.Length > 1 && text[^1] is '\'' or '"') text = text[..^1];
            return text;
        }
    }

    private static bool SkipLine(ReadOnlySpan<byte> data, ref int position)
    {
        int end = data[position..].IndexOfAny((byte)'\r', (byte)'\n');
        if (end < 0) return false;
        position += end + 1;
        return true;
    }

    /// <summary>Bytes from ProfileInteger(): pairs of hex digits, whatever stands between them, up to "%%".</summary>
    private static byte[] Hex(ReadOnlySpan<byte> data, ref int position, int limit)
    {
        ArrayBufferWriter<byte> bytes = new();
        int high = -1;
        for (byte last = 0; position < data.Length && bytes.WrittenCount < limit;)
        {
            byte c = data[position++];
            if (c == '%' && last == '%') break;
            last = c;
            if (!char.IsAsciiHexDigit((char)c)) continue;
            int digit = c <= '9' ? c - '0' : (c | 32) - 'a' + 10;
            if (high < 0) high = digit;
            else
            {
                bytes.GetSpan(1)[0] = (byte)(high << 4 | digit);
                bytes.Advance(1);
                high = -1;
            }
        }
        return bytes.WrittenSpan.ToArray();
    }
}

/// <summary>ReadPDFImage() and ReadPSImage() around the renderer.</summary>
internal static class DocumentReader
{
    private const double Epsilon = 1e-12;
    /// <summary>ISO A4, in points: the page that Ghostscript, as distributed, uses when nobody says otherwise.</summary>
    private const double DefaultWidth = 595, DefaultHeight = 842;
    /// <summary>When only the size counts the pages are still drawn, as thumbnails, to count them and to learn of errors.</summary>
    private const double PingDensity = 2;

    public static List<Image> ReadPdf(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        IDocumentRenderer renderer = Renderer(format);
        DocumentBox box = Compositor.IsTrue(settings.Option("pdf:use-cropbox")) ? DocumentBox.Crop
            : Compositor.IsTrue(settings.Option("pdf:use-trimbox")) ? DocumentBox.Trim : DocumentBox.Media;
        PdfInfo info = new(data.Span, box, settings.InputColorspace == Colorspace.CMYK, settings.Page is null);
        (double x, double y) = Density(settings);
        Rect page = DefaultPage(settings, x, y);
        if (HasBounds(info.Bounds, out double width, out double height))
        {
            info.Properties["pdf:HiResBoundingBox"] = Describe(info.Bounds);
            (page.Width, page.Height) = (Size(Math.Ceiling(width * x / 72.0 - 0.5)), Size(Math.Ceiling(height * y / 72.0 - 0.5)));
        }
        bool fit = Fit(settings, "pdf:fit-page", x, y, ref page);
        if (Math.Abs(info.Angle) is 90 or 270) (page.Width, page.Height) = (page.Height, page.Width);
        bool sized = fit || settings.Page is not null;
        DocumentRequest request = new()
        {
            Data = data,
            ResolutionX = settings.IsPing ? PingDensity : x,
            ResolutionY = settings.IsPing ? PingDensity : y,
            Width = sized && !settings.IsPing ? page.Width : 0,
            Height = sized && !settings.IsPing ? page.Height : 0,
            FitPage = fit && !settings.IsPing,
            Box = box,
            FirstPage = settings.FirstScene ?? 0,
            PageCount = settings.SceneCount ?? int.MaxValue,
            Password = settings.Option("authenticate"),
            Colors = Colors(settings, info.IsCmyk),
            AntiAlias = settings.Option("antialias") != "false",
            ShowAnnotations = !Compositor.IsTrue(settings.Option("pdf:hide-annotations")),
            IsPrinted = Compositor.IsTrue(settings.Option("pdf:printed")),
            Interpolate = Compositor.IsTrue(settings.Option("pdf:interpolate")),
            StopOnError = Compositor.IsTrue(settings.Option("pdf:stop-on-error")),
        };
        if (sized && (page.Width == 0 || page.Height == 0)) throw Failed("PDF");
        if (info.Profiles.TryGetValue("xmp", out byte[]? xmp) && xmp.AsSpan().IndexOf("Adobe Illustrator"u8) >= 0) format = "AI";
        return Finish(renderer.Render(request), info, format, request.FirstPage, x, y, settings.IsPing ? page : default);
    }

    public static List<Image> ReadPostScript(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        IDocumentRenderer renderer = Renderer(format);
        PostScriptInfo info = new(data.Span, settings.InputColorspace == Colorspace.CMYK, settings.Page is null);
        (double x, double y) = Density(settings);
        Rect page = DefaultPage(settings, x, y);
        if (HasBounds(info.Bounds, out double width, out double height))
        {
            info.Properties["ps:HiResBoundingBox"] = Describe(info.Bounds);
            (page.Width, page.Height) = (Size(width * x / 72.0 - 0.5), Size(height * y / 72.0 - 0.5));
        }
        bool fit = Fit(settings, "eps:fit-page", x, y, ref page), encapsulated = format[0] == 'E';
        bool crop = encapsulated && settings.Option("eps:use-cropbox") is var option && (option is null || Compositor.IsTrue(option));
        // Where the comments at the start tell no size, Ghostscript has nothing to crop to and draws its default page.
        bool unknown = crop && !info.HasHeaderBox;
        double scale = 1, offsetX = settings.Page is null ? -info.Bounds.X1 : 0, offsetY = settings.Page is null ? -info.Bounds.Y1 : 0;
        if (fit && encapsulated && !crop && info.HasHeaderBox && HasBounds(info.Bounds, out width, out height))
        {
            // Fits the bounding box into the page and centres it.
            double paperWidth = page.Width * 72.0 / x, paperHeight = page.Height * 72.0 / y;
            scale = Math.Min(paperWidth / width, paperHeight / height);
            offsetX += (paperWidth / scale - width) / 2;
            offsetY += (paperHeight / scale - height) / 2;
        }
        if (!crop && (page.Width == 0 || page.Height == 0)) throw Failed("Postscript");
        DocumentRequest request = new()
        {
            Data = data,
            IsPostScript = true,
            ResolutionX = settings.IsPing ? PingDensity : x,
            ResolutionY = settings.IsPing ? PingDensity : y,
            Width = unknown ? Size(DefaultWidth * x / 72 + 0.5) : crop ? 0 : settings.IsPing ? 1 : page.Width,
            Height = unknown ? Size(DefaultHeight * y / 72 + 0.5) : crop ? 0 : settings.IsPing ? 1 : page.Height,
            Scale = scale,
            CropToBoundingBox = crop && !unknown,
            FirstPage = settings.FirstScene ?? 0,
            PageCount = settings.SceneCount ?? int.MaxValue,
            Colors = Colors(settings, info.IsCmyk),
            AntiAlias = settings.Option("antialias") != "false",
            OffsetX = offsetX,
            OffsetY = offsetY,
        };
        return Finish(renderer.Render(request), info, format, request.FirstPage, x, y, settings.IsPing ? page : default);
    }

    private static IDocumentRenderer Renderer(string format)
        => DocumentRenderers.Current ?? throw new MagickException($"no decode delegate for this image format `{format}'");

    private static MagickException Failed(string kind) => new($"{kind}DelegateFailed `rangecheck'");

    private static (double X, double Y) Density(MagickSettings settings)
    {
        double x = PageLayout.PointsPerInch, y = x;
        if (settings.Density is { } density) PageLayout.SetDensity(density, ref x, ref y);
        // Where the original asks Ghostscript for a page without pixels.
        if (!(x > 0 && y > 0 && double.IsFinite(x) && double.IsFinite(y))) throw Failed("Page");
        return (x, y);
    }

    private static Rect DefaultPage(MagickSettings settings, double x, double y)
    {
        Rect page = new(0, 0, 612, 792);
        if (settings.Page is { } text) PageGeometry.Apply(text, ref page);
        (page.Width, page.Height) = (Size(page.Width * x / 72.0 - 0.5), Size(page.Height * y / 72.0 - 0.5));
        return page;
    }

    private static bool HasBounds((double X1, double Y1, double X2, double Y2) b, out double width, out double height)
        => Math.Abs(width = b.X2 - b.X1) >= Epsilon & Math.Abs(height = b.Y2 - b.Y1) >= Epsilon;

    private static string Describe((double X1, double Y1, double X2, double Y2) b)
        => $"{DocumentText.G(b.X2 - b.X1)}x{DocumentText.G(b.Y2 - b.Y1)}{Signed(b.X1)}{Signed(b.Y1)}";

    private static string Signed(double v) => (v < 0 || double.IsNegative(v) ? "" : "+") + CFormat.G(v, 15);

    private static bool Fit(MagickSettings settings, string option, double x, double y, ref Rect page)
    {
        if (settings.Option(option) is not { } geometry) return false;
        if (Geometry.ParseMeta(PageGeometry.Resolve(geometry), ref page) == 0) throw new MagickException($"invalid argument for option `{geometry}'");
        (page.Width, page.Height) = (Size(page.Width * x / 72.0 - 0.5), Size(page.Height * y / 72.0 - 0.5));
        return true;
    }

    /// <summary>CastDoubleToSizeT(), within the range of this library.</summary>
    private static int Size(double v) => !(v > 0) ? 0 : v >= int.MaxValue ? int.MaxValue : (int)v;

    private static DocumentColors Colors(MagickSettings settings, bool cmyk)
        => settings.IsMonochrome ? DocumentColors.Bilevel
            : cmyk && settings.InputColorspace is not (Colorspace.sRGB or Colorspace.RGB or Colorspace.Adobe98 or Colorspace.ProPhoto
                or Colorspace.DisplayP3 or Colorspace.scRGB or Colorspace.Transparent or Colorspace.Gray or Colorspace.LinearGray) ? DocumentColors.Cmyk
            : DocumentColors.Rgba;

    private static List<Image> Finish(List<Image> pages, DocumentInfo info, string format, int first, double x, double y, Rect ping)
    {
        if (ping.Width > 0 && ping.Height > 0)
        {
            for (int i = 0; i < pages.Count; i++)
            {
                Image small = pages[i];
                pages[i] = small.CloneEmpty(ping.Width, ping.Height, clear: true);
                small.Dispose();
            }
        }
        // Place holders, so that page N is image N.
        Image[] missing = new Image[first];
        for (int i = 0; i < first; i++) missing[i] = pages[0].CloneEmpty(1, 1, clear: true);
        pages.InsertRange(0, missing);
        for (int i = 0; i < pages.Count; i++)
        {
            ImageAttributes a = pages[i].Attributes;
            a.Format = format;
            a.Depth = 16;
            a.Scene = i;
            (a.ResolutionX, a.ResolutionY, a.Units) = (x, y, ResolutionUnits.Undefined);
            foreach ((string key, string value) in info.Properties) a.Properties[key] = value;
            foreach ((string key, byte[] value) in info.Profiles) Metadata.ProfileReader.Set(a, key, value);
            if (info is PostScriptInfo ps)
            {
                if (ps.Columns != 0) a.SourceWidth = ps.Columns;
                if (ps.Rows != 0) a.SourceHeight = ps.Rows;
            }
        }
        return pages;
    }
}
