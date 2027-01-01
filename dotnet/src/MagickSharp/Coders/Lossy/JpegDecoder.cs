using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Text;

namespace MagickSharp.Coders.Lossy;

/// <summary>Colour spaces of the libjpeg API, with its numbering.</summary>
internal enum JpegColorSpace { Unknown, Grayscale, Rgb, YCbCr, Cmyk, Ycck }

internal sealed class JpegComponent
{
    internal int Index, Id, H, V, QuantIndex, DcIndex, AcIndex;
    /// <summary>Blocks that carry image data.</summary>
    internal int BlocksWide, BlocksHigh;
    /// <summary>Samples that carry image data.</summary>
    internal int SamplesWide, SamplesHigh;
    /// <summary>Blocks per stored row, padded to whole MCUs and to an even count.</summary>
    internal int BlockStride;
    internal ushort[]? Quant;
    internal Vector256<short>[]? Dequant;
    internal Vector256<float>[]? FloatDequant;
    internal short[] Coefficients = [];
    internal byte[] Samples = [];
    /// <summary>Samples per block side after the inverse DCT, and that transform unless it is the usual 8.</summary>
    internal int Size = 8;
    internal JpegScaledIdct? Scaled;
    /// <summary>Rows of blocks that are stored: whole iMCUs.</summary>
    internal int BlockRows => (BlocksHigh + V - 1) / V * V;
    internal int Stride => BlockStride * Size + (Size == 8 ? 0 : 32);
    internal int LastDc, DcContext;
}

/// <summary>
/// Baseline, extended and progressive JPEG decoder, producing the same samples as libjpeg-turbo 2.1 (which knows neither
/// 12-bit nor lossless files), with its three IDCTs, triangle upsampling and block smoothing of incomplete progressive files. Damaged data
/// is concealed the way libjpeg does it; only unusable headers throw.
/// </summary>
internal sealed partial class JpegDecoder : IDisposable
{
    private const int MaxScans = 1024;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly JpegHuffmanTable?[] _dcTables = new JpegHuffmanTable?[4], _acTables = new JpegHuffmanTable?[4];
    private readonly ushort[]?[] _quant = new ushort[]?[4];
    private readonly List<JpegComponent> _scan = [];
    private JpegComponent[] _components = [];
    private int _position, _marker, _restartInterval, _nextRestart, _scanNumber;
    private int _ss, _se, _ah, _al;
    private bool _sawSoi, _sawSof, _eoi, _progressive;
    private int _maxH, _maxV, _imcuRows;
    // Successive-approximation state per component: [component, coefficient], and the state before the last scan.
    private int[,]? _coefficientBits, _previousBits;
    private int _lastGoodRow;

    /// <summary>Size of the coded image; <see cref="Width"/> and <see cref="Height"/> are those of the output.</summary>
    internal int ImageWidth { get; private set; }
    internal int ImageHeight { get; private set; }
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    /// <summary>Triangle filters rather than pixel replication for subsampled components.</summary>
    internal bool FancyUpsampling { get; set; } = true;
    internal bool BlockSmoothing { get; set; } = true;
    /// <summary>The inverse DCT of components that are not scaled; the scaled ones have only an accurate integer version.</summary>
    internal JpegDctMethod DctMethod { get; set; }
    private int _minSize = 8;
    internal int Precision { get; private set; }
    internal bool Progressive => _progressive;
    internal bool Arithmetic => _arithmetic;
    internal bool SawJfif { get; private set; }
    internal int DensityUnit { get; private set; }
    internal int DensityX { get; private set; } = 1;
    internal int DensityY { get; private set; } = 1;
    internal int AdobeTransform { get; private set; } = -1;
    internal IReadOnlyList<JpegComponent> Components => _components;
    /// <summary>Colour space of the file; may be overridden before decoding (TIFF).</summary>
    internal JpegColorSpace ColorSpace { get; set; }
    /// <summary>Colour space produced: YCbCr becomes RGB and YCCK becomes CMYK unless overridden.</summary>
    internal JpegColorSpace OutputSpace { get; set; }
    internal ReadOnlySpan<ushort> QuantTable(int i) => _quant[i];
    /// <summary>APPn and COM segments: marker, payload offset, payload length.</summary>
    internal List<(int Marker, int Offset, int Length)> Segments { get; } = [];
    /// <summary>How many of the <see cref="Segments"/> precede the first scan.</summary>
    internal int HeaderSegments { get; private set; }
    /// <summary>Recoverable defects in libjpeg's words, without immediate repetitions.</summary>
    internal List<string> Warnings { get; } = [];
    /// <summary>
    /// Markers (by the low bits: APPn, or 16 for COM) whose segments must be complete, because the program rather than libjpeg
    /// reads them. At an incomplete one the decoder stops with <see cref="Suspended"/>.
    /// </summary>
    internal int StrictSegments { get; set; }
    internal bool Suspended { get; private set; }
    /// <summary>Whether a wrong or missing restart marker and the end of the data are errors, as they are for old-style JPEG in TIFF.</summary>
    internal bool StrictRestarts { get; init; }
    /// <summary>Whether a defect behind the last scan is an error, as where libtiff calls jpeg_finish_decompress().</summary>
    internal bool StrictEnd { get; init; }
    private int _warningCount, _discarded;

    internal JpegDecoder(ReadOnlyMemory<byte> data) => _data = data;

    /// <summary>Bytes consumed.</summary>
    internal int Position => _position;

    private void WarnEnd()
    {
        if (StrictRestarts) throw new MagickException("Premature end of JPEG data. `LibJpeg'");
        Warn("Premature end of JPEG file");
    }

    private void Warn(string message)
    {
        if (_warningCount++ < 1000 && (Warnings.Count == 0 || Warnings[^1] != message)) Warnings.Add(message);
    }

    /// <summary>Takes over the tables of an abbreviated table-specification stream (TIFF JPEGTables).</summary>
    internal void LoadTables(ReadOnlyMemory<byte> tables)
    {
        using JpegDecoder d = new(tables);
        if (d.ReadMarkers()) throw new MagickException("unexpected image data in JPEG tables");
        CopyTables(d);
    }

    internal void CopyTables(JpegDecoder other)
    {
        for (int i = 0; i < 4; i++)
        {
            _dcTables[i] = other._dcTables[i];
            _acTables[i] = other._acTables[i];
            _quant[i] = other._quant[i];
        }
    }

    // ---- Markers -------------------------------------------------------------------------------------------------

    /// <summary>Reads everything up to the first scan.</summary>
    internal void ReadHeader()
    {
        if (!ReadMarkers()) throw new MagickException(_sawSof ? "Invalid JPEG file structure: missing SOS marker" : "JPEG datastream contains no image");
        HeaderSegments = Segments.Count;
        if (Precision != 8) throw new MagickException($"Unsupported JPEG data precision {Precision}");
        if (Width > 65500 || Height > 65500) throw new MagickException("Maximum supported image dimension is 65500 pixels");
        if (_components.Length > 10) throw new MagickException($"Too many color components: {_components.Length}, max 10");
        _maxH = _maxV = 1;
        foreach (JpegComponent c in _components)
        {
            if (c.H is < 1 or > 4 || c.V is < 1 or > 4) throw new MagickException("Bogus sampling factors");
            _maxH = Math.Max(_maxH, c.H);
            _maxV = Math.Max(_maxV, c.V);
        }
        foreach (JpegComponent c in _components)
        {
            c.BlocksWide = DivideUp(Width * c.H, _maxH * 8);
            c.BlocksHigh = DivideUp(Height * c.V, _maxV * 8);
            c.SamplesWide = DivideUp(Width * c.H, _maxH);
            c.SamplesHigh = DivideUp(Height * c.V, _maxV);
            c.BlockStride = (DivideUp(c.BlocksWide, c.H) * c.H + 1) & ~1;
        }
        _imcuRows = DivideUp(Height, _maxV * 8);
        (ImageWidth, ImageHeight) = (Width, Height);
        GuessColorSpace();
    }

    /// <summary>
    /// Scales the output by <paramref name="eighths"/>/8 during the inverse DCT (jpeg_calc_output_dimensions()). Subsampled
    /// components are transformed at a larger size where that saves upsampling.
    /// </summary>
    internal void SetScale(int eighths)
    {
        _minSize = eighths;
        (Width, Height) = (DivideUp(ImageWidth * eighths, 8), DivideUp(ImageHeight * eighths, 8));
        foreach (JpegComponent c in _components)
        {
            int size = eighths;
            while (size < 8 && _maxH * eighths % (c.H * size * 2) == 0 && _maxV * eighths % (c.V * size * 2) == 0) size *= 2;
            c.Size = size;
            c.SamplesWide = DivideUp(ImageWidth * c.H * size, _maxH * 8);
            c.SamplesHigh = DivideUp(ImageHeight * c.V * size, _maxV * 8);
        }
    }

    private static int DivideUp(int a, int b) => (a + b - 1) / b;

    private void GuessColorSpace()
    {
        switch (_components.Length)
        {
            case 1: ColorSpace = OutputSpace = JpegColorSpace.Grayscale; break;
            case 3:
            {
                int a = _components[0].Id, b = _components[1].Id, c = _components[2].Id;
                bool rgb = !SawJfif && (AdobeTransform >= 0 ? AdobeTransform == 0 : (a, b, c) == (82, 71, 66));
                ColorSpace = rgb ? JpegColorSpace.Rgb : JpegColorSpace.YCbCr;
                if (!SawJfif && AdobeTransform > 1) Warn($"Unknown Adobe color transform code {AdobeTransform}");
                OutputSpace = JpegColorSpace.Rgb;
                break;
            }
            case 4:
                if (AdobeTransform is not (-1 or 0 or 2)) Warn($"Unknown Adobe color transform code {AdobeTransform}");
                ColorSpace = AdobeTransform > 0 ? JpegColorSpace.Ycck : JpegColorSpace.Cmyk;
                OutputSpace = JpegColorSpace.Cmyk;
                break;
            default: ColorSpace = OutputSpace = JpegColorSpace.Unknown; break;
        }
    }

    private int NextByte()
    {
        ReadOnlySpan<byte> d = _data.Span;
        if ((uint)_position < (uint)d.Length) return d[_position++];
        // At the end of the file libjpeg's callers insert EOI markers.
        bool first = (_position++ - d.Length & 1) == 0;
        if (first) WarnEnd();
        return first ? 0xFF : 0xD9;
    }

    private int NextWord() => NextByte() << 8 | NextByte();

    /// <summary>Scans to the next marker and stores its code.</summary>
    private void NextMarker()
    {
        ReadOnlySpan<byte> d = _data.Span;
        while (true)
        {
            if (_position < d.Length)
            {
                int skip = d[_position..].IndexOf((byte)0xFF);
                if (skip < 0) skip = d.Length - _position;
                _discarded += skip;
                _position += skip;
            }
            int c;
            while ((c = NextByte()) != 0xFF) _discarded++;
            while ((c = NextByte()) == 0xFF) { }
            if (c == 0) { _discarded += 2; continue; }
            if (_discarded != 0) Warn($"Corrupt JPEG data: {_discarded} extraneous bytes before marker 0x{c:x2}");
            _discarded = 0;
            _marker = c;
            return;
        }
    }

    /// <summary>Returns true at a start of scan, false at the end of the image.</summary>
    private bool ReadMarkers()
    {
        while (true)
        {
            if (_marker == 0)
            {
                if (!_sawSoi)
                {
                    int first = NextByte();
                    _marker = NextByte();
                    if (first != 0xFF || _marker != 0xD8) throw new MagickException($"Not a JPEG file: starts with 0x{first:x2} 0x{_marker:x2}");
                }
                else NextMarker();
            }
            int m = _marker;
            switch (m)
            {
                case 0xD8:
                    if (_sawSoi) throw new MagickException("Invalid JPEG file structure: two SOI markers");
                    _sawSoi = true;
                    break;
                case 0xC0 or 0xC1 or 0xC2 or 0xC9 or 0xCA:
                    ReadFrame(m is 0xC2 or 0xCA, m >= 0xC9);
                    break;
                case 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC8 or 0xCB or 0xCD or 0xCE or 0xCF:
                    throw new MagickException($"Unsupported JPEG process: SOF type 0x{m:x2}");
                case 0xDA: ReadScanHeader(); _marker = 0; return true;
                case 0xD9: _marker = 0; _eoi = true; return false;
                case 0xC4: ReadHuffmanTables(); break;
                case 0xDB: ReadQuantTables(); break;
                case 0xDD:
                    if (NextWord() != 4) throw new MagickException("Bogus marker length");
                    _restartInterval = NextWord();
                    break;
                case >= 0xE0 and <= 0xEF or 0xFE: ReadSegment(m); break;
                case >= 0xD0 and <= 0xD7 or 0x01: break;
                case 0xCC: ReadConditioning(); break;
                case 0xDC: Skip(NextWord() - 2); break;
                default: throw new MagickException($"Unsupported marker type 0x{m:x2}");
            }
            _marker = 0;
        }
    }

    private void Skip(int count)
    {
        if (count <= 0) return;
        if (count > _data.Length - _position) WarnEnd();
        // Beyond the end the inserted markers are skipped, so that it matters whether the count is odd.
        _position += count;
    }

    private void ReadSegment(int marker)
    {
        int length = NextWord() - 2, start = _position;
        if (length <= 0) return;
        Skip(length);
        if (start + (long)length > _data.Length)
        {
            if ((StrictSegments >> (marker == 0xFE ? 16 : marker & 15) & 1) == 0) return;
            ReadOnlySpan<byte> rest = _data.Span[Math.Min(start, _data.Length)..];
            if (marker is 0xE2 or 0xED && length <= 14 || marker == 0xED && length > 20 && !IsPhotoshop(rest)) { _position = _data.Length; return; }
            Suspended = true;
            throw new MagickException("insufficient image data in file");
        }
        ReadOnlySpan<byte> d = _data.Span.Slice(start, length);
        if (marker == 0xE0)
        {
            if (length < 14 || !d.StartsWith("JFIF\0"u8)) return;
            SawJfif = true;
            if (d[5] != 1) Warn($"Warning: unknown JFIF revision number {d[5]}.{d[6]:d2}");
            DensityUnit = d[7];
            DensityX = BinaryPrimitives.ReadUInt16BigEndian(d[8..]);
            DensityY = BinaryPrimitives.ReadUInt16BigEndian(d[10..]);
        }
        else if (marker == 0xEE)
        {
            if (length >= 12 && d.StartsWith("Adobe"u8)) AdobeTransform = d[11];
        }
        else Segments.Add((marker, start, length));
    }

    internal static bool IsPhotoshop(ReadOnlySpan<byte> d) => d.Length >= 10 && Ascii.EqualsIgnoreCase(d[..10], "Photoshop "u8);

    private void ReadFrame(bool progressive, bool arithmetic)
    {
        int length = NextWord(), precision = NextByte(), height = NextWord(), width = NextWord(), n = NextByte();
        if (_sawSof) throw new MagickException("Invalid JPEG file structure: two SOF markers");
        (_progressive, _arithmetic, Precision, Height, Width) = (progressive, arithmetic, precision, height, width);
        if (Width == 0 || Height == 0 || n == 0) throw new MagickException("Empty JPEG image (DNL not supported)");
        if (length != 8 + 3 * n) throw new MagickException("Bogus marker length");
        _components = new JpegComponent[n];
        for (int i = 0; i < n; i++)
        {
            JpegComponent c = _components[i] = new() { Index = i, Id = NextByte() };
            int hv = NextByte();
            (c.H, c.V, c.QuantIndex) = (hv >> 4, hv & 15, NextByte());
        }
        _sawSof = true;
    }

    private void ReadScanHeader()
    {
        if (!_sawSof) throw new MagickException("Invalid JPEG file structure: SOS before SOF");
        int length = NextWord(), n = NextByte();
        if (n is < 1 or > 4 || length != 6 + 2 * n) throw new MagickException("Bogus marker length");
        _scan.Clear();
        for (int i = 0; i < n; i++)
        {
            int id = NextByte(), tables = NextByte();
            JpegComponent? c = null;
            foreach (JpegComponent k in _components.AsSpan(0, Math.Min(4, _components.Length)))
                if (k.Id == id && !_scan.Contains(k)) { c = k; break; }
            if (c is null) throw new MagickException($"Invalid component ID {id} in SOS");
            (c.DcIndex, c.AcIndex) = (tables >> 4, tables & 15);
            _scan.Add(c);
        }
        _ss = NextByte();
        _se = NextByte();
        int a = NextByte();
        (_ah, _al) = (a >> 4, a & 15);
        _nextRestart = 0;
        _scanNumber++;
    }

    private void ReadHuffmanTables()
    {
        int length = NextWord() - 2;
        Span<byte> bits = stackalloc byte[16], values = stackalloc byte[256];
        while (length > 16)
        {
            int index = NextByte(), count = 0;
            foreach (ref byte b in bits) count += b = (byte)NextByte();
            length -= 17;
            if (count > 256 || count > length) throw new MagickException("Bogus Huffman table definition");
            values.Clear();
            for (int i = 0; i < count; i++) values[i] = (byte)NextByte();
            length -= count;
            JpegHuffmanTable?[] target = (index & 0x10) != 0 ? _acTables : _dcTables;
            index &= ~0x10;
            if (index > 3) throw new MagickException($"Bogus DHT index {index}");
            target[index] = new(bits, values);
        }
        if (length != 0) throw new MagickException("Bogus marker length");
    }

    private void ReadQuantTables()
    {
        int length = NextWord() - 2;
        while (length > 0)
        {
            int n = NextByte(), wide = n >> 4;
            n &= 15;
            if (n > 3) throw new MagickException($"Bogus DQT index {n}");
            ushort[] q = new ushort[64];
            for (int i = 0; i < 64; i++) q[Natural[i]] = (ushort)(wide != 0 ? NextWord() : NextByte());
            _quant[n] = q;
            length -= wide != 0 ? 129 : 65;
        }
        if (length != 0) throw new MagickException("Bogus marker length");
    }

    /// <summary>Zigzag to natural order; padded so that corrupt runs land on the last coefficient.</summary>
    internal static ReadOnlySpan<byte> Natural =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
        63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
        63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
    ];

    // ---- Decoding control ----------------------------------------------------------------------------------------

    internal bool IsMultiScan => MultipleScans;
    /// <summary>The error that ended <see cref="DecodeOrFail"/> and left an incomplete image.</summary>
    internal string? Failure { get; private set; }

    /// <summary>As <see cref="Decode"/>, but where the decoder is suspended the image so far remains, with a <see cref="Failure"/>.</summary>
    internal void DecodeOrFail(Action<JpegDecoder, int, int> emit)
    {
        try { Decode(emit); }
        catch (MagickException e) when (Suspended) { Failure = e.Message; }
    }

    private bool MultipleScans => _progressive || _scan.Count < _components.Length;

    /// <summary>
    /// Decodes the image and calls <paramref name="emit"/> with ranges of finished output rows, which it can fetch with
    /// <see cref="RowReader"/>. Ranges arrive in order when one thread is used, else concurrently.
    /// </summary>
    internal void Decode(Action<JpegDecoder, int, int> emit)
    {
        CodecSimd.CheckPixelCount(ImageWidth, ImageHeight, _data.Length, 4);
        if (_components.Length > 4) throw new MagickException("image type not supported");
        foreach (JpegComponent c in _components)
            if (_maxH * _minSize % (c.H * c.Size) != 0 || _maxV * _minSize % (c.V * c.Size) != 0) throw new MagickException("Fractional sampling not implemented yet");
        // libjpeg-turbo does so for Motion JPEG, hence not for progressive files.
        if (!_progressive) JpegHuffmanTable.SetStandard(_dcTables, _acTables);
        bool multiple = MultipleScans;
        int threads = RowParallel.ThreadCount(ImageHeight, ImageWidth * 8L);
        bool whole = multiple || threads > 1;
        foreach (JpegComponent c in _components)
        {
            long rows = whole ? DivideUp(c.BlocksHigh, c.V) * c.V : c.V;
            long samples = (long)DivideUp(c.BlocksHigh, c.V) * c.V * c.Stride * c.Size;
            if (samples > Array.MaxLength - 64) throw new MagickException("width or height exceeds limit");
            c.Coefficients = ArrayPool<short>.Shared.Rent((int)(rows * c.BlockStride * 64));
            c.Samples = ArrayPool<byte>.Shared.Rent((int)samples + 64);
        }
        if (multiple)
        {
            foreach (JpegComponent c in _components)
                c.Coefficients.AsSpan(0, DivideUp(c.BlocksHigh, c.V) * c.V * c.BlockStride * 64).Clear();
            if (_progressive)
            {
                _coefficientBits = new int[_components.Length, 64];
                _previousBits = new int[_components.Length, 64];
                for (int c = 0; c < _components.Length; c++) for (int k = 0; k < 64; k++) _coefficientBits[c, k] = -1;
            }
            do
            {
                if (_scanNumber >= MaxScans) throw new MagickException("too many scans");
                DecodeScan();
            }
            while (ReadMarkers());
            // Components that no scan mentioned decode to mid-gray.
            foreach (JpegComponent c in _components) c.Dequant ??= new Vector256<short>[8];
        }
        else StartScan();
        foreach (JpegComponent c in _components) if (c.Size != 8) c.Scaled = new(c.Size, c.Quant);

        bool smooth = multiple && BlockSmoothing && SmoothingUseful();
        if (threads == 1)
        {
            int done = 0;
            for (int r = 0; r < _imcuRows; r++)
            {
                if (!multiple) DecodeImcuRow(r, 0);
                InverseTransform(r, multiple ? r : 0, smooth);
                int ready = r == _imcuRows - 1 ? Height : (r + 1) * _maxV * _minSize - (_maxV > 1 && _minSize > 1 ? _maxV : 0);
                if (ready <= done) continue;
                emit(this, done, ready);
                done = ready;
            }
        }
        else
        {
            if (!multiple) for (int r = 0; r < _imcuRows; r++) DecodeImcuRow(r, r);
            RowParallel.ForRange(_imcuRows, ImageWidth * _maxV * 8L * 8, (from, to) =>
            {
                for (int r = from; r < to; r++) InverseTransform(r, r, smooth);
            });
            RowParallel.ForRange(Height, Width * 8L, (from, to) => emit(this, from, to));
        }
        if (!multiple && !StrictRestarts) FinishFile();
    }

    /// <summary>Reads what follows the only scan, for profiles stored there. Defects no longer matter.</summary>
    private void FinishFile()
    {
        try { while (!_eoi && ReadMarkers()) Warn("Didn't expect more than one scan"); }
        catch (MagickException e) when (!Suspended && !StrictEnd) { Warn(e.Message); }
    }

    private void InverseTransform(int row, int storedRow, bool smooth)
    {
        foreach (JpegComponent c in _components)
        {
            int first = row * c.V, last = Math.Min(first + c.V, c.BlocksHigh), size = c.BlockStride * 64, stored = c.Stride * c.Size;
            for (int b = first; b < last; b++)
            {
                Span<byte> target = c.Samples.AsSpan(b * stored, stored);
                if (smooth) { SmoothRow(c, b, target); continue; }
                ReadOnlySpan<short> coefficients = c.Coefficients.AsSpan((storedRow * c.V + b - first) * size, size);
                if (c.Scaled is { } scaled) scaled.InverseRow(coefficients, c.BlocksWide, target, c.Stride);
                else InverseRow(c, coefficients, c.BlockStride / 2, target);
            }
        }
    }

    /// <summary>The unscaled transform of pairs of blocks with the selected method.</summary>
    private void InverseRow(JpegComponent c, ReadOnlySpan<short> coefficients, int pairs, Span<byte> target)
    {
        if (c.FloatDequant is { } table) JpegAanIdct.InverseRow(coefficients, pairs * 2, table, target, c.Stride);
        else if (DctMethod == JpegDctMethod.Fast) JpegAanIdct.InverseRow(coefficients, pairs, c.Dequant, target, c.Stride);
        else JpegIdct.InverseRow(coefficients, pairs, c.Dequant, target, c.Stride);
    }

    public void Dispose()
    {
        foreach (JpegComponent c in _components)
        {
            if (c.Coefficients.Length > 0) ArrayPool<short>.Shared.Return(c.Coefficients);
            if (c.Samples.Length > 0) ArrayPool<byte>.Shared.Return(c.Samples);
            c.Coefficients = [];
            c.Samples = [];
        }
    }

    // ---- Output --------------------------------------------------------------------------------------------------

    /// <summary>Samples per output pixel.</summary>
    internal int OutputComponents => _components.Length;

    /// <summary>Upsamples and colour-converts rows; holds the scratch memory for one thread.</summary>
    internal ref struct RowReader(JpegDecoder decoder)
    {
        private readonly JpegDecoder _d = decoder;
        private readonly int _size = decoder.Width + 80;
        private byte[]? _scratch = ArrayPool<byte>.Shared.Rent((decoder.Width + 80) * 7);
        private ushort[]? _sums = ArrayPool<ushort>.Shared.Rent(decoder.Width + 80);

        /// <summary>Writes one row of interleaved 8-bit samples.</summary>
        internal readonly void Read(int y, Span<byte> destination)
        {
            JpegComponent[] c = _d._components;
            int w = _d.Width;
            ReadOnlySpan<byte> a = Component(c[0], y);
            if (c.Length == 1) { a[..w].CopyTo(destination); return; }
            if (c.Length == 2) { ReadPair(a, Component(c[1], y), destination, w); return; }
            ReadOnlySpan<byte> b = Component(c[1], y), r = Component(c[2], y);
            bool convert = _d.ColorSpace is JpegColorSpace.YCbCr && _d.OutputSpace is JpegColorSpace.Rgb
                || _d.ColorSpace is JpegColorSpace.Ycck && _d.OutputSpace is JpegColorSpace.Cmyk;
            if (c.Length == 3)
            {
                if (convert) JpegUpsampler.YccToRgb(a, b, r, destination, w);
                else CodecSimd.Interleave3(a, b, r, destination, w);
                return;
            }
            ReadOnlySpan<byte> k = Component(c[3], y);
            if (convert)
            {
                Span<byte> rgb = _scratch.AsSpan(_size * 4, w * 3);
                JpegUpsampler.YccToRgb(a, b, r, rgb, w);
                for (int x = 0; x < w; x++)
                {
                    Span<byte> q = destination.Slice(x * 4, 4);
                    ReadOnlySpan<byte> p = rgb.Slice(x * 3, 3);
                    q[0] = (byte)~p[0];
                    q[1] = (byte)~p[1];
                    q[2] = (byte)~p[2];
                    q[3] = k[x];
                }
                return;
            }
            a = a[..w]; b = b[..w]; r = r[..w]; k = k[..w];
            for (int x = 0; x < w; x++)
            {
                Span<byte> q = destination.Slice(x * 4, 4);
                (q[0], q[1], q[2], q[3]) = (a[x], b[x], r[x], k[x]);
            }
        }

        private static void ReadPair(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int w)
        {
            for (int x = 0; x < w; x++) (d[2 * x], d[2 * x + 1]) = (a[x], b[x]);
        }

        private readonly ReadOnlySpan<byte> Component(JpegComponent c, int y)
        {
            int h = _d._maxH * _d._minSize / (c.H * c.Size), v = _d._maxV * _d._minSize / (c.V * c.Size);
            if (h == 1 && v == 1) return Row(c, y);
            Span<byte> output = _scratch.AsSpan(c.Index * _size, _size);
            bool any = _d.FancyUpsampling && _d._minSize > 1, fancy = any && c.SamplesWide > 2;
            if (h == 2 && v == 1 && fancy) JpegUpsampler.H2V1(Row(c, y), c.SamplesWide, output, _sums);
            else if (v == 2 && (h == 1 && any || h == 2 && fancy))
            {
                int near = y >> 1, far = Math.Clamp((y & 1) == 0 ? near - 1 : near + 1, 0, c.SamplesHigh - 1);
                if (h == 1) JpegUpsampler.H1V2(Row(c, near), Row(c, far), c.SamplesWide, output, 1 + (y & 1));
                else JpegUpsampler.H2V2(Row(c, near), Row(c, far), c.SamplesWide, output, _sums);
            }
            else JpegUpsampler.Box(Row(c, y / v), h, output, _d.Width);
            return output;
        }

        private static ReadOnlySpan<byte> Row(JpegComponent c, int y) => c.Samples.AsSpan(y * c.Stride, c.Stride + 16);

        internal void Dispose()
        {
            if (_scratch is not null) ArrayPool<byte>.Shared.Return(_scratch);
            if (_sums is not null) ArrayPool<ushort>.Shared.Return(_sums);
            _scratch = null;
            _sums = null;
        }
    }
}
