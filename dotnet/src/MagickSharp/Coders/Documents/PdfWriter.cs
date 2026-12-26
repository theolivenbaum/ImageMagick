using System.Buffers;
using System.Globalization;
using System.Text;
using MagickSharp.Operators;
using static MagickSharp.Coders.Documents.DocumentText;

namespace MagickSharp.Coders.Documents;

/// <summary>Port of WritePDFImage() (coders/pdf.c): one image per page, with thumbnail and soft mask.</summary>
internal sealed class PdfWriter
{
    private const string Url = "https://imagemagick.org";
    private const int ObjectsPerImage = 14;

    private readonly PooledBufferWriter _output = new(1 << 18);
    private readonly List<int> _xref = [];
    private readonly MagickSettings _settings;
    private readonly bool _archive;

    private PdfWriter(MagickSettings settings, bool archive)
    {
        _settings = settings;
        _archive = archive;
    }

    /// <summary>The number of the object that was started last.</summary>
    private int Current => _xref.Count;

    public static void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        PdfWriter writer = new(settings, format == "PDFA");
        try
        {
            if (settings.Option("adjoin") == "false") images = [images[0]];
            writer.Write(images, format);
            output.Write(writer._output.WrittenSpan);
        }
        finally { writer._output.Dispose(); }
    }

    private void Text(string s) => _output.Write(s);

    private void Begin()
    {
        _xref.Add(_output.WrittenCount);
        Text($"{Current} 0 obj\n");
    }

    private void End() => Text("endobj\n");

    /// <summary>An object that is only a number: the length of the stream before it.</summary>
    private void Length(int value)
    {
        Begin();
        Text($"{value}\n");
        End();
    }

    private void Write(IReadOnlyList<Image> images, string format)
    {
        double version = 1.3;
        foreach (Image i in images) if (i.HasAlpha) version = 1.4;
        if (DocumentFilters.Parse(_settings.Compression) == DocumentCompression.Jpeg2000) version = 1.5;
        if (_archive) version = 1.6;
        foreach (Image i in images)
        {
            if (Profile(i) is not null)
            {
                ImageTypes.SetDirect(i);
                version = 1.7;
            }
            if (i.Colorspace != Colorspace.CMYK && !AlphaChannel.IsSrgbCompatible(i.Colorspace)) ColorspaceTransform.Convert(i, Colorspace.sRGB);
            ImageTypes.TrySetGray(i);
        }
        if (_settings.Option("pdf:version") is { } wanted) version = Math.Max(version, Math.Min(1.7, Formats.FormatSupport.Real(wanted)));
        Text($"%PDF-{CFormat.G(version, 2)}\n");
        if (_archive) _output.Write((ReadOnlySpan<byte>)[(byte)'%', 0xe2, 0xe3, 0xcf, 0xd3, (byte)'\n']);

        string now = Now(), title = _settings.Option("pdf:title") ?? new PathParts(images[0].Attributes.FileName).BaseName;
        Begin();
        Text("<<\n");
        if (_archive) Text($"/Metadata {Current + 1} 0 R\n");
        Text($"/Pages {Current + (_archive ? 2 : 1)} 0 R\n/Type /Catalog");
        if ("right-to-left".Equals(_settings.Option("pdf:page-direction"), StringComparison.OrdinalIgnoreCase)) Text("/ViewerPreferences<</PageDirection/R2L>>\n");
        Text("\n>>\n");
        End();
        if (_archive) Metadata(title, now);

        Begin();
        int pages = Current;
        Text($"<<\n/Type /Pages\n/Kids [ {Current + 1} 0 R ");
        int next = pages + ObjectsPerImage + 1;
        for (int i = 0; i + 1 < images.Count; i++, next += ObjectsPerImage)
        {
            if (Profile(images[i]) is not null && (Compression(images[i]) != DocumentCompression.Jpeg2000 || AlphaChannel.IsSrgbCompatible(images[i].Colorspace)))
                next += 2;
            Text($"{next} 0 R ");
        }
        Text($"]\n/Count {images.Count}\n>>\n");
        End();
        foreach (Image image in images) Page(image, pages, format);

        Begin();
        int info = Current;
        Text("<<\n");
        Value("Title", title);
        Value("Author", _settings.Option("pdf:author") ?? Url);
        Value("Creator", _settings.Option("pdf:creator") ?? Url);
        Value("Producer", _settings.Option("pdf:producer") ?? Url);
        Value("Subject", _settings.Option("pdf:subject") ?? "");
        Value("Keywords", _settings.Option("pdf:keywords") ?? "");
        Text($"/CreationDate (D:{Date("pdf:create-epoch"):yyyyMMddHHmmss})\n/ModDate (D:{Date("pdf:modify-epoch"):yyyyMMddHHmmss})\n>>\n");
        End();

        int offset = _output.WrittenCount - _xref[0] + (_archive ? 6 : 0) + 9;
        Text($"xref\n0 {Current + 1}\n0000000000 65535 f \n");
        foreach (int position in _xref) Text($"{position:d10} 00000 n \n");
        Text($"trailer\n<<\n/Size {Current + 1}\n/Info {info} 0 R\n/Root 1 0 R\n");
        if (_archive || _settings.Option("pdf:no-identifier") is { } o && Compositor.IsFalse(o))
        {
            string signature = ImageProperties.Signature(images[^1]);
            Text($"/ID [<{signature}> <{signature}>]\n");
        }
        Text($">>\nstartxref\n{offset}\n%%EOF\n");
    }

    private DateTime Date(string option)
        => _settings.Option(option) is { } text && Formats.FormatSupport.Real(text) is var seconds && seconds >= 1
            ? DateTime.UnixEpoch.AddSeconds(Math.Min(Math.Floor(seconds), 253402300799)) : DateTime.UtcNow;

    private DocumentCompression Compression(Image image)
        => DocumentFilters.Parse(_settings.Compression) is var c && c != DocumentCompression.Undefined ? c : DocumentFilters.Parse(image.Attributes.Compression);

    /// <summary>GetCompatibleColorProfile(): the ICC profile when it is for the colorspace of the image.</summary>
    private static byte[]? Profile(Image image)
    {
        if (!image.Attributes.Profiles.TryGetValue("icc", out byte[]? icc)) return null;
        Colorspace space = Colorspace.Undefined;
        if (icc.Length > 20)
            switch (CoderSupport.Latin1(icc.AsSpan(16, 4)))
            {
                case "XYZ ": space = Colorspace.XYZ; break;
                case "Lab ": space = Colorspace.Lab; break;
                case "Luv ": space = Colorspace.Luv; break;
                case "YCbr": space = Colorspace.YCbCr; break;
                case "RGB ": if (image.Colorspace is Colorspace.sRGB or Colorspace.RGB) return icc; break;
                case "GRAY": space = Colorspace.Gray; break;
                case "HSV ": space = Colorspace.HSV; break;
                case "CMYK": space = Colorspace.CMYK; break;
                case "CMY ": space = Colorspace.CMY; break;
            }
        return image.Colorspace == space ? icc : null;
    }

    private void Metadata(string title, string now)
    {
        Begin();
        string created = Stamp("pdf:create-epoch"), modified = Stamp("pdf:modify-epoch");
        string text = $"""
            <?xpacket begin="{'\uFEFF'}" id="W5M0MpCehiHzreSzNTczkc9d"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 4.0-c316 44.253921, Sun Oct 01 2006 17:08:23">
               <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                  <rdf:Description rdf:about=""
                        xmlns:xap="http://ns.adobe.com/xap/1.0/"
                        xmlns:dc="http://purl.org/dc/elements/1.1/"
                        xmlns:xapMM="http://ns.adobe.com/xap/1.0/mm/"
                        xmlns:pdf="http://ns.adobe.com/pdf/1.3/"
                        xmlns:pdfaid="http://www.aiim.org/pdfa/ns/id/">
                     <xap:CreateDate>{created}</xap:CreateDate>
                     <xap:ModifyDate>{modified}</xap:ModifyDate>
                     <xap:MetadataDate>{now}</xap:MetadataDate>
                     <xap:CreatorTool>{Escape(_settings.Option("pdf:creator") ?? Url)}</xap:CreatorTool>
                     <dc:format>application/pdf</dc:format>
                     <dc:title>
                       <rdf:Alt>
                          <rdf:li xml:lang="x-default">{Escape(title)}</rdf:li>
                       </rdf:Alt>
                     </dc:title>
                     <xapMM:DocumentID>uuid:6ec119d7-7982-4f56-808d-dfe64f5b35cf</xapMM:DocumentID>
                     <xapMM:InstanceID>uuid:a79b99b4-6235-447f-9f6c-ec18ef7555cb</xapMM:InstanceID>
                     <pdf:Producer>{Escape(_settings.Option("pdf:producer") ?? Url)}</pdf:Producer>
                     <pdf:Keywords>{Escape(_settings.Option("pdf:keywords") ?? "")}</pdf:Keywords>
                     <pdfaid:part>3</pdfaid:part>
                     <pdfaid:conformance>B</pdfaid:conformance>
                  </rdf:Description>
               </rdf:RDF>
            </x:xmpmeta>
            <?xpacket end="w"?>

            """;
        Text($"<<\n/Subtype /XML\n/Length {Encoding.UTF8.GetByteCount(text)}\n/Type /Metadata\n>>\nstream\n");
        _output.WriteUtf8(text);
        Text("\nendstream\n");
        End();

        string Stamp(string option) => Date(option).ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
        static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("\r", "&#xD;");
    }

    /// <summary>WritePDFValue(): UTF-16 in hexadecimal, or for PDF/A the text itself.</summary>
    private void Value(string keyword, string value)
    {
        if (value.Length == 0) return;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (_archive)
        {
            Text($"/{keyword} (");
            _output.WriteEscaped(bytes);
            Text(")\n");
            return;
        }
        StringBuilder hex = new($"/{keyword} <FEFF");
        // The original does not know characters beyond the first plane: it then takes the bytes for characters, but the last.
        if (value.AsSpan().ContainsAnyInRange('\ud800', '\udfff')) foreach (byte b in bytes.AsSpan(0, bytes.Length - 1)) hex.Append(((int)b).ToString("X4"));
        else foreach (char c in value) hex.Append(((int)c).ToString("X4"));
        Text(hex.Append(">\n").ToString());
    }

    private void Page(Image image, int parent, string format)
    {
        ImageAttributes a = image.Attributes;
        DocumentCompression compression = Compression(image);
        if (compression.IsFax() && (!ImageTypes.TrySetMonochrome(image) || image.HasAlpha)) compression = DocumentCompression.Rle;
        if (compression == DocumentCompression.Jpeg2000 && ImageFile.Find("JP2") is not { CanWrite: true })
        {
            _settings.Session.Warn($"delegate library support not built-in `{a.FileName}' (JP2)");
            compression = DocumentCompression.Rle;
        }
        // PDF/A does not allow these.
        if (_archive && compression is (DocumentCompression.Lzw or DocumentCompression.None)) compression = DocumentCompression.Rle;
        if (compression == DocumentCompression.Jpeg2000 && !AlphaChannel.IsSrgbCompatible(image.Colorspace)) ColorspaceTransform.Convert(image, Colorspace.sRGB);
        byte[]? icc = Profile(image);
        PageLayout layout = new(image, _settings, paged: format == "PDF", wholeUnits: true, divide: true);
        using IndexedImage? indexed = IndexedImage.ForWriter(image);
        int scene = a.Scene, extra = icc is null ? 0 : 2;
        byte[][] labels = a.Properties.TryGetValue("label", out string? label) ? SplitLines(label) : [];

        Begin();
        Text($"<<\n/Type /Page\n/Parent {parent} 0 R\n/Resources <<\n");
        if (labels.Length > 0) Text($"/Font << /F{scene} {Current + 4} 0 R >>\n");
        Text($"/XObject << /Im{scene} {Current + 5} 0 R >>\n/ProcSet {Current + 3} 0 R >>\n");
        string box = $"[0 0 {G(PageLayout.PointsPerInch * layout.Media.Width * Quantum.SafeReciprocal(layout.ResolutionX))} "
            + $"{G(PageLayout.PointsPerInch * layout.Media.Height * Quantum.SafeReciprocal(layout.ResolutionY))}]\n";
        Text($"/MediaBox {box}/CropBox {box}/Contents {Current + 1} 0 R\n/Thumb {Current + 8 + extra} 0 R\n>>\n");
        End();

        Begin();
        Text($"<<\n/Length {Current + 1} 0 R\n>>\nstream\n");
        int start = _output.WrittenCount;
        Text("q\n");
        for (int i = 0; i < labels.Length; i++)
        {
            Text($"BT\n/F{scene} {G(layout.PointSize)} Tf\n{layout.X} {G17((long)layout.Y + layout.Height + i * layout.PointSize + 12)} Td\n(");
            _output.WriteEscaped(labels[i], around: 1);
            Text(") Tj\nET\n");
        }
        Text($"{G(layout.ScaleX)} 0 0 {G(layout.ScaleY)} {layout.X} {layout.Y} cm\n/Im{scene} Do\nQ\n");
        int length = _output.WrittenCount - start;
        Text("\nendstream\n");
        End();
        Length(length);

        Begin();
        Text($"[ /PDF /Text /Image{(compression.IsFax() ? 'B' : indexed is null ? 'C' : 'I')} ]\n");
        End();

        Begin();
        Text("<<\n");
        if (labels.Length > 0) Text($"/Type /Font\n/Subtype /Type1\n/Name /F{scene}\n/BaseFont /Helvetica\n/Encoding /MacRomanEncoding\n");
        Text(">>\n");
        End();

        Begin();
        Text($"<<\n/Type /XObject\n/Subtype /Image\n/Name /Im{scene}\n");
        Filter(image, compression);
        Text($"/Width {image.Width}\n/Height {image.Height}\n/ColorSpace {Current + 2} 0 R\n/BitsPerComponent {(compression.IsFax() ? 1 : 8)}\n");
        if (image.HasAlpha) Text($"/SMask {Current + 7 + extra} 0 R\n");
        Text($"/Length {Current + 1} 0 R\n>>\nstream\n");
        start = _output.WrittenCount;
        Pixels(image, indexed, compression, a.Quality);
        length = _output.WrittenCount - start;
        Text("\nendstream\n");
        End();
        Length(length);

        Begin();
        (string device, int channels) = image.Colorspace == Colorspace.CMYK ? ("DeviceCMYK", 4)
            : compression.IsFax() || ImageTypes.IsGray(a.Type) ? ("DeviceGray", 1)
            : ("DeviceRGB", indexed is null || compression is DocumentCompression.Jpeg or DocumentCompression.Jpeg2000 ? 3 : 0);
        if (icc is null)
        {
            Text(channels != 0 ? $"/{device}\n" : $"[ /Indexed /{device} {indexed!.Count - 1} {Current + 3} 0 R ]\n");
            End();
        }
        else
        {
            Text($"[/ICCBased {Current + 1} 0 R]\n");
            End();
            Begin();
            Text($"<<\n/N {channels}\n/Filter /ASCII85Decode\n/Length {Current + 1} 0 R\n/Alternate /{device}\n>>\nstream\n");
            start = _output.WrittenCount;
            DocumentFilters.Ascii85(icc, _output);
            length = _output.WrittenCount - start - 1;
            Text("endstream\n");
            End();
            Length(length);
        }
        length = Thumbnail(image, compression, extra);

        Begin();
        Text("<<\n");
        if (indexed is null || compression.IsFax()) Text(">>\n");
        else
        {
            if (compression == DocumentCompression.None) Text("/Filter [ /ASCII85Decode ]\n");
            Text($"/Length {Current + 1} 0 R\n>>\nstream\n");
            start = _output.WrittenCount;
            byte[] map = Colormap(indexed);
            if (compression == DocumentCompression.None) DocumentFilters.Ascii85(map, _output);
            else _output.Write(map);
            length = _output.WrittenCount - start;
            Text("\nendstream\n");
        }
        End();
        // The original repeats the length of the stream before when there is none here.
        Length(length);

        Begin();
        Text("<<\n");
        if (!image.Blends) Text(">>\n");
        else
        {
            Text($"/Type /XObject\n/Subtype /Image\n/Name /Ma{scene}\n/Filter [ /{FilterName(compression is DocumentCompression.Jpeg or DocumentCompression.Jpeg2000 ? DocumentCompression.Rle : compression)} ]\n");
            Text($"/Width {image.Width}\n/Height {image.Height}\n/ColorSpace /DeviceGray\n/BitsPerComponent {(compression.IsFax() ? 1 : 8)}\n/Length {Current + 1} 0 R\n>>\nstream\n");
            start = _output.WrittenCount;
            byte[] alpha = AlphaSamples(image, out int count);
            DocumentFilters.Encode(compression, alpha.AsMemory(0, count), a.Quality, _output);
            ArrayPool<byte>.Shared.Return(alpha);
            length = _output.WrittenCount - start;
            Text("\nendstream\n");
        }
        End();
        Length(length);
    }

    /// <returns>The size of the stream.</returns>
    private int Thumbnail(Image image, DocumentCompression compression, int extra)
    {
        Rect size = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta(_settings.Option("pdf:thumbnail") is { } o && Compositor.IsTrue(o) ? "106x106+0+0>" : "1x1+0+0>", ref size);
        using Image tile = image.Clone();
        Resize.Thumbnail(tile, size.Width, size.Height);
        Begin();
        Text("<<\n");
        Filter(tile, compression);
        Text($"/Width {tile.Width}\n/Height {tile.Height}\n/ColorSpace {Current - 1 - extra} 0 R\n/BitsPerComponent {(compression.IsFax() ? 1 : 8)}\n");
        Text($"/Length {Current + 1} 0 R\n>>\nstream\n");
        int start = _output.WrittenCount;
        if (!compression.IsFax()) ImageTypes.TrySetGray(tile);
        using (IndexedImage? indexed = IndexedImage.ForWriter(tile)) Pixels(tile, indexed, compression, image.Attributes.Quality);
        int length = _output.WrittenCount - start;
        Text("\nendstream\n");
        End();
        Length(length);
        return length;
    }

    private static string FilterName(DocumentCompression compression) => compression switch
    {
        DocumentCompression.None => "ASCII85Decode",
        DocumentCompression.Jpeg => "DCTDecode",
        DocumentCompression.Jpeg2000 => "JPXDecode",
        DocumentCompression.Lzw => "LZWDecode",
        DocumentCompression.Zip => "FlateDecode",
        _ => "RunLengthDecode",
    };

    private void Filter(Image image, DocumentCompression compression)
    {
        if (compression.IsFax())
        {
            Text($"/Filter [ /CCITTFaxDecode ]\n/DecodeParms [ << /K -1 /BlackIs1 false /Columns {image.Width} /Rows {image.Height} >> ]\n");
            return;
        }
        Text($"/Filter [ /{FilterName(compression)} ]\n");
        if (compression is DocumentCompression.Jpeg or DocumentCompression.Jpeg2000 && image.Colorspace == Colorspace.CMYK) Text("/Decode [1 0 1 0 1 0 1 0]\n");
    }

    /// <summary>WritePDFPixels()</summary>
    private void Pixels(Image image, IndexedImage? indexed, DocumentCompression compression, int quality)
    {
        if (compression.IsFax()) { WriteGroup4(image, _output, minIsWhite: true); return; }
        if (compression is DocumentCompression.Jpeg or DocumentCompression.Jpeg2000)
        {
            WriteEmbedded(image, compression == DocumentCompression.Jpeg ? "JPEG" : "JP2", _settings, _output);
            return;
        }
        if (!ImageTypes.IsGray(image.Attributes.Type) && indexed is not null)
        {
            DocumentFilters.Encode(compression, indexed.Indices.AsMemory(0, image.Width * image.Height), quality, _output);
            return;
        }
        SampleLayout layout = ImageTypes.IsGray(image.Attributes.Type) ? SampleLayout.Gray : image.Colorspace == Colorspace.CMYK ? SampleLayout.Cmyk : SampleLayout.Rgb;
        byte[] samples = Samples(image, layout, out int length);
        try { DocumentFilters.Encode(compression, samples.AsMemory(0, length), quality, _output); }
        finally { ArrayPool<byte>.Shared.Return(samples); }
    }

    internal static byte[] Colormap(IndexedImage indexed)
    {
        byte[] map = new byte[indexed.Count * 3];
        for (int i = 0; i < indexed.Count; i++)
        {
            uint c = indexed.Colors[i];
            (map[3 * i], map[3 * i + 1], map[3 * i + 2]) = ((byte)c, (byte)(c >> 8), (byte)(c >> 16));
        }
        return map;
    }
}
