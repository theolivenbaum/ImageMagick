using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using MagickSharp.Coders.Formats;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Decompresses strips and tiles. Damage that libtiff reports as an error makes the original refuse the image, so it
/// throws; what only causes a warning makes <see cref="Decode"/> return false, with the good part in place.
/// </summary>
internal sealed class TiffCodec : IDisposable
{
    private readonly TiffLayout _layout;
    private readonly ReadOnlyMemory<byte> _file;
    private readonly JpegDecoder? _tables;
    private readonly TiffOldJpeg? _old;
    /// <summary>JPEG only: let the JPEG decoder upsample and convert YCbCr to RGB.</summary>
    internal bool JpegToRgb { get; init; }

    internal TiffCodec(TiffLayout layout, ReadOnlyMemory<byte> file)
    {
        _layout = layout;
        _file = file;
        switch (layout.Compression)
        {
            case TiffCompression.None or TiffCompression.PackBits or TiffCompression.Lzw or TiffCompression.AdobeDeflate or TiffCompression.Deflate
                or TiffCompression.Zstd or TiffCompression.Lzma: break;
            case TiffCompression.WebP:
                // libtiff asks for 8 bits or for unsigned samples, and not for both.
                if (layout.Bits != 8 && layout.Format != 1 || layout.Bits > 8 || layout.SamplesPerPlane is not (3 or 4)) throw new MagickException("WebP in TIFF needs 3 or 4 samples of 8 bits");
                break;
            case TiffCompression.Rle or TiffCompression.RleWord or TiffCompression.Group3 or TiffCompression.Group4:
                if (layout.Bits != 1) throw new MagickException("bits per sample must be 1 for bilevel compression");
                break;
            case TiffCompression.Jbig:
                if (layout.Tiled) throw new MagickException($"ISO JBIG tile decoding is not implemented. `{layout.Directory.Name}'");
                if (layout.ChunksPerPlane * layout.Planes != 1) throw new MagickException("Multistrip images not supported in decoder. `JBIG'");
                break;
            case TiffCompression.Jpeg:
                if (layout.Bits != 8) throw new MagickException("JPEG in TIFF needs 8 bits per sample");
                _tables = new(default);
                if (layout.Directory.Memory(TiffTag.JpegTables) is { Length: > 0 } t) _tables.LoadTables(t);
                break;
            case TiffCompression.SgiLog or TiffCompression.SgiLog24:
                if (layout.Photometric is not (TiffPhotometric.LogL or TiffPhotometric.LogLuv)) throw new MagickException("inappropriate photometric interpretation for SGILog compression; must be either LogLUV or LogL");
                if (layout.Photometric == TiffPhotometric.LogL && (layout.Samples != 1 || LogOutput() is null)) throw new MagickException("no support for converting user data format to LogL");
                if (layout.Photometric == TiffPhotometric.LogLuv && (layout.Separate || layout.Samples != 3 || layout.Bits != 8)) throw new MagickException("SGILog compression cannot handle these samples");
                break;
            case TiffCompression.PixarLog:
                if ((layout.Bits, layout.Format) is not ((32, 3) or (16, 1 or 4) or (12, 2 or 4) or (11, 1 or 4) or (8, 1 or 4)))
                    throw new MagickException($"PixarLog compression can't handle bits depth/data format combination (depth: {layout.Bits})");
                break;
            case TiffCompression.Next:
                if (layout.Bits != 2) throw new MagickException($"unsupported BitsPerSample = {layout.Bits}");
                break;
            case TiffCompression.ThunderScan:
                if (layout.Bits != 4 || layout.Tiled) throw new MagickException($"wrong bitspersample value ({layout.Bits}), Thunder decoder only supports 4bits per sample.");
                break;
            case TiffCompression.Lerc: break;
            case TiffCompression.OldJpeg: _old = new(layout, file); break;
            default: throw new MagickException($"compression {layout.Compression} is not supported");
        }
        if (HasPredictor && layout.Predictor != 1)
        {
            if (layout.Predictor == 2 && layout.Bits is not (8 or 16 or 32 or 64) || layout.Predictor == 3 && (layout.Format != 3 || layout.Bits is not (16 or 24 or 32 or 64))
                || layout.Predictor is not (2 or 3)) throw new MagickException($"predictor {layout.Predictor} is not supported for these samples");
        }
    }

    public void Dispose()
    {
        _old?.Dispose();
        // Strips are decoded in parallel, and the original warns in their order.
        foreach ((_, string text, string module) in _warnings.OrderBy(static w => w.Index)) _layout.Directory.Warn(text, module);
        // It stops at the first strip or tile with an error.
        if (_errors.Count == 0) return;
        int first = _errors.Min(static e => e.Index);
        foreach ((int index, string text) in _errors) if (index == first) _layout.Directory.Error(text);
    }

    private readonly List<(int Index, string Text)> _errors = [];

    /// <summary>Keeps an error of a strip or tile, which may be read at the same time as others.</summary>
    private void Fail(int index, string text) { lock (_errors) _errors.Add((index, text)); }

    private readonly List<(int Index, string Text, string Module)> _warnings = [];

    private void Warn(int index, string text, string module) { lock (_warnings) _warnings.Add((index, text, module)); }

    /// <summary>Whether there are samples at all; only old-style JPEG data can lack them without an error.</summary>
    internal bool Complete => _old is null or { Complete: true };

    private bool HasPredictor => _layout.Compression is TiffCompression.Lzw or TiffCompression.AdobeDeflate or TiffCompression.Deflate or TiffCompression.Zstd
        or TiffCompression.Lzma || _layout is { Compression: TiffCompression.PixarLog, Bits: 8 };

    /// <summary>Whether decoded samples of more than one byte are big-endian. Predictors leave them little-endian.</summary>
    internal bool BigEndian => _layout.Directory.BigEndian && !_layout.Logarithmic && _layout.Compression != TiffCompression.PixarLog
        && !(HasPredictor && _layout.Predictor != 1);

    private Lerc.DataType LercType() => (_layout.Bits, _layout.Format) switch
    {
        (8, 2) => Lerc.DataType.Char,
        (8, 1) => Lerc.DataType.Byte,
        (16, 2) => Lerc.DataType.Short,
        (16, 1) => Lerc.DataType.UShort,
        (32, 2) => Lerc.DataType.Int,
        (32, 1) => Lerc.DataType.UInt,
        (32, 3) => Lerc.DataType.Float,
        (64, 3) => Lerc.DataType.Double,
        _ => Lerc.DataType.Undefined,
    };

    private TiffLogLuv.Output? LogOutput() => (_layout.Bits, _layout.Format) switch
    {
        (32, 3) => TiffLogLuv.Output.Float,
        (16, 1 or 2 or 4) => TiffLogLuv.Output.Raw16,
        (8, _) => TiffLogLuv.Output.Bytes,
        _ => null,
    };

    /// <summary>One Zstandard frame. False unless it ends within the target.</summary>
    private static bool Unpack(ReadOnlySpan<byte> source, Span<byte> target, out int written)
    {
        using ZstandardDecoder z = new();
        written = 0;
        try
        {
            OperationStatus status = z.Decompress(source, target, out _, out int n);
            if (status != OperationStatus.InvalidData) written = n;
            return status == OperationStatus.Done;
        }
        // A window that is too large or a dictionary that is not there, as damage makes them.
        catch (Exception e) when (e is IOException or InvalidDataException) { return false; }
    }

    private void DecodeLerc(int index, ReadOnlySpan<byte> source, int rows, Span<byte> target)
    {
        const string Module = "LERCPreDecode";
        Lerc.DataType type = LercType();
        if (type == Lerc.DataType.Undefined) throw new MagickException("Unsupported combination of SampleFormat and td_bitspersample. `GetLercDataType'");
        int size = target.Length, samples = _layout.SamplesPerPlane, width = _layout.ChunkWidth, pixels = checked(width * rows);
        byte[]? unpacked = null, bits = null;
        try
        {
            uint extra = (uint)(_layout.Directory.Integer(TiffTag.LercParameters, 1) ?? 0);
            if (extra != 0)
            {
                int room = CoderSupport.Size(100 + size + (long)size / 3), n;
                unpacked = ArrayPool<byte>.Shared.Rent(room);
                if (extra == 1)
                {
                    using ZLibDecoder z = new();
                    if (z.Decompress(source, unpacked.AsSpan(0, room), out _, out n) != OperationStatus.Done) throw new MagickException($"Decoding error at scanline {FirstRow(index)}. `{Module}'");
                }
                else if (extra == 2)
                {
                    if (!Unpack(source, unpacked.AsSpan(0, room), out n)) throw new MagickException($"Error in ZSTD_decompress(): Data corruption detected. `{Module}'");
                }
                else throw new MagickException($"Unhandled additional compression. `{Module}'");
                source = unpacked.AsSpan(0, n);
            }
            if (!Lerc.TryReadInfo(source, out Lerc.Info info)) throw new MagickException($"lerc_getBlobInfo() failed. `{Module}'");
            int mask = (pixels + 7) >> 3;
            bits = ArrayPool<byte>.Shared.Rent(mask);
            // Alpha that is on or off everywhere is stored as the mask of the pixels that exist.
            bool alpha = !_layout.Separate && _layout.Extra.Length > 0 && _layout.Extra[^1] == 2 && type == Lerc.DataType.Byte && info.Depth == samples - 1;
            int depth = alpha ? samples - 1 : samples;
            if ((long)pixels * depth * _layout.Bits / 8 > size) throw new MagickException("LERC cannot hold subsampled YCbCr");
            int version = (int)(_layout.Directory.Integer(TiffTag.LercParameters) ?? 4);
            if (info.Version != version) Warn(index, $"Unexpected version number: {info.Version}. Expected: {version}", Module);
            Expect("dataType", (int)info.Type, (int)type);
            Expect("nDim", info.Depth, depth);
            Expect("nCols", info.Columns, width, "u");
            Expect("nRows", info.Rows, rows);
            Expect("blobSize", info.BlobSize, source.Length);
            try { Lerc.Decode(source, target[..(int)((long)pixels * depth * _layout.Bits / 8)], type, depth, width, rows, bits.AsSpan(0, mask)); }
            catch (MagickException) { throw new MagickException($"lerc_decode() failed. `{Module}'"); }
            if (alpha)
            {
                for (int i = pixels - 1; i >= 0; i--)
                {
                    target.Slice(i * depth, depth).CopyTo(target[(i * samples)..]);
                    target[i * samples + depth] = (bits[i >> 3] & 0x80 >> (i & 7)) != 0 ? (byte)255 : (byte)0;
                }
            }
            else if (samples == 1 && type >= Lerc.DataType.Float)
            {
                for (int i = 0; i < pixels; i++)
                {
                    if ((bits[i >> 3] & 0x80 >> (i & 7)) != 0) continue;
                    if (type == Lerc.DataType.Float) BinaryPrimitives.WriteSingleLittleEndian(target[(4 * i)..], BitConverter.UInt32BitsToSingle(0x7FC00000));
                    else BinaryPrimitives.WriteDoubleLittleEndian(target[(8 * i)..], BitConverter.UInt64BitsToDouble(0x7FF8000000000000));
                }
            }
        }
        finally
        {
            if (unpacked is not null) ArrayPool<byte>.Shared.Return(unpacked);
            if (bits is not null) ArrayPool<byte>.Shared.Return(bits);
        }

        static void Expect(string what, int found, int expected, string after = "")
        {
            if (found != expected) throw new MagickException($"Unexpected {what}: {found}. Expected: {expected}{after}. `{Module}'");
        }
    }

    /// <summary>The row libtiff names in messages; it counts those of tiles along the image.</summary>
    private long FirstRow(int index) => (_layout.Tiled ? index % _layout.ChunksAcross : index % _layout.ChunksPerPlane) * (long)_layout.ChunkHeight;

    private void DecodeWebP(ReadOnlyMemory<byte> source, int rows, Span<byte> target)
    {
        int width = _layout.ChunkWidth, samples = _layout.SamplesPerPlane;
        if (target.Length % Math.Max(width * (long)samples, 1) != 0) throw new MagickException("Fractional scanlines cannot be read. `WebPDecode'");
        if (_layout.Bits == 8)
        {
            WebPCoder.DecodeBytes(source, width, rows, samples, target);
            return;
        }
        if ((long)width * samples * _layout.Bits % 8 != 0) throw new MagickException("Fractional scanlines cannot be read. `WebPDecode'");
        // With fewer bits than the picture has, the first bytes of it are the data.
        int size = CoderSupport.Size((long)width * rows * samples);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            WebPCoder.DecodeBytes(source, width, rows, samples, bytes.AsSpan(0, size));
            bytes.AsSpan(0, target.Length).CopyTo(target);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private bool DecodePixarLog(ReadOnlySpan<byte> source, Span<byte> target)
    {
        int stride = _layout.SamplesPerPlane, rowsPerStrip = Math.Min(_layout.Tiled ? _layout.Height : _layout.RowsPerStrip, _layout.Height);
        long samples = target.Length / (_layout.Bits == 8 ? 1 : _layout.Bits == 32 ? 4 : 2);
        return samples <= (long)stride * _layout.Width * rowsPerStrip + stride && TiffPixarLog.Decode(source, target, _layout.Width, stride, _layout.Bits, _layout.Directory.BigEndian);
    }

    /// <summary>Like libtiff, copies the rows of the JBIG image as they are, whatever their size is.</summary>
    private void DecodeJbig(int index, ReadOnlySpan<byte> source, Span<byte> target)
    {
        JbigBitmap bitmap;
        try { bitmap = JbigCodec.Decode(source); }
        catch (JbigException e) { throw new MagickException(e.Describe(), e); }
        using (bitmap)
        {
            int rowBytes = (bitmap.Width + 7) / 8;
            long size = (long)rowBytes * bitmap.Height;
            if (size > target.Length) throw new MagickException($"Decoded {size} bytes, whereas {target.Length} were requested. `JBIG'");
            if (size < target.Length) Warn(index, $"Only decoded {size} bytes, whereas {target.Length} requested", "JBIG");
            target.Clear();
            for (int y = 0; y < bitmap.Height; y++)
            {
                ReadOnlySpan<byte> s = bitmap.Row(y);
                Span<byte> t = target.Slice(y * rowBytes, rowBytes);
                for (int x = 0; x < s.Length; x++) t[x >> 3] |= (byte)(s[x] << (7 - (x & 7)));
            }
        }
    }

    /// <summary>The stored bytes when they need no decoding.</summary>
    internal bool TryGetRaw(int index, int length, out ReadOnlyMemory<byte> raw)
    {
        raw = default;
        if (_layout.Compression != TiffCompression.None || _layout.FillOrder == 2) return false;
        raw = _layout.Encoded(_file, index);
        if (raw.Length < length) return false;
        raw = raw[..length];
        return true;
    }

    /// <summary>Decodes a strip or tile into <paramref name="target"/>, which must be zeroed and exactly as long as the chunk.</summary>
    internal bool Decode(int index, int rows, Span<byte> target)
    {
        if (_old is not null) 
        {
            bool good = _old.Read(index, rows, target, out bool beyond);
            if (beyond) Warn(index, "Application transferred too many scanlines", "LibJpeg");
            return good;
        }
        ReadOnlyMemory<byte> encoded = _layout.Encoded(_file, index);
        if (encoded.IsEmpty) return false;
        if (_layout.Compression == TiffCompression.Jpeg)
        {
            if (!DecodeJpeg(index, encoded, rows, target)) throw new MagickException("improper JPEG strip or tile");
            return true;
        }
        TiffFax.Mode? fax = _layout.Compression switch
        {
            TiffCompression.Rle => TiffFax.Mode.Rle,
            TiffCompression.RleWord => TiffFax.Mode.RleWord,
            TiffCompression.Group3 => (_layout.Directory.Int(TiffTag.T4Options, 0) & 1) != 0 ? TiffFax.Mode.Group3TwoDimensional : TiffFax.Mode.Group3,
            TiffCompression.Group4 => TiffFax.Mode.Group4,
            _ => null,
        };
        // libtiff takes the -1 of the fax decoders for success where it reads tiles.
        if (fax is { } mode) return TiffFax.Decode(encoded.Span, target, _layout.ChunkWidth, (int)_layout.RowBytes, mode, _layout.FillOrder == 2,
            text => Warn(index, text, mode switch
            {
                TiffFax.Mode.Group3 => "Fax3Decode1D",
                TiffFax.Mode.Group3TwoDimensional => "Fax3Decode2D",
                TiffFax.Mode.Group4 => "Fax4Decode",
                _ => "Fax3DecodeRLE",
            }), $"{(_layout.Tiled ? "tile" : "strip")} {index}") || _layout.Tiled;
        byte[]? reversed = null;
        try
        {
            ReadOnlySpan<byte> source = encoded.Span;
            // libtiff has it the wrong way round for JBIG, in its encoder too.
            if (_layout.FillOrder == 2 != (_layout.Compression == TiffCompression.Jbig))
            {
                reversed = ArrayPool<byte>.Shared.Rent(source.Length);
                for (int i = 0; i < source.Length; i++) reversed[i] = TiffFax.Reverse(source[i]);
                source = reversed.AsSpan(0, source.Length);
            }
            bool good;
            switch (_layout.Compression)
            {
                case TiffCompression.None:
                    good = source.Length >= target.Length;
                    if (good) source[..target.Length].CopyTo(target);
                    break;
                case TiffCompression.PackBits: good = UnpackBits(source, target, text => Warn(index, text, "PackBitsDecode")); break;
                case TiffCompression.Lzw: good = TiffLzw.Decode(source, target); break;
                case TiffCompression.Jbig: DecodeJbig(index, source, target); good = true; break;
                case TiffCompression.Lzma:
                    LzmaDecoder.Status result = LzmaDecoder.Decode(source, target, out int filled);
                    if (result != LzmaDecoder.Status.Good)
                    {
                        long row = FirstRow(index);
                        if (result != LzmaDecoder.Status.Ended) Fail(index, $"Decoding error at scanline {row}, {result switch
                        {
                            LzmaDecoder.Status.Truncated => "no progress is possible (stream is truncated or corrupt)",
                            LzmaDecoder.Status.Damaged => "data is corrupt",
                            LzmaDecoder.Status.NotRecognized => "file format not recognized",
                            _ => "invalid or unsupported options",
                        }}. `LZMADecode'");
                        if (filled < target.Length) Fail(index, $"Not enough data at scanline {row} (short {target.Length - filled} bytes). `LZMADecode'");
                        return false;
                    }
                    good = true;
                    break;
                case TiffCompression.WebP: DecodeWebP(reversed is null ? encoded : reversed.AsMemory(0, source.Length), rows, target); good = true; break;
                case TiffCompression.Lerc: DecodeLerc(index, source, rows, target); good = true; break;
                case TiffCompression.SgiLog or TiffCompression.SgiLog24:
                {
                    bool color = _layout.Photometric == TiffPhotometric.LogLuv;
                    good = TiffLogLuv.Decode(source, target, _layout.ChunkWidth, (int)_layout.RowBytes, color, color && _layout.Compression == TiffCompression.SgiLog24, LogOutput()!.Value);
                    break;
                }
                case TiffCompression.PixarLog: good = DecodePixarLog(source, target); break;
                case TiffCompression.Next: good = TiffRunCodes.DecodeNext(source, target, _layout.ChunkWidth, (_layout.Width * _layout.SamplesPerPlane * 2 + 7) / 8); break;
                case TiffCompression.ThunderScan: good = TiffRunCodes.DecodeThunder(source, target, _layout.Width, (int)_layout.RowBytes); break;
                case TiffCompression.Zstd:
                    Unpack(source, target, out int count);
                    good = count == target.Length;
                    break;
                default:
                {
                    using ZLibDecoder z = new();
                    good = z.Decompress(source, target, out _, out int written) != OperationStatus.InvalidData && written == target.Length;
                    break;
                }
            }
            if (HasPredictor && _layout.Predictor != 1) Accumulate(target);
            if (!good && _layout.Compression == TiffCompression.PackBits)
                throw new MagickException($"Not enough data for scanline {index % _layout.ChunksPerPlane / _layout.ChunksAcross * (long)_layout.ChunkHeight}. `PackBitsDecode'");
            if (!good) throw new MagickException($"not enough or damaged data in strip or tile {index}");
            return true;
        }
        finally { if (reversed is not null) ArrayPool<byte>.Shared.Return(reversed); }
    }

    private bool DecodeJpeg(int index, ReadOnlyMemory<byte> encoded, int rows, Span<byte> target)
    {
        using JpegDecoder d = new(encoded) { StrictEnd = true };
        d.CopyTables(_tables!);
        d.ReadHeader();
        int samples = _layout.SamplesPerPlane, width = _layout.ChunkWidth;
        bool luma = _layout.Photometric == TiffPhotometric.YCbCr, last = index % _layout.ChunksPerPlane / _layout.ChunksAcross == _layout.ChunksDown - 1;
        int h = luma ? _layout.SubsamplingH : 1, v = luma ? _layout.SubsamplingV : 1;
        int wide = width, high = rows;
        if (index >= _layout.ChunksPerPlane) (wide, high) = ((width + h - 1) / h, (rows + v - 1) / v);
        const string Module = "JPEGPreDecode";
        string sizes = $"{wide}x{high}, got {d.Width}x{d.Height}";
        if (d.Width < wide || d.Height < high) Warn(index, $"Improper JPEG strip/tile size, expected {sizes}", Module);
        if (d.Width == wide && d.Height > high && last && !_layout.Tiled) Warn(index, $"JPEG strip size exceeds expected dimensions, expected {sizes}", Module);
        else if (d.Width > wide || d.Height > high) throw new MagickException($"JPEG strip/tile size exceeds expected dimensions, expected {sizes}. `{Module}'");
        if (d.Components.Count != samples) throw new MagickException($"Improper JPEG component count. `{Module}'");
        if (_layout.Separate) (h, v) = (1, 1);
        if ((d.Components[0].H, d.Components[0].V) != (h, v))
            throw new MagickException(_layout.Separate ? $"Improper JPEG sampling factors. `{Module}'" : $"Improper JPEG sampling factors {d.Components[0].H},{d.Components[0].V}\nApparently should be {h},{v}.. `{Module}'");
        for (int i = 1; i < samples; i++) if (d.Components[i].H != 1 || d.Components[i].V != 1) throw new MagickException($"Improper JPEG sampling factors. `{Module}'");
        bool convert = JpegToRgb && samples == 3;
        d.ColorSpace = convert ? JpegColorSpace.YCbCr : JpegColorSpace.Unknown;
        d.OutputSpace = convert ? JpegColorSpace.Rgb : JpegColorSpace.Unknown;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(target.Length);
        int stride = width * samples, used = d.Width * samples, count = Math.Min(d.Height, rows);
        try
        {
            buffer.AsSpan(0, target.Length).Clear();
            d.Decode((decoder, from, to) =>
            {
                JpegDecoder.RowReader reader = new(decoder);
                try { for (int y = from; y < Math.Min(to, count); y++) reader.Read(y, buffer.AsSpan(y * stride, used)); }
                finally { reader.Dispose(); }
            });
            buffer.AsSpan(0, target.Length).CopyTo(target);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            foreach (string warning in d.Warnings) Warn(index, warning, "JPEGLib");
        }
        return true;
    }

    internal static bool UnpackBits(ReadOnlySpan<byte> s, Span<byte> d, Action<string>? warn = null)
    {
        while (s.Length > 0 && d.Length > 0)
        {
            int n = (sbyte)s[0];
            s = s[1..];
            if (n == -128) continue;
            int room = d.Length, wanted;
            if (n < 0)
            {
                wanted = 1 - n;
                n = Math.Min(wanted, room);
                if (s.Length == 0) return Complain(warn, wanted - n, true);
                d[..n].Fill(s[0]);
                s = s[1..];
            }
            else
            {
                wanted = n + 1;
                n = Math.Min(wanted, room);
                if (s.Length < n) return Complain(warn, wanted - n, true);
                s[..n].CopyTo(d);
                s = s[n..];
            }
            d = d[n..];
            // Only the last of all can be too long.
            if (wanted > n) Complain(warn, wanted - n, false);
        }
        return d.Length == 0;
    }

    private static bool Complain(Action<string>? warn, int discarded, bool ends)
    {
        if (discarded > 0) warn?.Invoke($"Discarding {discarded} bytes to avoid buffer overrun");
        if (ends) warn?.Invoke("Terminating PackBitsDecode due to lack of data.");
        return false;
    }

    // ---- Predictors ----------------------------------------------------------------------------------------------

    private void Accumulate(Span<byte> data)
    {
        int stride = _layout.SamplesPerPlane, bytes = _layout.Bits / 8;
        // libtiff takes a scan line, which in subsampled strips is not a row of blocks, and gives up where it does not fit.
        int row = (int)(_layout.Subsampled && !_layout.Tiled ? _layout.ChunkBytes(_layout.SubsamplingV) / _layout.SubsamplingV : _layout.RowBytes);
        if (row % (stride * bytes) != 0)
            throw new MagickException(_layout.Predictor == 3 ? "cc%(bps*stride))!=0. `fpAcc'" : bytes == 1 ? "(cc%stride)!=0. `horAcc8'" : $"(cc%({bytes}*stride))!=0. `horAcc{8 * bytes}'");
        if (data.Length % row != 0) throw new MagickException("occ0%rowsize != 0. `PredictorDecodeTile'");
        bool big = _layout.Directory.BigEndian;
        byte[]? scratch = _layout.Predictor == 3 ? ArrayPool<byte>.Shared.Rent(row) : null;
        for (; data.Length >= row; data = data[row..])
        {
            Span<byte> r = data[..row];
            if (scratch is not null)
            {
                SumBytes(r, stride);
                int n = row / bytes;
                r.CopyTo(scratch);
                for (int b = 0; b < bytes; b++)
                {
                    ReadOnlySpan<byte> s = scratch.AsSpan((bytes - 1 - b) * n, n);
                    for (int i = 0, o = b; i < s.Length; i++, o += bytes) r[o] = s[i];
                }
            }
            else if (bytes == 1) SumBytes(r, stride);
            else if (bytes == 2) Sum16(r, stride, big);
            else if (bytes == 4) Sum32(r, stride, big);
            else
            {
                for (int i = 0; i + 8 <= row; i += 8)
                {
                    ulong v = TiffDirectory.U64(r[i..], big);
                    if (i >= 8 * stride) v += BinaryPrimitives.ReadUInt64LittleEndian(r[(i - 8 * stride)..]);
                    BinaryPrimitives.WriteUInt64LittleEndian(r[i..], v);
                }
            }
        }
        if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
    }

    /// <summary>Prefix sums of bytes that belong to <paramref name="stride"/> interleaved channels, in place.</summary>
    internal static void SumBytes(Span<byte> d, int stride)
    {
        int i = 0;
        if (stride <= 4 && d.Length >= 32)
        {
            int step = stride == 3 ? 12 : 16;
            (Vector128<byte> one, Vector128<byte> two, Vector128<byte> four, Vector128<byte> eight, Vector128<byte> last) = SumMasks[stride];
            Vector128<byte> carry = Vector128<byte>.Zero, next = Vector128.Create<byte>(d);
            for (; i + step + 16 <= d.Length; i += step)
            {
                Vector128<byte> v = next;
                next = Vector128.Create<byte>(d.Slice(i + step, 16));
                v += Vector128.Shuffle(v, one);
                v += Vector128.Shuffle(v, two);
                if (stride <= 2) v += Vector128.Shuffle(v, four);
                if (stride == 1) v += Vector128.Shuffle(v, eight);
                v += carry;
                v.CopyTo(d.Slice(i, 16));
                carry = Vector128.Shuffle(v, last);
            }
            // The last store may have run past its step; "next" still holds the original bytes.
            next.CopyTo(d.Slice(i, 16));
        }
        for (i = Math.Max(i, stride); i < d.Length; i++) d[i] += d[i - stride];
    }

    private static readonly (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>)[] SumMasks = BuildSumMasks(1);

    /// <summary>Shuffles that shift by 1, 2, 4 and 8 pixels of 1 to 4 samples, and one that repeats the last pixel.</summary>
    private static (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>)[] BuildSumMasks(int size)
    {
        var all = new (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>)[5];
        for (int stride = 1; stride <= 4; stride++)
        {
            int bpp = stride * size, step = stride == 3 ? 12 : 16;
            all[stride] = (Shift(bpp), Shift(2 * bpp), Shift(4 * bpp), Shift(8 * bpp), Repeat(bpp, step));
        }
        return all;

        static Vector128<byte> Shift(int n)
        {
            Vector128<byte> m = Vector128<byte>.AllBitsSet;
            for (int k = n; k < 16; k++) m = m.WithElement(k, (byte)(k - n));
            return m;
        }

        static Vector128<byte> Repeat(int bpp, int step)
        {
            Vector128<byte> m = default;
            for (int k = 0; k < 16; k++) m = m.WithElement(k, (byte)(step - bpp + k % bpp));
            return m;
        }
    }

    private static readonly (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>)[] SumMasks16 = BuildSumMasks(2);

    /// <summary>Prefix sums of 16-bit samples; the result is little-endian.</summary>
    private static void Sum16(Span<byte> d, int stride, bool big)
    {
        int i = 0, bpp = stride * 2;
        if (stride <= 4 && d.Length >= 32)
        {
            int step = stride == 3 ? 12 : 16;
            (Vector128<byte> one, Vector128<byte> two, Vector128<byte> four, _, Vector128<byte> last) = SumMasks16[stride];
            Vector128<byte> swap = Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14);
            Vector128<short> carry = default;
            Vector128<byte> next = Vector128.Create<byte>(d);
            for (; i + step + 16 <= d.Length; i += step)
            {
                Vector128<byte> b = next;
                next = Vector128.Create<byte>(d.Slice(i + step, 16));
                Vector128<short> v = (big ? Vector128.Shuffle(b, swap) : b).AsInt16();
                v += Vector128.Shuffle(v.AsByte(), one).AsInt16();
                if (stride <= 2) v += Vector128.Shuffle(v.AsByte(), two).AsInt16();
                if (stride == 1) v += Vector128.Shuffle(v.AsByte(), four).AsInt16();
                v += carry;
                v.AsByte().CopyTo(d.Slice(i, 16));
                carry = Vector128.Shuffle(v.AsByte(), last).AsInt16();
            }
            next.CopyTo(d.Slice(i, 16));
        }
        for (; i + 2 <= d.Length; i += 2)
        {
            int v = TiffDirectory.U16(d[i..], big);
            if (i >= bpp) v += BinaryPrimitives.ReadUInt16LittleEndian(d[(i - bpp)..]);
            BinaryPrimitives.WriteUInt16LittleEndian(d[i..], (ushort)v);
        }
    }

    private static void Sum32(Span<byte> d, int stride, bool big)
    {
        for (int i = 0; i + 4 <= d.Length; i += 4)
        {
            uint v = TiffDirectory.U32(d[i..], big);
            if (i >= 4 * stride) v += BinaryPrimitives.ReadUInt32LittleEndian(d[(i - 4 * stride)..]);
            BinaryPrimitives.WriteUInt32LittleEndian(d[i..], v);
        }
    }

    /// <summary>The encoder's side of predictor 2 for bytes: differences to the pixel on the left.</summary>
    internal static void DifferenceBytes(ReadOnlySpan<byte> source, Span<byte> target, int stride)
    {
        source[..Math.Min(stride, source.Length)].CopyTo(target);
        if (source.Length > stride) TensorPrimitives.Subtract<byte>(source[stride..], source[..^stride], target[stride..]);
    }

    /// <summary>Predictor 2 for 16-bit samples, <paramref name="source"/> little-endian.</summary>
    internal static void Difference16(ReadOnlySpan<byte> source, Span<byte> target, int stride, bool big)
    {
        int bpp = 2 * stride, i = 0;
        for (; i < source.Length && i < bpp; i += 2) Put(source, target, i, 0, big);
        Vector256<byte> swap = Vector256.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14, 17, 16, 19, 18, 21, 20, 23, 22, 25, 24, 27, 26, 29, 28, 31, 30);
        for (; i + 32 <= source.Length; i += 32)
        {
            Vector256<byte> v = (Vector256.Create<byte>(source[i..]).AsInt16() - Vector256.Create<byte>(source[(i - bpp)..]).AsInt16()).AsByte();
            (big ? Vector256.Shuffle(v, swap) : v).CopyTo(target[i..]);
        }
        for (; i + 2 <= source.Length; i += 2) Put(source, target, i, BinaryPrimitives.ReadUInt16LittleEndian(source[(i - bpp)..]), big);

        static void Put(ReadOnlySpan<byte> s, Span<byte> t, int i, int left, bool big)
        {
            ushort v = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(s[i..]) - left);
            if (big) BinaryPrimitives.WriteUInt16BigEndian(t[i..], v); else BinaryPrimitives.WriteUInt16LittleEndian(t[i..], v);
        }
    }
}
