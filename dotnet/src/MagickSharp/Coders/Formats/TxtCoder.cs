using System.Buffers;
using System.Buffers.Text;
using System.Text;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders.Formats;

/// <summary>coders/txt.c: TXT lists every pixel, SPARSE-COLOR the opaque ones for -sparse-color, TEXT typesets a file.</summary>
internal sealed class TxtCoder : IImageCoder
{
    /// <summary>The original reads lines into a buffer of this size.</summary>
    private const int MaxLine = 4095;

    private static ReadOnlySpan<byte> Header => "# ImageMagick pixel enumeration:"u8;

    public IReadOnlyList<string> Formats { get; } = ["TXT", "TEXT", "SPARSE-COLOR"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 40 && Ascii.EqualsIgnoreCase(h[..Header.Length], Header) && TryParse(h, out _);

    private record struct Page(int Width, int Height, double Range, Colorspace Space, bool Alpha);

    /// <summary>ReadBlobString(): null at the end.</summary>
    private static bool TryLine(ref ReadOnlySpan<byte> s, out ReadOnlySpan<byte> line)
    {
        line = default;
        if (s.Length == 0) return false;
        int n = s[..Math.Min(s.Length, MaxLine)].IndexOf((byte)'\n');
        int used = n < 0 ? Math.Min(s.Length, MaxLine) : n + 1;
        line = s[..used].TrimEnd("\r\n"u8);
        s = s[used..];
        if (line.IndexOf((byte)0) is >= 0 and int zero) line = line[..zero];
        return true;
    }

    private static bool TryParse(ReadOnlySpan<byte> line, out Page page)
    {
        page = default;
        if (line.Length <= Header.Length || !Ascii.EqualsIgnoreCase(line[..Header.Length], Header)) return false;
        int end = line.IndexOfAny((byte)'\r', (byte)'\n');
        if (end < 0) end = line.Length;
        string[] f = CoderSupport.Latin1(line[Header.Length..end]).Split(',');
        if (f.Length < 4) return false;
        // Meta channels, which came later, are the third of five fields.
        int at = f.Length > 4 ? 1 : 0;
        if (at == 1 && FormatSupport.Integer(f[2].AsSpan().TrimStart()) != 0) return false;
        long width = FormatSupport.Integer(f[0].AsSpan().TrimStart()), height = FormatSupport.Integer(f[1].AsSpan().TrimStart());
        double max = FormatSupport.Real(f[2 + at]);
        if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue || !(max > 0) || max >= ulong.MaxValue) return false;
        string name = f[3 + at].Trim().Split(' ', '\t')[0];
        bool alpha = false;
        if (!OptionParser.TryEnum(name, out Colorspace space))
        {
            if (name.Length < 2 || name[^1] is not ('a' or 'A') || !OptionParser.TryEnum(name[..^1], out space)) return false;
            alpha = true;
        }
        int depth = 1;
        while (depth < 64 && Math.Pow(2, depth) < max) depth++;
        page = new((int)width, (int)height, Math.Pow(2, depth) - 1, space, alpha);
        return true;
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        if (format == "TEXT")
        {
            Typeset(data.Span, frames, settings);
            return frames.Take();
        }
        ReadOnlySpan<byte> s = data.Span;
        TryLine(ref s, out ReadOnlySpan<byte> line);
        bool more = true;
        while (more)
        {
            if (!TryParse(line, out Page page)) throw CoderSupport.Corrupt("improper image header");
            Image image = frames.Add(CoderSupport.NewImage(page.Width, page.Height, page.Space, page.Alpha, data.Length, 8));
            image.Attributes.Depth = Math.Min((int)Math.Round(Math.Log2(page.Range + 1)), 64);
            Fill(image, settings.Background ?? PixelColor.FromBytes(255, 255, 255));
            if (!ReadPixels(ref s, image, page.Range)) break;
            more = TryLine(ref s, out line) && line.Length >= Header.Length && Ascii.EqualsIgnoreCase(line[..Header.Length], Header);
        }
        return frames.Take();
    }

    /// <summary>SetImageBackgroundColor()</summary>
    private static void Fill(Image image, PixelColor color)
    {
        using Image one = new(1, 1, Colorspace.sRGB, image.HasAlpha);
        Span<float> p = one.MutableRow(0);
        (p[0], p[1], p[2]) = ((float)color.Red, (float)color.Green, (float)color.Blue);
        if (image.HasAlpha) p[3] = (float)color.Alpha;
        ColorspaceTransform.Convert(one, image.Colorspace);
        ReadOnlySpan<float> pixel = one.Row(0);
        for (int y = 0; y < image.Height; y++)
            for (Span<float> t = image.MutableRow(y); t.Length > 0; t = t[pixel.Length..]) pixel.CopyTo(t);
    }

    /// <summary>One line for each pixel; the position in the line counts. False at the end of the file.</summary>
    private static bool ReadPixels(ref ReadOnlySpan<byte> s, Image image, double range)
    {
        int n = image.Channels;
        Span<double> values = stackalloc double[64];
        Span<float> row = default;
        int current = -1;
        double scale = 1 / range;
        for (long i = 0; i < (long)image.Width * image.Height; i++)
        {
            if (!TryLine(ref s, out ReadOnlySpan<byte> p)) return false;
            int count = 0;
            values.Clear();
            (values[0], values[1]) = (i % image.Width, i / image.Width);
            while (p.Length > 0 && p[0] != ')' && count < values.Length)
            {
                if (p.Length >= 5 && Ascii.EqualsIgnoreCase(p[..5], "sRGB("u8))
                {
                    p = p[5..];
                    count = 2;
                }
                ReadOnlySpan<byte> token = NextToken(ref p);
                if (token.Length == 0 || !char.IsAsciiDigit((char)token[0])) continue;
                double v;
                if (!Utf8Parser.TryParse(token, out ulong whole, out int used) || used != token.Length)
                {
                    v = FormatSupport.Real(CoderSupport.Latin1(token));
                    if (token[^1] == '%') v *= 0.01 * range;
                }
                else v = whole;
                values[count++] = v;
                token = NextToken(ref p);
                if (token.Length > 0 && token[0] == ')') break;
            }
            if (values[0] >= image.Width || values[1] >= image.Height) continue;
            int x = (int)values[0], y = (int)values[1];
            if (y != current) row = image.MutableRow(current = y);
            Span<float> q = row.Slice(x * n, n);
            for (int c = 0; c < n; c++)
            {
                double v = Math.Truncate(values[c + 2]);
                q[c] = v > range ? Quantum.Range : (float)(Quantum.Range * (v * scale));
            }
        }
        return true;
    }

    /// <summary>GetNextToken(), as far as numbers and what stands between them go.</summary>
    private static ReadOnlySpan<byte> NextToken(ref ReadOnlySpan<byte> p)
    {
        p = Trim(p);
        if (p.Length == 0) return default;
        int n = p[0] is (byte)'+' or (byte)'-' ? 1 : 0, digit = n;
        if (digit < p.Length && p[digit] == '.') digit++;
        if (digit < p.Length && char.IsAsciiDigit((char)p[digit]))
        {
            Digits(p, ref n);
            if (n < p.Length && p[n] == '.') { n++; Digits(p, ref n); }
            if (n < p.Length && p[n] is (byte)'e' or (byte)'E')
            {
                int e = n + 1;
                if (e < p.Length && p[e] is (byte)'+' or (byte)'-') e++;
                int first = e;
                Digits(p, ref e);
                if (e > first) n = e;
            }
            if (n < p.Length && p[n] == '%') n++;
        }
        else if (p[n = 0] is (byte)'"' or (byte)'\'' or (byte)'`' or (byte)'{')
        {
            byte end = p[0] switch { (byte)'{' => (byte)'}', (byte)'`' => (byte)'\'', byte b => b };
            n = p[1..].IndexOf(end);
            n = n < 0 ? p.Length : n + 2;
            ReadOnlySpan<byte> quoted = p[1..n];
            p = Trim(p[n..]);
            return quoted;
        }
        else if (!char.IsAsciiLetter((char)p[0]) && p[0] is not ((byte)'#' or (byte)'<' or (byte)'/')) n = 1;
        else
        {
            for (; n < p.Length && !IsSpace(p[n]) && p[n] is not ((byte)'=' or (byte)',' or (byte)':' or (byte)';'); n++)
            {
                if (p[n] == '>') { n++; break; }
                if (p[n] != '(') continue;
                int close = p[n..].IndexOf((byte)')');
                if (close < 0) { n = p.Length; break; }
                n += close;
            }
        }
        ReadOnlySpan<byte> token = p[..n];
        p = Trim(p[n..]);
        return token;

        static bool IsSpace(byte b) => b is 32 or >= 9 and <= 13;
        static void Digits(ReadOnlySpan<byte> p, ref int n) { while (n < p.Length && char.IsAsciiDigit((char)p[n])) n++; }
        static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> p)
        {
            while (p.Length > 0 && IsSpace(p[0])) p = p[1..];
            return p;
        }
    }

    // ---- TEXT

    /// <summary>ReadTEXTImage(): pages of text, by default on US Letter paper.</summary>
    private static void Typeset(ReadOnlySpan<byte> s, Frames frames, MagickSettings settings)
    {
        double rx = 72, ry = 72;
        if (settings.Density is { } density)
        {
            GeometryFlags flags = Geometry.Parse(density, out GeometryInfo g);
            if (g.Rho != 0) (rx, ry) = (g.Rho, (flags & GeometryFlags.Sigma) != 0 && g.Sigma != 0 ? g.Sigma : g.Rho);
        }
        Rect page = new(43, 43, 612, 792);
        if (settings.Page is { } size) PageGeometry.Apply(size, ref page);
        double width = Math.Floor(page.Width * rx / 72 + 0.5), height = Math.Floor(page.Height * ry / 72 + 0.5);
        if (!(width >= 1 && height >= 1 && width * height <= 1 << 28)) throw new MagickException("negative or zero image size");
        Rect canvas = settings.Page is null ? default : page;
        DrawInfo info = BuiltinOperators.CreateDrawInfo(settings);
        // Ascent and descent are the font's, whatever the text.
        info.Text = "x";
        TextMetrics metrics = AnnotatePainter.Measure(info);
        page.Y = (int)Math.Ceiling(page.Y + metrics.Ascent - 0.5);
        PixelColor background = settings.Background ?? PixelColor.FromBytes(255, 255, 255);
        TryLine(ref s, out ReadOnlySpan<byte> line);
        string next = Encoding.UTF8.GetString(line);
        long pages = 0;
        for (bool more = true; more;)
        {
            if (++pages * width * height > 1L << 30) throw new MagickException("list length exceeds limit");
            StringBuilder text = new();
            long offset = 2L * page.Y;
            do
            {
                text.Append(next).Append('\n');
                offset += (long)(metrics.Ascent - metrics.Descent);
                more = TryLine(ref s, out line);
                if (more) next = Encoding.UTF8.GetString(line);
            } while (more && offset < height);
            Image image = frames.Add(new Image((int)width, (int)height, Colorspace.sRGB, background.Alpha != Quantum.Opaque));
            image.Attributes.ResolutionX = rx;
            image.Attributes.ResolutionY = ry;
            Fill(image, background);
            // The original takes the offset off the first page only, so that the text of the others starts at the corner.
            image.Attributes.Page = pages == 1 ? canvas with { X = 0, Y = 0 } : canvas;
            info.Text = text.ToString();
            AnnotatePainter.Annotate(image, info, page.X, page.Y);
        }
    }

    // ---- writing

    private const int BlockRows = 8;

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        bool sparse = format == "SPARSE-COLOR";
        foreach (Image image in images)
        {
            int depth = image.Attributes.Depth <= 8 ? 8 : 16;
            uint range = depth == 8 ? 255u : 65535u;
            if (!sparse) output.Write($"# ImageMagick pixel enumeration: {image.Width},{image.Height},0,{range},{ColorTuple.Name(image.Colorspace)}{(image.HasAlpha ? "a" : "")}\n");
            // Blocks of rows are formatted in parallel, a few at a time.
            int blocks = (image.Height + BlockRows - 1) / BlockRows, batch = 4 * Environment.ProcessorCount;
            PooledBufferWriter[] parts = new PooledBufferWriter[Math.Min(blocks, batch)];
            for (int i = 0; i < parts.Length; i++) parts[i] = new();
            try
            {
                for (int first = 0; first < blocks; first += batch)
                {
                    int count = Math.Min(batch, blocks - first);
                    RowParallel.ForRange(count, 400L * BlockRows * image.Stride, (from, to) =>
                    {
                        for (int i = from; i < to; i++)
                        {
                            parts[i].Clear();
                            int y = (first + i) * BlockRows;
                            WriteRows(image, y, Math.Min(y + BlockRows, image.Height), range, sparse, settings.Precision, parts[i]);
                        }
                    });
                    for (int i = 0; i < count; i++) output.Write(parts[i].WrittenSpan);
                }
            }
            finally { foreach (PooledBufferWriter p in parts) p.Dispose(); }
        }
    }

    private static void WriteRows(Image image, int from, int to, uint range, bool sparse, int precision, PooledBufferWriter output)
    {
        int n = image.Channels, colors = image.ColorChannels;
        bool gray = colors == 1;
        Span<byte> tail = stackalloc byte[512];
        int tailLength = 0;
        ReadOnlySpan<float> last = default;
        for (int y = from; y < to; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            for (int x = 0; x < image.Width; x++)
            {
                ReadOnlySpan<float> p = row.Slice(x * n, n);
                if (sparse && image.HasAlpha && p[^1] != Quantum.Opaque) continue;
                // What follows the channels depends on the colour alone.
                if (last.Length == 0 || !p.SequenceEqual(last))
                {
                    last = p;
                    PixelColor c = new(p[0], p[gray ? 0 : 1], p[gray ? 0 : 2], image.HasAlpha ? p[^1] : Quantum.Opaque,
                        colors > 3 ? p[3] : 0, image.Colorspace, image.HasAlpha);
                    tailLength = 0;
                    if (!sparse)
                    {
                        "#"u8.CopyTo(tail);
                        tailLength = 1;
                        for (int k = 0; k < 3; k++) Hex(p[gray ? 0 : k], range, tail, ref tailLength);
                        for (int k = 3; k < n; k++) Hex(p[k], range, tail, ref tailLength);
                        if (gray && image.HasAlpha) Hex(p[1], range, tail, ref tailLength);
                        "  "u8.CopyTo(tail[tailLength..]);
                        tailLength += 2;
                    }
                    string name = (sparse ? null : NameOf(c)) ?? ColorTuple.Format(c, precision);
                    tailLength += Encoding.UTF8.GetBytes(name, tail[tailLength..]);
                    tail[tailLength++] = sparse ? (byte)' ' : (byte)'\n';
                }
                Span<byte> t = output.GetSpan(60 + 21 * n + tailLength);
                int o = 0;
                Number((uint)x, t, ref o);
                t[o++] = (byte)',';
                Number((uint)y, t, ref o);
                if (sparse) t[o++] = (byte)',';
                else
                {
                    ": ("u8.CopyTo(t[o..]);
                    o += 3;
                    for (int k = 0; k < n; k++)
                    {
                        if (k > 0) t[o++] = (byte)',';
                        float q = p[k];
                        Number(!(q > 0) ? 0 : q >= Quantum.Range ? range : (uint)Math.Min((double)range * q / Quantum.Range + 0.5, range), t, ref o);
                    }
                    ")  "u8.CopyTo(t[o..]);
                    o += 3;
                }
                tail[..tailLength].CopyTo(t[o..]);
                output.Advance(o + tailLength);
            }
        }

        static void Number(uint v, Span<byte> t, ref int o)
        {
            Utf8Formatter.TryFormat(v, t[o..], out int n);
            o += n;
        }

        static void Hex(float q, uint range, Span<byte> t, ref int o)
        {
            uint v = range == 255 ? Quantum.ToByte(q) : Quantum.ToUInt16(q);
            for (int shift = range == 255 ? 4 : 12; shift >= 0; shift -= 4) t[o++] = "0123456789ABCDEF"u8[(int)(v >> shift & 15)];
        }
    }

    private static readonly Dictionary<uint, string> Names = SvgNames();

    /// <summary>The names in color.c with SVGCompliance: those of X11 without a number or an SVG name of their own.</summary>
    private static Dictionary<uint, string> SvgNames()
    {
        HashSet<string> seen = [.. "LightGoldenrod LightSlateBlue MediumForestGreen MediumGoldenRod NavyBlue VioletRed".Split(' ')];
        Dictionary<uint, string> names = [];
        foreach ((string name, byte r, byte g, byte b, bool opaque) in ColorNames.All)
            if (seen.Add(name) && (!char.IsAsciiDigit(name[^1]) || name.StartsWith("grey", StringComparison.Ordinal))) names.TryAdd((uint)(r << 24 | g << 16 | b << 8 | (opaque ? 1 : 0)), name);
        return names;
    }

    /// <summary>QueryColorname(SVGCompliance), or null when the colour has no name.</summary>
    private static string? NameOf(in PixelColor c)
    {
        if (c.Colorspace != Colorspace.sRGB || c.Alpha != 0 && c.Alpha != Quantum.Opaque) return null;
        byte r = Quantum.ToByte((float)c.Red), g = Quantum.ToByte((float)c.Green), b = Quantum.ToByte((float)c.Blue);
        if (r * 257.0 != c.Red || g * 257.0 != c.Green || b * 257.0 != c.Blue) return null;
        return Names.GetValueOrDefault((uint)(r << 24 | g << 16 | b << 8 | (c.Alpha != 0 ? 1 : 0)));
    }
}
