using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MagickSharp.Coders.Formats;

/// <summary>Radiance RGBE and XYZE (coders/hdr.c).</summary>
internal sealed class HdrCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["HDR"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("#?RADIANCE"u8) || header.StartsWith("#?RGBE"u8);

    private static bool IsEncoded(int columns) => columns is >= 8 and <= 0x7fff;
    private static bool IsAlnum(int c) => c < 128 && c >= 0 && char.IsAsciiLetterOrDigit((char)c);
    private static bool IsSpace(int c) => c is ' ' or (>= 9 and <= 13);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int c = r.TryByte(), width = 0, height = 0;
        if (c < 0) throw CoderSupport.Corrupt("improper image header");
        string kind = "";
        double gamma = 1;
        double[] primaries = [];
        Dictionary<string, string> properties = [];
        StringBuilder text = new();
        while (c is > 32 and < 127 && width == 0)
        {
            if (c == '#')
            {
                text.Clear();
                while ((c = r.TryByte()) >= 0 && c != '\n') text.Append((char)c);
                properties["comment"] = CoderSupport.Text(text.ToString());
                c = r.TryByte();
            }
            else if (!IsAlnum(c)) c = r.TryByte();
            else
            {
                text.Clear();
                do
                {
                    text.Append((char)c);
                    c = r.TryByte();
                } while (IsAlnum(c) || c == '_');
                string keyword = text.ToString();
                bool expected = keyword is "Y" or "y";
                for (; IsSpace(c) || c == '='; c = r.TryByte()) expected |= c == '=';
                if (!expected) continue;
                text.Clear();
                for (; c is not ('\n' or 0) && c >= 0; c = r.TryByte()) if (text.Length < 4095) text.Append((char)c);
                string value = CoderSupport.Text(text.ToString());
                if (keyword == "Y")
                {
                    if (TrySize(value, out int h, out int w))
                    {
                        if (w <= 0 || h <= 0) throw CoderSupport.Corrupt("improper image header");
                        (width, height) = (w, h);
                    }
                }
                else switch (keyword.ToLowerInvariant())
                {
                    case "format": kind = value; break;
                    case "gamma": gamma = OptionParser.Number(value); break;
                    case "primaries": primaries = Numbers(value, 8); break;
                    default: properties["hdr:" + keyword] = value; break;
                }
            }
            if (width == 0) while (IsSpace(c)) c = r.TryByte();
        }
        Colorspace space = kind.ToLowerInvariant() switch
        {
            "32-bit_rle_rgbe" => Colorspace.RGB,
            "32-bit_rle_xyze" => Colorspace.XYZ,
            _ => throw CoderSupport.Corrupt("improper image header"),
        };
        Image image = CoderSupport.NewImage(width, height, space, false, data.Length, 32);
        try
        {
            ImageAttributes a = image.Attributes;
            a.Gamma = 1;
            foreach ((string key, string value) in properties) a.Properties[key] = value;
            a.Chromaticity = primaries is [var rx, var ry, var gx, var gy, var bx, var by, var wx, var wy] ? new(rx, ry, gx, gy, bx, by, wx, wy) : default;
            a.Compression = IsEncoded(width) ? "RLE" : "None";
            Decode(image, data[r.Position..]);
            return [image];
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>sscanf(value, "%d +X %d")</summary>
    private static bool TrySize(string value, out int height, out int width)
    {
        width = 0;
        string[] p = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        height = 0;
        return p.Length >= 3 && p[1] == "+X" && TryInteger(p[0], out height) && TryInteger(p[2], out width);

        static bool TryInteger(string s, out int v)
        {
            v = 0;
            int at = 0;
            double d = Geometry.ReadDouble(s, ref at);
            if (at == 0 || !(Math.Abs(d) < int.MaxValue)) return false;
            v = (int)d;
            return true;
        }
    }

    /// <summary>sscanf() with a row of %g: as many numbers as there are.</summary>
    private static double[] Numbers(string value, int count)
    {
        List<double> list = [];
        ReadOnlySpan<char> s = value;
        while (list.Count < count)
        {
            s = s.TrimStart();
            int at = 0;
            double d = Geometry.ReadDouble(s, ref at);
            if (at == 0) break;
            list.Add((float)d);
            s = s[at..];
        }
        return [.. list];
    }

    private static readonly double[] Scales = [.. Enumerable.Range(0, 256).Select(static e => e == 0 ? 0 : Quantum.Range * Math.Pow(2, e - 136))];

    private static void Decode(Image image, ReadOnlyMemory<byte> data)
    {
        int width = image.Width, height = image.Height, at = 0;
        bool encoded = IsEncoded(width);
        int[] starts = ArrayPool<int>.Shared.Rent(height);
        int plain = encoded ? height : 0;
        try
        {
            // Rows have no index: walk over the runs first, then decode in parallel.
            ReadOnlySpan<byte> s = data.Span;
            for (int y = 0; y < height; y++)
            {
                starts[y] = at;
                if (encoded)
                {
                    if (at + 4 > s.Length) throw CoderSupport.Truncated();
                    if (s[at] == 2 && s[at + 1] == 2 && BinaryPrimitives.ReadUInt16BigEndian(s[(at + 2)..]) == width)
                    {
                        at = Skip(s, at + 4, width);
                        continue;
                    }
                    // The original stays with uncompressed rows from the first one that has no marker.
                    encoded = false;
                    plain = y;
                }
                if (4L * width > s.Length - at) throw CoderSupport.Truncated();
                at += 4 * width;
            }
            RowParallel.ForRange(height, width * 6L, (from, to) =>
            {
                byte[] planes = ArrayPool<byte>.Shared.Rent(4 * width);
                for (int y = from; y < to; y++)
                {
                    ReadOnlySpan<byte> source = data.Span[starts[y]..];
                    if (y < plain) Expand(source[4..], planes.AsSpan(0, 4 * width));
                    else for (int x = 0; x < width; x++)
                    {
                        (planes[x], planes[x + width], planes[x + 2 * width], planes[x + 3 * width]) = (source[0], source[1], source[2], source[3]);
                        source = source[4..];
                    }
                    ReadOnlySpan<byte> r = planes.AsSpan(0, width), g = planes.AsSpan(width, width), b = planes.AsSpan(2 * width, width), e = planes.AsSpan(3 * width, width);
                    Span<float> row = image.MutableRow(y);
                    for (int x = 0; x < e.Length; x++)
                    {
                        double scale = Scales[e[x]];
                        row[2] = (float)(scale * b[x]);
                        row[1] = (float)(scale * g[x]);
                        row[0] = (float)(scale * r[x]);
                        row = row[3..];
                    }
                }
                ArrayPool<byte>.Shared.Return(planes);
            });
        }
        finally { ArrayPool<int>.Shared.Return(starts); }
    }

    private static int Skip(ReadOnlySpan<byte> s, int at, int width)
    {
        for (int plane = 0; plane < 4; plane++)
        {
            for (int x = 0; x < width;)
            {
                if (at + 2 > s.Length) throw CoderSupport.Truncated();
                int n = s[at];
                at += n > 128 ? 2 : n + 1;
                if (n > 128) n -= 128;
                if (n == 0 || n > width - x || at > s.Length) throw CoderSupport.Corrupt("unable to read image data");
                x += n;
            }
        }
        return at;
    }

    private static void Expand(ReadOnlySpan<byte> s, Span<byte> t)
    {
        while (t.Length > 0)
        {
            int n = s[0];
            if (n > 128)
            {
                n -= 128;
                t[..n].Fill(s[1]);
                s = s[2..];
            }
            else
            {
                s.Slice(1, n).CopyTo(t);
                s = s[(n + 1)..];
            }
            t = t[n..];
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = images[0].Clone();
        if (image.Colorspace is not (Colorspace.RGB or Colorspace.scRGB or Colorspace.LinearGray)) ColorspaceTransform.Convert(image, Colorspace.RGB);
        ImageAttributes a = image.Attributes;
        output.Write("#?RADIANCE\n"u8);
        if (a.Properties.TryGetValue("comment", out string? comment) && !comment.Contains('\n'))
            output.Write(Encoding.UTF8.GetBytes($"#{(comment.Length > 4093 ? comment[..4093] : comment)}\n"));
        if (a.Properties.TryGetValue("hdr:exposure", out string? exposure)) output.Write($"EXPOSURE={CFormat.G(OptionParser.Number(exposure))}\n");
        if (a.Gamma != 0) output.Write($"GAMMA={CFormat.G(a.Gamma)}\n");
        Chromaticity p = a.Chromaticity;
        output.Write("PRIMARIES=" + string.Join(' ', new[] { p.RedX, p.RedY, p.GreenX, p.GreenY, p.BlueX, p.BlueY, p.WhiteX, p.WhiteY }.Select(static v => CFormat.G(v))) + "\n");
        output.Write($"FORMAT=32-bit_rle_rgbe\n\n-Y {image.Height} +X {image.Width}\n");
        Encode(image, output);
    }

    private static void Encode(Image image, IBufferWriter<byte> output)
    {
        const int Band = 32;
        int width = image.Width, height = image.Height, channels = image.Channels, g = image.IsGray ? 0 : 1, b = image.IsGray ? 0 : 2;
        bool encoded = IsEncoded(width);
        int most = 4 + 4 * (width + width / 64 + 8);
        for (int top = 0; top < height; top += 8 * Band)
        {
            int rows = Math.Min(8 * Band, height - top);
            byte[] data = ArrayPool<byte>.Shared.Rent(CoderSupport.Size((long)most * rows));
            int[] lengths = ArrayPool<int>.Shared.Rent(rows);
            try
            {
                RowParallel.ForRange(rows, width * 12L, (from, to) =>
                {
                    byte[] planes = ArrayPool<byte>.Shared.Rent(4 * width);
                    for (int y = from; y < to; y++)
                    {
                        ToRgbe(image.Row(top + y), channels, g, b, planes.AsSpan(0, 4 * width), width);
                        Span<byte> t = data.AsSpan(y * most, most);
                        if (encoded)
                        {
                            (t[0], t[1], t[2], t[3]) = (2, 2, (byte)(width >> 8), (byte)width);
                            int n = 4;
                            for (int i = 0; i < 4; i++) n += Compress(planes.AsSpan(i * width, width), t[n..]);
                            lengths[y] = n;
                            continue;
                        }
                        for (int x = 0; x < width; x++) for (int i = 0; i < 4; i++) t[4 * x + i] = planes[i * width + x];
                        lengths[y] = 4 * width;
                    }
                    ArrayPool<byte>.Shared.Return(planes);
                });
                for (int y = 0; y < rows; y++) output.Write(data.AsSpan(y * most, lengths[y]));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
                ArrayPool<int>.Shared.Return(lengths);
            }
        }
    }

    private static void ToRgbe(ReadOnlySpan<float> row, int channels, int green, int blue, Span<byte> planes, int width)
    {
        Span<byte> r = planes[..width], g = planes.Slice(width, width), b = planes.Slice(2 * width, width), e = planes.Slice(3 * width, width);
        for (int x = 0; x < width; x++, row = row[channels..])
        {
            double red = Quantum.Scale * row[0], grn = Quantum.Scale * row[green], blu = Quantum.Scale * row[blue];
            double maximum = Math.Max(red, Math.Max(grn, blu));
            (r[x], g[x], b[x], e[x]) = (0, 0, 0, 0);
            if (!(maximum > 1e-12)) continue;
            // frexp(): maximum = m * 2^exponent with 0.5 <= m < 1.
            int exponent = Math.ILogB(maximum) + 1;
            double scale = Math.ScaleB(maximum, -exponent) * 256.0 / maximum;
            if (red > 0) r[x] = (byte)(int)(scale * Quantum.Scale * row[0]);
            if (grn > 0) g[x] = (byte)(int)(scale * Quantum.Scale * row[green]);
            if (blu > 0) b[x] = (byte)(int)(scale * Quantum.Scale * row[blue]);
            e[x] = (byte)(exponent + 128);
        }
    }

    /// <summary>HDRWriteRunlengthPixels()</summary>
    private static int Compress(ReadOnlySpan<byte> s, Span<byte> t)
    {
        const int MinimumRun = 4;
        int o = 0, p = 0;
        while (p < s.Length)
        {
            int run = 1, begin = p;
            for (; begin < s.Length; begin += run)
            {
                for (run = 1; begin + run < s.Length && run < 127 && s[begin + run] == s[begin];) run++;
                if (run >= MinimumRun) break;
            }
            if (run < MinimumRun) run = 0;
            if (begin - p is > 1 and < MinimumRun && s[(p + 1)..begin].IndexOfAnyExcept(s[p]) < 0)
            {
                t[o++] = (byte)(128 + begin - p);
                t[o++] = s[p];
                p = begin;
            }
            while (p < begin)
            {
                int n = Math.Min(begin - p, 128);
                t[o++] = (byte)n;
                s.Slice(p, n).CopyTo(t[o..]);
                o += n;
                p += n;
            }
            if (run < MinimumRun) continue;
            t[o++] = (byte)(128 + run);
            t[o++] = s[begin];
            p = begin + run;
        }
        return o;
    }
}
