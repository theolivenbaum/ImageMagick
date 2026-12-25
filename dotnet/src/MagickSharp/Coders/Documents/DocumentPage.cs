using System.Buffers;
using System.Text;
using MagickSharp.Coders.Lossy;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Documents;

/// <summary>Where an image goes on its page, in points: the arithmetic that WritePSImage() and its relatives share.</summary>
internal readonly struct PageLayout
{
    /// <summary>DefaultResolution: points per inch, also the density of images that do not say.</summary>
    public const double PointsPerInch = 72.0;
    public const string DefaultPage = "612x792";

    public double ScaleX { get; }
    public double ScaleY { get; }
    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public double PointSize { get; }
    public double ResolutionX { get; }
    public double ResolutionY { get; }
    /// <summary>The page in pixels.</summary>
    public Rect Media { get; }

    /// <param name="paged">Whether a gravity puts the image on a page of the default size.</param>
    /// <param name="wholeUnits">Whether densities per centimetre are cut to hundredths.</param>
    /// <param name="divide">Whether to divide by the density instead of multiplying with its reciprocal.</param>
    public PageLayout(Image image, MagickSettings settings, bool paged, bool wholeUnits, bool divide = false)
    {
        ImageAttributes a = image.Attributes;
        (double x, double y) = (a.ResolutionX, a.ResolutionY);
        if (x == 0 || y == 0) x = y = PointsPerInch;
        if (settings.Density is { } density) SetDensity(density, ref x, ref y);
        if (a.Units == ResolutionUnits.PixelsPerCentimeter)
        {
            x = 100.0 * 2.54 * x + 0.5;
            y = 100.0 * 2.54 * y + 0.5;
            if (wholeUnits) (x, y) = (Math.Truncate(x), Math.Truncate(y));
            (x, y) = (x / 100.0, y / 100.0);
        }
        (ResolutionX, ResolutionY) = (x, y);
        string text = settings.Page is { } page ? PageGeometry.Resolve(page)
            : a.Page.Width != 0 && a.Page.Height != 0 ? $"{a.Page.Width}x{a.Page.Height}{CFormat.Signed(a.Page.X)}{CFormat.Signed(a.Page.Y)}"
            : paged && a.Gravity != Gravity.Undefined ? DefaultPage
            : $"{image.Width}x{image.Height}";
        text += ">";
        Rect r = new(0, 0, image.Width, image.Height), media = default;
        Geometry.ParseMeta(text, ref r);
        ScaleX = divide ? r.Width * PointsPerInch / x : Quantum.SafeReciprocal(x) * r.Width * PointsPerInch;
        ScaleY = divide ? r.Height * PointsPerInch / y : Quantum.SafeReciprocal(y) * r.Height * PointsPerInch;
        Width = ToSize(ScaleX + 0.5);
        Height = ToSize(ScaleY + 0.5);
        Geometry.ParseRect(text, ref media);
        Media = media;
        ImageGeometry.ParseGravity(image, text, out Rect placed);
        (X, Y) = (r.X, r.Y);
        if (a.Gravity != Gravity.Undefined) (X, Y) = (-placed.X, media.Height + placed.Y - image.Height);
        PointSize = settings.Option("pointsize") is { } size && Formats.FormatSupport.Real(size) is var points && points != 0 ? points : 12.0;
    }

    public static void SetDensity(string density, ref double x, ref double y)
    {
        GeometryFlags f = Geometry.Parse(density, out GeometryInfo g);
        if ((f & GeometryFlags.Rho) != 0) x = g.Rho;
        y = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : x;
    }

    private static int ToSize(double v) => !(v > 0) ? 0 : v >= int.MaxValue ? int.MaxValue : (int)v;
}

/// <summary>Text, labels and embedded streams of the document writers.</summary>
internal static class DocumentText
{
    /// <summary>The size of the text buffers in the original, which cut longer text.</summary>
    private const int BufferSize = 4096;

    public static void WriteUtf8(this IBufferWriter<byte> output, string text) => Encoding.UTF8.GetBytes(text, output);

    /// <summary>"%g"</summary>
    public static string G(double value) => CFormat.G(value);

    /// <summary>"%.17g"</summary>
    public static string G17(double value) => CFormat.G(value, 17);

    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>MultilineCensus()</summary>
    public static int Lines(string label) => label.AsSpan().Count('\n') + 1;

    /// <summary>StringToList(): the lines of a text, or a hex dump when it holds control characters.</summary>
    public static byte[][] SplitLines(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        List<byte[]> lines = [];
        if (!bytes.AsSpan().ContainsAnyInRange((byte)0, (byte)8) && !bytes.AsSpan().ContainsAnyInRange((byte)14, (byte)31))
        {
            int count = Lines(text);
            ReadOnlySpan<byte> rest = bytes;
            for (int i = 0; i < count; i++)
            {
                int end = rest.IndexOfAny((byte)'\r', (byte)'\n');
                lines.Add(rest[..(end < 0 ? rest.Length : end)].ToArray());
                if (end < 0) { rest = default; continue; }
                if (rest[end] == '\r') end++;
                rest = rest[Math.Min(end + 1, rest.Length)..];
            }
            return [.. lines];
        }
        const int PerLine = 0x14;
        StringBuilder b = new();
        for (int i = 0, p = 0; i < bytes.Length / PerLine + 1; i++)
        {
            ReadOnlySpan<byte> chunk = bytes.AsSpan(p, Math.Min(bytes.Length - p, PerLine));
            p += chunk.Length;
            b.Clear().Append($"0x{PerLine * i:x8}: ");
            for (int j = 0; j < PerLine; j++)
            {
                if (j < chunk.Length) b.Append(chunk[j].ToString("x2")); else b.Append("  ");
                if ((j + 1) % 4 == 0) b.Append(' ');
            }
            b.Append(' ');
            foreach (byte c in chunk) b.Append(c is >= 32 and < 127 ? (char)c : '-');
            lines.Add(Encoding.ASCII.GetBytes(b.ToString()));
        }
        return [.. lines];
    }

    /// <summary>EscapeParenthesis(), then cut to the text buffer with <paramref name="around"/> other characters in it.</summary>
    public static void WriteEscaped(this IBufferWriter<byte> output, ReadOnlySpan<byte> text, int limit = int.MaxValue, int around = -1)
    {
        int length = 0, end = 0;
        for (; end < text.Length; end++)
        {
            int count = text[end] is (byte)'\\' or (byte)'(' or (byte)')' ? 2 : 1;
            if (length + count > limit) break;
            length += count;
        }
        if (end < text.Length)
            while (end > 0 && (text[end] & 0xc0) == 0x80) end--;
        int room = around < 0 ? int.MaxValue : BufferSize - 1 - around;
        foreach (byte c in text[..end])
        {
            if (c is (byte)'\\' or (byte)'(' or (byte)')' && room-- > 0) output.WriteByte('\\');
            if (room-- > 0) output.WriteByte(c);
        }
    }

    /// <summary>FilenameToTitle(): printable, without percent signs and with balanced parentheses.</summary>
    public static string Title(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        StringBuilder b = new();
        int depth = 0;
        foreach (byte c in bytes)
        {
            if (b.Length + 1 + depth >= BufferSize) break;
            if (c is < 32 or > 126 or (byte)'%' || c == ')' && depth == 0) { b.Append('_'); continue; }
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            b.Append((char)c);
        }
        b.Append(')', depth);
        return b.Length == 0 ? "Untitled" : b.ToString();
    }

    /// <summary>The image as 8-bit samples in a rented array.</summary>
    public static byte[] Samples(Image image, SampleLayout layout, out int length)
    {
        int width = image.Width, row = SampleConversion.RowBytes(width, layout, SampleFormat.UInt8);
        length = CoderSupport.Size((long)row * image.Height);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) SampleConversion.PackRow(image, y, bytes.AsSpan(y * row, row), layout, SampleFormat.UInt8);
        });
        return bytes;
    }

    /// <summary>The alpha channel as 8-bit samples in a rented array.</summary>
    public static byte[] AlphaSamples(Image image, out int length)
    {
        int width = image.Width, n = image.Channels;
        length = CoderSupport.Size((long)width * image.Height);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                Span<byte> t = bytes.AsSpan(y * width, width);
                for (int x = 0, i = n - 1; x < t.Length; x++, i += n) t[x] = Quantum.ToByte(s[i]);
            }
        });
        return bytes;
    }

    /// <summary>RGB or CMYK samples where transparent pixels are white. Returns a rented array.</summary>
    public static byte[] OpaqueSamples(Image image, out int length)
    {
        SampleLayout layout = image.ColorChannels == 4 ? SampleLayout.Cmyk : SampleLayout.Rgb;
        byte[] bytes = Samples(image, layout, out length);
        if (!image.HasAlpha) return bytes;
        int n = image.Channels, size = image.ColorChannels == 4 ? 4 : 3, o = 0;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> s = image.Row(y);
            for (int i = n - 1, p = y * image.Width * size; i < s.Length; i += n, p += size)
            {
                // As in the original, a transparent CMYK pixel takes three bytes, not four.
                int count = s[i] == Quantum.Transparent ? 3 : size;
                if (count == 3 && s[i] == Quantum.Transparent) bytes.AsSpan(o, 3).Fill(255);
                else if (o != p) bytes.AsSpan(p, size).CopyTo(bytes.AsSpan(o));
                o += count;
            }
        }
        length = o;
        return bytes;
    }

    /// <summary>InjectImageBlob(): the image as a file of another format.</summary>
    public static void WriteEmbedded(Image image, string format, MagickSettings settings, IBufferWriter<byte> output)
    {
        using Image copy = image.Clone();
        ImageFile.Write([copy], output, format, settings);
    }

    /// <summary>Huffman2DEncodeImage()</summary>
    public static void WriteGroup4(Image image, IBufferWriter<byte> output, bool minIsWhite = false) => TiffCoder.WriteGroup4(image, output, minIsWhite);
}
