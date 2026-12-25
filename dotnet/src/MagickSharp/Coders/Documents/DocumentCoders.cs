using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterDocuments(List<IImageCoder> coders)
        {
            coders.Add(new Documents.PdfCoder());
            coders.Add(new Documents.PsCoder());
            coders.Add(new Documents.Ps2Coder());
            coders.Add(new Documents.Ps3Coder());
            coders.Add(new Documents.EptCoder());
        }
    }
}

namespace MagickSharp.Coders.Documents
{
    /// <summary>Portable Document Format (coders/pdf.c).</summary>
    internal sealed class PdfCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["PDF", "AI", "EPDF", "PDFA", "POCKETMOD"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> h) => h.StartsWith("%PDF-"u8);
        public bool TrustsExtension(string format) => format != "POCKETMOD";

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => DocumentReader.ReadPdf(data, format, settings);

        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        {
            if (format != "POCKETMOD") { PdfWriter.Write(images, output, format, settings); return; }
            List<Image> sheets = Fold(images, settings);
            try { PdfWriter.Write(sheets, output, format, settings); }
            finally { foreach (Image i in sheets) i.Dispose(); }
        }

        /// <summary>WritePOCKETMODImage(): eight pages on a sheet, arranged so that it folds to a booklet.</summary>
        private static List<Image> Fold(IReadOnlyList<Image> images, MagickSettings settings)
        {
            ReadOnlySpan<int> order = [1, 2, 3, 4, 0, 7, 6, 5];
            List<Image> sheets = [], pages = [], arranged = [];
            string name = images[0].Attributes.FileName;
            try
            {
                for (int first = 0; first < images.Count; first += 8)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        bool blank = first + i >= images.Count;
                        Image page = (blank ? pages[0] : images[first + i]).Clone();
                        pages.Add(page);
                        if (blank)
                        {
                            page.Attributes.Background = PixelColor.FromBytes(255, 255, 255);
                            for (int y = 0; y < page.Height; y++)
                            {
                                Span<float> row = page.MutableRow(y);
                                for (int x = 0; x < row.Length; x += page.Channels) page.SetPixel(row.Slice(x, page.Channels), page.Attributes.Background);
                            }
                        }
                        else
                        {
                            if (i is 0 or 5 or 6 or 7) Shear.Rotate(page, 180);
                            AlphaChannel.Apply(page, AlphaChannelOption.Remove);
                        }
                        page.Attributes.Scene = i;
                    }
                    foreach (int i in order) arranged.Add(pages[i].Clone());
                    MontageSettings montage = new() { Geometry = "877x1240+0+0", Tile = "4x2", BorderWidth = 2, Drawing = settings.Clone() };
                    montage.Drawing.BorderColor = PixelColor.FromBytes(0, 0, 0);
                    sheets.AddRange(Montage.Create(arranged, montage));
                    Clear(pages);
                    Clear(arranged);
                }
                foreach (Image sheet in sheets) sheet.Attributes.FileName = name;
                return sheets;
            }
            catch { Clear(sheets); throw; }
            finally { Clear(pages); Clear(arranged); }

            static void Clear(List<Image> list)
            {
                foreach (Image i in list) i.Dispose();
                list.Clear();
            }
        }
    }

    /// <summary>PostScript, Level 1 when written (coders/ps.c).</summary>
    internal sealed class PsCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["PS", "EPI", "EPS", "EPSF", "EPSI"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> h) => h.StartsWith("%!"u8) || h.StartsWith("\u0004%!"u8);
        public bool TrustsExtension(string format) => true;
        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => DocumentReader.ReadPostScript(data, format, settings);
        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => PostScriptWriter.Write(images, output, format, settings);
    }

    /// <summary>PostScript Level 2 (coders/ps2.c), only written.</summary>
    internal sealed class Ps2Coder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["PS2", "EPS2"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> h) => false;
        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => throw new MagickException($"no decode delegate for this image format `{format}'");
        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => PostScriptWriter.WriteLevel2(images, output, format, settings);
    }

    /// <summary>PostScript Level 3 (coders/ps3.c), only written.</summary>
    internal sealed class Ps3Coder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["PS3", "EPS3"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> h) => false;
        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => throw new MagickException($"no decode delegate for this image format `{format}'");
        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => PostScriptWriter.WriteLevel3(images, output, format, settings);
    }

    /// <summary>Encapsulated PostScript with a TIFF preview (coders/ept.c).</summary>
    internal sealed class EptCoder : IImageCoder
    {
        private const uint Magic = 0xc6d3d0c5;
        private const int HeaderSize = 30, PreviewSize = 512;

        public IReadOnlyList<string> Formats { get; } = ["EPT", "EPT2", "EPT3"];
        public bool CanWrite => true;
        public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(h) == Magic;

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            ReadOnlySpan<byte> d = data.Span;
            if (d.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(d) != Magic) throw new MagickException("improper image header `'");
            ReadOnlyMemory<byte> script = Section(4), tiff = Section(20);
            if (script.Length == 0 && tiff.Length == 0) throw new MagickException("improper image header `'");
            MagickSettings first = settings.Clone();
            (first.FirstScene, first.SceneCount) = (0, 1);
            List<Image> images = [];
            // As the original, go on with the part that can be read.
            if (script.Length > 0) Add(() => ImageFile.Read(script, "EPS", first));
            if (tiff.Length > 0) Add(() => ImageFile.Read(tiff, "TIFF", first));
            if (images.Count == 0) throw new MagickException("insufficient image data in file `'");
            for (int i = 0; i < images.Count; i++) images[i].Attributes.Scene = i;
            return images;

            void Add(Func<List<Image>> read)
            {
                try
                {
                    List<Image> part = read();
                    if (images.Count == 0) part[0].Attributes.Format = "EPT";
                    images.AddRange(part);
                }
                catch (MagickException e) when (!(script.Length == 0 || tiff.Length == 0)) { settings.Session.Error(e.Message); }
            }

            ReadOnlyMemory<byte> Section(int at)
            {
                ReadOnlySpan<byte> header = data.Span[at..];
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(header), length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                if (length == 0) return default;
                if (offset < HeaderSize) throw new MagickException("improper image header `'");
                if ((ulong)offset + length > (ulong)data.Length) throw new MagickException("insufficient image data in file `'");
                return data.Slice((int)offset, (int)length);
            }
        }

        public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        {
            using PooledBufferWriter script = new(1 << 18), tiff = new(1 << 18);
            using Image copy = images[0].Clone(), preview = images[0].Clone();
            ImageFile.Write([copy], script, format switch { "EPT2" => "EPS2", "EPT3" => "EPS3", _ => "EPS" }, settings);
            if (preview.Width > PreviewSize || preview.Height > PreviewSize)
            {
                double scale = (double)PreviewSize / Math.Max(preview.Width, preview.Height);
                Resize.Apply(preview, Math.Max((int)(scale * preview.Width + 0.5), 1), Math.Max((int)(scale * preview.Height + 0.5), 1), preview.Attributes.Filter);
            }
            if (!ImageTypes.IsIndexed(preview) || preview.Attributes.Colormap!.Length > 256)
                Quantization.Quantize(preview, new QuantizeSettings(256, 0, ImageTypes.HoldsPalette(preview) ? DitherMethod.None : DitherMethod.Riemersma, Colorspace.Undefined));
            MagickSettings plain = settings.Clone();
            plain.Compression = "None";
            ImageFile.Write([preview], tiff, "TIFF", plain);
            output.WriteU32LE(Magic);
            output.WriteU32LE(HeaderSize);
            output.WriteU32LE((uint)script.WrittenCount);
            output.WriteU32LE(0);
            output.WriteU32LE(0);
            output.WriteU32LE((uint)script.WrittenCount + HeaderSize);
            output.WriteU32LE((uint)tiff.WrittenCount);
            output.WriteU16LE(0xffff);
            output.Write(script.WrittenSpan);
            output.Write(tiff.WrittenSpan);
        }
    }
}
