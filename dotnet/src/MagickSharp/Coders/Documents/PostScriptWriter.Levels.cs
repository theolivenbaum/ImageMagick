using System.Buffers;
using System.Text;
using MagickSharp.Operators;
using static MagickSharp.Coders.Documents.DocumentText;

namespace MagickSharp.Coders.Documents;

internal sealed partial class PostScriptWriter
{
    /// <summary>MagickLibVersionText of the version that is ported.</summary>
    private const string LibraryVersion = "7.1.2";

    private static bool IsBinary(DocumentCompression c) => c is DocumentCompression.Fax or DocumentCompression.Group4 or DocumentCompression.Jpeg
        or DocumentCompression.Lzw or DocumentCompression.Rle or DocumentCompression.Zip;

    /// <summary>Puts "%%BeginData:" with the length in front of what <paramref name="write"/> writes.</summary>
    private void Measured(string kind, Action write)
    {
        IBufferWriter<byte> output = _output;
        using PooledBufferWriter body = new(1 << 18);
        _output = body;
        try { write(); }
        finally { _output = output; }
        _output.WriteByte('%');
        Text($"%BeginData:{body.WrittenCount,13} {kind} Bytes\n");
        _output.Write(body.WrittenSpan);
        Text("%%EndData\n");
    }

    // ---- Level 2

    public static void WriteLevel2(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => new PostScriptWriter(images, output, format, "PS2", settings).WriteLevel2(images, settings.Option("adjoin") != "false");

    private void WriteLevel2(IReadOnlyList<Image> images, bool adjoin)
    {
        int count = adjoin ? images.Count : 1;
        for (int i = 0; i < count; i++)
        {
            Image image = images[i];
            PageLayout layout = new(image, _settings, paged: false, wholeUnits: false);
            string? label = Label(image);
            int labelHeight = LabelHeight(label, layout);
            if (i == 0) Header2(image, layout, label, labelHeight, count);
            Text($"%%Page:  1 {i + 1}\n%%PageBoundingBox: {layout.X} {layout.Y} {(long)layout.X + layout.Width} {(long)layout.Y + layout.Height + labelHeight}\n");
            Extend(layout, labelHeight);
            if (label is not null) Text("%%PageResources: font Helvetica\n");
            if (!_paged) Text("userdict begin\n");
            Measured(_compression == DocumentCompression.None ? "ASCII" : "Binary", () =>
            {
                Text("DisplayImage\n");
                Placement(layout);
                LabelData(label);
                Data2(image);
                _output.WriteByte('\n');
            });
            Text(_paged ? "%%PageTrailer\n" : "end\n%%PageTrailer\n");
        }
        Text("%%Trailer\n" + Bounds() + ExactBounds() + "%%EOF\n");
    }

    private void Header2(Image image, in PageLayout layout, string? label, int labelHeight, int count)
    {
        bool cmyk = image.Colorspace == Colorspace.CMYK;
        Text(_paged ? "%!PS-Adobe-3.0\n" : "%!PS-Adobe-3.0 EPSF-3.0\n");
        Text($"%%Creator: (ImageMagick)\n%%Title: ({Title(image.Attributes.FileName)})\n%%CreationDate: ({Now()})\n");
        (_left, _bottom) = (layout.X, layout.Y);
        (_right, _top) = ((double)layout.X + layout.Width, (double)layout.Y + layout.Height + labelHeight);
        Text(count > 1 ? "%%BoundingBox: (atend)\n" : Bounds() + ExactBounds());
        if (label is not null) Text("%%DocumentNeededResources: font Helvetica\n");
        Text("%%LanguageLevel: 2\n");
        Text(_paged ? $"%%Orientation: Portrait\n%%PageOrder: Ascend\n%%Pages: {count}\n" : "%%Pages: 1\n");
        if (cmyk) Text("%%DocumentProcessColors: Cyan Magenta Yellow Black\n");
        Text("%%EndComments\n\n%%BeginDefaults\n%%EndDefaults\n\n");
        string filter = _compression switch
        {
            DocumentCompression.None => "/ASCII85Decode filter",
            DocumentCompression.Jpeg => "/DCTDecode filter",
            DocumentCompression.Lzw => "/LZWDecode filter",
            DocumentCompression.Fax or DocumentCompression.Group4 => " ",
            _ => "/RunLengthDecode filter",
        };
        Text(PostScriptProcedures.Level2Prolog.Replace("%s", filter) + "\n");
        LabelProcedures(label, "Helvetica", layout.PointSize);
        Text(PostScriptProcedures.Level2Epilog + "\n");
        Text(_paged ? "  showpage\n} bind def\n%%EndProlog\n" : "} bind def\n%%EndProlog\n");
    }

    private void Data2(Image image)
    {
        int width = image.Width, height = image.Height, cmyk = image.Colorspace == Colorspace.CMYK ? 1 : 0;
        bool fax = _compression.IsFax();
        // Zip is not known here: such images get run lengths.
        DocumentCompression filter = _compression is DocumentCompression.None or DocumentCompression.Lzw ? _compression : DocumentCompression.Rle;
        if (fax || _settings.ImageType != ImageType.TrueColor && ImageTypes.IsGray(GrayType(image)))
        {
            Text($"{width} {height}\n1\n{cmyk}\n{(fax ? 0 : 1)}\n0\n{(fax ? 1 : 8)}\n");
            if (fax) WriteGroup4(image, _output);
            else if (_compression == DocumentCompression.Jpeg) WriteEmbedded(image, "JPEG", _settings, _output);
            else Encode(filter, Samples(image, SampleLayout.Gray, out int length), length, image);
            return;
        }
        int plain = _compression == DocumentCompression.None ? 1 : 0;
        using IndexedImage? indexed = _compression == DocumentCompression.Jpeg || image.HasAlpha ? null : IndexedImage.ForWriter(image);
        if (indexed is null)
        {
            Text($"{width} {height}\n0\n{cmyk}\n{plain}\n");
            if (_compression == DocumentCompression.Jpeg) WriteEmbedded(image, "JPEG", _settings, _output);
            else Encode(filter, OpaqueSamples(image, out int length), length, image);
            return;
        }
        Text($"{width} {height}\n1\n{cmyk}\n{plain}\n");
        Colormap(indexed);
        DocumentFilters.Encode(filter, indexed.Indices.AsMemory(0, width * height), image.Attributes.Quality, _output);
    }

    /// <summary>Encodes and returns a rented array.</summary>
    private void Encode(DocumentCompression filter, byte[] samples, int length, Image image)
    {
        try { DocumentFilters.Encode(filter, samples.AsMemory(0, length), image.Attributes.Quality, _output); }
        finally { ArrayPool<byte>.Shared.Return(samples); }
    }

    // ---- Level 3

    public static void WriteLevel3(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => new PostScriptWriter(images, output, format, "PS3", settings).WriteLevel3(images, settings.Option("adjoin") != "false");

    /// <summary>Codes of the procedure ByteStreamDecodeFilter. Anything it does not know is ASCII85.</summary>
    private static int FilterCode(DocumentCompression c) => c switch
    {
        DocumentCompression.Fax or DocumentCompression.Group4 => 1,
        DocumentCompression.Jpeg => 2,
        DocumentCompression.Lzw => 3,
        DocumentCompression.Rle => 4,
        DocumentCompression.Zip => 5,
        _ => 0,
    };

    private void WriteLevel3(IReadOnlyList<Image> images, bool adjoin)
    {
        int count = adjoin ? images.Count : 1;
        DocumentCompression compression = _compression;
        if (compression.IsFax() && (!ImageTypes.TrySetMonochrome(images[0]) || images[0].HasAlpha)) compression = DocumentCompression.Rle;
        if (!IsBinary(compression)) compression = DocumentCompression.None;
        for (int i = 0; i < count; i++)
        {
            Image image = images[i];
            PageLayout layout = new(image, _settings, paged: false, wholeUnits: false);
            string? label = Label(image);
            int labelHeight = LabelHeight(label, layout);
            bool cmyk = image.Colorspace == Colorspace.CMYK;
            if (!cmyk) ToRgb(image);
            bool gray = ImageTypes.IsGray(GrayType(image));
            bool grayPath = gray && !cmyk && _settings.ImageType is not (ImageType.TrueColor or ImageType.TrueColorAlpha or ImageType.ColorSeparation or ImageType.ColorSeparationAlpha);
            // Fax data only for gray images.
            DocumentCompression filter = !grayPath && compression.IsFax() ? DocumentCompression.None : compression;
            string kind = IsBinary(filter) ? "BINARY" : "ASCII";
            double right = layout.X + layout.ScaleX, top = layout.Y + layout.ScaleY + labelHeight;
            if (i == 0)
            {
                (_left, _bottom, _right, _top) = (layout.X, layout.Y, right, top);
                Header3(image, layout, label, count, cmyk, gray);
            }
            Text($"%%Page: 1 {i + 1}\n%%PageBoundingBox: {layout.X} {layout.Y} {(long)layout.X + layout.Width} {(long)layout.Y + layout.Height + labelHeight}\n");
            if (cmyk) Text("%%PageProcessColors: Cyan Magenta Yellow Black\n");
            else if (gray) Text("%%PageProcessColors: Black\n");
            (_left, _bottom) = (Math.Min(_left, layout.X), Math.Min(_bottom, layout.Y));
            (_right, _top) = (Math.Max(_right, right), Math.Max(_top, top));
            if (label is not null) Text("%%PageResources: font Helvetica\n");
            Text("/ClipImage {} def\n");
            if (!_paged) Text("userdict begin\n");
            if (image.HasAlpha) Mask3(image, filter);
            Measured(kind, () =>
            {
                Text("DisplayImage\n");
                Placement(layout);
                if (label is not null) foreach (byte[] line in SplitLines(label)) Label3(line);
                Text($"false\n{(_paged ? "true" : "false")}\n{image.Width} {image.Height}\n{(cmyk ? 1 : 0)}\n{(image.HasAlpha ? "true" : "false")}\n");
                Text(_settings.Option("ps3:imagemask") is not null && ImageTypes.TrySetMonochrome(image) ? "true\n" : "false\n");
                Data3(image, filter, grayPath);
                _output.WriteByte('\n');
            });
            Text(_paged ? "%%PageTrailer\n" : "end\n%%PageTrailer\n");
        }
        Text("%%Trailer\n");
        if (count > 1) Text(ShortBounds() + ExactBounds());
        Text("%%EOF\n");
    }

    private string ShortBounds() => $"%%BoundingBox: {G(Math.Ceiling(_left - 0.5))} {G(Math.Ceiling(_bottom - 0.5))} {G(Math.Floor(_right + 0.5))} {G(Math.Floor(_top + 0.5))}\n";

    private void Header3(Image image, in PageLayout layout, string? label, int count, bool cmyk, bool gray)
    {
        Text(_paged ? "%!PS-Adobe-3.0\n" : "%!PS-Adobe-3.0 EPSF-3.0\n");
        Text($"%%Creator: ImageMagick {LibraryVersion}\n%%Title: {Title(image.Attributes.FileName)}\n%%CreationDate: {Now()}\n");
        const string Process = "%%DocumentProcessColors: Cyan Magenta Yellow Black\n";
        if (count > 1) Text("%%BoundingBox: (atend)\n%%HiResBoundingBox: (atend)\n");
        else Text(ShortBounds() + ExactBounds() + (cmyk ? Process : gray ? "%%DocumentProcessColors: Black\n" : ""));
        if (label is not null) Text("%%DocumentNeededResources: font Helvetica\n");
        Text("%%LanguageLevel: 3\n");
        Text(_paged ? $"%%Orientation: Portrait\n%%PageOrder: Ascend\n%%Pages: {count}\n" : "%%Pages: 1\n");
        if (cmyk) Text(Process);
        Text("%%EndComments\n%%BeginProlog\n" + PostScriptProcedures.Level3Prolog + "\n");
        if (label is not null)
        {
            Text("\n  %% Labels.\n  /Helvetica  findfont pointsize scalefont setfont\n");
            for (int j = Lines(label) - 1; j >= 0; j--)
                Text($"  currentfile buffer readline pop token pop\n  0 y {G(j * layout.PointSize + 12)} add moveto show pop\n");
        }
        Text(PostScriptProcedures.Level3Epilog + "\n%%EndProlog\n");
    }

    /// <summary>WritePS3Label(): a PostScript string of at most 510 characters.</summary>
    private void Label3(ReadOnlySpan<byte> label)
    {
        StringBuilder b = new("(");
        foreach (byte c in label)
        {
            int size = c is (byte)'(' or (byte)')' or (byte)'\\' ? 2 : c is < 32 or > 126 ? 4 : 1;
            if (b.Length + 1 + size > 510) break;
            if (size > 1) b.Append('\\');
            if (size == 4) b.Append(Convert.ToString(c, 8).PadLeft(3, '0'));
            else b.Append((char)c);
        }
        Text(b.Append(")\n").ToString());
    }

    /// <summary>WritePS3MaskImage(): the alpha channel as a bitmap.</summary>
    private void Mask3(Image image, DocumentCompression filter)
    {
        // The mask is never a JPEG image.
        if (filter == DocumentCompression.Jpeg) filter = DocumentCompression.None;
        Measured(IsBinary(filter) ? "BINARY" : "ASCII", () =>
        {
            Text($"currentfile {image.Width} {image.Height} {FilterCode(filter)} ByteStreamDecodeFilter\n/ReusableStreamDecode filter\n");
            using Image selected = image.Clone();
            selected.Attributes.ChannelMask = ChannelMask.Alpha;
            using Image mask = ColorOperations.Separate(selected)[0];
            ImageTypes.SetType(mask, ImageType.Bilevel, _settings);
            if (filter.IsFax()) WriteGroup4(mask, _output);
            else Channel3(mask, filter);
            _output.WriteByte('\n');
        });
        Text("/mask_stream exch def\n");
    }

    /// <summary>SerializeImageChannel(): gray samples, or for black and white images one bit that is set for black.</summary>
    private void Channel3(Image image, DocumentCompression filter)
    {
        if (!ImageTypes.TrySetMonochrome(image)) { Encode(filter, Samples(image, SampleLayout.Gray, out int length), length, image); return; }
        byte[] bits = Bits(image, float.Epsilon, out int count);
        int rest = image.Width % 8, bytes = (image.Width + 7) / 8;
        for (int i = 0; i < count; i++) bits[i] ^= 0xff;
        if (rest != 0) for (int i = bytes - 1; i < count; i += bytes) bits[i] &= (byte)(0xff << (8 - rest));
        Encode(filter, bits, count, image);
    }

    private void Data3(Image image, DocumentCompression filter, bool gray)
    {
        int code = FilterCode(filter);
        if (gray)
        {
            Text($"1\n{code}\n0\n{(ImageTypes.TrySetMonochrome(image) ? 1 : 8)}\n");
            if (filter == DocumentCompression.Jpeg) WriteEmbedded(image, "JPEG", _settings, _output);
            else if (filter.IsFax()) WriteGroup4(image, _output);
            else Channel3(image, filter);
            return;
        }
        using IndexedImage? indexed = filter == DocumentCompression.Jpeg ? null : IndexedImage.ForWriter(image);
        if (indexed is null)
        {
            Text($"0\n{code}\n");
            if (filter == DocumentCompression.Jpeg) { WriteEmbedded(image, "JPEG", _settings, _output); return; }
            Encode(filter, Samples(image, image.ColorChannels == 4 ? SampleLayout.Cmyk : SampleLayout.Rgb, out int length), length, image);
            return;
        }
        Text($"1\n{code}\n{indexed.Count}\n");
        byte[] map = PdfWriter.Colormap(indexed);
        if (IsBinary(filter)) _output.Write(map); else DocumentFilters.Ascii85(map, _output);
        DocumentFilters.Encode(filter, indexed.Indices.AsMemory(0, image.Width * image.Height), image.Attributes.Quality, _output);
    }
}
