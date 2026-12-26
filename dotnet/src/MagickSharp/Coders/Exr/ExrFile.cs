// Derived from OpenEXR 3.1.5 (OpenEXRCore: parse_header.c, validation.c, chunk.c). SPDX-License-Identifier: BSD-3-Clause.
// Copyright Contributors to the OpenEXR Project. See licenses/openexr.txt.
using System.Buffers.Binary;
using System.Text;

namespace MagickSharp.Coders.Exr;

internal enum ExrCompression : byte { None, Rle, ZipS, Zip, Piz, Pxr24, B44, B44A, Dwaa, Dwab }

internal enum ExrPixelType { UInt, Half, Float }

internal enum ExrStorage { ScanLine, Tiled, DeepScanLine, DeepTiled }

/// <param name="Linear">Whether the lossy codecs store the values without converting them to a perceptual scale.</param>
internal sealed record ExrChannel(string Name, ExrPixelType Type, bool Linear, int XSampling, int YSampling)
{
    public int Bytes => Type == ExrPixelType.Half ? 2 : 4;
}

internal readonly record struct ExrBox(int MinX, int MinY, int MaxX, int MaxY)
{
    public long Width => (long)MaxX - MinX + 1;
    public long Height => (long)MaxY - MinY + 1;
}

/// <summary>One part of a file: what its header says that decoding needs.</summary>
internal sealed class ExrPart
{
    public List<ExrChannel>? Channels;
    public ExrCompression? Compression;
    public ExrBox? DataWindow, DisplayWindow;
    public int? LineOrder;
    public float? PixelAspectRatio, ScreenWindowWidth;
    public bool HasScreenWindowCenter, HasVersion;
    public string? Name, Type;
    public (uint Width, uint Height, byte Modes)? Tiles;
    public int? ChunkCount;
    public ExrStorage Storage;

    /// <summary>The other attributes and their types: a name can appear again only with the same type.</summary>
    public readonly Dictionary<string, string> Others = new(StringComparer.Ordinal);

    public long ChunkTable;
    public int Chunks, LinesPerChunk;
    /// <summary>Bytes of a whole chunk of pixels.</summary>
    public ulong UnpackedChunk;
    public bool HasLineSampling;
    public int LevelsX = 1, LevelsY = 1;
    public int[] TileCountX = [], TileCountY = [];

    public bool IsTiled => Storage is ExrStorage.Tiled or ExrStorage.DeepTiled;
    public bool IsDeep => Storage is ExrStorage.DeepScanLine or ExrStorage.DeepTiled;
    public int LevelMode => Tiles!.Value.Modes & 15;
    public int RoundMode => Tiles!.Value.Modes >> 4 & 15;
}

/// <summary>A block of pixels, a band of scan lines or a tile, as stored in the file.</summary>
internal readonly record struct ExrChunk(int StartX, int StartY, int Width, int Height, long Offset, int PackedSize, int UnpackedSize);

/// <summary>
/// Reads headers and chunk tables with the leniency, and the messages, of the OpenEXR library: an attribute that cannot be
/// used is reported and passed over.
/// </summary>
internal sealed class ExrFile
{
    private const int LongestName = 255, MostMessages = 64;
    private const uint Magic = 20000630, VersionMask = 0xff, TiledFlag = 0x200, LongNamesFlag = 0x400, DeepFlag = 0x800, MultiPartFlag = 0x1000;

    private static readonly Dictionary<string, (int Unit, int Count)> KnownTypes = new(StringComparer.Ordinal)
    {
        ["box2i"] = (4, 4), ["box2f"] = (4, 4), ["chromaticities"] = (4, 8), ["double"] = (8, 1), ["float"] = (4, 1), ["int"] = (4, 1),
        ["keycode"] = (4, 7), ["m33f"] = (4, 9), ["m33d"] = (8, 9), ["m44f"] = (4, 16), ["m44d"] = (8, 16), ["rational"] = (4, 2),
        ["timecode"] = (4, 2), ["v2i"] = (4, 2), ["v2f"] = (4, 2), ["v2d"] = (8, 2), ["v3i"] = (4, 3), ["v3f"] = (4, 3), ["v3d"] = (8, 3),
    };

    private readonly ReadOnlyMemory<byte> _data;
    private readonly List<ExrPart> _parts = [];
    private int _position;
    private bool _singleTiled, _deep, _multiPart;

    /// <summary>What the library reported, in order.</summary>
    public List<string> Messages { get; } = [];
    public ReadOnlyMemory<byte> Data => _data;
    public ExrPart Part => _parts[0];
    public bool IsValid { get; }

    public ExrFile(ReadOnlyMemory<byte> data)
    {
        _data = data;
        IsValid = ReadHeaders();
    }

    private bool Error(string message)
    {
        if (Messages.Count < MostMessages) Messages.Add(message);
        return false;
    }

    private int Remaining => _data.Length - _position;

    private bool Take(int count, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if ((uint)count > (uint)Remaining)
        {
            _position = _data.Length;
            return Error("End of file attempting to read header");
        }
        bytes = _data.Span.Slice(_position, count);
        _position += count;
        return true;
    }

    /// <summary>Passes over the value of an attribute that is not used. Always false.</summary>
    private bool Skip(int count, string message)
    {
        if (count != 0) Take(count, out _);
        return Error(message);
    }

    // ---- Headers -----------------------------------------------------------------------------------------------------

    private bool ReadHeaders()
    {
        ReadOnlySpan<byte> s = _data.Span;
        if (s.Length < 8) return Error("Unable to read magic and version flags");
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(s), flags = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
        if (magic != Magic) return Error($"File is not an OpenEXR file: magic 0x{magic:X8} ({(int)magic}) flags 0x{flags:X8}");
        if ((flags & VersionMask) != 2) return Error($"File is of an unsupported version: {flags & VersionMask}, magic 0x{magic:X8} flags 0x{flags:X8}");
        if ((flags & ~(VersionMask | TiledFlag | LongNamesFlag | DeepFlag | MultiPartFlag)) != 0)
            return Error($"File has an unsupported flags: magic 0x{magic:X8} flags 0x{flags:X8}");
        _position = 8;
        _singleTiled = (flags & TiledFlag) != 0;
        _deep = (flags & DeepFlag) != 0;
        _multiPart = (flags & MultiPartFlag) != 0;
        ExrPart part = new() { Storage = _singleTiled ? ExrStorage.Tiled : ExrStorage.ScanLine };
        if (_singleTiled && (_deep || _multiPart)) _singleTiled = false;
        _parts.Add(part);
        while (true)
        {
            if (!Take(1, out ReadOnlySpan<byte> b)) return Error("Unable to extract header byte");
            byte first = b[0];
            if (first == 0)
            {
                if (!Validate(part)) return false;
                if (!_multiPart) break;
                if (!Take(1, out b)) return Error("Unable to go to next part definition");
                first = b[0];
                if (first == 0) break;
                _parts.Add(part = new());
            }
            ReadAttribute(part, first);
        }
        return LocateChunkTables();
    }

    /// <summary>A zero-terminated text. <paramref name="first"/> is a character read before, or 0.</summary>
    private bool ReadText(byte first, string kind, out string text)
    {
        Span<byte> buffer = stackalloc byte[LongestName + 1];
        int length = 0;
        text = "";
        if (first != 0) buffer[length++] = first;
        while (length <= LongestName)
        {
            if (!Take(1, out ReadOnlySpan<byte> b)) return false;
            if (b[0] == 0) break;
            buffer[length++] = b[0];
        }
        text = CoderSupport.Latin1(buffer[..Math.Min(length, LongestName - 1)]);
        if (length > LongestName) return Error($"Invalid {kind} encountered: start '{text}' (max {LongestName})");
        text = CoderSupport.Latin1(buffer[..length]);
        return true;
    }

    private bool IsUsable(int size, string name, string type)
    {
        if (size < 0) return Error($"Attribute '{name}', type '{type}': Invalid negative size {size}");
        return size <= Remaining || Error($"Attribute '{name}', type '{type}': Invalid size {size}");
    }

    private bool ReadAttribute(ExrPart part, byte first)
    {
        if (!ReadText(first, "attribute name", out string name) || !ReadText(0, "attribute type", out string type)) return false;
        if (type.Length == 0) return Error($"Invalid empty string encountered parsing attribute type for attribute '{name}'");
        if (!Take(4, out ReadOnlySpan<byte> b)) return Error($"Unable to read attribute size for attribute '{name}', type '{type}'");
        int size = BinaryPrimitives.ReadInt32LittleEndian(b);
        return name switch
        {
            "channels" => ReadRequired(part.Channels is null, "chlist") && ReadChannels(part, name, type, size),
            "compression" => ReadRequired(part.Compression is null, "compression") && ReadByte(name, type, size, 10, out byte v) && Set(() => part.Compression = (ExrCompression)v),
            "dataWindow" => ReadRequired(part.DataWindow is null, "box2i") && ReadBox(name, type, size, out ExrBox box) && Set(() => part.DataWindow = box),
            "displayWindow" => ReadRequired(part.DisplayWindow is null, "box2i") && ReadBox(name, type, size, out ExrBox box) && Set(() => part.DisplayWindow = box),
            "lineOrder" => ReadRequired(part.LineOrder is null, "lineOrder") && ReadByte(name, type, size, 3, out byte v) && Set(() => part.LineOrder = v),
            "pixelAspectRatio" => ReadRequired(part.PixelAspectRatio is null, "float") && ReadFloat(name, size, out float v) && Set(() => part.PixelAspectRatio = v),
            "screenWindowWidth" => ReadRequired(part.ScreenWindowWidth is null, "float") && ReadFloat(name, size, out float v) && Set(() => part.ScreenWindowWidth = v),
            "screenWindowCenter" => ReadRequired(!part.HasScreenWindowCenter, "v2f") && ReadCenter(part, name, size),
            "tiles" => ReadRequired(part.Tiles is null, "tiledesc") && ReadTiles(part, size),
            "name" => ReadName(part, type, size),
            "type" => ReadType(part, type, size),
            "version" => ReadInteger(!part.HasVersion, false, out int v) && (v == 1 ? Set(() => part.HasVersion = true) : Error($"Invalid version {v}: expect 1")),
            "chunkCount" => ReadInteger(part.ChunkCount is null, true, out int v) && Set(() => part.ChunkCount = v),
            _ => ReadOther(part, name, type, size),
        };

        static bool Set(Action assign)
        {
            assign();
            return true;
        }

        bool ReadRequired(bool isFirst, string expected)
        {
            if (!isFirst) return Skip(size, $"Duplicate copy of required attribute '{name}' encountered");
            return type == expected || Skip(size, $"Required attribute '{name}': Invalid type '{type}'");
        }

        bool ReadInteger(bool isFirst, bool required, out int value)
        {
            value = 0;
            if (!isFirst) return Skip(size, $"Duplicate copy of required attribute '{name}' encountered");
            if (type != "int") return Skip(size, $"attribute '{name}': Invalid type '{type}'");
            if (size != 4) return Skip(size, $"{(required ? "Required attribute" : "attribute")} '{name}': Invalid size {size} (exp 4)");
            if (!Take(4, out ReadOnlySpan<byte> b)) return Error($"Unable to read {name} data");
            value = BinaryPrimitives.ReadInt32LittleEndian(b);
            return true;
        }
    }

    private bool ReadChannels(ExrPart part, string attribute, string type, int size)
    {
        if (!IsUsable(size, attribute, type)) return false;
        List<ExrChannel> channels = [];
        while (size > 0)
        {
            if (!ReadText(0, attribute, out string name)) return false;
            size -= name.Length + 1;
            if (name.Length == 0) break;
            if (size < 16) return Error($"Out of data parsing '{attribute}', last channel '{name}'");
            if (!Take(16, out ReadOnlySpan<byte> b)) return false;
            size -= 16;
            int pixelType = BinaryPrimitives.ReadInt32LittleEndian(b), linear = b[4];
            int xs = BinaryPrimitives.ReadInt32LittleEndian(b[8..]), ys = BinaryPrimitives.ReadInt32LittleEndian(b[12..]);
            if (pixelType is < 0 or > 2) return Error($"Invalid pixel type specified ({pixelType}) adding channel '{name}' to list");
            if (linear > 1) return Error($"Invalid perceptual linear flag value ({linear}) adding channel '{name}' to list");
            if (xs <= 0 || ys <= 0) return Error($"Invalid pixel sampling (x {xs} y {ys}) adding channel '{name}' to list");
            int at = channels.Count;
            while (at > 0 && string.CompareOrdinal(name, channels[at - 1].Name) <= 0) at--;
            if (at < channels.Count && channels[at].Name == name) return Error($"Attempt to add duplicate channel '{name}' to channel list");
            channels.Insert(at, new(name, (ExrPixelType)pixelType, linear == 1, xs, ys));
        }
        part.Channels = channels;
        return true;
    }

    private bool ReadByte(string name, string type, int size, int limit, out byte value)
    {
        value = 0;
        if (size != 1) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' size 1)");
        if (!Take(1, out ReadOnlySpan<byte> b)) return Error($"Unable to read '{name}' {type} data");
        value = b[0];
        return value < limit || Error($"Attribute '{name}' (type '{type}'): Invalid value {value} (max allowed {limit})");
    }

    private bool ReadBox(string name, string type, int size, out ExrBox box)
    {
        box = default;
        if (!ReadNumbers(name, type, size, 4, 4, out ReadOnlySpan<byte> b)) return false;
        box = new(BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(b[8..]), BinaryPrimitives.ReadInt32LittleEndian(b[12..]));
        return true;
    }

    private bool ReadNumbers(string name, string type, int size, int unit, int count, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (size != unit * count) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' size {unit} * {count} ({unit * count}))");
        return Take(size, out bytes) || Error($"Unable to read '{name}' {type} data");
    }

    private bool ReadFloat(string name, int size, out float value)
    {
        value = 0;
        if (size != 4) return Skip(size, $"Required attribute '{name}': Invalid size {size} (exp 4)");
        if (!Take(4, out ReadOnlySpan<byte> b)) return Error($"Attribute '{name}': Unable to read data ({size} bytes)");
        value = BinaryPrimitives.ReadSingleLittleEndian(b);
        return true;
    }

    private bool ReadCenter(ExrPart part, string name, int size)
    {
        if (size != 8) return Skip(size, $"Required attribute '{name}': Invalid size {size} (exp 8)");
        if (!Take(8, out _)) return Error($"Attribute '{name}': Unable to read data ({size} bytes)");
        return part.HasScreenWindowCenter = true;
    }

    private bool ReadTiles(ExrPart part, int size)
    {
        if (size != 9) return Skip(size, $"Required attribute 'tiles': Invalid size {size} (exp 9)");
        if (!Take(9, out ReadOnlySpan<byte> b)) return Error("Unable to read 'tiles' data");
        part.Tiles = (BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadUInt32LittleEndian(b[4..]), b[8]);
        return true;
    }

    private bool ReadName(ExrPart part, string type, int size)
    {
        if (!IsUsable(size, "name", type)) return false;
        if (part.Name is not null) return Skip(size, "Duplicate copy of required attribute 'name' encountered");
        if (type != "string") return Skip(size, $"attribute 'name': Invalid type '{type}'");
        if (!Take(size, out ReadOnlySpan<byte> b)) return Error("Unable to read 'name' data");
        part.Name = Text(b);
        return true;
    }

    private static string Text(ReadOnlySpan<byte> s) => CoderSupport.Latin1(s.IndexOf((byte)0) is >= 0 and int end ? s[..end] : s);

    private bool ReadType(ExrPart part, string type, int size)
    {
        if (!IsUsable(size, "type", type)) return false;
        if (part.Type is not null) return Skip(size, "Duplicate copy of required attribute 'type' encountered");
        if (type != "string") return Skip(size, $"Required attribute 'type': Invalid type '{type}'");
        if (!Take(size, out ReadOnlySpan<byte> b)) return Error("Unable to read 'name' data");
        string value = Text(b);
        switch (value)
        {
            case "scanlineimage": part.Storage = ExrStorage.ScanLine; break;
            case "tiledimage": part.Storage = ExrStorage.Tiled; break;
            case "deepscanline": part.Storage = ExrStorage.DeepScanLine; break;
            case "deeptile": part.Storage = ExrStorage.DeepTiled; break;
            default: return Error($"attribute 'type': Invalid type string '{value}'");
        }
        part.Type = value;
        return true;
    }

    /// <summary>An attribute that has no influence on the pixels: only its form is checked.</summary>
    private bool ReadOther(ExrPart part, string name, string type, int size)
    {
        if (type == "string" && !IsUsable(size, name, type)) return false;
        if (part.Others.TryGetValue(name, out string? before))
        {
            if (type == "string") Error($"Attribute '{name}' (type {before}) already in list but requesting additional data");
            else if (before != type) Error($"Entry '{name}' already in list but with different type ('{before}' vs requested '{type}')");
            if (type == "string" || before != type) return Error($"Unable to initialize attribute '{name}', type '{type}'");
        }
        part.Others[name] = type;
        if (IsWellFormed(name, type, size)) return true;
        part.Others.Remove(name);
        return false;
    }

    private bool IsWellFormed(string name, string type, int size)
    {
        if (KnownTypes.TryGetValue(type, out (int Unit, int Count) known)) return ReadNumbers(name, type, size, known.Unit, known.Count, out _);
        switch (type)
        {
            case "compression": return ReadByte(name, type, size, 10, out _);
            case "envmap": return ReadByte(name, type, size, 2, out _);
            case "lineOrder": return ReadByte(name, type, size, 3, out _);
            case "string": return Take(size, out _) || Error($"Attribute '{name}': Unable to read string data");
            case "chlist": return ReadChannels(new(), name, type, size);
            case "floatvector":
                if (!IsUsable(size, name, type)) return false;
                if (size % 4 != 0) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' size 4 * n, found odd bytes {size % 4})");
                return Take(size, out _);
            case "stringvector": return ReadTexts(name, type, size);
            case "tiledesc":
                if (size != 9) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' size 9)");
                if (!Take(9, out ReadOnlySpan<byte> b)) return Error($"Unable to read '{name}' {type} data");
                if ((b[8] & 15) >= 3) return Error($"Attribute '{name}': Invalid tile level specification encountered: found enum {b[8] & 15}");
                return b[8] >> 4 < 2 || Error($"Attribute '{name}': Invalid tile rounding specification encountered: found enum {b[8] >> 4}");
            case "preview":
                if (!IsUsable(size, name, type)) return false;
                if (size < 8) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' size >= 8)");
                if (!Take(8, out b)) return Error($"Attribute '{name}': Unable to read preview sizes");
                uint width = BinaryPrimitives.ReadUInt32LittleEndian(b), height = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
                if ((ulong)size != 8 + (4ul * width * height)) return Error($"Attribute '{name}': Invalid size {size} (exp '{type}' {width} x {height} * 4 + sizevals)");
                return Take(size - 8, out _);
            default:
                return IsUsable(size, name, type) && Take(size, out _);
        }
    }

    private bool ReadTexts(string name, string type, int size)
    {
        if (!IsUsable(size, name, type)) return false;
        for (long pulled = 0; pulled < size;)
        {
            if (!Take(4, out ReadOnlySpan<byte> b)) return Error($"Attribute '{name}': Unable to read string length");
            int length = BinaryPrimitives.ReadInt32LittleEndian(b);
            if (length < 0 || length > _data.Length) return Error($"Attribute '{name}': Invalid size ({length}) encountered parsing string vector");
            if (!Take(length, out _)) return Error($"Attribute '{name}': Unable to read string of length ({length})");
            pulled += 4L + length;
        }
        return true;
    }

    // ---- Validation --------------------------------------------------------------------------------------------------

    private bool Validate(ExrPart p)
    {
        if (p.Channels is null) return Error("'channels' attribute not found");
        p.Compression ??= ExrCompression.Zip;
        p.DataWindow ??= new(0, 0, 63, 63);
        p.DisplayWindow ??= new(0, 0, 63, 63);
        p.LineOrder ??= 0;
        p.PixelAspectRatio ??= 1;
        p.HasScreenWindowCenter = true;
        p.ScreenWindowWidth ??= 1;
        if (_multiPart || _deep)
        {
            if (_multiPart && p.Name is null) return Error("'name' attribute for multipart file not found");
            if (p.Type is null) return Error("'type' attribute for v2+ file not found");
            if (_deep && !p.HasVersion) return Error("'version' attribute for deep file not found");
            if (p.ChunkCount is null) return Error("'chunkCount' attribute for multipart / deep file not found");
        }
        return ValidateSize(p) && ValidateChannels(p) && ValidateTiles(p) && ValidateDeep(p);
    }

    private bool ValidateSize(ExrPart p)
    {
        ExrBox shown = p.DisplayWindow!.Value, box = p.DataWindow!.Value;
        if (!IsPlausible(shown)) return Error($"Invalid display window ({shown.MinX}, {shown.MinY} - {shown.MaxX}, {shown.MaxY})");
        if (!IsPlausible(box)) return Error($"Invalid data window ({box.MinX}, {box.MinY} - {box.MaxX}, {box.MaxY})");
        if (box.Width > int.MaxValue) return Error($"Invalid width ({box.Width}) too large (max {int.MaxValue})");
        if (box.Height > int.MaxValue) return Error($"Invalid height ({box.Height}) too large (max {int.MaxValue})");
        float aspect = p.PixelAspectRatio!.Value, width = p.ScreenWindowWidth!.Value;
        if (!float.IsNormal(aspect) || aspect < 1e-6f || aspect > 1e+6f) return Error($"Invalid pixel aspect ratio {CFormat.G(aspect)}");
        return width >= 0 || float.IsNaN(width) || Error($"Invalid screen window width {CFormat.G(width)}");

        static bool IsPlausible(ExrBox b)
        {
            const int Limit = int.MaxValue / 2;
            return b.MinX <= b.MaxX && b.MinY <= b.MaxY && b.MinX > -Limit && b.MinY > -Limit && b.MaxX < Limit && b.MaxY < Limit;
        }
    }

    private bool ValidateChannels(ExrPart p)
    {
        ExrBox box = p.DataWindow!.Value;
        if (p.Channels!.Count == 0) return Error("At least one channel required");
        foreach (ExrChannel c in p.Channels)
        {
            if (box.MinX % c.XSampling != 0) return Error($"channel '{c.Name}': minimum x coordinate ({box.MinX}) of the data window is not a multiple of the x subsampling factor ({c.XSampling})");
            if (box.MinY % c.YSampling != 0) return Error($"channel '{c.Name}': minimum y coordinate ({box.MinY}) of the data window is not a multiple of the y subsampling factor ({c.YSampling})");
            if (box.Width % c.XSampling != 0) return Error($"channel '{c.Name}': row width ({box.Width}) of the data window is not a multiple of the x subsampling factor ({c.XSampling})");
            if (box.Height % c.YSampling != 0) return Error($"channel '{c.Name}': column height ({box.Height}) of the data window is not a multiple of the y subsampling factor ({c.YSampling})");
        }
        return true;
    }

    private bool ValidateTiles(ExrPart p)
    {
        if (p.Type is not null && _singleTiled && p.Storage != ExrStorage.Tiled)
        {
            p.Storage = ExrStorage.Tiled;
            Error($"attribute 'type': Mismatch between file flags and type string '{p.Type}', believing file flags");
            p.Type = "tiledimage";
        }
        if (!p.IsTiled) return true;
        if (p.Tiles is not { } t) return Error("'tiles' attribute for tiled file not found");
        if (t.Width == 0 || t.Height == 0 || t.Width > int.MaxValue / 4 || t.Height > int.MaxValue / 4) return Error($"Invalid tile description size ({t.Width} x {t.Height})");
        if (p.LevelMode >= 3) return Error($"Invalid level mode ({p.LevelMode}) in tile description header");
        if (p.RoundMode >= 2) return Error($"Invalid rounding mode ({p.RoundMode}) in tile description header");
        return ValidateSampling(p, "tiled");
    }

    private bool ValidateSampling(ExrPart p, string kind)
    {
        foreach (ExrChannel c in p.Channels!)
        {
            if (c.XSampling != 1) return Error($"channel '{c.Name}': x subsampling factor is not 1 ({c.XSampling}) for a {kind} image");
            if (c.YSampling != 1) return Error($"channel '{c.Name}': y subsampling factor is not 1 ({c.YSampling}) for a {kind} image");
        }
        return true;
    }

    private bool ValidateDeep(ExrPart p)
    {
        if (!p.IsDeep) return true;
        if (p.Compression is not (ExrCompression.None or ExrCompression.Rle or ExrCompression.ZipS)) return Error("Invalid compression for deep data");
        return ValidateSampling(p, "deep");
    }

    // ---- Chunks ------------------------------------------------------------------------------------------------------

    private bool LocateChunkTables()
    {
        long at = _position;
        foreach (ExrPart p in _parts)
        {
            int count = p.IsTiled ? CountTiles(p) : 0;
            // The size of tiles counts even for scan lines, should the header give one.
            count = MeasureChunks(p, count);
            string name = p.Name ?? "<first>";
            if (count < 0) return Error($"Invalid chunk count ({count}) for part '{name}'");
            if (p.ChunkCount is { } said && said >= 0 && said != count) Error($"Invalid chunk count ({said}) for part '{name}', expect ({count})");
            p.Chunks = count;
            p.ChunkTable = at;
            at += 8L * count;
        }
        return true;
    }

    private static int CountTiles(ExrPart p)
    {
        ExrBox box = p.DataWindow!.Value;
        (uint Width, uint Height, _) = p.Tiles!.Value;
        bool up = p.RoundMode == 1;
        p.LevelsX = p.LevelsY = 1;
        if (p.LevelMode == 1) p.LevelsX = p.LevelsY = Log2(Math.Max(box.Width, box.Height), up) + 1;
        else if (p.LevelMode == 2) (p.LevelsX, p.LevelsY) = (Log2(box.Width, up) + 1, Log2(box.Height, up) + 1);
        p.TileCountX = Counts(p.LevelsX, box.Width, Width, up);
        p.TileCountY = Counts(p.LevelsY, box.Height, Height, up);
        long total = 0;
        if (p.LevelMode != 2)
            for (int l = 0; l < p.LevelsX; l++) total += (long)p.TileCountX[l] * p.TileCountY[l];
        else
            foreach (int x in p.TileCountX)
                foreach (int y in p.TileCountY)
                    if ((total += (long)x * y) > int.MaxValue) return -1;
        return total > int.MaxValue ? -1 : (int)total;

        static int Log2(long size, bool up) => System.Numerics.BitOperations.Log2((ulong)size) + (up && !System.Numerics.BitOperations.IsPow2(size) ? 1 : 0);

        static int[] Counts(int levels, long size, uint tile, bool up)
        {
            int[] counts = new int[levels];
            for (int l = 0; l < levels; l++) counts[l] = (int)((Math.Max(size + (up ? (1L << l) - 1 : 0) >> l, 1) + tile - 1) / tile);
            return counts;
        }
    }

    private static int MeasureChunks(ExrPart p, int tiles)
    {
        ulong size = 0;
        ExrBox box = p.DataWindow!.Value;
        if (p.Tiles is { } t)
        {
            foreach (ExrChannel c in p.Channels!)
            {
                p.HasLineSampling |= c.YSampling > 1;
                size += (ulong)c.Bytes * ((t.Width + (uint)c.XSampling - 1) / (uint)c.XSampling) * ((t.Height + (uint)c.YSampling - 1) / (uint)c.YSampling);
            }
            p.UnpackedChunk = size;
            // The library divides by the number of lines, which stays zero, when scan lines come with a description of tiles.
            return p.IsTiled ? tiles : 0;
        }
        int lines = LinesOf(p.Compression!.Value);
        foreach (ExrChannel c in p.Channels!)
        {
            ulong channel = (ulong)c.Bytes * (ulong)(box.Width / c.XSampling) * (ulong)lines;
            if (c.YSampling > 1)
            {
                p.HasLineSampling = true;
                if (lines > 1) channel *= (ulong)(lines / c.YSampling);
            }
            size += channel;
        }
        p.UnpackedChunk = size;
        p.LinesPerChunk = lines;
        return (int)((box.Height + lines - 1) / lines);
    }

    public static int LinesOf(ExrCompression compression) => compression switch
    {
        ExrCompression.None or ExrCompression.Rle or ExrCompression.ZipS => 1,
        ExrCompression.Zip or ExrCompression.Pxr24 => 16,
        ExrCompression.Dwab => 256,
        _ => 32,
    };

    /// <summary>
    /// The offsets of the chunks of the first part, or null. A table that a program left incomplete is rebuilt from the
    /// chunks themselves as far as possible.
    /// </summary>
    public long[]? ReadChunkTable()
    {
        ExrPart p = Part;
        if (p.Chunks <= 0) { Error("Invalid file with no chunks"); return null; }
        long bytes = 8L * p.Chunks, first = p.ChunkTable + bytes;
        if (first > _data.Length) { Error($"chunk table size ({bytes}) too big for file size ({_data.Length})"); return null; }
        long[] table = new long[p.Chunks];
        ReadOnlySpan<byte> s = _data.Span[(int)p.ChunkTable..];
        bool complete = true;
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = BinaryPrimitives.ReadInt64LittleEndian(s[(8 * i)..]);
            if ((ulong)table[i] < (ulong)first || (ulong)table[i] >= (ulong)_data.Length) complete = false;
        }
        if (!complete) Rebuild(p, table);
        return table;
    }

    private bool Rebuild(ExrPart p, long[] table)
    {
        long start = _parts[^1].ChunkTable + 8L * _parts[^1].Chunks;
        for (int i = 0; i < table.Length; i++)
        {
            if ((ulong)table[i] >= (ulong)start && (ulong)table[i] < (ulong)_data.Length) start = table[i];
            long at = start;
            int computed = p.LineOrder == 1 ? table.Length - 1 - i : i, found = computed;
            if (!ReadLeader(p, at, ref found, out start)) return false;
            if (!p.IsTiled && computed != found) return false;
            table[found] = at;
        }
        return true;
    }

    private bool ReadLeader(ExrPart p, long at, ref int index, out long next)
    {
        next = at;
        int fields = (p.IsTiled ? 4 : 1) + (_multiPart ? 1 : 0) + (p.IsDeep ? 0 : 1);
        if (at > _data.Length - 4 * fields) return false;
        ReadOnlySpan<byte> s = _data.Span[(int)at..];
        next += 4 * fields;
        if (_multiPart)
        {
            int number = BinaryPrimitives.ReadInt32LittleEndian(s);
            if (number != 0) return Error($"Invalid part number reconstructing chunk table: expect 0, found {number}");
            s = s[4..];
        }
        if (p.IsDeep)
        {
            if (at > _data.Length - 4 * fields - 24) return false;
            long packed = BinaryPrimitives.ReadInt64LittleEndian(_data.Span[(int)(next + 8)..]);
            next += 24;
            if (packed < 0 || packed > _data.Length) return Error($"Invalid chunk size reconstructing chunk table: found out of range {packed}");
            next += packed;
        }
        else
        {
            int packed = BinaryPrimitives.ReadInt32LittleEndian(s[(p.IsTiled ? 16 : 4)..]);
            if (packed < 0 || packed > _data.Length) return Error($"Invalid chunk size reconstructing chunk table: found out of range {packed}");
            next += packed;
        }
        if (p.IsTiled) return FindTile(p, I32(s), I32(s[4..]), I32(s[8..]), I32(s[12..]), out index);
        index = (int)(((long)I32(s) - p.DataWindow!.Value.MinY) / p.LinesPerChunk);
        return true;
    }

    private static int I32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32LittleEndian(s);

    /// <summary>The number of a tile's chunk. Levels follow each other, in ripmaps by rows of levels.</summary>
    private bool FindTile(ExrPart p, int x, int y, int levelX, int levelY, out int index)
    {
        index = 0;
        if (x < 0 || y < 0 || levelX < 0 || levelY < 0) return Error($"Invalid tile indices provided ({x}, {y}, level {levelX}, {levelY})");
        bool rip = p.LevelMode == 2;
        if (!rip && levelX != levelY)
            return Error($"Request for tile ({x}, {y}) level ({levelX}, {levelY}), but single level and mipmap tiles must have same level x and y");
        string level = rip ? $"{levelX}, {levelY}" : $"{levelX}";
        if (levelX >= p.LevelsX) return Error($"Request for tile ({x}, {y}) level {level}, but {(rip ? "x level" : "level")} past available levels ({p.LevelsX})");
        if (levelY >= p.LevelsY) return Error($"Request for tile ({x}, {y}) level {level}, but y level past available levels ({p.LevelsY})");
        int across = p.TileCountX[levelX], down = p.TileCountY[levelY];
        if (x >= across || y >= down)
            return Error(rip ? $"Request for tile ({x}, {y}) at rip level {level} level only has {across} x {down} tiles"
                : $"Request for tile ({x}, {y}) level {level}, but level only has {across} x {down} tiles");
        long offset = (long)y * across + x;
        if (!rip) for (int l = 0; l < levelX; l++) offset += (long)p.TileCountX[l] * p.TileCountY[l];
        else
        {
            for (int l = 0; l < levelY; l++) for (int k = 0; k < levelX; k++) offset += (long)p.TileCountX[k] * p.TileCountY[l];
            for (int k = 0; k < levelX; k++) offset += (long)p.TileCountX[k] * down;
        }
        if (offset >= p.Chunks) return Error($"Invalid tile chunk offset {offset} ({p.Chunks} avail)");
        index = (int)offset;
        return true;
    }

    /// <summary>Checks the leader of a band of scan lines. Reports problems to <paramref name="errors"/>, so that threads can use it.</summary>
    public bool TryGetBand(long[] table, int index, List<string> errors, out ExrChunk chunk)
    {
        ExrPart p = Part;
        ExrBox box = p.DataWindow!.Value;
        int y = box.MinY + index * p.LinesPerChunk, height = (int)Math.Min(p.LinesPerChunk, (long)box.MaxY - y + 1), fields = _multiPart ? 3 : 2;
        long at = table[index];
        chunk = default;
        if ((ulong)at < (ulong)(p.ChunkTable + 8L * p.Chunks) || (ulong)at > (ulong)_data.Length)
            return Fail($"Corrupt chunk offset table: scanline {y}, chunk index {index} recorded at file offset {(ulong)at}");
        if (at > _data.Length - 4 * fields) return false;
        ReadOnlySpan<byte> s = _data.Span[(int)at..];
        string where = $"scanline {y} (chunk {index}), found corrupt leader: ";
        if (_multiPart)
        {
            if (I32(s) != 0) return Fail($"Preparing read {where}part says {I32(s)}, expected 0");
            s = s[4..];
        }
        if (I32(s) != y) return Fail($"Preparing to read {where}scanline says {I32(s)}, expected {y}");
        int packed = I32(s[4..]);
        if (packed < 0 || (ulong)packed > p.UnpackedChunk)
            return Fail($"Preparing to read {where}packed data size says {(ulong)packed}, must be between 0 and {p.UnpackedChunk}");
        long data = at + 4 * fields;
        if (data + packed > _data.Length) return Fail($"Preparing to read {where}packed size {packed}, file size {_data.Length}");
        ulong size = UnpackedSize(p, y, box.Width, height);
        if (packed == 0 && size > 0) return Fail("Invalid packed size of 0");
        if (size > (ulong)Array.MaxLength) return Fail($"Unable to allocate {size} bytes");
        chunk = new(box.MinX, y, (int)box.Width, height, data, packed, (int)size);
        return true;

        bool Fail(string message)
        {
            errors.Add(message);
            return false;
        }
    }

    private static ulong UnpackedSize(ExrPart p, int y, long width, int height)
    {
        if (!p.HasLineSampling && height == p.LinesPerChunk) return p.UnpackedChunk;
        ulong size = 0;
        foreach (ExrChannel c in p.Channels!)
        {
            ulong channel = (ulong)c.Bytes * (ulong)width / (ulong)c.XSampling * (ulong)height;
            if (c.YSampling > 1)
            {
                if (height > 1) channel /= (ulong)Math.Min(c.YSampling, height);
                else if (y % c.YSampling != 0) channel = 0;
            }
            size += channel;
        }
        return size;
    }

    /// <summary>Checks the leader of a tile of the first level.</summary>
    public bool TryGetTile(long[] table, int x, int y, List<string> errors, out ExrChunk chunk)
    {
        ExrPart p = Part;
        ExrBox box = p.DataWindow!.Value;
        (uint tileWidth, uint tileHeight, _) = p.Tiles!.Value;
        int index = y * p.TileCountX[0] + x, fields = _multiPart ? 6 : 5;
        int width = (int)Math.Min(tileWidth, box.Width - (long)x * tileWidth), height = (int)Math.Min(tileHeight, box.Height - (long)y * tileHeight);
        chunk = default;
        ulong size = 0;
        foreach (ExrChannel c in p.Channels!) size += (ulong)c.Bytes * (ulong)width * (ulong)height;
        long at = table[index];
        if ((ulong)at < (ulong)(p.ChunkTable + 8L * p.Chunks) || (ulong)at > (ulong)_data.Length)
            return Fail($"Corrupt chunk offset table: tile ({x}, {y}), level (0, 0), chunk index {index} recorded at file offset {(ulong)at}");
        if (at > _data.Length - 4 * fields)
            return Fail($"Unable to read information block for tile ({x}, {y}), level (0, 0): request {4 * fields} bytes from offset {at}, got {_data.Length - at} bytes");
        ReadOnlySpan<byte> s = _data.Span[(int)at..];
        string where = $"Corrupt tile ({x}, {y}), level (0, 0) (chunk {index}): ";
        if (_multiPart)
        {
            if (I32(s) != 0) return Fail($"{where}bad part number ({I32(s)}, expect 0)");
            s = s[4..];
        }
        if (I32(s) != x) return Fail($"{where}bad tile x coordinate ({I32(s)}, expect {x})");
        if (I32(s[4..]) != y) return Fail($"{where}bad tile Y coordinate ({I32(s[4..])}, expect {y})");
        if (I32(s[8..]) != 0) return Fail($"{where}bad tile mip/rip level X ({I32(s[8..])}, expect 0)");
        if (I32(s[12..]) != 0) return Fail($"{where}bad tile mip/rip level Y ({I32(s[12..])}, expect 0)");
        int packed = I32(s[16..]);
        if (packed <= 0 || (ulong)packed > size) return Fail($"{where}invalid packed size {packed} vs unpacked size {size}");
        long data = at + 4 * fields;
        if (data + packed > _data.Length) return Fail($"{where}access past end of file: packed size ({packed}) at offset {data} vs size of file {_data.Length}");
        if (size > (ulong)Array.MaxLength) return Fail($"Unable to allocate {size} bytes");
        chunk = new(x, y, width, height, data, packed, (int)size);
        return true;

        bool Fail(string message)
        {
            errors.Add(message);
            return false;
        }
    }
}
