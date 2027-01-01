using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;

namespace MagickSharp.Coders;

/// <summary>ReadOnePNGImage() plus the parts of libpng it relies on.</summary>
internal sealed class PngDecoder(ReadOnlyMemory<byte> file, MagickSettings settings)
{
    internal const int Gray = 0, Rgb = 2, Palette = 3, GrayAlpha = 4, Rgba = 6;
    private const int MaxText = 8_000_000;

    /// <summary>Raw bytes inflated before they are unfiltered and converted: keeps the work inside the L2 cache.</summary>
    private const int BlockBytes = 1 << 17;

    private readonly ImageAttributes _attributes = new();
    /// <summary>Whether this is part of an MNG file, where green may have been subtracted from red and blue.</summary>
    public bool IsEmbedded { get; init; }
    private bool _isDifference;
    private readonly List<(int Offset, int Length)> _data = [];
    private int _width, _height, _depth, _type;
    private bool _interlaced, _sRgb, _iccp;
    private double _gamma = 1.0 / 2.2;
    private Chromaticity? _primaries;
    private RenderingIntent _intent;
    private bool _inconsistent, _hasGamma, _hasBackground;
    private int _srgbIntent, _texts, _rawProfiles;
    private (uint X, uint Y, int Unit)? _physical;
    private (int X, int Y)? _offsets;
    private byte[]? _palette, _paletteAlpha;
    private (int R, int G, int B)? _transparent;

    /// <summary>The "png:" properties that say what the file contains.</summary>
    private void Report()
    {
        Dictionary<string, string> p = _attributes.Properties;
        CultureInfo c = CultureInfo.InvariantCulture;
        p["png:IHDR.width,height"] = string.Create(c, $"{_width}, {_height}");
        p["png:IHDR.bit_depth"] = _depth.ToString(c);
        p["png:IHDR.color_type"] = _type switch
        {
            Gray => "0 (Grayscale)", Rgb => "2 (Truecolor)", Palette => "3 (Indexed)", GrayAlpha => "4 (GrayAlpha)", _ => "6 (RGBA)",
        };
        p["png:IHDR.interlace_method"] = _interlaced ? "1 (Adam7 method)" : "0 (Not interlaced)";
        if (_type == Palette) p["png:PLTE.number_colors"] = (_palette!.Length / 3).ToString(c);
        if (_texts > 0) p["png:text"] = string.Create(c, $"{_texts} tEXt/zTXt/iTXt chunks were found");
        if (_rawProfiles > 0) p["png:text-encoded profiles"] = string.Create(c, $"{_rawProfiles} were found");
        if (_primaries is not null) p["png:cHRM"] = "chunk was found (see Chromaticity, above)";
        if (_hasBackground) p["png:bKGD"] = "chunk was found (see Background color, above)";
        if (_iccp) p["png:iCCP"] = "chunk was found";
        if (_transparent is not null || _paletteAlpha is not null) p["png:tRNS"] = "chunk was found";
        if (_sRgb) p["png:sRGB"] = $"intent={_srgbIntent switch { 1 => "1 (Relative Intent)", 2 => "2 (Saturation Intent)", 3 => "3 (Absolute Intent)", _ => "0 (Perceptual Intent)" }}";
        if (_hasGamma) p["png:gAMA"] = $"gamma={CFormat.G(_gamma, 8)} (See Gamma, above)";
        if (_physical is { } d) p["png:pHYs"] = string.Create(c, $"x_res={d.X}, y_res={d.Y}, units={d.Unit}");
        if (_offsets is { } o) p["png:oFFs"] = string.Create(c, $"x_off={o.X}, y_off={o.Y}");
        Rect g = _attributes.Page;
        if (g.Width != 0 && g.Width != _width || g.Height != 0 && g.Height != _height || g.X != 0 || g.Y != 0)
            p["png:caNv"] = string.Create(c, $"width={g.Width}, height={g.Height}, x_offset={g.X}, y_offset={g.Y}");
    }

    private static Chromaticity ReadPrimaries(ReadOnlySpan<byte> body)
    {
        Span<double> p = stackalloc double[8];
        for (int i = 0; i < 8; i++) p[i] = BinaryPrimitives.ReadInt32BigEndian(body[(4 * i)..]) / 100000.0;
        return new(p[2], p[3], p[4], p[5], p[6], p[7], p[0], p[1]);
    }

    /// <summary>png_colorspace_endpoints_match() with the tolerance that applies to a second description.</summary>
    private static bool IsStandard(in Chromaticity c)
    {
        Chromaticity s = Chromaticity.Srgb;
        return Near(c.RedX, s.RedX) && Near(c.RedY, s.RedY) && Near(c.GreenX, s.GreenX) && Near(c.GreenY, s.GreenY)
            && Near(c.BlueX, s.BlueX) && Near(c.BlueY, s.BlueY) && Near(c.WhiteX, s.WhiteX) && Near(c.WhiteY, s.WhiteY);

        static bool Near(double a, double b) => Math.Abs(a - b) <= 0.0010000001;
    }

    /// <summary>png_XYZ_from_xy(): whether the primaries can mix the white point.</summary>
    private static bool IsPlausible(in Chromaticity c)
    {
        if (!Valid(c.RedX, c.RedY) || !Valid(c.GreenX, c.GreenY) || !Valid(c.BlueX, c.BlueY) || !Valid(c.WhiteX, c.WhiteY)) return false;
        double determinant = (c.GreenX - c.BlueX) * (c.RedY - c.BlueY) - (c.GreenY - c.BlueY) * (c.RedX - c.BlueX);
        double red = (c.GreenX - c.BlueX) * (c.WhiteY - c.BlueY) - (c.GreenY - c.BlueY) * (c.WhiteX - c.BlueX);
        double green = (c.RedY - c.BlueY) * (c.WhiteX - c.BlueX) - (c.RedX - c.BlueX) * (c.WhiteY - c.BlueY);
        double redInverse = c.WhiteY * determinant / red, greenInverse = c.WhiteY * determinant / green;
        if (!double.IsFinite(redInverse) || !double.IsFinite(greenInverse) || redInverse <= c.WhiteY || greenInverse <= c.WhiteY) return false;
        return 1 / c.WhiteY - 1 / redInverse - 1 / greenInverse > 0;

        static bool Valid(double x, double y) => x is >= 0 and <= 1 && y >= 0 && y <= 1 - x + 1e-9;
    }

    internal static RenderingIntent IntentOf(int png) => png switch
    {
        0 => RenderingIntent.Perceptual, 1 => RenderingIntent.Relative, 2 => RenderingIntent.Saturation, 3 => RenderingIntent.Absolute, _ => RenderingIntent.Undefined,
    };

    /// <summary>Sizes and CRCs of ICC profiles that simply say "sRGB" (sRGB_info in png.c).</summary>
    internal static bool IsStandardRgbProfile(ReadOnlySpan<byte> p)
    {
        if (p.Length is not (3048 or 3052 or 60988 or 60960 or 3024 or 3144 or 524 or 3212)) return false;
        return (p.Length, Crc32.HashToUInt32(p)) is (3048, 0x3b8772b9) or (3052, 0x427ebb21) or (60988, 0x306fd8ae)
            or (60960, 0xbbef7812) or (3024, 0x5d5129ce) or (3144, 0x182ea552) or (3144, 0xf29e526d)
            or (524, 0xd4938c39) or (3212, 0x034af5a1);
    }

    public Image Decode()
    {
        ReadChunks();
        int channels = _type switch { Gray or Palette => 1, GrayAlpha => 2, Rgb => 3, _ => 4 };
        bool gray = _type is Gray or GrayAlpha, linear = _gamma > 0.75;
        bool alpha = _type is GrayAlpha or Rgba || _transparent is not null || _paletteAlpha is not null;
        long compressed = 0;
        foreach ((_, int length) in _data) compressed += length;
        // Every pixel costs at least depth * channels bits, and deflate cannot beat 1032:1.
        Image image = CoderSupport.NewImage(_width, _height, gray ? linear ? Colorspace.LinearGray : Colorspace.Gray
            : linear ? Colorspace.RGB : Colorspace.sRGB, alpha, compressed, Zlib.MaxRatio * 8.0 / (_depth * channels));
        try
        {
            image.Attributes = _attributes;
            _attributes.Gamma = _gamma;
            _attributes.Compression = "Zip";
            // Gray images start without primaries and intent, and linear images lose them.
            _attributes.RenderingIntent = linear ? RenderingIntent.Undefined : gray ? _intent : RenderingIntent.Perceptual;
            _attributes.Chromaticity = linear ? default : _primaries is { } p ? p with { IsWithoutZ = gray } : gray ? default : Chromaticity.Srgb;
            _attributes.Depth = _type == Palette ? 8 : _depth;
            Report();
            RowConverter converter = new(this, image);
            _attributes.Type = _type switch
            {
                Gray => image.HasAlpha ? ImageType.TrueColorAlpha : ImageType.Grayscale,
                GrayAlpha => ImageType.GrayscaleAlpha,
                Palette => image.HasAlpha ? ImageType.PaletteAlpha : ImageType.Palette,
                _ => image.HasAlpha ? ImageType.TrueColorAlpha : ImageType.TrueColor,
            };
            if (linear && !gray) _attributes.Intensity = PixelIntensity.Rec709Luminance;
            int bits = _depth * channels;
            if (_interlaced) DecodeInterlaced(converter, bits);
            else DecodeRows(converter, bits);
            converter.Finish();
            converter.Colors?.Report(settings);
            // Only these samples go through the quantum import of the original.
            if (_depth == 16 || _type == GrayAlpha) QuantumFormat.PolarizeGray(image, settings);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>png_format_buffer(): what is not a letter is shown as a number.</summary>
    private static string ChunkName(uint name)
    {
        string s = "";
        for (int shift = 24; shift >= 0; shift -= 8) s += (byte)(name >> shift) is var c && char.IsAsciiLetter((char)c) ? ((char)c).ToString() : $"[{c:X2}]";
        return s;
    }

    private void ReadChunks()
    {
        ReadOnlySpan<byte> s = file.Span;
        if (s.Length < 61) throw CoderSupport.Truncated();
        ByteReader r = new(s) { Position = 8 };
        bool header = false, end = false, ignoreCrc = settings.Option("png:ignore-crc") is "true" or "1" or "yes" or "on";
        while (!end)
        {
            uint length = r.U32BE();
            if (length > int.MaxValue || length + 8L > r.Remaining) throw CoderSupport.Truncated();
            uint name = r.U32BE();
            // png_check_chunk_name(): four letters.
            for (uint letters = name | 0x20202020; letters != 0; letters >>= 8)
                if ((byte)letters is < (byte)'a' or > (byte)'z') throw new MagickException($"{ChunkName(name)}: invalid chunk type `'");
            ReadOnlySpan<byte> body = r.Take((int)length);
            uint crc = r.U32BE();
            bool ancillary = (name & 0x20000000) != 0;
            if (!ignoreCrc && Crc32.HashToUInt32(s.Slice(r.Position - (int)length - 8, (int)length + 4)) != crc)
            {
                if (ancillary) continue;
                throw CoderSupport.Corrupt("PNG CRC error");
            }
            if (!header && name != 0x49484452) throw CoderSupport.Corrupt("missing IHDR");
            switch (name)
            {
                case 0x49484452: // IHDR
                    if (header) throw CoderSupport.Corrupt("out of place IHDR");
                    ReadHeader(body);
                    header = true;
                    break;
                case 0x504c5445: // PLTE
                    if (_data.Count > 0 || _palette is not null && _type == Palette) throw CoderSupport.Corrupt("out of place PLTE");
                    if (_type is Gray or GrayAlpha) break;
                    if (length is 0 or > 768 || length % 3 != 0)
                    {
                        if (_type == Palette) throw CoderSupport.Corrupt("invalid palette length");
                        break;
                    }
                    if (_type == Palette) _palette = body[..Math.Min(body.Length, 3 << _depth)].ToArray();
                    break;
                case 0x49444154: // IDAT
                    if (_type == Palette && _palette is null) throw CoderSupport.Corrupt("missing PLTE before IDAT");
                    if (length > 0) _data.Add((r.Position - (int)length - 4, (int)length));
                    break;
                case 0x49454e44: end = true; break;
                case 0x74524e53: ReadTransparency(body); break;
                case 0x67414d41: // gAMA
                    if (length == 4 && !_sRgb && !_inconsistent && BinaryPrimitives.ReadUInt32BigEndian(body) is > 0 and <= int.MaxValue and uint g) (_gamma, _hasGamma) = (g / 100000.0, true);
                    break;
                case 0x73524742: // sRGB
                    if (length == 1 && !_iccp && !_inconsistent) { 
                        _sRgb = true;
                        (_gamma, _hasGamma, _srgbIntent) = (0.45455, true, body[0]);
                        _primaries = Chromaticity.Srgb;
                        _intent = IntentOf(body[0]);
                    }
                    break;
                case 0x6348524d: // cHRM
                    if (length != 32 || _inconsistent) break;
                    Chromaticity found = ReadPrimaries(body);
                    if (IsPlausible(found) && (_primaries is null || _sRgb && IsStandard(found))) _primaries = found;
                    else
                    {
                        // libpng gives up on everything that describes colours when parts of it contradict each other.
                        (_inconsistent, _sRgb, _iccp, _hasGamma, _primaries, _intent) = (true, false, false, false, null, RenderingIntent.Undefined);
                        _attributes.Profiles.Remove("icc");
                    }
                    break;
                case 0x69434350: ReadProfile(body); break;
                case 0x70485973: // pHYs
                    if (length != 9) break;
                    _physical = (BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]), body[8]);
                    _attributes.ResolutionX = BinaryPrimitives.ReadUInt32BigEndian(body);
                    _attributes.ResolutionY = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                    if (body[8] == 1)
                    {
                        _attributes.Units = ResolutionUnits.PixelsPerCentimeter;
                        _attributes.ResolutionX /= 100.0;
                        _attributes.ResolutionY /= 100.0;
                    }
                    break;
                case 0x6f464673: // oFFs
                    if (length != 9 || body[8] != 0) break;
                    _offsets = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]));
                    _attributes.HasOwnOffset = true;
                    _attributes.Page = _attributes.Page with { X = _offsets.Value.X, Y = _offsets.Value.Y };
                    break;
                case 0x76704167: // vpAg
                    if (length == 9 && body[8] == 0)
                        _attributes.Page = _attributes.Page with { Width = PageSize(body), Height = PageSize(body[4..]) };
                    break;
                case 0x63614e76: // caNv
                    if (length != 16) break;
                    _attributes.Page = new(BinaryPrimitives.ReadInt32BigEndian(body[8..]), BinaryPrimitives.ReadInt32BigEndian(body[12..]),
                        PageSize(body), PageSize(body[4..]));
                    break;
                case 0x6f724e54: // orNT
                    if (length == 1 && body[0] <= 8) _attributes.Orientation = (Orientation)body[0];
                    break;
                case 0x624b4744: ReadBackground(body); break;
                case 0x74455874: ReadText(body, compressed: false); break;
                case 0x7a545874: ReadText(body, compressed: true); break;
                case 0x69545874: ReadInternationalText(body); break;
                case 0x65584966: SetExif(body); break;
                case 0x74494d45: // tIME
                    if (length == 7)
                        _attributes.Properties["png:tIME"] = string.Create(CultureInfo.InvariantCulture,
                            $"{BinaryPrimitives.ReadUInt16BigEndian(body):0000}-{body[2]:00}-{body[3]:00}T{body[4]:00}:{body[5]:00}:{body[6]:00}Z");
                    break;
                default:
                    if (!ancillary) throw CoderSupport.Corrupt("unknown critical PNG chunk");
                    break;
            }
        }
        if (_data.Count == 0) throw CoderSupport.Truncated();
    }

    private static int PageSize(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s) is <= int.MaxValue and uint v ? (int)v : 0;

    private void ReadHeader(ReadOnlySpan<byte> s)
    {
        if (s.Length != 13) throw CoderSupport.Corrupt("invalid IHDR length");
        uint w = BinaryPrimitives.ReadUInt32BigEndian(s), h = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
        _depth = s[8];
        _type = s[9];
        bool valid = _type switch
        {
            Gray => _depth is 1 or 2 or 4 or 8 or 16,
            Palette => _depth is 1 or 2 or 4 or 8,
            Rgb or GrayAlpha or Rgba => _depth is 8 or 16,
            _ => false,
        };
        if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue || !valid || s[10] != 0 || s[11] != 0 && !(IsEmbedded && s[11] == 64 && _type is Rgb or Rgba) || s[12] > 1)
            throw CoderSupport.Corrupt("invalid IHDR data");
        _width = (int)w;
        _height = (int)h;
        _isDifference = s[11] != 0;
        _interlaced = s[12] == 1;
        _attributes.Interlace = _interlaced ? Interlace.PNG : Interlace.None;
        _attributes.Properties["png:IHDR.color-type-orig"] = _type.ToString(CultureInfo.InvariantCulture);
        _attributes.Properties["png:IHDR.bit-depth-orig"] = _depth.ToString(CultureInfo.InvariantCulture);
    }

    private void ReadTransparency(ReadOnlySpan<byte> s)
    {
        if (_data.Count > 0 || _transparent is not null || _paletteAlpha is not null) return;
        int max = (1 << _depth) - 1;
        if (_type == Palette)
        {
            if (_palette is null || s.Length == 0 || s.Length > 1 << _depth || s.Length > _palette.Length / 3) return;
            _paletteAlpha = s.ToArray();
        }
        else if (_type == Gray && s.Length == 2)
        {
            int v = BinaryPrimitives.ReadUInt16BigEndian(s);
            if (v <= max) _transparent = (v, v, v);
        }
        else if (_type == Rgb && s.Length == 6)
        {
            int r = BinaryPrimitives.ReadUInt16BigEndian(s), g = BinaryPrimitives.ReadUInt16BigEndian(s[2..]), b = BinaryPrimitives.ReadUInt16BigEndian(s[4..]);
            if (r <= max && g <= max && b <= max) _transparent = (r, g, b);
        }
    }

    private void ReadBackground(ReadOnlySpan<byte> s)
    {
        int max = (1 << _depth) - 1;
        double scale = Quantum.Range / max;
        if (_type == Palette)
        {
            if (s.Length != 1 || _palette is null || s[0] >= _palette.Length / 3) return;
            _attributes.Background = PixelColor.FromBytes(_palette[3 * s[0]], _palette[3 * s[0] + 1], _palette[3 * s[0] + 2]);
            _hasBackground = true;
        }
        else if (_type is Gray or GrayAlpha && s.Length == 2)
        {
            double v = BinaryPrimitives.ReadUInt16BigEndian(s) * scale;
            _attributes.Background = new(v, v, v);
            _hasBackground = true;
        }
        else if (_type is Rgb or Rgba && s.Length == 6)
        {
            _attributes.Background = new(BinaryPrimitives.ReadUInt16BigEndian(s) * scale,
                BinaryPrimitives.ReadUInt16BigEndian(s[2..]) * scale, BinaryPrimitives.ReadUInt16BigEndian(s[4..]) * scale);
            _hasBackground = true;
        }
    }

    private void ReadProfile(ReadOnlySpan<byte> s)
    {
        int zero = s.IndexOf((byte)0);
        if (_iccp || _sRgb || _inconsistent || zero is < 1 or > 79 || zero + 2 >= s.Length || s[zero + 1] != 0) return;
        if (Zlib.TryInflate(s[(zero + 2)..], MaxText * 4) is not { Length: >= 132 } profile) return;
        if (BinaryPrimitives.ReadUInt32BigEndian(profile) != profile.Length) return;
        _iccp = true;
        if (settings.Option("png:preserve-iCCP") is not null || !IsStandardRgbProfile(profile)) Metadata.ProfileReader.Set(_attributes, "icc", profile);
    }

    private void SetExif(ReadOnlySpan<byte> s)
    {
        if (s.Length < 6) return;
        Metadata.ProfileReader.Set(_attributes, "exif", s.StartsWith("Exif\0\0"u8) ? s.ToArray() : [.. "Exif\0\0"u8, .. s]);
    }

    private void ReadText(ReadOnlySpan<byte> s, bool compressed)
    {
        int zero = s.IndexOf((byte)0);
        if (zero is < 1 or > 79) return;
        string key = CoderSupport.Latin1(s[..zero]);
        ReadOnlySpan<byte> text = s[(zero + 1)..];
        if (compressed)
        {
            if (text.Length < 2 || text[0] != 0 || Zlib.TryInflate(text[1..], MaxText) is not { } inflated) return;
            text = inflated;
        }
        if (key.StartsWith("Raw profile type ", StringComparison.Ordinal)) ReadRawProfile(key[17..], text);
        else SetText(key, CoderSupport.Text(text));
    }

    private void SetText(string key, string value)
    {
        _texts++;
        if (key.Equals("density", StringComparison.OrdinalIgnoreCase) || key.Equals("units", StringComparison.OrdinalIgnoreCase))
            if (_attributes.ResolutionX != 0) return;
        if (key.Equals("version", StringComparison.OrdinalIgnoreCase) || key.Equals("width", StringComparison.OrdinalIgnoreCase)) key = "png:" + key;
        _attributes.Properties[key] = value;
    }

    private void ReadInternationalText(ReadOnlySpan<byte> s)
    {
        int zero = s.IndexOf((byte)0);
        if (zero is < 1 or > 79 || zero + 3 > s.Length) return;
        string key = CoderSupport.Latin1(s[..zero]);
        int compressed = s[zero + 1], method = s[zero + 2];
        ReadOnlySpan<byte> rest = s[(zero + 3)..];
        for (int i = 0; i < 2; i++)
        {
            int e = rest.IndexOf((byte)0);
            if (e < 0) return;
            rest = rest[(e + 1)..];
        }
        if (compressed > 1 || method != 0 || rest.IsEmpty) return;
        if (compressed == 1)
        {
            if (Zlib.TryInflate(rest, MaxText) is not { } inflated) return;
            rest = inflated;
        }
        if (key == "XML:com.adobe.xmp") { if (rest.Length > 0) Metadata.ProfileReader.Set(_attributes, "xmp", rest.ToArray()); }
        else _attributes.Properties[key] = Encoding.UTF8.GetString(rest).TrimEnd('\0');
    }

    /// <summary>"\nname\n  length\nhex...": how ImageMagick stores profiles that PNG has no chunk for.</summary>
    private void ReadRawProfile(string name, ReadOnlySpan<byte> s)
    {
        _texts++;
        _rawProfiles++;
        if (s.Length < 2) return;
        s = s[1..];
        int line = s.IndexOf((byte)'\n');
        if (line < 0) return;
        s = s[(line + 1)..].TrimStart(" \n\0"u8);
        line = s.IndexOfAny((byte)' ', (byte)'\n');
        if (line < 1 || !System.Buffers.Text.Utf8Parser.TryParse(s[..line], out int length, out _) || length <= 0 || length > s.Length / 2) return;
        s = s[line..];
        byte[] profile = new byte[length];
        int nibbles = 0;
        foreach (byte c in s)
        {
            int v = c switch { >= (byte)'0' and <= (byte)'9' => c - '0', >= (byte)'a' and <= (byte)'f' => c - 'a' + 10, _ => -1 };
            if (v < 0) continue;
            profile[nibbles >> 1] = (byte)(profile[nibbles >> 1] << 4 | v);
            if (++nibbles == 2 * length) break;
        }
        Metadata.ProfileReader.Set(_attributes, name.ToLowerInvariant() is "icm" ? "icc" : name.ToLowerInvariant(), profile);
    }

    private void DecodeRows(RowConverter converter, int bits)
    {
        int row = CoderSupport.Size(((long)_width * bits + 7) / 8), bpp = Math.Max(1, bits / 8), stride = row + PngFilters.Padding;
        int perBlock = Math.Clamp(BlockBytes / (row + 1), 1, _height);
        byte[] raw = Zlib.Pool.Rent(CoderSupport.Size(perBlock * (row + 1L))), rows = Zlib.Pool.Rent(CoderSupport.Size((perBlock + 1L) * stride));
        ZlibReader reader = new(file, _data);
        try
        {
            rows.AsSpan(0, stride).Clear();
            for (int y = 0; y < _height;)
            {
                int n = Math.Min(perBlock, _height - y);
                reader.ReadExactly(raw.AsSpan(0, n * (row + 1)));
                for (int i = 0; i < n; i++, y++)
                {
                    ReadOnlySpan<byte> s = raw.AsSpan(i * (row + 1), row + 1);
                    Span<byte> t = rows.AsSpan((i + 1) * stride, stride);
                    PngFilters.Unfilter(s[0], s[1..], rows.AsSpan(i * stride, stride), t, bpp);
                    if (_isDifference)
                    {
                        t[..row].CopyTo(raw.AsSpan(i * (row + 1)));
                        t = raw.AsSpan(i * (row + 1), row);
                        PngFilters.AddGreen(t, bpp, _depth);
                    }
                    converter.Convert(t[..row], y);
                }
                rows.AsSpan(n * stride, row).CopyTo(rows);
            }
        }
        finally
        {
            reader.Dispose();
            Zlib.Pool.Return(raw);
            Zlib.Pool.Return(rows);
        }
    }

    internal static ReadOnlySpan<byte> PassX => [0, 4, 0, 2, 0, 1, 0];
    internal static ReadOnlySpan<byte> PassY => [0, 0, 4, 0, 2, 0, 1];
    internal static ReadOnlySpan<byte> PassDx => [8, 8, 4, 4, 2, 2, 1];
    internal static ReadOnlySpan<byte> PassDy => [8, 8, 8, 4, 4, 2, 2];

    private void DecodeInterlaced(RowConverter converter, int bits)
    {
        // Pixels are gathered in full rows with whole-byte samples, in file order, before conversion.
        int size = bits < 8 ? 1 : bits / 8, stride = CoderSupport.Size((long)_width * size);
        int longest = CoderSupport.Size(((long)_width * bits + 7) / 8) + PngFilters.Padding, bpp = Math.Max(1, bits / 8);
        byte[] full = Zlib.Pool.Rent(CoderSupport.Size((long)stride * _height));
        byte[] scratch = Zlib.Pool.Rent(CoderSupport.Size(3L * longest + _width));
        ZlibReader reader = new(file, _data);
        try
        {
            Span<byte> raw = scratch.AsSpan(0, longest), current = scratch.AsSpan(longest, longest), prior = scratch.AsSpan(2 * longest, longest);
            Span<byte> expanded = scratch.AsSpan(3 * longest, _width);
            for (int pass = 0; pass < 7; pass++)
            {
                int dx = PassDx[pass], w = (_width - PassX[pass] + dx - 1) / dx;
                if (w <= 0 || PassY[pass] >= _height) continue;
                int row = (int)(((long)w * bits + 7) / 8);
                prior.Clear();
                for (int y = PassY[pass]; y < _height; y += PassDy[pass])
                {
                    reader.ReadExactly(raw[..(row + 1)]);
                    PngFilters.Unfilter(raw[0], raw.Slice(1, row), prior, current, bpp);
                    if (_isDifference)
                    {
                        current[..row].CopyTo(raw);
                        PngFilters.AddGreen(raw[..row], bpp, _depth);
                    }
                    ReadOnlySpan<byte> pixels = _isDifference ? raw[..row] : current[..row];
                    if (bits < 8) { PaletteReader.Unpack(pixels, expanded[..w], bits); pixels = expanded[..w]; }
                    Span<byte> t = full.AsSpan(y * stride, stride);
                    for (int x = 0, o = PassX[pass] * size; x < pixels.Length; x += size, o += dx * size)
                        pixels.Slice(x, size).CopyTo(t[o..]);
                    Span<byte> swap = prior;
                    prior = current;
                    current = swap;
                }
            }
            for (int y = 0; y < _height; y++) converter.ConvertExpanded(full.AsSpan(y * stride, stride), y);
        }
        finally
        {
            reader.Dispose();
            Zlib.Pool.Return(full);
            Zlib.Pool.Return(scratch);
        }
    }

    /// <summary>Turns unfiltered rows into image rows.</summary>
    private sealed class RowConverter
    {
        private readonly PngDecoder _png;
        private readonly Image _image;
        private readonly byte[]? _indices;
        private readonly float[]? _levels;
        private readonly PaletteReader? _colors;
        public PaletteReader? Colors => _colors;
        private readonly SampleLayout _layout;
        private readonly SampleFormat _format;

        public RowConverter(PngDecoder png, Image image)
        {
            _png = png;
            _image = image;
            _format = png._depth == 16 ? SampleFormat.UInt16BigEndian : SampleFormat.UInt8;
            _layout = png._type switch { Gray or Palette => SampleLayout.Gray, GrayAlpha => SampleLayout.GrayAlpha, Rgb => SampleLayout.Rgb, _ => SampleLayout.Rgba };
            if (png._depth < 8) _indices = new byte[image.Width];
            if (png._type == Gray && png._depth < 16)
            {
                _levels = new float[256];
                int max = (1 << png._depth) - 1;
                // Index 0 is what the original falls back to for impossible indices; they cannot occur for gray.
                for (int i = 0; i <= max; i++) _levels[i] = i * (Quantum.Range / max);
                // The original keeps gray images of up to 8 bits as indices into a ramp.
                PixelColor[] ramp = new PixelColor[max + 1];
                for (int i = 0; i <= max; i++)
                {
                    ramp[i] = new(_levels[i], _levels[i], _levels[i], Colorspace: Colorspace.Gray);
                    if (png._transparent is { } clear && clear.R == i) ramp[i] = ramp[i] with { Alpha = 0, HasAlpha = true };
                }
                image.Attributes.Colormap = ramp;
                image.Attributes.StorageClass = StorageClass.Pseudo;
            }
            if (png._type != Palette) return;
            byte[] p = png._palette!, a = png._paletteAlpha ?? [];
            PixelColor[] map = new PixelColor[p.Length / 3];
            for (int i = 0; i < map.Length; i++)
                map[i] = PixelColor.FromBytes(p[3 * i], p[3 * i + 1], p[3 * i + 2], i < a.Length ? a[i] : (byte)255);
            _colors = new(map);
            image.Attributes.Colormap = map;
            image.Attributes.StorageClass = StorageClass.Pseudo;
            _colors.KeepIndices(image);
        }

        /// <summary>To be called after the last row.</summary>
        public void Finish() => _colors?.AttachIndices(_image);

        public void Convert(ReadOnlySpan<byte> row, int y)
        {
            if (_indices is null) { ConvertExpanded(row, y); return; }
            if (_colors is not null) { _colors.Expand(row, _png._depth, _image, y); return; }
            if (_png is { _type: Gray, _depth: 1, _transparent: null })
            {
                BitPacking.UnpackBits(row, _image.MutableRow(y), 0, Quantum.Range);
                return;
            }
            PaletteReader.Unpack(row, _indices, _png._depth);
            ConvertExpanded(_indices, y);
        }

        public void ConvertExpanded(ReadOnlySpan<byte> row, int y)
        {
            Span<float> t = _image.MutableRow(y);
            if (_colors is not null) { _colors.Expand(row, 8, _image, y); return; }
            if (_png._transparent is not { } key)
            {
                if (_png._depth < 8) for (int x = 0; x < t.Length; x++) t[x] = _levels![row[x]];
                else SampleConversion.UnpackRow(row, _layout, _format, t, _layout);
                return;
            }
            int width = _image.Width;
            if (_png._type == Gray)
            {
                for (int x = 0; x < width; x++)
                {
                    int v = _png._depth == 16 ? row[2 * x] << 8 | row[2 * x + 1] : row[x];
                    t[2 * x] = _levels is null ? v : _levels[v];
                    t[2 * x + 1] = v == key.R ? 0 : Quantum.Opaque;
                }
                return;
            }
            SampleConversion.UnpackRow(row, SampleLayout.Rgb, _format, t, SampleLayout.Rgba);
            float scale = _png._depth == 8 ? 257f : 1f;
            (float r, float g, float b) = (key.R * scale, key.G * scale, key.B * scale);
            for (int i = 0; i + 4 <= t.Length; i += 4)
            {
                Span<float> q = t.Slice(i, 4);
                if (q[0] == r && q[1] == g && q[2] == b) q[3] = 0;
            }
        }
    }
}
