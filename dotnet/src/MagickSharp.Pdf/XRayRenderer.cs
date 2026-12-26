using System.Runtime.ExceptionServices;
using System.Globalization;
using System.Text;
using MagickSharp.Coders.Documents;
using XRay.Pdf;
using XRay.Pdf.Content;
using XRay.Pdf.Graphics;
using XRay.Pdf.Rendering;
using XRay.Pdf.Security;
using XRay.PS.PostScript;
using PageBitmap = XRay.Pdf.Rendering.Bitmap;

namespace MagickSharp.Pdf;

/// <summary>
/// Draws documents with X-Ray.Pdf, with the page geometry of Ghostscript. PostScript becomes a PDF first (X-Ray.PS): compared
/// with Ghostscript that is closer than the raster output of X-Ray.PS, and it takes any density.
/// </summary>
internal sealed class XRayRenderer : IDocumentRenderer
{
    private const long MaxPixels = 1L << 28;
    /// <summary>Pixels below which a page is not split among threads.</summary>
    private const int PixelsPerBand = 1 << 18;
    private const int MaxPages = 100_000;

    public List<Image> Render(DocumentRequest request)
    {
        try
        {
            ReadOnlyMemory<byte> pdf = request.IsPostScript ? ToPdf(request) : request.Data;
            return request.Colors == DocumentColors.Cmyk
                ? Render(request, pdf, new CmykPlanes(false), new CmykPlanes(true))
                : Render(request, pdf, null, null);
        }
        catch (Exception e) when (e is not (MagickException or OperationCanceledException))
        {
            if (e is AggregateException all) e = all.Flatten().InnerExceptions[0];
            if (e is MagickException or OperationCanceledException) ExceptionDispatchInfo.Throw(e);
            string message = e is PdfPasswordException ? "This file requires a password for access." : e.Message;
            throw new MagickException($"{(request.IsPostScript ? "Postscript" : "PDF")}DelegateFailed `{message}'");
        }
    }

    /// <summary>Runs the program and has its pages as a PDF.</summary>
    private static byte[] ToPdf(DocumentRequest request)
    {
        // Image programs take tens of operators per pixel (a 1080p one that the original writes: 50 to 100 million), and have a pixel per
        // point: the limit grows with the file and the page. An endless loop in a small file ends after a second.
        double points = request.Width * 72.0 / request.ResolutionX * (request.Height * 72.0 / request.ResolutionY);
        long operators = 20_000_000 + 32L * request.Data.Length + (long)(40 * Math.Clamp(points, 0, 1 << 23));
        XRay.PS.PdfSaveOptions options = new() { SuppressErrors = true, Limits = new() { MaxOperators = operators, MaxMemoryBytes = 1L << 28 } };
        byte[] data = request.CropToBoundingBox ? request.Data.ToArray() : [.. Encoding.ASCII.GetBytes(Control(request)), .. request.Data.Span];
        PsDocument document = PsDocument.FromBytes(data, Cancellation.Token);
        byte[] pdf = document.ToPdf(options, Cancellation.Token);
        // A program that never ends must fail, not show the pages that it drew until it was stopped.
        foreach (XRay.PS.ConversionWarning w in options.Warnings)
            if (w.Message.EndsWith(" exceeded", StringComparison.Ordinal)) throw new MagickException($"PostscriptDelegateFailed `{w.Message}'");
        return pdf;
    }

    /// <summary>The control file of ReadPSImage(). The page size, which Ghostscript has from its command line, comes before setpagedevice is disabled.</summary>
    private static string Control(DocumentRequest r)
        => "%!PS-Adobe-3.0\n"
            + string.Create(CultureInfo.InvariantCulture, $"<< /PageSize [ {r.Width * 72.0 / r.ResolutionX:0.######} {r.Height * 72.0 / r.ResolutionY:0.######} ] >> setpagedevice\n")
            + "/setpagedevice {pop} bind def\n"
            + string.Create(CultureInfo.InvariantCulture, $"{r.Scale:0.######} dup scale {r.OffsetX:0.######} {r.OffsetY:0.######} translate\n");

    private static PdfDocument Open(DocumentRequest request, ReadOnlyMemory<byte> pdf, IColorManagement? colors)
    {
        PdfOptions options = new PdfOptions().UseStandard14Fonts().UsePredefinedCMaps().UseManagedImageDecoding()
            .WithPassword(request.Password).WithMaxDecodedLength(1L << 29).WithMaxImagePixels(1L << 27);
        if (request.StopOnError) options.UseStrict();
        if (colors is null) options.UseIccColorManagement(); else options.UseColorManagement(colors);
        return new PdfEngine(options).Open(pdf);
    }

    private static List<Image> Render(DocumentRequest request, ReadOnlyMemory<byte> pdf, IColorManagement? colors, IColorManagement? black)
    {
        using PdfDocument document = Open(request, pdf, colors);
        using PdfDocument? second = black is null ? null : Open(request, pdf, black);
        int first = request.FirstPage, count = document.Pages.Count;
        if (first >= count) throw new MagickException($"PDFDelegateFailed `Requested FirstPage is greater than the number of pages in the file: {count}'");
        count = Math.Min(count - first, request.PageCount);
        if (count > MaxPages) throw new MagickException("list length exceeds limit");
        // The page tree is read on this thread; drawing is safe on several.
        Sheet[] sheets = new Sheet[count];
        long pixels = 0;
        for (int i = 0; i < count; i++)
        {
            sheets[i] = new(document.Pages[first + i], second?.Pages[first + i], request);
            pixels += (long)sheets[i].Width * sheets[i].Height;
            if (pixels > MaxPixels) throw new MagickException("width or height exceeds limit");
        }
        Image[] images = new Image[count];
        try
        {
            if (count >= RowParallel.MaxThreads && RowParallel.MaxThreads > 1) RowParallel.Run(count, RowParallel.MaxThreads, i => images[i] = sheets[i].Draw(request, 1));
            else for (int i = 0; i < count; i++) images[i] = sheets[i].Draw(request, RowParallel.MaxThreads);
        }
        catch
        {
            foreach (Image? image in images) image?.Dispose();
            throw;
        }
        return [.. images];
    }

    /// <summary>One page with its place in the image.</summary>
    private sealed class Sheet
    {
        private readonly PdfPage _page;
        private readonly PdfPage? _black;
        private readonly Matrix _transform;
        /// <summary>The part of the image that the page may paint, right and bottom exclusive.</summary>
        private readonly int _left, _top, _right, _bottom;

        /// <summary>
        /// Transparent pixels have a colour, too, which shows after -alpha off and in formats without alpha. It is white, but
        /// on pages with transparency, which Ghostscript composites apart, it is black in the rectangle around all marks.
        /// </summary>
        private readonly bool _blackens;

        public int Width { get; }
        public int Height { get; }

        public Sheet(PdfPage page, PdfPage? black, DocumentRequest request)
        {
            (_page, _black) = (page, black);
            PdfRectangle media = page.MediaBox, crop = page.CropBox, box = request.Box switch
            {
                DocumentBox.Crop => crop,
                DocumentBox.Trim when page.Dictionary.ContainsKey(new XRay.Pdf.Objects.CosName("TrimBox")) => page.TrimBox,
                _ => media,
            };
            if (!(box.Width > 0 && box.Height > 0)) box = media;
            // Single precision, as in Ghostscript: a page of 45 points with units of 0.7 is 31.5 pixels high, which makes 32.
            float unit = page.UserUnit is var u && u > 0 && double.IsFinite(u) ? (float)u : 1;
            double sx = request.ResolutionX / 72, sy = request.ResolutionY / 72;
            int rotation = page.Rotation;
            bool turned = rotation is 90 or 270;
            double width = (float)(turned ? box.Height : box.Width) * unit, height = (float)(turned ? box.Width : box.Height) * unit, x = 0, y = 0;
            double w = request.Width, h = request.Height;
            if (request.FitPage)
            {
                // Turned when that is the shape of the paper, then centred.
                double paperWidth = w / sx, paperHeight = h / sy;
                if (paperWidth > paperHeight ? width < height : paperWidth < paperHeight && width > height)
                {
                    (width, height) = (height, width);
                    rotation = (rotation + 270) % 360;
                }
                double scale = Math.Min(paperWidth / width, paperHeight / height);
                (x, y) = ((paperWidth - width * scale) / 2 * sx, (paperHeight - height * scale) / 2 * sy);
                (sx, sy) = (sx * scale, sy * scale);
            }
            else if (w == 0) (w, h) = (Pixels(width * sx), Pixels(height * sy));
            if (w * h > MaxPixels || w > int.MaxValue / 8 || h > int.MaxValue / 8) throw new MagickException("width or height exceeds limit");
            (Width, Height) = ((int)w, (int)h);
            (sx, sy) = (sx * unit, sy * unit);
            // The lower left corner of the page as it is seen stands in that of the image.
            h -= y;
            _transform = rotation switch
            {
                90 => new(0, sy, sx, 0, x - box.Bottom * sx, h - box.Right * sy),
                180 => new(-sx, 0, 0, sy, x + box.Right * sx, h - box.Top * sy),
                270 => new(0, -sy, -sx, 0, x + box.Top * sx, h + box.Left * sy),
                _ => new(sx, 0, 0, -sy, x - box.Left * sx, h + box.Bottom * sy),
            };
            _blackens = request.Colors == DocumentColors.Rgba && !request.IsPostScript && page.UsesTransparency();
            (_right, _bottom) = (Width, Height);
            // Without a crop box the drawing may leave the page where the image is larger.
            if (crop == media) return;
            PathPoint a = _transform.Transform(crop.Left, crop.Bottom), b = _transform.Transform(crop.Right, crop.Top);
            _left = Edge(Math.Floor(Math.Min(a.X, b.X)), Width);
            _right = Edge(Math.Ceiling(Math.Max(a.X, b.X)), Width);
            _top = Edge(Math.Floor(Math.Min(a.Y, b.Y)), Height);
            _bottom = Edge(Math.Ceiling(Math.Max(a.Y, b.Y)), Height);

            static double Pixels(double v) => Math.Max(Math.Floor(v + 0.5), 1);
            static int Edge(double v, int limit) => (int)Math.Clamp(v, 0, limit);
        }

        public Image Draw(DocumentRequest request, int threads)
        {
            DisplayLayers layers = request.ShowAnnotations ? DisplayLayers.All : DisplayLayers.Content;
            DisplayIntent intent = request.IsPrinted ? DisplayIntent.Print : DisplayIntent.View;
            ContentOptions content = new();
            DisplayList list = _page.CreateDisplayList(layers, intent, content);
            DisplayList? black = _black?.CreateDisplayList(layers, intent, content);
            Image image = request.Colors switch
            {
                DocumentColors.Cmyk => new(Width, Height, Colorspace.CMYK),
                DocumentColors.Bilevel => new(Width, Height, Colorspace.Gray, clear: false),
                _ => new(Width, Height, Colorspace.sRGB, hasAlpha: true, clear: false),
            };
            try
            {
                if (request.Colors == DocumentColors.Bilevel) image.MutablePixels.Fill(Quantum.Range);
                else if (image.HasAlpha) FillPaper(image);
                int width = _right - _left, height = _bottom - _top;
                if (width <= 0 || height <= 0) return image;
                // The first write of an image is not for several threads at once.
                image.MutableRow(0);
                int bands = (int)Math.Clamp((long)width * height / PixelsPerBand, 1, threads * 2);
                if (threads == 1) bands = 1;
                if (bands == 1) DrawBand(image, list, black, request, _top, _bottom);
                else
                {
                    RowParallel.Run(bands, threads,
                        i => DrawBand(image, list, black, request, _top + (int)((long)height * i / bands), _top + (int)((long)height * (i + 1) / bands)));
                }
                if (_blackens) Blacken(image);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private void Blacken(Image image)
        {
            int left = int.MaxValue, right = -1, top = -1, bottom = -1;
            for (int y = _top; y < _bottom; y++)
            {
                ReadOnlySpan<float> row = image.Row(y);
                int first = 0, last = Width - 1;
                while (first <= last && row[first * 4 + 3] == 0) first++;
                if (first > last) continue;
                while (row[last * 4 + 3] == 0) last--;
                (left, right) = (Math.Min(left, first), Math.Max(right, last));
                if (top < 0) top = y;
                bottom = y;
            }
            if (top < 0) return;
            RowParallel.For(bottom - top + 1, (right - left + 1) * 4L, y =>
            {
                Span<float> row = image.MutableRow(top + y)[(left * 4)..((right + 1) * 4)];
                for (; row.Length >= 4; row = row[4..]) if (row[3] == 0) row[..3].Clear();
            });
        }

        /// <summary>Transparent white, for the part of the image that the bitmap does not cover.</summary>
        private void FillPaper(Image image)
        {
            for (int y = 0; y < Height; y++)
            {
                if (y >= _top && y < _bottom && _left == 0 && _right == Width) continue;
                Span<float> row = image.MutableRow(y);
                row.Fill(Quantum.Range);
                for (int x = 3; x < row.Length; x += 4) row[x] = 0;
            }
        }

        private void DrawBand(Image image, DisplayList list, DisplayList? black, DocumentRequest request, int from, int to)
        {
            Cancellation.Check();
            using PageBitmap bitmap = Draw(list, request, from, to);
            using PageBitmap? second = black is null ? null : Draw(black, request, from, to);
            Span<float> levels = stackalloc float[256];
            for (int i = 0; i < 256; i++) levels[i] = i * 257f;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> source = bitmap.GetRow(y - from)[..((_right - _left) * 4)];
                Span<float> row = image.MutableRow(y).Slice(_left * image.Channels, (_right - _left) * image.Channels);
                if (second is not null) Inverted(source, second.GetRow(y - from), row, levels);
                else if (request.Colors == DocumentColors.Bilevel) Halftone.Apply(source, row, y, _left);
                else Straight(source, row, levels);
            }
        }

        private PageBitmap Draw(DisplayList list, DocumentRequest request, int from, int to)
        {
            PageBitmap bitmap = new(_right - _left, to - from);
            try
            {
                if (request.Colors != DocumentColors.Rgba) bitmap.Pixels.Fill(255);
                using SoftwareRasterizer rasterizer = new() { InterpolateImages = request.Interpolate };
                Matrix moved = new(_transform.A, _transform.B, _transform.C, _transform.D, _transform.E - _left, _transform.F - from);
                rasterizer.Render(list, bitmap, moved, request.AntiAlias && request.Colors != DocumentColors.Bilevel ? AntiAliasing.All : AntiAliasing.None);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        /// <summary>Premultiplied BGRA to RGBA.</summary>
        private static void Straight(ReadOnlySpan<byte> source, Span<float> row, ReadOnlySpan<float> levels)
        {
            while (source.Length >= 4 && row.Length >= 4)
            {
                int a = source[3];
                if (a == 255)
                {
                    row[0] = levels[source[2]];
                    row[1] = levels[source[1]];
                    row[2] = levels[source[0]];
                    row[3] = Quantum.Range;
                }
                else if (a != 0)
                {
                    // Eight bits a sample, as the PNG file of the original.
                    row[0] = levels[Math.Min((source[2] * 255 + a / 2) / a, 255)];
                    row[1] = levels[Math.Min((source[1] * 255 + a / 2) / a, 255)];
                    row[2] = levels[Math.Min((source[0] * 255 + a / 2) / a, 255)];
                    row[3] = levels[a];
                }
                else
                {
                    row[..3].Fill(Quantum.Range);
                    row[3] = 0;
                }
                source = source[4..];
                row = row[4..];
            }
        }

        private static void Inverted(ReadOnlySpan<byte> colors, ReadOnlySpan<byte> black, Span<float> row, ReadOnlySpan<float> levels)
        {
            while (colors.Length >= 4 && black.Length >= 4 && row.Length >= 4)
            {
                row[0] = levels[255 - colors[2]];
                row[1] = levels[255 - colors[1]];
                row[2] = levels[255 - colors[0]];
                row[3] = levels[255 - black[0]];
                colors = colors[4..];
                black = black[4..];
                row = row[4..];
            }
        }
    }
}
