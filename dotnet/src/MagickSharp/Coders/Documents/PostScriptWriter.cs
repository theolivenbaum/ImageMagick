using System.Buffers;
using System.Text;
using MagickSharp.Operators;
using static MagickSharp.Coders.Documents.DocumentText;

namespace MagickSharp.Coders.Documents;

/// <summary>Ports of WritePSImage(), WritePS2Image() and WritePS3Image(), which differ in the data they put on a page.</summary>
internal sealed partial class PostScriptWriter
{
    private const string HexDigits = "0123456789ABCDEF";

    private IBufferWriter<byte> _output;
    private readonly MagickSettings _settings;
    private readonly string _format;
    /// <summary>Whether this is a document of pages, "PS", "PS2" or "PS3", instead of a single encapsulated image.</summary>
    private readonly bool _paged;
    private readonly DocumentCompression _compression;
    private double _left, _bottom, _right, _top;

    private PostScriptWriter(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, string document, MagickSettings settings)
    {
        (_output, _settings, _format) = (output, settings, format);
        _paged = format == document;
        _compression = DocumentFilters.Parse(settings.Compression);
        if (_compression == DocumentCompression.Undefined) _compression = DocumentFilters.Parse(images[0].Attributes.Compression);
    }

    private void Text(string s) => _output.Write(s);

    private static string? Label(Image image) => image.Attributes.Properties.GetValueOrDefault("label");

    private static int LabelHeight(string? label, in PageLayout layout) => label is null ? 0 : (int)(Lines(label) * layout.PointSize + 12);

    /// <summary>"%%BoundingBox:" as it stands in the header, with the exact one.</summary>
    private string Bounds() => $"%%BoundingBox: {G17(Math.Ceiling(_left - 0.5))} {G17(Math.Ceiling(_bottom - 0.5))} {G17(Math.Floor(_right + 0.5))} {G17(Math.Floor(_top + 0.5))}\n";

    private string ExactBounds() => $"%%HiResBoundingBox: {G(_left)} {G(_bottom)} {G(_right)} {G(_top)}\n";

    private void ToRgb(Image image)
    {
        if (!AlphaChannel.IsSrgbCompatible(image.Colorspace)) ColorspaceTransform.Convert(image, Colorspace.sRGB);
    }

    /// <summary>The page as in "%%PageBoundingBox:" enlarges that of the document.</summary>
    private void Extend(in PageLayout layout, int labelHeight)
    {
        _left = Math.Min(_left, layout.X);
        _bottom = Math.Min(_bottom, layout.Y);
        _right = Math.Max(_right, (double)layout.X + layout.Width - 1);
        _top = Math.Max(_top, (double)layout.Y + ((long)layout.Height + labelHeight) - 1);
    }

    private void LabelProcedures(string? label, string font, double size)
    {
        if (label is null) return;
        Text($"  /{font} findfont pointsize scalefont setfont\n");
        for (int j = Lines(label) - 1; j >= 0; j--)
            Text($"  /label 512 string def\n  currentfile label readline pop\n  0 y {G(j * size + 12)} add moveto label show pop\n");
    }

    private void LabelData(string? label)
    {
        if (label is null) return;
        foreach (byte[] line in SplitLines(label))
        {
            _output.WriteEscaped(line, 510);
            Text(" \n");
        }
    }

    private void Placement(in PageLayout layout) => Text($"{layout.X} {layout.Y}\n{G(layout.ScaleX)} {G(layout.ScaleY)}\n{G(layout.PointSize)}\n");

    // ---- Level 1

    public static void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => new PostScriptWriter(images, output, format, "PS", settings).WriteLevel1(images, settings.Option("adjoin") != "false");

    private void WriteLevel1(IReadOnlyList<Image> images, bool adjoin)
    {
        int count = adjoin ? images.Count : 1;
        for (int i = 0; i < count; i++)
        {
            Image image = images[i];
            ToRgb(image);
            PageLayout layout = new(image, _settings, _paged, wholeUnits: true);
            string? label = Label(image);
            int labelHeight = LabelHeight(label, layout);
            if (i == 0) Header1(image, layout, label, labelHeight, count);
            Text($"%%Page:  1 {i + 1}\n%%PageBoundingBox: {layout.X} {layout.Y} {(long)layout.X + layout.Width} {(long)layout.Y + layout.Height + labelHeight}\n");
            Extend(layout, labelHeight);
            // Two percent signs too many, as in the original.
            if (label is not null) Text("%%%%PageResources: font Times-Roman\n");
            if (!_paged) Text("userdict begin\n");
            Text("DisplayImage\n");
            Placement(layout);
            LabelData(label);
            Data1(image);
            Text(_paged ? "%%PageTrailer\n" : "end\n%%PageTrailer\n");
        }
        Text("%%Trailer\n");
        if (count > 1)
        {
            Text($"%%BoundingBox: {G17(Math.Ceiling(_left - 0.5))} {G17(Math.Ceiling(_bottom - 0.5))} {G17(Math.Floor(_right - 0.5))} {G17(Math.Floor(_top - 0.5))}\n");
            Text(ExactBounds());
        }
        Text("%%EOF\n");
    }

    private void Header1(Image image, in PageLayout layout, string? label, int labelHeight, int count)
    {
        ImageAttributes a = image.Attributes;
        Text(_paged ? "%!PS-Adobe-3.0\n" : "%!PS-Adobe-3.0 EPSF-3.0\n");
        Text($"%%Creator: (ImageMagick)\n%%Title: ({Title(a.FileName)})\n%%CreationDate: ({Now()})\n");
        (_left, _bottom) = (layout.X, layout.Y);
        (_right, _top) = (layout.X + layout.ScaleX, layout.Y + (layout.ScaleY + labelHeight));
        Text(count > 1 ? "%%%%BoundingBox: (atend)\n" : Bounds() + ExactBounds());
        if (a.Profiles.TryGetValue("8bim", out byte[]? resources)) Resources(resources);
        if (label is not null) Text("%%DocumentNeededResources: font Times-Roman\n");
        Text("%%DocumentData: Clean7Bit\n%%LanguageLevel: 1\n");
        Text(_paged ? $"%%Orientation: Portrait\n%%PageOrder: Ascend\n%%Pages: {count}\n" : "%%Pages: 1\n");
        Text("%%EndComments\n\n%%BeginDefaults\n%%EndDefaults\n\n");
        if (_format is "EPI" or "EPSI" or "EPT") Preview(image);
        Text(PostScriptProcedures.Level1Prolog + "\n");
        LabelProcedures(label, "Times-Roman", layout.PointSize);
        Text(PostScriptProcedures.Level1Epilog + "\n");
        Text(_paged ? "  showpage\n} bind def\n%%EndProlog\n" : "} bind def\n%%EndProlog\n");
    }

    private void Resources(byte[] resources)
    {
        Text($"%BeginPhotoshop: {resources.Length}");
        for (int i = 0; i < resources.Length; i += 32)
        {
            Text("\n% ");
            Text(Convert.ToHexString(resources.AsSpan(i, Math.Min(32, resources.Length - i))));
        }
        Text("\n%EndPhotoshop\n");
    }

    /// <summary>
    /// A bitmap in comments. The original does not advance from the first pixel of a row, so that whole rows are black or
    /// white; so are they here.
    /// </summary>
    private void Preview(Image image)
    {
        Text($"%%BeginPreview: {image.Width} {image.Height} 1 {((image.Width + 7L >> 3) * image.Height + 35) / 36}\n%  ");
        using HexLines lines = new(_output, "%  ");
        Span<float> luma = stackalloc float[1];
        Span<float> pixel = stackalloc float[3];
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            if (image.IsGray) luma[0] = row[0];
            else { row[..3].CopyTo(pixel); SampleConversion.ToLuma(pixel, luma, 3); }
            int value = luma[0] >= 32767.5f ? 255 : 0;
            for (int x = 8; x <= image.Width; x += 8)
            {
                lines.Add(value);
                lines.Break(8);
            }
            if (image.Width % 8 is not 0 and var rest)
            {
                lines.Add(value & (0xff << (8 - rest)) & 0xff);
                lines.Break(8);
            }
        }
        lines.Finish();
        Text("\n%%EndPreview\n");
    }

    /// <summary>Two hexadecimal digits per byte in lines of just under 80 characters.</summary>
    private sealed class HexLines(IBufferWriter<byte> output, string prefix = "") : IDisposable
    {
        private readonly byte[] _line = ArrayPool<byte>.Shared.Rent(128);
        private int _n;

        public void Add(int value)
        {
            Span<byte> t = _line.AsSpan(_n, 2);
            t[1] = (byte)HexDigits[value & 15];
            t[0] = (byte)HexDigits[value >> 4 & 15];
            _n += 2;
        }

        /// <summary>Starts another line unless <paramref name="room"/> more characters fit.</summary>
        public void Break(int room)
        {
            if (_n + room < 80) return;
            Flush();
            if (prefix.Length > 0) output.Write(prefix);
        }

        private void Flush()
        {
            _line[_n++] = (byte)'\n';
            output.Write(_line.AsSpan(0, _n));
            _n = 0;
        }

        public void Finish()
        {
            if (_n > 0) Flush();
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_line);
    }

    /// <summary>Equal-sized groups of hexadecimal bytes in equal lines: what <see cref="HexLines"/> gives for them, in parallel.</summary>
    private void WriteHex(ReadOnlyMemory<byte> data, int group, int room)
    {
        if (data.Length == 0) return;
        // Groups are added until fewer than room characters are left of 80.
        int perLine = ((80 - room + 2 * group - 1) / (2 * group)) * group;
        int lines = (data.Length + perLine - 1) / perLine, width = 2 * perLine + 1;
        int size = CoderSupport.Size(2L * data.Length + lines);
        Memory<byte> target = _output.GetMemory(size)[..size];
        RowParallel.ForRange(lines, width, (from, to) =>
        {
            for (int i = from; i < to; i++)
            {
                ReadOnlySpan<byte> s = data.Span[(i * perLine)..];
                if (s.Length > perLine) s = s[..perLine];
                Span<byte> t = target.Span.Slice(i * width, 2 * s.Length + 1);
                Convert.TryToHexString(s, t, out _);
                t[^1] = (byte)'\n';
            }
        });
        _output.Advance(size);
    }

    private void Data1(Image image)
    {
        ImageAttributes a = image.Attributes;
        int width = image.Width, height = image.Height;
        ImageType type = _settings.ImageType == ImageType.TrueColor ? ImageType.Undefined : GrayType(image);
        if (ImageTypes.IsGray(type))
        {
            bool bilevel = type == ImageType.Bilevel;
            Text($"{width} {height}\n1\n1\n1\n{(bilevel ? 1 : 8)}\n");
            if (bilevel)
            {
                byte[] bits = Bits(image, 32767.5f, out int count);
                WriteHex(bits.AsMemory(0, count), 1, 2);
                ArrayPool<byte>.Shared.Return(bits);
                return;
            }
            byte[] gray = Samples(image, SampleLayout.Gray, out int length);
            WriteHex(gray.AsMemory(0, length), 1, 8);
            ArrayPool<byte>.Shared.Return(gray);
            return;
        }
        bool runs = _compression == DocumentCompression.Rle;
        using IndexedImage? indexed = image.HasAlpha ? null : IndexedImage.ForWriter(image);
        if (indexed is null)
        {
            Text($"{width} {height}\n0\n{(runs ? 1 : 0)}\n");
            if (runs) ColorRuns(image);
            else
            {
                byte[] samples = OpaqueSamples(image, out int length);
                WriteHex(samples.AsMemory(0, length), 3, 6);
                ArrayPool<byte>.Shared.Return(samples);
            }
        }
        else
        {
            Text($"{width} {height}\n1\n{(runs ? 1 : 0)}\n0\n");
            Colormap(indexed);
            ReadOnlyMemory<byte> indices = indexed.Indices.AsMemory(0, width * height);
            if (runs) IndexRuns(indices.Span, width);
            else WriteHex(indices, 1, 4);
        }
        _output.WriteByte('\n');
    }

    private void Colormap(IndexedImage indexed)
    {
        Text($"{indexed.Count}\n");
        byte[] map = PdfWriter.Colormap(indexed);
        for (int i = 0; i < map.Length; i += 3) Text(Convert.ToHexString(map.AsSpan(i, 3)) + "\n");
    }

    /// <summary>IdentifyImageCoderGrayType()</summary>
    private static ImageType GrayType(Image image)
        => image.Attributes.Properties.TryGetValue("colorspace:auto-grayscale", out string? auto) && Compositor.IsFalse(auto)
            ? ImageType.Undefined : ImageTypes.IdentifyGray(image);

    /// <summary>One bit per pixel, set for light ones, in a rented array.</summary>
    private static byte[] Bits(Image image, float threshold, out int length)
    {
        int bytes = (image.Width + 7) / 8, n = image.Channels;
        length = CoderSupport.Size((long)bytes * image.Height);
        byte[] target = ArrayPool<byte>.Shared.Rent(length);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(image.Width);
            Span<float> luma = scratch.AsSpan(0, image.Width);
            for (int y = from; y < to; y++)
            {
                SampleConversion.SelectChannels(image, y, luma, SampleLayout.Gray);
                Span<byte> t = target.AsSpan(y * bytes, bytes);
                ReadOnlySpan<float> s = luma;
                for (int i = 0; i < t.Length; i++)
                {
                    int value = 0, count = Math.Min(8, s.Length);
                    for (int k = 0; k < count; k++) if (s[k] >= threshold) value |= 0x80 >> k;
                    t[i] = (byte)value;
                    s = s[count..];
                }
            }
            ArrayPool<float>.Shared.Return(scratch);
        });
        return target;
    }

    private void IndexRuns(ReadOnlySpan<byte> indices, int width)
    {
        using HexLines lines = new(_output);
        for (; indices.Length > 0; indices = indices[width..])
        {
            byte index = indices[0];
            int length = 255;
            for (int x = 0; x < width; x++)
            {
                if (index == indices[x] && length < 255 && x < width - 1) length++;
                else
                {
                    if (x > 0)
                    {
                        lines.Add(index);
                        lines.Add(length);
                        lines.Break(6);
                    }
                    length = 0;
                }
                index = indices[x];
            }
            lines.Add(index);
            lines.Add(length);
            lines.Break(6);
        }
        lines.Finish();
    }

    private void ColorRuns(Image image)
    {
        using HexLines lines = new(_output);
        int n = image.Channels;
        bool gray = image.IsGray, alpha = image.HasAlpha;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y), pixel = row[..n];
            int length = 255, last = image.Width - 1;
            for (int x = 0, i = 0; x <= last; x++, i += n)
            {
                ReadOnlySpan<float> p = row.Slice(i, n);
                if (length < 255 && x < last && p.SequenceEqual(pixel)) length++;
                else
                {
                    // Whether a run is transparent is asked of the pixel after it, as in the original.
                    if (x > 0) Packet(lines, pixel, gray, alpha && length != 0 && p[n - 1] == Quantum.Transparent, length);
                    length = 0;
                }
                pixel = p;
            }
            // At the end of a row that is the first pixel of the next one, or whatever follows the last row.
            bool transparent = alpha && length != 0 && y + 1 < image.Height && image.Row(y + 1)[n - 1] == Quantum.Transparent;
            Packet(lines, pixel, gray, transparent, length);
        }
        lines.Finish();

        static void Packet(HexLines lines, ReadOnlySpan<float> pixel, bool gray, bool transparent, int length)
        {
            lines.Add(transparent ? 255 : Quantum.ToByte(pixel[0]));
            lines.Add(transparent ? 255 : Quantum.ToByte(pixel[gray ? 0 : 1]));
            lines.Add(transparent ? 255 : Quantum.ToByte(pixel[gray ? 0 : 2]));
            lines.Add(length);
            lines.Break(10);
        }
    }
}
