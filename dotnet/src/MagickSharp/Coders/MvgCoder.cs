using System.Buffers;
using System.IO.Compression;
using System.Text;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>Magick Vector Graphics (coders/mvg.c): the text is drawn on a new canvas, and kept so that it can be written again.</summary>
internal sealed class MvgCoder : IImageCoder
{
    /// <summary>Largest canvas that a file may ask for, in pixels.</summary>
    private const double MaxCanvas = 67108864.0;

    public IReadOnlyList<string> Formats { get; } = ["MVG"];
    public bool CanWrite => true;

    /// <summary>A document is only read on request ("mvg:name"): neither its content nor its extension selects this format.</summary>
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => [Render(Encoding.UTF8.GetString(data.Span), settings)];

    /// <summary>Draws a document. The size of the canvas is -size, or else that of the first view box; -density scales it.</summary>
    public static Image Render(string text, MagickSettings settings)
    {
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        double width = size.Width, height = size.Height;
        bool fromFile = width == 0 || height == 0;
        if (fromFile) (width, height) = FindSize(text);
        if (width < 1 || height < 1) throw new MagickException("must specify image size");
        ImageAttributes scale = new();
        if (settings.Density is not null) ImageProperties.SetDensity(scale, settings.Density);
        double sx = scale.ResolutionX == 0.0 ? 1.0 : scale.ResolutionX / 96.0, sy = scale.ResolutionY == 0.0 ? 1.0 : scale.ResolutionY / 96.0;
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0.0 || sy <= 0.0) throw new MagickException("invalid geometry");
        (width, height) = (Math.Floor(sx * width), Math.Floor(sy * height));
        if (width < 1 || height < 1) throw new MagickException("must specify image size");
        if (width > int.MaxValue || height > int.MaxValue || fromFile && width * height > Limit(settings)) throw new MagickException("width or height exceeds limit");
        if (text.StartsWith('@')) throw new MagickException("improper image header");

        Image image = TextImageCoder.Canvas((int)width, (int)height, settings);
        try
        {
            DrawInfo info = BuiltinOperators.CreateDrawInfo(settings, patterns: false);
            info.Density = null;
            info.Affine = info.Affine with { Sx = sx, Sy = sy };
            info.Primitive = text;
            info.Untrusted = !Allowed(settings);
            MvgInterpreter.Draw(image, info);
            image.Attributes.Artifacts["mvg:vector-graphics"] = text;
            image.Attributes.Format = "MVG";
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static bool Allowed(MagickSettings settings) =>
        (settings.Option("svg:external-references") ?? settings.Option("mvg:external-references") ?? "").ToLowerInvariant() is "true" or "on" or "yes" or "1";

    private static double Limit(MagickSettings settings)
    {
        double limit = settings.Option("mvg:max-canvas-area") is { } text ? Lossy.JpegCoder.ParseSize(text) : 0;
        return double.IsFinite(limit) && limit >= 1.0 ? limit : MaxCanvas;
    }

    private static (double Width, double Height) FindSize(string text)
    {
        Span<double> v = stackalloc double[4];
        foreach (ReadOnlySpan<char> raw in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = raw.TrimStart(" \t");
            if (!line.StartsWith("viewbox", StringComparison.OrdinalIgnoreCase) || line.Length < 8 || line[7] is not (' ' or '\t')) continue;
            string numbers = line[7..].ToString().Replace(',', ' ');
            int count = 0;
            for (int p = 0; count < 4; count++)
            {
                v[count] = MvgReader.Value(numbers, p, out int end);
                if (end == p) break;
                p = end;
            }
            double w = v[2] - v[0], h = v[3] - v[1];
            if (count == 4 && double.IsFinite(w) && double.IsFinite(h) && w >= 1.0 && h >= 1.0) return (Math.Floor(w + 0.5), Math.Floor(h + 0.5));
        }
        return default;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (!images[0].Attributes.Artifacts.TryGetValue("mvg:vector-graphics", out string? text)) throw new MagickException("no image vector graphics");
        Encoding.UTF8.GetBytes(text, output);
    }
}

/// <summary>SVG through the renderer built into ImageMagick (coders/svg.c): the document is turned into MVG, which is then drawn.</summary>
internal sealed class SvgCoder : IImageCoder
{
    private const int MaxLength = 1 << 26;

    public IReadOnlyList<string> Formats { get; } = ["SVG", "SVGZ", "MSVG"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && Ascii.EqualsIgnoreCase(header[1..4], "svg"u8) || header.Length >= 5 && Ascii.EqualsIgnoreCase(header[1..5], "?xml"u8);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        if (data.Span.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B])) data = Inflate(data);
        SvgReader reader = new(settings);
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        Image image = MvgCoder.Render(reader.Convert(data.Span, size.Width, size.Height), settings);
        ImageAttributes a = image.Attributes;
        a.Format = "SVG";
        if (reader.Title is { } title) a.Properties["svg:title"] = title;
        if (reader.Comments is { } comments) a.Properties["svg:comment"] = comments;
        return [image];
    }

    private static byte[] Inflate(ReadOnlyMemory<byte> data)
    {
        try
        {
            using MemoryStream source = new(data.ToArray(), writable: false), target = new();
            using GZipStream zip = new(source, CompressionMode.Decompress);
            byte[] block = new byte[1 << 16];
            for (int n; (n = zip.Read(block)) > 0;)
            {
                if (target.Length + n > MaxLength) throw new MagickException("SVG document too large");
                target.Write(block, 0, n);
            }
            return target.ToArray();
        }
        catch (InvalidDataException e)
        {
            throw new MagickException($"corrupt compressed SVG: {e.Message}");
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (format != "SVGZ")
        {
            Encoding.UTF8.GetBytes(SvgWriter.Convert(images[0], settings), output);
            return;
        }
        using MemoryStream packed = new();
        using (GZipStream zip = new(packed, CompressionLevel.Optimal, leaveOpen: true)) zip.Write(Encoding.UTF8.GetBytes(SvgWriter.Convert(images[0], settings)));
        output.Write(packed.GetBuffer().AsSpan(0, (int)packed.Length));
    }
}
