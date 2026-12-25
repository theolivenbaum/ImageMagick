// Ported from OpenJPEG 2.5.0 (jp2.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Buffers.Binary;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Reads the boxes of a JP2 file around the codestream, and applies palette and channel definitions.</summary>
internal sealed class Jp2Reader(ReadOnlyMemory<byte> file, int reduce, int layers)
{
    private const uint TypeJp = 0x6A502020, TypeFtyp = 0x66747970, TypeJp2h = 0x6A703268, TypeIhdr = 0x69686472, TypeColr = 0x636F6C72,
        TypeJp2c = 0x6A703263, TypeBpcc = 0x62706363, TypePclr = 0x70636C72, TypeCmap = 0x636D6170, TypeCdef = 0x63646566;

    private sealed class Palette
    {
        public required int Entries;
        public required byte[] Sizes, Signs;
        public required uint[] Colors;
        public (int Component, int Type, int Column)[]? Map;
    }

    private int _position;
    private bool _signature, _fileType, _header, _codestream, _hasColor;
    private uint _width, _height;
    private int _components;
    private uint _colorSpace;
    private byte[]? _profile;
    private Palette? _palette;
    private (int Channel, int Type, int Association)[]? _definitions;

    private static MagickException Error(string message) => J2k.Error(message);
    private static uint U32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);
    private static int U16(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16BigEndian(s);

    /// <summary>Reads up to the codestream and its main header.</summary>
    public J2kReader ReadHeader()
    {
        ReadBoxes();
        if (!_header) throw Error("JP2H box missing");
        var reader = new J2kReader(file, _position, reduce, layers) { ExpectedWidth = _width, ExpectedHeight = _height };
        reader.ReadHeader();
        return reader;
    }

    /// <summary>opj_jp2_end_decompress(): the boxes behind the codestream must be sound, too.</summary>
    public void ReadTrailer(int position)
    {
        _position = position;
        ReadBoxes();
    }

    private void ReadBoxes()
    {
        ReadOnlySpan<byte> data = file.Span;
        while (data.Length - _position >= 8)
        {
            uint length = U32(data[_position..]), type = U32(data[(_position + 4)..]);
            int header = 8;
            _position += 8;
            if (length == 0) length = (uint)(data.Length - _position) + 8;
            else if (length == 1)
            {
                // Whatever is wrong with an extended length ends the list.
                if (data.Length - _position < 8 || U32(data[_position..]) != 0) return;
                length = U32(data[(_position + 4)..]);
                _position += 8;
                header = 16;
            }
            if (type == TypeJp2c)
            {
                if (!_header) throw Error("bad placed jpeg codestream");
                _codestream = true;
                return;
            }
            if (length < header) throw Error("invalid box size");
            uint size = length - (uint)header, left = (uint)(data.Length - _position);
            bool known = type is TypeJp or TypeFtyp or TypeJp2h;
            bool misplaced = type is TypeIhdr or TypeColr or TypeBpcc or TypePclr or TypeCmap or TypeCdef;
            if (known || misplaced && _header)
            {
                if (size > left) throw Error("invalid box size");
                ReadOnlySpan<byte> box = data.Slice(_position, (int)size);
                _position += (int)size;
                if (known) ReadBox(type, box); else ReadHeaderBox(type, box);
                continue;
            }
            if (!misplaced && !(_signature && _fileType)) throw Error("first boxes must be signature and file type");
            if (size > left)
            {
                _position = data.Length;
                if (!misplaced && _codestream) return;
                throw Error("problem with skipping a JPEG 2000 box");
            }
            _position += (int)size;
        }
    }

    private void ReadBox(uint type, ReadOnlySpan<byte> s)
    {
        switch (type)
        {
            case TypeJp:
                if (_signature || _fileType || _header) throw Error("the signature box must be the first box in the file");
                if (s.Length != 4 || U32(s) != 0x0D0A870A) throw Error("error with JP signature box");
                _signature = true;
                break;
            case TypeFtyp:
                if (!_signature || _fileType) throw Error("the ftyp box must be the second box in the file");
                if (s.Length < 8 || (s.Length & 3) != 0) throw Error("error with FTYP box size");
                _fileType = true;
                break;
            default:
                ReadHeaderBoxes(s);
                break;
        }
    }

    private void ReadHeaderBoxes(ReadOnlySpan<byte> s)
    {
        if (!_fileType) throw Error("the box must be placed after the file type box");
        bool found = false;
        while (s.Length > 0)
        {
            if (s.Length < 8) throw Error("cannot handle box of less than 8 bytes");
            uint length = U32(s), type = U32(s[4..]);
            int header = 8;
            if (length == 1)
            {
                if (s.Length < 16 || U32(s[8..]) != 0) throw Error("cannot handle box sizes higher than 2^32");
                length = U32(s[12..]);
                header = 16;
            }
            if (length < header || length > (uint)s.Length) throw Error("box length is inconsistent");
            ReadHeaderBox(type, s[header..(int)length]);
            found |= type == TypeIhdr;
            s = s[(int)length..];
        }
        if (!found) throw Error("no IHDR box in the JP2H box");
        _header = true;
    }

    private void ReadHeaderBox(uint type, ReadOnlySpan<byte> s)
    {
        switch (type)
        {
            case TypeIhdr:
                if (_components != 0) return;
                if (s.Length != 14) throw Error("bad image header box");
                (_height, _width) = (U32(s), U32(s[4..]));
                int count = U16(s[8..]);
                if (_height == 0 || _width == 0 || count is 0 or > 16384) throw Error("wrong values in the IHDR box");
                _components = count;
                break;
            case TypeBpcc:
                if (s.Length != _components) throw Error("bad BPCC header box");
                break;
            case TypeColr: ReadColor(s); break;
            case TypePclr: ReadPalette(s); break;
            case TypeCmap:
            {
                if (_palette is not { Map: null } p) throw Error("need one PCLR box before the CMAP box");
                if (s.Length < 4 * p.Sizes.Length) throw Error("insufficient data for CMAP box");
                p.Map = new (int, int, int)[p.Sizes.Length];
                for (int i = 0; i < p.Map.Length; i++, s = s[4..]) p.Map[i] = (U16(s), s[2], s[3]);
                break;
            }
            case TypeCdef:
            {
                if (_definitions is not null || s.Length < 2) throw Error("bad CDEF box");
                int n = U16(s);
                if (n == 0 || s.Length < 2 + n * 6) throw Error("bad CDEF box");
                s = s[2..];
                _definitions = new (int, int, int)[n];
                for (int i = 0; i < n; i++, s = s[6..]) _definitions[i] = (U16(s), U16(s[2..]), U16(s[4..]));
                break;
            }
        }
    }

    private void ReadColor(ReadOnlySpan<byte> s)
    {
        if (s.Length < 3) throw Error("bad COLR header box");
        if (_hasColor) return;
        if (s[0] == 1)
        {
            if (s.Length < 7) throw Error("bad COLR header box");
            _colorSpace = U32(s[3..]);
            _hasColor = true;
        }
        else if (s[0] == 2)
        {
            _profile = s[3..].ToArray();
            _hasColor = true;
        }
    }

    private void ReadPalette(ReadOnlySpan<byte> s)
    {
        if (_palette is not null || s.Length < 3) throw Error("bad PCLR box");
        int entries = U16(s), channels = s[2];
        if (entries is 0 or > 1024 || channels == 0 || s.Length < 3 + channels) throw Error("invalid PCLR box");
        byte[] sizes = new byte[channels], signs = new byte[channels];
        for (int i = 0; i < channels; i++) (sizes[i], signs[i]) = ((byte)((s[3 + i] & 0x7F) + 1), (byte)(s[3 + i] >> 7));
        s = s[(3 + channels)..];
        var colors = new uint[entries * channels];
        for (int i = 0; i < colors.Length; i++)
        {
            int n = Math.Min(sizes[i % channels] + 7 >> 3, 4);
            if (s.Length < n) throw Error("invalid PCLR box");
            foreach (byte b in s[..n]) colors[i] = colors[i] << 8 | b;
            s = s[n..];
        }
        _palette = new Palette { Entries = entries, Sizes = sizes, Signs = signs, Colors = colors };
    }

    // ---- Colours ----------------------------------------------------------------------------------------------------

    /// <summary>What opj_jp2_decode() does with the decoded components.</summary>
    public void ApplyColors(J2kImage image)
    {
        CheckColors(image);
        image.ColorSpace = _colorSpace switch
        {
            16 => J2kColorSpace.Srgb, 17 => J2kColorSpace.Gray, 18 => J2kColorSpace.Sycc, 24 => J2kColorSpace.Eycc,
            12 => J2kColorSpace.Cmyk, _ => J2kColorSpace.Unknown,
        };
        if (_palette is { Map: null }) _palette = null;
        else if (_palette is not null) ApplyPalette(image, _palette);
        if (_definitions is not null) ApplyDefinitions(image, _definitions);
        _definitions = null;
        image.IccProfile = _profile;
    }

    private void CheckColors(J2kImage image)
    {
        if (_definitions is { } info)
        {
            int channels = _palette?.Map is not null ? _palette.Sizes.Length : image.Components.Length;
            var defined = new bool[channels];
            foreach (var (channel, _, association) in info)
            {
                if (channel >= channels) throw Error("invalid component index");
                if (association is not (0 or 65535) && association - 1 >= channels) throw Error("invalid component index");
                defined[channel] = true;
            }
            if (defined.AsSpan().Contains(false)) throw Error("incomplete channel definitions");
        }
        if (_palette?.Map is not { } map) return;
        bool sane = true;
        var used = new bool[map.Length];
        foreach (var (component, _, _) in map) sane &= component < image.Components.Length;
        for (int i = 0; i < map.Length; i++)
        {
            var (_, type, column) = map[i];
            if (type > 1 || column >= map.Length || type == 1 && (used[column] || column != i) || type == 0 && column != 0) sane = false;
            else used[column] = true;
        }
        for (int i = 0; i < map.Length; i++) sane &= used[i] || map[i].Type == 0;
        if (sane && image.Components.Length == 1 && used.AsSpan().Contains(false))
            for (int i = 0; i < map.Length; i++) map[i] = (map[i].Component, 1, i);
        if (!sane) throw Error("invalid palette mapping");
    }

    private static void ApplyPalette(J2kImage image, Palette palette)
    {
        J2kComponent[] old = image.Components;
        int channels = palette.Sizes.Length;
        var map = palette.Map!;
        var made = new J2kComponent[channels];
        for (int i = 0; i < channels; i++)
        {
            made[i] = old[map[i].Component].Clone();
            (made[i].Precision, made[i].Signed) = (palette.Sizes[i], palette.Signs[i] != 0);
            int[] source = old[map[i].Component].Data!, target = ArrayPool<int>.Shared.Rent(checked((int)(made[i].W * made[i].H)));
            (made[i].Data, made[i].Pooled) = (target, true);
            int count = (int)(made[i].W * made[i].H);
            if (map[i].Type == 0) source.AsSpan(0, count).CopyTo(target);
            else
            {
                var column = new int[palette.Entries];
                for (int k = 0; k < column.Length; k++) column[k] = (int)palette.Colors[k * channels + i];
                for (int j = 0; j < count; j++) target[j] = column[Math.Clamp(source[j], 0, column.Length - 1)];
            }
        }
        foreach (J2kComponent c in old) c.Release();
        image.Components = made;
    }

    private static void ApplyDefinitions(J2kImage image, (int Channel, int Type, int Association)[] info)
    {
        J2kComponent[] c = image.Components;
        for (int i = 0; i < info.Length; i++)
        {
            var (channel, type, association) = info[i];
            if (channel >= c.Length) continue;
            if (association is not (0 or 65535))
            {
                int color = association - 1;
                if (color >= c.Length) continue;
                if (channel != color && type == 0)
                {
                    (c[channel], c[color]) = (c[color], c[channel]);
                    for (int j = i + 1; j < info.Length; j++)
                    {
                        if (info[j].Channel == channel) info[j].Channel = color;
                        else if (info[j].Channel == color) info[j].Channel = channel;
                    }
                }
            }
            c[channel].Alpha = type;
        }
    }
}
