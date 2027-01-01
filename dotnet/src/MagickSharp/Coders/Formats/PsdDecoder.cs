using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using MagickSharp.Coders.Metadata;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Reads the composite image and the layers. Failure to read the composite falls back to flattening the layers.</summary>
/// <param name="bigEndian">False only for layers inside a little-endian TIFF file.</param>
internal sealed class PsdDecoder(ReadOnlyMemory<byte> data, MagickSettings settings, bool bigEndian = true)
{
    private const int MaxChannels = 56;
    /// <summary>What GetPixelChannelFromPSDIndex() makes of a channel number, besides colour channels from 0; meta channels count from Meta.</summary>
    private const int Alpha = -1, Mask = -2, Unsupported = -4, Meta = 8;

    private int _at;
    private int _version = 1, _depth, _channels, _minimum = 3;
    private PsdMode _mode;
    private bool _merged = true;
    private PaletteReader? _palette;
    private int _colors;
    private bool _isRamp;
    private readonly bool _keepsMasks = VerboseDescription.IsTrue(settings.Option("psd:preserve-opacity-mask"));

    private struct Channel
    {
        public int Kind;
        public long Size;
    }

    private sealed class Layer
    {
        public Rect Page, MaskPage;
        public Channel[] Channels = [];
        public string BlendKey = "", Name = "";
        public byte Opacity, MaskBackground, MaskFlags;
        public bool Visible;
        public byte[]? Info;
        public Image? Image, MaskImage;
        public bool IsEmpty => Page.Width == 0 || Page.Height == 0;
        public long Bytes => Channels.Sum(static c => c.Size);
    }

    private ReadOnlySpan<byte> Take(long count)
    {
        if (count < 0 || count > data.Length - _at) throw CoderSupport.Truncated();
        ReadOnlySpan<byte> s = data.Span.Slice(_at, (int)count);
        _at += (int)count;
        return s;
    }

    private void Seek(long position)
    {
        if (position < 0 || position > data.Length) throw CoderSupport.Truncated();
        _at = (int)position;
    }

    private byte U8() => Take(1)[0];
    private ushort U16() => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(Take(2)) : BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    private uint U32() => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(Take(4)) : BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    private int I32() => (int)U32();

    /// <summary>GetPSDSize(): 4 bytes, or 8 in large documents.</summary>
    private long Size()
    {
        if (_version == 1) return U32();
        ulong v = bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(Take(8)) : BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        return v > long.MaxValue ? throw CoderSupport.Truncated() : (long)v;
    }

    /// <summary>ReadPSDString(): a four-letter key, which is reversed in little-endian files.</summary>
    private string Key()
    {
        Span<byte> s = stackalloc byte[4];
        Take(4).CopyTo(s);
        if (!bigEndian) s.Reverse();
        return CoderSupport.Latin1(s);
    }

    private bool Marker() => Key().Equals("8BIM", StringComparison.OrdinalIgnoreCase);

    /// <summary>TIFFReadPhotoshopLayers(): the layers that Photoshop keeps in a tag of TIFF files. Defects are ignored.</summary>
    internal static void AppendTiffLayers(List<Image> images, MagickSettings settings, bool bigEndian)
    {
        Image image = images[0];
        ImageAttributes a = image.Attributes;
        if (images.Count != 1 || settings.Option("tiff:ignore-layers") is not null || !a.Profiles.TryGetValue("tiff:37724", out byte[]? data)) return;
        int i = 0;
        for (; i < data.Length - 8; i++)
        {
            if (!Is(data.AsSpan(i), "8BIM")) continue;
            i += 4;
            if (Is(data.AsSpan(i), "Layr") || Is(data.AsSpan(i), "LMsk") || Is(data.AsSpan(i), "Lr16") || Is(data.AsSpan(i), "Lr32")) break;
        }
        i += 4;
        if (i >= data.Length - 8) return;
        bool indexed = ImageTypes.IsIndexed(image);
        PsdDecoder d = new(data, settings, bigEndian)
        {
            _at = i, _depth = a.Depth <= 1 ? 1 : a.Depth <= 8 ? 8 : a.Depth <= 16 ? 16 : 32, _mode = indexed ? PsdMode.Indexed : PsdMode.Tiff,
            _channels = indexed ? 1 : image.Channels, _minimum = indexed ? 1 : Math.Min(3, image.ColorChannels),
        };
        d._palette = indexed ? new(a.Colormap!) : null;
        d._colors = indexed ? a.Colormap!.Length : image.ColorChannels;
        using Image source = image.Clone();
        source.Attributes.Profiles.Remove("tiff:37724");
        List<Image> layers = [source];
        try { d.ReadLayers(layers); }
        catch (MagickException)
        {
            for (int k = 1; k < layers.Count; k++) layers[k].Dispose();
            return;
        }
        if (layers.Count == 1) return;
        images.AddRange(layers[1..]);
        for (int k = 0; k < images.Count; k++)
        {
            images[k].Attributes.Artifacts["tiff:has-layers"] = "true";
            if (k > 0) (images[k].Attributes.Scene, images[k].Attributes.Type) = (0, ImageType.Undefined);
        }

        bool Is(ReadOnlySpan<byte> s, string key)
        {
            for (int k = 0; k < 4; k++) if (k >= s.Length || char.ToLowerInvariant((char)s[bigEndian ? k : 3 - k]) != char.ToLowerInvariant(key[k])) return false;
            return true;
        }
    }

    public List<Image> Decode()
    {
        if (!Take(4).SequenceEqual("8BPS"u8)) throw CoderSupport.Corrupt("improper image header");
        _version = U16();
        if (_version is not (1 or 2)) throw CoderSupport.Corrupt("improper image header");
        Take(6);
        _channels = U16();
        if (_channels is < 1 or > MaxChannels) throw CoderSupport.Corrupt("improper number of channels");
        uint height = U32(), width = U32();
        int limit = _version == 1 ? 30000 : 300000;
        if (width > limit || height > limit) throw new MagickException("width or height exceeds limit");
        _depth = U16();
        _mode = (PsdMode)U16();
        if (_depth is not (1 or 8 or 16 or 32) || !Enum.IsDefined(_mode) || _mode == PsdMode.Tiff || _mode == PsdMode.Indexed && _channels > 3)
            throw CoderSupport.Corrupt("improper image header");
        Colorspace space = Colorspace.sRGB;
        switch (_mode)
        {
            case PsdMode.Lab: space = Colorspace.Lab; break;
            case PsdMode.Cmyk: (space, _minimum) = (Colorspace.CMYK, 4); break;
            case PsdMode.Bitmap or PsdMode.Grayscale or PsdMode.Duotone: (space, _minimum) = (Colorspace.Gray, 1); break;
            case PsdMode.Indexed: _minimum = 1; break;
            case PsdMode.Multichannel when _channels < 3: (space, _minimum) = (Colorspace.Gray, _channels); break;
        }
        if (_channels < _minimum || _depth == 1 && space != Colorspace.Gray) throw CoderSupport.Corrupt("improper image header");
        // One bit per pixel, run-length encoded.
        Image image = CoderSupport.NewImage(width, height, space, false, data.Length, 512, clear: true);
        image.Attributes.Endian = "MSB";
        List<Image> images = [image];
        try
        {
            ImageAttributes a = image.Attributes;
            a.Depth = _depth;
            if (space == Colorspace.Gray) a.Type = ImageType.Grayscale;
            ReadColormap(image);
            byte[]? resources = ReadResources(a);
            long length = Size();
            // Two of the four bytes of a length of 8 are read twice by the original; such files do not matter.
            if (length == 8)
            {
                U32();
                length = U32();
            }
            int start = _at;
            if (length != 0)
            {
                ReadLayers(images);
                Seek(start + length);
            }
            if (_merged || images.Count == 1) _merged = ReadMerged(image);
            if (!_merged && images.Count == 1 && length != 0)
            {
                Seek(start);
                ReadLayers(images);
            }
            if (!_merged)
            {
                if (images.Count == 1) throw CoderSupport.Truncated();
                a.Background = PixelColor.FromBytes(255, 255, 255, 0);
                Clear(image);
                images[0] = ImageLayers.Merge(images, MergeMethod.Flatten)!;
                image.Dispose();
            }
            if (resources is not null) AttachProfiles(images, resources);
            return images;
        }
        catch
        {
            foreach (Image i in images) i.Dispose();
            throw;
        }
    }

    /// <summary>SetImageBackgroundColor() with a transparent background.</summary>
    private static void Clear(Image image)
    {
        if (!image.HasAlpha) image.AddAlpha();
        Fill(image, image.Attributes.Background);
    }

    private static void Fill(Image image, PixelColor color)
    {
        color = ColorspaceTransform.Conform(color, image.Colorspace, image);
        Span<float> pixel = stackalloc float[5];
        pixel = pixel[..image.Channels];
        image.SetPixel(pixel, color);
        Span<float> pixels = image.MutablePixels;
        for (int i = 0; i < pixels.Length; i += pixel.Length) pixel.CopyTo(pixels[i..]);
    }

    private void ReadColormap(Image image)
    {
        long length = U32();
        if (_mode == PsdMode.Indexed && length < 3) throw CoderSupport.Corrupt("improper image header");
        int start = _at;
        // Duotone data is not documented. Gray images may have a table, too, which replaces the gray ramp.
        if (length >= 3 && _mode != PsdMode.Duotone && _depth != 32)
        {
            int n = length / 3 is <= 65536 and long l ? (int)l : throw CoderSupport.Corrupt("improper image header");
            ReadOnlySpan<byte> s = Take(3L * n);
            PixelColor[] map = new PixelColor[n];
            for (int i = 0; i < n; i++) map[i] = PixelColor.FromBytes(s[i], s[n + i], s[2 * n + i]);
            image.Attributes.Colormap = map;
            image.Attributes.StorageClass = StorageClass.Pseudo;
            _palette = new(map);
            _colors = n;
        }
        // The original gives gray images of 16 bits a ramp, too, of 65536 entries; that is left out.
        else if (_mode is PsdMode.Bitmap or PsdMode.Grayscale or PsdMode.Duotone && _depth <= 8)
        {
            FormatSupport.SetColormap(image, FormatSupport.GrayRamp(256));
            _palette = new(image.Attributes.Colormap!);
            (_colors, _isRamp) = (256, true);
        }
        if (image.Colorspace == Colorspace.Gray) image.Attributes.Type = ImageType.Grayscale;
        Seek(start + length);
    }

    /// <summary>ParseImageResourceBlocks(): the whole block becomes the "8bim" profile.</summary>
    private byte[]? ReadResources(ImageAttributes a)
    {
        uint length = U32();
        if (length == 0) return null;
        ReadOnlySpan<byte> d = Take(length);
        if (!d.StartsWith("8BIM"u8)) throw CoderSupport.Corrupt("improper image header");
        if (length < 16) return null;
        byte[] all = d.ToArray();
        while (d.Length > 7 && d.StartsWith("8BIM"u8))
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), name = d[6] | 1;
            if (7 + name + 4 > d.Length) break;
            d = d[(7 + name)..];
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[4..];
            if (size > d.Length) throw CoderSupport.Corrupt("invalid PSD resource block offset");
            if (id == 0x3ed && size >= 16)
            {
                (a.ResolutionX, a.ResolutionY) = (BinaryPrimitives.ReadUInt16BigEndian(d), BinaryPrimitives.ReadUInt16BigEndian(d[8..]));
                a.Properties["tiff:XResolution"] = a.ResolutionX.ToString(CultureInfo.InvariantCulture);
                a.Properties["tiff:YResolution"] = a.ResolutionY.ToString(CultureInfo.InvariantCulture);
                a.Units = ResolutionUnits.PixelsPerInch;
            }
            if (id == 0x421 && size > 4 && d[4] == 0) _merged = false;
            d = d[(int)Math.Min(size + (size & 1), d.Length)..];
        }
        return all;
    }

    private void AttachProfiles(List<Image> images, byte[] resources)
    {
        bool replicate = Compositor.IsTrue(settings.Option("psd:replicate-profile"));
        foreach (Image image in images)
        {
            ProfileReader.Set(image.Attributes, "8bim", resources);
            if (!replicate) break;
        }
        if (replicate || !images[0].Attributes.Profiles.TryGetValue("icc", out byte[]? icc)) return;
        foreach (Image image in images.Skip(1)) ProfileReader.Set(image.Attributes, "icc", icc);
    }

    /// <summary>CheckMergedImageAlpha()</summary>
    private void CheckAlpha(Image image)
    {
        int colors = _mode switch { PsdMode.Grayscale => 1, PsdMode.Rgb => 3, PsdMode.Cmyk => 4, _ => MaxChannels };
        if (_channels > colors && !image.HasAlpha) image.AddAlpha();
    }

    /// <summary>GetLayerInfoSize(): the layers may be inside an "Lr16" or "Lr32" block.</summary>
    private long LayerInfoSize(Image image)
    {
        long size = Size();
        if (size != 0) return size;
        U32();
        if (!Marker()) return 0;
        string key = Key().ToLowerInvariant();
        if (key is "mt16" or "mt32" or "mtrn")
        {
            if (Size() != 0) return 0;
            if (!image.HasAlpha) image.AddAlpha();
            if (!Marker()) return 0;
            key = Key().ToLowerInvariant();
        }
        return key is "lr16" or "lr32" ? Size() : 0;
    }

    /// <summary>ReadPSDLayers(): appends the layers to the list, whose first image gives them their attributes.</summary>
    private void ReadLayers(List<Image> images)
    {
        Image image = images[0];
        long size;
        try { size = LayerInfoSize(image); }
        catch (MagickException) { size = 0; }
        if (size == 0)
        {
            CheckAlpha(image);
            return;
        }
        int count = (short)U16();
        if (count < 0)
        {
            count = -count;
            if (!image.HasAlpha) image.AddAlpha();
        }
        if (count == 0) throw CoderSupport.Corrupt("invalid number of layers");
        List<Layer> layers = [];
        try
        {
            for (int i = 0; i < count; i++) layers.Add(ReadLayerRecord());
            foreach (Layer layer in layers)
            {
                if (layer.IsEmpty) continue;
                ReadLayer(image, layer);
                images.Add(layer.Image!);
                layer.Image = null;
            }
        }
        finally
        {
            foreach (Layer layer in layers)
            {
                layer.Image?.Dispose();
                layer.MaskImage?.Dispose();
            }
        }
    }

    private Layer ReadLayerRecord()
    {
        Layer layer = new();
        int top = I32(), left = I32(), bottom = I32(), right = I32();
        long width = (long)right - left, height = (long)bottom - top;
        if (width < 0 || height < 0) throw CoderSupport.Corrupt("improper image header");
        if (width > 300000 || height > 300000) throw new MagickException("width or height exceeds limit");
        layer.Page = new(left, top, (int)width, (int)height);
        int channels = U16();
        if (channels > MaxChannels) throw CoderSupport.Corrupt("maximum channels exceeded");
        layer.Channels = new Channel[channels];
        foreach (ref Channel c in layer.Channels.AsSpan()) c = new() { Kind = KindOf((short)U16()), Size = Size() };
        if (!CheckChannels(layer) || !Marker()) throw CoderSupport.Corrupt("improper image header");
        layer.BlendKey = Key();
        layer.Opacity = U8();
        U8();
        layer.Visible = (U8() & 2) == 0;
        U8();
        uint size = U32();
        if (size == 0) return layer;
        int start = _at;
        uint length = U32();
        if (length != 0)
        {
            if (length < 18) throw CoderSupport.Corrupt("improper image header");
            int y = I32(), x = I32(), maskBottom = I32(), maskRight = I32();
            layer.MaskPage = new(x, y, Extent(x, maskRight), Extent(y, maskBottom));
            layer.MaskBackground = U8();
            layer.MaskFlags = U8();
            if ((layer.MaskFlags & 1) == 0) layer.MaskPage = layer.MaskPage with { X = x - layer.Page.X, Y = y - layer.Page.Y };
            Take(length - 18);
        }
        Take(U32());
        int name = U8();
        layer.Name = ProfileReader.Text(Take(name));
        Take(3 - name % 4);
        long rest = start + (long)size - _at;
        if (rest < 0) throw CoderSupport.Corrupt("improper image header");
        if (rest > 0)
        {
            layer.Info = Take(rest).ToArray();
            ReadUnicodeName(layer);
        }
        return layer;

        static int Extent(int from, int to) => (int)Math.Clamp((long)to - from, 0, int.MaxValue);
    }

    private int KindOf(int index)
    {
        if (_mode == PsdMode.Tiff) return index is < -2 or > MaxChannels ? Unsupported : index < _colors ? index : Unsupported;
        int colors = _mode switch
        {
            PsdMode.Bitmap or PsdMode.Indexed or PsdMode.Grayscale or PsdMode.Duotone => 1,
            PsdMode.Cmyk => 4,
            _ => 3,
        };
        return index < -2 || index > MaxChannels + colors ? Unsupported : index < 0 ? index : index < colors ? index : index == colors ? Alpha : Meta + index - colors - 1;
    }

    /// <summary>CheckPSDChannels(): every colour channel must be there.</summary>
    private bool CheckChannels(Layer layer)
    {
        if (layer.IsEmpty) return true;
        if (layer.Channels.Length < _minimum) return false;
        int missing = (1 << Math.Min(_minimum, 4)) - 1;
        bool alpha = false;
        if (_minimum == 2) missing = 1;
        for (int i = 0; i < layer.Channels.Length; i++)
        {
            Channel c = layer.Channels[i];
            if (c.Size < 2 || c.Size >= data.Length || i == 0 && _mode == PsdMode.Indexed && c.Kind != 0) return false;
            if (c.Kind == Alpha) alpha = true;
            else if (c.Kind is >= 0 and < Meta) missing &= ~(1 << c.Kind);
        }
        return missing == 0 && (!alpha || layer.Channels.Length > _minimum);
    }

    /// <summary>ParseAdditionalInfo(): the "luni" block has the full name; it is used when it is plain Latin-1.</summary>
    private static void ReadUnicodeName(Layer layer)
    {
        ReadOnlySpan<byte> d = layer.Info;
        while (d.Length >= 12)
        {
            bool found = d[4..].StartsWith("luni"u8);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
            d = d[12..];
            if (size > d.Length) return;
            if (found)
            {
                if (size < 4) return;
                uint length = BinaryPrimitives.ReadUInt32BigEndian(d);
                if (length > (size - 4) / 2 || length > 256) return;
                byte[] name = new byte[length];
                for (int i = 0; i < name.Length; i++)
                {
                    if (d[4 + 2 * i] != 0) return;
                    name[i] = d[5 + 2 * i];
                }
                layer.Name = ProfileReader.Text(name);
                return;
            }
            d = d[(int)size..];
        }
    }

    private void ReadLayer(Image source, Layer layer)
    {
        bool alpha = source.HasAlpha || layer.Channels.Any(static c => c.Kind == Alpha);
        Image image = layer.Image = CoderSupport.NewImage(layer.Page.Width, layer.Page.Height, source.Colorspace, alpha, layer.Bytes, 8L * Zlib.MaxRatio);
        ImageAttributes a = image.Attributes = source.Attributes.Clone();
        Fill(image, _mode == PsdMode.Indexed ? default : PixelColor.FromBytes(255, 255, 255));
        if (_mode != PsdMode.Indexed) a.StorageClass = StorageClass.Direct;
        a.Page = layer.Page;
        a.Compose = layer.Visible ? PsdCoder.ComposeOf(layer.BlendKey) : "No";
        a.Artifacts["psd:layer.x"] = Text(layer.Page.X);
        a.Artifacts["psd:layer.y"] = Text(layer.Page.Y);
        a.Artifacts["psd:layer.opacity"] = Text(layer.Opacity * 257);
        a.Artifacts["psd:layer.visible"] = layer.Visible ? "1" : "0";
        a.Properties["label"] = layer.Name;
        if (layer.Info is not null) a.Profiles["psd:additional-info"] = layer.Info;
        SetMetaChannels(image, layer.Channels.Length);
        foreach (Channel c in layer.Channels)
        {
            PsdCompression compression = (PsdCompression)U16();
            a.Compression = NameOf(compression);
            ReadLayerChannel(layer, image, c, compression);
        }
        PsdCoder.ApplyOpacity(image, Quantum.FromByte(layer.Opacity), revert: false);
        if (image.Colorspace == Colorspace.CMYK)
        {
            PsdCoder.Negate(image);
            // Nothing is read into the meta channels of layers in TIFF files.
            if (_mode == PsdMode.Tiff) for (int m = 0; m < image.MetaChannels; m++) for (int y = 0; y < image.Height; y++) image.MutableMetaRow(m, y).Fill(Quantum.Range);
        }
        if (layer.MaskImage is { } mask)
        {
            bool isDisabled = (layer.MaskFlags & 2) != 0;
            Rect place = layer.MaskPage;
            if (!isDisabled) PsdCoder.ApplyMask(image, mask, place.X, place.Y, layer.MaskBackground != 0, revert: false);
            if (_keepsMasks) KeepMask(layer, mask, isDisabled);
        }
        layer.MaskImage?.Dispose();
        layer.MaskImage = null;

        static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// PreservePSDOpacityMask(): the mask goes to the registry, where the writer finds it. The ninth character of its name says
    /// that it is opaque around the mask.
    /// </summary>
    private void KeepMask(Layer layer, Image mask, bool isDisabled)
    {
        Image kept = mask.Clone();
        ImageAttributes a = kept.Attributes;
        a.Page = new(layer.MaskPage.X + layer.Page.X, layer.MaskPage.Y + layer.Page.Y, 0, 0);
        a.Depth = _depth;
        if (isDisabled) a.Compose = "No";
        string key = System.Security.Cryptography.RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz", 8);
        if (layer.MaskBackground != 0) key += (char)layer.MaskBackground;
        settings.Session.Images[key] = [kept];
        layer.Image!.Attributes.Artifacts["psd:opacity-mask"] = key;
    }

    internal static string NameOf(PsdCompression compression) => compression switch
    {
        PsdCompression.Rle => "RLE",
        PsdCompression.Zip or PsdCompression.ZipWithPrediction => "Zip",
        _ => "None",
    };

    private void ReadLayerChannel(Layer layer, Image image, Channel channel, PsdCompression compression)
    {
        long end = _at + channel.Size - 2;
        if (end > data.Length) throw CoderSupport.Truncated();
        int kind = channel.Kind;
        if (kind == Mask)
        {
            Rect p = layer.MaskPage;
            // Vector masks are not used, disabled masks only when they are to be kept.
            if (layer.MaskFlags > 2 || (layer.MaskFlags & 2) != 0 && !_keepsMasks || p.Width < 1 || p.Height < 1) kind = Unsupported;
            else
            {
                layer.MaskImage?.Dispose();
                image = layer.MaskImage = CoderSupport.NewImage(p.Width, p.Height, Colorspace.Gray, false, channel.Size, 8L * Zlib.MaxRatio, clear: true);
                kind = 0;
            }
        }
        if (kind != Unsupported)
        {
            bool done = compression switch
            {
                PsdCompression.Raw => ReadRaw(image, kind),
                PsdCompression.Rle => ReadRle(image, kind, ReadRowSizes(image.Height)),
                PsdCompression.Zip or PsdCompression.ZipWithPrediction => ReadZip(image, kind, data.Slice(_at, (int)(end - _at)), compression),
                _ => false,
            };
            if (!done) throw new MagickException("unable to decompress image");
        }
        Seek(end);
    }

    /// <summary>ReadPSDMergedImage(): false when the composite cannot be decoded.</summary>
    private bool ReadMerged(Image image)
    {
        try
        {
            PsdCompression compression = (PsdCompression)(bigEndian ? U16() : throw CoderSupport.Truncated());
            image.Attributes.Compression = NameOf(compression);
            if (compression is not (PsdCompression.Raw or PsdCompression.Rle)) return false;
            SetMetaChannels(image, _channels);
            // An alpha channel does not come from the colormap.
            if (!image.HasAlpha) _palette?.KeepIndices(image);
            long[] sizes = compression == PsdCompression.Rle ? ReadRowSizes((long)image.Height * _channels) : [];
            for (int i = 0; i < _channels; i++)
            {
                int kind = KindOf(i);
                if (!(compression == PsdCompression.Raw ? ReadRaw(image, kind) : ReadRle(image, kind, sizes.AsMemory(i * image.Height, image.Height)))) return false;
            }
            _palette?.AttachIndices(image);
        }
        catch (MagickException) { return false; }
        finally { _palette?.DropIndices(); }
        if (image.Colorspace == Colorspace.CMYK) PsdCoder.Negate(image);
        CorrectAlphaBlend(image);
        return true;
    }

    /// <summary>CorrectPSDAlphaBlend(): the composite is stored blended with white.</summary>
    private void CorrectAlphaBlend(Image image)
    {
        if (!image.HasAlpha || image.Colorspace != Colorspace.sRGB || Compositor.IsFalse(settings.Option("psd:alpha-unblend"))) return;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                for (int m = 0; m < image.MetaChannels; m++)
                {
                    ReadOnlySpan<float> row = image.Row(y);
                    Span<float> meta = image.MutableMetaRow(m, y);
                    for (int x = 0; x < meta.Length; x++)
                    {
                        double gamma = Quantum.Scale * row[4 * x + 3];
                        if (gamma is not (0.0 or 1.0)) meta[x] = (float)((meta[x] - (1.0 - gamma) * Quantum.Range) / gamma);
                    }
                }
                for (Span<float> p = image.MutableRow(y); p.Length >= 4; p = p[4..])
                {
                    double gamma = Quantum.Scale * p[3];
                    if (gamma is 0.0 or 1.0) continue;
                    double white = (1.0 - gamma) * Quantum.Range;
                    p[0] = (float)((p[0] - white) / gamma);
                    p[1] = (float)((p[1] - white) / gamma);
                    p[2] = (float)((p[2] - white) / gamma);
                }
            }
        });
    }

    private int SampleBytes => _depth switch { 32 => 4, 16 => 2, _ => 1 };
    private int RowBytes(Image image) => CoderSupport.Size(_depth == 1 ? (image.Width + 7) / 8 : (long)image.Width * SampleBytes);

    private ReadOnlyMemory<long> ReadRowSizes(int rows) => ReadRowSizes((long)rows);

    private long[] ReadRowSizes(long rows)
    {
        ReadOnlySpan<byte> s = Take(rows * (_version == 1 ? 2 : 4));
        long[] sizes = new long[rows];
        for (int i = 0; i < sizes.Length; i++)
        {
            sizes[i] = _version != 1 ? bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s[(i * 4)..]) : BinaryPrimitives.ReadUInt32LittleEndian(s[(i * 4)..])
                : bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s[(i * 2)..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[(i * 2)..]);
        }
        return sizes;
    }

    /// <summary>SetPSDMetaChannels()</summary>
    private void SetMetaChannels(Image image, int channels)
    {
        int count = image.Attributes.StorageClass != StorageClass.Pseudo ? Math.Max(channels - _minimum - (image.HasAlpha ? 1 : 0), 0) : 0;
        if ((double)image.Width * image.Height * count > 8.0 * Zlib.MaxRatio * data.Length) throw CoderSupport.Truncated();
        image.SetMetaChannels(count);
    }

    private bool ReadRaw(Image image, int kind)
    {
        int row = RowBytes(image);
        long total = (long)row * image.Height;
        if (total > data.Length - _at) return false;
        ReadOnlyMemory<byte> source = data.Slice(_at, (int)total);
        _at += (int)total;
        Rows(image, kind, source, row);
        return true;
    }

    private void Rows(Image image, int kind, ReadOnlyMemory<byte> source, int row)
        => RowParallel.ForRange(image.Height, image.Width, (from, to) =>
        {
            float[] plane = ArrayPool<float>.Shared.Rent(image.Width + 8);
            try { for (int y = from; y < to; y++) StoreRow(image, y, kind, source.Span.Slice(y * row, row), plane); }
            finally { ArrayPool<float>.Shared.Return(plane); }
        });

    private bool ReadRle(Image image, int kind, ReadOnlyMemory<long> sizes)
    {
        int row = RowBytes(image), height = image.Height;
        int[] starts = ArrayPool<int>.Shared.Rent(height + 1);
        try
        {
            long at = _at;
            for (int y = 0; y < height; y++)
            {
                long size = sizes.Span[y];
                if (size > 2L * row + 1 || size > data.Length - at) return false;
                starts[y] = (int)at;
                at += size;
            }
            starts[height] = _at = (int)at;
            int failed = 0;
            RowParallel.ForRange(height, image.Width * 2L, (from, to) =>
            {
                byte[] bytes = ArrayPool<byte>.Shared.Rent(row);
                float[] plane = ArrayPool<float>.Shared.Rent(image.Width + 8);
                try
                {
                    for (int y = from; y < to; y++)
                    {
                        if (!UnpackBits(data.Span[starts[y]..starts[y + 1]], bytes.AsSpan(0, row)))
                        {
                            Volatile.Write(ref failed, 1);
                            return;
                        }
                        StoreRow(image, y, kind, bytes.AsSpan(0, row), plane);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                    ArrayPool<float>.Shared.Return(plane);
                }
            });
            return failed == 0;
        }
        finally { ArrayPool<int>.Shared.Return(starts); }
    }

    /// <summary>DecodePSDPixels(): false when the row is not filled.</summary>
    internal static bool UnpackBits(ReadOnlySpan<byte> s, Span<byte> t)
    {
        while (s.Length > 1 && t.Length > 0)
        {
            int n = s[0];
            s = s[1..];
            if (n == 128) continue;
            if (n > 128)
            {
                n = Math.Min(257 - n, t.Length);
                t[..n].Fill(s[0]);
                s = s[1..];
            }
            else
            {
                n = Math.Min(Math.Min(n + 1, s.Length), t.Length);
                s[..n].CopyTo(t);
                s = s[n..];
            }
            t = t[n..];
        }
        return t.Length == 0;
    }

    private bool ReadZip(Image image, int kind, ReadOnlyMemory<byte> source, PsdCompression compression)
    {
        int row = CoderSupport.Size((long)image.Width * SampleBytes), total = CoderSupport.Size((long)row * image.Height);
        byte[] pixels = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            Span<byte> t = pixels.AsSpan(0, total);
            using (System.IO.Compression.ZLibDecoder decoder = new())
            {
                ReadOnlySpan<byte> s = source.Span;
                Span<byte> rest = t;
                while (rest.Length > 0)
                {
                    OperationStatus status = decoder.Decompress(s, rest, out int read, out int written);
                    s = s[read..];
                    rest = rest[written..];
                    if (status == OperationStatus.Done) break;
                    if (status == OperationStatus.InvalidData || read == 0 && written == 0) return false;
                }
                // A stream that ends early leaves the rest black.
                rest.Clear();
            }
            if (compression == PsdCompression.ZipWithPrediction)
            {
                RowParallel.ForRange(image.Height, image.Width * 2L, (from, to) =>
                {
                    byte[] scratch = ArrayPool<byte>.Shared.Rent(row);
                    for (int y = from; y < to; y++) Unpredict(pixels.AsSpan(y * row, row), scratch);
                    ArrayPool<byte>.Shared.Return(scratch);
                });
            }
            Rows(image, kind, pixels.AsMemory(0, total), row);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }

    private void Unpredict(Span<byte> row, byte[] scratch)
    {
        switch (SampleBytes)
        {
            case 1:
                for (int i = 1; i < row.Length; i++) row[i] += row[i - 1];
                break;
            case 2:
                int previous = 0;
                for (Span<byte> r = row; r.Length >= 2; r = r[2..])
                {
                    previous += BinaryPrimitives.ReadUInt16BigEndian(r);
                    BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)previous);
                }
                break;
            default:
                // The four bytes of the floats are stored as four planes.
                for (int i = 1; i < row.Length; i++) row[i] += row[i - 1];
                int n = row.Length / 4;
                Span<byte> t = scratch.AsSpan(0, row.Length);
                for (int i = 0; i < n; i++) (t[4 * i], t[4 * i + 1], t[4 * i + 2], t[4 * i + 3]) = (row[i], row[n + i], row[2 * n + i], row[3 * n + i]);
                t.CopyTo(row);
                break;
        }
    }

    /// <summary>ReadPSDChannelPixels(): one row of one channel.</summary>
    private void StoreRow(Image image, int y, int kind, ReadOnlySpan<byte> source, float[] scratch)
    {
        bool isMeta = kind >= Meta && kind - Meta < image.MetaChannels;
        int channel = kind == Alpha ? image.AlphaIndex : kind;
        if (!isMeta && (channel < 0 || channel >= image.Channels)) return;
        // Masks have no colormap.
        if (_palette is not null && !isMeta && kind >= 0 && image.Attributes.StorageClass == StorageClass.Pseudo)
        {
            // The first channel selects all colours.
            if (kind == 0) StoreIndices(image, y, source);
            return;
        }
        Span<float> plane = isMeta ? image.MutableMetaRow(kind - Meta, y) : scratch.AsSpan(0, image.Width);
        switch (_depth)
        {
            case 1:
                for (int x = 0; x < plane.Length; x++) plane[x] = (source[x >> 3] & 0x80 >> (x & 7)) != 0 ? 0 : Quantum.Range;
                break;
            case 8: SampleConversion.FromBytes(source[..plane.Length], plane); break;
            case 16: SampleConversion.FromUInt16(source[..(plane.Length * 2)], plane, bigEndian: true); break;
            default: SampleConversion.FromSingle(source[..(plane.Length * 4)], plane, bigEndian: true); break;
        }
        if (isMeta) return;
        Span<float> row = image.MutableRow(y);
        if (image.Channels == 1) plane.CopyTo(row);
        else Planes.Insert(plane, row, channel, image.Channels);
    }

    private void StoreIndices(Image image, int y, ReadOnlySpan<byte> source)
    {
        PixelColor[] map = image.Attributes.Colormap!;
        Span<float> row = image.MutableRow(y);
        int n = image.Channels, colors = image.ColorChannels;
        Span<byte> kept = _palette!.IndicesOf(image, y);
        if (_isRamp && _depth == 8 && n == 1)
        {
            source = source[..row.Length];
            SampleConversion.FromBytes(source, row);
            if (!kept.IsEmpty) source.CopyTo(kept);
            return;
        }
        for (int x = 0; x < image.Width; x++)
        {
            int index = _depth switch
            {
                1 => (source[x >> 3] & 0x80 >> (x & 7)) != 0 ? 0 : 255,
                16 => BinaryPrimitives.ReadUInt16BigEndian(source[(2 * x)..]),
                _ => source[x],
            };
            if (index >= _colors) throw CoderSupport.Corrupt("invalid colormap index");
            PixelColor c = map[index];
            // The three components of a gray pixel have the same place in the original: the last one stays.
            if (colors == 1) row[x * n] = (float)c.Blue;
            else (row[x * n], row[x * n + 1], row[x * n + 2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
            if (colors == 4) row[x * n + 3] = 0;
            if (x < kept.Length) kept[x] = (byte)index;
        }
    }
}
