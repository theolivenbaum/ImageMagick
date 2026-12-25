// Ported from OpenJPEG 2.5.0 (j2k.c, cio.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Buffers.Binary;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>
/// Reads a JPEG 2000 codestream. What the original refuses is refused here, and what it lets pass is read the same way;
/// it reads in strict mode, where missing data is an error.
/// </summary>
internal sealed class J2kReader(ReadOnlyMemory<byte> data, int position, int reduce, int layers)
{
    [Flags]
    private enum State
    {
        MainSize = 2, Main = 4, TilePartStart = 8, TilePart = 0x10, Data = 0x80, End = 0x100, NoEnd = 0x40,
    }

    /// <summary>A custom component transform record (MCT). It is read, but applies to nothing the syntax can express.</summary>
    private readonly record struct TransformArray(int Index, int ElementType, byte[]? Data);

    private readonly record struct TransformCollection(int Index, int Components, int Matrix, int Offset);

    /// <summary>Coding parameters of a tile (opj_tcp_t), and its data as far as it was read.</summary>
    private sealed class TileState
    {
        public int CodingStyle, Layers, LayersToDecode, ComponentTransform;
        public J2kProgression Progression;
        public J2kTileComponentParams[] Components = [];
        public bool SharesComponents;
        public J2kPoc[] Pocs = [];
        public List<TransformArray> Arrays = [];
        public List<TransformCollection> Collections = [];
        public byte[]?[]? Headers;
        public byte[]? MergedHeaders;
        public int Part = -1;
        public uint Parts;
        public List<ReadOnlyMemory<byte>>? Data;

        public TileState Copy() => new()
        {
            CodingStyle = CodingStyle, Layers = Layers, LayersToDecode = LayersToDecode, ComponentTransform = ComponentTransform,
            Progression = Progression, Components = Components, SharesComponents = true, Pocs = Pocs, Arrays = [.. Arrays], Collections = [.. Collections],
        };

        /// <summary>The component parameters for writing: the array is shared with other tiles until then.</summary>
        public J2kTileComponentParams[] Own()
        {
            if (SharesComponents) Components = (J2kTileComponentParams[])Components.Clone();
            SharesComponents = false;
            return Components;
        }
    }

    private readonly ReadOnlyMemory<byte> _memory = data;
    private int _position = position;
    private State _state;
    private J2kTileGrid _grid;
    private readonly TileState _default = new();
    private TileState?[] _tiles = [];
    private byte[]?[]? _packedMarkers;
    private PackedHeaders? _packedHeaders;
    private int _tile, _wantedTile = -1;
    private bool _lastTilePart, _canDecode, _skip, _partsCorrection, _partsChecked;
    private uint _tilePartLength;
    private uint _tileX0, _tileY0, _tileX1, _tileY1;

    /// <summary>The image as the codestream describes it. Its components have data after <see cref="Decode"/>.</summary>
    public J2kImage Image { get; } = new();

    /// <summary>The part of the image that is to be decoded, and the result.</summary>
    public J2kImage Output { get; private set; } = new();

    public int Layers => _default.Layers;
    /// <summary>A tile asked for a component transform that needs more components. The original reports that and goes on.</summary>
    public bool SkippedTransform { get; private set; }
    public int Position => _position;

    /// <summary>Size of the image by the JP2 header, which must agree; or 0.</summary>
    public uint ExpectedWidth, ExpectedHeight;

    private ReadOnlySpan<byte> Data => _memory.Span;
    private int Left => Data.Length - _position;
    private static MagickException Error(string message) => J2k.Error(message);

    private int ReadMarker()
    {
        if (Left < 2) throw Error("stream too short");
        int v = BinaryPrimitives.ReadUInt16BigEndian(Data[_position..]);
        _position += 2;
        return v;
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Left < n) throw Error("marker is not complete");
        ReadOnlySpan<byte> s = Data.Slice(_position, n);
        _position += n;
        return s;
    }

    // ---- Main header ------------------------------------------------------------------------------------------------

    private static State? StatesOf(int marker) => marker switch
    {
        J2k.Sot => State.Main | State.TilePartStart,
        J2k.Cod or J2k.Coc or J2k.Rgn or J2k.Qcd or J2k.Qcc or J2k.Poc or J2k.Com or J2k.Mct or J2k.Mcc or J2k.Mco => State.Main | State.TilePart,
        J2k.Siz => State.MainSize,
        J2k.Tlm or J2k.Plm or J2k.Ppm or J2k.Crg or J2k.Cbd or J2k.Cap or J2k.Cpf => State.Main,
        J2k.Plt or J2k.Ppt => State.TilePart,
        J2k.Sop => 0,
        _ => null,
    };

    /// <summary>opj_j2k_read_header().</summary>
    public void ReadHeader()
    {
        if (ReadMarker() != J2k.Soc) throw Error("expected a SOC marker");
        _state = State.MainSize;
        bool size = false, coding = false, quantization = false;
        for (int marker = ReadMarker(); marker != J2k.Sot; marker = ReadMarker())
        {
            if (marker < 0xFF00) throw Error($"expected a marker instead of {marker:x}");
            if (StatesOf(marker) is null)
            {
                marker = SkipUnknown();
                if (marker == J2k.Sot) break;
            }
            size |= marker == J2k.Siz;
            coding |= marker == J2k.Cod;
            quantization |= marker == J2k.Qcd;
            if ((_state & StatesOf(marker)) == 0) throw Error("marker is not compliant with its position");
            int length = ReadMarker();
            if (length < 2) throw Error("invalid marker size");
            Handle(marker, Take(length - 2));
        }
        if (!size || !coding || !quantization) throw Error("required SIZ, COD or QCD marker not found in main header");
        if (_packedMarkers is not null) _packedHeaders = new(MergePackedHeaders(_packedMarkers, true));
        _state = State.TilePartStart;
        _tiles = new TileState?[checked((int)(_grid.Tw * _grid.Th))];
        (_tileX0, _tileY0, _tileX1, _tileY1) = (0, 0, _grid.Tw, _grid.Th);
        Output = new J2kImage { X0 = Image.X0, Y0 = Image.Y0, X1 = Image.X1, Y1 = Image.Y1, ColorSpace = Image.ColorSpace,
            Components = Array.ConvertAll(Image.Components, static c => c.Clone()) };
    }

    /// <summary>opj_j2k_read_unk(): goes on to the next known marker.</summary>
    private int SkipUnknown()
    {
        for (;;)
        {
            int marker = ReadMarker();
            if (marker < 0xFF00) continue;
            if (StatesOf(marker) is not { } states)
            {
                if ((_state & (State.Main | State.TilePart)) == 0) throw Error("marker is not compliant with its position");
                continue;
            }
            if ((_state & states) == 0) throw Error("marker is not compliant with its position");
            return marker;
        }
    }

    private TileState Current => _state == State.TilePart ? _tiles[_tile]! : _default;

    private void Handle(int marker, ReadOnlySpan<byte> s)
    {
        switch (marker)
        {
            case J2k.Siz: ReadSize(s); break;
            case J2k.Cod: ReadCoding(s); break;
            case J2k.Coc: ReadComponentCoding(s); break;
            case J2k.Qcd:
            {
                J2kTileComponentParams[] all = Current.Own();
                if (ReadQuantization(ref all[0], s) != s.Length) throw Error("error reading QCD marker");
                for (int i = 1; i < all.Length; i++)
                    (all[i].QuantStyle, all[i].GuardBits, all[i].Steps) = (all[0].QuantStyle, all[0].GuardBits, all[0].Steps);
                break;
            }
            case J2k.Qcc:
            {
                int c = ReadComponentIndex(ref s, "QCC");
                if (ReadQuantization(ref Current.Own()[c], s) != s.Length) throw Error("error reading QCC marker");
                break;
            }
            case J2k.Poc: ReadProgressions(s); break;
            case J2k.Rgn:
            {
                int room = Image.Components.Length <= 256 ? 1 : 2;
                if (s.Length != 2 + room) throw Error("error reading RGN marker");
                int c = Number(s, room);
                if (c >= Image.Components.Length) throw Error("bad component number in RGN");
                Current.Own()[c].RoiShift = s[room + 1];
                break;
            }
            case J2k.Tlm:
            {
                if (s.Length < 2) throw Error("error reading TLM marker");
                int st = s[1] >> 4 & 3, sp = s[1] >> 6 & 1;
                if ((s.Length - 2) % ((sp + 1) * 2 + st) != 0) throw Error("error reading TLM marker");
                break;
            }
            case J2k.Plm:
                if (s.Length < 1) throw Error("error reading PLM marker");
                break;
            case J2k.Plt:
            {
                if (s.Length < 1) throw Error("error reading PLT marker");
                uint length = 0;
                foreach (byte b in s[1..])
                {
                    length |= b & 0x7Fu;
                    length = (b & 0x80) != 0 ? length << 7 : 0;
                }
                if (length != 0) throw Error("error reading PLT marker");
                break;
            }
            case J2k.Crg:
                if (s.Length != Image.Components.Length * 4) throw Error("error reading CRG marker");
                break;
            case J2k.Cbd:
                if (s.Length != Image.Components.Length + 2 || Number(s, 2) != Image.Components.Length) throw Error("error reading CBD marker");
                for (int i = 0; i < Image.Components.Length; i++)
                {
                    Image.Components[i].Signed = (s[2 + i] & 0x80) != 0;
                    Image.Components[i].Precision = (s[2 + i] & 0x7F) + 1;
                    if (Image.Components[i].Precision > 31) throw Error("unsupported precision");
                }
                break;
            case J2k.Ppm:
                if (s.Length < 2) throw Error("error reading PPM marker");
                AddPackedHeaders(ref _packedMarkers, s, "PPM");
                break;
            case J2k.Ppt:
                if (s.Length < 2) throw Error("error reading PPT marker");
                if (_packedMarkers is not null) throw Error("PPT marker with packet headers in the main header");
                AddPackedHeaders(ref _tiles[_tile]!.Headers, s, "PPT");
                break;
            case J2k.Mct: ReadTransformArray(s); break;
            case J2k.Mcc: ReadTransformCollection(s); break;
            case J2k.Mco: ReadTransformOrder(s); break;
            case J2k.Sot: ReadTilePart(s); break;
        }
    }

    private static int Number(ReadOnlySpan<byte> s, int bytes) => bytes == 1 ? s[0] : BinaryPrimitives.ReadUInt16BigEndian(s);
    private static uint U32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);

    private void ReadSize(ReadOnlySpan<byte> s)
    {
        if (s.Length < 36 || (s.Length - 36) % 3 != 0) throw Error("error with SIZ marker size");
        J2kImage image = Image;
        (image.X1, image.Y1, image.X0, image.Y0) = (U32(s[2..]), U32(s[6..]), U32(s[10..]), U32(s[14..]));
        ref J2kTileGrid g = ref _grid;
        (g.Tdx, g.Tdy, g.Tx0, g.Ty0) = (U32(s[18..]), U32(s[22..]), U32(s[26..]), U32(s[30..]));
        int count = Number(s[34..], 2);
        if (count >= 16385 || count != (s.Length - 36) / 3 || count == 0) throw Error("illegal number of components");
        if (image.X0 >= image.X1 || image.Y0 >= image.Y1) throw Error("negative or zero image size");
        if (g.Tdx == 0 || g.Tdy == 0) throw Error("invalid tile size");
        if (g.Tx0 > image.X0 || g.Ty0 > image.Y0 || J2k.AddSaturate(g.Tx0, g.Tdx) <= image.X0 || J2k.AddSaturate(g.Ty0, g.Tdy) <= image.Y0)
            throw Error("illegal tile offset");
        if (ExpectedWidth > 0 && ExpectedHeight > 0 && (ExpectedWidth != image.X1 - image.X0 || ExpectedHeight != image.Y1 - image.Y0))
            throw Error("the size of the JP2 header does not match the codestream");
        image.Components = new J2kComponent[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> c = s.Slice(36 + 3 * i, 3);
            if (c[1] == 0 || c[2] == 0) throw Error("invalid subsampling of a component");
            int precision = (c[0] & 0x7F) + 1;
            if (precision > 31) throw Error("unsupported precision of a component");
            image.Components[i] = new() { Precision = precision, Signed = (c[0] & 0x80) != 0, Dx = c[1], Dy = c[2], Factor = (uint)reduce };
        }
        g.Tw = unchecked((uint)J2k.CeilDiv((int)(image.X1 - g.Tx0), (int)g.Tdx));
        g.Th = unchecked((uint)J2k.CeilDiv((int)(image.Y1 - g.Ty0), (int)g.Tdy));
        if (g.Tw == 0 || g.Th == 0 || g.Tw > 65535 / g.Th) throw Error("invalid number of tiles");
        _default.Components = new J2kTileComponentParams[count];
        for (int i = 0; i < count; i++)
        {
            ref J2kTileComponentParams p = ref _default.Components[i];
            p.Steps = [];
            p.Precincts = [];
            if (!image.Components[i].Signed) p.DcLevelShift = 1 << image.Components[i].Precision - 1;
        }
        // opj_image_comp_header_update(), with the reduction that a decoding area applies later.
        uint x0 = Math.Max(g.Tx0, image.X0), y0 = Math.Max(g.Ty0, image.Y0);
        uint x1 = Math.Min(J2k.AddSaturate(unchecked(g.Tx0 + (g.Tw - 1) * g.Tdx), g.Tdx), image.X1);
        uint y1 = Math.Min(J2k.AddSaturate(unchecked(g.Ty0 + (g.Th - 1) * g.Tdy), g.Tdy), image.Y1);
        foreach (J2kComponent c in image.Components)
        {
            (c.X0, c.Y0) = (J2k.CeilDiv(x0, c.Dx), J2k.CeilDiv(y0, c.Dy));
            c.W = J2k.CeilDivPow2(J2k.CeilDiv(x1, c.Dx) - c.X0, reduce);
            c.H = J2k.CeilDivPow2(J2k.CeilDiv(y1, c.Dy) - c.Y0, reduce);
        }
        _state = State.Main;
    }

    private void ReadCoding(ReadOnlySpan<byte> s)
    {
        TileState t = Current;
        if (s.Length < 5) throw Error("error reading COD marker");
        t.CodingStyle = s[0];
        if ((s[0] & ~7) != 0) throw Error("unknown Scod value in COD marker");
        t.Progression = s[1] > 4 ? J2kProgression.Unknown : (J2kProgression)s[1];
        t.Layers = Number(s[2..], 2);
        if (t.Layers == 0) throw Error("invalid number of layers in COD marker");
        t.LayersToDecode = layers > 0 ? layers : t.Layers;
        t.ComponentTransform = s[4];
        if (s[4] > 1) throw Error("invalid multiple component transformation");
        J2kTileComponentParams[] all = t.Own();
        for (int i = 0; i < all.Length; i++) all[i].CodingStyle = s[0] & J2k.StylePrecincts;
        s = s[5..];
        ref J2kTileComponentParams a = ref all[0];
        if (ReadCodingParameters(ref a, s) != s.Length) throw Error("error reading COD marker");
        for (int i = 1; i < all.Length; i++)
        {
            ref J2kTileComponentParams p = ref all[i];
            (p.Resolutions, p.BlockWidthExp, p.BlockHeightExp, p.BlockStyle, p.Reversible, p.Precincts)
                = (a.Resolutions, a.BlockWidthExp, a.BlockHeightExp, a.BlockStyle, a.Reversible, a.Precincts);
        }
    }

    private int ReadComponentIndex(ref ReadOnlySpan<byte> s, string marker)
    {
        int room = Image.Components.Length <= 256 ? 1 : 2;
        if (s.Length < room) throw Error($"error reading {marker} marker");
        int c = Number(s, room);
        if (c >= Image.Components.Length) throw Error($"bad number of components in {marker} marker");
        s = s[room..];
        return c;
    }

    private void ReadComponentCoding(ReadOnlySpan<byte> s)
    {
        if (s.Length < (Image.Components.Length <= 256 ? 1 : 2) + 1) throw Error("error reading COC marker");
        int c = ReadComponentIndex(ref s, "COC");
        ref J2kTileComponentParams p = ref Current.Own()[c];
        p.CodingStyle = s[0];
        s = s[1..];
        if (ReadCodingParameters(ref p, s) != s.Length) throw Error("error reading COC marker");
    }

    /// <summary>opj_j2k_read_SPCod_SPCoc(); returns the bytes used.</summary>
    private int ReadCodingParameters(ref J2kTileComponentParams p, ReadOnlySpan<byte> s)
    {
        if (s.Length < 5) throw Error("error reading SPCod SPCoc element");
        p.Resolutions = s[0] + 1;
        if (p.Resolutions > J2k.MaxResolutions) throw Error("invalid number of resolutions");
        if ((uint)reduce >= (uint)p.Resolutions) throw Error("the number of resolutions to remove is not less than that of a tile component");
        (p.BlockWidthExp, p.BlockHeightExp) = (s[1] + 2, s[2] + 2);
        if (p.BlockWidthExp > 10 || p.BlockHeightExp > 10 || p.BlockWidthExp + p.BlockHeightExp > 12) throw Error("invalid code block size");
        p.BlockStyle = s[3];
        if ((s[3] & J2k.BlockHtMixed) != 0) throw Error("mixed HT code block style is not supported");
        p.Reversible = s[4];
        if (s[4] > 1) throw Error("invalid wavelet transformation");
        var precincts = new byte[p.Resolutions];
        if ((p.CodingStyle & J2k.StylePrecincts) == 0)
        {
            precincts.AsSpan().Fill(0xFF);
            p.Precincts = precincts;
            return 5;
        }
        if (s.Length < 5 + precincts.Length) throw Error("error reading SPCod SPCoc element");
        s.Slice(5, precincts.Length).CopyTo(precincts);
        for (int i = 1; i < precincts.Length; i++)
            if ((precincts[i] & 15) == 0 || precincts[i] >> 4 == 0) throw Error("invalid precinct size");
        p.Precincts = precincts;
        return 5 + precincts.Length;
    }

    /// <summary>opj_j2k_read_SQcd_SQcc(); returns the bytes used.</summary>
    private static int ReadQuantization(ref J2kTileComponentParams p, ReadOnlySpan<byte> s)
    {
        if (s.Length < 1) throw Error("error reading SQcd or SQcc element");
        (p.QuantStyle, p.GuardBits) = (s[0] & 31, s[0] >> 5);
        s = s[1..];
        bool plain = p.QuantStyle == J2k.NoQuantization;
        int bands = p.QuantStyle == J2k.ScalarDerived ? 1 : plain ? s.Length : s.Length / 2;
        if (!plain && s.Length < 2 * bands) throw Error("error reading SQcd or SQcc element");
        var steps = new J2kStep[J2k.MaxBands];
        // What the marker does not mention stays as it was.
        p.Steps.AsSpan().CopyTo(steps);
        for (int b = 0; b < Math.Min(bands, steps.Length); b++)
        {
            int v = plain ? s[b] : Number(s[(2 * b)..], 2);
            steps[b] = plain ? new((short)(v >> 3), 0) : new((short)(v >> 11), (short)(v & 0x7FF));
        }
        if (p.QuantStyle == J2k.ScalarDerived)
            for (int b = 1; b < steps.Length; b++)
                steps[b] = new((short)Math.Max(0, steps[0].Exponent - (b - 1) / 3), steps[0].Mantissa);
        p.Steps = steps;
        return 1 + (plain ? bands : 2 * bands);
    }

    private void ReadProgressions(ReadOnlySpan<byte> s)
    {
        int count = Image.Components.Length, room = count <= 256 ? 1 : 2, chunk = 5 + 2 * room;
        if (s.Length < chunk || s.Length % chunk != 0) throw Error("error reading POC marker");
        TileState t = Current;
        J2kPoc[] old = t.Pocs, all = new J2kPoc[old.Length + s.Length / chunk];
        if (all.Length >= J2k.MaxPocs) throw Error("too many POCs");
        old.CopyTo(all, 0);
        for (int i = old.Length; i < all.Length; i++, s = s[chunk..])
            all[i] = new J2kPoc
            {
                Resolution0 = s[0], Component0 = (uint)Number(s[1..], room), Layer1 = (uint)Math.Min(Number(s[(1 + room)..], 2), t.Layers),
                Resolution1 = s[3 + room], Component1 = (uint)Math.Min(Number(s[(4 + room)..], room), count),
                Progression = s[4 + 2 * room] > 4 ? J2kProgression.Unknown : (J2kProgression)s[4 + 2 * room],
            };
        t.Pocs = all;
    }

    private static void AddPackedHeaders(ref byte[]?[]? markers, ReadOnlySpan<byte> s, string name)
    {
        markers ??= new byte[]?[256];
        if (markers[s[0]] is not null) throw Error($"index of {name} marker already read");
        markers[s[0]] = s[1..].ToArray();
    }

    /// <summary>
    /// Joins packet headers in the order of their indices. In the main header (PPM) each piece for a tile part is preceded by
    /// its length, which goes on in the next marker if necessary.
    /// </summary>
    private static byte[] MergePackedHeaders(byte[]?[] markers, bool main)
    {
        var all = new MemoryStream();
        foreach (byte[]? m in markers) all.Write(m);
        byte[] joined = all.ToArray();
        if (!main) return joined;
        int write = 0, left = 0;
        foreach (byte[]? m in markers)
        {
            if (m is null) continue;
            ReadOnlySpan<byte> s = m;
            while (s.Length > 0)
            {
                if (left == 0)
                {
                    // The length itself may not be split.
                    if (s.Length < 4) throw Error("not enough bytes to read Nppm");
                    uint n = U32(s);
                    s = s[4..];
                    if (n > (uint)joined.Length) throw Error("corrupted PPM markers");
                    left = (int)n;
                    continue;
                }
                int take = Math.Min(left, s.Length);
                s[..take].CopyTo(joined.AsSpan(write));
                write += take;
                left -= take;
                s = s[take..];
            }
        }
        if (left != 0) throw Error("corrupted PPM markers");
        return joined[..write];
    }

    private void ReadTransformArray(ReadOnlySpan<byte> s)
    {
        if (s.Length < 2) throw Error("error reading MCT marker");
        if (Number(s, 2) != 0) return;
        if (s.Length <= 6) throw Error("error reading MCT marker");
        int kind = Number(s[2..], 2);
        List<TransformArray> arrays = Current.Arrays;
        int i = arrays.FindIndex(a => a.Index == (kind & 0xFF));
        if (i < 0)
        {
            i = arrays.Count;
            arrays.Add(default);
        }
        arrays[i] = new(kind & 0xFF, kind >> 10 & 3, Number(s[4..], 2) != 0 ? null : s[6..].ToArray());
    }

    private void ReadTransformCollection(ReadOnlySpan<byte> s)
    {
        if (s.Length < 2) throw Error("error reading MCC marker");
        if (Number(s, 2) != 0) return;
        if (s.Length < 7) throw Error("error reading MCC marker");
        List<TransformCollection> collections = Current.Collections;
        int index = s[2];
        if (Number(s[3..], 2) != 0) return;
        int stages = Number(s[5..], 2);
        if (stages > 1) return;
        s = s[7..];
        int slot = collections.FindIndex(c => c.Index == index);
        TransformCollection record = slot < 0 ? new(index, 0, -1, -1) : collections[slot];
        if (stages == 1)
        {
            if (s.Length < 3) throw Error("error reading MCC marker");
            if (s[0] != 1) return;
            int count = ReadList(ref s, 1, 2, out bool plain);
            if (!plain) return;
            if (ReadList(ref s, 0, 3, out plain) != count || !plain) return;
            int matrixIndex = s[2], offsetIndex = s[1];
            int matrix = Current.Arrays.FindIndex(a => a.Index == matrixIndex), offset = Current.Arrays.FindIndex(a => a.Index == offsetIndex);
            if (matrixIndex != 0 && matrix < 0 || offsetIndex != 0 && offset < 0) throw Error("error reading MCC marker");
            record = new(index, count, matrixIndex != 0 ? matrix : -1, offsetIndex != 0 ? offset : -1);
            s = s[3..];
        }
        if (slot >= 0) collections[slot] = record;
        if (s.Length != 0) throw Error("error reading MCC marker");
        if (slot < 0) collections.Add(record);

        static int ReadList(ref ReadOnlySpan<byte> s, int skip, int tail, out bool plain)
        {
            int n = Number(s[skip..], 2), size = 1 + (n >> 15);
            n &= 0x7FFF;
            s = s[(skip + 2)..];
            if (s.Length < size * n + tail) throw Error("error reading MCC marker");
            plain = true;
            for (int i = 0; i < n; i++) plain &= Number(s[(i * size)..], size) == i;
            s = s[(n * size)..];
            return n;
        }
    }

    private void ReadTransformOrder(ReadOnlySpan<byte> s)
    {
        if (s.Length < 1) throw Error("error reading MCO marker");
        if (s[0] > 1) return;
        if (s.Length != s[0] + 1) throw Error("error reading MCO marker");
        TileState t = Current;
        J2kTileComponentParams[] all = t.Own();
        for (int i = 0; i < all.Length; i++) all[i].DcLevelShift = 0;
        // opj_j2k_add_mct() looks at the first record only.
        if (s[0] == 0 || t.Collections.Count == 0 || t.Collections[0].Index != s[1] || t.Collections[0].Components != all.Length) return;
        ReadOnlySpan<int> sizes = [2, 4, 4, 8];
        TransformCollection record = t.Collections[0];
        if (record.Matrix >= 0)
        {
            TransformArray matrix = t.Arrays[record.Matrix];
            if ((matrix.Data?.Length ?? 0) != (long)sizes[matrix.ElementType] * all.Length * all.Length) throw Error("error reading MCO marker");
        }
        if (record.Offset < 0) return;
        TransformArray offsets = t.Arrays[record.Offset];
        ReadOnlySpan<byte> d = offsets.Data;
        int size = sizes[offsets.ElementType];
        if (d.Length != size * all.Length) throw Error("error reading MCO marker");
        for (int i = 0; i < all.Length; i++, d = d[size..])
            all[i].DcLevelShift = offsets.ElementType switch
            {
                0 => BinaryPrimitives.ReadInt16BigEndian(d),
                1 => BinaryPrimitives.ReadInt32BigEndian(d),
                2 => (int)BinaryPrimitives.ReadSingleBigEndian(d),
                _ => (int)BinaryPrimitives.ReadDoubleBigEndian(d),
            };
    }

    // ---- Decoding area ----------------------------------------------------------------------------------------------

    /// <summary>opj_j2k_set_decode_area().</summary>
    public void SetDecodeArea(int x0, int y0, int x1, int y1)
    {
        ref J2kTileGrid g = ref _grid;
        if (x0 == 0 && y0 == 0 && x1 == 0 && y1 == 0)
        {
            (Output.X0, Output.Y0, Output.X1, Output.Y1) = (Image.X0, Image.Y0, Image.X1, Image.Y1);
            UpdateOutputSize();
            return;
        }
        (Output.X0, _tileX0) = Start(x0, Image.X0, Image.X1, g.Tx0, g.Tdx);
        (Output.Y0, _tileY0) = Start(y0, Image.Y0, Image.Y1, g.Ty0, g.Tdy);
        (Output.X1, _tileX1) = End(x1, Image.X0, Image.X1, g.Tx0, g.Tdx, g.Tw);
        (Output.Y1, _tileY1) = End(y1, Image.Y0, Image.Y1, g.Ty0, g.Tdy, g.Th);
        UpdateOutputSize();

        static (uint, uint) Start(int v, uint from, uint to, uint origin, uint size)
        {
            if (v < 0 || (uint)v > to) throw Error("start of the decoded area is outside the image area");
            return (uint)v < from ? (from, 0) : ((uint)v, ((uint)v - origin) / size);
        }

        static (uint, uint) End(int v, uint from, uint to, uint origin, uint size, uint count)
        {
            if (v <= 0 || (uint)v < from) throw Error("end of the decoded area is outside the image area");
            return (uint)v > to ? (to, count) : ((uint)v, J2k.CeilDiv((uint)v - origin, size));
        }
    }

    /// <summary>opj_j2k_update_image_dimensions().</summary>
    private void UpdateOutputSize()
    {
        J2kImage o = Output;
        if (o.X0 > int.MaxValue || o.Y0 > int.MaxValue || o.X1 > int.MaxValue || o.Y1 > int.MaxValue) throw Error("image coordinates above INT_MAX are not supported");
        foreach (J2kComponent c in o.Components)
        {
            (c.X0, c.Y0) = (J2k.CeilDiv(o.X0, c.Dx), J2k.CeilDiv(o.Y0, c.Dy));
            long w = (long)J2k.CeilDivPow2(J2k.CeilDiv(o.X1, c.Dx), reduce) - J2k.CeilDivPow2(c.X0, reduce);
            long h = (long)J2k.CeilDivPow2(J2k.CeilDiv(o.Y1, c.Dy), reduce) - J2k.CeilDivPow2(c.Y0, reduce);
            if (w < 0 || h < 0) throw Error("size of the decoded component image is incorrect");
            (c.W, c.H) = ((uint)w, (uint)h);
        }
    }

    // ---- Tiles ------------------------------------------------------------------------------------------------------

    private void ReadTilePart(ReadOnlySpan<byte> s)
    {
        if (s.Length != 8) throw Error("error reading SOT marker");
        int tile = Number(s, 2), part = s[6];
        uint length = U32(s[2..]), parts = s[7];
        if (tile >= _tiles.Length) throw Error("invalid tile number");
        _tile = tile;
        TileState t = _tiles[tile] ??= _default.Copy();
        if ((_wantedTile < 0 || tile == _wantedTile) && t.Part + 1 != part) throw Error("invalid tile-part index");
        t.Part = part;
        if (length is not 0 and < 14 and not 12) throw Error("Psot value is not correct");
        if (length == 0) _lastTilePart = true;
        if (t.Parts != 0 && part >= t.Parts) throw Error("invalid number of tile parts");
        if (parts != 0)
        {
            if (_partsCorrection) parts++;
            if (part >= parts) throw Error("invalid number of tile parts");
            t.Parts = parts;
        }
        if (t.Parts == part + 1) _canDecode = true;
        _tilePartLength = _lastTilePart ? 0 : length - 12;
        _state = State.TilePart;
        uint x = (uint)tile % _grid.Tw, y = (uint)tile / _grid.Tw;
        _skip = _wantedTile < 0 ? x < _tileX0 || x >= _tileX1 || y < _tileY0 || y >= _tileY1 : tile != _wantedTile;
    }

    private void ReadTileData()
    {
        TileState t = _tiles[_tile]!;
        if (_lastTilePart) _tilePartLength = unchecked((uint)(Left - 2));
        else if (_tilePartLength >= 2) _tilePartLength -= 2;
        if (_tilePartLength > (uint)Left) throw Error("tile part length size inconsistent with stream length");
        int length = (int)_tilePartLength;
        if (length != 0) (t.Data ??= []).Add(_memory.Slice(_position, length));
        _position += length;
        _state = State.TilePartStart;
    }

    /// <summary>opj_j2k_need_nb_tile_parts_correction(): some files count tile parts from zero.</summary>
    private bool NeedsPartsCorrection()
    {
        ReadOnlySpan<byte> s = Data[_position..];
        for (;;)
        {
            if (s.Length < 2 || Number(s, 2) != J2k.Sot) return false;
            if (s.Length < 12 || Number(s[2..], 2) != 10) throw Error("inconsistent marker size");
            int tile = Number(s[4..], 2);
            uint length = U32(s[6..]);
            if (tile == _tile) return s[10] == s[11];
            if (length < 14 || length > (uint)s.Length) return false;
            s = s[(int)length..];
        }
    }

    /// <summary>opj_j2k_read_tile_header(): reads tile parts until a tile is complete. False when none is left.</summary>
    private bool ReadTile()
    {
        int marker = J2k.Sot;
        if (_state == State.End) marker = J2k.Eoc;
        else if (_state != State.TilePartStart) throw Error("no tile part at this place");
        while (!_canDecode && marker != J2k.Eoc)
        {
            while (marker != J2k.Sod)
            {
                if (Left == 0)
                {
                    _state = State.NoEnd;
                    break;
                }
                int size = ReadMarker();
                if (size < 2) throw Error("inconsistent marker size");
                if (marker == 0x8080 && Left == 0)
                {
                    _state = State.NoEnd;
                    break;
                }
                if (_state == State.TilePart) _tilePartLength = unchecked(_tilePartLength - (uint)(size + 2));
                if (StatesOf(marker) is not { } states || (_state & states) == 0) throw Error("marker is not compliant with its position");
                Handle(marker, Take(size - 2));
                if (_skip)
                {
                    if (_tilePartLength > (uint)Left) throw Error("stream too short");
                    _position += (int)_tilePartLength;
                    marker = J2k.Sod;
                }
                else marker = ReadMarker();
            }
            if (Left == 0 && _state == State.NoEnd) break;
            if (!_skip)
            {
                ReadTileData();
                if (_canDecode && !_partsChecked)
                {
                    _partsChecked = true;
                    if (NeedsPartsCorrection())
                    {
                        _canDecode = false;
                        _partsCorrection = true;
                        foreach (TileState? t in _tiles) if (t is { Parts: not 0 }) t.Parts++;
                    }
                }
            }
            else
            {
                (_skip, _canDecode) = (false, false);
                _state = State.TilePartStart;
            }
            if (_canDecode) continue;
            if (Left < 2)
            {
                // Without an EOC marker, a tile whose number of parts is unknown is taken for complete.
                int open = _tile + 1 == _tiles.Length ? Array.FindIndex(_tiles, static t => t is { Part: 0, Parts: 0 }) : -1;
                if (open < 0) throw Error("stream too short");
                _tile = open;
                marker = J2k.Eoc;
                _state = State.End;
                break;
            }
            marker = ReadMarker();
        }
        if (marker == J2k.Eoc && _state != State.End)
        {
            _tile = 0;
            _state = State.End;
        }
        if (!_canDecode)
        {
            while (_tile < _tiles.Length && _tiles[_tile]?.Data is null) _tile++;
            if (_tile == _tiles.Length) return false;
        }
        TileState current = _tiles[_tile]!;
        if (current.Headers is not null)
        {
            if (current.MergedHeaders is not null) throw Error("packet headers of a tile merged twice");
            current.MergedHeaders = MergePackedHeaders(current.Headers, false);
        }
        return true;
    }

    private void DecodeTile()
    {
        TileState t = _tiles[_tile]!;
        if (t.Data is null) throw Error("tile without data");
        ReadOnlyMemory<byte> data;
        byte[]? joined = null;
        if (t.Data.Count == 1) data = t.Data[0];
        else
        {
            long length = 0;
            foreach (ReadOnlyMemory<byte> part in t.Data) length += part.Length;
            joined = ArrayPool<byte>.Shared.Rent(checked((int)length));
            int at = 0;
            foreach (ReadOnlyMemory<byte> part in t.Data)
            {
                part.CopyTo(joined.AsMemory(at));
                at += part.Length;
            }
            data = joined.AsMemory(0, at);
        }
        try
        {
            TileDecoder.Decode(new TileParams
            {
                Grid = _grid, Image = Image, Tile = _tile, CodingStyle = t.CodingStyle, Layers = t.Layers,
                LayersToDecode = t.LayersToDecode, ComponentTransform = t.ComponentTransform, Reduce = reduce, Progression = t.Progression,
                Pocs = t.Pocs, Components = t.Components,
                Headers = _packedHeaders ?? (t.MergedHeaders is null ? null : new PackedHeaders(t.MergedHeaders)),
                X0 = Output.X0, Y0 = Output.Y0, X1 = Output.X1, Y1 = Output.Y1,
            }, data, Receive);
        }
        finally
        {
            if (joined is not null) ArrayPool<byte>.Shared.Return(joined);
        }
        SkippedTransform |= t.ComponentTransform != 0 && Output.Components.Length < 3;
        t.Data = null;
        _canDecode = false;
        if (Left == 0 && _state == State.NoEnd) return;
        if (_state == State.End) return;
        int marker = ReadMarker();
        if (marker == J2k.Eoc)
        {
            _tile = 0;
            _state = State.End;
        }
        else if (marker != J2k.Sot)
        {
            if (Left != 0) throw Error("expected a SOT marker");
            _state = State.NoEnd;
        }
    }

    /// <summary>opj_j2k_update_image_data(): places the samples of a tile in the image.</summary>
    private bool Receive(int component, int[] samples, J2kRect r, int resolution)
    {
        J2kComponent dest = Output.Components[component];
        dest.ResolutionDecoded = resolution;
        long x0 = J2k.CeilDivPow2(dest.X0, reduce), y0 = J2k.CeilDivPow2(dest.Y0, reduce), x1 = x0 + dest.W, y1 = y0 + dest.H;
        if (dest.Data is null)
        {
            if (r.X0 == x0 && r.Y0 == y0 && r.X1 == x1 && r.Y1 == y1 && dest.W > 0 && dest.H > 0)
            {
                (dest.Data, dest.Pooled) = (samples, true);
                return true;
            }
            if (dest.H == 0) throw Error("empty component");
            dest.Data = ArrayPool<int>.Shared.Rent(checked((int)(dest.W * dest.H)));
            dest.Pooled = true;
            dest.Data.AsSpan(0, (int)(dest.W * dest.H)).Clear();
        }
        int left = (int)Math.Max(x0, r.X0), top = (int)Math.Max(y0, r.Y0), right = (int)Math.Min(x1, r.X1), bottom = (int)Math.Min(y1, r.Y1);
        if (right < left || bottom < top) throw Error("tile outside of the decoded area");
        for (int y = top; y < bottom; y++)
            samples.AsSpan((y - r.Y0) * r.Width + left - r.X0, right - left).CopyTo(dest.Data.AsSpan((int)((y - y0) * dest.W + left - x0)));
        return false;
    }

    /// <summary>opj_j2k_decode().</summary>
    public void Decode()
    {
        for (int count = 0; ReadTile();)
        {
            DecodeTile();
            if (Left == 0 && _state == State.NoEnd || ++count == _tiles.Length) break;
        }
        CheckComponents();
    }

    /// <summary>opj_j2k_get_tile(): decodes a single tile, which becomes the image.</summary>
    public void DecodeSingleTile(int index)
    {
        if ((uint)index >= (uint)_tiles.Length) throw Error("tile index is too high");
        ref J2kTileGrid g = ref _grid;
        uint x = (uint)index % g.Tw, y = (uint)index / g.Tw;
        J2kImage o = Output;
        unchecked
        {
            o.X0 = Math.Max(x * g.Tdx + g.Tx0, Image.X0);
            o.X1 = Math.Min((x + 1) * g.Tdx + g.Tx0, Image.X1);
            o.Y0 = Math.Max(y * g.Tdy + g.Ty0, Image.Y0);
            o.Y1 = Math.Min((y + 1) * g.Tdy + g.Ty0, Image.Y1);
        }
        UpdateOutputSize();
        _wantedTile = index;
        while (ReadTile())
        {
            int tile = _tile;
            DecodeTile();
            if (tile == index) break;
        }
        CheckComponents();
    }

    private void CheckComponents()
    {
        foreach (J2kComponent c in Output.Components)
            if (c.Data is null) throw Error("failed to decode all used components");
    }
}
