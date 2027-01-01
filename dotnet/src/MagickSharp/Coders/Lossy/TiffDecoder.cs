using System.Buffers;

namespace MagickSharp.Coders.Lossy;

/// <summary>Turns the strips or tiles of one directory into an image, choosing the method the way coders/tiff.c does.</summary>
internal sealed class TiffDecoder
{
    private readonly ReadOnlyMemory<byte> _file;
    private readonly TiffLayout _t;
    private readonly Image _image;
    private readonly bool _associated;
    private readonly PixelColor[]? _colormap;
    private bool _missesAlpha;

    private TiffDecoder(ReadOnlyMemory<byte> file, TiffLayout t, Image image, bool associated)
    {
        (_file, _t, _image, _associated) = (file, t, image, associated);
        _colormap = image.Attributes.Colormap;
    }

    internal static Image Decode(ReadOnlyMemory<byte> file, TiffDirectory directory, MagickSettings settings)
    {
        TiffLayout t = new(directory, file);
        TiffPhotometric photometric = t.Photometric;
        Colorspace space = photometric switch
        {
            TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite => Colorspace.Gray,
            TiffPhotometric.Separated => Colorspace.CMYK,
            TiffPhotometric.CieLab => Colorspace.Lab,
            _ => Colorspace.sRGB,
        };
        bool alpha = false, associated = false;
        string? kind = null;
        if (t.Extra.Length == 0) alpha = t.Samples == 4 && photometric == TiffPhotometric.Rgb;
        else
        {
            foreach (int e in t.Extra)
            {
                if (e is not (1 or 2)) continue;
                alpha = true;
                associated = e == 1;
                kind = associated ? "associated" : "unassociated";
                break;
            }
            if (!alpha && settings.Option("tiff:assume-alpha") is { } o && o.Equals("true", StringComparison.OrdinalIgnoreCase)) alpha = true;
        }
        // Damaged files must not reserve much more memory than they can fill. A strip that is missing at the end is an error in any case,
        // but one before it may have another message.
        if (!t.Tiled && t.Compression != TiffCompression.OldJpeg && (long)t.Width * t.Height > 1 << 20) t.Encoded(file, t.ChunksPerPlane * t.Planes - 1);
        int meta = Math.Max(t.Extra.Length - (alpha ? 1 : 0), 0);
        int channels = (space == Colorspace.Gray ? 1 : space == Colorspace.CMYK ? 4 : 3) + (alpha ? 1 : 0) + meta;
        // Fax takes a bit for each row at least.
        bool plausible = t.Compression is TiffCompression.Group3 or TiffCompression.Group4 ? t.Width <= 1 << 17 && t.Height <= 8L * file.Length
            : (double)t.Width * t.Height * channels <= (t.Compression == TiffCompression.OldJpeg ? TiffOldJpeg.MaxSamples(file.Length) : 32768.0 * file.Length + (1 << 25));
        if (!plausible) throw CoderSupport.Truncated();
        if (t.Compression == TiffCompression.WebP && Math.Max(t.ChunkWidth, t.ChunkHeight) > 16383) throw new MagickException("strip or tile too large for WebP");
        Image image = CoderSupport.NewImage(t.Width, t.Height, space, alpha, file.Length, double.PositiveInfinity);
        try
        {
            image.SetMetaChannels(meta);
            ImageAttributes a = image.Attributes;
            a.Depth = t.Bits;
            a.Compression = t.Compression switch
            {
                TiffCompression.None => "None",
                TiffCompression.Group3 => "Fax",
                TiffCompression.Group4 => "Group4",
                TiffCompression.Jbig => "RLE",
                TiffCompression.OldJpeg or TiffCompression.Jpeg => "JPEG",
                TiffCompression.Lzma => "LZMA",
                TiffCompression.Lerc => "LERC",
                TiffCompression.Lzw => "LZW",
                TiffCompression.Deflate or TiffCompression.AdobeDeflate => "Zip",
                TiffCompression.WebP => "WebP",
                TiffCompression.Zstd => "Zstd",
                _ => "RLE",
            };
            if (alpha) a.Properties["tiff:alpha"] = kind ?? "unspecified";
            if (t.HasRowsPerStrip) a.Properties["tiff:rows-per-strip"] = (t.RowsPerStrip == int.MaxValue ? t.Directory.Integer(TiffTag.RowsPerStrip) ?? 0 : (ulong)t.RowsPerStrip).ToString();
            if (photometric == TiffPhotometric.Palette && t.Bits <= 16) ReadColormap(directory, t, a);
            TiffDecoder decoder = new(file, t, image, associated);
            decoder.Run(photometric);
            // The original goes on without the plane that it takes for alpha.
            if (decoder._missesAlpha) settings.Session.Error("ImageDoesNotHaveAnAlphaChannel `'");
            // SetQuantumImageType(), which comes too late for "identify". Separate planes of any kind count as gray in the original,
            // so that it would write the image as gray; they get no type here.
            if (!settings.IsPing)
            {
                if (meta > 0 && a.StorageClass != StorageClass.Pseudo) a.Type = ImageType.ColorSeparation;
                else if (!t.Separate)
                    a.Type = a.StorageClass == StorageClass.Pseudo ? t.Samples > 2 ? ImageType.TrueColor : ImageType.Palette : image.Colorspace == Colorspace.CMYK ? ImageType.ColorSeparation
                        : t.Samples > 2 ? ImageType.TrueColor : a.Depth == 1 ? ImageType.Bilevel : ImageType.Grayscale;
            }
            if (photometric is TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite or TiffPhotometric.LogL) a.Type = t.Bits == 1 ? ImageType.Bilevel : ImageType.Grayscale;
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static void ReadColormap(TiffDirectory d, TiffLayout t, ImageAttributes a)
    {
        int n = 1 << t.Bits;
        PixelColor[] map = new PixelColor[n];
        a.StorageClass = StorageClass.Pseudo;
        a.Colormap = map;
        // Without a usable tag, AcquireImageColormap()'s gray ramp stays.
        if (d.Count(TiffTag.ColorMap) < 3 * n)
        {
            for (int i = 0; i < n; i++)
            {
                float v = (float)((double)i * (65535 / Math.Max(n - 1, 1)));
                map[i] = new PixelColor(v, v, v);
            }
            return;
        }
        double range = 255;
        for (int i = 0; i < 3 * n; i++) if (d.Int(TiffTag.ColorMap, 0, i) >= 256) { range = 65535; break; }
        for (int i = 0; i < n; i++) map[i] = new PixelColor(Value(i), Value(n + i), Value(2 * n + i));

        float Value(int i) => (float)(65535.0 * d.Int(TiffTag.ColorMap, 0, i) / range);
    }

    /// <summary>The colormap index of every pixel, for writers of indexed formats.</summary>
    private byte[]? _indices;
    private PaletteReader? _palette;

    private void Run(TiffPhotometric photometric)
    {
        bool jpeg = _t.Compression == TiffCompression.Jpeg;
        bool generic = photometric is TiffPhotometric.LogLuv or TiffPhotometric.YCbCr || _t.Compression == TiffCompression.Group3
            || _t.Compression == TiffCompression.OldJpeg || !_t.Tiled && !_t.HasRowsPerStrip && _t.Bits <= 8 || jpeg && _t.Tiled;
        if (generic)
        {
            new TiffGenericReader(_file, _t, _image, photometric).Run();
            if (photometric == TiffPhotometric.CieLab) DecodeLab();
            return;
        }
        if (jpeg && photometric == TiffPhotometric.Separated && IsYcck()) { ReadYcck(); return; }
        int used = _image.Channels;
        if (!_t.Separate) ChooseSamples();
        using TiffCodec codec = new(_t, _file);
        int total = _t.ChunksPerPlane * _t.Planes;
        _missesAlpha = _t.Separate && !_image.HasAlpha && _t.Samples >= FirstMetaPlane;
        // Planes that nothing is stored for stay black, or opaque.
        if (_t.Separate && (_t.Samples < used || used == 2)) Blank(0);
        // An alpha channel does not come from the colormap.
        if (_colormap is { Length: <= 256 } && !_t.Separate && !_image.HasAlpha && _t.Samples <= 2)
        {
            _indices = IndexPlane.Rent(CoderSupport.Size((long)_image.Width * _image.Height));
            _palette = new(_colormap);
        }
        int failed = Convert(codec);
        if (failed < total) Blank(failed);
        else if (_indices is not null) PaletteReader.AttachIndices(_image, _indices);
        if (_t.Separate && _associated && failed == total)
        {
            // The original does this after each plane, which has no effect before the one with alpha.
            int first = _image.ColorChannels == 4 ? 4 : 3;
            for (int plane = first; plane < Math.Max(_t.Samples, first + 1); plane++)
            {
                int filled = Math.Min(plane - first, _image.MetaChannels);
                RowParallel.For(_image.Height, _image.Stride * 2, y =>
                {
                    DisassociateMeta(y, filled);
                    TiffSamples.Disassociate(_image.MutableRow(y), _image.Channels);
                });
            }
        }
        if (photometric == TiffPhotometric.CieLab) DecodeLab();
    }

    /// <summary>One gray sample in an image of another colour space, which the original stores in the first channel.</summary>
    private bool GrayInColor => _colormap is null && !_t.Separate && _t.Samples <= 2 && _image.ColorChannels > 1;

    /// <summary>Samples that Row() gets for each pixel, bytes that the original skips behind them, and bytes that it reads of a row.</summary>
    private int _stored, _pad;
    private long _rowNeeds;

    /// <summary>The original's choice of a quantum type for interleaved samples. It does not look whether the row has as many.</summary>
    private void ChooseSamples()
    {
        int alpha = _image.HasAlpha ? 1 : 0, samples = _t.Samples;
        if (_image.MetaChannels > 0 && _colormap is null)
        {
            _stored = MultispectralSamples;
            _rowNeeds = ((long)Math.Min(_t.ChunkWidth, _t.Width) * _stored * _t.Bits + 7) / 8;
            return;
        }
        _stored = samples > 2 ? (_image.ColorChannels == 4 ? 4 : 3) + alpha : samples == 2 ? 1 + alpha : 1;
        int pad = samples - _stored;
        if (pad < 0) throw new MagickException("corrupt image");
        if (pad == 0) return;
        bool several = _stored > 2;
        if (_t.Bits % 8 == 0 && !(several && _t.Bits == 24 && _t.Format != 3)) { _stored = samples; return; }
        // What it skips are whole bytes, and nothing at all for colours and for single samples of 1 or 4 bits.
        _pad = several || _t.Bits is 1 or 4 ? 0 : pad * ((_t.Bits + 7) >> 3);
        _rowNeeds = (long)Math.Min(_t.ChunkWidth, _t.Width) * ((_stored * _t.Bits + 7) / 8 + _pad) + 8;
    }

    /// <summary>Takes the samples that count out of a row of the file, the way PushQuantumAnyPixel() finds them.</summary>
    private void SkipPadding(ReadOnlySpan<byte> source, Span<byte> packed, int columns)
    {
        packed.Clear();
        int p = 0, have = 0, o = 0, current = 0;
        for (int x = 0; x < columns; x++, p += _pad)
        {
            for (int i = _stored * _t.Bits; i > 0; i--, o++)
            {
                if (have == 0) { current = source[p++]; have = 8; }
                if ((current >> --have & 1) != 0) packed[o >> 3] |= (byte)(0x80 >> (o & 7));
            }
        }
    }

    /// <summary>GetImageChannels(): the channels that the default mask covers.</summary>
    private int MultispectralSamples
    {
        get
        {
            int meta = 0;
            while (meta < _image.MetaChannels && _image.UpdatesMeta(meta)) meta++;
            return _image.Channels + meta;
        }
    }

    /// <summary>Converts every chunk; returns the first (in file order) that cannot be decoded.</summary>
    private int Convert(TiffCodec codec)
    {
        int across = _t.ChunksAcross, planes = _t.Planes, perPlane = _t.ChunksPerPlane, total = perPlane * planes;
        int firstFailure = total;
        int height = Math.Min(_t.ChunkHeight, _t.Height), width = Math.Min(_t.ChunkWidth, _t.Width);
        long cost = (long)height * width * _t.Samples * (_t.Compression == TiffCompression.None ? 1 : 8);
        RowParallel.ForRange(perPlane, cost, (from, to) =>
        {
            int size = CoderSupport.Size(_t.ChunkBytes(_t.ChunkHeight));
            byte[]? buffer = null, line = null;
            float[]? samples = null;
            try
            {
                for (int i = from; i < to; i++)
                {
                    int row = i / across, x = i % across * _t.ChunkWidth, y = row * _t.ChunkHeight, stored = _t.StoredRows(row);
                    int rows = Math.Min(_t.Height - y, _t.ChunkHeight), columns = Math.Min(_t.Width - x, _t.ChunkWidth);
                    int length = (int)_t.ChunkBytes(stored);
                    for (int plane = 0; plane < planes; plane++)
                    {
                        int id = plane * perPlane + i;
                        if (Volatile.Read(ref firstFailure) <= id) continue;
                        ReadOnlyMemory<byte> data;
                        if (codec.TryGetRaw(id, length, out ReadOnlyMemory<byte> raw)) data = raw;
                        else
                        {
                            buffer ??= ArrayPool<byte>.Shared.Rent(size);
                            buffer.AsSpan(0, length).Clear();
                            if (!codec.Decode(id, stored, buffer.AsSpan(0, length)))
                            {
                                int seen;
                                while (id < (seen = Volatile.Read(ref firstFailure))) Interlocked.CompareExchange(ref firstFailure, id, seen);
                                continue;
                            }
                            data = buffer.AsMemory(0, length);
                        }
                        int rowBytes = (int)_t.RowBytes;
                        samples ??= ArrayPool<float>.Shared.Rent(width * Math.Max(_t.SamplesPerPlane, _stored));
                        for (int r = 0; r < rows; r++)
                        {
                            ReadOnlySpan<byte> source = data.Span.Slice(r * rowBytes, rowBytes);
                            if (_rowNeeds > 0)
                            {
                                line ??= ArrayPool<byte>.Shared.Rent(CoderSupport.Size(2 * _rowNeeds + 8));
                                source = Widen(data.Span[(r * rowBytes)..], line, columns);
                            }
                            Span<float> target = _image.MutableRow(y + r).Slice(x * _image.Channels, columns * _image.Channels);
                            if (_t.Separate && plane >= FirstMetaPlane)
                            {
                                if (plane - FirstMetaPlane < _image.MetaChannels)
                                    TiffSamples.ToQuanta(source, _image.MutableMetaRow(plane - FirstMetaPlane, y + r).Slice(x, columns), _t.Bits, _t.Format == 3, codec.BigEndian);
                            }
                            else if (_t.Separate) Plane(source, target, samples, plane, columns, codec.BigEndian);
                            else if (_image.MetaChannels > 0 && _colormap is null) Multispectral(source, target, samples, x, y + r, columns, codec.BigEndian);
                            else Row(source, target, samples, columns, codec.BigEndian, _indices is null ? default : _indices.AsSpan((y + r) * _image.Width + x, columns));
                        }
                    }
                }
            }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                if (samples is not null) ArrayPool<float>.Shared.Return(samples);
                if (line is not null) ArrayPool<byte>.Shared.Return(line);
            }
        });
        return firstFailure;
    }

    /// <summary>What the original reads for a row that has fewer samples than it takes: parts of the next rows, and zeros in the end.</summary>
    private ReadOnlySpan<byte> Widen(ReadOnlySpan<byte> rest, byte[] line, int columns)
    {
        bool packed = _image.MetaChannels == 0 || _colormap is not null;
        int needs = (int)_rowNeeds, size = packed ? (int)(((long)columns * _stored * _t.Bits + 7) / 8) : 0;
        if (rest.Length < needs)
        {
            rest.CopyTo(line);
            line.AsSpan(rest.Length, needs - rest.Length).Clear();
            rest = line.AsSpan(0, needs);
        }
        if (!packed) return rest[..needs];
        Span<byte> target = line.AsSpan(needs, size);
        SkipPadding(rest, target, columns);
        return target;
    }

    /// <summary>Everything from the first damaged chunk on stays black (and opaque).</summary>
    private void Blank(int failed)
    {
        int channels = _image.Channels, perPlane = _t.ChunksPerPlane;
        for (int id = failed; id < perPlane * _t.Planes; id++)
        {
            int i = id % perPlane, plane = id / perPlane, x = i % _t.ChunksAcross * _t.ChunkWidth, y = i / _t.ChunksAcross * _t.ChunkHeight;
            int columns = Math.Min(_t.Width - x, _t.ChunkWidth), end = Math.Min(_t.Height, y + _t.ChunkHeight);
            for (; y < end; y++)
            {
                Span<float> row = _image.MutableRow(y).Slice(x * channels, columns * channels);
                if (!_t.Separate)
                {
                    row.Clear();
                    if (_image.HasAlpha) for (int k = channels - 1; k < row.Length; k += channels) row[k] = Quantum.Opaque;
                }
                else if (id == i && (_t.Samples < channels || channels == 2))
                {
                    for (int k = 0; k < row.Length; k++) row[k] = k % channels == _image.AlphaIndex && _image.HasAlpha ? Quantum.Opaque : 0f;
                }
                else if ((channels > 2 || plane == 0) && plane < channels) for (int k = plane; k < row.Length; k += channels) row[k] = plane == _image.AlphaIndex ? Quantum.Opaque : 0f;
            }
        }
    }

    private void Row(ReadOnlySpan<byte> source, Span<float> target, float[] scratch, int columns, bool big, Span<byte> indices)
    {
        int stored = _stored, channels = _image.Channels;
        bool real = _t.Format == 3;
        // The original takes the first samples of an indexed image with several extra samples for colours.
        if (_colormap is not null && _t.Samples <= 2) { Indexed(source, target, columns, big, indices); return; }
        if (stored == 1 && _image.HasAlpha)
        {
            // A single sample that the file calls alpha.
            Span<float> samples = scratch.AsSpan(0, columns);
            TiffSamples.ToQuanta(source, samples, _t.Bits, real, big);
            target.Clear();
            for (int x = 0, d = channels - 1; x < columns; x++, d += channels) target[d] = samples[x];
            if (_associated) TiffSamples.Disassociate(target, channels);
            return;
        }
        if (GrayInColor)
        {
            Span<float> samples = scratch.AsSpan(0, columns * stored);
            TiffSamples.ToQuanta(source, samples, _t.Bits, real, big);
            target.Clear();
            for (int x = 0, s = 0, d = 0; x < columns; x++, s += stored, d += channels)
            {
                target[d] = samples[s];
                if (_image.HasAlpha) target[d + channels - 1] = samples[s + 1];
            }
        }
        else if (stored == channels) TiffSamples.ToQuanta(source, target, _t.Bits, real, big);
        else
        {
            Span<float> samples = scratch.AsSpan(0, columns * stored);
            TiffSamples.ToQuanta(source, samples, _t.Bits, real, big);
            for (int x = 0, s = 0, d = 0; x < columns; x++, s += stored, d += channels)
                samples.Slice(s, channels).CopyTo(target[d..]);
        }
        if (_t.Photometric == TiffPhotometric.MinIsWhite) InvertGray(target, channels);
        if (_associated) TiffSamples.Disassociate(target, channels);
    }

    /// <summary>In separate planes the first four (five for CMYK) are colours and alpha, whether the image has them or not.</summary>
    private int FirstMetaPlane => _image.ColorChannels == 4 ? 5 : 4;

    /// <summary>A row with extra samples: the samples of a pixel are its channels in order, and gray is never inverted.</summary>
    private void Multispectral(ReadOnlySpan<byte> source, Span<float> target, float[] scratch, int x, int y, int columns, bool big)
    {
        // The original does not skip the channels in the file that the mask does not cover, and since it writes them in the
        // same way, only the last channels get lost.
        int channels = _image.Channels, stored = _stored;
        Span<float> samples = scratch.AsSpan(0, columns * stored);
        TiffSamples.ToQuanta(source, samples, _t.Bits, _t.Format == 3, big);
        for (int s = 0, d = 0; s < samples.Length; s += stored, d += channels) samples.Slice(s, channels).CopyTo(target[d..]);
        for (int m = 0; channels + m < stored; m++)
        {
            Span<float> plane = _image.MutableMetaRow(m, y).Slice(x, columns);
            for (int i = 0, s = channels + m; i < plane.Length; i++, s += stored) plane[i] = samples[s];
            if (_associated) for (int i = 0; i < plane.Length; i++) plane[i] = Quantum.FromDouble(Quantum.SafeReciprocal(Quantum.Scale * target[i * channels + channels - 1]) * plane[i]);
        }
        if (_associated) TiffSamples.Disassociate(target, channels);
    }

    private void DisassociateMeta(int y, int count)
    {
        ReadOnlySpan<float> row = _image.Row(y);
        for (int m = 0; m < count; m++)
        {
            Span<float> meta = _image.MutableMetaRow(m, y);
            for (int i = 0, a = _image.AlphaIndex; i < meta.Length; i++, a += _image.Channels)
                meta[i] = Quantum.FromDouble(Quantum.SafeReciprocal(Quantum.Scale * row[a]) * meta[i]);
        }
    }

    private static void InvertGray(Span<float> row, int channels)
    {
        if (channels == 1) { System.Numerics.Tensors.TensorPrimitives.Subtract(Quantum.Range, row, row); return; }
        for (int i = 0; i < row.Length; i += channels) row[i] = Quantum.Range - row[i];
    }

    private void Plane(ReadOnlySpan<byte> source, Span<float> target, float[] scratch, int plane, int columns, bool big)
    {
        int channels = _image.Channels;
        // The original addresses planes as red, green, blue and alpha, all of which but alpha are gray in a gray image.
        if (channels <= 2) plane = plane < 3 ? 0 : plane == 3 && channels == 2 ? 1 : channels;
        if (plane >= channels) return;
        Span<float> samples = scratch.AsSpan(0, columns);
        TiffSamples.ToQuanta(source, samples, _t.Bits, _t.Format == 3, big);
        for (int x = 0, d = plane; x < samples.Length; x++, d += channels) target[d] = samples[x];
    }

    private void Indexed(ReadOnlySpan<byte> source, Span<float> target, int columns, bool big, Span<byte> indices)
    {
        int channels = _image.Channels, bits = _t.Bits, step = _stored;
        PixelColor[] map = _colormap!;
        if (channels == 3 && step == 1 && bits is 1 or 2 or 4 or 8 && !indices.IsEmpty)
        {
            // Every index is in the colormap, which has as many entries as there are values.
            if (bits == 8) source[..columns].CopyTo(indices);
            else PaletteReader.Unpack(source, indices, bits);
            _palette!.Expand(indices, target, alpha: false);
            return;
        }
        if (bits == 16 && _t.Format == 3)
        {
            // Half floats: RealToColormapIndex() of the value in the range of quanta.
            for (int x = 0, s = 0, d = 0; x < columns; x++, s += 2 * step, d += channels)
            {
                double v = 65535.0 * (double)BitConverter.UInt16BitsToHalf(TiffDirectory.U16(source[s..], big));
                if (v <= -0.5 || v + 0.5 >= map.Length) throw new MagickException("invalid colormap index" + Session.NoName);
                ref readonly PixelColor c = ref map[double.IsNaN(v) ? 0 : (int)(v + 0.5)];
                Span<float> t = target.Slice(d, channels);
                (t[0], t[1], t[2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
                if (_image.HasAlpha) t[channels - 1] = (float)(65535.0 * (double)BitConverter.UInt16BitsToHalf(TiffDirectory.U16(source[(s + 2)..], big)));
            }
            if (_associated) TiffSamples.Disassociate(target, channels);
            return;
        }
        ulong acc = 0;
        int have = 0, p = 0, mask = (1 << bits) - 1;
        for (int x = 0, d = 0; x < columns; x++, d += channels)
        {
            int index = 0, alpha = 0;
            if (bits == 8 && step == 1) index = source[x];
            else
            {
                for (int s = 0; s < step; s++)
                {
                    int v;
                    if (bits == 16) { v = TiffDirectory.U16(source[p..], big); p += 2; }
                    else
                    {
                        while (have < bits) { acc = acc << 8 | source[p++]; have += 8; }
                        have -= bits;
                        v = (int)(acc >> have) & mask;
                    }
                    if (s == 0) index = v; else if (s == 1) alpha = v;
                }
            }
            ref readonly PixelColor c = ref map[index];
            if (x < indices.Length) indices[x] = (byte)index;
            Span<float> t = target.Slice(d, channels);
            (t[0], t[1], t[2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
            if (channels == 4) t[3] = SampleConversion.FromLevel((uint)alpha, (uint)mask);
        }
        if (_associated) TiffSamples.Disassociate(target, channels);
    }

    private void DecodeLab()
    {
        int n = _image.Channels;
        RowParallel.For(_image.Height, _image.Stride * 2, y =>
        {
            Span<float> row = _image.MutableRow(y);
            for (int i = 0; i < row.Length; i += n)
            {
                for (int k = 1; k <= 2; k++)
                {
                    double v = Quantum.Scale * row[i + k] + 0.5;
                    if (v > 1.0) v -= 1.0;
                    row[i + k] = (float)(65535.0 * v);
                }
            }
        });
    }

    // ---- CMYK JPEG strips that are really YCCK -------------------------------------------------------------------

    /// <summary>Looks for an Adobe marker with transform 2 near the start of the first strip, like GetJPEGMethod().</summary>
    private bool IsYcck()
    {
        const int Size = 2048;
        if (_t.Bits != 8 || _t.Samples != 4) return false;
        long offset = _t.Directory.Int(TiffTag.StripOffsets, 0);
        if (offset > _file.Length - Size) return false;
        byte[] buffer = new byte[Size + 32];
        _file.Span.Slice((int)offset, Size).CopyTo(buffer);
        for (int i = 0; i < Size; i++)
        {
            while (i < Size) if (buffer[i++] == 255) break;
            while (i < Size) if (buffer[++i] != 255) break;
            if (buffer[i++] == 216) continue;
            int length = buffer[i] << 8 | buffer[i + 1];
            if (i + length >= Size) break;
            if (buffer[i - 1] == 238) return length == 14 && buffer[i + 13] == 2;
            i += length;
        }
        return false;
    }

    private void ReadYcck()
    {
        TiffCodec codec = new(_t, _file);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(_t.ChunkBytes(_t.ChunkHeight)));
        try
        {
            for (int i = 0; i < _t.ChunksDown; i++)
            {
                int y = i * _t.ChunkHeight, rows = _t.StoredRows(i), length = (int)_t.ChunkBytes(rows);
                buffer.AsSpan(0, length).Clear();
                if (!codec.Decode(i, rows, buffer.AsSpan(0, length))) throw new MagickException("damaged JPEG strip");
                for (int r = 0; r < rows; r++)
                {
                    ReadOnlySpan<byte> p = buffer.AsSpan(r * _t.Width * 4, _t.Width * 4);
                    Span<float> q = _image.MutableRow(y + r);
                    int n = _image.Channels;
                    for (int x = 0; x < _t.Width; x++, p = p[4..], q = q[n..])
                    {
                        double luma = p[0];
                        q[0] = Clamp(luma + 1.402 * p[2] - 179.456);
                        q[1] = Clamp(luma - 0.34414 * p[1] - 0.71414 * p[2] + 135.45984);
                        q[2] = Clamp(luma + 1.772 * p[1] - 226.816);
                        q[3] = Quantum.FromByte(p[3]);
                        if (n == 5) q[4] = Quantum.Opaque;
                    }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        static float Clamp(double v) => Quantum.FromByte((byte)Math.Clamp(255.0 - v, 0.0, 255.0));
    }
}
