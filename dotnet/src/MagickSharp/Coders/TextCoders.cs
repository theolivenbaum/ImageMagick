using System.Buffers;
using System.Text;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>Shared by label: and caption:, images whose size may follow from their text.</summary>
internal abstract class TextImageCoder : PseudoCoder
{
    /// <summary>The settings that text coders see. Patterns belong to the drawing operators only.</summary>
    protected static DrawInfo CreateInfo(MagickSettings settings)
    {
        DrawInfo info = BuiltinOperators.CreateDrawInfo(settings, patterns: false);
        info.Hinting = !(settings.Option("type:hinting") ?? "").Equals("off", StringComparison.OrdinalIgnoreCase);
        return info;
    }

    /// <summary>A size as C converts it: truncated, and 0 when negative.</summary>
    protected static int Size(double v) => (int)Math.Clamp(v, 0, int.MaxValue);

    internal static Image Canvas(int width, int height, MagickSettings settings)
    {
        PixelColor background = settings.Background ?? new ImageAttributes().Background;
        Image image = NewImage(width, height, background.Colorspace, background.HasAlpha);
        CanvasCoder.Fill(image, background);
        settings.ApplyTo(image);
        // The canvas is that of the text, whatever -page says.
        image.Attributes.Page = new(0, 0, width, height);
        return image;
    }

    /// <summary>GetMultilineTypeMetrics() and AdjustTypeMetricBounds(): the widest line, with room for glyphs that stick out.</summary>
    protected static TextMetrics Measure(DrawInfo info, bool adjust = true)
    {
        if (string.IsNullOrEmpty(info.Text)) throw new MagickException("label expected `'");
        string[] lines = AnnotatePainter.SplitLines(info.Text);
        TextMetrics widest = default;
        for (int i = 0; i < lines.Length; i++)
        {
            DrawInfo line = info.Clone();
            line.Text = lines[i];
            TextMetrics m = AnnotatePainter.Measure(line);
            if (i == 0)
            {
                widest = m;
                widest.Height = lines.Length * (double)Size(m.Ascent - m.Descent + 0.5) + (lines.Length - 1.0) * info.InterlineSpacing;
            }
            else if (m.Width > widest.Width)
            {
                m.Height = widest.Height;
                widest = m;
            }
        }
        return adjust ? Adjust(widest) : widest;
    }

    protected static TextMetrics Adjust(TextMetrics m)
    {
        if (m.Bounds.X1 >= 0.0) m.Bounds.X1 = 0.0;
        else
        {
            double x = Math.Ceiling(-m.Bounds.X1 + 0.5);
            m.Width += x + x;
            m.Bounds.X1 = x;
        }
        return m;
    }

    protected static double? Positive(MagickSettings settings, string option) =>
        settings.Option(option) is { } text ? Math.Max(OptionParser.Number(text), 1.0) : null;

    /// <summary>Draws the text at the place its gravity and its own extent give.</summary>
    protected static void Annotate(Image image, DrawInfo info, in TextMetrics m)
    {
        bool left = info.Gravity is Gravity.Undefined or Gravity.NorthWest or Gravity.West or Gravity.SouthWest, none = info.Gravity == Gravity.Undefined;
        double x = info.Direction == TextDirection.RightToLeft ? image.Width - (none ? m.Bounds.X2 : 0.0) : left ? m.Bounds.X1 : 0.0;
        AnnotatePainter.Annotate(image, info, Short(x), Short(none ? Math.Max(m.Ascent, m.Bounds.Y2) : 0.0));

        // The position passes through text with six digits.
        static double Short(double v) => OptionParser.Number(CFormat.G(v));
    }
}

/// <summary>One text, as large as it is or fitted into -size (coders/label.c).</summary>
internal sealed class LabelCoder : TextImageCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["LABEL"];

    protected override Image Create(string specification, string format, int columns, int rows, MagickSettings settings)
    {
        using Image probe = Canvas(Math.Max(columns, 1), Math.Max(rows, 1), settings);
        (probe.Attributes.SourceName, probe.Attributes.FileName, probe.Attributes.Format) = (specification, specification, format);
        string label = PropertyText.Interpret(specification, probe, settings);
        DrawInfo info = CreateInfo(settings);
        info.Text = label;
        double stroke = info.StrokeWidth;
        TextMetrics m = Measure(info);
        if (columns == 0 && rows == 0) (columns, rows) = (Size(Math.Floor(m.Width + stroke + 0.5)), Size(Math.Floor(m.Height + stroke + 0.5)));
        else if (columns == 0 || rows == 0 || settings.Option("pointsize") is null) info.PointSize = Fit(info, settings, columns, rows, stroke);
        m = Measure(info);
        if (columns == 0) columns = Size(Math.Floor(m.Width + stroke + 0.5));
        if (columns == 0) columns = Size(Math.Floor(info.PointSize + stroke + 0.5));
        if (rows == 0) rows = Size(Math.Floor(m.Height + stroke + 0.5));
        if (rows == 0) rows = Size(Math.Floor(info.PointSize + stroke + 0.5));
        Image image = Canvas(columns, rows, settings);
        try
        {
            image.Attributes.Properties["label"] = label;
            Annotate(image, info, m);
            if (settings.Option("pointsize") is null) image.Attributes.Properties["label:pointsize"] = CFormat.G(info.PointSize, 17);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>The largest point size whose text fits; 0 columns or rows do not limit it.</summary>
    private static double Fit(DrawInfo start, MagickSettings settings, int columns, int rows, double stroke)
    {
        DrawInfo info = start.Clone();
        double low = 1.0, high;
        if (Positive(settings, "label:max-pointsize") is { } most) high = most + 1.0;
        else
        {
            if (Positive(settings, "label:start-pointsize") is { } first) info.PointSize = first;
            for (int n = 0; n < 32; n++, info.PointSize *= 2.0)
            {
                (int width, int height) = Extent();
                if ((columns != 0 && width > columns) || (rows != 0 && height > rows)) break;
                if (columns != 0 && rows != 0) low = info.PointSize;
            }
            high = info.PointSize;
        }
        while (high - low > 0.5)
        {
            info.PointSize = (low + high) / 2.0;
            (int width, int height) = Extent();
            bool fits = columns != 0 && rows != 0 ? width < columns && height < rows : (columns != 0 && width < columns) || (rows != 0 && height < rows);
            if (fits) low = info.PointSize + 0.5;
            else high = info.PointSize - 0.5;
        }
        return Math.Max(Math.Floor(low - 0.5), 1.0);

        (int, int) Extent()
        {
            TextMetrics m = Measure(info);
            return (Size(m.Width + stroke + 0.5), Size(m.Height - m.UnderlinePosition + stroke + 0.5));
        }
    }
}

/// <summary>A text broken into lines that fit the width of the image (coders/caption.c).</summary>
internal sealed class CaptionCoder : TextImageCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["CAPTION"];

    protected override Image Create(string specification, string format, int columns, int rows, MagickSettings settings)
    {
        using Image probe = Canvas(Math.Max(columns, 1), Math.Max(rows, 1), settings);
        (probe.Attributes.SourceName, probe.Attributes.FileName, probe.Attributes.Format) = (specification, specification, format);
        string? name = settings.Option("filename");
        if (name is not null && name.StartsWith("caption:", StringComparison.OrdinalIgnoreCase)) name = name[8..];
        string caption = PropertyText.Interpret(name ?? specification, probe, settings);
        DrawInfo info = CreateInfo(settings);
        info.Text = caption;
        bool split = settings.Option("caption:split") is { } s && (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s is "1" || s.Equals("on", StringComparison.OrdinalIgnoreCase)
            || s.Equals("yes", StringComparison.OrdinalIgnoreCase));
        double stroke = info.StrokeWidth;
        TextMetrics m;
        int breaks;
        if (columns == 0)
        {
            info.Text = Wrap(info, caption, columns, split, out _, out _);
            m = Measure(info);
            columns = Size(Math.Floor(m.Width + stroke + 0.5));
        }
        if (rows == 0)
        {
            split = true;
            info.Text = Wrap(info, caption, columns, split, out breaks, out _);
            m = Measure(info);
            rows = Size((breaks + 1) * (m.Ascent - m.Descent + info.InterlineSpacing + stroke) + 0.5);
        }
        if (settings.Option("pointsize") is null && caption.Length > 0) info.PointSize = Fit(info, settings, caption, columns, rows, split, stroke);
        info.Text = Wrap(info, caption, columns, split, out breaks, out m);
        m = Adjust(m);
        Image image = Canvas(columns, rows, settings);
        try
        {
            image.Attributes.Properties["caption"] = caption;
            Annotate(image, info, m);
            int precision = settings.Option("precision") is { } p && int.TryParse(p, out int digits) && digits > 0 ? digits : 6;
            if (settings.Option("pointsize") is null) image.Attributes.Properties["caption:pointsize"] = CFormat.G(info.PointSize, precision);
            image.Attributes.Properties["caption:lines"] = CFormat.G(breaks + 1, precision);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static double Fit(DrawInfo start, MagickSettings settings, string caption, int columns, int rows, bool split, double stroke)
    {
        DrawInfo info = start.Clone();
        double low = 1.0, high;
        if (Positive(settings, "caption:max-pointsize") is { } most) high = most + 1.0;
        else
        {
            if (Positive(settings, "caption:start-pointsize") is { } first) info.PointSize = first;
            for (int n = 0; n < 32; n++, info.PointSize *= 2.0)
            {
                (int width, int height) = Extent();
                // It goes on while the text is too large in one direction only.
                if (width > columns && height > rows) break;
                if (width <= columns && height <= rows) low = info.PointSize;
            }
            high = info.PointSize;
        }
        while (high - low > 0.5)
        {
            info.PointSize = (low + high) / 2.0;
            (int width, int height) = Extent();
            if (width <= columns && height <= rows) low = info.PointSize + 0.5;
            else high = info.PointSize - 0.5;
        }
        return Math.Max(Math.Floor(low - 0.5), 1.0);

        (int, int) Extent()
        {
            info.Text = Wrap(info, caption, columns, split, out _, out _);
            TextMetrics m = Measure(info);
            return (Size(m.Width + stroke + 0.5), Size(m.Height - m.UnderlinePosition + info.InterlineSpacing + stroke + 0.5));
        }
    }

    /// <summary>
    /// FormatMagickCaption(): puts newlines where lines get too wide, at spaces if possible. The metrics are those of the last
    /// piece it measured.
    /// </summary>
    private static string Wrap(DrawInfo info, string caption, int columns, bool split, out int breaks, out TextMetrics metrics)
    {
        List<Rune> text = [.. caption.EnumerateRunes()];
        DrawInfo probe = info.Clone();
        StringBuilder buffer = new();
        bool wordBreak = info.WordBreak;
        int line = 0, space = -1, width = 0;
        bool splitWord = false;
        TextMetrics last = default;
        for (int p = 0; p < text.Count; p++)
        {
            int code = text[p].Value;
            if (code == '\n')
            {
                buffer.Clear();
                (space, splitWord, width) = (-1, false, 0);
                continue;
            }
            if (!wordBreak && AnnotatePainter.IsSpace(code) && code != 0xA0)
            {
                if (width > columns) text[p] = new('\n');
                (space, splitWord) = (p, false);
            }
            if (buffer.Length == 0) line = p;
            buffer.Append(text[p]);
            // Lines break at spaces, so whole words are measured, except when a word has to be split and for scripts whose
            // letters may get narrower when more follow.
            int next = p + 1 < text.Count ? text[p + 1].Value : 0;
            if (!splitWord && info.Kerning >= 0.0 && !wordBreak && next is > 0x20 and < 0x590 && !AnnotatePainter.IsSpace(next)) continue;
            Measure();
            if (width <= columns) continue;
            if (space < 0 && !splitWord && !wordBreak)
            {
                // The word does not fit into a line: start over, character by character.
                splitWord = true;
                p = line;
                buffer.Clear();
                buffer.Append(text[p]);
                Measure();
                if (width <= columns) continue;
            }
            if (space >= 0) text[p = space] = new('\n');
            else if ((split || text[p].Value >= 0x800) && p > 0 && text[p - 1].Value != '\n') text.Insert(p, new('\n'));
            buffer.Clear();
            space = -1;
        }
        metrics = last;
        breaks = 0;
        buffer.Clear();
        foreach (Rune r in text)
        {
            if (r.Value == '\n') breaks++;
            buffer.Append(r);
        }
        return buffer.ToString();

        void Measure()
        {
            probe.Text = buffer.ToString();
            last = AnnotatePainter.Measure(probe);
            width = Size(last.Width + info.StrokeWidth + 0.5);
        }
    }
}

/// <summary>A text file on pages (ReadTEXTImage() of coders/txt.c).</summary>
internal sealed class TextFileCoder : IImageCoder
{
    private const int MaxLine = 4095;

    public IReadOnlyList<string> Formats { get; } = ["TEXT"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format '{format}'");

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        double x = 72.0, y = 72.0;
        if (settings.Density is { } density)
        {
            GeometryFlags f = Geometry.Parse(density, out GeometryInfo g);
            if ((f & GeometryFlags.Rho) != 0 && g.Rho != 0) (x, y) = (g.Rho, (f & GeometryFlags.Sigma) != 0 && g.Sigma != 0 ? g.Sigma : g.Rho);
        }
        Rect page = new(43, 43, 612, 792);
        if (settings.Page is { } geometry) Geometry.ParseRect(geometry, ref page);
        int width = (int)Math.Clamp(Math.Floor(page.Width * x / 72.0 + 0.5), 0, int.MaxValue), height = (int)Math.Clamp(Math.Floor(page.Height * y / 72.0 + 0.5), 0, int.MaxValue);
        if (width == 0 || height == 0) throw new MagickException("negative or zero image size");
        DrawInfo info = BuiltinOperators.CreateDrawInfo(settings, patterns: false);
        info.Text = "x";
        TextMetrics m = AnnotatePainter.Measure(info);
        page.Y = PrimitivePainter.Round(page.Y + m.Ascent);
        Image? texture = settings.Option("texture") is { } file ? ImageFile.ReadFile(file)[0] : null;

        List<Image> images = [];
        StringBuilder text = new();
        int offset = 2 * page.Y, step = (int)(m.Ascent - m.Descent);
        ReadOnlySpan<byte> rest = data.Span;
        string? line = Line(ref rest) ?? "";
        while (line is not null)
        {
            text.Append(line).Append('\n');
            offset += step;
            line = Line(ref rest);
            if (offset < height && line is not null) continue;
            if (images.Count >= 10_000) throw new MagickException("too many pages of text");
            PixelColor background = settings.Background ?? new ImageAttributes().Background;
            Image image = CoderSupport.NewImage(width, height, background.Colorspace, background.HasAlpha, 0, double.PositiveInfinity);
            images.Add(image);
            CanvasCoder.Fill(image, background);
            settings.ApplyTo(image);
            // The offset of -page is where the text begins. The original forgets about that after the first page, whose text
            // is the only one that keeps its distance.
            Rect canvas = default;
            if (settings.Page is { } area) Geometry.ParseRect(area, ref canvas);
            image.Attributes.Page = images.Count == 1 ? canvas with { X = 0, Y = 0 } : canvas;
            if (texture is not null) MvgInterpreter.Render(new DrawSurface(image), new DrawInfo { FillPattern = texture }, $"rectangle 0,0 {width},{height}", 0);
            info.Text = text.ToString();
            AnnotatePainter.Annotate(image, info, page.X, page.Y);
            text.Clear();
            offset = 2 * page.Y;
        }
        texture?.Dispose();
        return images;
    }

    /// <summary>ReadBlobString(): a line without its end, or a part of a very long one; null at the end.</summary>
    private static string? Line(ref ReadOnlySpan<byte> s)
    {
        if (s.IsEmpty) return null;
        int end = s.IndexOf((byte)'\n'), take = Math.Min(end < 0 ? s.Length : end, MaxLine);
        ReadOnlySpan<byte> line = s[..take];
        s = s[Math.Min(take == end ? take + 1 : take, s.Length)..];
        while (!line.IsEmpty && line[^1] == '\r') line = line[..^1];
        int zero = line.IndexOf((byte)0);
        if (zero >= 0) line = line[..zero];
        return System.Text.Unicode.Utf8.IsValid(line) ? Encoding.UTF8.GetString(line) : CoderSupport.Latin1(line);
    }
}
