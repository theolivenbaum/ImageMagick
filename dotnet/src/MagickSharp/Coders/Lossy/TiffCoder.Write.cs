using System.Buffers;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Lossy;

internal sealed partial class TiffCoder
{
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (format == "GROUP4") { WriteGroup4(images[0], output); return; }
        List<Image> pages = [.. images], owned = [];
        try
        {
            if (format == "PTIF") pages = Pyramid(images, settings, owned);
            string? endian = settings.Option("tiff:endian") ?? settings.Option("endian");
            bool big = endian is not null && endian.StartsWith("msb", StringComparison.OrdinalIgnoreCase);
            TiffWriter writer = new(output, big, format == "TIFF64");
            byte[]? layers = null;
            if (Compositor.IsTrue(settings.Option("tiff:write-layers")))
            {
                layers = MagickSharp.Coders.Formats.PsdEncoder.TiffLayers(pages, settings, big);
                pages = pages[..1];
            }
            for (int i = 0; i < pages.Count; i++) WritePage(pages[i], writer, format, settings, i, pages.Count, layers);
        }
        finally { foreach (Image i in owned) i.Dispose(); }
    }

    private static List<Image> Pyramid(IReadOnlyList<Image> images, MagickSettings settings, List<Image> owned)
    {
        int smallest = 64, levels = int.MaxValue;
        if (settings.Option("ptif:pyramid") is { } option)
        {
            GeometryFlags f = Geometry.Parse(option, out GeometryInfo g);
            if ((f & GeometryFlags.Rho) != 0) smallest = (int)g.Rho;
            if ((f & GeometryFlags.Sigma) != 0) levels = (int)g.Sigma;
        }
        List<Image> pages = [];
        foreach (Image image in images)
        {
            Image full = image.Clone();
            owned.Add(full);
            pages.Add(full);
            full.Attributes.Properties["tiff:subfiletype"] = "none";
            int w = image.Width, h = image.Height;
            double x = full.Attributes.ResolutionX, y = full.Attributes.ResolutionY;
            for (int i = 0; w > smallest && h > smallest && i <= levels; i++)
            {
                (w, h, x, y) = (w / 2, h / 2, x / 2, y / 2);
                Image level = CommandLine.Apply([image.Clone()], ["-resize", $"{w}x{h}!"], settings)[0];
                owned.Add(level);
                pages.Add(level);
                (level.Attributes.ResolutionX, level.Attributes.ResolutionY) = (x, y);
                level.Attributes.Properties["tiff:subfiletype"] = "REDUCEDIMAGE";
            }
        }
        return pages;
    }

    internal static void WriteGroup4(Image image, IBufferWriter<byte> output, bool minIsWhite = false)
    {
        using Image gray = CoderSupport.ToBilevel(image);
        TiffPlan plan = new() { Width = image.Width, Height = image.Height, Bits = 1, Samples = 1, Photometric = minIsWhite ? TiffPhotometric.MinIsWhite : TiffPhotometric.MinIsBlack, Compression = TiffCompression.Group4, ChunkWidth = image.Width };
        plan.ChunkHeight = DefaultRows(plan);
        // WriteTIFFImage() uses one strip for Group 4.
        plan.ChunkHeight = image.Height;
        TiffEncoder encoder = new(gray, plan);
        foreach (ReadOnlyMemory<byte> chunk in encoder.Encode()) output.Write(chunk.Span);
        encoder.Release();
    }

    private static int DefaultRows(TiffPlan p)
    {
        long rows = 1048576 / Math.Max(p.RowBytes, 1);
        rows = 16 * ((Math.Max(rows, 16) + 1) / 16);
        return (int)Math.Min(rows, p.Height);
    }

    private static void WritePage(Image source, TiffWriter writer, string format, MagickSettings settings, int index, int count, byte[]? layers)
    {
        string type = settings.Type?.ToLowerInvariant() ?? "";
        string? name = settings.Option("tiff:preserve-compression")?.ToLowerInvariant() is "true" or "on" or "yes" or "1" ? source.Attributes.Compression : settings.Compression;
        TiffCompression compression = name?.ToLowerInvariant() switch
        {
            null or "" or "none" or "undefined" => TiffCompression.None,
            "lzw" => TiffCompression.Lzw,
            "zip" => TiffCompression.AdobeDeflate,
            "rle" => TiffCompression.PackBits,
            "jpeg" => TiffCompression.Jpeg,
            "fax" => TiffCompression.Group3,
            "group4" => TiffCompression.Group4,
            "zstd" => TiffCompression.Zstd,
            "lzma" => TiffCompression.Lzma,
            "webp" => TiffCompression.WebP,
            "lerc" => TiffCompression.Lerc,
            // libtiff can only write JBIG strip by strip, which the original does not do.
            "jbig1" => throw new MagickException("ISO JBIG scanline encoding is not implemented"),
            _ => TiffCompression.None,
        };
        Image image = source;
        try
        {
            GrayKind kind = CoderSupport.IdentifyGray(image);
            if (image.Colorspace is not (Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Transparent or Colorspace.CMYK
                or Colorspace.Gray or Colorspace.LinearGray or Colorspace.Lab or Colorspace.YCbCr or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr))
                image = CoderSupport.ToRgbCompatible(source);
            bool fax = compression is TiffCompression.Group3 or TiffCompression.Group4;
            if (Enum.TryParse(type, ignoreCase: true, out ImageType target) && target != ImageType.Undefined && type != "optimize"
                && target != image.Attributes.Type)
            {
                if (ReferenceEquals(image, source)) image = source.Clone();
                ImageTypes.SetType(image, target, settings);
            }
            // Only the type tells whether an image is gray here, and with meta channels it does not say so.
            if (fax && (image.HasAlpha || kind == GrayKind.Color || image.MetaChannels > 0 && !ImageTypes.IsGray(image.Attributes.Type)))
            {
                Image bilevel = CoderSupport.ToBilevel(image);
                if (!ReferenceEquals(image, source)) image.Dispose();
                image = bilevel;
            }
            ImageAttributes a = source.Attributes;
            TiffPlan plan = new() { Width = image.Width, Height = image.Height, Compression = compression };
            Choose(image, plan, settings, type, fax);
            plan.BigEndian = writer.BigEndian;
            if (settings.Option("tiff:tile-geometry") is { } tile)
            {
                GeometryFlags f = Geometry.Parse(tile, out GeometryInfo g);
                int w = (int)Math.Clamp(g.Rho, 0, 1 << 20), h = (f & GeometryFlags.Sigma) != 0 ? (int)Math.Clamp(g.Sigma, 0, 1 << 20) : w;
                (plan.ChunkWidth, plan.ChunkHeight, plan.Tiled) = (Round(w), Round(h), true);
            }
            else
            {
                plan.ChunkWidth = image.Width;
                int rows = DefaultRows(plan);
                if (settings.Option("tiff:rows-per-strip") is { } r && int.TryParse(r, out int wanted) && wanted >= 0)
                    rows = Math.Min(wanted == 0 ? Math.Max(1, (int)(8192 / Math.Max(plan.RowBytes, 1))) : wanted, image.Height);
                if (compression == TiffCompression.Jpeg && rows < image.Height) rows = Math.Min((rows + 7) / 8 * 8, image.Height);
                plan.ChunkHeight = compression == TiffCompression.Group4 ? image.Height : rows;
            }
            TiffEncoder encoder = new(image, plan);
            try
            {
                writer.Begin();
                Describe(image, a, plan, encoder, writer, format, settings, index, count, layers);
                writer.End(encoder.Encode(), plan.Tiled, index == count - 1);
            }
            finally { encoder.Release(); }
        }
        finally { if (!ReferenceEquals(image, source)) image.Dispose(); }

        static int Round(int v) => v < 1 ? 256 : (v + 15) / 16 * 16;
    }

    /// <summary>Photometric interpretation, samples and depth.</summary>
    private static void Choose(Image image, TiffPlan plan, MagickSettings settings, string type, bool fax)
    {
        ImageAttributes a = image.Attributes;
        int depth = fax || type == "bilevel" ? 1 : plan.Compression == TiffCompression.Jpeg ? 8 : Math.Clamp(a.Depth, 1, 64);
        string? format = settings.Option("quantum:format")?.ToLowerInvariant();
        bool real = format == "floating-point" || format is not ("signed" or "unsigned") && a.StorageClass != StorageClass.Pseudo && depth >= 32 && TiffEncoder.IsHighDynamicRange(image);
        bool ycc = image.Colorspace is Colorspace.YCbCr or Colorspace.Rec601YCbCr or Colorspace.Rec709YCbCr;
        if (ycc) depth = 8;
        string? polarity = settings.Option("quantum:polarity") ?? settings.Option("tiff:photometric") ?? a.Artifacts.GetValueOrDefault("tiff:photometric");
        plan.Photometric = image.Colorspace == Colorspace.CMYK ? TiffPhotometric.Separated : image.Colorspace == Colorspace.Lab ? TiffPhotometric.CieLab
            : ycc ? TiffPhotometric.YCbCr : TiffPhotometric.Rgb;
        plan.Samples = plan.Photometric == TiffPhotometric.Separated ? 4 : 3;
        if (plan.Samples == 3 && type is not ("truecolor" or "truecoloralpha"))
        {
            if (type != "palette" && CoderSupport.IdentifyGray(image) != GrayKind.Color)
            {
                plan.Photometric = string.Equals(polarity, "min-is-white", StringComparison.OrdinalIgnoreCase) ? TiffPhotometric.MinIsWhite : TiffPhotometric.MinIsBlack;
                plan.Samples = 1;
            }
            else if (ImageTypes.IsIndexed(image) && a.Colormap is { Length: > 0 and <= 65536 } map && !image.HasAlpha && plan.Compression != TiffCompression.Jpeg)
            {
                int bits = 1;
                while (1 << bits < map.Length) bits <<= 1;
                if (TiffEncoder.TryIndex(image, map) is { } indexes)
                {
                    (plan.Photometric, plan.Samples, plan.Indexes, plan.Colormap) = (TiffPhotometric.Palette, 1, indexes, map);
                    depth = bits;
                    real = false;
                }
            }
        }
        if (fax && plan.Samples != 1) plan.Compression = TiffCompression.None;
        (plan.Real, plan.Signed) = (real, format == "signed");
        plan.Bits = !real ? Math.Min(depth, 32) : depth > 32 ? 64 : depth > 24 ? 32 : depth > 16 ? 24 : 16;
        // Fax files have no meta channels.
        plan.Meta = plan.Compression is TiffCompression.Group3 or TiffCompression.Group4 ? 0 : image.MetaChannels;
        if (image.HasAlpha || plan.Meta > 0)
        {
            plan.Samples += plan.Meta + (image.HasAlpha ? 1 : 0);
            string? alpha = settings.Option("tiff:alpha");
            plan.Extra = alpha?.ToLowerInvariant() switch { "associated" => 1, "unspecified" => 0, _ => image.HasAlpha ? 2 : 0 };
        }
        if (plan.Photometric == TiffPhotometric.YCbCr && plan.Samples != 3) throw new MagickException("Invalid td_samplesperpixel value. `TIFFVStripSize64'");
        plan.Separate = plan.Photometric == TiffPhotometric.Rgb && settings.Interlace is Interlace.Plane or Interlace.Partition;
        if (plan.Compression is TiffCompression.Lzw or TiffCompression.AdobeDeflate or TiffCompression.Zstd or TiffCompression.Lzma)
        {
            if (plan.Photometric is TiffPhotometric.Rgb or TiffPhotometric.Separated or TiffPhotometric.MinIsBlack && plan.Bits is 8 or 16) plan.Predictor = 2;
            if (real) plan.Predictor = 3;
            if (settings.Option("tiff:predictor") is { } p && int.TryParse(p, out int wanted)) plan.Predictor = wanted;
            if (plan.Predictor == 2 && plan.Bits is not (8 or 16 or 32) || plan.Predictor == 3 && !real || plan.Predictor > 3)
                throw new MagickException($"predictor {plan.Predictor} is not supported for {plan.Bits}-bit samples");
        }
        if (plan.Compression == TiffCompression.Lerc && (plan.Bits, plan.Real) is not ((8 or 16 or 32, false) or (32 or 64, true)))
            throw new MagickException("unsupported combination of SampleFormat and td_bitspersample");
        if (plan.Compression == TiffCompression.WebP && (plan.Bits != 8 || plan.Separate || plan.Samples is not (3 or 4)))
            throw new MagickException("WebP in TIFF needs 3 or 4 samples of 8 bits");
        if (settings.Option("tiff:jpeg-tables-mode") is { } mode && int.TryParse(mode, out int tables) && tables is >= 0 and <= 3) plan.JpegTablesMode = tables;
        if (settings.Option("tiff:fill-order") is { } order && order.StartsWith("lsb", StringComparison.OrdinalIgnoreCase)) plan.LsbFirst = true;
        plan.Level = plan.Compression switch
        {
            TiffCompression.AdobeDeflate => settings.Quality is > 0 and { } q ? Math.Min(q / 10, 9) : 7,
            TiffCompression.Lzma => settings.Quality is > 0 and { } l ? Math.Min(l / 10, 9) : 7,
            TiffCompression.Zstd => settings.Quality is > 0 and { } z ? Math.Clamp((int)(22 * z / 100.0), 1, 22) : 9,
            _ => settings.Quality is > 0 and { } j ? j : 75,
        };
    }

    private static void Describe(Image image, ImageAttributes a, TiffPlan plan, TiffEncoder encoder, TiffWriter w, string format,
        MagickSettings settings, int index, int count, byte[]? layers)
    {
        w.Long(TiffTag.ImageWidth, plan.Width);
        w.Long(TiffTag.ImageLength, plan.Height);
        w.Short(TiffTag.BitsPerSample, [.. Enumerable.Repeat(plan.Bits, plan.Samples)]);
        w.Short(TiffTag.Compression, (int)plan.Compression);
        w.Short(TiffTag.Photometric, (int)plan.Photometric);
        w.Short(TiffTag.FillOrder, plan.LsbFirst ? 2 : 1);
        w.Short(TiffTag.SamplesPerPixel, plan.Samples);
        w.Short(TiffTag.PlanarConfiguration, plan.Separate ? 2 : 1);
        w.Short(TiffTag.Orientation, a.Orientation == Orientation.Undefined ? 1 : (int)a.Orientation);
        if (plan.Tiled)
        {
            w.Long(TiffTag.TileWidth, plan.ChunkWidth);
            w.Long(TiffTag.TileLength, plan.ChunkHeight);
        }
        else w.Long(TiffTag.RowsPerStrip, plan.ChunkHeight);
        if (plan.Photometric == TiffPhotometric.Separated) w.Short(TiffTag.InkSet, 1);
        if (plan.Photometric == TiffPhotometric.YCbCr)
        {
            w.Short(TiffTag.YCbCrSubsampling, 1, 1);
            w.Rational(TiffTag.ReferenceBlackWhite, 0, 255, 128, 255, 128, 255);
        }
        if (plan.Extra >= 0) w.Short(TiffTag.ExtraSamples, [plan.Extra, .. new int[plan.Meta - (image.HasAlpha ? 0 : 1)]]);
        if (plan.Predictor != 0) w.Short(TiffTag.Predictor, plan.Predictor);
        if (plan.Compression == TiffCompression.Lerc) w.Long(TiffTag.LercParameters, 4, 0);
        if (plan.Compression == TiffCompression.Group3) w.Long(TiffTag.T4Options, 4);
        if (plan.Compression == TiffCompression.Jpeg && plan.JpegTablesMode != 0) w.Bytes(TiffTag.JpegTables, TiffType.Undefined, encoder.JpegTables());
        if (plan.Colormap is { } map)
        {
            int n = 1 << plan.Bits;
            int[] entries = new int[3 * n];
            for (int i = 0; i < map.Length; i++)
                (entries[i], entries[n + i], entries[2 * n + i]) = (Quantum.ToUInt16((float)map[i].Red), Quantum.ToUInt16((float)map[i].Green), Quantum.ToUInt16((float)map[i].Blue));
            w.Short(TiffTag.ColorMap, entries);
        }
        if (plan.Signed || !plan.Real && settings.Option("quantum:format")?.ToLowerInvariant() == "unsigned")
            w.Short(TiffTag.SampleFormat, [.. Enumerable.Repeat(plan.Signed ? 2 : 1, plan.Samples)]);
        if (plan.Real)
        {
            w.Short(TiffTag.SampleFormat, [.. Enumerable.Repeat(3, plan.Samples)]);
            (float low, float high) = TiffEncoder.Range(image);
            w.Float(TiffTag.MinSampleValue, [.. Enumerable.Repeat(low, plan.Samples)]);
            w.Float(TiffTag.MaxSampleValue, [.. Enumerable.Repeat(high, plan.Samples)]);
        }
        if (a.ResolutionX > 0 && a.ResolutionY > 0)
        {
            w.Short(TiffTag.ResolutionUnit, a.Units switch { ResolutionUnits.PixelsPerInch => 2, ResolutionUnits.PixelsPerCentimeter => 3, _ => 1 });
            w.Rational(TiffTag.XResolution, a.ResolutionX);
            w.Rational(TiffTag.YResolution, a.ResolutionY);
            w.Rational(TiffTag.XPosition, Math.Max(a.Page.X, 0) / a.ResolutionX);
            w.Rational(TiffTag.YPosition, Math.Max(a.Page.Y, 0) / a.ResolutionY);
        }
        if (a.Chromaticity.WhiteX != 0)
        {
            Chromaticity c = a.Chromaticity;
            w.Rational(TiffTag.PrimaryChromaticities, [c.RedX, c.RedY, c.GreenX, c.GreenY, c.BlueX, c.BlueY]);
            w.Rational(TiffTag.WhitePoint, [c.WhiteX, c.WhiteY]);
        }
        foreach ((TiffTag tag, string name) in ProfileTags)
        {
            if (tag == TiffTag.PhotoshopLayers)
            {
                if (layers is not null) w.Bytes(tag, TiffType.Undefined, layers);
                continue;
            }
            if (!a.Profiles.TryGetValue(name, out byte[]? profile) || profile.Length == 0) continue;
            if (tag == TiffTag.Iptc) Array.Resize(ref profile, profile.Length + 4 - (profile.Length & 3));
            w.Bytes(tag, tag is TiffTag.Xmp or TiffTag.Photoshop ? TiffType.Byte : TiffType.Undefined, profile);
        }
        int subfile = a.Properties.GetValueOrDefault("tiff:subfiletype")?.ToUpperInvariant() switch
        {
            null => format != "PTIF" && count > 1 ? 2 : 0,
            "REDUCEDIMAGE" => 1,
            "PAGE" => 2,
            "MASK" => 4,
            _ => format == "PTIF" && index > 0 ? 1 : format != "PTIF" && count > 1 ? 2 : 0,
        };
        if (subfile != 0) w.Long(TiffTag.SubfileType, subfile);
        if (format != "PTIF" && count > 1) w.Short(TiffTag.PageNumber, index, count);
        else if (!a.Properties.ContainsKey("tiff:subfiletype")) w.Short(TiffTag.PageNumber, a.Scene & 0xFFFF, count);
        foreach ((TiffTag tag, string property) in Strings)
        {
            string? text = property is "comment" or "label" ? a.Properties.GetValueOrDefault(property)
                : tag == TiffTag.ImageId ? null
                : settings.Option(property.Replace("tiff:kodak", "kodak")) ?? a.Artifacts.GetValueOrDefault(property.Replace("tiff:kodak", "kodak"));
            if (text is not null) w.Bytes(tag, TiffType.Ascii, [.. Encoding.UTF8.GetBytes(text), 0]);
        }
    }
}
