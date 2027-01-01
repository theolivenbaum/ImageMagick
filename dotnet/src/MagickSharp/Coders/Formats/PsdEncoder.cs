using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>WritePSDImage(): the first image is the composite; the others, or else the same image, are the layers.</summary>
/// <param name="bigEndian">False only for layers inside a little-endian TIFF file.</param>
internal sealed class PsdEncoder(MagickSettings settings, bool large, bool bigEndian = true)
{
    private bool _large = large;
    /// <summary>Bits per sample of the whole document.</summary>
    private int _bits;
    /// <summary>Some layer has colours: a gray composite must not make the document gray.</summary>
    private bool _color;
    private bool _tiff;

    private static readonly string[] SelectedInfo =
    [
        "blnc", "blwh", "brit", "brst", "clbl", "clrL", "curv", "expA", "FMsk", "GdFl", "grdm", "hue ", "hue2", "infx", "knko", "lclr", "levl",
        "lnsr", "lfx2", "luni", "lrFX", "lspf", "lyid", "lyvr", "mixr", "nvrt", "phfl", "post", "PtFl", "selc", "shpa", "sn2P", "SoCo", "thrs",
        "tsly", "vibA",
    ];

    /// <summary>One encoded channel: the sizes of its rows (RLE only) and the data.</summary>
    private sealed class Plane : IDisposable
    {
        public readonly PooledBufferWriter Data = new(4096);
        public int[] Rows = [];
        public void Dispose() => Data.Dispose();
    }

    public void Encode(IReadOnlyList<Image> images, IBufferWriter<byte> output)
    {
        List<Image> list = [.. images.Select(static i => i.Clone())];
        try
        {
            Image image = list[0];
            if (image.Width > 300000 || image.Height > 300000) throw new MagickException("width or height exceeds limit");
            _large |= image.Width > 30000 || image.Height > 30000;
            Write(list, image, output);
        }
        finally { foreach (Image i in list) i.Dispose(); }
    }

    private void Write(List<Image> list, Image image, IBufferWriter<byte> output)
    {
        if (list.Count > 1) Conform(list);
        ImageAttributes a = image.Attributes;
        bool icc = a.Profiles.ContainsKey("icc");
        int channels = image.Colorspace == Colorspace.CMYK ? 4 : 3;
        // The original writes gray images with an ICC profile with a wrong number of channels; it cannot read them itself.
        if (ImageTypes.IsGray(a.Type) || !icc && !_color && ImageTypes.TrySetGray(image)) channels = 1;
        else if (settings.Type?.ToLowerInvariant() is not ("truecolor" or "truecoloralpha" or "truecolormatte") && Indexed(image)) channels = 1;
        else if (ImageTypes.IsIndexed(image)) ImageTypes.SetDirect(image);
        // Meta channels follow alpha. Without alpha the original leaves them out.
        if (image.HasAlpha) channels += 1 + image.MetaChannels;
        bool gray = ImageTypes.IsGray(a.Type), bilevel = a.Type == ImageType.Bilevel && list.TrueForAll(static i => i.Attributes.Depth == 1);
        _bits = bilevel ? 1 : ImageTypes.IsIndexed(image) && !gray || list.TrueForAll(static i => i.Attributes.Depth <= 8) ? 8 : 16;

        output.Write("8BPS"u8);
        output.WriteU16BE(_large ? 2 : 1);
        output.Write("\0\0\0\0\0\0"u8);
        output.WriteU16BE(channels);
        output.WriteU32BE((uint)image.Height);
        output.WriteU32BE((uint)image.Width);
        IndexedImage? indexes = null;
        if (gray)
        {
            output.WriteU16BE(_bits);
            output.WriteU16BE((int)(bilevel ? PsdMode.Bitmap : PsdMode.Grayscale));
        }
        else
        {
            output.WriteU16BE(_bits);
            if (image.Colorspace != Colorspace.CMYK)
            {
                ColorspaceTransform.Convert(image, Colorspace.sRGB);
                indexes = IndexedImage.ForWriter(image);
                output.WriteU16BE((int)(indexes is not null ? PsdMode.Indexed : PsdMode.Rgb));
            }
            else
            {
                output.WriteU16BE((int)PsdMode.Cmyk);
            }
        }
        WriteColormap(output, indexes);
        indexes?.Dispose();
        WriteResources(output, a);
        WriteLayers(list, image, bilevel, output);
        WriteChannels(image, bilevel, output);
    }

    /// <summary>
    /// The header has one mode and depth for all layers. The original writes layers of another type or depth as they are,
    /// and nobody can read the result.
    /// </summary>
    private void Conform(List<Image> list)
    {
        PixelColor[]? map = Indexed(list[0]) ? list[0].Attributes.Colormap : null;
        if (map is null || !list.TrueForAll(i => Indexed(i) && i.Attributes.Colormap.AsSpan().SequenceEqual(map)))
            foreach (Image i in list) if (ImageTypes.IsIndexed(i)) ImageTypes.SetDirect(i);
        if (list.TrueForAll(static i => ImageTypes.IdentifyGray(i) != ImageType.Undefined))
        {
            bool bilevel = list.TrueForAll(ImageTypes.IdentifyMonochrome);
            foreach (Image i in list)
            {
                ImageTypes.TrySetGray(i);
                i.Attributes.Type = bilevel ? ImageType.Bilevel : ImageType.Grayscale;
            }
            return;
        }
        _color = true;
        Colorspace space = list[0].Colorspace == Colorspace.CMYK ? Colorspace.CMYK : Colorspace.sRGB;
        foreach (Image i in list)
        {
            if (ImageTypes.IsGray(i.Attributes.Type)) i.Attributes.Type = ImageType.Undefined;
            ColorspaceTransform.Convert(i, space);
        }
    }

    private static bool Indexed(Image image) => ImageTypes.IsIndexed(image) && image.Attributes.Colormap is { Length: <= 256 };

    private static void WriteColormap(IBufferWriter<byte> output, IndexedImage? indexes)
    {
        if (indexes is null)
        {
            output.WriteU32BE(0);
            return;
        }
        output.WriteU32BE(768);
        for (int shift = 0; shift < 24; shift += 8)
            for (int i = 0; i < 256; i++) output.WriteByte(i < indexes.Count ? (byte)(indexes.Colors[i] >> shift) : 0);
    }

    private static void WriteResources(IBufferWriter<byte> output, ImageAttributes a)
    {
        bool resolution = a.ResolutionX > 0 && a.ResolutionY > 0;
        byte[]? icc = a.Profiles.GetValueOrDefault("icc"), resources = a.Profiles.GetValueOrDefault("8bim");
        if (resources is not null)
        {
            if (icc is not null) resources = Remove(resources, 0x40f);
            if (resolution) resources = Remove(resources, 0x3ed);
        }
        long length = Even(resources) + (icc is null ? 0 : 12 + Even(icc)) + (resolution ? 28 : 0);
        output.WriteU32BE((uint)length);
        if (resolution)
        {
            double scale = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2.54 * 65536 : 65536;
            int units = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2 : 1;
            output.Write("8BIM\u0003"u8);
            output.Write((ReadOnlySpan<byte>)[0xed, 0, 0, 0, 0, 0, 0x10]);
            foreach (double v in (ReadOnlySpan<double>)[a.ResolutionX, a.ResolutionY])
            {
                output.WriteU32BE((uint)Math.Min(scale * v + 0.5, uint.MaxValue));
                output.WriteU16BE(units);
                output.WriteU16BE(units);
            }
        }
        if (resources is not null) Padded(resources);
        if (icc is not null)
        {
            output.Write("8BIM\u0004\u000f\0\0");
            output.WriteU32BE((uint)icc.Length);
            Padded(icc);
        }

        static long Even(byte[]? d) => d is null ? 0 : (d.LongLength + 1) & ~1L;
        void Padded(byte[] d)
        {
            output.Write(d);
            if ((d.Length & 1) != 0) output.WriteByte(0);
        }
    }

    /// <summary>RemovePSDResourceBlock()</summary>
    private static byte[] Remove(byte[] block, int id)
    {
        for (int p = 0; p + 12 <= block.Length;)
        {
            ReadOnlySpan<byte> d = block.AsSpan(p);
            if (!d.StartsWith("8BIM"u8)) break;
            int header = 6 + (d[6] | 1) + 1 + 4;
            if (header > d.Length) break;
            uint count = BinaryPrimitives.ReadUInt32BigEndian(d[(header - 4)..]);
            if (count > d.Length - header) break;
            int length = header + (int)Math.Min(count + (count & 1), d.Length - header);
            if (BinaryPrimitives.ReadUInt16BigEndian(d[4..]) == id) return [.. block[..p], .. block[(p + length)..]];
            p += length;
        }
        return block;
    }

    private void WriteSize(IBufferWriter<byte> output, long size)
    {
        if (_large) output.WriteU32BE((uint)(size >> 32));
        U32(output, (uint)size);
    }

    private void U16(IBufferWriter<byte> output, int v)
    {
        if (bigEndian) output.WriteU16BE(v); else output.WriteU16LE(v);
    }

    private void U32(IBufferWriter<byte> output, uint v)
    {
        if (bigEndian) output.WriteU32BE(v); else output.WriteU32LE(v);
    }

    /// <summary>WriteBlobString() of a four-letter key, which is reversed in little-endian files.</summary>
    private void Key(IBufferWriter<byte> output, ReadOnlySpan<byte> key)
    {
        Span<byte> k = stackalloc byte[4];
        key[..4].CopyTo(k);
        if (!bigEndian) k.Reverse();
        output.Write(k);
    }

    /// <summary>TIFFWritePhotoshopLayers(): the contents of the tag of a TIFF file that Photoshop looks for layers in.</summary>
    internal static byte[] TiffLayers(IReadOnlyList<Image> images, MagickSettings settings, bool bigEndian)
    {
        List<Image> list = [.. images.Select(static i => i.Clone())];
        try
        {
            using PooledBufferWriter output = new(), layers = new();
            PsdEncoder e = new(settings, false, bigEndian) { _tiff = true };
            bool bilevel = list[0].Attributes is { Type: ImageType.Bilevel, Depth: 1 };
            output.Write("Adobe Photoshop Document Data Block\0"u8);
            e.Key(output, "8BIM"u8);
            e.Key(output, "Layr"u8);
            e.WriteRecords(list, list[0], bilevel, layers);
            long size = layers.WrittenCount;
            e.WriteSize(output, size + (size & 1));
            output.Write(layers.WrittenSpan);
            if ((size & 1) != 0) output.WriteByte(0);
            return output.WrittenSpan.ToArray();
        }
        finally { foreach (Image i in list) i.Dispose(); }
    }

    private void WriteLayers(List<Image> list, Image image, bool bilevel, IBufferWriter<byte> output)
    {
        if (Compositor.IsFalse(settings.Option("psd:write-layers")))
        {
            WriteSize(output, 0);
            return;
        }
        using PooledBufferWriter layers = new();
        WriteRecords(list, image, bilevel, layers);
        long size = layers.WrittenCount;
        size += size & 1;
        WriteSize(output, size + (_large ? 12 : 8));
        WriteSize(output, size);
        output.Write(layers.WrittenSpan);
        if ((layers.WrittenCount & 1) != 0) output.WriteByte(0);
        output.WriteU32BE(0);
    }

    /// <summary>The records of all layers and then their data.</summary>
    private void WriteRecords(List<Image> list, Image image, bool bilevel, PooledBufferWriter records)
    {
        List<Image> layers = list.Count > 1 ? list[1..] : list;
        using PooledBufferWriter data = new();
        U16(records, image.HasAlpha ? -layers.Count : layers.Count);
        for (int i = 0; i < layers.Count; i++)
        {
            Image layer = layers[i];
            ImageAttributes a = layer.Attributes;
            Rect page = a.Page;
            foreach (int v in (ReadOnlySpan<int>)[page.Y, page.X, page.Y + layer.Height, page.X + layer.Width]) U32(records, (uint)v);
            byte opacity = 255;
            if (a.Artifacts.TryGetValue("psd:layer.opacity", out string? text) && double.TryParse(text, CultureInfo.InvariantCulture, out double value))
            {
                opacity = Quantum.ToByte((float)value);
                PsdCoder.ApplyOpacity(layer, value, revert: true);
            }
            Image? mask = null;
            bool isOpaqueAround = false;
            if (a.Artifacts.TryGetValue("psd:opacity-mask", out string? key) && settings.Session.Images.TryGetValue(key, out List<Image>? stored) && stored.Count > 0)
            {
                (mask, isOpaqueAround) = (stored[0], key.Length == 9);
                Rect place = mask.Attributes.Page;
                if (!Hides(mask.Attributes)) PsdCoder.ApplyMask(layer, mask, (long)place.X - page.X, (long)place.Y - page.Y, isOpaqueAround, revert: true);
            }
            // The number of colour channels in the record only depends on the type of the image.
            bool single = ImageTypes.IsGray(a.Type) || ImageTypes.IsIndexed(layer);
            int colors = single ? 1 : layer.Colorspace == Colorspace.CMYK ? 4 : 3, count = colors + (layer.HasAlpha ? 1 + layer.MetaChannels : 0);
            // Layers in TIFF files have the depth of their images.
            if (_tiff) _bits = bilevel && a.Depth == 1 ? 1 : a.Depth > 8 ? 16 : 8;
            List<Plane> planes = EncodeChannels(layer, bilevel, CompressionOf(layer));
            if (mask is not null)
            {
                using Image plane = mask.Clone();
                if (!plane.IsGray) ColorspaceTransform.Convert(plane, Colorspace.Gray);
                planes.Insert(count++, EncodeChannel(plane, 0, _bits, bilevel, CompressionOf(layer), null));
            }
            U16(records, count);
            for (int c = 0; c < count; c++)
            {
                U16(records, mask is not null && c == count - 1 ? -2 : c == colors ? -1 : c);
                int start = data.WrittenCount;
                U16(data, (int)CompressionOf(layer));
                WriteRowSizes(data, planes[c]);
                data.Write(planes[c].Data.WrittenSpan);
                planes[c].Dispose();
                WriteSize(records, data.WrittenCount - start);
            }
            Key(records, "8BIM"u8);
            // The byte order of this key is that of the file the layer came from; other readers know the usual one. A single
            // image gets that of the new file.
            byte[] blend = Encoding.ASCII.GetBytes(PsdCoder.KeyOf(a.Compose));
            if (_tiff && (list.Count == 1 ? !bigEndian : a.Properties.GetValueOrDefault("tiff:endian") == "lsb")) blend.AsSpan().Reverse();
            records.Write(blend);
            records.WriteByte(opacity);
            records.WriteByte(0);
            records.WriteByte(Hides(a) ? 2 : 0);
            records.WriteByte(0);
            byte[] info = AdditionalInfo(a), name = Encoding.UTF8.GetBytes(a.Properties.GetValueOrDefault("label") ?? $"L{i + 1}");
            if (name.Length > 255) name = name[..255];
            int padding = 3 - name.Length % 4;
            U32(records, (uint)(8 + 1 + name.Length + padding + info.Length + (mask is null ? 0 : 20)));
            U32(records, mask is null ? 0 : 20u);
            if (mask is not null)
            {
                int x = mask.Attributes.Page.X + image.Attributes.Page.X, y = mask.Attributes.Page.Y + image.Attributes.Page.Y;
                foreach (int v in (ReadOnlySpan<int>)[y, x, y + mask.Height, x + mask.Width]) U32(records, (uint)v);
                records.WriteByte(isOpaqueAround ? 255 : 0);
                records.WriteByte(Hides(mask.Attributes) ? 2 : 0);
                records.WriteU16BE(0);
            }
            U32(records, 0);
            records.WriteByte(name.Length);
            records.Write(name);
            for (int p = 0; p < padding; p++) records.WriteByte(0);
            records.Write(info);
        }
        records.Write(data.WrittenSpan);
        // The masks are used up, as in the original.
        foreach (Image layer in layers)
            if (layer.Attributes.Artifacts.TryGetValue("psd:opacity-mask", out string? key) && settings.Session.Images.Remove(key, out List<Image>? stored))
                foreach (Image mask in stored) mask.Dispose();

        static bool Hides(ImageAttributes a) => "No".Equals(a.Compose, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>GetAdditionalInformation(): what "psd:additional-info" allows to keep; nothing by default.</summary>
    private byte[] AdditionalInfo(ImageAttributes a)
    {
        string? option = settings.Option("psd:additional-info")?.ToLowerInvariant();
        if (option is not ("all" or "selective") || !a.Profiles.TryGetValue("psd:additional-info", out byte[]? info)) return [];
        if (option == "all") return info;
        List<byte> kept = [];
        for (int p = 0; info.Length - p >= 12;)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(p + 8));
            if (size > info.Length - p - 12) return [];
            int length = 12 + (int)size;
            if (SelectedInfo.Contains(CoderSupport.Latin1(info.AsSpan(p + 4, 4)))) kept.AddRange(info.AsSpan(p, length));
            p += length;
        }
        return [.. kept];
    }

    private PsdCompression CompressionOf(Image layer) => (settings.Compression ?? layer.Attributes.Compression)?.ToLowerInvariant() switch
    {
        "rle" => PsdCompression.Rle,
        "zip" => PsdCompression.Zip,
        _ => PsdCompression.Raw,
    };

    /// <summary>WritePSDChannels() for the composite.</summary>
    private void WriteChannels(Image image, bool bilevel, IBufferWriter<byte> output)
    {
        PsdCompression compression = CompressionOf(image);
        if (compression == PsdCompression.Zip) compression = PsdCompression.Rle;
        output.WriteU16BE((int)compression);
        List<Plane> planes = EncodeChannels(image, bilevel, compression);
        foreach (Plane p in planes) WriteRowSizes(output, p);
        foreach (Plane p in planes)
        {
            output.Write(p.Data.WrittenSpan);
            p.Dispose();
        }
    }

    private void WriteRowSizes(IBufferWriter<byte> output, Plane plane)
    {
        foreach (int size in plane.Rows)
        {
            // The original writes these most significant byte first in little-endian TIFF files too, and cannot read that back.
            if (_large) output.WriteU32BE((uint)size);
            else U16(output, size);
        }
    }

    /// <summary>All channels of an image.</summary>
    private List<Plane> EncodeChannels(Image image, bool bilevel, PsdCompression compression)
    {
        ImageAttributes a = image.Attributes;
        List<Plane> planes = [];
        IndexedImage? indexes = null;
        Image source = image.Clone();
        try
        {
            bool gray = ImageTypes.IsGray(a.Type);
            if (gray && source.ColorChannels != 1) ColorspaceTransform.Convert(source, Colorspace.Gray);
            if (!gray) indexes = IndexedImage.ForWriter(source);
            else if (QuantumFormat.AsksForMinWhite(settings)) (Image former, source) = (source, QuantumFormat.Polarize(source, settings));
            if (source.Colorspace == Colorspace.CMYK) PsdCoder.Negate(source);
            int colors = gray || indexes is not null ? 1 : source.Colorspace == Colorspace.CMYK ? 4 : 3;
            for (int c = 0; c < colors; c++)
                planes.Add(EncodeChannel(source, source.IsGray ? 0 : c, _bits, bilevel, compression, c == 0 ? indexes : null));
            if (!source.HasAlpha) return planes;
            planes.Add(EncodeChannel(source, source.AlphaIndex, _bits, bilevel, compression, null));
            for (int m = 0; m < source.MetaChannels; m++)
            {
                using Image plane = source.MetaPlane(m);
                planes.Add(EncodeChannel(plane, 0, _bits, bilevel, compression, null));
            }
            return planes;
        }
        finally
        {
            indexes?.Dispose();
            source.Dispose();
        }
    }

    private Plane EncodeChannel(Image image, int channel, int bits, bool invert, PsdCompression compression, IndexedImage? indexes)
    {
        int width = image.Width, height = image.Height, row = indexes is not null ? width : bits == 1 ? (width + 7) / 8 : width * (bits / 8);
        int total = CoderSupport.Size((long)row * height);
        Plane plane = new();
        byte[] raw = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            RowParallel.ForRange(height, width, (from, to) =>
            {
                float[] scratch = ArrayPool<float>.Shared.Rent(width);
                Span<float> samples = scratch.AsSpan(0, width);
                for (int y = from; y < to; y++)
                {
                    Span<byte> t = raw.AsSpan(y * row, row);
                    if (indexes is not null)
                    {
                        indexes.PackRow(y, width, 8, t);
                        continue;
                    }
                    Planes.Extract(image.Row(y), samples, channel, image.Channels);
                    if (bits == 16) SampleConversion.ToUInt16(samples, t, bigEndian: true);
                    else if (bits == 8) SampleConversion.ToBytes(samples, t);
                    else
                    {
                        t.Clear();
                        for (int x = 0; x < samples.Length; x++) if (samples[x] > Quantum.Range / 2) t[x >> 3] |= (byte)(0x80 >> (x & 7));
                    }
                    if (invert) System.Numerics.Tensors.TensorPrimitives.OnesComplement(t, t);
                }
                ArrayPool<float>.Shared.Return(scratch);
            });
            ReadOnlyMemory<byte> data = raw.AsMemory(0, total);
            switch (compression)
            {
                case PsdCompression.Rle:
                    plane.Rows = new int[height];
                    for (int y = 0; y < height; y++) plane.Rows[y] = PackBits(data.Span.Slice(y * row, row), plane.Data);
                    break;
                case PsdCompression.Zip:
                    int level = settings.Quality is > 0 and < 10 and int q ? q : 6;
                    Zlib.Compress(data, level, ZLibCompressionStrategy.Default, piece => plane.Data.Write(piece.Span));
                    break;
                default: plane.Data.Write(data.Span); break;
            }
            return plane;
        }
        finally { ArrayPool<byte>.Shared.Return(raw); }
    }

    /// <summary>PSDPackbitsEncodeImage(): run-length encodes a row and appends the end marker 128.</summary>
    private static int PackBits(ReadOnlySpan<byte> s, PooledBufferWriter output)
    {
        Span<byte> t = output.GetSpan(s.Length + s.Length / 64 + 16);
        int o = 0;
        while (s.Length > 0)
        {
            int n;
            if (s.Length >= 3 && s[0] == s[1] && s[1] == s[2])
            {
                n = s[..Math.Min(s.Length, 127)].IndexOfAnyExcept(s[0]);
                if (n < 0) n = Math.Min(s.Length, 127);
                t[o++] = (byte)(257 - n);
                t[o++] = s[0];
            }
            else
            {
                if (s.Length <= 3) n = s.Length;
                else
                {
                    n = 1;
                    while (n < s.Length - 3 && n < 127 && (s[n] != s[n + 1] || s[n + 1] != s[n + 2])) n++;
                }
                t[o++] = (byte)(n - 1);
                s[..n].CopyTo(t[o..]);
                o += n;
            }
            s = s[n..];
        }
        t[o++] = 128;
        output.Advance(o);
        return o;
    }
}
